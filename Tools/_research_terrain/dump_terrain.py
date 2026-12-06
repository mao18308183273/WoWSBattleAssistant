#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""dump_terrain.py —— 从 spaces_<map> 包里抽地形/元数据并做格式侦查。

用途：为"跨山射击"找非视觉的岛屿高度来源（需求 2）。
只读游戏文件，不修改游戏目录。

用法:
    python dump_terrain.py s06_Atoll
    python dump_terrain.py s06_Atoll --all
"""
import os
import struct
import sys

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, os.path.join(HERE, "..", "_research_minimap"))

import wows_pkg  # noqa: E402

OUT = os.path.join(HERE, "out")


def fmt_hex(b, n=256):
    b = b[:n]
    for i in range(0, len(b), 16):
        chunk = b[i:i + 16]
        hexs = " ".join("%02x" % c for c in chunk)
        txt = "".join(chr(c) if 32 <= c < 127 else "." for c in chunk)
        print("  %08x  %-47s  %s" % (i, hexs, txt))


def probe(data):
    n = len(data)
    print("  size = %d  (%.2f MB)" % (n, n / 1048576.0))
    for side in (256, 512, 1024, 2048, 4096):
        for bpp in (1, 2, 4):
            raw = side * side * bpp
            if abs(n - raw) <= n * 0.02:
                print("  ≈ %dx%d @ %dBpp = %d (diff %+d)" % (side, side, bpp, raw, n - raw))
    print("  head:")
    fmt_hex(data, 128)
    # 头 8 个 u32 / f32 两种解读
    if n >= 32:
        u = struct.unpack_from("<8I", data, 0)
        f = struct.unpack_from("<8f", data, 0)
        print("  u32[0:8] =", u)
        print("  f32[0:8] =", tuple(round(x, 4) if abs(x) < 1e9 else x for x in f))


def main():
    if len(sys.argv) < 2:
        print(__doc__)
        return
    mapname = sys.argv[1]
    all_files = "--all" in sys.argv
    root = wows_pkg.find_root()
    idx_name = "spaces_" + mapname
    idx = wows_pkg.open_idx(root, idx_name)
    print("[%s] entries = %d" % (idx_name, len(idx)))
    os.makedirs(OUT, exist_ok=True)
    hits = []
    for path, ent in sorted(idx.items()):
        low = path.lower()
        if all_files or any(k in low for k in ("terrain", ".settings", "ubersettings", "water")):
            hits.append((path, ent))
    for path, ent in hits:
        print("  %-46s size=%9d t=(%d,%d)" % (path, ent.size, ent.type1, ent.type2))
    for path, ent in hits:
        try:
            blob = wows_pkg.read_entry(ent)
        except Exception as ex:  # noqa: BLE001
            print("  !! %s 解压失败: %r" % (path, ex))
            continue
        flat = path.replace("/", "__")
        dst = os.path.join(OUT, flat)
        with open(dst, "wb") as f:
            f.write(blob)
        print("\n=== %s -> %s (%d bytes)" % (path, dst, len(blob)))
        low = path.lower()
        if low.endswith("terrain.bin"):
            probe(blob)
        elif low.endswith((".settings", "ubersettings")):
            txt = blob.decode("utf-8", "replace")
            for line in txt.splitlines():
                s = line.strip()
                if any(k in s.lower() for k in ("height", "bounds", "terrain", "size", "version")):
                    print("  " + s[:160])


if __name__ == "__main__":
    main()
