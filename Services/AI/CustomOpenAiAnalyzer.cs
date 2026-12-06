namespace WoWSBattleAssistant.Services.AI;

/// <summary>
/// 自定义 OpenAI 兼容提供方（对应 DSH 客户端"接入自定义模型"的做法）。
///
/// 【为什么需要】
/// 可用的模型远不止三家：DSH 模型列表里就有 DeepSeek-V4.1-Flash / V4-Pro、GLM-5.3(-Flash)、
/// Kimi-K3(.1-Pro)、MiniMax-M3.1-Flash、Xiaomi MiMo-V2.6-Pro、Step-5-Preview、Space-Bunny 等。
/// 它们大多提供 OpenAI 兼容端点，所以只要用户填 BaseUrl + Model + Key 就能接进来，
/// 不必为每个厂商各写一个类。
///
/// 【视觉能力】由用户勾选（<see cref="AppSettings.CustomVision"/>）：
/// 有视觉的模型（如 DeepSeek-V4.1-Flash、GLM-5.3）勾上就能带图分析；纯文本模型不勾，避免 400。
/// </summary>
public sealed class CustomOpenAiAnalyzer : OpenAICompatibleAnalyzer
{
    private readonly string _baseUrl;
    private readonly string _apiKey;
    private readonly string _model;
    private readonly bool _vision;

    public CustomOpenAiAnalyzer(string? baseUrl, string? apiKey, string? model, bool vision)
    {
        _baseUrl = string.IsNullOrWhiteSpace(baseUrl) ? "https://api.openai.com/v1" : baseUrl!.Trim().TrimEnd('/');
        _apiKey = apiKey ?? "";
        _model = string.IsNullOrWhiteSpace(model) ? "gpt-4o-mini" : model!.Trim();
        _vision = vision;
    }

    protected override string BaseUrl => _baseUrl;
    protected override string Model => _model;
    protected override string ApiKey => _apiKey;
    public override string ProviderName => $"自定义（{_model}）";

    protected override bool SupportsVision => _vision;
}
