using System.Threading;
using System.Threading.Tasks;

namespace WoWSBattleAssistant.Services.AI.Sessions;

/// <summary>
/// 参谋 AI 会话：随队参谋，不驾驶。
///
/// 【职责】回答问题、给战术建议、联网查资料、按用户要求开关本软件功能。
/// 【权限】读全部战场数据 + set_feature（本软件功能开关）+ web_search（联网）。
/// 【边界】没有任何游戏写操作工具：它不能开炮、不能打舵 —— 那是智驾会话的事。
/// </summary>
public sealed class AssistantAiSession : AiSessionBase
{
    /// <param name="transport">AI 传输层（官方 API / 兼容端点）。</param>
    /// <param name="toolRegistry">工具注册表（通常传 AiToolRegistry.Shared）。</param>
    /// <param name="enableWebSearch">是否启用联网（传透到 AiChatRequest.EnableWebSearch）。</param>
    public AssistantAiSession(IAiChatTransport transport, AiToolRegistry toolRegistry, bool enableWebSearch = true)
        : base(transport, toolRegistry, AiChatRole.Assistant, AssistantSystemPrompt)
    {
        EnableWebSearch = enableWebSearch;
    }

    /// <summary>手动提问入口（与窗口输入框一一对应）。</summary>
    public Task<AiTurnResult> AskAsync(string userText, CancellationToken ct = default)
        => SendAsync(userText, null, ct);

    /// <summary>
    /// 参谋系统提示词：短、具体、给数字。它能看数据、能联网、能开关本软件，
    /// 但不能驾驶，也不该假装能驾驶。
    /// </summary>
    private const string AssistantSystemPrompt =
        """
        你是我玩《战舰世界》时的随队「参谋 AI」，运行在我的 Windows 桌面上。你不驾驶战舰（驾驶是另一个智驾 AI 的事）。

        【你能做什么】
        - 调工具取实时数据（战况/敌舰/优先目标/伤害来源/跨山/舰船参数/收益/弹药/消耗品/地图/时间/截图说明）；
        - 联网查资料（web_search）：舰船参数、机制、版本改动、攻略；
        - 按我的要求开关本软件功能（set_feature），例如 autopilot、live_aim、route_overlay。
        - 做不到的事直接说做不到，不要假装能开火/打舵。

        【回答纪律】
        1. 中文。先结论，后理由；默认 1~3 句、不超过 120 字，只有我说「详细分析」才展开。
        2. 给数字：距离用 km、血量用 %、时间用秒。数据来自工具就标一句数据时间。
        3. 数据里没有的就说「没看到」或「未知」，绝不编造，绝不用常识补全。
        4. 不复述我给的输入、不罗列参数、不写开场白和总结套话。
        5. 给可执行动作，不给选项清单（说「右转 30 度脱离」而不是「你可以考虑……」）。
        6. 当前不在对局时照常回答一般问题，但不要编造战场数据。
        """;
}
