"""Extract ASCII/UTF-16 strings with file offsets from a binary; support grep + context.

Usage:
  python exestr.py <binary> grep <regex> [before] [after]
  python exestr.py <binary> dump <outfile> [minlen]
"""
import re
import sys

def strings(path, minlen=4):
    data = open(path, "rb").read()
    out = []
    cur = []
    start = 0
    for i, b in enumerate(data):
        if 32 <= b < 127 or b in (9,):
            if not cur:
                start = i
            cur.append(chr(b))
        else:
            if len(cur) >= minlen:
                out.append((start, "".join(cur)))
            cur = []
    if len(cur) >= minlen:
        out.append((start, "".join(cur)))
    return out, len(data)

def strings_utf16(path, minlen=4):
    data = open(path, "rb").read()
    out = []
    cur = []
    start = 0
    i = 0
    n = len(data)
    while i + 1 < n:
        lo, hi = data[i], data[i + 1]
        if 32 <= lo < 127 and hi == 0:
            if not cur:
                start = i
            cur.append(chr(lo))
            i += 2
            continue
        if len(cur) >= minlen:
            out.append((start, "".join(cur)))
        cur = []
        i += 1
    if len(cur) >= minlen:
        out.append((start, "".join(cur)))
    return out


def main():
    path = sys.argv[1]
    mode = sys.argv[2]
    try:
        sys.stdout.reconfigure(encoding="utf-8", errors="replace")
    except Exception:
        pass
    ss, size = strings(path, 4)
    if mode == "dump":
        out = sys.argv[3]
        with open(out, "w", encoding="utf-8") as f:
            for off, s in ss:
                f.write("%08x\t%s\n" % (off, s))
        print("wrote", out, len(ss), "strings; filesize", size)
    elif mode == "grep":
        pat = re.compile(sys.argv[3], re.I)
        before = int(sys.argv[4]) if len(sys.argv) > 4 else 2
        after = int(sys.argv[5]) if len(sys.argv) > 5 else 6
        for idx, (off, s) in enumerate(ss):
            if pat.search(s):
                lo = max(0, idx - before)
                hi = min(len(ss), idx + after + 1)
                print("---- match at 0x%x" % off)
                for j in range(lo, hi):
                    mark = ">>" if j == idx else "  "
                    print("  %s 0x%08x %s" % (mark, ss[j][0], ss[j][1][:200]))

if __name__ == "__main__":
    main()
