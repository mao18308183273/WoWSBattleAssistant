import io
P = r'C:\Users\mao_z\Downloads\WoWSBattleAssistant\Services\ProbeDataMonitor.cs'
raw = io.open(P, encoding='utf-8-sig', newline='').read()
crlf = '\r\n' in raw
s = raw.replace('\r\n', '\n')

if 'SpeedKnots' in s:
    print('already')
else:
    a = '        public double? YawRad { get; set; }'
    s = s.replace(a, a + '\n\n        public double? SpeedKnots { get; set; }\n        public double? HeadingDeg { get; set; }', 1)
    old = '''            var ships = new List<ProbeShip>();
            if (node["players"] is JsonArray rows)
            {
                foreach (var r in rows)
                    if (r is JsonObject ro) ships.Add(ParseShip(ro, posMap));
            }'''
    new = '''            var motionMap = new Dictionary<long, (double V, double Hdg)>();
            if (node["motion"] is JsonArray motionArr)
            {
                foreach (var m in motionArr)
                {
                    if (m is not JsonObject mo) continue;
                    var id = Long(mo["id"]); var v = Num(mo["v"]); var hdg = Num(mo["hdg"]);
                    if (id is null or 0 || v == null || hdg == null) continue;
                    motionMap[id.Value] = (v.Value, hdg.Value);
                }
            }

            var ships = new List<ProbeShip>();
            if (node["players"] is JsonArray rows)
            {
                foreach (var r in rows)
                {
                    if (r is not JsonObject ro) continue;
                    var ship = ParseShip(ro, posMap);
                    if (motionMap.TryGetValue(ship.VehicleId, out var mv))
                    {
                        ship.SpeedKnots = mv.V;
                        ship.HeadingDeg = mv.Hdg;
                    }
                    ships.Add(ship);
                }
            }'''
    assert old in s, 'block missing'
    s = s.replace(old, new, 1)
    if crlf:
        s = s.replace('\n', '\r\n')
    io.open(P, 'w', encoding='utf-8-sig', newline='').write(s)
    print('restored')
