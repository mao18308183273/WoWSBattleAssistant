using System.IO;
using System.Text.Json;
using System.Windows;
using WoWSBattleAssistant.Models;
using WoWSBattleAssistant.Services.Speech;

namespace WoWSBattleAssistant.Services;

/// <summary>
/// 配置持久化。存储到 %AppData%\WoWSBattleAssistant\settings.json
/// </summary>
public static class SettingsStore
{
    /// <summary>
    /// Save/Load 共用锁。
    /// 本程序有 30+ 处保存调用（设置页、主窗口、浮窗拖动、分析回调），
    /// 并发 File.WriteAllText 会互相踩：后到者抛 IOException 被吞 → 用户改的设置重启即消失。
    /// </summary>
    private static readonly object SaveLock = new object();

    private static readonly string Dir =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "WoWSBattleAssistant");

    private static readonly string FilePath = Path.Combine(Dir, "settings.json");

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new RectJsonConverter() }
    };

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                var json = File.ReadAllText(FilePath);
                var s = JsonSerializer.Deserialize<AppSettings>(json, JsonOpts);
                if (s != null)
                {
                    // 迁移后立刻落盘：否则每次启动都要重新推断一遍，
                    // 而且旧字段（VoskModelPath）会一直留在文件里，用户打开 json 会困惑。
                    if (MigrateLegacySpeechSettings(s, json))
                    {
                        try
                        {
                            var migrated = JsonSerializer.Serialize(s, JsonOpts);
                            File.WriteAllText(FilePath, migrated, new System.Text.UTF8Encoding(false));
                            AppLog.Info("旧语音配置已迁移并写回 settings.json");
                        }
                        catch (Exception ex)
                        {
                            // 写不进去不影响本次运行（内存里已经是新值）
                            AppLog.Warn("迁移后的配置写回失败（本次运行不受影响）: " + ex.Message);
                        }
                    }
                    return s;
                }
            }
        }
        catch (Exception ex)
        {
            AppLog.Warn($"配置加载失败，使用默认值: {ex.Message}");
        }
        return new AppSettings();
    }

    /// <summary>
    /// 旧版语音配置迁移（Vosk → sherpa）。返回 true 表示确实迁移过（调用方据此写回文件）。
    ///
    /// 【为什么要单独判一次】
    /// 枚举数值是跟着声明顺序走的，而这次枚举从 {System=0, Vosk=1} 改成了 {Sherpa=0, System=1}。
    /// 直接反序列化会把老配置里的 1（曾经是 Vosk）读成 System、0（曾经是 System）读成 Sherpa——
    /// 用户会莫名其妙换引擎，且看不出原因。这里按"JSON 里还留着 VoskModelPath"这个特征判断
    /// 配置来自旧版本，再按旧语义映射：
    ///   · 旧 1（Vosk）→ Sherpa：本地离线引擎的直接继任者，语义最接近；
    ///   · 旧 0（System）→ System：保持不变。
    /// 迁移后旧的 VoskModelPath 直接丢弃（模型格式完全不同，不可能复用）。
    ///
    /// 【阈值也要重置】
    /// 旧值 0.4 是 SAPI 的"识别置信度"；新语义是"与命令模板的最小相似度(1-CER)"，
    /// 0.4 相当于允许 60% 的字错 —— 太宽松，实际会把"我要不要撤""还多少人"之类
    /// 半像不像的闲话当成指令。直接沿用旧值等于迁移后立刻误触发，所以回到默认 0.55。
    /// </summary>
    private static bool MigrateLegacySpeechSettings(AppSettings s, string json)
    {
        try
        {
            bool isLegacy = json.Contains("\"VoskModelPath\"", StringComparison.Ordinal)
                            && !json.Contains("\"SherpaModelPath\"", StringComparison.Ordinal);
            if (!isLegacy) return false;

            // 旧语义：0 = System，1 = Vosk(已删除)
            int raw = ReadRawSpeechEngine(json);
            s.SpeechEngine = raw == 0 ? SpeechEngineKind.System : SpeechEngineKind.Sherpa;
            s.SherpaModelPath = string.Empty;      // 旧 Vosk 模型路径一律忽略
            s.VoiceConfidenceThreshold = 0.55;     // 语义变了，旧值不可直接沿用（见上面的说明）
            AppLog.Info($"已迁移旧语音配置：SpeechEngine {raw} → {s.SpeechEngine}，Vosk 模型路径已忽略，阈值重置为 0.55");
            return true;
        }
        catch (Exception ex)
        {
            AppLog.Warn("旧语音配置迁移失败（忽略）: " + ex.Message);
            return false;
        }
    }

    /// <summary>从原始 JSON 里抠出 SpeechEngine 的数字值（避免依赖反序列化后的枚举值）。</summary>
    private static int ReadRawSpeechEngine(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("SpeechEngine", out var el))
            {
                if (el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out int n)) return n;
                if (el.ValueKind == JsonValueKind.String && int.TryParse(el.GetString(), out int sn)) return sn;
            }
        }
        catch { }
        return -1;
    }

    public static void Save(AppSettings settings)
    {
        try
        {
            Directory.CreateDirectory(Dir);
            var json = JsonSerializer.Serialize(settings, JsonOpts);

            // 原子写：先写临时文件再替换。
            // 直接 File.WriteAllText 写到一半崩溃/断电会留下半截 JSON，
            // 而 Load 解析失败会静默回落成默认配置 —— 用户的 API Key、游戏路径、
            // 小地图框选区域会一次性全部丢失，且没有任何提示。
            lock (SaveLock)
            {
                var tmp = FilePath + ".tmp";
                File.WriteAllText(tmp, json);

                if (File.Exists(FilePath))
                {
                    try
                    {
                        // 保留一份上一版，解析失败时可以人工救回
                        File.Replace(tmp, FilePath, FilePath + ".bak", ignoreMetadataErrors: true);
                    }
                    catch (Exception)
                    {
                        // 某些文件系统（网络盘/只读目录）不支持 Replace，退化为覆盖
                        File.Copy(tmp, FilePath, overwrite: true);
                        try { File.Delete(tmp); } catch { }
                    }
                }
                else
                {
                    File.Move(tmp, FilePath);
                }
            }
        }
        catch (Exception ex)
        {
            AppLog.Warn($"配置保存失败: {ex.Message}");
        }
    }

    /// <summary>把逻辑坐标 Rect 序列化为 "x,y,w,h" 之外的友好形式（已由 JsonSerializer 处理）</summary>
    public static string GetSettingsPath() => FilePath;
}

/// <summary>Rect 的 JSON 转换器（System.Text.Json 默认对 Rect 支持有限，这里手动处理）</summary>
public sealed class RectJsonConverter : System.Text.Json.Serialization.JsonConverter<Rect>
{
    public override Rect Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Null) return Rect.Empty;

        if (reader.TokenType == JsonTokenType.String)
        {
            var s = reader.GetString();
            if (string.Equals(s, "Empty", StringComparison.OrdinalIgnoreCase)) return Rect.Empty;

            var parts = s?.Split(',');
            if (parts != null && parts.Length == 4 &&
                double.TryParse(parts[0], out var x) &&
                double.TryParse(parts[1], out var y) &&
                double.TryParse(parts[2], out var w) &&
                double.TryParse(parts[3], out var h))
            {
                return new Rect(x, y, w, h);
            }
        }
        else if (reader.TokenType == JsonTokenType.StartObject)
        {
            double x = 0, y = 0, w = 0, h = 0;
            bool isEmpty = false;
            while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
            {
                var prop = reader.GetString();
                reader.Read();
                if (string.Equals(prop, "IsEmpty", StringComparison.OrdinalIgnoreCase))
                {
                    isEmpty = reader.GetBoolean();
                    continue;
                }
                var val = reader.GetDouble();
                switch (prop)
                {
                    case "X": case "x": x = val; break;
                    case "Y": case "y": y = val; break;
                    case "Width": case "width": w = val; break;
                    case "Height": case "height": h = val; break;
                }
            }
            return isEmpty ? Rect.Empty : new Rect(x, y, w, h);
        }
        return Rect.Empty;
    }

    public override void Write(Utf8JsonWriter writer, Rect value, JsonSerializerOptions options)
    {
        // Rect.Empty 的 X/Y=+∞, Width/Height=-∞, 无法直接写成 JSON 数字,单独标记
        if (value.IsEmpty)
        {
            writer.WriteStartObject();
            writer.WriteBoolean("IsEmpty", true);
            writer.WriteEndObject();
            return;
        }
        writer.WriteStartObject();
        writer.WriteNumber("X", value.X);
        writer.WriteNumber("Y", value.Y);
        writer.WriteNumber("Width", value.Width);
        writer.WriteNumber("Height", value.Height);
        writer.WriteEndObject();
    }
}
