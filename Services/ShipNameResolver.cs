using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;

namespace WoWSBattleAssistant.Services;

/// <summary>
/// 舰船显示名解析器：把"内部代号 / 全局舰船 id / 英文名"统一解析成**游戏里显示的中文名**。
///
/// 【为什么需要它】
/// 探针模组给的 <c>shipConfig.name</c> 是**内部名**（如 <c>PASB209_Delaware</c>），
/// 旧模组给的 <c>shipInternal</c> 也是同一形态（<c>PRSS508_S_189</c>）；
/// 而知识库 <c>wows_ships_data_latest.json</c> 里只有**中文名**（特拉华）和 <c>ship_id</c>，
/// **没有内部名字段**，也**没有英文名**——所以：
///   · 按中文名查（ShipDatabase.TryGetShip）必然查不到 "Delaware"；
///   · 按 shipId 查得通，但探针给的是**本局 vehicle id**，不是全局舰船 id；
/// 结果就是气泡里出现 "Delaware" 这种英文名，甚至直接把内部名甩给玩家。
///
/// 【数据从哪来】
/// <c>Tools/ship_name_map.json</c>（由 Tools/_tmp_build_ship_map.py 离线生成）：
///   · 键空间来自 <c>Tools/_gamedata/data/ships.json</c>（游戏客户端抽出，1220 艘）：
///       全局舰船 id → {index: "PASB209", name: "PASB209_Delaware", level, species}
///   · 中文名/舰种/等级来自 360 知识库与 ship_names_zh.json；
///   · 英文显示名来自 <c>Tools/_gamedata/data/ship_names.json</c>。
/// 交叉验证：30 局回放中"己方内部名 → shipId"与回放 header 的 shipGlobalId **30/30 完全一致**。
///
/// 【线程模型】
/// <see cref="Load"/> 首次调用时构建索引（加锁、幂等）；之后所有字典只读，可被任意线程并发查询。
/// </summary>
public static class ShipNameResolver
{
    /// <summary>一条映射记录。</summary>
    private sealed class Entry
    {
        public string Internal = "";
        public long ShipId;
        public string? Zh;
        public string? En;
        public string? Index;
        public string? Type;
        public int Tier;

        /// <summary>最优显示名：中文名 → 英文名 → 内部名。</summary>
        public string Best =>
            !string.IsNullOrWhiteSpace(Zh) ? Zh! :
            !string.IsNullOrWhiteSpace(En) ? En! : Internal;
    }

    // ---- 索引（Load 后只读）----
    private static readonly Dictionary<string, Entry> ByInternal = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, Entry> ByEnglish = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, Entry> ByIndex = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>去掉前缀后的短名（delaware）→ Entry；重名时值为 null，表示"有歧义，别猜"。</summary>
    private static readonly Dictionary<string, Entry?> ByShort = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>规范化全名（小写、只留字母数字）→ Entry。</summary>
    private static readonly Dictionary<string, Entry> ByNorm = new(StringComparer.OrdinalIgnoreCase);

    private static readonly Dictionary<string, Entry?> ByNormShort = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<long, Entry> ByShipId = new();

    // ---- 重名诊断 ----
    // PutUnique 遇到同名键会把该键置空（不猜），但"置空"本身对排障不可见，
    // 所以额外记一份名单：哪些名字因为有歧义而被放弃。
    private static readonly HashSet<string> AmbiguousKeys = new(StringComparer.OrdinalIgnoreCase);
    private static readonly List<string> AmbiguityLog = new();

    /// <summary>
    /// 有歧义（映射表里重名 ≥2 次）而被置空的键列表 —— 排障用。
    /// 这些名字不会解析出结果，宁可不显示中文名，也不张冠李戴。
    /// </summary>
    public static IReadOnlyList<string> Ambiguities
    {
        get { lock (Gate) return AmbiguityLog.ToArray(); }
    }

    private static readonly object Gate = new();
    private static volatile bool _loaded;
    private static bool _loadTried;
    private static string? _loadError;

    /// <summary>是否已成功加载映射表（false 时 <see cref="Resolve"/> 只做降级显示）。</summary>
    public static bool IsLoaded => _loaded;

    /// <summary>
    /// 读取并索引 <c>Tools/ship_name_map.json</c>。
    /// 幂等：重复调用只有第一次真正读盘。任何异常都吞掉（只写一条日志），绝不抛给调用方。
    /// </summary>
    public static void Load()
    {
        if (_loadTried) return;
        lock (Gate)
        {
            if (_loadTried) return;
            _loadTried = true;
            try
            {
                var path = FindMapPath();
                if (path == null)
                {
                    _loadError = "未找到 Tools/ship_name_map.json";
                    AppLog.Warn("舰船名映射未加载：" + _loadError + "（显示名会退回内部名）");
                    return;
                }

                using var doc = JsonDocument.Parse(File.ReadAllText(path, Encoding.UTF8));
                var root = doc.RootElement;

                // 1) 主索引：byInternalName（内部名 → 中文名/英文名/船 id/等级/舰种）
                if (root.TryGetProperty("byInternalName", out var bin) &&
                    bin.ValueKind == JsonValueKind.Object)
                {
                    foreach (var kv in bin.EnumerateObject())
                    {
                        if (kv.Value.ValueKind != JsonValueKind.Object) continue;
                        var e = new Entry
                        {
                            Internal = kv.Name,
                            ShipId = ReadLong(kv.Value, "shipId") ?? 0,
                            Zh = ReadString(kv.Value, "zh"),
                            En = ReadString(kv.Value, "en"),
                            Index = ReadString(kv.Value, "index"),
                            Type = ReadString(kv.Value, "type"),
                            Tier = (int)(ReadLong(kv.Value, "tier") ?? 0),
                        };
                        ByInternal[kv.Name] = e;
                        if (!string.IsNullOrWhiteSpace(e.Index))
                            PutUnique(ByIndex, e.Index!, e);
                        if (!string.IsNullOrWhiteSpace(e.En))
                            PutUnique(ByEnglish, e.En!, e);

                        // 短名（Delaware）：只在"唯一"时可用；重名放 null，宁可查不到也不能张冠李戴
                        var shortName = ShortOf(e.Internal);
                        if (shortName != null)
                        {
                            if (ByShort.ContainsKey(shortName))
                                ByShort[shortName] = null;
                            else
                                ByShort[shortName] = e;
                            var ns = Norm(shortName);
                            if (ns.Length > 0)
                            {
                                if (ByNormShort.ContainsKey(ns))
                                    ByNormShort[ns] = null;
                                else
                                    ByNormShort[ns] = e;
                            }
                        }
                        var nk = Norm(e.Internal);
                        if (nk.Length > 0) PutUnique(ByNorm, nk, e);
                    }
                }

                // 2) byShipId（id → 中文名/内部名）：补上 byInternalName 里没覆盖到的 id
                if (root.TryGetProperty("byShipId", out var bsid) &&
                    bsid.ValueKind == JsonValueKind.Object)
                {
                    foreach (var kv in bsid.EnumerateObject())
                    {
                        if (kv.Value.ValueKind != JsonValueKind.Object) continue;
                        if (!long.TryParse(kv.Name, out var id) || id <= 0) continue;
                        if (ByShipId.ContainsKey(id)) continue;
                        ByShipId[id] = new Entry
                        {
                            ShipId = id,
                            Internal = ReadString(kv.Value, "internal") ?? "",
                            Zh = ReadString(kv.Value, "zh"),
                            En = ReadString(kv.Value, "en"),
                            Type = ReadString(kv.Value, "type"),
                            Tier = (int)(ReadLong(kv.Value, "tier") ?? 0),
                        };
                    }
                }

                // 3) 内部名索引补全 id → Entry（byShipId 里带的 internal 也要能按内部名命中）
                foreach (var e in ByShipId.Values)
                {
                    if (!string.IsNullOrEmpty(e.Internal) && !ByInternal.ContainsKey(e.Internal))
                        ByInternal[e.Internal] = e;
                }

                _loaded = ByInternal.Count > 0 || ByShipId.Count > 0;

                // 重名诊断：这些键已被置空，解析器会跳过它们（不再"猜一个"）
                if (AmbiguityLog.Count > 0)
                {
                    var sample = new StringBuilder();
                    int shown = Math.Min(8, AmbiguityLog.Count);
                    for (int i = 0; i < shown; i++)
                    {
                        if (i > 0) sample.Append('、');
                        sample.Append(AmbiguityLog[i]);
                    }
                    AppLog.Info($"舰船名映射：{AmbiguityLog.Count} 个键因重名被置空（不猜）"
                                + $"（示例：{sample}{(AmbiguityLog.Count > shown ? "…" : "")}）");
                }

                if (!_loaded)
                {
                    _loadError = "映射表为空";
                    AppLog.Warn("舰船名映射为空：" + path);
                }
            }
            catch (Exception ex)
            {
                _loaded = false;
                _loadError = ex.Message;
                try { AppLog.Warn("加载舰船名映射失败: " + ex.Message); } catch { }
            }
        }
    }

    /// <summary>
    /// 解析成中文显示名。**永不抛异常、永不返回 null**。
    /// </summary>
    /// <param name="internalNameOrAny">内部名/英文名/任意可读名（探针 shipConfig.name、旧模组 shipInternal 都行）</param>
    /// <param name="shipId">全局舰船 id（有就最准；探针的 vehicle id 不要传进来）</param>
    /// <param name="fallbackZh">前面都查不到时用的中文名（通常是已有的中文显示名）</param>
    /// <remarks>
    /// 匹配优先级（每一步失败才走下一步，全部是"确定性查表"，不做模糊猜测）：
    ///   1. shipId 精确查表 —— 唯一的无歧义键，优先；
    ///   2. 内部名原文精确查（PASB209_Delaware）；
    ///   3. 去掉内部名前缀后再查（Delaware），并支持用前缀代号（PASB209）反查；
    ///   4. 英文显示名查（ships.json 的英文名，如 "Delaware" / "S-189"）；
    ///   5. 规范化后查（小写、去掉 _ / - / 空格等所有非字母数字：pasb209delaware）；
    ///   6. 调用方给的 fallbackZh；
    ///   7. 最后把内部名清洗成可读形态（PASB209_Delaware → Delaware），保证不是空串或纯代号。
    /// 第 3 步的"短名"若在映射表里有多艘同名（45 个，如 cleveland），则**跳过**该步，避免张冠李戴。
    /// </remarks>
    public static string Resolve(string? internalNameOrAny, long? shipId, string? fallbackZh)
    {
        try
        {
            Load();

            // 1) shipId：最可靠的键
            if (shipId is long sid && sid > 0 && ByShipId.TryGetValue(sid, out var byId) &&
                !string.IsNullOrWhiteSpace(byId.Best))
                return byId.Best;

            var raw = internalNameOrAny?.Trim();
            if (!string.IsNullOrEmpty(raw))
            {
                // 2) 内部名原文
                if (ByInternal.TryGetValue(raw, out var e1) && !string.IsNullOrWhiteSpace(e1.Best))
                    return e1.Best;

                // 3a) 前缀代号（PASB209）反查
                if (ByIndex.TryGetValue(raw, out var e2) && !string.IsNullOrWhiteSpace(e2.Best))
                    return e2.Best;

                // 3b) 去掉前缀后的短名（Delaware / S_189）
                var shortName = ShortOf(raw);
                if (shortName != null &&
                    ByShort.TryGetValue(shortName, out var e3) && e3 != null &&
                    !string.IsNullOrWhiteSpace(e3.Best))
                    return e3.Best;

                // 4) 英文显示名
                if (ByEnglish.TryGetValue(raw, out var e4) && !string.IsNullOrWhiteSpace(e4.Best))
                    return e4.Best;

                // 5) 规范化后再查（兼容大小写/分隔符差异：pasb209_delaware / PRSS508-S-189）
                var nk = Norm(raw);
                if (nk.Length > 0)
                {
                    if (ByNorm.TryGetValue(nk, out var e5) && !string.IsNullOrWhiteSpace(e5.Best))
                        return e5.Best;
                    if (!string.IsNullOrEmpty(shortName))
                    {
                        var nsk = Norm(shortName);
                        if (nsk.Length > 0 && ByNormShort.TryGetValue(nsk, out var e6) &&
                            e6 != null && !string.IsNullOrWhiteSpace(e6.Best))
                            return e6.Best;
                    }
                }
            }

            // 6) 调用方已有的中文名
            if (!string.IsNullOrWhiteSpace(fallbackZh))
                return fallbackZh!.Trim();

            // 7) 退化：把内部名清洗成人能读的样子（绝不返回 null）
            if (!string.IsNullOrEmpty(raw)) return Prettify(raw);

            return "";
        }
        catch
        {
            // 解析器是"锦上添花"的显示层，任何异常都不该影响战场数据链路
            if (!string.IsNullOrWhiteSpace(fallbackZh)) return fallbackZh!.Trim();
            return internalNameOrAny?.Trim() ?? "";
        }
    }

    // ================================================================ 内部工具

    /// <summary>按优先级找映射表：程序目录 → 工程根目录（开发期）→ 当前工作目录。</summary>
    private static string? FindMapPath()
    {
        var candidates = new[]
        {
            Path.Combine(AppContext.BaseDirectory, "Tools", "ship_name_map.json"),
            // 开发期：bin/Debug/net10.0-.../ 往上三级就是工程根
            Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "Tools", "ship_name_map.json")),
            Path.Combine(Environment.CurrentDirectory, "Tools", "ship_name_map.json"),
        };
        foreach (var p in candidates)
        {
            try
            {
                if (File.Exists(p)) return p;
            }
            catch { /* 非法路径忽略 */ }
        }
        return null;
    }

    /// <summary>取内部名里前缀之后的部分："PASB209_Delaware" → "Delaware"。</summary>
    /// <remarks>
    /// 只有"前缀看起来像代号"（长度 ≥ 5 且含数字，如 PASB209/PRSS508）才切；
    /// 否则 "S-189" 这类本身就是显示名的会被误切成 "189"。
    /// </remarks>
    private static string? ShortOf(string raw)
    {
        if (string.IsNullOrEmpty(raw)) return null;
        int i = raw.IndexOf('_');
        int j = raw.IndexOf('-');
        if (i < 0 || (j >= 0 && j < i)) i = j;
        if (i <= 0 || i + 1 >= raw.Length) return null;
        var head = raw[..i];
        bool looksLikeCode = head.Length >= 5;
        if (looksLikeCode)
        {
            bool hasDigit = false;
            foreach (var ch in head)
            {
                if (char.IsDigit(ch)) { hasDigit = true; break; }
            }
            looksLikeCode = hasDigit;
        }
        return looksLikeCode ? raw[(i + 1)..] : null;
    }

    /// <summary>规范化：小写 + 只保留字母/数字（去掉 _ - 空格 点等一切分隔符）。</summary>
    private static string Norm(string raw)
    {
        if (string.IsNullOrEmpty(raw)) return "";
        var sb = new StringBuilder(raw.Length);
        foreach (var ch in raw)
        {
            if (char.IsLetterOrDigit(ch)) sb.Append(char.ToLowerInvariant(ch));
        }
        return sb.ToString();
    }

    /// <summary>把内部名清洗成可读形态："PASB209_Delaware" → "Delaware"。</summary>
    private static string Prettify(string raw)
    {
        var s = raw.Trim();
        var shortName = ShortOf(s);
        if (shortName != null) s = shortName;
        return s.Replace('_', ' ').Replace('-', ' ').Trim();
    }

    /// <summary>
    /// 只在键唯一时写入；第二次出现说明有重名，删掉并标记为"有歧义"。
    ///
    /// 旧实现是 `if (存在) 删除; else 写入;` —— 第三次同名又会走"写入"分支，
    /// 于是奇数个重名最后会留下一个"看起来唯一、其实是随机的"条目。
    /// 现在重名一旦确认就进 <see cref="AmbiguousKeys"/>，之后再出现几次都**不再写回**，
    /// 名字进 <see cref="Ambiguities"/> 诊断列表，解析时自然查不到（宁可不猜）。
    /// </summary>
    private static void PutUnique(Dictionary<string, Entry> map, string key, Entry value)
    {
        if (AmbiguousKeys.Contains(key)) return;   // 已确认重名：后续一律不写回
        if (map.Remove(key))
        {
            AmbiguousKeys.Add(key);
            if (!AmbiguityLog.Contains(key)) AmbiguityLog.Add(key);
            return;
        }
        map[key] = value;
    }

    private static string? ReadString(JsonElement obj, string name)
    {
        if (obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String)
        {
            var s = v.GetString();
            return string.IsNullOrWhiteSpace(s) ? null : s!.Trim();
        }
        return null;
    }

    private static long? ReadLong(JsonElement obj, string name)
    {
        if (!obj.TryGetProperty(name, out var v)) return null;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var l)) return l;
        if (v.ValueKind == JsonValueKind.String && long.TryParse(v.GetString(), out var s)) return s;
        return null;
    }
}
