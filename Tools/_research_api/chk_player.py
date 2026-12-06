import json

p = r"J:\Games\World_of_Warships_CN360\bin\13357822\res_mods\PnFMods\WowsBAProbe\p131146_t45_player.json"
d = json.load(open(p, encoding="utf-8"))
print("top keys:", list(d.keys())[:20])
s = json.dumps(d, ensure_ascii=False)
print("len", len(s))
print("speed occurrences:", s.count("speed"))

for k, v in list(d.items())[:8]:
    if isinstance(v, dict):
        print("--", k, "->", list(v.keys())[:15])
        gd = v.get("shipGameData")
        if isinstance(gd, dict):
            print("    shipGameData keys:", list(gd.keys()))
