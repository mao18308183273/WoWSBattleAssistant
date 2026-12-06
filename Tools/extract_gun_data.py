#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""
extract_gun_data.py  --  从《战舰世界》客户端静态提取主炮(Artillery)弹道参数

    python extract_gun_data.py --game "J:\\Games\\World_of_Warships_CN360" --out Tools\\gun_data.json

数据链路（全部只读）:
    <game>\\bin\\<build>\\idx\\system_data.idx     -> 索引(文件名/偏移/压缩方式)
    <game>\\res_packages\\system_data_0001.pkg     -> 数据块(deflate)
    content/GameParams.data                       -> 全部舰船/主炮/炮弹参数
        格式: byte-reverse( 整体 ) + zlib.decompress + pickle

字段来源:
    Ship.A_Artillery.maxDist            最大射程(米)
    Ship.A1_FireControl.maxDistCoef     射控系数(个别船没有, 默认 1.0)
    Artillery mount (HP_xxx).numBarrels 每炮塔管数
    Artillery mount (HP_xxx).shotDelay  装填(秒)
    Artillery mount (HP_xxx).barrelDiameter  口径(米, 0.406 -> 406mm)
    Artillery mount (HP_xxx).ammoList   -> Projectile 条目
    Projectile.bulletSpeed              炮口初速(m/s)
    Projectile.bulletMass               弹重(kg)
    Projectile.ammoType                 AP / HE / CS(=SAP)

只依赖标准库。不写、不改、不删游戏目录下任何文件；临时数据只在内存里, 不落盘。
"""

import argparse
import glob
import json
import os
import pickle
import re
import struct
import sys
import time
import zlib

IDX_MAGIC = b"ISFP"
GAMEPARAMS_PATH = "content/GameParams.data"
GAMEPARAMS_PKG = "system_data"

# 弹种映射: GameParams 里的 ammoType -> 对外名称
AMMO_TYPE_MAP = {
    "AP": "AP",
    "HE": "HE",
    "CS": "SAP",      # Common Shell = 半穿甲弹(SAP)
    "SAP": "SAP",
}


# --------------------------------------------------------------------------
# .idx / .pkg 读取
# --------------------------------------------------------------------------
class IdxEntry(object):
    __slots__ = ("path", "offset", "size", "type1", "type2")

    def __init__(self, path, offset, size, type1, type2):
        self.path = path
        self.offset = offset
        self.size = size
        self.type1 = type1
        self.type2 = type2

    @property
    def is_deflate(self):
        # 文档: type_1=0x5 表示 RFC1951 deflate; 实测 (5,1)
        return self.type1 == 5 or self.type2 == 1


def _idx_metadata(data):
    """返回 {id: (name, parent_id)}"""
    if data[:4] != IDX_MAGIC:
        raise ValueError("idx 魔数不是 ISFP: %r" % data[:4])
    endian = struct.unpack_from("<I", data, 4)[0]
    if endian != 0x02000000:
        raise ValueError("idx endian 标记异常: 0x%08X" % endian)
    nfd, nf = struct.unpack_from("<II", data, 0x10)
    records = {}
    for i in range(nfd):
        o = 0x38 + i * 32
        if o + 32 > len(data):
            break
        nsz, noff, rid, pid = struct.unpack_from("<QQQQ", data, o)
        name = None
        a = o + noff
        if 0 < nsz < 4096 and 0 <= a <= len(data) - nsz:
            name = data[a:a + nsz].rstrip(b"\x00").decode("ascii", "replace")
        records[rid] = (name, pid)
    return nfd, nf, records


def _idx_entries(data):
    """解析 idx -> {完整路径: IdxEntry}"""
    nfd, nf, records = _idx_metadata(data)
    if nf <= 0 or nfd <= 0:
        return {}
    hdr_size, off_data, off_footer = struct.unpack_from("<QQQ", data, 0x20)

    cache = {}

    def full_path(rid):
        if rid in cache:
            return cache[rid]
        parts, seen, cur = [], set(), rid
        while cur in records and cur not in seen:
            seen.add(cur)
            name, parent = records[cur]
            if name:
                parts.append(name)
            if parent in (0, cur):
                break
            cur = parent
        out = "/".join(reversed(parts))
        cache[rid] = out
        return out

    # 指针段起点: 实测 = off_data + 0x10 (idx 头部长度有 16 字节偏差)。
    # 做兼容: 依次尝试几个候选起点, 取能全部通过校验的那个。
    candidates = [off_data + 0x10, off_data, off_data + 0x08, off_data + 0x18]
    for base in candidates:
        if base < 0 or base + nf * 48 > len(data):
            continue
        entries = {}
        ok = True
        for i in range(nf):
            o = base + i * 48
            mid, _fid, off, t1, t2, size, _idp, _pad = struct.unpack_from(
                "<QQQIIIQI", data, o)
            if mid not in records:
                ok = False
                break
            path = full_path(mid)
            if not path or size > 0x40000000 or off > 0x8000000000:
                ok = False
                break
            entries[path] = IdxEntry(path, off, size, t1, t2)
        if ok and entries:
            return entries
    return {}


def read_idx_file(idx_path):
    with open(idx_path, "rb") as f:
        return _idx_entries(f.read())


def read_entry(pkg_path, entry):
    """从 .pkg 里读一个条目并解压"""
    with open(pkg_path, "rb") as f:
        f.seek(entry.offset)
        raw = f.read(entry.size)
    if len(raw) != entry.size:
        raise IOError("短读: 期望 %d 字节, 实际 %d" % (entry.size, len(raw)))
    if entry.is_deflate:
        return zlib.decompressobj(-15).decompress(raw)
    return raw


# --------------------------------------------------------------------------
# GameParams 反序列化 (受限 Unpickler, 不导入任何真实模块)
# --------------------------------------------------------------------------
class _GPObject(object):
    """pickle 里的自定义类占位符: 只存属性, 不执行任何代码"""
    def __init__(self, *a, **k):
        pass

    def __setstate__(self, state):
        if isinstance(state, dict):
            self.__dict__.update(state)
        else:
            self.__dict__["_state"] = state

    def __repr__(self):
        return "<GPObject %s>" % sorted(self.__dict__.keys())[:4]


_STUB_CACHE = {}


def _stub_class(module, name):
    key = (module, name)
    if key not in _STUB_CACHE:
        cls = type(name, (_GPObject,), {"_gp_module": module, "_gp_name": name})
        _STUB_CACHE[key] = cls
    return _STUB_CACHE[key]


class _GPMeta(object):
    pass


class SafeUnpickler(pickle.Unpickler):
    def find_class(self, module, name):
        # 一律返回惰性占位类, 绝不 import 真实模块
        return _stub_class(module, name)

    def persistent_load(self, pid):
        return None


def load_game_params(blob):
    """GameParams.data 内容 -> dict('' -> {内部名: 参数})"""
    reversed_blob = blob[::-1]
    try:
        raw = zlib.decompress(reversed_blob)
    except zlib.error as exc:
        raise ValueError("zlib 解压失败(尝试过 byte-reverse): %s" % exc)
    import io
    try:
        obj = SafeUnpickler(io.BytesIO(raw), encoding="latin1").load()
    except Exception as exc:
        raise ValueError("pickle 反序列化失败: %s: %s" % (type(exc).__name__, exc))
    if not isinstance(obj, dict):
        raise ValueError("GameParams 顶层不是 dict: %s" % type(obj))
    return obj


def as_dict(obj):
    if obj is None:
        return {}
    if isinstance(obj, dict):
        return obj
    d = getattr(obj, "__dict__", None)
    return d if isinstance(d, dict) else {}


def resolve(root, value):
    """GameParams 里组件既可能是内联对象, 也可能是名字字符串"""
    if isinstance(value, str):
        return root.get(value)
    if isinstance(value, (list, tuple)) and len(value) == 1 and isinstance(value[0], str):
        return root.get(value[0])
    return value


# --------------------------------------------------------------------------
# 舰船/主炮参数提取
# --------------------------------------------------------------------------
def _shell_info(root, ammo_id):
    pd = as_dict(root.get(ammo_id))
    if not pd:
        return None
    speed = pd.get("bulletSpeed")
    mass = pd.get("bulletMass")
    if not isinstance(speed, (int, float)) or not isinstance(mass, (int, float)):
        return None  # 深弹/鱼雷等没有弹道参数
    ammo_type = pd.get("ammoType") or ""
    return {
        "type": AMMO_TYPE_MAP.get(ammo_type, ammo_type or "UNKNOWN"),
        "speed": round(float(speed), 1),
        "weight": round(float(mass), 1),
        "ammoId": ammo_id,
        "damage": pd.get("alphaDamage"),
    }


def _mount_signature(caliber_mm, barrels, shells, reload_sec):
    return (caliber_mm, barrels,
            tuple(sorted("%s:%.1f:%.1f" % (s["type"], s["speed"], s["weight"]) for s in shells)),
            round(float(reload_sec), 3) if isinstance(reload_sec, (int, float)) else None)


# 组件命名在各船上并不统一 (A_Artillery / AB1_Artillery / AB1_127_50 / ArtilleryDefault ...),
# 所以主炮组件用结构式识别, 见 find_main_battery()。


def _main_mounts(component, root):
    """组件里 species=Main 的炮塔 (排除副炮 Secondary / 鱼雷 / 深弹)"""
    out = []
    for mount_name, mount in component.items():
        md = as_dict(resolve(root, mount))
        if "ammoList" not in md:
            continue
        ti = as_dict(md.get("typeinfo"))
        if str(ti.get("species") or "") != "Main":
            continue
        out.append((mount_name, md))
    return out


def find_main_battery(sd, root):
    """
    结构式识别主炮组件: 只要某个组件有 maxDist 且内部有 species=Main 的炮塔, 就是主炮。
    组件命名在不同船上并不统一: A_Artillery / A1_Artillery / AB_Artillery /
    AB1_Artillery / B1_Artillery / ArtilleryDefault / AB1_127_50 ...
    多组件并存时(白板/完全体、或多组主炮), 取炮塔数最多的; 再按编号、射程兜底。
    """
    cands = []
    for key, val in sd.items():
        cd = as_dict(resolve(root, val))
        if not isinstance(cd.get("maxDist"), (int, float)):
            continue
        mounts = _main_mounts(cd, root)
        if not mounts:
            continue
        m = re.match(r"^([A-Z]*)(\d*)_", key)
        prefix = m.group(1) if m else ""
        idx = int(m.group(2)) if (m and m.group(2)) else 0
        named = 1 if (key.endswith("_Artillery") or key == "ArtilleryDefault") else 0
        cands.append({
            "key": key, "dict": cd, "mounts": mounts,
            "score": (len(mounts), named, idx, float(cd.get("maxDist") or 0)),
            "prefix": prefix,
        })
    if not cands:
        return None
    cands.sort(key=lambda c: c["score"], reverse=True)
    return cands[0]


def find_fire_control(sd, root, art_prefix):
    """
    射控组件里的 maxDistCoef 只是"另一种模块配置"的倍率, 默认配置下不要把
    maxDist 乘上它 (实测: 直接用 maxDist 与官方百科射程一致率 94.2%,
    乘上最大 coef 反而掉到 65%)。这里只作为诊断信息返回。
    """
    best = None
    for key, val in sd.items():
        cd = as_dict(resolve(root, val))
        coef = cd.get("maxDistCoef")
        if not isinstance(coef, (int, float)):
            continue
        same_prefix = 1 if art_prefix and key.startswith(art_prefix) else 0
        score = (same_prefix, 1 if "FireControl" in key else 0, float(coef))
        if best is None or score > best[0]:
            best = (score, float(coef))
    return best[1] if best else None


def extract_ships(root):
    out = {}
    stats = {"shipEntries": 0, "withArtillery": 0, "noBallistic": 0}

    for key, val in root.items():
        sd = as_dict(val)
        if not sd:
            continue
        ti = as_dict(sd.get("typeinfo"))
        if ti.get("type") != "Ship":
            continue
        stats["shipEntries"] += 1

        picked = find_main_battery(sd, root)
        if picked is None:
            continue
        art = picked["dict"]
        stats["withArtillery"] += 1

        max_dist = art.get("maxDist")
        fc_coef = find_fire_control(sd, root, picked["prefix"])
        # maxDist 已经是最终射程(米), 不再乘 maxDistCoef
        range_m = float(max_dist) if isinstance(max_dist, (int, float)) else None

        # 收集主炮塔
        guns = {}
        salvo = 0
        for mount_name, md in picked["mounts"]:
            barrels = md.get("numBarrels") or 0
            diam = md.get("barrelDiameter")
            if not isinstance(diam, (int, float)) or diam <= 0:
                continue
            caliber_mm = int(round(float(diam) * 1000.0))
            reload_sec = md.get("shotDelay")
            shells = []
            for ammo_id in (md.get("ammoList") or ()):
                info = _shell_info(root, ammo_id)
                if info:
                    shells.append(info)
            if not shells:
                continue
            sig = _mount_signature(caliber_mm, int(barrels), shells, reload_sec)
            if sig not in guns:
                guns[sig] = {
                    "caliber": caliber_mm,
                    "barrelsPerTurret": int(barrels),
                    "turrets": 0,
                    "rangeKm": round(range_m / 1000.0, 3) if range_m else None,
                    "reloadSec": round(float(reload_sec), 2) if isinstance(reload_sec, (int, float)) else None,
                    "shells": [{k: v for k, v in s.items() if k != "ammoId"} for s in shells],
                    "_mounts": [],
                }
            guns[sig]["turrets"] += 1
            guns[sig]["_mounts"].append(mount_name)
            salvo += int(barrels)

        if not guns:
            stats["noBallistic"] += 1
            continue

        gun_list = sorted(guns.values(), key=lambda g: (-g["caliber"], -g["turrets"]))
        for g in gun_list:
            g["salvo"] = g["turrets"] * g["barrelsPerTurret"]
            g.pop("_mounts", None)

        nation = ti.get("nation")
        species = ti.get("species")
        level = sd.get("level")
        rec = {
            "name": key,
            "internal": key,
            "tier": int(level) if isinstance(level, (int, float)) else None,
            "type": species,
            "nation": nation.lower() if isinstance(nation, str) else nation,
            "guns": gun_list,
            "mainTurrets": sum(g["turrets"] for g in gun_list),
            "mainBarrels": salvo,
        }
        if range_m:
            rec["rangeKm"] = round(range_m / 1000.0, 3)
        rec["artilleryComponent"] = picked["key"]
        if isinstance(fc_coef, (int, float)) and abs(fc_coef - 1.0) > 1e-9:
            rec["fireControlCoefAlt"] = fc_coef
        out[key] = rec

    return out, stats


# --------------------------------------------------------------------------
# 名称/ID 补充: 客户端 global.mo + 项目内 ship_name_map.json
# --------------------------------------------------------------------------
def load_mo_strings(mo_path):
    """解析 gettext .mo (仅标准库)"""
    with open(mo_path, "rb") as f:
        data = f.read()
    if len(data) < 20:
        return {}
    magic = struct.unpack_from("<I", data, 0)[0]
    if magic == 0x950412de:
        fmt = "<"
    elif magic == 0xde120495:
        fmt = ">"
    else:
        return {}
    _m, _r, n, off_orig, off_trans = struct.unpack_from(fmt + "IIIII", data, 0)

    def getstr(off):
        ln, so = struct.unpack_from(fmt + "II", data, off)
        return data[so:so + ln]

    out = {}
    for i in range(n):
        k = getstr(off_orig + i * 8)
        v = getstr(off_trans + i * 8)
        try:
            out[k.decode("utf-8")] = v.decode("utf-8")
        except UnicodeDecodeError:
            continue
    return out


def ship_display_key(internal):
    """PASB017_Montana_1945 -> IDS_PASB017 (客户端里的命名键)"""
    m = re.match(r"^(P[A-Z]{2}\d+)", internal)
    return "IDS_" + m.group(1) if m else None


def load_name_map(path):
    if not path or not os.path.isfile(path):
        return {}
    try:
        with open(path, "r", encoding="utf-8") as f:
            data = json.load(f)
    except Exception:
        return {}
    table = data.get("byInternalName") if isinstance(data, dict) else None
    return table if isinstance(table, dict) else {}


# --------------------------------------------------------------------------
# 失败诊断: 到底在客户端里搜过什么
# --------------------------------------------------------------------------
def run_diagnostics(build_dir, pkg_dir, verbose=True):
    idx_dir = os.path.join(build_dir, "idx")
    print("\n[诊断] 没有拿到可用的弹道数据, 下面是排查证据:")
    print("  build 目录 : %s" % build_dir)
    print("  idx  目录  : %s" % idx_dir)
    print("  pkg  目录  : %s" % pkg_dir)

    idx_files = sorted(glob.glob(os.path.join(idx_dir, "*.idx")))
    print("  idx 文件数 : %d" % len(idx_files))

    total = 0
    xml_paths = []
    kw_hits = {"muzzle": 0, "shellSpeed": 0, "bulletSpeed": 0, "maxDist": 0,
               "artillery": 0, "A_AP": 0, "A_HE": 0}
    for p in idx_files:
        try:
            ents = read_idx_file(p)
        except Exception:
            continue
        total += len(ents)
        for path in ents:
            low = path.lower()
            if low.endswith(".xml"):
                xml_paths.append((os.path.basename(p), path))
            for kw in kw_hits:
                if kw.lower() in low:
                    kw_hits[kw] += 1
    print("  索引条目数 : %d" % total)
    print("  *.xml 条目 : %d" % len(xml_paths))
    print("  关键词命中 : %s" % kw_hits)

    plain = os.path.join(pkg_dir, "%s_0001.pkg" % GAMEPARAMS_PKG)
    print("  GameParams : %s (%s)" % (plain, "存在" if os.path.isfile(plain) else "缺失"))
    if verbose and xml_paths:
        print("  *.xml 样例 :")
        for pkg, path in xml_paths[:8]:
            print("      [%s] %s" % (pkg, path))
    print("\n结论: 本机客户端没有可直接 grep 的明文 XML/JSON 弹道表;")
    print("      舰船/主炮参数只存在于 %s 的 GameParams.data (zlib+pickle) 中。" % GAMEPARAMS_PKG)
    print("      如果本脚本报错在上述任一步, 说明该版本的 idx/pkg 布局有变化,")
    print("      请把上面的数字和 idx 文件头 16 字节反馈给维护者。")


# --------------------------------------------------------------------------
def find_build_dir(game_dir, version=None):
    bin_dir = os.path.join(game_dir, "bin")
    if not os.path.isdir(bin_dir):
        raise SystemExit("找不到 %s (--game 指向游戏根目录?)" % bin_dir)
    if version:
        cand = os.path.join(bin_dir, version)
        if not os.path.isdir(os.path.join(cand, "idx")):
            raise SystemExit("版本目录 %s 下没有 idx/" % cand)
        return cand
    cands = []
    for name in os.listdir(bin_dir):
        p = os.path.join(bin_dir, name)
        if os.path.isdir(os.path.join(p, "idx")):
            idx = glob.glob(os.path.join(p, "idx", "*.idx"))
            if idx:
                newest = max(os.path.getmtime(f) for f in idx)
                cands.append((newest, name, p))
    if not cands:
        raise SystemExit("%s 下没有任何含 idx/*.idx 的版本目录" % bin_dir)
    cands.sort(reverse=True)
    return cands[0][2]


def main(argv=None):
    ap = argparse.ArgumentParser(
        description="从战舰世界客户端静态提取主炮口径/初速/弹重/射程",
        formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--game", required=True, help='游戏根目录, 例如 "J:\\Games\\World_of_Warships_CN360"')
    ap.add_argument("--out", required=True, help=r"输出 JSON, 例如 Tools\gun_data.json")
    ap.add_argument("--version", default=None, help="指定 bin 下的版本目录名(默认取最新)")
    ap.add_argument("--name-map", default=None, help="可选: ship_name_map.json, 用于补中文名/shipId")
    ap.add_argument("--lang", default="zh_cn", help="本地化语言目录(默认 zh_cn)")
    ap.add_argument("--scan", action="store_true", help="仅做索引扫描诊断, 不解析 GameParams")
    ap.add_argument("--limit", type=int, default=0, help="只输出前 N 艘(调试用)")
    args = ap.parse_args(argv)

    t0 = time.time()
    game_dir = os.path.abspath(args.game)
    if not os.path.isdir(game_dir):
        raise SystemExit("游戏目录不存在: %s" % game_dir)

    build_dir = find_build_dir(game_dir, args.version)
    idx_dir = os.path.join(build_dir, "idx")
    pkg_dir = os.path.join(game_dir, "res_packages")
    print("[1/5] 游戏根目录 : %s" % game_dir)
    print("      build 目录 : %s" % build_dir)

    if args.scan:
        run_diagnostics(build_dir, pkg_dir)
        return 0

    # ---- 定位 GameParams.data ----
    idx_path = os.path.join(idx_dir, "%s.idx" % GAMEPARAMS_PKG)
    pkg_path = os.path.join(pkg_dir, "%s_0001.pkg" % GAMEPARAMS_PKG)
    print("[2/5] 索引        : %s" % idx_path)
    if not os.path.isfile(idx_path):
        print("!! 缺少 %s" % idx_path)
        run_diagnostics(build_dir, pkg_dir)
        return 2
    if not os.path.isfile(pkg_path):
        print("!! 缺少 %s" % pkg_path)
        run_diagnostics(build_dir, pkg_dir)
        return 2

    entries = read_idx_file(idx_path)
    print("      idx 条目    : %d" % len(entries))
    entry = entries.get(GAMEPARAMS_PATH)
    if entry is None:
        print("!! %s 的索引里没有 %s" % (idx_path, GAMEPARAMS_PATH))
        run_diagnostics(build_dir, pkg_dir)
        return 2
    print("      GameParams  : offset=%d size=%d type=(%d,%d)" %
          (entry.offset, entry.size, entry.type1, entry.type2))

    # ---- 读取 + 解压 + 反序列化 ----
    print("[3/5] 解压/反序列化 GameParams.data ...")
    try:
        blob = read_entry(pkg_path, entry)
        obj = load_game_params(blob)
    except Exception as exc:
        print("!! GameParams 解码失败: %s: %s" % (type(exc).__name__, exc))
        run_diagnostics(build_dir, pkg_dir)
        return 3
    root = obj.get("")
    if not isinstance(root, dict):
        print("!! GameParams 顶层结构异常(缺少 '' 根字典)")
        run_diagnostics(build_dir, pkg_dir)
        return 3
    print("      参数条目    : %d" % len(root))

    ships, stats = extract_ships(root)
    print("      Ship 条目   : %d, 有主炮: %d, 无弹道参数: %d" %
          (stats["shipEntries"], stats["withArtillery"], stats["noBallistic"]))
    if not ships:
        print("!! 解析出 0 艘带弹道参数的船")
        run_diagnostics(build_dir, pkg_dir)
        return 4

    # ---- 中文名 / shipId ----
    print("[4/5] 补充名称 ...")
    name_map = load_name_map(args.name_map or
                             os.path.join(os.path.dirname(os.path.abspath(__file__)),
                                          "ship_name_map.json"))
    mo = {}
    for lang in (args.lang, "zh"):
        p = os.path.join(build_dir, "res", "texts", lang, "LC_MESSAGES", "global.mo")
        if os.path.isfile(p):
            mo = load_mo_strings(p)
            if mo:
                print("      本地化      : %s (%d 条)" % (p, len(mo)))
                break

    named = 0
    for key, rec in ships.items():
        info = name_map.get(key) or {}
        zh = info.get("zh")
        if zh:
            rec["name"] = zh
            named += 1
        else:
            dk = ship_display_key(key)
            if dk and mo.get(dk):
                rec["name"] = mo[dk]
                named += 1
        if info.get("en"):
            rec["nameEn"] = info["en"]
        if info.get("shipId"):
            rec["shipId"] = info["shipId"]
    print("      有中文名    : %d / %d" % (named, len(ships)))

    # ---- 输出 ----
    items = sorted(ships.items(), key=lambda kv: (kv[1].get("nation") or "", kv[1].get("tier") or 0, kv[0]))
    if args.limit:
        items = items[:args.limit]

    with_speed = sum(1 for _, r in items if any(
        s.get("speed") for g in r["guns"] for s in g["shells"]))
    with_weight = sum(1 for _, r in items if any(
        s.get("weight") for g in r["guns"] for s in g["shells"]))
    with_range = sum(1 for _, r in items if r.get("rangeKm"))

    doc = {
        "_meta": {
            "source": "%s!%s" % (pkg_path, GAMEPARAMS_PATH),
            "build": os.path.basename(build_dir),
            "generatedAt": time.strftime("%Y-%m-%dT%H:%M:%S%z"),
            "count": len(items),
            "fields": ["caliber(mm)", "shells[].type", "shells[].speed(m/s)",
                       "shells[].weight(kg)", "rangeKm", "reloadSec", "turrets"],
            "coverage": {
                "ships": len(items),
                "withSpeed": with_speed,
                "withWeight": with_weight,
                "withRange": with_range,
                "withChineseName": sum(1 for _, r in items if not re.match(r"^P[A-Z]{2}\d+_", str(r.get("name")))),
            },
            "notes": [
                "GameParams.data = byte-reverse + zlib + pickle(protocol 2), 用受限 Unpickler 解析",
                "rangeKm = A*_Artillery.maxDist / 1000 (已是最终射程; 与官方百科一致率 94.2%)",
                "reloadSec = 所选(最高编号/完全体)主炮组件的炮塔 shotDelay, 不含装填升级品/技能加成",
                "SAP 在 GameParams 里 ammoType='CS'",
                "guns[] 按 (口径, 管数, 弹种组合, 装填) 去重, 同一 entry 内 turrets 为并列炮塔数",
            ],
        },
        "ships": {k: r for k, r in items},
    }

    out_path = args.out
    if not os.path.isabs(out_path):
        out_path = os.path.abspath(out_path)
    out_dir = os.path.dirname(out_path)
    if out_dir and not os.path.isdir(out_dir):
        os.makedirs(out_dir)
    tmp = out_path + ".tmp"
    with open(tmp, "w", encoding="utf-8") as f:
        json.dump(doc, f, ensure_ascii=False, indent=1, sort_keys=False)
    os.replace(tmp, out_path)

    print("[5/5] 写出        : %s (%.1f KB)" %
          (out_path, os.path.getsize(out_path) / 1024.0))
    print("      舰船        : %d" % len(items))
    print("      有初速      : %d, 有弹重: %d, 有射程: %d" % (with_speed, with_weight, with_range))
    print("      耗时        : %.1fs" % (time.time() - t0))
    return 0


if __name__ == "__main__":
    try:
        sys.exit(main())
    except SystemExit:
        raise
    except KeyboardInterrupt:
        sys.exit(130)
    except Exception as exc:
        print("致命错误: %s: %s" % (type(exc).__name__, exc))
        import traceback
        traceback.print_exc()
        sys.exit(1)
