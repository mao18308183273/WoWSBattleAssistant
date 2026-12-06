using System;
using System.Diagnostics;
using System.Net.Http;
using System.Threading.Tasks;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using WoWSBattleAssistant.Models;
using WoWSBattleAssistant.Services;
using WoWSBattleAssistant.Services.AI;
using WoWSBattleAssistant.Services.Speech;

namespace WoWSBattleAssistant.Views.Pages;

/// <summary>
/// 设置页（四选项卡）的代码后置。
///
/// 设计约定：
///   · 进页面时 `LoadFrom(settings)` 把配置灌进控件；
///   · 用户改完点「保存」才 `ApplyTo(settings)` 写回 + 持久化，
///     避免边填边写导致半截配置落盘（比如只填了一半的 API Key）。
///   · 数据库（ShipDatabase）由外面传进来，不在这里重新 new ——
///     重新加载知识库要反映到主界面的同一个实例上。
/// </summary>
public partial class SettingsPage : UserControl
{
    private readonly AppSettings _settings;
    private readonly ShipDatabase _database;

    /// <summary>设置被保存后触发，供主窗口刷新状态栏/主题等。</summary>
    public event Action? SettingsSaved;

    public SettingsPage(AppSettings settings, ShipDatabase database)
    {
        InitializeComponent();
        _settings = settings;
        _database = database;
        CmbHotkeyPreset.ItemsSource = HotkeyManager.Presets;
        LoadFrom(settings);
        UpdateProviderPanels();
        UpdateDiagnostics();
        RefreshSpawnDbStatus();
        HookAiAutoSave();

        // 离开设置页就释放按键录制器：否则玩家正在录制时切页/关窗，
        // 低级键盘钩子会一直挂着（HotkeyCapture.Dispose 里有 finally + 超时兜底，但越早摘越好）。
        Unloaded += (_, _) => DisposeHotkeyCapture();
    }

    // ================================================================ AI 区块自动保存
    //
    // 【为什么单独给 AI 区块做自动保存】
    // 用户实测：填了 API Key、改了 provider，但没点「保存」，于是日志里仍然是网页通道
    // （AiProvider=2、DeepSeekApiKey 长度 0），表现成"填了也不生效"。
    // 其它字段保持"点保存才落盘"的约定，避免半截配置；但 AI 区块是"填完就想立刻用"的，
    // 所以这里做 900ms 去抖的自动保存，并在状态栏给出可见反馈。

    private DispatcherTimer? _aiAutoSave;

    private void HookAiAutoSave()
    {
        if (_aiAutoSave != null) return;
        _aiAutoSave = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(900) };
        _aiAutoSave.Tick += (_, _) =>
        {
            _aiAutoSave!.Stop();
            TryAutoSaveAi();
        };

        CmbProvider.SelectionChanged += (_, _) => ScheduleAiAutoSave();
        PbDsApiKey.PasswordChanged += (_, _) => ScheduleAiAutoSave();
        CmbDsApiModel.SelectionChanged += (_, _) => ScheduleAiAutoSave();
        PbCustomKey.PasswordChanged += (_, _) => ScheduleAiAutoSave();
        TxtCustomBase.TextChanged += (_, _) => ScheduleAiAutoSave();
        TxtCustomModel.TextChanged += (_, _) => ScheduleAiAutoSave();
        ChkCustomVision.Checked += (_, _) => ScheduleAiAutoSave();
        ChkCustomVision.Unchecked += (_, _) => ScheduleAiAutoSave();
    }

    private void ScheduleAiAutoSave()
    {
        if (!IsLoaded || _aiAutoSave == null) return;
        _aiAutoSave.Stop();
        _aiAutoSave.Start();
    }

    private void TryAutoSaveAi()
    {
        try
        {
            ApplyTo(_settings);
            SettingsStore.Save(_settings);
            UpdateDiagnostics();
            TxtSaveStatus.Text = $"AI 设置已自动保存 {DateTime.Now:HH:mm:ss}";
            TxtAiSaveStatus.Text = $"已自动保存 {DateTime.Now:HH:mm:ss}，正在验证…";
            AppLog.Info($"设置已自动保存：provider={_settings.AiProvider}，" +
                        $"key={(string.IsNullOrWhiteSpace(_settings.DeepSeekApiKey) ? "空" : "已填")}，" +
                        $"model={_settings.DeepSeekApiModel}");
            SettingsSaved?.Invoke();
            _ = ValidateAiKeyAsync();
        }
        catch (Exception ex)
        {
            AppLog.Warn("AI 设置自动保存失败: " + ex.Message);
        }
    }

    private static readonly System.Net.Http.HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(15) };

    /// <summary>
    /// 自动保存后立刻验证 Key（GET /models）：用户填完 key 最需要的就是一句"有效/无效"。
    /// 只读校验，不消耗 token；网页逆向通道（Token+Cookie）不做这项。
    /// </summary>
    private async Task ValidateAiKeyAsync()
    {
        try
        {
            string? baseUrl = _settings.AiProvider switch
            {
                AiProvider.DeepSeekApi => "https://api.deepseek.com",
                AiProvider.CustomOpenAi => string.IsNullOrWhiteSpace(_settings.CustomBaseUrl)
                    ? null : _settings.CustomBaseUrl.TrimEnd('/'),
                _ => null,
            };
            string? key = _settings.AiProvider switch
            {
                AiProvider.DeepSeekApi => _settings.DeepSeekApiKey,
                AiProvider.CustomOpenAi => _settings.CustomApiKey,
                _ => null,
            };

            if (baseUrl == null) { TxtAiSaveStatus.Text = "已自动保存（该通道无需 Key 验证）"; return; }
            if (string.IsNullOrWhiteSpace(key))
            {
                TxtAiSaveStatus.Text = "已保存，但 API Key 为空 —— 填完会自动再验证一次";
                return;
            }

            using var req = new System.Net.Http.HttpRequestMessage(
                HttpMethod.Get, baseUrl + "/models");
            req.Headers.Authorization =
                new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", key.Trim());
            using var resp = await Http.SendAsync(req);
            var body = await resp.Content.ReadAsStringAsync();

            if (resp.IsSuccessStatusCode)
            {
                int n = 0;
                try
                {
                    using var doc = System.Text.Json.JsonDocument.Parse(body);
                    if (doc.RootElement.TryGetProperty("data", out var arr)) n = arr.GetArrayLength();
                }
                catch { }
                TxtAiSaveStatus.Text = $"✅ Key 有效（{DateTime.Now:HH:mm:ss}）" +
                                       (n > 0 ? $"，可用模型 {n} 个" : "");
                AppLog.Info($"AI Key 验证通过（{_settings.AiProvider}，模型 {n} 个）");
            }
            else if ((int)resp.StatusCode == 401)
            {
                TxtAiSaveStatus.Text = "❌ Key 无效（401）——检查是否复制完整、是否已在该平台创建";
            }
            else
            {
                var brief = body.Length > 120 ? body[..120] : body;
                TxtAiSaveStatus.Text = $"⚠ 验证返回 {(int)resp.StatusCode}：{brief}";
            }
        }
        catch (Exception ex)
        {
            TxtAiSaveStatus.Text = "⚠ 验证失败：" + ex.Message;
        }
    }

    // ================================================================ 载入 / 保存

    private void LoadFrom(AppSettings s)
    {
        // ---- AI 提供方 ----
        SelectByTag(CmbProvider, s.AiProvider.ToString());
        PbDsApiKey.Password = s.DeepSeekApiKey ?? "";
        if (CmbDsApiModel.Items.Count > 0)
            SelectByTag(CmbDsApiModel,
                string.IsNullOrWhiteSpace(s.DeepSeekApiModel) ? "deepseek-flash" : s.DeepSeekApiModel);

        TxtCustomBase.Text = s.CustomBaseUrl ?? "";
        PbCustomKey.Password = s.CustomApiKey ?? "";
        TxtCustomModel.Text = s.CustomModel ?? "";
        ChkCustomVision.IsChecked = s.CustomVision;

        // ---- 智谱 ----
        PbGlmKey.Password = s.GlmApiKey;
        CmbGlmModel.Items.Clear();
        foreach (var m in AIAnalyzerFactory.GlmModels) CmbGlmModel.Items.Add(m);
        if (!string.IsNullOrWhiteSpace(s.GlmModel) && !CmbGlmModel.Items.Contains(s.GlmModel))
            CmbGlmModel.Items.Add(s.GlmModel);
        CmbGlmModel.SelectedItem = string.IsNullOrWhiteSpace(s.GlmModel) ? "glm-4v" : s.GlmModel;

        // ---- 通义 ----
        PbQwenKey.Password = s.QwenApiKey;
        CmbQwenModel.Items.Clear();
        foreach (var m in AIAnalyzerFactory.QwenModels) CmbQwenModel.Items.Add(m);
        if (!string.IsNullOrWhiteSpace(s.QwenModel) && !CmbQwenModel.Items.Contains(s.QwenModel))
            CmbQwenModel.Items.Add(s.QwenModel);
        CmbQwenModel.SelectedItem = string.IsNullOrWhiteSpace(s.QwenModel) ? "qwen-vl-plus" : s.QwenModel;

        // ---- DeepSeek ----
        PbDsToken.Password = s.DeepSeekToken;
        TxtDsCookie.Text = s.DeepSeekCookie;
        ChkDsThinking.IsChecked = s.EnableDeepSeekThinking;
        SelectByTag(CmbDsModelType, string.IsNullOrWhiteSpace(s.DeepSeekModelType) ? "default" : s.DeepSeekModelType);

        // ---- 目录 ----
        TxtShipDataPath.Text = s.ShipDataPath;
        TxtGamePath.Text = s.GamePath;
        TxtPythonPath.Text = s.PythonPath;

        // ---- 战绩查询 ----
        SelectByTag(CmbApiBackend, s.ApiBackend.ToString());
        SelectByTag(CmbServer, string.IsNullOrWhiteSpace(s.Server) ? "cn" : s.Server);
        TxtWgAppId.Text = s.WgApplicationId;

        // ---- 小地图 ----
        ChkMinimapHoldAlt.IsChecked = s.MinimapHoldAlt;
        ChkMinimapZoom.IsChecked = s.MinimapZoomToMax;
        ChkAutoPilot.IsChecked = s.EnableAutoPilot;
        ChkAutoPilotWasd.IsChecked = s.EnableAutoPilotWasd;
        UpdateMinimapRegionText();

        // ---- 系统提示词 ----
        TxtSystemPrompt.Text = s.SystemPrompt;

        // ---- 自适应迭代 ----
        SldLearnMinBattles.Value = Math.Clamp(s.LearnMinBattles, 1, 50);
        TxtLearnMinBattlesValue.Text = ((int)SldLearnMinBattles.Value).ToString();
        ChkLearnApplyProfile.IsChecked = s.LearnApplyProfile;
        ChkInjectProfile.IsChecked = s.LearnInjectProfile;

        // ---- 模组管理 ----
        RefreshProbeModStatus();

        // ---- AI 高级参数 ----
        SldAiTemp.Value = Math.Clamp(s.AiTemperature, 0, 1.5);
        TxtAiTempValue.Text = SldAiTemp.Value.ToString("0.0");
        SldAiMaxTokens.Value = Math.Clamp(s.AiMaxOutputTokens, 256, 16384);
        TxtAiMaxTokensValue.Text = ((int)SldAiMaxTokens.Value).ToString();

        // ---- 语音 ----
        ChkVoiceControl.IsChecked = s.EnableVoiceControl;
        // 滑块的量程是 0.3~0.9；旧配置可能是 0.4（SAPI 时代的置信度），落到量程内即可
        SldThreshold.Value = Math.Clamp(s.VoiceConfidenceThreshold, 0.3, 0.9);
        TxtThresholdValue.Text = SldThreshold.Value.ToString("0.00");
        TxtWakeWord.Text = s.WakeWord;
        ChkVoiceSpeak.IsChecked = s.VoiceSpeakAdvice;
        SldVoiceRate.Value = s.VoiceRate;
        TxtVoiceRateValue.Text = s.VoiceRate.ToString();
        SldVoiceVolume.Value = s.VoiceVolume;
        TxtVoiceVolumeValue.Text = s.VoiceVolume.ToString();

        // 识别引擎 + sherpa 模型
        SelectByTag(CmbSpeechEngine, s.SpeechEngine.ToString());
        ChkAutoSelectEngine.IsChecked = s.AutoSelectSpeechEngine;
        TxtSherpaModelPath.Text = s.SherpaModelPath;
        UpdateSherpaStatus();

        // TTS 音色下拉（列出本机所有 Windows 语音）
        PopulateTtsVoices();
        SelectByTag(CmbTtsVoice, string.IsNullOrWhiteSpace(s.TtsVoiceName) ? "" : s.TtsVoiceName);

        // ---- 其他 ----
        SelectByTag(CmbAccent, string.IsNullOrWhiteSpace(s.AccentColor) ? "#38BDF8" : s.AccentColor);
        SelectByTag(CmbTheme, string.IsNullOrWhiteSpace(s.Theme) ? "dark" : s.Theme);
        ChkEnableBubble.IsChecked = s.EnableLiveBubble;
        ChkEconomyOverlay.IsChecked = s.EnableEconomyOverlay;
        ChkMemoryLab.IsChecked = s.EnableMemoryLab;
        ChkEnableEvents.IsChecked = s.EnableBattleEvents;
        ChkShowSpawnBriefing.IsChecked = s.ShowSpawnBriefingOnStart;
        SldBubbleFontScale.Value = Math.Clamp(s.BubbleFontScale <= 0 ? 1.0 : s.BubbleFontScale, 0.8, 2);
        TxtBubbleFontScaleValue.Text = SldBubbleFontScale.Value.ToString("0.0");
        SldOverlayOpacity.Value = Math.Clamp(s.RouteOverlayOpacity <= 0 ? 0.85 : s.RouteOverlayOpacity, 0.3, 1);
        TxtOverlayOpacityValue.Text = SldOverlayOpacity.Value.ToString("0.00");

        // 小地图抓图（放大 + Alt）
        // 复用「主要设置」里已有的两个开关，这里不再重复设置
        SldZoomPresses.Value = Math.Clamp(s.MinimapZoomPresses, 1, 20);
        TxtZoomPressesValue.Text = ((int)SldZoomPresses.Value).ToString();
        SldAltSettle.Value = Math.Clamp(s.MinimapAltSettleMs, 80, 800);
        TxtAltSettleValue.Text = ((int)SldAltSettle.Value).ToString();
        SldTacticalGap.Value = s.TacticalAskMinGapSeconds;
        TxtTacticalGapValue.Text = s.TacticalAskMinGapSeconds.ToString();

        // ---- 点亮提示（AI 决策）----
        ChkSpotAiDecision.IsChecked = s.EnableSpotAiDecision;
        ChkSpotFallback.IsChecked = s.SpotDecisionFallbackBubble;
        SldSpotSilence.Value = Math.Clamp(s.SpotReSpotSilenceSeconds, 5, 180);
        TxtSpotSilenceValue.Text = ((int)SldSpotSilence.Value).ToString();
        SldSpotGap.Value = Math.Clamp(s.SpotDecisionMinGapSeconds, 1, 60);
        TxtSpotGapValue.Text = ((int)SldSpotGap.Value).ToString();
        SldSpotMaxCalls.Value = Math.Clamp(s.SpotDecisionMaxPerBattle, 1, 40);
        TxtSpotMaxCallsValue.Text = ((int)SldSpotMaxCalls.Value).ToString();

        SldSpotSilence.ValueChanged += (_, _) =>
            TxtSpotSilenceValue.Text = ((int)SldSpotSilence.Value).ToString();
        SldSpotGap.ValueChanged += (_, _) =>
            TxtSpotGapValue.Text = ((int)SldSpotGap.Value).ToString();
        SldSpotMaxCalls.ValueChanged += (_, _) =>
            TxtSpotMaxCallsValue.Text = ((int)SldSpotMaxCalls.Value).ToString();

        ChkEnableRouteOverlay.IsChecked = s.EnableRouteOverlay;
        ChkEnableRealtimeVision.IsChecked = s.EnableRealtimeVision;
        SldVisionInterval.Value = Math.Clamp(s.RealtimeVisionIntervalSeconds, 30, 300);
        TxtVisionIntervalValue.Text = ((int)SldVisionInterval.Value).ToString();

        // ---- 全局热键 ----
        ChkEnableHotkeys.IsChecked = s.EnableHotkeys;
        // 旧配置或手改坏了 id 时回退到默认组合，避免下拉框空白、保存时把 id 写丢。
        // 注意：只有"既不是预设、也不是合法自定义组合"时才回退；玩家录制的组合要原样保留，
        // 否则一进设置页（或保存一次）就把录制结果冲掉（以前 ApplyTo 的回退就是这么丢的）。
        var hotkeyPreset = HotkeyManager.FindPreset(s.AutoPilotHotkey);
        if (hotkeyPreset == null && HotkeyManager.ParseHotkey(s.AutoPilotHotkey) is { } custom)
            hotkeyPreset = new HotkeyManager.HotkeyPreset(
                HotkeyManager.ToId(custom.Modifiers, custom.VirtualKey),
                HotkeyManager.Format(custom.Modifiers, custom.VirtualKey),
                custom.Modifiers, custom.VirtualKey);
        hotkeyPreset ??= HotkeyManager.FindPreset("ctrl+alt+f9");

        _hotkeyId = hotkeyPreset?.Id ?? "ctrl+alt+f9";
        _hotkeyDisplay = hotkeyPreset?.Display ?? "Ctrl+Alt+F9";
        _hotkeyIsCustom = s.AutoPilotHotkeyIsCustom || HotkeyManager.FindPreset(_hotkeyId) == null;
        RefreshHotkeyUi();
        TxtHotkeyTestResult.Text = "";

        SldThreshold.ValueChanged += (_, _) =>
            TxtThresholdValue.Text = SldThreshold.Value.ToString("0.00");
        SldVoiceRate.ValueChanged += (_, _) =>
            TxtVoiceRateValue.Text = ((int)SldVoiceRate.Value).ToString();
        SldVoiceVolume.ValueChanged += (_, _) =>
            TxtVoiceVolumeValue.Text = ((int)SldVoiceVolume.Value).ToString();
        SldTacticalGap.ValueChanged += (_, _) =>
            TxtTacticalGapValue.Text = ((int)SldTacticalGap.Value).ToString();
        SldVisionInterval.ValueChanged += (_, _) =>
            TxtVisionIntervalValue.Text = ((int)SldVisionInterval.Value).ToString();
        SldBubbleFontScale.ValueChanged += (_, _) =>
            TxtBubbleFontScaleValue.Text = SldBubbleFontScale.Value.ToString("0.0");
        SldZoomPresses.ValueChanged += (_, _) =>
            TxtZoomPressesValue.Text = ((int)SldZoomPresses.Value).ToString();
        SldAltSettle.ValueChanged += (_, _) =>
            TxtAltSettleValue.Text = ((int)SldAltSettle.Value).ToString();
        SldOverlayOpacity.ValueChanged += (_, _) =>
            TxtOverlayOpacityValue.Text = SldOverlayOpacity.Value.ToString("0.00");
        SldLearnMinBattles.ValueChanged += (_, _) =>
            TxtLearnMinBattlesValue.Text = ((int)SldLearnMinBattles.Value).ToString();
        SldAiTemp.ValueChanged += (_, _) =>
            TxtAiTempValue.Text = SldAiTemp.Value.ToString("0.0");
        SldAiMaxTokens.ValueChanged += (_, _) =>
            TxtAiMaxTokensValue.Text = ((int)SldAiMaxTokens.Value).ToString();
    }

    private void BtnSave_Click(object sender, RoutedEventArgs e)
    {
        ApplyTo(_settings);
        SettingsStore.Save(_settings);
        UpdateDiagnostics();
        TxtSaveStatus.Text = $"已保存 {DateTime.Now:HH:mm:ss}";
        SettingsSaved?.Invoke();
    }

    private void ApplyTo(AppSettings s)
    {
        // ---- AI ----
        s.AiProvider = (CmbProvider.SelectedItem as ComboBoxItem)?.Tag?.ToString() switch
        {
            "Qwen" => AiProvider.Qwen,
            "DeepSeekApi" => AiProvider.DeepSeekApi,
            "CustomOpenAi" => AiProvider.CustomOpenAi,
            "DeepSeek" => AiProvider.DeepSeek,
            _ => AiProvider.Glm
            };
            s.DeepSeekApiKey = PbDsApiKey.Password.Trim();
            s.DeepSeekApiModel = (CmbDsApiModel.SelectedItem as ComboBoxItem)?.Tag?.ToString()
                                 ?? CmbDsApiModel.Text?.Trim()
                                 ?? "deepseek-flash";
            s.CustomBaseUrl = TxtCustomBase.Text.Trim();
            s.CustomApiKey = PbCustomKey.Password.Trim();
            s.CustomModel = TxtCustomModel.Text.Trim();
            s.CustomVision = ChkCustomVision.IsChecked == true;
        s.GlmApiKey = PbGlmKey.Password;
        s.GlmModel = CmbGlmModel.SelectedItem?.ToString() ?? "glm-4v";
        s.QwenApiKey = PbQwenKey.Password;
        s.QwenModel = CmbQwenModel.SelectedItem?.ToString() ?? "qwen-vl-plus";
        s.DeepSeekToken = PbDsToken.Password;
        s.DeepSeekCookie = TxtDsCookie.Text.Trim();
        s.EnableDeepSeekThinking = ChkDsThinking.IsChecked == true;
        s.DeepSeekModelType = (CmbDsModelType.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "default";

        // ---- 目录 ----
        s.ShipDataPath = TxtShipDataPath.Text.Trim();
        s.GamePath = TxtGamePath.Text.Trim();
        s.PythonPath = TxtPythonPath.Text.Trim();

        // ---- 战绩 ----
        s.ApiBackend = (CmbApiBackend.SelectedItem as ComboBoxItem)?.Tag?.ToString() switch
        {
            "WgPublic" => ApiBackend.WgPublic,
            "Vortex" => ApiBackend.Vortex,
            "WgPublicYuyuko" => ApiBackend.WgPublicYuyuko,
            _ => ApiBackend.Shinoaki
        };
        s.Server = (CmbServer.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "cn";
        s.WgApplicationId = TxtWgAppId.Text.Trim();

        // ---- 小地图 ----
        s.MinimapHoldAlt = ChkMinimapHoldAlt.IsChecked == true;
        s.MinimapZoomToMax = ChkMinimapZoom.IsChecked == true;
        s.EnableAutoPilot = ChkAutoPilot.IsChecked == true;
        s.EnableAutoPilotWasd = ChkAutoPilotWasd.IsChecked == true;

        // ---- 提示词 ----
        s.SystemPrompt = TxtSystemPrompt.Text;

        // ---- 自适应迭代 ----
        s.LearnMinBattles = (int)SldLearnMinBattles.Value;
        s.LearnApplyProfile = ChkLearnApplyProfile.IsChecked == true;
        s.LearnInjectProfile = ChkInjectProfile.IsChecked == true;

        // ---- AI 高级参数 ----
        s.AiTemperature = Math.Round(SldAiTemp.Value, 2);
        s.AiMaxOutputTokens = (int)SldAiMaxTokens.Value;

        // ---- 语音 ----
        s.EnableVoiceControl = ChkVoiceControl.IsChecked == true;
        s.VoiceConfidenceThreshold = Math.Round(SldThreshold.Value, 2);
        s.WakeWord = TxtWakeWord.Text.Trim();
        s.VoiceSpeakAdvice = ChkVoiceSpeak.IsChecked == true;
        s.VoiceRate = (int)SldVoiceRate.Value;
        s.VoiceVolume = (int)SldVoiceVolume.Value;
        s.SpeechEngine = ParseEngine(CmbSpeechEngine);
        s.AutoSelectSpeechEngine = ChkAutoSelectEngine.IsChecked == true;
        s.SherpaModelPath = TxtSherpaModelPath.Text.Trim();
        s.TtsVoiceName = (CmbTtsVoice.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "";

        // ---- 其他 ----
        s.AccentColor = (CmbAccent.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "#38BDF8";
        s.Theme = (CmbTheme.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "dark";
        s.EnableLiveBubble = ChkEnableBubble.IsChecked == true;
        s.EnableEconomyOverlay = ChkEconomyOverlay.IsChecked == true;
        s.EnableMemoryLab = ChkMemoryLab.IsChecked == true;
        s.EnableBattleEvents = ChkEnableEvents.IsChecked == true;
        s.ShowSpawnBriefingOnStart = ChkShowSpawnBriefing.IsChecked == true;
        s.BubbleFontScale = Math.Round(SldBubbleFontScale.Value, 2);
        s.RouteOverlayOpacity = Math.Round(SldOverlayOpacity.Value, 2);

        // 小地图抓图
        // 两个开关已在上面的「主要设置」段落写过，这里只处理细调参数
        s.MinimapZoomPresses = (int)SldZoomPresses.Value;
        s.MinimapAltSettleMs = (int)SldAltSettle.Value;
        s.TacticalAskMinGapSeconds = (int)SldTacticalGap.Value;
        s.EnableRouteOverlay = ChkEnableRouteOverlay.IsChecked == true;

        // ---- 点亮提示（AI 决策）----
        s.EnableSpotAiDecision = ChkSpotAiDecision.IsChecked == true;
        s.SpotDecisionFallbackBubble = ChkSpotFallback.IsChecked == true;
        s.SpotReSpotSilenceSeconds = (int)SldSpotSilence.Value;
        s.SpotDecisionMinGapSeconds = (int)SldSpotGap.Value;
        s.SpotDecisionMaxPerBattle = (int)SldSpotMaxCalls.Value;

        s.EnableRealtimeVision = ChkEnableRealtimeVision.IsChecked == true;
        s.RealtimeVisionIntervalSeconds = (int)SldVisionInterval.Value;

        // ---- 全局热键 ----
        s.EnableHotkeys = ChkEnableHotkeys.IsChecked == true;
        // 三态优先级：下拉框选中的预设 > 未选中的自定义（录制）值 > 默认组合。
        // 为什么不能只看下拉框：录制的组合不在 5 个预设里，下拉框选不中它（SelectedItem 为 null）。
        // 以前这里直接回退成 "ctrl+alt+f9" —— 玩家录完、点保存，热键就被悄悄改回默认值了。
        var selectedPresetId = (CmbHotkeyPreset.SelectedItem as HotkeyManager.HotkeyPreset)?.Id
                               ?? HotkeyManager.FindPreset(CmbHotkeyPreset.SelectedValue?.ToString())?.Id;
        if (!string.IsNullOrWhiteSpace(selectedPresetId))
        {
            s.AutoPilotHotkey = selectedPresetId!;
            s.AutoPilotHotkeyIsCustom = false;
        }
        else if (_hotkeyIsCustom && HotkeyManager.ParseHotkey(_hotkeyId) is not null)
        {
            s.AutoPilotHotkey = HotkeyManager.NormalizeId(_hotkeyId);
            s.AutoPilotHotkeyIsCustom = true;
        }
        else
        {
            s.AutoPilotHotkey = "ctrl+alt+f9";
            s.AutoPilotHotkeyIsCustom = false;
        }
    }

    private static void SelectByTag(ComboBox box, string? tag)
    {
        if (string.IsNullOrEmpty(tag)) return;
        foreach (var item in box.Items)
        {
            if (item is ComboBoxItem cbi &&
                string.Equals(cbi.Tag?.ToString(), tag, StringComparison.OrdinalIgnoreCase))
            {
                box.SelectedItem = cbi;
                return;
            }
        }
    }

    // ================================================================ 全局热键

    /// <summary>
    /// 当前生效的热键 id（预设 id 或录制出来的 id，如 <c>ctrl+alt+f9</c> / <c>ctrl+shift+f7</c>）。
    /// 用字段而不是只读下拉框，是因为录制的组合**不在** 5 个预设里，下拉框表示不了它。
    /// </summary>
    private string _hotkeyId = "ctrl+alt+f9";

    /// <summary>当前热键的友好显示（如 <c>Ctrl+Alt+F9</c>）。</summary>
    private string _hotkeyDisplay = "Ctrl+Alt+F9";

    /// <summary>当前热键是不是录制出来的自定义组合（决定下拉框是否留空、保存时是否保留）。</summary>
    private bool _hotkeyIsCustom;

    /// <summary>按键录制器（懒创建；钩子线程在 BeginCapture 时才有）。</summary>
    private HotkeyCapture? _hotkeyCapture;

    /// <summary>录制中的「按下的组合键」预览（最近一次）。</summary>
    private string _capturePreview = "";

    /// <summary>
    /// 「录制」按钮：点一下进入捕获模式，再按组合键就录下来。
    ///
    /// 为什么用低层键盘钩子而不是 WPF KeyDown：玩家通常在**游戏全屏**里按热键，
    /// 本程序的窗口收不到键盘消息。捕获期间按下的按键会被钩子吃掉，不会传进游戏。
    /// </summary>
    private void BtnHotkeyRecord_Click(object sender, RoutedEventArgs e)
    {
        var capture = EnsureHotkeyCapture();

        if (capture.IsRecording)
        {
            // 再点一次 = 取消
            capture.Stop();
            return;
        }

        _capturePreview = "";
        SetRecordingUi(true);
        SetHotkeyHint("等待按键…按 ESC 取消，15 秒没有按键会自动取消。", HotkeyHintKind.Info);

        try
        {
            capture.BeginCapture(
                onCaptured: (mods, vk) => Dispatcher.BeginInvoke(new Action(() => OnHotkeyCaptured(mods, vk))),
                onCancelled: () => Dispatcher.BeginInvoke(new Action(OnHotkeyCaptureCancelled)));
        }
        catch (Exception ex)
        {
            AppLog.Warn("开始热键录制失败: " + ex.Message);
            SetRecordingUi(false);
            SetHotkeyHint("开始录制失败：" + ex.Message, HotkeyHintKind.Bad);
        }
    }

    /// <summary>懒创建录制器并挂上实时预览（预览回调在钩子线程上，必须切回 UI 线程）。</summary>
    private HotkeyCapture EnsureHotkeyCapture()
    {
        if (_hotkeyCapture != null) return _hotkeyCapture;

        _hotkeyCapture = new HotkeyCapture();
        _hotkeyCapture.Preview += info =>
        {
            // 钩子回调线程 → UI 线程（BeginInvoke 不阻塞钩子）
            Dispatcher.BeginInvoke(new Action(() => OnHotkeyPreview(info)));
        };
        return _hotkeyCapture;
    }

    /// <summary>实时预览：让玩家看到自己按到了什么（「Ctrl + Alt + F9」/「Ctrl + Alt + …」）。</summary>
    private void OnHotkeyPreview(HotkeyCapture.PreviewInfo info)
    {
        if (!_hotkeyCapture?.IsRecording ?? true) return;

        _capturePreview = info.Text;
        if (TxtHotkeyRecordPreview == null) return;
        TxtHotkeyRecordPreview.Text = info.Text;

        switch (info.State)
        {
            case HotkeyCapture.PreviewState.Partial:
                TxtHotkeyRecordPreview.Foreground = new SolidColorBrush(Color.FromRgb(0x94, 0xA3, 0xB8));
                SetHotkeyHint("继续按住修饰键，再按一个主键（例如 F7、K）；只按修饰键不算完成。", HotkeyHintKind.Info);
                break;

            case HotkeyCapture.PreviewState.Valid:
                TxtHotkeyRecordPreview.Foreground = new SolidColorBrush(Color.FromRgb(0x34, 0xD3, 0x99));
                break;

            case HotkeyCapture.PreviewState.Invalid:
                TxtHotkeyRecordPreview.Foreground = new SolidColorBrush(Color.FromRgb(0xF8, 0x71, 0x71));
                if (info.VirtualKey != 0 && info.Modifiers == 0)
                    SetHotkeyHint("请至少组合一个修饰键（Ctrl / Alt / Shift），不支持单个裸键。", HotkeyHintKind.Warn);
                else
                    SetHotkeyHint("这个键不能单独当热键，换一个主键。", HotkeyHintKind.Warn);
                break;
        }
    }

    /// <summary>录到了合法组合：检查冲突 → 现场注册一次验证 → 写回界面。</summary>
    private void OnHotkeyCaptured(uint modifiers, uint virtualKey)
    {
        SetRecordingUi(false);

        var id = HotkeyManager.ToId(modifiers, virtualKey);
        var display = HotkeyManager.Format(modifiers, virtualKey);

        // ---- 冲突检测（本程序内部）----
        // 现在只有「自动驾驶」一个可配置热键，但仍然用通用接口检查：
        // 以后加"截图""暂停提示"等热键时，这里不用改就能报出「和『截图』重复了」。
        var conflict = HotkeyManager.FindConflict(id, ConfiguredHotkeys(), excludeId: null);
        if (conflict != null)
        {
            _capturePreview = display;
            if (TxtHotkeyRecordPreview != null)
            {
                TxtHotkeyRecordPreview.Text = display;
                TxtHotkeyRecordPreview.Foreground = new SolidColorBrush(Color.FromRgb(0xF8, 0x71, 0x71));
            }
            SetHotkeyHint($"❌ {display} 和「{conflict}」的按键重复了，请换一个组合。", HotkeyHintKind.Bad);
            AppLog.Warn($"热键录制冲突：{display} 与「{conflict}」重复，已放弃这次录制");
            return;
        }

        // ---- 现场注册验证（分类报错）----
        var verify = TryRegisterHotkey(display, modifiers, virtualKey);

        _hotkeyId = id;
        _hotkeyDisplay = display;
        _hotkeyIsCustom = HotkeyManager.FindPreset(id) == null;
        RefreshHotkeyUi();

        if (TxtHotkeyRecordPreview != null)
        {
            TxtHotkeyRecordPreview.Text = display;
            TxtHotkeyRecordPreview.Foreground = new SolidColorBrush(verify.Ok
                ? Color.FromRgb(0x34, 0xD3, 0x99)
                : Color.FromRgb(0xF8, 0x71, 0x71));
        }

        if (verify.Ok)
        {
            SetHotkeyHint($"✅ 已录到 {display}，当前系统可用。点「保存」后才会真正生效。", HotkeyHintKind.Good);
            ShowHotkeyResult($"✅ 录制成功：{display}（当前可用，测试注册已自动注销）。", true);
            AppLog.Info($"热键录制成功：{display}（id={id}）");
        }
        else
        {
            SetHotkeyHint($"⚠ 已录到 {display}，但现场注册失败：{verify.Message}\n" +
                          $"   {HotkeyManager.SuggestFor(verify.Kind)}",
                          verify.Kind == HotkeyManager.HotkeyFailureKind.AlreadyRegistered
                              ? HotkeyHintKind.Warn
                              : HotkeyHintKind.Bad);
            ShowHotkeyResult($"❌ 录到了 {display}，但注册失败：{verify.Message}", false);
            AppLog.Warn($"热键录制后注册失败：{display} → {verify.Message}");
        }
    }

    /// <summary>录制被取消（ESC / Win 键 / 超时 / 钩子装不上）：恢复到不录制状态。</summary>
    private void OnHotkeyCaptureCancelled()
    {
        SetRecordingUi(false);

        if (TxtHotkeyRecordPreview != null)
        {
            TxtHotkeyRecordPreview.Text = _capturePreview.Length > 0 ? _capturePreview : "";
            TxtHotkeyRecordPreview.Foreground = new SolidColorBrush(Color.FromRgb(0x94, 0xA3, 0xB8));
        }
        SetHotkeyHint("已取消录制，原来的热键没有变。", HotkeyHintKind.Info);
    }

    /// <summary>
    /// 现场注册一次再立刻注销：让玩家在保存之前就知道这个组合能不能用
    /// （被占用 1409 / 参数非法 / 权限不足 5 都能当场区分）。
    /// </summary>
    private (bool Ok, string Message, HotkeyManager.HotkeyFailureKind Kind) TryRegisterHotkey(
        string label, uint modifiers, uint virtualKey)
    {
        var window = Window.GetWindow(this);
        if (window == null)
            return (false, "设置页还没有挂到窗口上，拿不到窗口句柄。", HotkeyManager.HotkeyFailureKind.Other);

        try
        {
            var hwnd = new System.Windows.Interop.WindowInteropHelper(window).EnsureHandle();
            using var manager = new HotkeyManager(hwnd);
            return manager.RegisterAndClassify(label, modifiers, virtualKey);
        }
        catch (Exception ex)
        {
            AppLog.Warn("热键现场注册异常: " + ex.Message);
            return (false, ex.Message, HotkeyManager.HotkeyFailureKind.Other);
        }
    }

    /// <summary>
    /// 本程序里"其它已配置的热键"清单（id, 功能名），用于冲突检测。
    ///
    /// 目前只有「自动驾驶」一个可配置热键，所以这里返回空 —— 留这个函数是为了：
    /// ① 以后加热键（截图 / 暂停提示 …）时只改这里；
    /// ② 让冲突检测的调用点不依赖"只有一项"这个事实。
    /// 注意：不要在这里列出"自动驾驶"自己 —— 那是被录制替换的对象，不算冲突。
    /// </summary>
    private static IEnumerable<(string Id, string Label)> ConfiguredHotkeys()
    {
        // 暂无其它可配置热键。
        yield break;
    }

    /// <summary>把录制结果同步到下拉框/预览文字（下拉框里没有的自定义组合会显示为空 + 预览文字）。</summary>
    private void RefreshHotkeyUi()
    {
        var preset = HotkeyManager.FindPreset(_hotkeyId);
        CmbHotkeyPreset.SelectedItem = preset;
        if (preset == null) CmbHotkeyPreset.SelectedIndex = -1;

        if (TxtHotkeyRecordPreview != null)
        {
            TxtHotkeyRecordPreview.Text = _hotkeyIsCustom ? _hotkeyDisplay : "";
            TxtHotkeyRecordPreview.Foreground = new SolidColorBrush(Color.FromRgb(0x94, 0xA3, 0xB8));
        }

        if (_hotkeyIsCustom && TxtHotkeyRecordHint != null)
        {
            TxtHotkeyRecordHint.Visibility = Visibility.Visible;
            TxtHotkeyRecordHint.Text = $"当前使用自定义录制组合「{_hotkeyDisplay}」（不在预设列表里，下拉框显示为空是正常的）。";
        }
        else if (TxtHotkeyRecordHint != null)
        {
            TxtHotkeyRecordHint.Visibility = Visibility.Collapsed;
            TxtHotkeyRecordHint.Text = "";
        }
    }

    /// <summary>录制中的按钮状态：文字变成「按下组合键…（ESC 取消）」。</summary>
    private void SetRecordingUi(bool recording)
    {
        if (BtnHotkeyRecord != null)
        {
            BtnHotkeyRecord.Content = recording ? "按下组合键…（ESC 取消）" : "录制";
            BtnHotkeyRecord.MinWidth = recording ? 180 : 120;
        }

        if (CmbHotkeyPreset != null) CmbHotkeyPreset.IsEnabled = !recording;

        if (recording && TxtHotkeyRecordPreview != null)
        {
            TxtHotkeyRecordPreview.Text = "（等待按键…）";
            TxtHotkeyRecordPreview.Foreground = new SolidColorBrush(Color.FromRgb(0x94, 0xA3, 0xB8));
        }
    }

    /// <summary>录制相关的提示行（颜色按严重程度区分）。</summary>
    private enum HotkeyHintKind { Info, Good, Warn, Bad }

    private void SetHotkeyHint(string text, HotkeyHintKind kind)
    {
        if (TxtHotkeyRecordHint == null) return;

        TxtHotkeyRecordHint.Text = text;
        TxtHotkeyRecordHint.Visibility = string.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible;
        TxtHotkeyRecordHint.Foreground = new SolidColorBrush(kind switch
        {
            HotkeyHintKind.Good => Color.FromRgb(0x34, 0xD3, 0x99),
            HotkeyHintKind.Warn => Color.FromRgb(0xFB, 0xBF, 0x24),
            HotkeyHintKind.Bad => Color.FromRgb(0xF8, 0x71, 0x71),
            _ => Color.FromRgb(0x94, 0xA3, 0xB8),
        });
    }

    /// <summary>
    /// 页面卸载时的清理入口（由构造函数里的 <c>Unloaded</c> 订阅和 XAML 双击复用）。
    /// 保留这个方法是为了将来在 XAML 上也显式挂 Unloaded 时不用改逻辑。
    /// </summary>
    private void OnUnloaded_HotkeyCapture(object sender, RoutedEventArgs e) => DisposeHotkeyCapture();

    private void DisposeHotkeyCapture()
    {
        try
        {
            _hotkeyCapture?.Dispose();
        }
        catch (Exception ex)
        {
            AppLog.Warn("释放热键录制器失败: " + ex.Message);
        }
        finally
        {
            _hotkeyCapture = null;
            if (BtnHotkeyRecord != null) SetRecordingUi(false);
        }
    }

    /// <summary>
    /// 现场测试当前热键：用主窗口句柄真的注册一次，再立刻 Dispose 注销。
    /// 这样用户不用先保存、重启、进游戏试 —— 失败原因（被占用 / 参数非法）当场可见。
    /// </summary>
    private void BtnTestHotkey_Click(object sender, RoutedEventArgs e)
    {
        // 优先用"字段里当前生效的组合"（含录制结果），而不是只读下拉框：
        // 录制的组合不在预设列表里，只看下拉框会得到 null，然后报一句"请先选择"。
        HotkeyManager.HotkeyPreset? preset = HotkeyManager.FindPreset(_hotkeyId);
        preset ??= (CmbHotkeyPreset.SelectedItem as HotkeyManager.HotkeyPreset)
                   ?? HotkeyManager.FindPreset(CmbHotkeyPreset.SelectedValue?.ToString());
        if (preset == null && HotkeyManager.ParseHotkey(_hotkeyId) is { } custom)
            preset = new HotkeyManager.HotkeyPreset(
                HotkeyManager.ToId(custom.Modifiers, custom.VirtualKey),
                HotkeyManager.Format(custom.Modifiers, custom.VirtualKey),
                custom.Modifiers, custom.VirtualKey);

        if (preset == null)
        {
            ShowHotkeyResult("请先选择一个热键组合，或点「录制」按一下。", false);
            return;
        }

        var window = Window.GetWindow(this);
        if (window == null)
        {
            ShowHotkeyResult("测试失败：设置页还没有挂到窗口上，拿不到窗口句柄。", false);
            return;
        }

        try
        {
            var hwnd = new System.Windows.Interop.WindowInteropHelper(window).EnsureHandle();
            using var manager = new HotkeyManager(hwnd);
            var (ok, message) = manager.Register(preset.Id, preset.Modifiers, preset.VirtualKey);

            if (ok)
            {
                ShowHotkeyResult($"✅ 注册成功：{preset.Display} 当前可用（测试注册已自动注销）。", true);
                AppLog.Info($"热键测试成功：{preset.Display}");
            }
            else
            {
                // 1409 既可能是游戏/其它程序占着，也可能是本程序自己已经注册了同一个组合，
                // 这里把两种可能都说清楚，避免用户误以为是"键坏了"。
                var extra = message.Contains("1409", StringComparison.Ordinal)
                    ? "\n提示：如果本程序已经启用了这个组合，也会返回 1409；以保存后的实际注册日志为准。"
                    : "";
                ShowHotkeyResult($"❌ 注册失败：{message}{extra}", false);
                AppLog.Warn($"热键测试失败：{preset.Display} → {message}");
            }
        }
        catch (Exception ex)
        {
            ShowHotkeyResult("测试失败：" + ex.Message, false);
            AppLog.Warn("热键测试异常: " + ex.Message);
        }
    }

    /// <summary>
    /// 切换预设时：把"当前生效热键"同步成下拉框选中的那一项（覆盖掉之前的录制结果），
    /// 并清掉上一次的测试结果，避免"成功"文字停在另一个组合上。
    /// </summary>
    private void CmbHotkeyPreset_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (TxtHotkeyTestResult == null) return;
        TxtHotkeyTestResult.Text = "";

        // 程序改选中项（LoadFrom / RefreshHotkeyUi）时也会进来，以字段为准；
        // 只有玩家真的点了其它预设，才把录制结果替换掉。
        if (CmbHotkeyPreset.SelectedItem is HotkeyManager.HotkeyPreset picked &&
            !string.Equals(picked.Id, _hotkeyId, StringComparison.OrdinalIgnoreCase))
        {
            _hotkeyId = picked.Id;
            _hotkeyDisplay = picked.Display;
            _hotkeyIsCustom = false;
            RefreshHotkeyUi();
            SetHotkeyHint($"已切换到预设「{_hotkeyDisplay}」，点「保存」后生效。", HotkeyHintKind.Info);
        }
    }

    private void ShowHotkeyResult(string text, bool ok)
    {
        TxtHotkeyTestResult.Text = text;
        TxtHotkeyTestResult.Foreground = new SolidColorBrush(ok
            ? Color.FromRgb(0x34, 0xD3, 0x99)   // 绿：可用
            : Color.FromRgb(0xF8, 0x71, 0x71)); // 红：不可用
    }

    // ================================================================ AI 面板切换

    private void CmbProvider_SelectionChanged(object sender, SelectionChangedEventArgs e)
        => UpdateProviderPanels();

    private void UpdateProviderPanels()
    {
        var tag = (CmbProvider.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "Glm";
        PanelGlm.Visibility = tag == "Glm" ? Visibility.Visible : Visibility.Collapsed;
        PanelQwen.Visibility = tag == "Qwen" ? Visibility.Visible : Visibility.Collapsed;
        PanelDeepSeekApi.Visibility = tag == "DeepSeekApi" ? Visibility.Visible : Visibility.Collapsed;
        PanelCustomOpenAi.Visibility = tag == "CustomOpenAi" ? Visibility.Visible : Visibility.Collapsed;
        PanelDeepSeek.Visibility = tag == "DeepSeek" ? Visibility.Visible : Visibility.Collapsed;
        UpdateDiagnostics();
    }

    /// <summary>刷新那些"需要现场检测"的状态文字（知识库数量、游戏目录、语音引擎、Python）。</summary>
    private static DateTime _diagCacheAt = DateTime.MinValue;
    private static string _diagCacheKey = "";

    private void UpdateDiagnostics()
    {
        // 目录扫描 + 模组检测是秒级操作，来回切标签页时不该反复跑
        string key = (TxtGamePath?.Text ?? "") + "|" + (TxtSherpaModelPath?.Text ?? "");
        var now = DateTime.Now;
        if (key == _diagCacheKey && (now - _diagCacheAt).TotalSeconds < 20) return;
        _diagCacheKey = key;
        _diagCacheAt = now;
        UpdateDiagnosticsCore();
    }

    private void UpdateDiagnosticsCore()
    {
        TxtShipDataStatus.Text = _database.IsLoaded
            ? $"已加载 {_database.TotalCount} 艘战舰"
            : "未加载 —— 请指定 wows_ships_data_*.json";

        var gameOk = !string.IsNullOrWhiteSpace(TxtGamePath.Text) && Directory.Exists(TxtGamePath.Text);
        if (gameOk)
        {
            var replays = Path.Combine(TxtGamePath.Text, "replays");
            var modInstalled = WowsModInstaller.IsInstalled(TxtGamePath.Text);
            TxtGamePathStatus.Text = Directory.Exists(replays)
                ? $"✅ 目录有效" + (modInstalled ? "，模组已安装" : "，模组未安装（实时数据不可用）")
                : "⚠ 目录存在但没有 replays 子文件夹，可能不是游戏根目录";
            TxtGamePathStatus.Foreground = Directory.Exists(replays)
                ? System.Windows.Media.Brushes.LimeGreen
                : System.Windows.Media.Brushes.Orange;
        }
        else
        {
            TxtGamePathStatus.Text = string.IsNullOrWhiteSpace(TxtGamePath.Text)
                ? "未设置 —— 对局自动识别与模组都依赖它"
                : "❌ 目录不存在";
            TxtGamePathStatus.Foreground = System.Windows.Media.Brushes.Gray;
        }

        var recognizer = VoiceController.GetInstalledRecognizerInfo();
        TxtVoiceEngine.Text = recognizer != null
            ? $"✅ 中文语音识别引擎：{recognizer}"
            : "⚠ 未找到中文（zh-CN）语音识别引擎。装语言包后重启软件。";

        TxtTtsStatus.Text = VoiceSpeaker.CurrentVoiceName is { } v
            ? $"当前 TTS 语音：{v}"
            : "未检测到可用 TTS 语音";

        var py = SpawnDbUpdater.FindPython(TxtPythonPath.Text.Trim());
        if (py == null && !string.IsNullOrWhiteSpace(TxtPythonPath.Text))
            TxtPythonPath.ToolTip = "指定的路径不可用";
    }

    private void UpdateMinimapRegionText()
    {
        var r = _settings.MinimapRegion;
        TxtMinimapRegion.Text = r.IsEmpty
            ? "未设置 —— 点「框选小地图位置」，在屏幕上拖框选中游戏小地图"
            : $"区域 {r.Width:0}×{r.Height:0} @ ({r.X:0}, {r.Y:0})" +
              (_settings.MinimapAnchorWindow.IsEmpty ? "（无窗口锚点，移动窗口后会截偏）" : "（含窗口锚点，自动跟随）");
    }

    // ================================================================ 目录相关按钮

    // ================================================================ DeepSeek Token 验证

    /// <summary>
    /// 验证 DeepSeek Token 是否有效（顺便显示用户 ID 与套餐）。
    /// 这一步很值得单独做一个按钮：Token 会过期，而"到底是我填错了还是它过期了"
    /// 是用户最容易卡住的地方。
    /// </summary>
    private async void BtnVerifyToken_Click(object sender, RoutedEventArgs e)
    {
        var token = PbDsToken.Password.Trim();
        var cookie = TxtDsCookie.Text.Trim();
        if (string.IsNullOrWhiteSpace(token))
        {
            TxtTokenStatus.Text = "❌ 请先填写 Token";
            TxtTokenStatus.Foreground = System.Windows.Media.Brushes.OrangeRed;
            return;
        }

        TxtTokenStatus.Text = "⏳ 验证中…";
        TxtTokenStatus.Foreground = System.Windows.Media.Brushes.Gray;
        BtnVerifyToken.IsEnabled = false;
        try
        {
            var (valid, userId, plan) = await Services.AI.DeepSeek.DeepSeekVisionAnalyzer
                .VerifyTokenAsync(token, string.IsNullOrWhiteSpace(cookie) ? null : cookie);
            if (valid)
            {
                var uid = string.IsNullOrEmpty(userId)
                    ? "?"
                    : userId[..Math.Min(12, userId.Length)] + "…";
                TxtTokenStatus.Text = $"✅ Token 有效（用户 {uid}，套餐 {plan ?? "未知"}）";
                TxtTokenStatus.Foreground = System.Windows.Media.Brushes.LimeGreen;
            }
            else
            {
                TxtTokenStatus.Text = "❌ Token 无效或已过期，请重新获取";
                TxtTokenStatus.Foreground = System.Windows.Media.Brushes.OrangeRed;
            }
        }
        catch (Exception ex)
        {
            TxtTokenStatus.Text = "❌ 验证失败：" + ex.Message;
            TxtTokenStatus.Foreground = System.Windows.Media.Brushes.OrangeRed;
        }
        finally
        {
            BtnVerifyToken.IsEnabled = true;
        }
    }

    private void BtnBrowseShipData_Click(object sender, RoutedEventArgs e)    {
        var dlg = new OpenFileDialog
        {
            Title = "选择战舰数据 JSON",
            Filter = "战舰数据 JSON|*.json|所有文件|*.*"
        };
        if (dlg.ShowDialog() == true) TxtShipDataPath.Text = dlg.FileName;
    }

    private async void BtnReloadDatabase_Click(object sender, RoutedEventArgs e)
    {
        var path = TxtShipDataPath.Text.Trim();
        if (!File.Exists(path))
        {
            MessageBox.Show("文件不存在：\n" + path, "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        try
        {
            TxtShipDataStatus.Text = "正在加载…";
            await _database.LoadAsync(path);
            _settings.ShipDataPath = path;
            SettingsStore.Save(_settings);
            UpdateDiagnostics();
        }
        catch (Exception ex)
        {
            MessageBox.Show("加载失败：" + ex.Message, "错误", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void BtnBrowseGameFolder_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = "选择游戏根目录（含 bin、replays 的文件夹）" };
        if (dlg.ShowDialog() == true)
        {
            TxtGamePath.Text = dlg.FolderName;
            UpdateDiagnostics();
        }
    }

    private void BtnAutoDetectGame_Click(object sender, RoutedEventArgs e)
    {
        var found = DetectGamePath();
        if (!string.IsNullOrEmpty(found))
        {
            TxtGamePath.Text = found;
            UpdateDiagnostics();
        }
        else
        {
            MessageBox.Show("未能自动检测到游戏目录。请用「浏览…」手动选择游戏根目录。",
                "未找到", MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }

    /// <summary>从注册表和常见安装路径自动探测游戏目录。</summary>
    private static string DetectGamePath()
    {
        try
        {
            var keys = new[]
            {
                @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\WOWS.CN",
                @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\WOWS.CN",
                @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\WorldOfWarships",
                @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\WorldOfWarships",
            };
            foreach (var key in keys)
            {
                using var rk = Registry.LocalMachine.OpenSubKey(key);
                var loc = rk?.GetValue("InstallLocation")?.ToString();
                if (!string.IsNullOrWhiteSpace(loc) && Directory.Exists(loc)) return loc!;
            }
        }
        catch (Exception ex) { AppLog.Warn("注册表探测游戏目录失败: " + ex.Message); }

        foreach (var p in new[]
                 {
                     @"C:\Games\World_of_Warships_CN", @"C:\Games\World_of_Warships",
                     @"D:\Games\World_of_Warships_CN", @"D:\Games\World_of_Warships",
                     @"J:\Games\World_of_Warships_CN360",
                 })
        {
            if (Directory.Exists(p) && Directory.Exists(Path.Combine(p, "replays"))) return p;
        }
        return "";
    }

    private void BtnBrowsePython_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "选择 python.exe",
            Filter = "python.exe|python.exe|可执行文件|*.exe|所有文件|*.*"
        };
        if (dlg.ShowDialog() == true) TxtPythonPath.Text = dlg.FileName;
    }

    // ================================================================ 战绩接口测试

    private async void BtnTestApi_Click(object sender, RoutedEventArgs e)
    {
        TxtApiStatus.Text = "测试中…";
        TxtApiStatus.Foreground = System.Windows.Media.Brushes.Gray;
        try
        {
            var backend = (CmbApiBackend.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "Shinoaki";
            var server = (CmbServer.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "cn";
            using var http = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(12) };

            string url;
            if (backend is "WgPublic" or "WgPublicYuyuko")
            {
                var appId = TxtWgAppId.Text.Trim();
                var domain = backend == "WgPublicYuyuko"
                    ? "https://dev-proxy.wows.shinoaki.com:7700/dev/wows/account/list/"
                    : $"https://api.{ServerDomain(server)}/wows/account/list/";
                url = $"{domain}?application_id={appId}&search=test";
            }
            else
            {
                url = $"https://wows.mgaia.top/api/shinoaki/user/search/v2/{server}/test?type=exact";
            }

            using var resp = await http.GetAsync(url);
            TxtApiStatus.Text = resp.IsSuccessStatusCode
                ? $"✅ 接口可用（HTTP {(int)resp.StatusCode}）"
                : $"⚠ 接口返回 HTTP {(int)resp.StatusCode}（可能是参数或限流问题）";
            TxtApiStatus.Foreground = resp.IsSuccessStatusCode
                ? System.Windows.Media.Brushes.LimeGreen
                : System.Windows.Media.Brushes.Orange;
        }
        catch (Exception ex)
        {
            TxtApiStatus.Text = "❌ 连接失败：" + ex.Message;
            TxtApiStatus.Foreground = System.Windows.Media.Brushes.OrangeRed;
        }
    }

    private static string ServerDomain(string server) => server switch
    {
        "eu" => "worldofwarships.eu",
        "na" => "worldofwarships.com",
        "ru" => "korabli.su",
        "cn" => "wowsgame.cn",
        _ => "worldofwarships.asia"
    };

    // ================================================================ 小地图框选

    /// <summary>
    /// 自动检测小地图位置（不用框选）。
    ///
    /// 原理：用 PrintWindow 抓游戏自己的画面（不含我们自己的悬浮窗），
    /// 在右下角按"边框亮度突变 + 内外色差 + 内部纹理方差"打分找小地图。
    /// 分数太低时明确让用户手动框选，而不是存一个错的位置 —— 错位比没设更糟。
    /// </summary>
    private void BtnAutoDetectMinimap_Click(object sender, RoutedEventArgs e)
    {
        var hwnd = GameInputHelper.FindGameWindow();
        if (hwnd == IntPtr.Zero)
        {
            MessageBox.Show("没找到《战舰世界》窗口。\n请先启动游戏并进入港口/对局，再点自动检测。",
                "自动检测", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var winRect = GameInputHelper.GetWindowScreenRect(hwnd);
        var res = MinimapAutoLocator.Locate(hwnd);

        if (!res.Success)
        {
            MessageBox.Show(res.Message + "\n\n可以改用「手动框选」（框选前请把游戏切到前台）。",
                "自动检测失败", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        _settings.MinimapRegion = res.Region;
        _settings.MinimapAnchorWindow = winRect;
        SettingsStore.Save(_settings);
        UpdateMinimapRegionText();

        MessageBox.Show(res.Message + "\n\n如果叠加层位置有偏差，用「手动框选」覆盖即可。",
            "自动检测完成", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private void BtnSelectRegion_Click(object sender, RoutedEventArgs e)
    {
        // 框选期间把本窗口临时藏起来，否则会挡住游戏（用户要看到小地图）
        var owner = Window.GetWindow(this);
        owner?.Hide();
        try
        {
            // ---- 先把《战舰世界》切到前台 ----
            // 踩过的坑：玩家同时开着《坦克世界》时，前台是坦克，
            // 于是框到的是坦克的小地图区域；而锚点记录的却是战舰世界的窗口位置，
            // 结果"叠加层在坦克上生效、在战舰上完全错位"。
            // 框选前强制切到战舰世界，从源头杜绝框错窗口。
            var hwnd = GameInputHelper.FindGameWindow();
            if (hwnd == IntPtr.Zero)
            {
                MessageBox.Show("没找到《战舰世界》窗口。\n请先启动游戏并进入港口，再回来框选。",
                    "框选小地图", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            GameInputHelper.ActivateGameWindow(hwnd);
            System.Threading.Thread.Sleep(600);   // 给游戏一点时间真正到前台

            var sel = new RegionSelectorWindow();
            if (sel.ShowDialog() == true && !sel.SelectedRegion.IsEmpty)
            {
                var winRect = GameInputHelper.GetWindowScreenRect(hwnd);

                // ---- 校验：框选区域必须大部分落在游戏窗口内 ----
                // 否则说明框到了别的窗口（例如并排开着的另一个游戏），
                // 存下去只会得到一路错位的叠加层，不如当场拒绝。
                if (!winRect.IsEmpty)
                {
                    var inter = Rect.Intersect(winRect, sel.SelectedRegion);
                    double selArea = sel.SelectedRegion.Width * sel.SelectedRegion.Height;
                    double ratio = (inter.IsEmpty || selArea <= 0)
                        ? 0
                        : (inter.Width * inter.Height) / selArea;

                    if (ratio < 0.5)
                    {
                        MessageBox.Show(
                            "框选的区域只有 " + (ratio * 100).ToString("0") + "% 落在《战舰世界》窗口内。\n\n" +
                            "这通常是因为框选时前台是别的程序。请把游戏切到前台后重新框选一次。",
                            "框选无效", MessageBoxButton.OK, MessageBoxImage.Warning);
                        return;
                    }
                }

                _settings.MinimapRegion = sel.SelectedRegion;
                // 记下框选那一刻的游戏窗口位置作为锚点：
                // 之后游戏窗口移动/缩放都能按比例换算，不会截偏。
                _settings.MinimapAnchorWindow = winRect;
                SettingsStore.Save(_settings);
                UpdateMinimapRegionText();
                TxtMinimapRegion.Text = $"已设置：{sel.SelectedRegion.Width:0}×{sel.SelectedRegion.Height:0} @ ({sel.SelectedRegion.X:0},{sel.SelectedRegion.Y:0})";
            }
        }
        finally
        {
            owner?.Show();
            owner?.Activate();
        }
    }

    // ================================================================ 语音相关

    private void BtnOpenSpeechSettings_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo { FileName = "ms-settings:speech", UseShellExecute = true });
        }
        catch
        {
            MessageBox.Show("请手动打开：设置 → 时间和语言 → 语言 → 中文(简体) → 选项 → 语音",
                "提示", MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }

    /// <summary>
    /// 测试麦克风。**按当前选择的引擎测**：
    ///   · 选 sherpa 就用 sherpa（顺便验证模型能否加载，缺模型时直接告诉你去哪下）；
    ///   · 选 Windows 自带才退到 SAPI 的 VoiceTestRunner。
    /// 以前不管选哪个引擎都用 SAPI 测，结果"测试通过但语音控制没用"——测的不是同一个引擎。
    /// </summary>
    private async void BtnTestMic_Click(object sender, RoutedEventArgs e)
    {
        var engine = ParseEngine(CmbSpeechEngine);

        TxtMicTest.Text = "初始化中，请 2 秒后开始说话…";
        TxtMicTest.Foreground = System.Windows.Media.Brushes.Gray;

        if (engine == SpeechEngineKind.Sherpa)
        {
            SherpaSpeechEngine? sherpa = null;
            try
            {
                string typed = TxtSherpaModelPath.Text.Trim();
                // 阈值要和真实启动时一致：写死 0.55 会让"设置页测试通过、实际语音不灵"，
                // sherpa 用模板相似度、SAPI 用置信度，两个引擎必须走同一套映射
                sherpa = new SherpaSpeechEngine(string.IsNullOrWhiteSpace(typed) ? null : typed,
                    TxtWakeWord.Text.Trim(),
                    SpeechEngineHost.ThresholdFor(SpeechEngineKind.Sherpa, _settings.VoiceConfidenceThreshold));

                // 先只加载模型：这一步失败通常是"没导入模型"，比"没听到声音"更需要明确提示
                if (!sherpa.TryLoadModelOnly(out string loadDetail))
                {
                    TxtMicTest.Text = "❌ " + loadDetail;
                    TxtMicTest.Foreground = System.Windows.Media.Brushes.OrangeRed;
                    return;
                }

                var text = await sherpa.TestMicrophoneAsync(5);
                if (string.IsNullOrWhiteSpace(text))
                {
                    TxtMicTest.Text = "❌ 5 秒内没识别到语音（模型已加载成功）。检查麦克风权限/默认设备/环境噪音。";
                    TxtMicTest.Foreground = System.Windows.Media.Brushes.OrangeRed;
                }
                else
                {
                    TxtMicTest.Text = $"✅ sherpa 识别成功：\"{text}\"";
                    TxtMicTest.Foreground = System.Windows.Media.Brushes.LimeGreen;
                }
            }
            catch (Exception ex)
            {
                TxtMicTest.Text = "❌ sherpa 测试失败：" + ex.Message;
                TxtMicTest.Foreground = System.Windows.Media.Brushes.OrangeRed;
            }
            finally
            {
                try { sherpa?.Dispose(); } catch { }
            }
            return;
        }

        try
        {
            using var tester = new VoiceTestRunner();
            var text = await tester.RunAsync(TimeSpan.FromSeconds(6));
            if (string.IsNullOrWhiteSpace(text))
            {
                TxtMicTest.Text = "❌ 6 秒内没识别到语音。检查麦克风权限/默认设备/环境噪音。";
                TxtMicTest.Foreground = System.Windows.Media.Brushes.OrangeRed;
            }
            else
            {
                TxtMicTest.Text = $"✅ 识别成功：\"{text}\"";
                TxtMicTest.Foreground = System.Windows.Media.Brushes.LimeGreen;
            }
        }
        catch (Exception ex)
        {
            TxtMicTest.Text = "❌ 测试失败：" + ex.Message;
            TxtMicTest.Foreground = System.Windows.Media.Brushes.OrangeRed;
        }
    }

    /// <summary>
    /// 只检测 sherpa 模型能不能加载（不开麦克风）。
    /// 加载失败时给出"缺什么 + 去哪下"，这样用户不用猜"语音为什么没反应"。
    /// </summary>
    private async void BtnCheckSherpa_Click(object sender, RoutedEventArgs e)
    {
        TxtMicTest.Text = "正在加载 sherpa 模型…";
        TxtMicTest.Foreground = System.Windows.Media.Brushes.Gray;

        string typed = TxtSherpaModelPath.Text.Trim();
        SherpaSpeechEngine? sherpa = null;
        try
        {
            sherpa = new SherpaSpeechEngine(string.IsNullOrWhiteSpace(typed) ? null : typed);
            var sw = Stopwatch.StartNew();
            bool ok = await Task.Run(() => sherpa.TryLoadModelOnly(out _));
            sw.Stop();

            if (ok)
            {
                TxtMicTest.Text = $"✅ 模型可加载（耗时 {sw.ElapsedMilliseconds} ms）：{sherpa.ModelDirectory}";
                TxtMicTest.Foreground = System.Windows.Media.Brushes.LimeGreen;
            }
            else
            {
                TxtMicTest.Text = "❌ " + sherpa.StatusText;
                TxtMicTest.Foreground = System.Windows.Media.Brushes.OrangeRed;
            }
        }
        catch (Exception ex)
        {
            TxtMicTest.Text = "❌ 检测失败：" + ex.Message;
            TxtMicTest.Foreground = System.Windows.Media.Brushes.OrangeRed;
        }
        finally
        {
            try { sherpa?.Dispose(); } catch { }
        }
    }

    private void BtnTestTts_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            VoiceSpeaker.Rate = (int)SldVoiceRate.Value;
            VoiceSpeaker.Volume = (int)SldVoiceVolume.Value;

            // 试听时顺便应用下拉里选的音色（否则用户改了音色点试听，听到的还是旧音色）
            var picked = (CmbTtsVoice.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "";
            try { VoiceSpeaker.VoiceName = picked; } catch { }

            // 关键：试听不能把"语音播报"永久打开。
            // 旧代码直接 VoiceSpeaker.Enabled = true 且不恢复，
            // 用户明明关掉了播报，点一次试听后整局都会被念，直到重启。
            bool wasEnabled = VoiceSpeaker.Enabled;
            try
            {
                VoiceSpeaker.Enabled = true;
                VoiceSpeaker.Speak("收到，正在为你分析战局。注意右侧有敌舰接近，建议提前转向。");
            }
            finally
            {
                // Speak 是异步的，立刻关掉会掐断播放；延后 6 秒恢复原状态。
                var restore = wasEnabled;
                var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(6) };
                timer.Tick += (_, _) =>
                {
                    timer.Stop();
                    try { VoiceSpeaker.Enabled = restore; } catch { }
                };
                timer.Start();
            }

            TxtTtsStatus.Text = wasEnabled ? "已发送试听" : "已发送试听（6 秒后恢复为关闭状态）";
        }
        catch (Exception ex)
        {
            TxtTtsStatus.Text = "试听失败：" + ex.Message;
        }
    }

    // ================================================================ 自适应迭代

    private void BtnRunLearning_Click(object sender, RoutedEventArgs e)
    {
        TxtLearningOutput.Text = "正在扫描回放并学习…（首次可能较慢）";
        var py = SpawnDbUpdater.FindPython(TxtPythonPath.Text.Trim());
        if (py == null)
        {
            TxtLearningOutput.Text = "未找到 Python 3。请在上面的「Python 解释器」里指定 python.exe。";
            return;
        }
        var script = Path.Combine(AppContext.BaseDirectory, "Tools", "learning_engine.py");
        if (!File.Exists(script))
        {
            TxtLearningOutput.Text = "缺少脚本：\n" + script;
            return;
        }

        var output = new StringBuilder();
        // WPF 控件只能在 UI 线程访问：先把参数拷贝到局部变量，后台线程只读局部变量
        var minBattles = (int)SldLearnMinBattles.Value;
        var applyProfile = ChkLearnApplyProfile.IsChecked == true;
        _ = System.Threading.Tasks.Task.Run(() =>
        {
            try
            {
                // 把界面上的参数真正传给脚本。
                // 以前 Arguments 只有脚本路径，一个参数都不传 ——
                // 于是界面无论怎么调，脚本里 n>=3 / 是否落盘 都是硬编码，改了等于没改。
                var args = new StringBuilder();
                args.Append('"').Append(script).Append('"');
                args.Append(" --min-battles ").Append(minBattles);
                if (applyProfile) args.Append(" --apply");

                var psi = new ProcessStartInfo
                {
                    FileName = py,
                    Arguments = args.ToString(),
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true,
                    StandardOutputEncoding = Encoding.UTF8,
                    StandardErrorEncoding = Encoding.UTF8,
                };
                using var p = Process.Start(psi);
                if (p == null) { AppendLearning("无法启动进程"); return; }
                output.Append(p.StandardOutput.ReadToEnd());
                var err = p.StandardError.ReadToEnd();
                p.WaitForExit(180_000);
                if (output.Length == 0 && !string.IsNullOrWhiteSpace(err)) output.Append(err);
                AppendLearning(output.Length == 0 ? "（脚本没有输出）" : output.ToString());
            }
            catch (Exception ex)
            {
                AppendLearning("学习失败：" + ex.Message);
            }
        });
    }

    private void AppendLearning(string text) => Dispatcher.BeginInvoke(new Action(() =>
    {
        TxtLearningOutput.Text = text;
        TxtLearningOutput.ScrollToHome();
    }));

    // ================================================================ 行动出生点知识库

    private void RefreshSpawnDbStatus()
    {
        if (TxtSpawnDbStatus == null) return;
        try { TxtSpawnDbStatus.Text = SpawnDbUpdater.StatusLine(); }
        catch (Exception ex) { TxtSpawnDbStatus.Text = "状态读取失败：" + ex.Message; }
    }

    private void BtnScanSpawnDb_Click(object sender, RoutedEventArgs e)
    {
        TxtSpawnDbResult.Text = "正在扫描回放目录…";
        Btn_ScanEnabled(false);
        var gamePath = TxtGamePath.Text.Trim();
        var pythonPath = TxtPythonPath.Text.Trim();
        _ = System.Threading.Tasks.Task.Run(() =>
        {
            SpawnDbUpdater.UpdateOutcome r;
            try { r = SpawnDbUpdater.Update(gamePath, pythonPath); }
            catch (Exception ex) { r = new SpawnDbUpdater.UpdateOutcome { Ok = false, Message = "扫描失败：" + ex.Message }; }
            finally { Dispatcher.BeginInvoke(new Action(() => Btn_ScanEnabled(true))); }
            Dispatcher.BeginInvoke(new Action(() =>
            {
                TxtSpawnDbResult.Text = r.Message;
                RefreshSpawnDbStatus();
            }));
        });
    }

    private void BtnRebuildSpawnDb_Click(object sender, RoutedEventArgs e)
    {
        if (MessageBox.Show(
                "用回放目录里的全部回放重新计算出生点知识库（忽略已收录清单）。\n回放较多时可能要十几秒。确定继续？",
                "全量重算", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;

        TxtSpawnDbResult.Text = "正在全量重算…";
        Btn_ScanEnabled(false);
        var gamePath = TxtGamePath.Text.Trim();
        var pythonPath = TxtPythonPath.Text.Trim();
        _ = System.Threading.Tasks.Task.Run(() =>
        {
            SpawnDbUpdater.UpdateOutcome r;
            try { r = SpawnDbUpdater.Update(gamePath, pythonPath, rebuild: true); }
            catch (Exception ex) { r = new SpawnDbUpdater.UpdateOutcome { Ok = false, Message = "重算失败：" + ex.Message }; }
            finally { Dispatcher.BeginInvoke(new Action(() => Btn_ScanEnabled(true))); }
            Dispatcher.BeginInvoke(new Action(() =>
            {
                TxtSpawnDbResult.Text = r.Message;
                RefreshSpawnDbStatus();
            }));
        });
    }

    private void Btn_ScanEnabled(bool on)
    {
        // 扫描/重算期间禁用按钮，避免重复启动 Python 进程互相覆盖知识库文件
        foreach (var b in FindButtons("立即扫描回放", "全量重算")) b.IsEnabled = on;
    }

    /// <summary>按 Content 文本找按钮（XAML 里这几个按钮没起名字，用内容定位最省事）。</summary>
    private IEnumerable<Button> FindButtons(params string[] contents)
    {
        var found = new List<Button>();
        void Walk(DependencyObject node)
        {
            int n = System.Windows.Media.VisualTreeHelper.GetChildrenCount(node);
            for (int i = 0; i < n; i++)
            {
                var child = System.Windows.Media.VisualTreeHelper.GetChild(node, i);
                if (child is Button b && b.Content is string s && contents.Contains(s))
                    found.Add(b);
                Walk(child);
            }
        }
        Walk(this);
        return found;
    }

    /// <summary>
    /// 导出出生点知识库。用户可以把这份文件分享给别人，或作为备份 ——
    /// 这是「写出文件、可导入软件」需求的导出侧。
    /// </summary>
    private void BtnExportSpawnDb_Click(object sender, RoutedEventArgs e)
    {
        var src = ScenarioSpawnKnowledge.UserDbPath;
        if (!File.Exists(src))
        {
            MessageBox.Show("还没有可导出的知识库。\n先点「立即扫描回放」让程序打一局记一笔，或使用自带的基线库。",
                "无可导出内容", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var dlg = new SaveFileDialog
        {
            Title = "导出生效的出生点知识库",
            Filter = "出生点知识库|*.json|所有文件|*.*",
            FileName = $"spawn_db_{DateTime.Now:yyyyMMdd_HHmmss}.json"
        };
        if (dlg.ShowDialog() != true) return;
        try
        {
            File.Copy(src, dlg.FileName, overwrite: true);
            TxtSpawnDbResult.Text = $"✅ 已导出到 {dlg.FileName}";
        }
        catch (Exception ex)
        {
            TxtSpawnDbResult.Text = "❌ 导出失败：" + ex.Message;
        }
    }

    /// <summary>
    /// 导入出生点知识库：覆盖用户侧库并让知识库缓存失效。
    /// 覆盖前先备份现有的，避免用户误点把自己的积累冲掉。
    /// </summary>
    private void BtnImportSpawnDb_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "选择出生点知识库 JSON",
            Filter = "出生点知识库|*.json|所有文件|*.*"
        };
        if (dlg.ShowDialog() != true) return;

        try
        {
            var text = File.ReadAllText(dlg.FileName, Encoding.UTF8);
            // 先验一下是不是我们认识的格式，别把随便一个 json 覆盖进去把库弄坏
            if (!text.Contains("\"scenarios\"", StringComparison.Ordinal))
            {
                MessageBox.Show("这个文件看起来不是出生点知识库（缺少 scenarios 字段）。",
                    "格式不对", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            var dst = ScenarioSpawnKnowledge.UserDbPath;
            var dir = Path.GetDirectoryName(dst);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            if (File.Exists(dst))
            {
                var backup = dst + $".bak_{DateTime.Now:yyyyMMdd_HHmmss}";
                File.Copy(dst, backup, overwrite: true);
                TxtSpawnDbResult.Text = $"已备份原库到 {Path.GetFileName(backup)}；";
            }

            File.Copy(dlg.FileName, dst, overwrite: true);
            ScenarioSpawnKnowledge.Invalidate();
            RefreshSpawnDbStatus();
            TxtSpawnDbResult.Text += $"✅ 已导入 {Path.GetFileName(dlg.FileName)}";
            MessageBox.Show("知识库已导入并重新加载。\n进入行动模式时会自动匹配剧本并标注出生点。",
                "导入成功", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            TxtSpawnDbResult.Text = "❌ 导入失败：" + ex.Message;
        }
    }

    // ================================================================ 其他

    private void CmbTheme_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded) return;
        try
        {
            var tag = (CmbTheme.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "dark";
            ThemeManager.Apply(tag);
        }
        catch (Exception ex)
        {
            AppLog.Warn("切换主题失败: " + ex.Message);
        }
    }

    private void CmbAccent_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        // 只预览：真正应用在保存后由主窗口统一刷（避免半途改主题导致控件找不到资源）
    }

    private void BtnResetBubblePos_Click(object sender, RoutedEventArgs e)
    {
        _settings.BubbleLeft = -1;
        _settings.BubbleTop = -1;
        SettingsStore.Save(_settings);
        MessageBox.Show("气泡位置已重置，下次弹出会回到默认位置（屏幕右侧中部）。",
            "已重置", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private void BtnRefreshLog_Click(object sender, RoutedEventArgs e)
    {
        TxtLog.Text = AppLog.ReadTail(300);
        TxtLog.ScrollToEnd();
    }

    private void BtnExportLog_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new SaveFileDialog
        {
            Title = "导出日志",
            Filter = "日志文件|*.log|文本文件|*.txt|所有文件|*.*",
            FileName = $"WoWSBA_log_{DateTime.Now:yyyyMMdd_HHmmss}.log"
        };
        if (dlg.ShowDialog() == true)
        {
            MessageBox.Show(AppLog.ExportTo(dlg.FileName) ? "日志已导出：\n" + dlg.FileName : "导出失败（可能没有日志）",
                "导出", MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }

    private void BtnClearLog_Click(object sender, RoutedEventArgs e)
    {
        if (MessageBox.Show("确定清空全部日志？", "确认", MessageBoxButton.YesNo, MessageBoxImage.Question)
            != MessageBoxResult.Yes) return;
        AppLog.Clear();
        TxtLog.Text = "(日志已清空)";
    }

    private void BtnResetDefaults_Click(object sender, RoutedEventArgs e)
    {
        if (MessageBox.Show("把所有设置恢复默认值？（API Key、目录、小地图区域都会被清空）\n建议先记下当前配置。",
                "恢复默认", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;

        // 保留窗口位置与知识库路径（这些是"环境信息"而不是"偏好设置"，清掉只会让人重新配一遍）
        var keepShip = _settings.ShipDataPath;
        var keepGame = _settings.GamePath;
        var keepWin = (_settings.WindowLeft, _settings.WindowTop, _settings.WindowWidth, _settings.WindowHeight);
        var keepPos = (_settings.OverlayLeft, _settings.OverlayTop, _settings.LiveOverlayLeft, _settings.LiveOverlayTop);

        var fresh = new AppSettings
        {
            ShipDataPath = keepShip,
            GamePath = keepGame,
            WindowLeft = keepWin.Item1,
            WindowTop = keepWin.Item2,
            WindowWidth = keepWin.Item3,
            WindowHeight = keepWin.Item4,
            OverlayLeft = keepPos.Item1,
            OverlayTop = keepPos.Item2,
            LiveOverlayLeft = keepPos.Item3,
            LiveOverlayTop = keepPos.Item4,
        };
        SettingsStore.Save(fresh);

        // 关键修复：以前只 Save 到磁盘 + 用 fresh 刷 UI，**没有把 fresh 赋回 _settings**。
        // 结果内存里仍是旧值，主窗口的订阅者拿到 SettingsSaved 后读到的还是旧配置，
        // 必须重启才真正生效——"恢复默认"看起来生效了，其实是假象。
        // 用**反射**把 fresh 的所有属性整体拷回 _settings，而不是逐字段手写。
        //
        // 为什么：以前是手写 30 多行 `target.X = fresh.X`，每加一个设置项都得记得来这里补一行，
        // 漏了就会出现"恢复默认后某项没变"（AiTemperature / 学习参数 就漏过）。
        // 反射版一次写好，以后新增字段自动覆盖。
        // 环境信息（知识库路径、游戏目录、窗口/浮层位置、小地图区域）已经通过 fresh 的
        // 初始化器保留下来，所以这里直接整体复制即可，不会把它们清掉。
        try
        {
            var keepPreserved = new HashSet<string>
            {
                nameof(AppSettings.ShipDataPath), nameof(AppSettings.GamePath),
                nameof(AppSettings.WindowLeft), nameof(AppSettings.WindowTop),
                nameof(AppSettings.WindowWidth), nameof(AppSettings.WindowHeight),
                nameof(AppSettings.OverlayLeft), nameof(AppSettings.OverlayTop),
                nameof(AppSettings.LiveOverlayLeft), nameof(AppSettings.LiveOverlayTop),
                nameof(AppSettings.MinimapRegion), nameof(AppSettings.MinimapAnchorWindow),
            };

            foreach (var prop in typeof(AppSettings).GetProperties(
                         System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance))
            {
                if (!prop.CanRead || !prop.CanWrite) continue;
                if (keepPreserved.Contains(prop.Name)) continue;   // 这些 fresh 里已经保留原值
                try { prop.SetValue(_settings, prop.GetValue(fresh)); }
                catch (Exception ex) { AppLog.Warn($"恢复默认时复制 {prop.Name} 失败: {ex.Message}"); }
            }
        }
        catch (Exception ex)
        {
            AppLog.Warn("恢复默认值失败: " + ex.Message);
        }

        LoadFrom(_settings);
        UpdateProviderPanels();
        MessageBox.Show("已恢复默认值并生效（无需重启）。", "完成", MessageBoxButton.OK, MessageBoxImage.Information);
        SettingsSaved?.Invoke();
    }

    // ================================================================ 实时数据模组管理

    /// <summary>刷新模组状态文字（安装状态 / 路径 / 是否已产出数据）。</summary>
    private void RefreshProbeModStatus()
    {
        try
        {
            if (TxtProbeModStatus == null) return;
            TxtProbeModStatus.Text = ProbeModInstaller.DescribeStatus(_settings.GamePath);
        }
        catch (Exception ex)
        {
            if (TxtProbeModStatus != null) TxtProbeModStatus.Text = "检查失败：" + ex.Message;
        }
    }

    private void BtnInstallProbeMod_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var (ok, msg) = ProbeModInstaller.Install(_settings.GamePath);
            RefreshProbeModStatus();
            MessageBox.Show(msg, ok ? "安装完成" : "安装失败",
                MessageBoxButton.OK, ok ? MessageBoxImage.Information : MessageBoxImage.Error);
        }
        catch (Exception ex)
        {
            MessageBox.Show("安装异常：" + ex.Message, "错误", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void BtnUninstallProbeMod_Click(object sender, RoutedEventArgs e)
    {
        if (MessageBox.Show("确定卸载实时数据模组？\n卸载后实时血量/点亮/坐标将不可用（重启游戏后生效）。",
                "确认卸载", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
            return;
        try
        {
            var (ok, msg) = ProbeModInstaller.Uninstall(_settings.GamePath);
            RefreshProbeModStatus();
            MessageBox.Show(msg, ok ? "卸载完成" : "卸载失败",
                MessageBoxButton.OK, ok ? MessageBoxImage.Information : MessageBoxImage.Error);
        }
        catch (Exception ex)
        {
            MessageBox.Show("卸载异常：" + ex.Message, "错误", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void BtnOpenProbeDir_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var dir = ProbeModInstaller.GetProbeDir(_settings.GamePath);
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir))
            {
                MessageBox.Show("模组目录还不存在，请先点「安装 / 修复」。", "提示",
                    MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            Process.Start(new ProcessStartInfo { FileName = dir, UseShellExecute = true });
        }
        catch (Exception ex)
        {
            MessageBox.Show("打开目录失败：" + ex.Message, "错误", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    // ================================================================ 语音引擎 / TTS

    /// <summary>把下拉框选项解析成引擎枚举（Tag=Sherpa/System）。</summary>
    private static SpeechEngineKind ParseEngine(ComboBox? cmb)
    {
        var tag = (cmb?.SelectedItem as ComboBoxItem)?.Tag?.ToString();
        if (string.Equals(tag, "System", StringComparison.OrdinalIgnoreCase)) return SpeechEngineKind.System;
        if (string.Equals(tag, "WeChat", StringComparison.OrdinalIgnoreCase)) return SpeechEngineKind.WeChat;
        return SpeechEngineKind.Sherpa;
    }

    private void CmbSpeechEngine_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        // 只在切换时更新提示，避免控件还没初始化时被触发
        if (!IsLoaded) return;
        UpdateSherpaStatus();
    }

    /// <summary>
    /// 显示 sherpa 模型状态。找不到时说清"后果 + 去哪下 + 会自动降级"，
    /// 而不是让用户在"语音没反应"里猜。
    /// </summary>
    private void UpdateSherpaStatus()
    {
        if (TxtSherpaStatus == null) return;
        try
        {
            var engine = ParseEngine(CmbSpeechEngine);
            if (engine == SpeechEngineKind.System)
            {
                var info = VoiceController.GetInstalledRecognizerInfo();
                TxtSherpaStatus.Text = info != null
                    ? $"系统引擎可用：{info}"
                    : "⚠ 系统没有中文语音识别包（Win11 常见）。建议改用本地 sherpa 引擎，否则语音指令无法工作。";
                TxtSherpaStatus.Foreground = info != null
                    ? new SolidColorBrush(Color.FromRgb(0x8A, 0xE6, 0xBF))
                    : new SolidColorBrush(Color.FromRgb(0xF8, 0x71, 0x71));
                return;
            }

            string typed = TxtSherpaModelPath.Text.Trim();
            if (string.IsNullOrWhiteSpace(typed))
            {
                string? auto = SherpaModelImporter.ResolveModelDirectory(null, out _);
                TxtSherpaStatus.Text = auto != null
                    ? $"✅ 已自动找到模型：{auto}"
                    : "⚠ 尚未导入 sherpa 模型（约 26MB，不进安装包）。点「📦 导入模型…」选择解压后的 " +
                      SherpaModelImporter.DefaultModelFolderName +
                      " 目录；缺模型时会自动降级到 Windows 自带引擎。下载地址见下方提示。";
                TxtSherpaStatus.Foreground = new SolidColorBrush(auto != null
                    ? Color.FromRgb(0x8A, 0xE6, 0xBF) : Color.FromRgb(0xFB, 0xBF, 0x24));
                return;
            }

            if (SherpaModelImporter.LooksLikeSherpaModel(typed))
            {
                TxtSherpaStatus.Text = "✅ 模型目录有效：" + typed;
                TxtSherpaStatus.Foreground = new SolidColorBrush(Color.FromRgb(0x8A, 0xE6, 0xBF));
            }
            else
            {
                // 用户可能选到了模型根的上一层，这里顺手指出真正的模型子目录
                string? resolved = SherpaModelImporter.ResolveModelDirectory(typed, out _);
                if (resolved != null)
                {
                    TxtSherpaStatus.Text = $"✅ 已在该目录下找到模型：{resolved}";
                    TxtSherpaStatus.Foreground = new SolidColorBrush(Color.FromRgb(0x8A, 0xE6, 0xBF));
                }
                else
                {
                    TxtSherpaStatus.Text = "⚠ 目录不是有效的 sherpa 模型（应同时包含 tokens.txt 和 model.int8.onnx）：" + typed;
                    TxtSherpaStatus.Foreground = new SolidColorBrush(Color.FromRgb(0xF8, 0x71, 0x71));
                }
            }
        }
        catch (Exception ex)
        {
            TxtSherpaStatus.Text = "检查模型状态失败：" + ex.Message;
        }
    }

    /// <summary>
    /// 导入 sherpa 模型：选一个文件夹，复制到 %APPDATA%\WoWSBattleAssistant\models\&lt;名字&gt;。
    /// 放 AppData 而不是程序目录，避免装到 Program Files 时没有写权限。
    /// 具体校验/复制/BOM 清理都在 <see cref="SherpaModelImporter"/> 里。
    /// </summary>
    private void BtnImportSherpaModel_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var dlg = new OpenFolderDialog
            {
                Title = $"选择 sherpa 模型文件夹（{SherpaModelImporter.DefaultModelFolderName}）",
                Multiselect = false,
            };
            if (dlg.ShowDialog() != true) return;

            var src = dlg.FolderName;

            if (Directory.Exists(SherpaModelImporter.TargetModelsDir))
            {
                // 目标已存在时先问一句，避免把用户辛苦下好的模型悄悄覆盖掉
                string folderName = Path.GetFileName(src.TrimEnd('\\', '/'));
                string target = Path.Combine(SherpaModelImporter.TargetModelsDir, folderName);
                if (Directory.Exists(target) &&
                    MessageBox.Show("目标目录已存在，要覆盖吗？\n" + target, "确认",
                        MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
                    return;
            }

            string imported = SherpaModelImporter.ImportFromDirectory(src);
            TxtSherpaModelPath.Text = imported;
            UpdateSherpaStatus();
            MessageBox.Show($"模型已导入：\n{imported}\n\n下次启动语音时会自动使用它（无需重启程序即可在设置里切到本地引擎保存）。",
                "导入完成", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show("导入失败：" + ex.Message + "\n\n" + SherpaModelImporter.MissingModelAdvice,
                "错误", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    /// <summary>列出本机 Windows 语音（TTS 音色）。</summary>
    private void PopulateTtsVoices()
    {
        if (CmbTtsVoice == null) return;
        try
        {
            CmbTtsVoice.Items.Clear();
            var voices = VoiceSpeaker.GetInstalledVoices();
            var auto = new ComboBoxItem { Content = "（自动选择中文音色）", Tag = "" };
            CmbTtsVoice.Items.Add(auto);
            foreach (var v in voices)
            {
                var item = new ComboBoxItem
                {
                    Content = v.IsChinese ? v.Name + "（中文）" : v.Name,
                    Tag = v.Name,
                };
                CmbTtsVoice.Items.Add(item);
            }
            if (CmbTtsVoice.Items.Count <= 1)
            {
                CmbTtsVoice.Items.Add(new ComboBoxItem
                {
                    Content = "（未检测到任何 TTS 音色，请到 Windows 设置安装中文语音）",
                    Tag = "",
                    IsEnabled = false,
                });
            }
            CmbTtsVoice.SelectedIndex = 0;
        }
        catch (Exception ex)
        {
            AppLog.Warn("填充 TTS 音色失败: " + ex.Message);
        }
    }
}
