using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using WoWSBattleAssistant.Models;

namespace WoWSBattleAssistant.Services.AI;

/// <summary>
/// 结构化输出的公共执行流程（两个后端共用）。
///
/// 【为什么不放在接口里做默认实现】
/// DeepSeek 后端不继承 <see cref="OpenAICompatibleAnalyzer"/>，接口默认实现它拿不到。
/// 抽成静态类，两个后端各自调用，逻辑只有一份。
/// </summary>
public static class StructuredCallRunner
{
    /// <summary>
    /// 执行一次结构化调用：抽取 → 校验 → 纠偏重试 → 降级。
    /// </summary>
    /// <param name="call">实际发起纯文本补全的委托（两个后端各自的实现）。</param>
    public static async Task<StructuredResult> RunAsync(
        Func<string, string, CancellationToken, Task<AiTextResult>> call,
        string systemPrompt,
        string userPrompt,
        IReadOnlyList<StructuredSchema> schema,
        Action<string>? onRaw = null,
        CancellationToken ct = default)
    {
        var r = await call(systemPrompt, userPrompt, ct).ConfigureAwait(false);
        if (!r.Success)
            return new StructuredResult { Success = false, Error = r.Error ?? "AI 调用失败" };

        var raw = r.Content ?? "";
        onRaw?.Invoke(raw);

        if (!StructuredOutput.TryExtractJson(raw, out var obj, out var extractError))
            return new StructuredResult { Success = false, Error = extractError ?? "无法解析 JSON", Raw = raw };

        var errors = StructuredOutput.Validate(obj!, schema);
        if (errors.Count == 0)
            return Pack(obj!, schema, raw);

        // ---- 纠偏重试：把具体错误回灌给模型，让它自己改一次 ----
        //
        // 这是 DSH "structured_output 校验失败 → 转成 isError 工具结果让模型同 turn 自纠"
        // 的简化版：我们走网页版协议拿不到 tools 字段，只能在 prompt 层做。
        // 只重试一次——两次还不对说明是模型/提示词的系统性问题，再刷只是烧额度。
        AppLog.Warn($"结构化输出校验未通过（{errors.Count} 项），发起一次纠偏重试：{string.Join("；", errors)}");
        var correction = StructuredOutput.BuildCorrectionPrompt(errors);
        var r2 = await call(systemPrompt, userPrompt + "\n\n" + correction, ct).ConfigureAwait(false);
        if (!r2.Success)
            return new StructuredResult { Success = false, Error = r2.Error ?? "纠偏重试失败", Raw = raw };

        raw = r2.Content ?? "";
        onRaw?.Invoke(raw);
        if (!StructuredOutput.TryExtractJson(raw, out obj, out extractError))
            return new StructuredResult
            {
                Success = false,
                Degraded = true,
                Error = extractError ?? "纠偏后仍无法解析 JSON",
                Raw = raw,
            };

        errors = StructuredOutput.Validate(obj!, schema);
        if (errors.Count > 0)
            return new StructuredResult
            {
                Success = false,
                Degraded = true,
                Error = "纠偏后仍不符合结构要求：" + string.Join("；", errors),
                Raw = raw,
            };

        return Pack(obj!, schema, raw);
    }

    private static StructuredResult Pack(System.Text.Json.Nodes.JsonObject obj,
                                         IReadOnlyList<StructuredSchema> schema, string raw)
    {
        var ok = new StructuredResult { Success = true, Raw = raw };
        foreach (var f in schema)
            ok.Fields[f.Name] = obj[f.Name];
        return ok;
    }
}
