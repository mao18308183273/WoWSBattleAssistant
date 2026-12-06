using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace WoWSBattleAssistant.Services;

/// <summary>
/// 明/暗主题切换。
///
/// 设计目标：
///   1. 主题色只放在 Themes/DarkTheme.xaml / Themes/LightTheme.xaml 两个字典里；
///   2. 切换时整体替换 Application.Resources.MergedDictionaries 中的主题字典，
///      使用 DynamicResource 的样式/控件自动刷新；
///   3. 旧界面里存在大量硬编码深色（XAML 字面量、C# 里 new SolidColorBrush），
///      不改那些文件的前提下，这里在 UI 线程做一次“深色色值 → 主题资源”的运行时重映射，
///      让主窗口/设置窗口也能真正变浅；切回深色时恢复原值，不破坏原样。
///
/// 注意：
///   · 必须在 UI 线程调用。非 UI 线程会自动 BeginInvoke 到 UI 线程，不需要调用方 await。
///   · 游戏内叠加窗口（战力/实时战况/气泡/小地图/框选）刻意不参与重映射：
///     它们覆盖在游戏画面上，浅色底会显著降低可读性，保持深色更安全。
///   · 强调色 AccentBrush 不在主题字典中，由用户 AccentColor 独立控制，切换主题不会覆盖。
/// </summary>
public static class ThemeManager
{
    public const string Dark = "dark";
    public const string Light = "light";

    private const string ThemeDictionaryFolder = "Themes";

    /// <summary>主窗口/设置窗口才做硬编码色值重映射；叠加层保持深色。</summary>
    private static readonly HashSet<string> ThemedWindowTypes = new(StringComparer.Ordinal)
    {
        "WoWSBattleAssistant.Views.ShellWindow",
        "WoWSBattleAssistant.Views.SettingsWindow",
        "WoWSBattleAssistant.MainWindow",
    };

    /// <summary>
    /// 旧界面里高频出现的深色值到主题资源的映射。
    /// 这些是“原始深色值”，只在应用浅色主题时用于识别；切回深色时恢复原值。
    /// </summary>
    private static readonly Dictionary<Color, string> DarkColorResources = BuildDarkColorResources();

    /// <summary>记录被运行时重映射过的属性原值，切回深色时精确还原。</summary>
    private static readonly ConditionalWeakTable<DependencyObject, Dictionary<DependencyProperty, object>> OriginalValues = new();

    private static volatile string _current = Dark;
    private static bool _hooksInstalled;

    /// <summary>当前主题标识，始终为 "dark" 或 "light"。</summary>
    public static string Current => _current;

    /// <summary>当前是否为浅色主题。</summary>
    public static bool IsLight => string.Equals(_current, Light, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 应用主题。任意线程可调用；非 UI 线程会异步切换到 UI 线程执行。
    /// 取值不是 "light" 时按默认 "dark" 处理。
    /// </summary>
    public static void Apply(string theme)
    {
        string normalized = Normalize(theme);

        Application? app = Application.Current;
        if (app is null)
            return;

        if (!app.Dispatcher.CheckAccess())
        {
            app.Dispatcher.BeginInvoke(
                DispatcherPriority.Normal,
                new Action(() => Apply(normalized)));
            return;
        }

        ApplyOnUiThread(app, normalized);
    }

    private static void ApplyOnUiThread(Application app, string theme)
    {
        EnsureHooks();

        // 先把新字典完整加载出来，加载失败就保持原主题，避免“切一半”导致界面资源缺失。
        ResourceDictionary themeDictionary;
        try
        {
            themeDictionary = new ResourceDictionary { Source = BuildThemeUri(theme) };
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[ThemeManager] 加载 {theme} 主题字典失败: {ex}");
            return;
        }

        var merged = app.Resources.MergedDictionaries;
        for (int i = merged.Count - 1; i >= 0; i--)
        {
            if (IsThemeDictionary(merged[i]))
                merged.RemoveAt(i);
        }
        merged.Insert(0, themeDictionary);

        _current = theme;

        // 对已经打开的窗口做一次全量处理（窗口之后才创建的元素由 Loaded 钩子处理）。
        var windows = new List<Window>();
        foreach (Window window in app.Windows)
            windows.Add(window);

        bool light = theme == Light;
        foreach (Window window in windows)
        {
            if (!IsThemedWindow(window))
                continue;

            try
            {
                if (light)
                    RecolorTree(window);
                else
                    RestoreTree(window);
            }
            catch (Exception ex)
            {
                // 主题是锦上添花的功能，任何单个控件异常都不该影响主程序。
                Debug.WriteLine($"[ThemeManager] 处理窗口 {window.GetType().Name} 失败: {ex.Message}");
            }
        }
    }

    private static string Normalize(string? theme)
    {
        return string.Equals(theme?.Trim(), Light, StringComparison.OrdinalIgnoreCase)
            ? Light
            : Dark;
    }

    private static Uri BuildThemeUri(string theme)
    {
        string assembly = typeof(ThemeManager).Assembly.GetName().Name ?? "WoWSBattleAssistant";
        string file = theme == Light ? "LightTheme.xaml" : "DarkTheme.xaml";
        return new Uri(
            $"pack://application:,,,/{assembly};component/{ThemeDictionaryFolder}/{file}",
            UriKind.Absolute);
    }

    private static bool IsThemeDictionary(ResourceDictionary dictionary)
    {
        string source = dictionary.Source?.OriginalString ?? string.Empty;
        return source.Contains("DarkTheme.xaml", StringComparison.OrdinalIgnoreCase)
            || source.Contains("LightTheme.xaml", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsThemedWindow(Window window)
    {
        return ThemedWindowTypes.Contains(window.GetType().FullName ?? string.Empty);
    }

    // ================================================================ 运行时硬编码色重映射

    /// <summary>
    /// 递归处理一个视觉树节点。只处理当前窗口；模板内部由 TemplateBinding 控制的元素
    /// 不会被强行写值，避免破坏控件模板的 hover/focus 触发状态。
    /// </summary>
    private static void RecolorTree(DependencyObject node)
    {
        RecolorElement(node);

        if (node is RichTextBox richTextBox)
            RecolorDocument(richTextBox.Document);

        if (node is not Visual && node is not System.Windows.Media.Media3D.Visual3D)
            return;

        int count = VisualTreeHelper.GetChildrenCount(node);
        for (int i = 0; i < count; i++)
            RecolorTree(VisualTreeHelper.GetChild(node, i));
    }

    private static void RestoreTree(DependencyObject node)
    {
        RestoreElement(node);

        if (node is RichTextBox richTextBox)
            RestoreDocument(richTextBox.Document);

        if (node is not Visual && node is not System.Windows.Media.Media3D.Visual3D)
            return;

        int count = VisualTreeHelper.GetChildrenCount(node);
        for (int i = 0; i < count; i++)
            RestoreTree(VisualTreeHelper.GetChild(node, i));
    }

    private static void RecolorElement(DependencyObject element)
    {
        switch (element)
        {
            case TextBlock textBlock:
                RecolorProperty(textBlock, TextBlock.ForegroundProperty, isText: true);
                RecolorProperty(textBlock, TextBlock.BackgroundProperty, isText: false);
                break;

            case TextElement textElement:
                // Run / Paragraph / Hyperlink 等；RichTextBox 的分析输出颜色主要在这里。
                RecolorProperty(textElement, TextElement.ForegroundProperty, isText: true);
                RecolorProperty(textElement, TextElement.BackgroundProperty, isText: false);
                break;

            case Control control:
                RecolorProperty(control, Control.ForegroundProperty, isText: true);
                RecolorProperty(control, Control.BackgroundProperty, isText: false);
                RecolorProperty(control, Control.BorderBrushProperty, isText: false);
                break;

            case Border border:
                RecolorProperty(border, Border.BackgroundProperty, isText: false);
                RecolorProperty(border, Border.BorderBrushProperty, isText: false);
                break;

            case Panel panel:
                RecolorProperty(panel, Panel.BackgroundProperty, isText: false);
                break;

            case Shape shape:
                RecolorProperty(shape, Shape.FillProperty, isText: false);
                RecolorProperty(shape, Shape.StrokeProperty, isText: false);
                break;
        }
    }

    private static void RecolorProperty(DependencyObject element, DependencyProperty property, bool isText)
    {
        try
        {
            object local = element.ReadLocalValue(property);

            // 绑定/动态资源不碰：让 WPF 自己刷新，也更安全。
            if (local != DependencyProperty.UnsetValue && local is Expression)
                return;

            // 模板里的元素只在有本地硬编码值时处理；模板绑定/触发器交给模板本身。
            if (local == DependencyProperty.UnsetValue)
            {
                if (element is FrameworkElement fe && fe.TemplatedParent is not null)
                    return;
                if (element is FrameworkContentElement fce && fce.TemplatedParent is not null)
                    return;

                // ShellWindow 的 NavButton 是自定义 RadioButton 样式：选中/悬停时由样式触发器
                // 把文字切成 White/亮色、背景变深。若这里把它压成本地深色，触发器就失效，
                // 会出现深色字压在深色选中条上的低对比状态。保留其样式文字，让触发器继续工作。
                if (isText && element is ToggleButton)
                    return;
            }

            if (element.GetValue(property) is not SolidColorBrush current)
                return;

            if (!TryGetThemeResourceKey(current.Color, isText, out string resourceKey))
                return;

            if (Application.Current?.TryFindResource(resourceKey) is not Brush replacement)
                return;

            if (replacement is SolidColorBrush replacementBrush &&
                replacementBrush.Color == current.Color)
                return;

            if (!OriginalValues.TryGetValue(element, out Dictionary<DependencyProperty, object>? originals))
            {
                originals = new Dictionary<DependencyProperty, object>();
                OriginalValues.Add(element, originals);
            }

            // 只记录第一次（原始深色）的值；重复 Apply("light") 不覆盖。
            if (!originals.ContainsKey(property))
                originals[property] = local;

            element.SetValue(property, replacement);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[ThemeManager] 重映射 {property.Name} 失败: {ex.Message}");
        }
    }

    private static void RestoreElement(DependencyObject element)
    {
        if (!OriginalValues.TryGetValue(element, out Dictionary<DependencyProperty, object>? originals))
            return;

        foreach (KeyValuePair<DependencyProperty, object> item in originals)
        {
            try
            {
                if (item.Value == DependencyProperty.UnsetValue)
                    element.ClearValue(item.Key);
                else
                    element.SetValue(item.Key, item.Value);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[ThemeManager] 恢复 {item.Key.Name} 失败: {ex.Message}");
            }
        }

        OriginalValues.Remove(element);
    }

    private static bool TryGetThemeResourceKey(Color color, bool isText, out string resourceKey)
    {
        resourceKey = string.Empty;

        if (color.A == 0)
            return false;

        // XAML 里的 Foreground="White" 在浅色主题下必须变成深色文字，否则不可读。
        if (isText && color == Colors.White)
        {
            resourceKey = "PrimaryTextBrush";
            return true;
        }

        return DarkColorResources.TryGetValue(color, out resourceKey!);
    }

    private static Dictionary<Color, string> BuildDarkColorResources()
    {
        return new Dictionary<Color, string>
        {
            // 背景 / 层级
            [ColorOf("#FF0F1117")] = "AppBackgroundBrush",
            [ColorOf("#F00F1117")] = "OverlayBackgroundBrush",
            [ColorOf("#FF171C2B")] = "PanelBackgroundBrush",
            [ColorOf("#FF1B202E")] = "CardBackgroundBrush",
            [ColorOf("#FF111827")] = "CardBackgroundBrush",
            [ColorOf("#FF222838")] = "CardAltBackgroundBrush",
            [ColorOf("#FF2A3145")] = "CardHoverBackgroundBrush",
            [ColorOf("#FF2A3242")] = "CardHoverBackgroundBrush",
            [ColorOf("#FF141823")] = "BgSoftBrush",
            [ColorOf("#FF12161F")] = "InputBackgroundBrush",
            [ColorOf("#FF171C29")] = "InputHoverBackgroundBrush",

            // 边框 / 分隔
            [ColorOf("#FF2B3247")] = "BorderBrush",
            [ColorOf("#FF1F2937")] = "BorderBrush",
            [ColorOf("#FF232A3C")] = "DividerBrush",
            [ColorOf("#FF3A4159")] = "InputBorderHoverBrush",
            [ColorOf("#FF2C3448")] = "ComboBoxItemHoverBrush",
            [ColorOf("#FF39415A")] = "ScrollBarThumbBrush",
            [ColorOf("#FF4B5572")] = "ScrollBarThumbHoverBrush",
            [ColorOf("#FF63CFFB")] = "SliderThumbHoverBrush",

            // 文字
            [ColorOf("#FFE8ECF4")] = "PrimaryTextBrush",
            [ColorOf("#FFD4D8E2")] = "PrimaryTextBrush",
            [ColorOf("#FF9BA4B8")] = "SecondaryTextBrush",
            [ColorOf("#FF5D6575")] = "MutedTextBrush",
            [ColorOf("#FFC9D1E0")] = "SettingsLabelBrush",
            [ColorOf("#FF7C8599")] = "SettingsHintBrush",
        };
    }

    private static Color ColorOf(string hex)
    {
        return (Color)ColorConverter.ConvertFromString(hex)!;
    }

    // ================================================================ FlowDocument / 内容元素

    private static void RecolorDocument(FlowDocument? document)
    {
        if (document is null)
            return;

        RecolorLogicalTree(document, new HashSet<DependencyObject>());
    }

    private static void RecolorLogicalTree(DependencyObject node, HashSet<DependencyObject> visited)
    {
        if (!visited.Add(node))
            return;

        RecolorElement(node);

        foreach (object child in LogicalTreeHelper.GetChildren(node))
        {
            if (child is DependencyObject childObject)
                RecolorLogicalTree(childObject, visited);
        }
    }

    private static void RestoreDocument(FlowDocument? document)
    {
        if (document is null)
            return;

        RestoreLogicalTree(document, new HashSet<DependencyObject>());
    }

    private static void RestoreLogicalTree(DependencyObject node, HashSet<DependencyObject> visited)
    {
        if (!visited.Add(node))
            return;

        RestoreElement(node);

        foreach (object child in LogicalTreeHelper.GetChildren(node))
        {
            if (child is DependencyObject childObject)
                RestoreLogicalTree(childObject, visited);
        }
    }

    // ================================================================ 后创建元素的钩子

    private static void EnsureHooks()
    {
        if (_hooksInstalled)
            return;

        // 窗口/页面是延迟创建或用户操作后才生成的，Loaded 时补做重映射。
        EventManager.RegisterClassHandler(
            typeof(FrameworkElement),
            FrameworkElement.LoadedEvent,
            new RoutedEventHandler(OnFrameworkElementLoaded));

        EventManager.RegisterClassHandler(
            typeof(FrameworkContentElement),
            FrameworkContentElement.LoadedEvent,
            new RoutedEventHandler(OnFrameworkContentElementLoaded));

        // RichTextBox 的分析内容是运行时逐段写入的，TextChanged 时补扫 FlowDocument。
        EventManager.RegisterClassHandler(
            typeof(TextBoxBase),
            TextBoxBase.TextChangedEvent,
            new TextChangedEventHandler(OnRichTextBoxTextChanged));

        _hooksInstalled = true;
    }

    private static void OnFrameworkElementLoaded(object sender, RoutedEventArgs e)
    {
        if (!IsLight || sender is not DependencyObject element || !IsInThemedWindow(element))
            return;

        try
        {
            RecolorElement(element);
            if (element is RichTextBox richTextBox)
                RecolorDocument(richTextBox.Document);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[ThemeManager] Loaded 重映射失败: {ex.Message}");
        }
    }

    private static void OnFrameworkContentElementLoaded(object sender, RoutedEventArgs e)
    {
        if (!IsLight || sender is not DependencyObject element || !IsInThemedWindow(element))
            return;

        try
        {
            RecolorElement(element);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[ThemeManager] 内容元素重映射失败: {ex.Message}");
        }
    }

    private static void OnRichTextBoxTextChanged(object sender, TextChangedEventArgs e)
    {
        if (!IsLight || sender is not RichTextBox richTextBox || !IsInThemedWindow(richTextBox))
            return;

        try
        {
            RecolorDocument(richTextBox.Document);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[ThemeManager] FlowDocument 重映射失败: {ex.Message}");
        }
    }

    private static bool IsInThemedWindow(DependencyObject element)
    {
        if (element is Window window)
            return IsThemedWindow(window);

        Window? owner = Window.GetWindow(element);
        if (owner is not null)
            return IsThemedWindow(owner);

        // Run/Paragraph 等 FrameworkContentElement 可能拿不到 Window，沿逻辑树向上找。
        DependencyObject? current = element;
        for (int depth = 0; current is not null && depth < 64; depth++)
        {
            if (current is Window currentWindow)
                return IsThemedWindow(currentWindow);

            current = current switch
            {
                FrameworkContentElement contentElement => contentElement.Parent,
                FrameworkElement frameworkElement => frameworkElement.Parent,
                _ => LogicalTreeHelper.GetParent(current),
            };
        }

        return false;
    }
}
