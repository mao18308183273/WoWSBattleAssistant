using System.Threading.Tasks;
using WoWSBattleAssistant.Models;

namespace WoWSBattleAssistant.Services.AI;

/// <summary>根据配置创建对应的 AI 分析器</summary>
public static class AIAnalyzerFactory
{
    /// <summary>异步创建分析器。DeepSeek 分支可能需要在网络自动获取 Token，必须异步等待，
    /// 避免在 UI 线程用 .Result 同步阻塞造成死锁（sync-over-async）。</summary>
    public static async Task<IAIBattleAnalyzer> CreateAsync(AppSettings settings)
    {
        IAIBattleAnalyzer analyzer = settings.AiProvider switch
        {
            AiProvider.Glm => new GlmBattleAnalyzer(settings.GlmApiKey, settings.GlmModel),
            AiProvider.Qwen => new QwenVlBattleAnalyzer(settings.QwenApiKey, settings.QwenModel),
            AiProvider.DeepSeekApi => new DeepSeekApiAnalyzer(settings.DeepSeekApiKey, settings.DeepSeekApiModel),
            AiProvider.CustomOpenAi => new CustomOpenAiAnalyzer(
                settings.CustomBaseUrl, settings.CustomApiKey, settings.CustomModel, settings.CustomVision),
            AiProvider.DeepSeek => await CreateDeepSeekAsync(settings).ConfigureAwait(false),
            _ => throw new ArgumentOutOfRangeException(nameof(settings.AiProvider))
        };
        // 统一注入采样参数（三家提供方共用同一套请求体构造）。
        // 之前温度 / max_tokens 是硬编码的，用户调不了（审计发现的缺陷）。
        if (analyzer is OpenAICompatibleAnalyzer oc)
        {
            oc.Temperature = Math.Clamp(settings.AiTemperature, 0.0, 1.5);
            oc.MaxOutputTokens = Math.Clamp(settings.AiMaxOutputTokens, 256, 32768);
        }
        return analyzer;
    }

    private static async Task<IAIBattleAnalyzer> CreateDeepSeekAsync(AppSettings settings)
    {
        var token = settings.DeepSeekToken;
        var cookie = settings.DeepSeekCookie;

        // 如果 Token 为空但 Cookie 不为空，尝试自动获取 Token
        if (string.IsNullOrWhiteSpace(token) && !string.IsNullOrWhiteSpace(cookie))
        {
            try
            {
                var fetched = await DeepSeek.DeepSeekVisionAnalyzer
                    .TryFetchTokenAsync(cookie)
                    .ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(fetched))
                {
                    token = fetched;
                    // 回写到 settings，下次无需再次获取
                    settings.DeepSeekToken = token;
                    AppLog.Info("已从 Cookie 自动获取 DeepSeek Token。");
                }
            }
            catch { /* 自动获取失败不影响后续流程 */ }
        }

        if (!string.IsNullOrWhiteSpace(token))
            return new DeepSeek.DeepSeekVisionAnalyzer(token, cookie, settings.EnableDeepSeekThinking,
                settings.DeepSeekModelType);

        // ---- 没有 Token：不要卡死整条链路 ----
        //
        // DeepSeek 网页端必须带登录态（Authorization: Bearer <userToken>）才能调用，
        // 没 Token 时网页端会返回 40002/40003。
        // 但"没配 DeepSeek Token"不该等于"整个 AI 功能不可用" ——
        // 本项目里另有两个走官方 API 的视觉后端（智谱 GLM / 通义千问 VL），
        // 只要用户配了其中之一的 API Key，就自动回退过去，让分析照常跑完
        // （小地图截图照样会发过去），而不是整条链路直接失败。
        AppLog.Warn("未配置 DeepSeek Token，DeepSeek 网页端无法以登录态调用，尝试回退到其它官方 API 后端。");

        if (!string.IsNullOrWhiteSpace(settings.GlmApiKey))
        {
            AppLog.Info("已回退到【智谱 GLM】官方 API（设置里已配置 GLM API Key）。");
            return new GlmBattleAnalyzer(settings.GlmApiKey, settings.GlmModel);
        }
        if (!string.IsNullOrWhiteSpace(settings.QwenApiKey))
        {
            AppLog.Info("已回退到【通义千问 VL】官方 API（设置里已配置千问 API Key）。");
            return new QwenVlBattleAnalyzer(settings.QwenApiKey, settings.QwenModel);
        }

        // 三个后端都没配：给出可操作的提示，而不是抛一个含糊的异常。
        throw new InvalidOperationException(
            "没有可用的 AI 后端。\n" +
            "DeepSeek 网页端需要登录态 Token：请到「设置 → AI」填写 DeepSeek Token" +
            "（浏览器登录 chat.deepseek.com → F12 → 应用/Application → 本地存储 → chat.deepseek.com → 复制 userToken）。\n" +
            "或者改用官方 API：在「设置 → AI」把提供方切换为【智谱 GLM】或【通义千问】并填入 API Key。");
    }

    /// <summary>列出各提供方可选模型</summary>
    public static readonly string[] GlmModels = { "glm-4v", "glm-4v-plus" };
    public static readonly string[] QwenModels = { "qwen-vl-plus", "qwen-vl-max" };
}
