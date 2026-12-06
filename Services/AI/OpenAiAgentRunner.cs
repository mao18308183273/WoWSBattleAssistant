using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using WoWSBattleAssistant.Models;

namespace WoWSBattleAssistant.Services.AI;

/// <summary>
/// OpenAI 兼容的原生工具循环：assistant.tool_calls → 本地只读工具 → role=tool 回灌。
/// 最多 6 步；同一轮最多执行 3 个工具；429/5xx/网络抖动做有限退避重试。
/// </summary>
internal static class OpenAiAgentRunner
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(2) };
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static async Task<AiTextResult> RunAsync(
        string baseUrl, string model, string apiKey, string provider,
        double temperature, int maxTokens,
        string systemPrompt, string userPrompt,
        IReadOnlyList<(string Role, string Text)> history,
        Func<string, Task<string>> executeTool,
        CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var result = new AiTextResult { ProviderName = provider };
        try
        {
            if (string.IsNullOrWhiteSpace(apiKey))
                throw new InvalidOperationException($"未配置 {provider} 的 API Key，请在设置中填写。");

            var messages = new List<JsonObject>
            {
                new() { ["role"] = "system", ["content"] = systemPrompt }
            };
            foreach (var item in history.TakeLast(20))
            {
                if (string.IsNullOrWhiteSpace(item.Text)) continue;
                messages.Add(new JsonObject
                {
                    ["role"] = item.Role == "assistant" ? "assistant" : "user",
                    ["content"] = item.Text
                });
            }
            messages.Add(new JsonObject { ["role"] = "user", ["content"] = userPrompt });

            var tools = new JsonArray();
            foreach (var (name, desc) in AiToolProtocol.Tools)
            {
                tools.Add(new JsonObject
                {
                    ["type"] = "function",
                    ["function"] = new JsonObject
                    {
                        ["name"] = name,
                        ["description"] = desc,
                        ["parameters"] = new JsonObject
                        {
                            ["type"] = "object",
                            ["properties"] = new JsonObject(),
                            ["additionalProperties"] = false
                        }
                    }
                });
            }

            for (int step = 1; step <= 6; step++)
            {
                ct.ThrowIfCancellationRequested();
                var payload = new JsonObject
                {
                    ["model"] = model,
                    ["messages"] = new JsonArray(messages.Select(m => m.DeepClone()).ToArray()),
                    ["tools"] = tools.DeepClone(),
                    ["tool_choice"] = "auto",
                    ["temperature"] = temperature,
                    ["max_tokens"] = maxTokens,
                    ["stream"] = false
                };

                var response = await SendWithRetryAsync(baseUrl, apiKey, payload.ToJsonString(JsonOptions), ct);
                if (!response.Success)
                {
                    result.Error = response.Error;
                    result.Elapsed = sw.Elapsed;
                    return result;
                }

                using var doc = JsonDocument.Parse(response.Body!);
                var message = doc.RootElement.GetProperty("choices")[0].GetProperty("message");
                var assistant = JsonNode.Parse(message.GetRawText())!.AsObject();
                messages.Add(assistant);

                if (message.TryGetProperty("tool_calls", out var callsElement) &&
                    callsElement.ValueKind == JsonValueKind.Array && callsElement.GetArrayLength() > 0)
                {
                    var jobs = new List<(string Id, string Name, Task<string> Work)>();
                    foreach (var call in callsElement.EnumerateArray().Take(3))
                    {
                        var id = call.TryGetProperty("id", out var idEl) ? idEl.GetString() ?? Guid.NewGuid().ToString("N") : Guid.NewGuid().ToString("N");
                        var fn = call.GetProperty("function");
                        var name = fn.GetProperty("name").GetString() ?? "";
                        if (!AiToolProtocol.Tools.Any(t => t.Name == name)) continue;
                        jobs.Add((id, name, executeTool(name)));
                    }
                    await Task.WhenAll(jobs.Select(j => j.Work));
                    foreach (var job in jobs)
                    {
                        messages.Add(new JsonObject
                        {
                            ["role"] = "tool",
                            ["tool_call_id"] = job.Id,
                            ["name"] = job.Name,
                            ["content"] = await job.Work
                        });
                    }
                    AppLog.Info($"AI 工具循环：第 {step} 步执行 {jobs.Count} 个工具（{string.Join("、", jobs.Select(j => j.Name))}）");
                    continue;
                }

                var content = message.TryGetProperty("content", out var contentEl) && contentEl.ValueKind == JsonValueKind.String
                    ? contentEl.GetString() ?? "" : "";
                if (string.IsNullOrWhiteSpace(content))
                {
                    result.Error = $"{provider} 未返回正文（步骤 {step}）。";
                    result.Elapsed = sw.Elapsed;
                    return result;
                }
                result.Success = true;
                result.Content = content.Trim();
                result.Elapsed = sw.Elapsed;
                return result;
            }

            result.Error = "工具调用超过 6 步仍未给出结论，已停止以避免循环。";
            result.Elapsed = sw.Elapsed;
            return result;
        }
        catch (OperationCanceledException)
        {
            result.Error = "已取消。";
        }
        catch (Exception ex)
        {
            result.Error = ex.Message;
            AppLog.Warn("AI 原生工具循环失败: " + ex);
        }
        result.Elapsed = sw.Elapsed;
        return result;
    }

    private sealed record HttpResult(bool Success, string? Body, string? Error);

    private static async Task<HttpResult> SendWithRetryAsync(string baseUrl, string apiKey, string payload, CancellationToken ct)
    {
        for (int attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Post, baseUrl.TrimEnd('/') + "/chat/completions");
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
                req.Content = new StringContent(payload, Encoding.UTF8, "application/json");
                using var resp = await Http.SendAsync(req, ct);
                var body = await resp.Content.ReadAsStringAsync(ct);
                if (resp.IsSuccessStatusCode) return new HttpResult(true, body, null);

                bool retry = (int)resp.StatusCode == 429 || (int)resp.StatusCode >= 500;
                if (!retry || attempt == 2)
                    return new HttpResult(false, null, $"API 返回 {(int)resp.StatusCode} {resp.StatusCode}: {Truncate(body, 500)}");
            }
            catch (HttpRequestException ex) when (attempt < 2)
            {
                AppLog.Warn("AI 请求网络失败，准备重试: " + ex.Message);
            }
            catch (TaskCanceledException ex) when (!ct.IsCancellationRequested && attempt < 2)
            {
                AppLog.Warn("AI 请求超时，准备重试: " + ex.Message);
            }
            await Task.Delay(TimeSpan.FromMilliseconds(500 * (1 << attempt)), ct);
        }
        return new HttpResult(false, null, "请求失败。");
    }

    private static string Truncate(string text, int max) => text.Length <= max ? text : text[..max] + "…";
}
