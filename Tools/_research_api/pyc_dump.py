"""Dump structure + disassembly of .pyc code objects (read-only static analysis).

Usage: python pyc_dump.py <file.pyc> [--dis]
Prints: nested code object tree with co_names / co_consts(strings) / varnames,
and optionally the bytecode disassembly.
"""
import sys, marshal, dis, io

def walk(co, depth=0, out=None, full_dis=False):
    ind = "  " * depth
    out.write(f"{ind}=== CODE {co.co_name} (args={co.co_varnames[:co.co_argcount]}, "
              f"kwonly={co.co_varnames[co.co_argcount:co.co_argcount+co.co_kwonlyargcount]}) ===\n")
    names = [n for n in co.co_names]
    if names:
        out.write(f"{ind}NAMES: {', '.join(names)}\n")
    strs = [c for c in co.co_consts if isinstance(c, str)]
    nums = [c for c in co.co_consts if isinstance(c, (int, float)) and not isinstance(c, bool)]
    if strs:
        out.write(f"{ind}STRCONST: {strs!r}\n")
    if nums:
        out.write(f"{ind}NUMCONST: {nums!r}\n")
    if full_dis:
        b = io.StringIO()
        dis.dis(co, file=b)
        for line in b.getvalue().splitlines():
            out.write(ind + "    " + line + "\n")
    for c in co.co_consts:
        if hasattr(c, "co_code"):
            walk(c, depth + 1, out, full_dis)

def main():
    path = sys.argv[1]
    full = "--dis" in sys.argv
    data = open(path, "rb").read()
    magic = data[:4]
    print(f"# magic={magic.hex()} pyver_guess={data[1]}.{data[2]}")
    co = marshal.loads(data[16:])
    out = sys.stdout
    walk(co, 0, out, full)

if __name__ == "__main__":
    main()
