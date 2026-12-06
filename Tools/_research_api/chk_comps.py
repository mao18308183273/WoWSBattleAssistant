import json

p = r"J:\Games\World_of_Warships_CN360\bin\13357822\res_mods\PnFMods\WowsBAProbe\p131146_t45_pos.json"
d = json.load(open(p, encoding="utf-8"))
for name in ("shipBattleInfo", "worldMarker", "minimapMarker", "circle", "interactiveZone",
             "vehicle", "vehicleInfo", "weatherIndication", "battleTimer", "mods_ShipParamsInBattle"):
    v = d.get(name)
    if not v:
        continue
    rows = v["rows"]
    print("#####", name, "count", v["count"], "rows", len(rows))
    keys = {}
    for r in rows:
        for k in r:
            keys[k] = keys.get(k, 0) + 1
    print("  row keys:", keys)
    r0 = rows[0]
    for k in ("_getProperties", "_comps", "mapPosition", "id", "playerId", "_vec_fallback"):
        if k in r0:
            print("   %s = %s" % (k, json.dumps(r0[k], ensure_ascii=False)[:300]))
