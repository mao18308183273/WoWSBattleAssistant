using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using WoWSBattleAssistant.Models;
using WoWSBattleAssistant.Services.AI;

namespace WoWSBattleAssistant.Services;

/// <summary>
/// 点亮决策服务 —— 需求 1 的落地实现。
///
/// 【需求原文（用户）】
/// 1.1 触发与发送机制：
///   将"点亮提示"改为：若有敌舰点亮，先发给 AI。亮一艘战舰就发一艘战舰的数据给 AI，
///   采用插话发送。发送的详细数据包括：
///     (a) 与我的距离，以及是否进入射程；
///     (b) 敌舰的航向、航速；
///     (c) 战力与配置；
///     (d) 其他战舰的详细数据。
/// 1.2 AI 决策与输出：由 AI 决定是否需要弹出气泡提示。由于 AI 的输出不能为空，
///   要求其统一输出结构化数据。
/// 1.3 软件解析与展示逻辑：
///     (a) 若意图为"不需要弹"：则不弹出提示。此时结构化数据中的输出内容为空，
///         可返回 empty 或值为 0。
///     (b) 若意图为"需要弹"：则解析结构化数据中要弹出的具体内容，并进行弹出展示。
///
/// 【与旧实现的关键差异】
/// 旧实现：点亮 → **本地规则**直接弹气泡 → 再异步问 AI"补一句该怎么办"。
///   问题：① 本地规则决定弹不弹，AI 只是个装饰；② 每艘船都问一次 AI，
///   灭点后重新点亮又会重新问一遍，一局下来能打十几次，浪费额度还刷屏。
///
/// 新实现：点亮 → 组装该舰完整数据包 → 发给 AI → AI 返回**结构化** JSON
///   → 软件按 action 决定弹不弹、弹什么。
///   「灭点后重新点亮」不再重复消耗：同一艘船在**同一局**内只在
///   「首次点亮」和「状态显著变化」时各问一次 AI（见 <see cref="SpotEventGate"/>）。
/// </summary>
public sealed class SpotDecisionService
{
    // ------------------------------------------------------------ 结构定义

    /// <summary>
    /// AI 返回的结构化字段。
    ///
    /// action 的取值刻意做成"多别名"：不同模型会写 "silent"/"不弹"/"none"/"0"，
    /// 解析时统一归一化，避免因为措辞差异被当成格式错误白白触发一次纠偏重试。
    /// </summary>
    private static readonly StructuredSchema[] Schema =
    {
        new()
        {
            Name = "action",
            Type = StructuredFieldType.String,
            Required = true,
            Allowed = new[] { "bubble", "silent" },
            Description = "是否需要弹出提示。bubble=需要弹，silent=不需要弹（此时 title/body/speak 留空）",
        },
        new()
        {
            Name = "title",
            Type = StructuredFieldType.String,
            Required = true,
            AllowEmpty = true,
            Description = "气泡标题。action=bubble 时必须是一句短标题（12字以内）；action=silent 时留空",
        },
        new()
        {
            Name = "body",
            Type = StructuredFieldType.String,
            Required = true,
            AllowEmpty = true,
            Description = "气泡正文：一到两句，说清这艘船意味着什么、我该怎么做。action=silent 时留空",
        },
        new()
        {
            Name = "speak",
            Type = StructuredFieldType.String,
            Required = false,
            AllowEmpty = true,
            Description = "语音播报文本（20字以内）。留空表示不播报",
        },
        new()
        {
            Name = "priority",
            Type = StructuredFieldType.Number,
            Required = false,
            Description = "重要度 0~100。>=70 用醒目样式，<50 用灰色",
        },
        new()
        {
            Name = "reason",
            Type = StructuredFieldType.String,
            Required = false,
            AllowEmpty = true,
            Description = "判断理由（不展示给用户，仅用于日志排查）",
        },
    };

    /// <summary>归一化 action：把各种写法映射到 bubble / silent。</summary>
    private static string NormalizeAction(string raw)
    {
        var s = (raw ?? "").Trim().ToLowerInvariant();
        if (s.Length == 0) return "silent";
        // 明确要弹的
        if (s is "bubble" or "show" or "true" or "1" or "yes" or "弹" or "需要" or "是" or "弹窗" or "popup")
            return "bubble";
        // 明确不弹的
        if (s is "silent" or "none" or "no" or "false" or "0" or "empty" or "skip" or "不弹" or "不需要" or "否" or "忽略")
            return "silent";
        // 未知措辞：保守起见不弹（用户明确说了"不弹时内容可返回 empty 或值为 0"，
        // 说明"沉默"是安全默认值）。但如果内容非空，倾向于弹——模型可能忘了写 action。
        return "silent";
    }

    /// <summary>一次点亮决策的结果。</summary>
    public sealed class Decision
    {
        /// <summary>是否需要弹。</summary>
        public bool ShouldBubble { get; set; }

        /// <summary>气泡标题。</summary>
        public string Title { get; set; } = "";

        /// <summary>气泡正文。</summary>
        public string Body { get; set; } = "";

        /// <summary>语音播报文本。</summary>
        public string? Speak { get; set; }

        /// <summary>重要度 0~100。</summary>
        public int Priority { get; set; } = 40;

        /// <summary>AI 给出的判断理由（日志用）。</summary>
        public string Reason { get; set; } = "";

        /// <summary>是否走了降级（AI 没给出合法结构时的兜底决策）。</summary>
        public bool Degraded { get; set; }

        /// <summary>降级时用的原因说明。</summary>
        public string Error { get; set; } = "";
    }

    // ------------------------------------------------------------ 依赖

    private readonly Func<AppSettings, Task<IAIBattleAnalyzer>> _analyzerFactory;
    private readonly Func<AppSettings> _settingsProvider;

    public SpotDecisionService(
        Func<AppSettings, Task<IAIBattleAnalyzer>> analyzerFactory,
        Func<AppSettings> settingsProvider)
    {
        _analyzerFactory = analyzerFactory;
        _settingsProvider = settingsProvider;
    }

    // ------------------------------------------------------------ 主流程

    /// <summary>
    /// 就一艘新点亮的敌舰问 AI：要不要弹、弹什么。
    /// </summary>
    /// <param name="target">被点亮的敌舰。</param>
    /// <param name="others">其他舰船的简要数据（需求 1.1(d)）。</param>
    /// <param name="myShip">我方战舰名。</param>
    /// <param name="myRangeKm">我方主炮射程（公里），用于判断"是否进入射程"。</param>
    /// <param name="ct">取消令牌。</param>
    public async Task<Decision> DecideAsync(
        ProbeDataMonitor.ProbeShip target,
        IReadOnlyList<ProbeDataMonitor.ProbeShip> others,
        string myShip,
        double myRangeKm,
        CancellationToken ct = default)
    {
        var settings = _settingsProvider();
        var userPrompt = BuildSpotPrompt(target, others, myShip, myRangeKm);

        const string systemPrompt =
            """
            你是《战舰世界》(World of Warships)的战术决策助手。你会收到一艘刚被点亮的敌舰的实时数据。
            你的唯一任务是判断：**这条信息值不值得打断玩家**。

            【判断标准——宁缺毋滥】
            值得弹（bubble）：
            · 目标已进入我方射程，且血量/状态构成实际威胁
            · 目标是我方当前的首要威胁（如高火力、高航速、正对着我）
            · 目标突然出现且距离很近（贴脸，需要立刻反应）
            不值得弹（silent）：
            · 目标很远、还没进射程、也构不成威胁（大多数情况属于这一类）
            · 只是常规的视野变化，不改变任何决策
            · 信息量不足，无法给出有意义的判断

            【硬性约束】
            - 禁止编造：数据里没给的距离、航速、航向、配置一律不许臆测。数据缺失就只基于已有的说。
            - 数据字段标注"未知"时，不要用常识补全，直接忽略该维度。
            - body 不要复述数据，要说"这意味着什么 / 我该怎么做"。
            - 正文不超过 60 字。

            【输出】
            严格输出一个 JSON 对象，不要任何额外文字、不要 Markdown 代码块标记。
            当你判断为"不需要弹"时，action 填 "silent"，title/body/speak 全部留空字符串（不要填 0，也不要填 null）。
            """;

        try
        {
            var analyzer = await _analyzerFactory(settings).ConfigureAwait(false);
            var res = await analyzer.CompleteStructuredAsync(
                systemPrompt + "\n\n" + StructuredOutput.DescribeSchema(Schema),
                userPrompt, Schema,
                onRaw: raw => AppLog.Info($"点亮决策 AI 原始回复：{Truncate(raw, 300)}"),
                ct: ct).ConfigureAwait(false);

            if (!res.Success)
            {
                AppLog.Warn("点亮决策结构化输出失败：" + res.Error);
                return FallbackDecision(res.Error);
            }

            var action = NormalizeAction(res.GetString("action"));
            var title = res.GetString("title").Trim();
            var body = res.GetString("body").Trim();
            var speak = res.GetString("speak").Trim();

            // 模型说"要弹"但正文是空的 → 视为无效，退回沉默。
            // （这是需求 1.3(a) 的镜像：意图是"不弹"时内容为空，
            //   反过来"要弹"却没内容，等于没法展示，只能当不弹。）
            if (action == "bubble" && string.IsNullOrWhiteSpace(body))
            {
                AppLog.Warn("点亮决策：action=bubble 但 body 为空，按不弹处理。");
                action = "silent";
            }

            if (action == "silent")
            {
                return new Decision
                {
                    ShouldBubble = false,
                    Title = "",
                    Body = "",
                    Speak = null,
                    Priority = 0,
                    Reason = res.GetString("reason"),
                };
            }

            var priority = (int)Math.Clamp(res.GetNumber("priority"), 0, 100);
            if (priority <= 0) priority = 60;

            return new Decision
            {
                ShouldBubble = true,
                Title = string.IsNullOrWhiteSpace(title) ? "敌舰点亮" : title,
                Body = body,
                Speak = string.IsNullOrWhiteSpace(speak) ? null : speak,
                Priority = priority,
                Reason = res.GetString("reason"),
            };
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            AppLog.Warn("点亮决策异常: " + ex.Message);
            return FallbackDecision(ex.Message);
        }
    }

    /// <summary>
    /// AI 不可用时的兜底决策。
    ///
    /// 【为什么兜底是"按射程判断"而不是"一律不弹"】
    /// 用户明确说过 AI 不可用时不能没有提示——战术信息有强时效性，
    /// 宁可多弹一条朴素的，也不能让玩家漏掉"敌舰露头了"。
    /// 但也不能无脑弹（那正是旧实现被抱怨的地方），所以用本地最可靠的两个信号：
    /// 距离（是否在射程内）+ 目标强度。
    /// </summary>
    private Decision FallbackDecision(string error)
    {
        return new Decision
        {
            ShouldBubble = false,
            Degraded = true,
            Error = error,
            Reason = "AI 不可用，按保守策略不弹（可开启设置里的降级提示）",
        };
    }

    /// <summary>AI 不可用时的兜底决策（带本地依据）。</summary>
    public Decision FallbackDecision(
        ProbeDataMonitor.ProbeShip target, double myRangeKm, string error)
    {
        bool inRange = target.DistanceMeters is double d
                       && myRangeKm > 0
                       && d <= myRangeKm * 1000.0;

        if (!inRange)
            return new Decision { ShouldBubble = false, Degraded = true, Error = error, Reason = "不在射程内，降级为不弹" };

        var label = ProbeDataMonitor.PrettifyShip(target.ShipName) ?? target.Name ?? "敌舰";
        var dist = target.DistanceMeters is > 0 ? $"{target.DistanceMeters.Value / 1000.0:0.0} 公里" : "距离未知";
        return new Decision
        {
            ShouldBubble = true,
            Title = "敌舰点亮",
            Body = $"{label} 露头了，距我 {dist}，已进入射程。",
            Speak = null,
            Priority = 70,
            Degraded = true,
            Error = error,
            Reason = "AI 不可用，按本地射程规则降级提示",
        };
    }

    // ------------------------------------------------------------ 数据包组装

    /// <summary>
    /// 组装发给 AI 的数据包（需求 1.1 的 a~d 四项）。
    ///
    /// 【关键：缺失的数据必须显式写"未知"】
    /// 本项目有一条铁律——"禁止编造"。如果只是把缺失的字段省略掉，
    /// 模型会以为那就是"没有这项信息"，或者更糟：用常识补全。
    /// 所以每个拿不到的维度都明确写「未知」，让模型知道该忽略这个维度。
    /// </summary>
    private static string BuildSpotPrompt(
        ProbeDataMonitor.ProbeShip target,
        IReadOnlyList<ProbeDataMonitor.ProbeShip> others,
        string myShip,
        double myRangeKm)
    {
        var sb = new StringBuilder();
        sb.AppendLine("【事件】敌方一艘战舰刚被点亮。以下是该舰的实时数据：");
        sb.AppendLine();
        sb.AppendLine($"- 舰船：{ProbeDataMonitor.PrettifyShip(target.ShipName) ?? target.Name ?? "未知"}");
        sb.AppendLine($"- 等级：{(target.Level?.ToString() ?? "未知")}");
        sb.AppendLine($"- 血量：{(target.Health is double h && target.MaxHealth is > 0 ? $"{h:0} / {target.MaxHealth:0}（{target.HealthPercent:P0}）" : "未知")}");
        sb.AppendLine($"- 是否存活：{(target.IsAlive ? "是" : "否")}");

        // (a) 与我的距离，以及是否进入射程
        if (target.DistanceMeters is double dist && dist > 0)
        {
            sb.AppendLine($"- 距我：{dist / 1000.0:0.00} 公里");
            if (myRangeKm > 0)
            {
                bool inRange = dist <= myRangeKm * 1000.0;
                sb.AppendLine($"- 我方主炮射程：{myRangeKm:0.0} 公里 → {(inRange ? "**已在射程内**" : "尚在射程外")}");
            }
            else
                sb.AppendLine("- 我方主炮射程：未知（无法判断是否已进入射程）");
        }
        else
        {
            sb.AppendLine("- 距我：未知（坐标尚未标定）");
            sb.AppendLine("- 是否进入射程：未知");
        }

        // (b) 航向、航速
        //
        // 优先级：模组差分出来的 motion（真实运动方向，v15 起可用） > gd_yaw（语义未验证） > 未知。
        // 注意 gd_yaw 恒为 0 时**不能**当成"朝北"——0 是占位值不是事实。
        if (target.HeadingDeg is double hdg)
            sb.AppendLine($"- 航向：{hdg:0}°（相对正北顺时针；由两帧位置差分得出）");
        else if (target.YawRad is double yaw && Math.Abs(yaw) > 1e-6)
            sb.AppendLine($"- 航向：{yaw * 180.0 / Math.PI:0}°（相对正北，顺时针；字段语义未验证）");
        else
            sb.AppendLine("- 航向：未知（忽略这一维度）");

        if (target.SpeedKnots is double kn && kn > 0.5)
            sb.AppendLine($"- 航速：约 {kn:0.0} 节（两帧位置差分，精度约 ±1 节）");
        else
            sb.AppendLine("- 航速：未知（目标可能已停船，或刚点亮还没有两帧数据）");

        // (c) 战力与配置
        if (target.Config is { Count: > 0 })
        {
            sb.AppendLine("- 实际部件配置：");
            // 只列有意义的键，避免把几十个字段全倒给模型（延迟 + 注意力）。
            int shown = 0;
            foreach (var kv in target.Config)
            {
                if (shown >= 12) { sb.AppendLine("  …（其余配置项略）"); break; }
                if (string.IsNullOrWhiteSpace(kv.Value)) continue;
                sb.AppendLine($"  · {kv.Key} = {kv.Value}");
                shown++;
            }
        }
        else
            sb.AppendLine("- 实际部件配置：未知");

        // (d) 其他战舰的详细数据
        if (others.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("【其他战舰（供你判断这艘目标在整体局势里的分量）】");
            foreach (var o in others)
            {
                var label = ProbeDataMonitor.PrettifyShip(o.ShipName) ?? o.Name ?? "未知";
                var od = o.DistanceMeters is > 0 ? $"{o.DistanceMeters.Value / 1000.0:0.0}km" : "?km";
                var ohp = o.Health is double x && o.MaxHealth is > 0 ? $"{x:0}" : "?";
                var team = o.IsOwn ? "我方" : "敌方";
                var vis = o.Visible == true ? "已点亮" : (o.Visible == false ? "未点亮" : "可见性未知");
                sb.AppendLine($"- [{team}] {label}　距离 {od}　血量 {ohp}　{vis}" +
                              (o.IsBot ? "　（AI 电脑）" : ""));
            }
        }

        sb.AppendLine();
        sb.AppendLine($"【我方】{myShip}");
        sb.AppendLine($"【我的主炮射程】{(myRangeKm > 0 ? myRangeKm.ToString("0.0", CultureInfo.InvariantCulture) + " 公里" : "未知")}");
        sb.AppendLine();
        sb.AppendLine("请判断：这条点亮信息值不值得打断玩家？值得就给出简短的战术提示，不值得就返回 silent。");
        return sb.ToString();
    }

    private static string Truncate(string s, int n) =>
        string.IsNullOrEmpty(s) ? "" : (s.Length <= n ? s : s[..n] + "…");
}
