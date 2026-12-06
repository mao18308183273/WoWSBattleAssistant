"""Grep mod sources for ModsAPI call sites, with file:line evidence.

Output: one line per match: relpath:line: trimmed-source
"""
import os
import re
import sys

ROOT = r"J:\Games\World_of_Warships_CN360\bin\13357822\res_mods\PnFMods"
PAT = re.compile(r"\b(events|constants|dataHub|ui|battle|utils|flash|input|callbacks|web|dock|replay"
                 r"|contentSdk|customPorts|devmenu|SpatialUI|Keys|Math|xml|struct|time)\s*\.")
skip = sys.argv[1] if len(sys.argv) > 1 else None

rows = []
for dirpath, dirnames, filenames in os.walk(ROOT):
    for fn in filenames:
        if not fn.endswith(".py"):
            continue
        full = os.path.join(dirpath, fn)
        rel = os.path.relpath(full, ROOT)
        if skip and skip.lower() in rel.lower():
            continue
        try:
            with open(full, "rb") as f:
                text = f.read().decode("utf-8", "replace")
        except Exception as e:
            print("ERR", rel, e)
            continue
        for i, line in enumerate(text.splitlines(), 1):
            if PAT.search(line):
                rows.append("%s:%d: %s" % (rel.replace("\\", "/"), i, line.strip()[:220]))

out = sys.argv[2] if len(sys.argv) > 2 else "_work/calls.txt"
with open(out, "w", encoding="utf-8") as f:
    f.write("\n".join(rows))
print("wrote", out, len(rows), "lines")
