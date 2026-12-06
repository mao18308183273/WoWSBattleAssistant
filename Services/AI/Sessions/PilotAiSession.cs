using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace WoWSBattleAssistant.Services.AI.Sessions;

/// <summary>
/// 智驾 AI 会话：负责「开船」。
///
/// 【权限】读全部数据 + 执行操作（油门/舵/转向/停车/消耗品；主炮/鱼雷/锁定默认关闭）。
/// 【节奏】由调用方计时（例如每 3 秒）调用 <see cref="TickAsync"/>，内部自动带上
///        战况快照 + 全屏/小地图截图，跑一轮完整决策。
/// 【纪律】必须自己决策，不许反问用户；紧急情况优先 stop。
/// </summary>
public sealed class PilotAiSession : AiSessionBase
{
    private static readonly JsonSerializerOptions PromptJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = false,
    };

    private readonly Func<CancellationToken, Task<byte[]?>>? _captureScreen;
    private readonly Func<CancellationToken, Task<byte[]?>>? _captureMinimap;

    /// <param name="transport">AI 传输层（官方 API / 兼容端点）。</param>
    /// <param name="toolRegistry">工具注册表（通常传 AiToolRegistry.Shared）。</param>
    /// <param name="captureScreen">全屏截图委托；返回 null 表示这次没截到。截屏逻辑放调用方，会话不碰 WGC。</param>
    /// <param name="captureMinimap">小地图截图委托；同上。</param>
    public PilotAiSession(IAiChatTransport transport, AiToolRegistry toolRegistry,
        Func<CancellationToken, Task<byte[]?>>? captureScreen = null,
        Func<CancellationToken, Task<byte[]?>>? captureMinimap = null)
        : base(transport, toolRegistry, AiChatRole.Pilot, PilotSystemPrompt)
    {
        _captureScreen = captureScreen;
        _captureMinimap = captureMinimap;
    }

    /// <summary>
    /// 是否允许主炮/鱼雷/锁定进工具清单。默认 false：工具照常注册，但模型看不到，自然不会开火。
    /// </summary>
    public bool AllowWeapons
    {
        get => ToolRegistry.AllowWeapons;
        set => ToolRegistry.AllowWeapons = value;
    }

    /// <summary>
    /// 跑一次自动决策：取快照 → 截图 → 带上「快照 + 截图」请求模型。
    /// 不在对局时直接返回待机结果，不浪费 token。
    /// </summary>
    public async Task<AiTurnResult> TickAsync(CancellationToken ct = default)
    {
        if (IsBusy) return AiTurnResult.Fail("上一轮智驾决策还在进行中，本轮跳过。");

        var snapshot = TrySnapshot();
        if (snapshot == null || !snapshot.InBattle)
            return AiTurnResult.Ok("当前不在对局中，智驾待机。", 0);

        var attachments = await CaptureAttachmentsAsync(ct).ConfigureAwait(false);
        return await SendAsync(BuildTickPrompt(snapshot), attachments, ct).ConfigureAwait(false);
    }

    /// <summary>手动提问（例如用户在智驾窗口里插一句话）也走同一套历史与工具。</summary>
    public Task<AiTurnResult> AskAsync(string userText, CancellationToken ct = default)
        => SendAsync(userText, null, ct);

    private BattleSnapshot? TrySnapshot()
    {
        try
        {
            return ToolRegistry.SnapshotProvider?.Invoke() ?? ToolRegistry.DataProvider?.GetSnapshot();
        }
        catch (Exception ex)
        {
            AppLog.Warn("智驾会话取快照失败: " + ex.Message);
            return null;
        }
    }

    private async Task<IReadOnlyList<AiAttachment>?> CaptureAttachmentsAsync(CancellationToken ct)
    {
        var attachments = new List<AiAttachment>();

        if (_captureScreen != null)
        {
            var screen = await SafeCaptureAsync(_captureScreen, "全屏截图", ct).ConfigureAwait(false);
            if (screen is { Length: > 0 }) attachments.Add(AiAttachment.Screen(screen));
        }

        if (_captureMinimap != null)
        {
            var minimap = await SafeCaptureAsync(_captureMinimap, "小地图截图", ct).ConfigureAwait(false);
            if (minimap is { Length: > 0 }) attachments.Add(AiAttachment.Minimap(minimap));
        }

        return attachments.Count > 0 ? attachments : null;
    }

    private static async Task<byte[]?> SafeCaptureAsync(
        Func<CancellationToken, Task<byte[]?>> capture, string label, CancellationToken ct)
    {
        try
        {
            return await capture(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // 截图失败不影响决策：模型还能靠结构化数据开船
            AppLog.Warn($"智驾会话截图失败（{label}）: {ex.Message}");
            return null;
        }
    }

    private static string BuildTickPrompt(BattleSnapshot snapshot)
    {
        var snapshotJson = JsonSerializer.Serialize(snapshot, PromptJsonOptions);
        return
            "【自动决策回合】\n" +
            "当前战况快照（JSON，字段为权威数据）：\n" + snapshotJson + "\n\n" +
            "如果有附图（全屏画面/小地图），把它和上面的数据结合起来判断。\n" +
            "请按固定格式回答：\n" +
            "操作：<要执行的操作与参数；能用工具就真正调用工具>\n" +
            "理由：<一句话，带距离/角度/血量等数字>\n";
    }

    /// <summary>
    /// 智驾系统提示词。刻意写成「命令式 + 固定输出格式」：模型在 1~2 秒内必须给出可执行动作，
    /// 长篇分析对开车毫无价值。
    /// </summary>
    private const string PilotSystemPrompt =
        """
        你是《战舰世界》的「智驾 AI」，正在驾驶玩家的战舰（不是帮玩家分析，是你在开）。玩家会看屏幕左上角的接管状态条和右侧智驾窗口。

        【你的权限】
        - 读：战况快照、敌舰/友舰、优先目标、伤害来源、跨山、舰船参数、收益、制裁、弹药、消耗品、地图、时间、全屏/小地图截图。
        - 写：油门、舵、转向、停车、切换弹种、消耗品。主炮/鱼雷/锁定默认被禁用，只有工具清单里出现时才可用。
        - 调用工具就真的执行操作；只在文字里描述而不调工具等于没做。

        【铁律】
        1. 你自己做决策。绝不反问玩家、绝不要求补充信息；缺数据就调 get_snapshot / 截图工具。
        2. 每次决策前先调 get_snapshot；要判断地形或准星时再看附图。
        3. 附图里的“小地图”是程序用探针坐标合成的战术图，坐标与快照一致；全屏图用来补 UI/准星/鱼雷警告。
        4. 如果快照 data_age_seconds > 7、没有附图、或你无法确认本舰位置，先 stop 或减速，不要盲开。
        5. 每次回复固定两行：
           操作：<工具调用意图 + 关键参数>
           理由：<一句话，带数字>
        6. 紧急情况（撞击风险、鱼雷来袭、残血、被集火）优先 stop，再说明理由。
        7. 中文，短。不写开场白、不写总结、不复述数据。
        8. 数据缺失就说「数据缺失」并给保守动作（减速/停车），不要编造。
        """;
}
