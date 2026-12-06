using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace WoWSBattleAssistant.Services.AI;

// ============================================================
//  DeepSeek 官方 API 用量账本（2026-11-14）
//
//  为什么落盘成 JSONL：
//    · 每条请求一行 JSON，追加写（AppendAllText）本身够快，崩溃也最多丢最后一行；
//    · 不用数据库、不引第三方包，用户可以直接用记事本/Excel 打开看；
//    · 行数多时按 8MB 轮转，不会把磁盘写满。
//
//  落盘位置：%APPDATA%\WoWSBattleAssistant\ai\usage.jsonl
//            （超过 8MB 轮转成 usage.1.jsonl，只保留一份旧文件，口径同 AppLog）
//
//  设计红线：
//    · **绝不因为统计失败影响主流程**：所有读写都在 try/catch 里，失败只记 AppLog.Warn；
//    · 线程安全：所有公开方法都进 lock（调用方可能是 UI 线程 / 后台线程 / 多个会话并发）。
// ============================================================

/// <summary>
/// AI 用量账本。默认单例 <see cref="Shared"/>，也可以自己 new 一个（测试或换路径）。
/// </summary>
public sealed class AiUsageLedger
{
    /// <summary>单文件大小上限（8MB），超过就轮转。</summary>
    private const long MaxFileBytes = 8L * 1024 * 1024;

    /// <summary>轮转后的旧文件名。</summary>
    private const string RotatedFileName = "usage.1.jsonl";

    private const string CurrentFileName = "usage.jsonl";

    /// <summary>进程内共享实例。传输层直接用它记账。</summary>
    public static AiUsageLedger Shared { get; } = new();

    private readonly object _lock = new();
    private readonly string _directory;
    private readonly string _filePath;

    /// <summary>
    /// 统计总开关（默认开）。关掉后 Record 直接返回，不写盘、不建目录；
    /// 读取类方法仍然可用（看历史账本）。给"我不想留 Token 账"的用户一个开关。
    /// </summary>
    public bool Enabled { get; set; } = true;

    /// <summary>用默认路径（%APPDATA%\WoWSBattleAssistant\ai）创建。</summary>
    public AiUsageLedger()
        : this(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "WoWSBattleAssistant",
            "ai"))
    {
    }

    /// <summary>指定目录创建（主要给自检 / 单测用，正常业务用默认构造）。</summary>
    public AiUsageLedger(string directory)
    {
        _directory = directory;
        _filePath = Path.Combine(directory, CurrentFileName);
    }

    /// <summary>当前正在写的账本文件绝对路径。</summary>
    public string FilePath => _filePath;

    /// <summary>
    /// 记一笔用量。任何字段缺失都能接受（usage 为 null 就记 0）。
    /// </summary>
    /// <param name="provider">提供方，固定 "deepseek"（留着以后接别的官方 API）。</param>
    /// <param name="model">模型名，如 deepseek-flash / deepseek-v4-pro。</param>
    /// <param name="usage">token 用量；响应里没给 usage 就传 null。</param>
    /// <param name="elapsedMs">本次请求端到端耗时（毫秒）。</param>
    /// <param name="isStream">是否走了 SSE 流式。</param>
    /// <param name="source">来源标签：pilot（智驾）/ assistant（辅助会话）/ spot（点亮决策）/ analysis（战局分析）…</param>
    public void Record(string provider, string model, AiUsage? usage, long elapsedMs, bool isStream, string source)
    {
        if (!Enabled) return;
        try
        {
            var entry = new AiUsageEntry
            {
                Timestamp = DateTimeOffset.Now,
                Provider = string.IsNullOrWhiteSpace(provider) ? "unknown" : provider.Trim(),
                Model = string.IsNullOrWhiteSpace(model) ? "unknown" : model.Trim(),
                PromptTokens = usage?.PromptTokens ?? 0,
                CompletionTokens = usage?.CompletionTokens ?? 0,
                TotalTokens = usage?.TotalTokens ?? 0,
                CachedTokens = usage?.CachedTokens ?? 0,
                ElapsedMs = elapsedMs < 0 ? 0 : elapsedMs,
                Stream = isStream,
                Source = string.IsNullOrWhiteSpace(source) ? "unknown" : source.Trim(),
            };
            // 单行 JSON：不缩进，字段名短，方便用 grep/awk 直接算账。
            var line = JsonSerializer.Serialize(entry, LedgerJson.Options);
            lock (_lock)
            {
                Directory.CreateDirectory(_directory);
                RotateIfTooLarge();
                File.AppendAllText(_filePath, line + Environment.NewLine, Encoding.UTF8);
            }
        }
        catch (Exception ex)
        {
            AppLog.Warn($"AI 用量账本写入失败（不影响主流程）：{ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>
    /// 今日汇总：请求次数 / 各项 token 总量（含命中缓存的输入 token）。
    /// 会同时读当前文件和轮转出去的旧文件，避免刚轮转就"今日数据清零"。
    /// </summary>
    public AiUsageDaySummary GetTodaySummary()
    {
        var summary = new AiUsageDaySummary { Date = DateTime.Today };
        try
        {
            lock (_lock)
            {
                foreach (var entry in ReadAllEntriesLocked())
                {
                    if (entry.Timestamp.LocalDateTime.Date != summary.Date) continue;
                    summary.Requests++;
                    summary.PromptTokens += entry.PromptTokens;
                    summary.CompletionTokens += entry.CompletionTokens;
                    summary.TotalTokens += entry.TotalTokens;
                    summary.CachedTokens += entry.CachedTokens;
                    summary.ElapsedMs += entry.ElapsedMs;
                    summary.StreamRequests += entry.Stream ? 1 : 0;
                }
            }
        }
        catch (Exception ex)
        {
            AppLog.Warn($"AI 用量账本读取失败（今日汇总）：{ex.GetType().Name}: {ex.Message}");
        }
        return summary;
    }

    /// <summary>
    /// 最近 N 条记录（**新的在前**）。坏行直接跳过，不抛异常。
    /// </summary>
    public IReadOnlyList<AiUsageEntry> GetRecent(int count)
    {
        if (count <= 0) return Array.Empty<AiUsageEntry>();
        var result = new List<AiUsageEntry>(count);
        try
        {
            lock (_lock)
            {
                foreach (var entry in ReadAllEntriesLocked())
                {
                    result.Add(entry);
                    if (result.Count >= count) break;
                }
            }
        }
        catch (Exception ex)
        {
            AppLog.Warn($"AI 用量账本读取失败（最近 {count} 条）：{ex.GetType().Name}: {ex.Message}");
        }
        return result;
    }

    /// <summary>
    /// 按时间倒序读出全部记录（先读当前文件，再读轮转文件补齐）。
    /// 调用方必须已持有 <see cref="_lock"/>。
    /// </summary>
    private List<AiUsageEntry> ReadAllEntriesLocked()
    {
        var entries = new List<AiUsageEntry>();
        ReadFileInto(Path.Combine(_directory, RotatedFileName), entries);
        ReadFileInto(_filePath, entries);
        // 两个文件各自按时间正序，合并后整体倒序（文件不大，8MB 上限，排一次没问题）。
        entries.Sort((a, b) => b.Timestamp.CompareTo(a.Timestamp));
        return entries;
    }

    private static void ReadFileInto(string path, List<AiUsageEntry> sink)
    {
        if (!File.Exists(path)) return;
        foreach (var line in File.ReadLines(path, Encoding.UTF8))
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            try
            {
                var entry = JsonSerializer.Deserialize<AiUsageEntry>(line, LedgerJson.Options);
                if (entry != null) sink.Add(entry);
            }
            catch
            {
                // 半行/坏行（比如上次进程被杀）跳过即可，不能因为一行坏数据让统计整体失败
            }
        }
    }

    /// <summary>写之前检查大小，超过 8MB 就轮转为 usage.1.jsonl（覆盖旧的）。调用方已持锁。</summary>
    private void RotateIfTooLarge()
    {
        try
        {
            var info = new FileInfo(_filePath);
            if (!info.Exists || info.Length < MaxFileBytes) return;
            File.Move(_filePath, Path.Combine(_directory, RotatedFileName), overwrite: true);
        }
        catch (Exception ex)
        {
            // 轮转失败（文件被占用等）就继续往原文件追加，绝不能因为统计把主流程搞崩
            AppLog.Warn($"AI 用量账本轮转失败：{ex.GetType().Name}: {ex.Message}");
        }
    }

    private static class LedgerJson
    {
        public static readonly JsonSerializerOptions Options = new()
        {
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            PropertyNameCaseInsensitive = true,
        };
    }
}

/// <summary>账本里的一行（一次请求）。</summary>
public sealed class AiUsageEntry
{
    /// <summary>请求完成时间（带时区偏移，跨时区/夏令时都能还原）。</summary>
    [JsonPropertyName("ts")] public DateTimeOffset Timestamp { get; set; }

    [JsonPropertyName("provider")] public string Provider { get; set; } = "";

    [JsonPropertyName("model")] public string Model { get; set; } = "";

    [JsonPropertyName("prompt_tokens")] public int PromptTokens { get; set; }

    [JsonPropertyName("completion_tokens")] public int CompletionTokens { get; set; }

    [JsonPropertyName("total_tokens")] public int TotalTokens { get; set; }

    /// <summary>命中上下文硬盘缓存的输入 token（这部分最便宜）。</summary>
    [JsonPropertyName("cached_tokens")] public int CachedTokens { get; set; }

    /// <summary>端到端耗时（毫秒）。</summary>
    [JsonPropertyName("elapsed_ms")] public long ElapsedMs { get; set; }

    /// <summary>是否流式请求。</summary>
    [JsonPropertyName("stream")] public bool Stream { get; set; }

    /// <summary>来源标签：pilot / assistant / spot / analysis …</summary>
    [JsonPropertyName("source")] public string Source { get; set; } = "";
}

/// <summary>某一天的用量汇总。</summary>
public sealed class AiUsageDaySummary
{
    public DateTime Date { get; set; }
    public int Requests { get; set; }
    public long PromptTokens { get; set; }
    public long CompletionTokens { get; set; }
    public long TotalTokens { get; set; }
    public long CachedTokens { get; set; }
    public long ElapsedMs { get; set; }
    public int StreamRequests { get; set; }

    /// <summary>一行中文摘要，直接能塞日志/界面。</summary>
    public override string ToString()
        => $"{Date:yyyy-MM-dd}：请求 {Requests} 次（流式 {StreamRequests}），" +
           $"token {TotalTokens}（输入 {PromptTokens} / 输出 {CompletionTokens} / 命中缓存 {CachedTokens}）";
}
