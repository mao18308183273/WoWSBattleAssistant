"""Dump structure of WoWS (Python 2.7) .pyc files: code tree, names, string consts.

Usage: python dump27.py <file.pyc> [more.pyc ...]
"""
import sys
import marshal27 as m


def clean(b):
    if isinstance(b, bytes):
        return b.decode("utf-8", "replace")
    return b


def dump(co, depth, out):
    ind = "  " * depth
    args = [clean(v) for v in (co.varnames or [])[:co.argcount]]
    out.append("%s=== def %s(%s)  flags=0x%x line=%d" % (ind, co.name, ", ".join(args), co.flags, co.firstlineno))
    names = [clean(n) for n in (co.names or [])]
    if names:
        out.append("%s  NAMES: %s" % (ind, ", ".join(names)))
    strs = [clean(c) for c in (co.consts or []) if isinstance(c, (str, bytes))]
    strs = [s for s in strs if len(s) > 1]
    if strs:
        out.append("%s  STRS: %s" % (ind, strs))
    nums = [c for c in (co.consts or []) if isinstance(c, (int, float)) and not isinstance(c, bool)]
    if nums:
        out.append("%s  NUMS: %s" % (ind, nums))
    for c in co.consts or []:
        if isinstance(c, m.Code):
            dump(c, depth + 1, out)


def main():
    try:
        sys.stdout.reconfigure(encoding="utf-8", errors="replace")
    except Exception:
        pass
    for path in sys.argv[1:]:
        out = ["", "#" * 70, "# FILE: " + path, "#" * 70]
        co = m.load_file(path)
        dump(co, 0, out)
        sys.stdout.write("\n".join(out) + "\n")


if __name__ == "__main__":
    main()
