using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using WoWSBattleAssistant.Services.AI.Sessions;

namespace WoWSBattleAssistant.Services.AI;

/// <summary>
/// 把探针 WowsBAProbe 的只读实时数据包装成 <see cref="IAiBattleDataProvider"/>。
///
/// 这里只做“数据翻译”，不做任何输入注入；所有写操作仍然走 AiInputExecutor 的闸门。
/// </summary>
public sealed class ProbeBattleDataProvider : IAiBattleDataProvider
{
    private readonly ProbeDataMonitor _probe;
    private readonly ShipDatabase _database;
    private readonly Func<string?> _mapName;
    private readonly Func<DateTime?>? _battleStart;

    public ProbeBattleDataProvider(
        ProbeDataMonitor probe,
        ShipDatabase database,
        Func<string?> mapName,
        Func<DateTime?>? battleStart = null)
    {
        _probe = probe ?? throw new ArgumentNullException(nameof(probe));
        _database = database ?? throw new ArgumentNullException(nameof(database));
        _mapName = mapName ?? (() => null);
        _battleStart = battleStart;
    }

    public BattleSnapshot GetSnapshot()
    {
        try
        {
            var me = _probe.Me;
            if (!_probe.HasLiveData || me == null || !me.IsAlive)
                return BattleSnapshot.NotInBattle;

            var mapName = _mapName();
            var selfPos = ToPosition(me, mapName);
            var enemies = _probe.EnemyShips
                .Where(s => s.IsAlive)
                .Select(s => ToShip(s, me, mapName))
                .ToList();

            var allies = _probe.Ships
                .Where(s => !s.IsOwn && s.IsAlive
                            && me.TeamIdNullable.HasValue
                            && s.TeamIdNullable == me.TeamIdNullable)
                .Select(s => ToShip(s, me, mapName))
                .ToList();

            var (battleText, battleSeconds) = BuildBattleTime();

            return new BattleSnapshot
            {
                InBattle = true,
                MapName = mapName,
                BattleTime = battleText,
                BattleTimeSeconds = battleSeconds,
                MyShip = ToShip(me, me, mapName, isSelf: true),
                Enemies = enemies,
                Allies = allies,
                SelfPos = selfPos,
                Visibility = new VisibilitySnapshot
                {
                    SelfSpotted = me.Visible,
                    SpottedEnemies = enemies.Count(e => e.IsSpotted == true),
                },
                DataAgeSeconds = (DateTime.Now - _probe.LastUpdate).TotalSeconds,
            };
        }
        catch (Exception ex)
        {
            AppLog.Warn("ProbeBattleDataProvider 取快照失败: " + ex.Message);
            return BattleSnapshot.NotInBattle;
        }
    }

    public JsonObject? GetMapInfo()
    {
        try
        {
            var mapName = _mapName();
            var me = _probe.Me;
            var obj = new JsonObject
            {
                ["map_name"] = mapName,
                ["space_size_m"] = TerrainMaskService.GetSpaceSizeMeters(mapName),
                ["terrain_available"] = TerrainMaskService.IsAvailable,
                ["terrain_map_count"] = TerrainMaskService.MapCount,
                ["in_battle"] = _probe.HasLiveData,
            };

            if (me != null)
            {
                var mapX = me.MapX;
                var mapY = me.MapY;
                var world = ToPosition(me, mapName);
                obj["self"] = new JsonObject
                {
                    ["map_x"] = mapX,
                    ["map_y"] = mapY,
                    ["world_x_m"] = world?.X,
                    ["world_z_m"] = world?.Z,
                    ["heading_deg"] = me.HeadingDeg,
                    ["speed_knots"] = me.SpeedKnots,
                };
            }

            return obj;
        }
        catch (Exception ex)
        {
            AppLog.Warn("ProbeBattleDataProvider 取地图信息失败: " + ex.Message);
            return null;
        }
    }

    public JsonObject? GetShipInfo()
    {
        try
        {
            var me = _probe.Me;
            if (me == null || me.VehicleId == 0) return null;
            return _database.TryGetByShipId(me.VehicleId);
        }
        catch (Exception ex)
        {
            AppLog.Warn("ProbeBattleDataProvider 取本舰参数失败: " + ex.Message);
            return null;
        }
    }

    /// <summary>按攻击者累计“谁在打我/队友”。探针的 RecentEvents 是伤害事件。</summary>
    public JsonObject? GetDamageSources()
    {
        try
        {
            var me = _probe.Me;
            if (me == null) return null;

            var myIds = new HashSet<long>();
            if (me.VehicleId != 0) myIds.Add(me.VehicleId);
            if (me.TeamIdNullable.HasValue)
            {
                foreach (var s in _probe.Ships)
                    if (s.TeamIdNullable == me.TeamIdNullable && s.VehicleId != 0)
                        myIds.Add(s.VehicleId);
            }

            var names = _probe.Ships
                .Where(s => s.VehicleId != 0)
                .GroupBy(s => s.VehicleId)
                .ToDictionary(g => g.Key, g => g.First().Name ?? g.First().ShipName ?? $"舰船{g.Key}");

            var rows = _probe.RecentEvents
                .Where(e => myIds.Contains(e.Victim))
                .GroupBy(e => e.Shooter)
                .Select(g => new
                {
                    attacker_id = g.Key,
                    attacker = names.TryGetValue(g.Key, out var n) ? n : $"未知({g.Key})",
                    damage = Math.Round(g.Sum(x => x.Damage), 0),
                    hits = g.Count(),
                })
                .OrderByDescending(x => x.damage)
                .ToList();

            return new JsonObject
            {
                ["source"] = "probe_recent_events",
                ["note"] = "按攻击者累计；只包含探针已记录的事件，不等同于结算面板。",
                ["attackers"] = JsonSerializer.SerializeToNode(rows),
            };
        }
        catch (Exception ex)
        {
            AppLog.Warn("ProbeBattleDataProvider 取伤害来源失败: " + ex.Message);
            return null;
        }
    }

    private ShipSnapshot ToShip(ProbeDataMonitor.ProbeShip s, ProbeDataMonitor.ProbeShip me,
        string? mapName, bool isSelf = false)
    {
        var shipType = s.VehicleId != 0 ? _database.GetShipType(s.VehicleId) : "未知";
        var tier = s.Level;
        if (!tier.HasValue && s.VehicleId != 0)
        {
            var t = _database.GetShipTier(s.VehicleId);
            if (t > 0) tier = t;
        }

        var name = s.ShipName;
        if (string.IsNullOrWhiteSpace(name) && s.VehicleId != 0)
        {
            var dbName = _database.GetShipDisplayName(s.VehicleId);
            if (!dbName.StartsWith("未知舰船", StringComparison.Ordinal))
                name = dbName;
        }
        if (string.IsNullOrWhiteSpace(name)) name = s.Name;

        var hpPct = s.HealthPercentOrNull is double p ? p * 100.0 : (double?)null;
        var selfPos = ToPosition(me, mapName);
        var pos = ToPosition(s, mapName);
        var bearing = isSelf ? 0 : BearingDeg(selfPos, pos);
        var distance = s.DistanceMeters;
        if (!distance.HasValue && selfPos != null && pos != null)
            distance = Math.Sqrt(Math.Pow(pos.X - selfPos.X, 2) + Math.Pow(pos.Z - selfPos.Z, 2));

        return new ShipSnapshot
        {
            VehicleId = s.VehicleId,
            Name = name,
            ShipType = shipType,
            Tier = tier,
            IsAlive = s.IsAlive,
            Hp = s.Health,
            MaxHp = s.MaxHealth,
            HpPercent = hpPct,
            DistanceMeters = distance,
            BearingDeg = bearing,
            HeadingDeg = s.HeadingDeg,
            SpeedKnots = s.SpeedKnots,
            IsSpotted = s.Visible,
        };
    }

    private (string? Text, int? Seconds) BuildBattleTime()
    {
        try
        {
            var start = _battleStart?.Invoke();
            if (!start.HasValue) return (null, null);

            const int totalSeconds = 20 * 60;
            var remaining = totalSeconds - (DateTime.Now - start.Value).TotalSeconds;
            remaining = Math.Clamp(remaining, 0, totalSeconds);
            var ts = TimeSpan.FromSeconds(remaining);
            return ($"剩 {ts.Minutes:00}:{ts.Seconds:00}", (int)remaining);
        }
        catch
        {
            return (null, null);
        }
    }

    private static PositionSnapshot? ToPosition(ProbeDataMonitor.ProbeShip s, string? mapName)
    {
        if (s.WorldX is double wx && s.WorldZ is double wz)
            return new PositionSnapshot
            {
                X = wx * ProbeDataMonitor.MetersPerUnit,
                Z = wz * ProbeDataMonitor.MetersPerUnit,
            };

        if (s.MapX is double mx && s.MapY is double my)
        {
            var span = TerrainMaskService.GetSpaceSizeMeters(mapName);
            if (span > 0)
                return new PositionSnapshot
                {
                    X = (mx - 0.5) * span,
                    Z = (0.5 - my) * span,
                };
        }

        return null;
    }

    private static double? BearingDeg(PositionSnapshot? from, PositionSnapshot? to)
    {
        if (from == null || to == null) return null;
        var dx = to.X - from.X;
        var dz = to.Z - from.Z;
        if (Math.Abs(dx) < 0.01 && Math.Abs(dz) < 0.01) return 0;
        var deg = Math.Atan2(dx, dz) * 180.0 / Math.PI; // 0=北，90=东
        if (deg < 0) deg += 360;
        return deg;
    }
}
