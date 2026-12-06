#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""extract_terrain_masks.py —— 把 760×760 小地图底图的 alpha 通道压成"陆地掩码"。

用途（需求 2 跨山射击的第一级判定）：
    世界坐标 (x,z) → 归一化 (0.5 + x/size, 0.5 - z/size) → 掩码像素 → 是否陆地。
    对"我方→敌舰"的线段按 50m 采样，就能判断弹道平面是否穿过岛屿。

产物（随程序输出，C# 端 TerrainMaskService 直接读）：
    Tools/terrain_masks/index.json           [{key,size,grid}]
    Tools/terrain_masks/<key>.bin            grid×grid 位图，行优先，1=陆地（MSB 在前）

为什么不直接用 760×760 PNG：
    · 66 张 PNG 共约 10MB+，且解码要 WIC；位图 256×256 每张仅 8KB，总计约 0.5MB。
    · 采样只需要"是岛/不是岛"，256 边（约 47m/px @12km）精度已优于 50m 采样步长。
"""
import json
import os
import sys

from PIL import Image

HERE = os.path.dirname(os.path.abspath(__file__))
SRC = os.path.join(HERE, "_research_minimap", "out")
MAP_SIZES = os.path.join(HERE, "_gamedata", "data", "map_sizes.json")
DST = os.path.join(HERE, "terrain_masks")
GRID = 256
ALPHA_LAND = 32          # 实测：水面 alpha=0，陆地 alpha=255，过渡像素仅 0.57%


def load_sizes():
    try:
        with open(MAP_SIZES, "r", encoding="utf-8") as f:
            raw = json.load(f)
        return {k: float(v.get("space_size") or 0) for k, v in raw.items()}
    except Exception as ex:  # noqa: BLE001
        print("!! map_sizes 读取失败: %r" % (ex,))
        return {}


def to_bits(mask):
    """bool 2D → bytes（按行打包，MSB 在前）。"""
    h = len(mask)
    w = len(mask[0])
    stride = (w + 7) // 8
    out = bytearray(stride * h)
    for y in range(h):
        row = mask[y]
        base = y * stride
        for x in range(w):
            if row[x]:
                out[base + (x >> 3)] |= 1 << (7 - (x & 7))
    return bytes(out)


def main():
    sizes = load_sizes()
    if not os.path.isdir(SRC):
        sys.exit("找不到底图目录: %s" % SRC)
    os.makedirs(DST, exist_ok=True)

    index = []
    ok = fail = 0
    for name in sorted(os.listdir(SRC)):
        if not name.endswith("__minimap.png"):
            continue
        key = name[: -len("__minimap.png")]
        path = os.path.join(SRC, name)
        try:
            img = Image.open(path).convert("RGBA").resize((GRID, GRID), Image.BILINEAR)
            alpha = img.split()[3].load()
            mask = [[alpha[x, y] > ALPHA_LAND for x in range(GRID)] for y in range(GRID)]
            land = sum(sum(1 for v in row if v) for row in mask)
            if land == 0:
                # 纯海图（如 00_CO_ocean）：写空掩码，查询恒 false
                pass
            with open(os.path.join(DST, key + ".bin"), "wb") as f:
                f.write(to_bits(mask))
            size = sizes.get(key, 0.0)
            index.append({"key": key, "size": size, "grid": GRID, "land": land})
            ok += 1
            print("%-28s size=%7.0f land=%6d (%.1f%%)"
                  % (key, size, land, 100.0 * land / (GRID * GRID)))
        except Exception as ex:  # noqa: BLE001
            fail += 1
            print("!! %s: %r" % (key, ex))

    with open(os.path.join(DST, "index.json"), "w", encoding="utf-8") as f:
        json.dump(index, f, ensure_ascii=False, indent=1)
    print("\n完成：ok=%d fail=%d → %s" % (ok, fail, DST))


if __name__ == "__main__":
    main()
