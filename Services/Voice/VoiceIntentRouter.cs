using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using WoWSBattleAssistant.Models;
using WoWSBattleAssistant.Services;
using WoWSBattleAssistant.Services.AI;
using ProbeShip = WoWSBattleAssistant.Services.ProbeDataMonitor.ProbeShip;

namespace WoWSBattleAssistant.Services.Voice;

/// <summary>语音提问最终想做的事。</summary>
public enum VoiceIntentKind
{
    Unknown,      // 没听懂 / 泛问
    Status,       // 我现在怎么样（血量、位置、存活）
    Enemies,      // 敌人都在哪
    Nearest,      // 谁离我最近
    Threat,       // 谁最危险 / 该打谁
    Team,         // 还剩多少人 / 局势
    Advice,       // 战术建议（怎么打、要不要撤）
    Course,       // 航线建议（往哪走、什么航向）—— 本地计算，不花 API
    FullAnalysis, // 触发完整分析（带截图）
    ShowMap,      // 把敌人标到小地图上
}

/// <summary>
/// 语音提问的结构化结果：既有"人话总结"，也有"可视觉化的数据行"和"要标注的船"。
/// </summary>
public sealed class VoiceAnswer
{
    public VoiceIntentKind Kind { get; set; }

    /// <summary>一句话结论（气泡标题下方那行、也是语音要念的）。</summary>
    public string Headline { get; set; } = "";

    /// <summary>可视觉化的数据行（气泡里以「标签：值」成对显示）。</summary>
    public List<(string Label, string Value)> Rows { get; } = new();

    /// <summary>需要在小地图叠加层上高亮的船（按需）。</summary>
    public List<ProbeShip> Markers { get; } = new();

    /// <summary>AI 是否参与（false = 纯本地取数，零成本）。</summary>
    public bool FromAi { get; set; }

    /// <summary>是否要触发完整分析。</summary>
    public bool RequestFullAnalysis { get; set; }

    /// <summary>航线建议（Kind=Course 时有值）。</summary>
    public CourseSuggestion? Course { get; set; }
}

/// <summary>
/// 语音意图路由：**先理解意图，再取数，最后组织回答**。
///
/// 【为什么要这么绕，而不是直接把问题丢给 AI】
/// 直接把"我现在该往哪走"发给模型，它只能根据我们提前塞进去的那一大段文本作答，
/// 而我们真正能提供的实时数据（每艘敌舰的血量、距离、是否点亮）根本没被利用。
/// 所以拆成三步：
///   ① AI 只负责**听懂**（输出一个 intent + 焦点），不负责编数据；
///   ② 软件按 intent 去探针里取**真数据**，算距离/方位/威胁度；
///   ③ 需要"讲人话"时再把取到的数据交给 AI 组织语言。
/// 这样模型永远只接触真实数值，不会凭空编造"3 艘敌舰在 7 点钟方向"。
///
/// 【成本控制】
/// 只问"敌人/还剩多少人/谁最近"这类**纯取数**问题时走本地路径，0 次 API 调用；
/// 只有需要判断（怎么走、要不要撤、泛问）才调用模型，且最多 2 次。
/// </summary>
public sealed class VoiceIntentRouter
{
    private readonly Func<AppSettings> _settings;
    private readonly ProbeDataMonitor _probe;

    public VoiceIntentRouter(Func<AppSettings> settings, ProbeDataMonitor probe)
    {
        _settings = settings;
        _probe = probe;
    }

    /// <summary>最近一次识别到的意图（调试/日志用）。</summary>
    public VoiceIntentKind LastIntent { get; private set; }

    // ================================================================ 第一步：理解意图

    /// <summary>本地快判：这些说法不需要模型，直接映射到意图，能省掉一次调用。</summary>
    private static VoiceIntentKind GuessLocally(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return VoiceIntentKind.Unknown;
        var t = text.Replace(" ", "");

        // 纯取数类
        if (Contains(t, "还剩多少人", "还剩几个", "剩多少人", "多少人", "还有几个"))
            return VoiceIntentKind.Team;
        if (Contains(t, "谁最近", "最近的是谁", "哪个最近", "谁离我最近"))
            return VoiceIntentKind.Nearest;
        if (Contains(t, "谁最危险", "谁威胁最大", "谁最厉害", "最危险的是谁"))
            return VoiceIntentKind.Threat;
        if (Contains(t, "敌人在哪", "敌人都在哪", "哪里有敌人", "对面在哪", "航母在哪", "对面航母"))
            return VoiceIntentKind.Enemies;
        if (Contains(t, "我血量", "我还有多少血", "我怎么样", "我状态", "我怎么状态", "我在哪"))
            return VoiceIntentKind.Status;

        // 需要判断的
        // 航向类：本地算，调用 0 次 API
        if (Contains(t, "往哪走", "怎么走", "该去哪", "走哪边", "去哪", "航向", "怎么开"))
            return VoiceIntentKind.Course;
        if (Contains(t, "要不要撤", "要不要退", "该撤吗", "撤不撤", "能不能打"))
            return VoiceIntentKind.Advice;
        if (Contains(t, "该打谁", "打谁", "先打谁", "集火谁"))
            return VoiceIntentKind.Threat;
        if (Contains(t, "分析", "帮我看看", "现在怎么办", "给点建议", "怎么办"))
            return VoiceIntentKind.Advice;
        if (Contains(t, "标记", "标一下", "显示出来", "画出来", "标在地图"))
            return VoiceIntentKind.ShowMap;

        return VoiceIntentKind.Unknown;
    }

    private static bool Contains(string haystack, params string[] needles)
        => needles.Any(n => haystack.Contains(n, StringComparison.Ordinal));

    /// <summary>
    /// 让模型把口语归类到一个意图。模型只输出 JSON，不产生事实数据。
    /// 失败/超时一律回退到本地猜测，绝不阻塞语音链路。
    /// </summary>
    private async Task<VoiceIntentKind> ClassifyByAiAsync(string text, CancellationToken ct)
    {
        const string classifier = """
            你是意图分类器。把用户说的话归类为下列之一，只输出一行 JSON，不要解释：
            {"intent":"status|enemies|nearest|threat|team|advice|course|analysis|showmap|unknown"}
            含义：
            status=问自己状态(血量/位置)；enemies=问敌人在哪；nearest=问谁离我最近；
            threat=问谁最危险/该打谁；team=问还剩多少人/局势；advice=要战术建议(怎么走/撤不撤/怎么办)；
            course=问往哪走/什么航向；analysis=要求完整分析；
            showmap=要求把位置标出来；unknown=其它。
            """;

        try
        {
            var analyzer = await AIAnalyzerFactory.CreateAsync(_settings()).ConfigureAwait(false);
            var req = new BattleAnalysisRequest
            {
                SystemPrompt = classifier,
                // ⚠ 不能只放 FollowUpQuestion：AnalyzeAsync 只在 Conversation != null 时走追问分支，
                // 而这里没有多轮历史（Conversation = null）→ 问题会被彻底丢掉，模型拿到的只有系统提示词。
                // 直接写进 BattleContextText，保证任何 Analyzer 的纯文本路径都能看到原话。
                BattleContextText = BuildQuestionContext(text),
                MyShip = _probe.Me?.ShipName ?? "",
            };

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(12));

            var r = await analyzer.AnalyzeAsync(req, cts.Token).ConfigureAwait(false);
            if (!r.Success || string.IsNullOrWhiteSpace(r.Content)) return GuessLocally(text);

            var json = ExtractJson(r.Content!);
            if (json == null) return GuessLocally(text);

            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("intent", out var el)) return GuessLocally(text);
            var s = (el.GetString() ?? "").Trim().ToLowerInvariant();

            return s switch
            {
                "status" => VoiceIntentKind.Status,
                "enemies" => VoiceIntentKind.Enemies,
                "nearest" => VoiceIntentKind.Nearest,
                "threat" => VoiceIntentKind.Threat,
                "team" => VoiceIntentKind.Team,
                "advice" => VoiceIntentKind.Advice,
                "course" => VoiceIntentKind.Course,
                "analysis" => VoiceIntentKind.FullAnalysis,
                "showmap" => VoiceIntentKind.ShowMap,
                _ => GuessLocally(text),
            };
        }
        catch (Exception ex)
        {
            AppLog.Warn("语音意图分类失败（回退本地判断）: " + ex.Message);
            return GuessLocally(text);
        }
    }

    /// <summary>从模型输出里捞出第一段 JSON（模型常爱加解释或 ```json 包裹）。</summary>
    private static string? ExtractJson(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        int a = text.IndexOf('{');
        int b = text.LastIndexOf('}');
        return a >= 0 && b > a ? text[a..(b + 1)] : null;
    }

    // ================================================================ 第二步：按意图取数

    public async Task<VoiceAnswer> HandleAsync(string spokenText, CancellationToken ct)
    {
        var local = GuessLocally(spokenText);

        // 纯取数意图直接用本地判断，省一次 API
        var kind = local is VoiceIntentKind.Team or VoiceIntentKind.Nearest
            or VoiceIntentKind.Enemies or VoiceIntentKind.Status or VoiceIntentKind.ShowMap
            or VoiceIntentKind.Course
            ? local
            : await ClassifyByAiAsync(spokenText, ct).ConfigureAwait(false);

        LastIntent = kind;
        AppLog.Info($"语音意图：{kind}（原话：{spokenText}）");

        var answer = new VoiceAnswer { Kind = kind };

        switch (kind)
        {
            case VoiceIntentKind.Status: BuildStatus(answer); break;
            case VoiceIntentKind.Course: BuildCourse(answer); break;
            case VoiceIntentKind.Enemies: BuildEnemies(answer, onlyVisible: false); break;
            case VoiceIntentKind.Nearest: BuildNearest(answer); break;
            case VoiceIntentKind.Threat: BuildThreat(answer); break;
            case VoiceIntentKind.Team: BuildTeam(answer); break;
            case VoiceIntentKind.ShowMap: BuildEnemies(answer, onlyVisible: true, markAll: true); break;
            case VoiceIntentKind.FullAnalysis:
                answer.RequestFullAnalysis = true;
                answer.Headline = "好的，开始完整分析。";
                break;
            case VoiceIntentKind.Advice:
            default:
                // 需要判断：把真实数据交给模型组织语言
                await BuildAdviceAsync(answer, spokenText, ct).ConfigureAwait(false);
                break;
        }
        return answer;
    }

    private bool HasData => _probe.HasLiveData && _probe.Ships.Count > 0;

    private void BuildStatus(VoiceAnswer a)
    {
        var me = _probe.Me;
        if (me == null)
        {
            a.Headline = "现在还没拿到自己的舰船数据。";
            return;
        }

        var hp = me.Health is double h && me.MaxHealth is > 0
            ? $"{h:0}/{me.MaxHealth:0}（{me.HealthPercent:P0}）"
            : (me.IsAlive ? "同步中" : "已阵亡");

        a.Headline = me.IsAlive ? $"我还活着，血量 {hp}" : "我已经阵亡了";
        a.Rows.Add(("舰船", ProbeDataMonitor.PrettifyShip(me.ShipName) ?? "未知"));
        a.Rows.Add(("血量", hp));
        a.Rows.Add(("是否被点亮", me.Visible == true ? "是" : "否"));

        if (me.MapX is double mx && me.MapY is double my)
            a.Rows.Add(("小地图坐标", $"{MapCoord(mx, my)}"));

        var team = TeamCounts();
        a.Rows.Add(("存活", $"我方 {team.ally} / 敌方 {team.enemy}"));
        a.Markers.Add(me);
    }

    private void BuildEnemies(VoiceAnswer a, bool onlyVisible, bool markAll = false)
    {
        if (!HasData) { a.Headline = "还没拿到实时数据，可能不在对局中。"; return; }

        var me = _probe.Me;
        var list = _probe.EnemyShips
            .Where(e => e.IsAlive)
            .Where(e => !onlyVisible || e.Visible == true)
            .ToList();

        if (list.Count == 0)
        {
            a.Headline = onlyVisible ? "目前没有点亮任何敌舰。" : "没检测到敌方舰船。";
            return;
        }

        int visible = list.Count(e => e.Visible == true);
        a.Headline = $"侦测到 {list.Count} 艘敌舰，其中 {visible} 艘已点亮";

        foreach (var e in list.Take(6))
        {
            var name = ProbeDataMonitor.PrettifyShip(e.ShipName) ?? e.Name ?? "?";
            var bits = new List<string>();
            if (e.HealthPercent is double p) bits.Add($"血量{p:P0}");
            if (e.DistanceMeters is double d) bits.Add($"{d / 1000:0.0}km {Compass(e, me)}");
            bits.Add(e.Visible == true ? "已点亮" : "未点亮");
            a.Rows.Add((name, string.Join(" · ", bits)));
            if (markAll) a.Markers.Add(e);
        }
    }

    private void BuildNearest(VoiceAnswer a)
    {
        if (!HasData) { a.Headline = "还没拿到实时数据。"; return; }
        var me = _probe.Me;
        var list = _probe.EnemyShips.Where(e => e.IsAlive).ToList();
        if (list.Count == 0) { a.Headline = "附近没有敌方舰船。"; return; }

        var nearest = list.OrderBy(e => e.DistanceMeters ?? double.MaxValue).First();
        var name = ProbeDataMonitor.PrettifyShip(nearest.ShipName) ?? "未知";
        var dist = nearest.DistanceMeters is double d ? $"{d / 1000:0.00} 公里" : "距离未知";

        a.Headline = $"最近的是 {name}，约 {dist}，在{Compass(nearest, me)}方向";
        if (nearest.HealthPercent is double p) a.Headline += $"，血量 {p:P0}";
        if (nearest.Visible != true) a.Headline += "（未点亮）";

        a.Markers.Add(nearest);
        a.Rows.Add(("距离", dist));
        a.Rows.Add(("方位", Compass(nearest, me)));
        a.Rows.Add(("血量", nearest.HealthPercent is double hp ? $"{hp:P0}" : "未知"));
    }

    private void BuildThreat(VoiceAnswer a)
    {
        if (!HasData) { a.Headline = "还没拿到实时数据。"; return; }
        var me = _probe.Me;

        // 威胁度：先按"已点亮"筛，再按 距离近 + 血少 + 等级高 综合打分
        var list = _probe.EnemyShips.Where(e => e.IsAlive).ToList();
        if (list.Count == 0) { a.Headline = "没有可打的敌舰。"; return; }

        var scored = list.Select(e => new
        {
            Ship = e,
            Score = (e.Visible == true ? 1000 : 0)
                    - (e.DistanceMeters is double d ? d / 50 : 0)          // 越近越高
                    + (e.HealthPercent is double p ? (1 - p) * 400 : 0)    // 越残越优先
                    + (e.Level ?? 0) * 5                                    // 等级略加权
        }).OrderByDescending(x => x.Score).ToList();

        var top = scored[0].Ship;
        var topName = ProbeDataMonitor.PrettifyShip(top.ShipName) ?? "未知";
        var distTxt = top.DistanceMeters is double dd ? $"{dd / 1000:0.0}km" : "距离未知";
        a.Headline = $"优先目标是 {topName}（{distTxt}，{Compass(top, me)}，血量 {(top.HealthPercent is double hp ? hp.ToString("P0") : "未知")}）";

        foreach (var x in scored.Take(4))
        {
            var n = ProbeDataMonitor.PrettifyShip(x.Ship.ShipName) ?? "?";
            var bits = new List<string>();
            if (x.Ship.DistanceMeters is double d2) bits.Add($"{d2 / 1000:0.0}km");
            if (x.Ship.HealthPercent is double p2) bits.Add($"血量{p2:P0}");
            bits.Add(x.Ship.Visible == true ? "已点亮" : "未点亮");
            bits.Add(Compass(x.Ship, me));
            a.Rows.Add((n, string.Join(" · ", bits)));
            a.Markers.Add(x.Ship);
        }
    }

    /// <summary>航线建议：本地按"最近敌舰 + 血量 + 边界"算出该往哪走，不花 API。</summary>
    private void BuildCourse(VoiceAnswer a)
    {
        var me = _probe.Me;
        if (me?.MapX is not double || me.MapY is not double)
        {
            a.Headline = "还没拿到我的坐标，暂时算不出航线（探针数据未就绪）。";
            return;
        }

        var enemies = _probe.EnemyShips.Where(e => e.IsAlive).ToList();
        var allies = _probe.Ships.Where(s => s.TeamId == me.TeamId && s.IsAlive && !s.IsOwn).ToList();

        var sug = CourseAdvisor.Suggest(me, allies, enemies);
        a.Course = sug;

        a.Headline = sug.Risk >= 0.7
            ? $"建议转向{sug.Compass}（{sug.HeadingDeg:000}°），{sug.Speed}脱离"
            : $"建议航向{sug.Compass}（{sug.HeadingDeg:000}°），{sug.Speed}";

        a.Rows.Add(("建议航向", $"{sug.Compass} {sug.HeadingDeg:000}°"));
        a.Rows.Add(("建议速度", sug.Speed));
        a.Rows.Add(("风险", sug.Risk >= 0.7 ? "高（建议脱离）" : sug.Risk >= 0.5 ? "中（保持距离）" : "低（可推进）"));
        a.Rows.Add(("原因", sug.Reason));
    }

    private void BuildTeam(VoiceAnswer a)
    {
        // 没有实时数据 / 不知道"我是哪队"时，TeamCounts 会拿 TeamId=0 当己方去数，
        // 算出来"我方 0 艘、敌方 10 艘"这种明显错误的结论。
        // 所以先要求有数据 + 有自己，否则直接明说"不在对局中"。
        if (!HasData || _probe.Me == null)
        {
            a.Headline = "还没拿到实时数据，可能不在对局中。";
            return;
        }

        var t = TeamCounts();
        int total = _probe.Ships.Count(s => s.IsAlive);
        a.Headline = $"我方存活 {t.ally} 艘，敌方存活 {t.enemy} 艘";
        a.Rows.Add(("我方", $"{t.ally} 艘"));
        a.Rows.Add(("敌方", $"{t.enemy} 艘"));
        a.Rows.Add(("场上合计", $"{total} 艘"));
        if (_probe.Me is { IsAlive: false })
            a.Rows.Add(("我", "已阵亡"));
    }

    /// <summary>需要判断类问答：把真实数据 + 问题交给模型，要求极简回答。</summary>
    private async Task BuildAdviceAsync(VoiceAnswer a, string question, CancellationToken ct)
    {
        a.FromAi = true;

        var data = BuildDataBlock();
        if (string.IsNullOrWhiteSpace(data))
        {
            a.Headline = "现在不在对局中，我没有实时数据可参考。";
            return;
        }

        try
        {
            var analyzer = await AIAnalyzerFactory.CreateAsync(_settings()).ConfigureAwait(false);
            var req = new BattleAnalysisRequest
            {
                MyShip = ResolveMyShipName(),
                LiveBattleDataText = data,
                // 用户原话必须让模型看到。以前放在 FollowUpQuestion 且 Conversation = null，
                // AnalyzeAsync 的追问分支进不去、BuildUserPrompt 又不读它 → 模型全程"盲答"。
                // 现在直接拼进 BattleContextText（= 纯文本路径一定包含的内容），不再依赖追问分支。
                BattleContextText = BuildQuestionContext(question),
                SystemPrompt = """
                    你是《战舰世界》战术助手。只能依据【实时数据】里出现的数值作答，禁止编造数据里没有的舰船、坐标或血量。
                    禁止编造环境：没有地形数据就绝不能提岛屿/礁石/掩体/烟幕；
                    禁止臆断鱼雷或消耗品是否装填好；禁止编造距离与方位。
                    若数据不足以回答，就直说缺什么。
                    先用一句话回答【用户问题】，再给一个具体动作，总长 2~3 句。不要罗列清单，不要客套。
                    """,
            };

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(20));

            var r = await analyzer.AnalyzeAsync(req, cts.Token).ConfigureAwait(false);
            if (r.Success && !string.IsNullOrWhiteSpace(r.Content))
            {
                a.Headline = r.Content!.Trim();
                if (a.Headline.Length > 300) a.Headline = a.Headline[..300] + "…";
            }
            else
            {
                a.Headline = "AI 暂时没回答上（" + (r.Error ?? "空回复") + "）。";
            }
        }
        catch (Exception ex)
        {
            AppLog.Warn("语音建议生成失败: " + ex.Message);
            a.Headline = "AI 请求失败：" + ex.Message;
        }
    }

    // ================================================================ 数据整理

    /// <summary>给模型/气泡用的紧凑数据块（只放事实，不做判断）。</summary>
    public string BuildDataBlock()
    {
        if (!_probe.HasLiveData) return "";
        var sb = new StringBuilder();

        var me = _probe.Me;
        if (me != null)
        {
            sb.Append("【我】");
            sb.Append(ProbeDataMonitor.PrettifyShip(me.ShipName) ?? "未知");
            if (me.Health is double h && me.MaxHealth is > 0)
                sb.Append($" 血量 {h:0}/{me.MaxHealth:0}({me.HealthPercent:P0})");
            sb.Append(me.IsAlive ? " 存活" : " 已阵亡");
            sb.AppendLine(me.Visible == true ? " 已点亮" : " 未点亮");
        }

        var t = TeamCounts();
        sb.AppendLine($"【存活】我方 {t.ally} / 敌方 {t.enemy}");

        if (_probe.Calibration is { } cal)
            sb.AppendLine($"【坐标标定】已标定（残差 {cal.ResidualXMeters:0}/{cal.ResidualZMeters:0} 米，样本 {cal.Samples}）");
        else
            sb.AppendLine("【坐标标定】未标定 —— 距离数据不可用，禁止编造距离");

        var enemies = _probe.EnemyShips.Where(e => e.IsAlive).ToList();
        if (enemies.Count > 0)
        {
            sb.AppendLine("【敌舰】");
            int i = 0;
            foreach (var e in enemies.Take(8))
            {
                i++;
                var name = ProbeDataMonitor.PrettifyShip(e.ShipName) ?? "?";
                sb.Append($"  {i}. {name} Lv{e.Level ?? 0} ");
                sb.Append(e.HealthPercent is double p ? $"血量{p:P0} " : "血量未知 ");
                sb.Append(e.DistanceMeters is double d ? $"{d / 1000:0.0}km {Compass(e, me)} " : "距离未知 ");
                sb.AppendLine(e.Visible == true ? "已点亮" : "未点亮");
            }
        }
        return sb.ToString().TrimEnd();
    }

    private string ResolveMyShipName()
        => ProbeDataMonitor.PrettifyShip(_probe.Me?.ShipName) ?? "";

    /// <summary>
    /// 把用户原话包装成"模型一定会看到"的上下文块。
    ///
    /// 【为什么不用 BattleAnalysisRequest.FollowUpQuestion】
    /// 各 Analyzer 的追问分支都要求 <c>Conversation != null</c>；语音问答没有多轮历史，
    /// 传 FollowUpQuestion 时 Conversation 为 null → 走的是普通分析路径，而普通路径的
    /// BuildUserPrompt 以前根本不读 FollowUpQuestion。结果就是模型完全没看到问题，
    /// 只能对着一堆实时数据泛泛而谈（审计发现的"盲答"）。
    /// 放进 BattleContextText（纯文本路径必拼）后，GLM / Qwen / DeepSeek 三种 Analyzer 都能读到。
    /// </summary>
    private static string BuildQuestionContext(string question)
        => "【用户问题｜必须直接回答】" + (question ?? "").Trim() + "\n" +
           "（这是用户在战斗中直接说出的一句话，请只针对它作答；不要复述上面的数据。）";

    private (int ally, int enemy) TeamCounts()
    {
        var ships = _probe.Ships;
        if (ships.Count == 0) return (0, 0);
        int myTeam = _probe.Me?.TeamId ?? 0;
        return (ships.Count(s => s.TeamId == myTeam && s.IsAlive),
                ships.Count(s => s.TeamId != myTeam && s.IsAlive));
    }

    /// <summary>归一化坐标 → 游戏小地图的「数字+字母」格子（10×10）。</summary>
    private static string MapCoord(double x, double y)
    {
        int col = Math.Clamp((int)Math.Floor(x * 10) + 1, 1, 10);
        int row = Math.Clamp((int)Math.Floor(y * 10), 0, 9);
        char letter = (char)('A' + row);
        return $"{col}{letter}";
    }

    /// <summary>
    /// 相对方位（八方向）。
    /// 地图 X 向东、Y 向南（游戏里 Y 轴向下），所以北 = -Y。
    /// 用绝对方位而不是"左前方"：舰船朝向数据不稳定，绝对方位更不容易误导。
    /// </summary>
    private static string Compass(ProbeShip target, ProbeShip? me)
    {
        if (me?.MapX is not double mx || me.MapY is not double my) return "";
        if (target.MapX is not double tx || target.MapY is not double ty) return "";

        double dx = tx - mx;
        double dy = ty - my;                       // 屏幕坐标：+Y 向南
        double deg = Math.Atan2(dx, -dy) * 180.0 / Math.PI;   // 0=北, 90=东
        if (deg < 0) deg += 360;

        int sector = (int)Math.Round(deg / 45.0) % 8;
        return sector switch
        {
            0 => "北",
            1 => "东北",
            2 => "东",
            3 => "东南",
            4 => "南",
            5 => "西南",
            6 => "西",
            _ => "西北",
        };
    }
}
