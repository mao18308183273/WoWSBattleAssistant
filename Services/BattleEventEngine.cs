using System;
using System.Collections.Generic;
using System.Linq;
using WoWSBattleAssistant.Models;

namespace WoWSBattleAssistant.Services;

/// <summary>
/// 战斗事件引擎 —— 「AI 主动提出内容」的本地闸门。
///
/// 【为什么需要本地闸门，而不是让 AI 自由发挥】
/// 每帧都问一次 AI 既贵又慢（网页版一次 5~20 秒），而且 AI 对"什么才算值得说"没有稳定标准，
/// 实测会把"敌人正在移动"也当成大事播报，三局之后用户就会关掉语音。
/// 所以分工是：
///   · 本地代码负责**判定"现在有没有值得说的事"**（全部用游戏权威数据，零误判成本）；
///   · AI 只负责**把已判定的事件翻译成人话 + 补一句战术含义**（一次调用，输出 2~3 句）。
/// 这样调用频率从"每秒一次"降到"每局十几次"，且每条都是真事件。
///
/// 【数据来源（重要：对局中拿不到回放，2026-10-24 实测确认）】
/// 游戏只在战斗结束后才把 temp.wowsreplay 改名落盘，对局中该文件不存在，
/// 所以 LiveReplayMonitor / LiveAimMonitor 只能用于**局后复盘**。
/// 对局中的实时数据只能来自官方 ModsAPI 模组（ModDataMonitor）：
///   · players.json  → 权威 teamId / isBot / isAlive / maxHealth / 全局船Id
///   · events.jsonl  → 缎带 / 炮弹（shooterId/victimId/damage/flags）/ 成就 / SFM
///   · state.json    → 双方「存活舰血上限合计」/ 存活数 / 个人累计
/// 因此本引擎只依赖 ModDataMonitor，不依赖回放流。
///
/// 【重要：这里的"战力"不是真实剩余血量】
/// 模组能拿到的只有 maxHealth（血量上限）和 isAlive，**拿不到任何人的当前血量**。
/// 所以 state.json 的 teamHP 实际含义是「存活舰的血量上限之和」，
/// 比率 = 存活舰满血当量 / 全队满血当量 ≈ 还能打的力量占比。
/// 它反映"还剩几艘船"，**不反映各舰掉了多少血**。
/// 别再把它当成"我方剩余血量百分比"——那会让 AI 得出错误结论。
/// </summary>
public sealed class BattleEventEngine
{
    /// <summary>
    /// 同类事件的最短间隔（秒），键是**事件本身的细分类**而不是粗粒度枚举。
    ///
    /// 旧实现按 <see cref="BattleEventKind"/> 分键，于是"起火/进水"共用 StatusChanged、
    /// "击毁/核心区/点火"共用 Achievement、"主炮被毁/鱼雷管被毁"共用 ModuleDestroyed ——
    /// 同一帧只报第一个，而 Snapshot 已经更新，下一次再也不会报第二个，整局丢失。
    /// 现在键细化到具体事件（StatusChanged:Fire / Achievement:Kill / …）。
    /// </summary>
    private readonly Dictionary<string, DateTime> _lastFired = new();

    /// <summary>上一帧的快照（用于做差分，而不是每帧重新判断）。</summary>
    private Snapshot? _prev;

    /// <summary>单次最多播报几条（多了会打断玩家）。</summary>
    private const int MaxPerEvaluate = 2;

    /// <summary>对局开始时刻（用于节奏类提醒）。</summary>
    public DateTime BattleStart { get; set; } = DateTime.MinValue;

    /// <summary>对局时长上限（秒）。0 表示未知。</summary>
    public int Duration { get; set; }

    /// <summary>
    /// 模组导出「主炮/鱼雷管被毁累计次数」的接入点。
    ///
    /// 为什么要有这个：模组缎带表里只有笼统的 `4:'部件损毁'`，没有"主炮被毁/鱼雷管被毁"，
    /// 真实信息在 shell 事件的 flags 里（128=主炮被毁，256=鱼雷管被毁）。
    /// 模组侧现在已经把 flags 计数导出为
    /// <see cref="ModDataMonitor.MainGunDestroyedCount"/> / <see cref="ModDataMonitor.TorpedoTubesDestroyedCount"/>，
    /// 本引擎直接读这两个属性；若以后换了数据源，接线方也可以用这个钩子覆盖读取逻辑。
    /// </summary>
    public static Func<ModDataMonitor, ModuleDamageCounts?>? ModuleDamageCountsProvider { get; set; }

    /// <summary>模组导出的部件被毁累计次数。</summary>
    public readonly record struct ModuleDamageCounts(long MainGunDestroyed, long TorpedoTubesDestroyed);

    private static bool _moduleCountsReadFailedLogged;

    /// <summary>重置（新对局时调用）。</summary>
    public void Reset()
    {
        // ⚠ 全部清空，不能只清 _lastFired：
        //   · _damageWindow 留着上一局的累计承伤，新局第一拍会算出一个巨大的"窗口伤害"，
        //     直接误报被集火；
        //   · 冷却时间戳跨局继承，会让新局开局几分钟内一条事件都不报。
        _lastFired.Clear();
        _damageWindow.Clear();
        _prev = null;
        _moduleCountsReadFailedLogged = false;
    }

    /// <summary>
    /// 喂入一帧数据，返回本帧值得播报的事件（已按优先级排序，通常 0~2 条）。
    /// 纯函数式：同样的输入给同样的输出，不依赖调用频率。
    /// </summary>
    public List<BattleEvent> Evaluate(ModDataMonitor mod, DateTime now)
    {
        var candidates = new List<Candidate>();
        try
        {
            var cur = BuildSnapshot(mod, now);
            if (cur == null) return new List<BattleEvent>();

            // ---- 事件 1：我方/敌方有舰船阵亡（花名册存活差分）----
            DetectDeaths(cur, candidates);

            // ---- 事件 2：我被集火（单位时间内承受伤害陡增）----
            DetectFocusFire(cur, now, candidates);

            // ---- 事件 3：我被打出关键状态（主炮被毁/鱼雷管被毁/起火/进水）----
            DetectModuleDamage(cur, candidates);

            // ---- 事件 4：我拿到关键成果（核心区/击毁/点火）----
            DetectMyAchievement(cur, candidates);

            // ---- 事件 5：我方总血量跌破关键档位（劣势预警）----
            DetectTeamHpDrop(cur, candidates);

            // ---- 事件 6：整局节奏（最后 2 分钟）----
            DetectBattleRhythm(cur, now, candidates);

            _prev = cur;
        }
        catch (Exception ex)
        {
            AppLog.Warn("战斗事件引擎异常（已忽略，不影响主流程）: " + ex.Message);
            return new List<BattleEvent>();
        }

        // 【关键顺序】先收集、后统一节流 + Take。
        // 旧实现是"边判断边 CanFire"：CanFire 一进来就把时间戳写掉，
        // 哪怕这条事件随后被 Take(2) 丢掉（或同类事件先占了名额），
        // 时间戳也已经消耗 —— 下一次要等满冷却，等于整局丢失。
        // 现在只有**真正入列**的事件才写时间戳。
        var picked = new List<Candidate>();
        foreach (var c in candidates.OrderByDescending(c => c.Event.Priority))
        {
            if (picked.Count >= MaxPerEvaluate) break;
            if (!CanFire(c.Key, now, c.MinGapSec)) continue;
            picked.Add(c);
        }

        foreach (var c in picked) _lastFired[c.Key] = now;
        return picked.Select(c => c.Event).ToList();
    }

    // ================================================================ 各事件检测

    private void DetectDeaths(Snapshot cur, List<Candidate> candidates)
    {
        if (_prev == null) return;
        foreach (var kv in cur.Roster)
        {
            var (eid, state) = (kv.Key, kv.Value);
            var (alive, name, isEnemy, isMe) = state;
            if (!_prev.Roster.TryGetValue(eid, out var p)) continue;
            if (!p.Alive || alive) continue;

            // 每条阵亡用 entityId 做键：同帧两艘船一起沉，两条都能报（不再互相顶掉）。
            string key = $"ShipSunk:{eid}";
            if (isMe)
            {
                Add(candidates, key, 4, new BattleEvent(
                    Kind: BattleEventKind.ShipSunk,
                    Priority: 100,
                    Title: "我被击沉",
                    Detail: $"{name} 已被击沉",
                    Hint: "本局已结束或进入观察模式，趁等待时回想这局的走位与接敌选择"));
            }
            else if (isEnemy)
            {
                Add(candidates, key, 4, new BattleEvent(
                    Kind: BattleEventKind.ShipSunk,
                    Priority: 80,
                    Title: "敌方被击沉",
                    Detail: $"{name} 已被击沉",
                    Hint: "人数优势变化，可适度前压或转火下一优先目标"));
            }
            else
            {
                Add(candidates, key, 4, new BattleEvent(
                    Kind: BattleEventKind.ShipSunk,
                    Priority: 85,
                    Title: "队友阵亡",
                    Detail: $"{name} 已被击沉",
                    Hint: "防线出现缺口，注意收缩与补位，别去堵缺口"));
            }
        }
    }

    /// <summary>
    /// 滑动窗口内的伤害样本（时间戳, 累计承伤）。用来算"最近 N 秒承受了多少"。
    /// 为什么需要它：Evaluate 每 1.5 秒调一次，如果只拿"这一拍增量"判定，
    /// 要 1.5 秒内掉 3000+ 血才触发 —— 实战几乎不可能，优先级最高的"被集火"
    /// 会长期静默。改成 8 秒窗口后才符合"短时间内承受大量伤害"的本意。
    /// </summary>
    private readonly Queue<(DateTime At, double Total)> _damageWindow = new();
    private const double FocusWindowSeconds = 8.0;

    /// <summary>集火阈值：纯百分比（占我自己血量上限），再叠一个最小绝对值。</summary>
    private const double FocusDamagePct = 0.08;
    private const double FocusMinDamage = 1500;

    /// <summary>血量上限未知时的固定百分比基准（假设一条 10000 血的船）。</summary>
    private const double AssumedMaxHealth = 10000;

    private void DetectFocusFire(Snapshot cur, DateTime now, List<Candidate> candidates)
    {
        if (_prev == null) return;

        // 维护窗口
        _damageWindow.Enqueue((now, cur.DamageTakenTotal));
        while (_damageWindow.Count > 0 &&
               (now - _damageWindow.Peek().At).TotalSeconds > FocusWindowSeconds)
            _damageWindow.Dequeue();

        double windowDamage = cur.DamageTakenTotal - _damageWindow.Peek().Total;

        // 阈值：纯百分比（8% 最大血量）+ 最小绝对 1500。
        // 旧实现是 Math.Max(3000, maxHealth*0.08) 再封顶 20000：
        // 20k 血的驱逐要掉 3000（15%）才报，100k 的战列掉 8000（8%）才报，
        // 同样的"被集火"在不同船上含义差 6 倍。
        // 现在 8% 对所有船一致，最小 1500 防止小船因为血量少而漏判。
        bool maxHpKnown = cur.MyMaxHealth > 0;
        double baselineHp = maxHpKnown ? cur.MyMaxHealth : AssumedMaxHealth;
        double threshold = Math.Max(FocusMinDamage, baselineHp * FocusDamagePct);
        if (windowDamage < threshold) return;

        var top = cur.TopDamageSources.Count > 0
            ? cur.TopDamageSources[0]
            : ((string Name, double Damage)?)null;
        string hpNote = maxHpKnown ? "" : "（我的血量上限未知，阈值按 10000 估算）";
        Add(candidates, "FocusFire", 25, new BattleEvent(
            Kind: BattleEventKind.FocusFire,
            Priority: 95,
            Title: "被集火",
            Detail: $"最近 {FocusWindowSeconds:0} 秒承受 {windowDamage:0} 点伤害{hpNote}" +
                    (top == null ? "" : $"（主要来自 {top.Value.Name} {top.Value.Damage:0}）"),
            Hint: "立刻转向/拉烟/利用岛屿断视角，别硬扛着换血"));
    }

    private void DetectModuleDamage(Snapshot cur, List<Candidate> candidates)
    {
        // 数据源已改成「模组导出的 shell flags 计数」（128=主炮被毁，256=鱼雷管被毁）。
        // 旧代码读 stats.Ribbon("主炮被毁") / stats.Ribbon("鱼雷管被毁")，
        // 但模组缎带表里根本没有这两个键（只有笼统的 4:'部件损毁'），计数恒 0 → 永不触发。
        // 计数拿不到时**直接降级静默**，绝不猜。
        if (!cur.ModuleCountsKnown) return;

        long gun = cur.MainGunDestroyedCount ?? 0;
        long torp = cur.TorpedoTubesDestroyedCount ?? 0;
        long prevGun = _prev?.MainGunDestroyedCount ?? 0;
        long prevTorp = _prev?.TorpedoTubesDestroyedCount ?? 0;

        // 用"增量"判定，不能用"状态位"：毁过一次就永远为真会每 60 秒重播一次。
        // 主炮与鱼雷管各自独立键，同帧都能报（旧代码第二个 if 前有 return，永远轮不到）。
        if (gun > prevGun)
        {
            Add(candidates, "ModuleDestroyed:MainGun", 60, new BattleEvent(
                Kind: BattleEventKind.ModuleDestroyed,
                Priority: 92,
                Title: "主炮被毁",
                Detail: $"本局主炮被毁 {gun} 次，当前火力受损",
                Hint: "失去火力输出，立刻转向脱离战线保命，别再想着换血"));
        }

        if (torp > prevTorp)
        {
            Add(candidates, "ModuleDestroyed:Torpedo", 60, new BattleEvent(
                Kind: BattleEventKind.ModuleDestroyed,
                Priority: 75,
                Title: "鱼雷管被毁",
                Detail: $"本局鱼雷管被毁 {torp} 次，当前雷击能力受损",
                Hint: "雷驱失去主要输出手段，改为用主炮与视野支援队友"));
        }

        // 起火/进水同样是"累计状态"，用增量判定"刚刚又起了一次"。
        long fires = cur.Fires;
        long floods = cur.Floods;
        if (fires > (_prev?.Fires ?? 0))
        {
            Add(candidates, "StatusChanged:Fire", 30, new BattleEvent(
                Kind: BattleEventKind.StatusChanged,
                Priority: 70,
                Title: "我起火了",
                Detail: "正在持续受到火焰伤害",
                Hint: "起火会持续掉血并更容易被发现，尽快转向让火自然熄灭"));
        }

        if (floods > (_prev?.Floods ?? 0))
        {
            Add(candidates, "StatusChanged:Flood", 30, new BattleEvent(
                Kind: BattleEventKind.StatusChanged,
                Priority: 72,
                Title: "我进水了",
                Detail: "正在持续受到进水伤害",
                Hint: "进水伤害高且持续，立刻转向并用损管处理，别继续露侧"));
        }
    }

    private void DetectMyAchievement(Snapshot cur, List<Candidate> candidates)
    {
        if (_prev == null) return;
        long dCit = cur.Citadels - _prev.Citadels;
        long dKill = cur.Kills - _prev.Kills;
        long dFire = cur.Fires - _prev.Fires;

        // 三个成果事件各自独立键 + 各自独立判断（旧代码共用一个键且每个分支都 return，
        // 一帧里击毁 + 核心区只报第一条，另一条整局丢失）。
        if (dKill >= 1)
        {
            Add(candidates, "Achievement:Kill", 20, new BattleEvent(
                Kind: BattleEventKind.Achievement,
                Priority: 78,
                Title: "完成击毁",
                Detail: $"本局累计击毁 {cur.Kills} 艘",
                Hint: "刚打完一轮，主炮需要装填，注意接下来的走位选择"));
        }

        if (dCit >= 3)
        {
            Add(candidates, "Achievement:Citadel", 20, new BattleEvent(
                Kind: BattleEventKind.Achievement,
                Priority: 60,
                Title: "连续击穿核心区",
                Detail: $"本轮新增 {dCit} 次核心区（累计 {cur.Citadels}）",
                Hint: "穿核心说明射击角度选得好，保持这个接敌姿态继续打"));
        }

        if (dFire >= 3)
        {
            Add(candidates, "Achievement:Fire", 20, new BattleEvent(
                Kind: BattleEventKind.Achievement,
                Priority: 55,
                Title: "连续点火",
                Detail: $"本轮新增 {dFire} 次起火（累计 {cur.Fires}）",
                Hint: "HE 压制有效，可继续用点火逼迫对手交损管或转向"));
        }
    }

    // 注意：这里的 ratio 是「存活舰血上限合计 / 全队血上限合计」，
    // 反映还在场上的舰船占比，**不是**剩余血量（模组拿不到当前血量）。
    // 文案必须写"战力/力量"，不能写"血量"，否则 AI 会误判局势。
    private void DetectTeamHpDrop(Snapshot cur, List<Candidate> candidates)
    {
        if (_prev == null) return;

        // 旧代码这里有一句 `if (cur.MyMaxHealth <= 0) return;`，
        // 而 MyMaxHealth 只是"我自己"的血量上限 —— 拿不到就整条劣势预警死掉，
        // 跟队伍战力比率毫无关系。现在删掉：比率只用队伍合计，缺我的上限也能算。
        double ratio = cur.TeamHp / (double)Math.Max(1, cur.TeamMaxHp);
        double prevRatio = _prev.TeamHp / (double)Math.Max(1, _prev.TeamMaxHp);
        string hpNote = cur.MyMaxHealth > 0 ? "" : "（我的血量上限未知，按队伍血上限当量估算）";

        foreach (var th in new[] { 0.5, 0.25 })
        {
            if (prevRatio <= th || ratio > th) continue;

            Add(candidates, $"TeamHpDrop:{th:0.00}", 120, new BattleEvent(
                Kind: BattleEventKind.TeamHpDrop,
                Priority: 68,
                Title: th == 0.5 ? "我方战力损失过半" : "我方进入残局",
                Detail: $"我方还能打的力量约 {ratio:P0}（存活 {cur.TeamAlive} 艘；按满血当量算，不含各舰实际掉血）{hpNote}",
                Hint: th == 0.5
                    ? "劣势开始显现，收拢防线靠岛屿与队友交叉火力，别单走"
                    : "进入残局，每一次交火都关键，优先保命再找机会"));
            return;
        }
    }

    private void DetectBattleRhythm(Snapshot cur, DateTime now, List<Candidate> candidates)
    {
        if (BattleStart == DateTime.MinValue || Duration <= 0) return;
        double elapsed = (now - BattleStart).TotalSeconds;
        double left = Duration - elapsed;
        if (left <= 120 && left > 0)
        {
            Add(candidates, "FinalPhase", 600, new BattleEvent(
                Kind: BattleEventKind.FinalPhase,
                Priority: 45,
                Title: "进入终局",
                Detail: $"还剩约 {left / 60:0.0} 分钟",
                Hint: "点数领先就控点保命，落后就该主动找机会换血"));
        }
    }

    // ================================================================ 快照构建

    private Snapshot? BuildSnapshot(ModDataMonitor mod, DateTime now)
    {
        var s = new Snapshot { At = now };
        var players = mod.Players;
        if (players == null || players.Count == 0) return null;

        int myTeam = players.FirstOrDefault(p => p.IsOwn)?.TeamId ?? 0;
        long teamHp = 0, teamMaxHp = 0, enemyHp = 0, enemyMaxHp = 0;
        int teamAlive = 0;

        foreach (var p in players)
        {
            bool mine = p.TeamId == myTeam;
            s.Roster[p.EntityId] = (p.Alive, p.Name, !mine, p.IsOwn);
            long hp = p.MaxHealth;
            if (mine)
            {
                teamMaxHp += hp;
                if (p.Alive) { teamAlive++; teamHp += hp; }
                if (p.IsOwn)
                {
                    s.MyMaxHealth = hp;
                    s.MyName = p.Name;
                }
            }
            else
            {
                enemyMaxHp += hp;
                if (p.Alive) enemyHp += hp;
            }
        }
        s.TeamHp = teamHp;
        s.TeamMaxHp = teamMaxHp;
        s.TeamAlive = teamAlive;
        s.EnemyHp = enemyHp;
        s.EnemyAlive = players.Count(p => p.TeamId != myTeam && p.Alive);

        // 逐舰伤害归属 + 缎带累计：走结构化接口，不再正则啃中文文本。
        // 旧做法一旦文案改动就静默失效，而且全角标点/半角空格差异会让正则匹配不上，
        // 结果是"被集火"这类最关键的告警悄悄不触发。
        var stats = mod.GetDamageStats();
        s.DamageTakenTotal = stats.TotalTaken;
        foreach (var e in stats.TakenFromSource) s.TopDamageSources.Add((e.Label, e.Damage));
        s.Citadels = stats.Ribbon("核心区");
        s.Kills = stats.Ribbon("击毁");
        s.Fires = stats.Ribbon("点火");
        s.Floods = stats.Ribbon("进水");
        s.Burning = s.Fires > 0;
        s.Flooding = s.Floods > 0;

        // 部件被毁：**不再读缎带**（缎带表没有"主炮被毁/鱼雷管被毁"这两个键）。
        // 读模组从 shell flags（128/256）导出的累计计数；读取失败就保持 null，
        // 检测端会降级静默，绝不猜。
        if (TryGetModuleDamageCounts(mod, out var mainGun, out var torp))
        {
            s.MainGunDestroyedCount = mainGun;
            s.TorpedoTubesDestroyedCount = torp;
        }
        else if (!_moduleCountsReadFailedLogged)
        {
            _moduleCountsReadFailedLogged = true;
            AppLog.Info("战斗事件引擎：模组部件被毁计数读取失败，主炮/鱼雷管被毁事件降级为不播报");
        }

        return s;
    }

    /// <summary>
    /// 读取「主炮/鱼雷管被毁累计次数」。
    /// 默认读模组导出的 <see cref="ModDataMonitor.MainGunDestroyedCount"/> /
    /// <see cref="ModDataMonitor.TorpedoTubesDestroyedCount"/>（shell flags 128/256），
    /// 接线方也可用 <see cref="ModuleDamageCountsProvider"/> 覆盖。
    /// 读取抛异常时返回 false，调用方降级（不播报部件被毁），绝不读不存在的缎带键。
    /// </summary>
    private static bool TryGetModuleDamageCounts(ModDataMonitor mod, out long mainGun, out long torp)
    {
        mainGun = 0;
        torp = 0;

        try
        {
            if (ModuleDamageCountsProvider?.Invoke(mod) is { } injected)
            {
                mainGun = Math.Max(0, injected.MainGunDestroyed);
                torp = Math.Max(0, injected.TorpedoTubesDestroyed);
                return true;
            }

            mainGun = Math.Max(0, mod.MainGunDestroyedCount);
            torp = Math.Max(0, mod.TorpedoTubesDestroyedCount);
            return true;
        }
        catch (Exception ex)
        {
            AppLog.Warn("读取模组部件被毁计数失败: " + ex.Message);
            return false;
        }
    }

    /// <summary>
    /// 节流查询：**只读不写**。写时间戳统一在 Evaluate 里对"真正入列"的事件做，
    /// 否则被 Take(2) 丢弃的事件也会白白消耗冷却。
    /// </summary>
    private bool CanFire(string key, DateTime now, int minGapSec)
    {
        if (_lastFired.TryGetValue(key, out var last))
        {
            if ((now - last).TotalSeconds < minGapSec) return false;
        }
        return true;
    }

    private static void Add(List<Candidate> list, string key, int minGapSec, BattleEvent ev)
        => list.Add(new Candidate(ev, key, minGapSec));

    /// <summary>候选事件：带自己的节流键与冷却，出列前还不知道会不会被 Take 掉。</summary>
    private sealed record Candidate(BattleEvent Event, string Key, int MinGapSec);

    // ================================================================ 内部模型

    private sealed class Snapshot
    {
        public DateTime At;
        public long MyMaxHealth;
        public string MyName = "";
        public Dictionary<long, (bool Alive, string Name, bool IsEnemy, bool IsMe)> Roster { get; } = new();
        public double DamageTakenTotal;
        public List<(string Name, double Damage)> TopDamageSources { get; } = new();
        public long TeamHp, TeamMaxHp, EnemyHp;
        public int TeamAlive, EnemyAlive;
        public long Citadels, Kills, Fires, Floods;

        // 主炮/鱼雷管被毁改成**累计次数 + 可空**：
        //   · 计数才能识别"刚刚又毁了一次"（bool 会毁过一次永远为真）；
        //   · 可空表示"模组还没导出这个数据"，检测端要降级静默而不是当成 0。
        public long? MainGunDestroyedCount, TorpedoTubesDestroyedCount;
        public bool ModuleCountsKnown =>
            MainGunDestroyedCount.HasValue && TorpedoTubesDestroyedCount.HasValue;

        public bool Burning, Flooding;
        // 兼容旧读取方：由计数派生，只表示"本局是否发生过"。
        public bool MainGunDestroyed => MainGunDestroyedCount is > 0;
        public bool TorpedoTubesDestroyed => TorpedoTubesDestroyedCount is > 0;
    }
}

/// <summary>事件类型（粗分类，供 UI/语音使用；**不再用作节流键**）。</summary>
public enum BattleEventKind
{
    ShipSunk,          // 有舰船被击沉
    FocusFire,         // 被集火
    ModuleDestroyed,   // 我的部件被毁（主炮/鱼雷管）
    StatusChanged,     // 起火/进水
    Achievement,       // 我拿到关键成果
    TeamHpDrop,        // 我方战力（存活舰满血当量）跌破档位
    FinalPhase,        // 进入终局阶段
}

/// <summary>一条值得播报的战斗事件。</summary>
public sealed record BattleEvent(
    BattleEventKind Kind,
    int Priority,
    string Title,
    string Detail,
    string Hint);
