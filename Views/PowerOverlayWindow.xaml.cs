using System;
using System.Collections.Generic;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using WoWSBattleAssistant.Models;
using WoWSBattleAssistant.Services;

namespace WoWSBattleAssistant.Views;

/// <summary>
/// 顶部战力条（紧凑版）。
///
/// 显示逻辑不在这里：什么时候显示由 <see cref="PowerOverlayPresenter"/> 决定
/// （开局 90 秒 + 之后按住 ALT），这里只负责把 <see cref="PowerOverlayDisplay"/>
/// 画出来，以及拖动/展开/右键隐藏/复制。
///
/// 兼容旧的 <see cref="UpdatePower"/> 入口：直接 new 本窗口的旧代码仍可工作。
/// </summary>
public partial class PowerOverlayWindow : Window
{
    private const double CollapsedHeight = 46;
    private const double ExpandedHeight = 285;
    private const double DragThreshold = 4;

    private bool _expanded;
    private bool _dragging;
    private Point _mouseDownPos;
    private PowerOverlayDisplay _display = new();

    /// <summary>拖动结束（用于把 Left/Top 写回设置）。</summary>
    public event Action? DragCompleted;

    /// <summary>用户右键手动隐藏（Presenter 据此在本轮保持隐藏）。</summary>
    public event Action? UserHidden;

    public PowerOverlayWindow()
    {
        InitializeComponent();
    }

    // ================================================================ 渲染

    /// <summary>由 Presenter 调用：渲染一次完整面板数据（平均 PR/胜率已按存活者算好）。</summary>
    public void Render(PowerOverlayDisplay display)
    {
        _display = display;

        TxtEnemyAlive.Text = display.EnemyAlive >= 0
            ? $"敌方剩 {display.EnemyAlive} 人"
            : "敌方 —";
        Title = display.EnemyAlive >= 0
            ? $"战力对比 · 敌方剩 {display.EnemyAlive} 人"
            : "战力对比";

        TxtTeam1Score.Text = FormatPr(display.Ally);
        TxtTeam1Name.Text = FormatTeamLine(display.Ally, "我方");
        TxtTeam2Score.Text = FormatPr(display.Enemy);
        TxtTeam2Name.Text = FormatTeamLine(display.Enemy, "敌方");

        RenderPlayerList(display.EnemyPlayers);
        if (_expanded) Height = CalculateExpandedHeight(display.EnemyPlayers.Count);
    }

    /// <summary>兼容旧调用：把战绩查询结果直接转成显示数据（默认全员存活）。</summary>
    public void UpdatePower(IReadOnlyList<PlayerThreatInfo> infos)
    {
        Render(PowerOverlayDisplay.FromThreatInfos(infos));
    }

    /// <summary>新对局：收起明细、恢复紧凑高度。</summary>
    public void ResetForNewBattle()
    {
        _expanded = false;
        DetailPanel.Visibility = Visibility.Collapsed;
        Height = CollapsedHeight;
    }

    private static string FormatPr(PowerTeamDisplay team)
    {
        if (team.AveragePr is not int pr) return "—";
        return team.Partial ? $"~{pr}" : pr.ToString();
    }

    private static string FormatTeamLine(PowerTeamDisplay team, string label)
    {
        var rate = team.AverageWinRate is double wr ? $"{wr:0.0}%" : "—";
        return $"{label} {team.Count} 人 · 胜率 {rate}";
    }

    private void RenderPlayerList(IReadOnlyList<PowerPlayerDisplay> players)
    {
        PlayerListPanel.Children.Clear();

        if (players.Count == 0)
        {
            PlayerListPanel.Children.Add(new TextBlock
            {
                Text = "暂无敌方数据",
                Foreground = new SolidColorBrush(Color.FromRgb(0x5D, 0x65, 0x75)),
                FontSize = 8,
                Margin = new Thickness(0, 2, 0, 0),
            });
            return;
        }

        foreach (var player in players)
            PlayerListPanel.Children.Add(BuildPlayerLine(player));
    }

    private static TextBlock BuildPlayerLine(PowerPlayerDisplay player)
    {
        var muted = new SolidColorBrush(Color.FromRgb(0x6B, 0x73, 0x85));
        var aliveBrush = new SolidColorBrush(Color.FromRgb(0xD6, 0xDB, 0xE6));
        var text = new TextBlock
        {
            FontSize = 8.5,
            Margin = new Thickness(0, 1, 0, 1),
            TextTrimming = TextTrimming.CharacterEllipsis,
            ToolTip = string.IsNullOrWhiteSpace(player.ShipName)
                ? player.Name
                : $"{player.Name} · {player.ShipName}",
        };

        text.Inlines.Add(new Run(player.IsAlive ? "● " : "○ ")
        {
            Foreground = player.IsAlive
                ? new SolidColorBrush(Color.FromRgb(0x37, 0xD6, 0x7A))
                : muted,
        });

        text.Inlines.Add(new Run(player.Name + "  ")
        {
            Foreground = player.IsAlive ? aliveBrush : muted,
            FontWeight = FontWeights.SemiBold,
            TextDecorations = player.IsAlive ? null : TextDecorations.Strikethrough,
        });

        string stat;
        Brush statBrush;
        if (player.IsBot)
        {
            stat = "AI";
            statBrush = muted;
        }
        else if (!player.HasStats || player.PrValue <= 0)
        {
            stat = "无战绩";
            statBrush = muted;
        }
        else
        {
            stat = $"PR {player.PrValue} · {player.WinRate:0.0}%";
            statBrush = player.IsAlive && player.PrValue >= 1500
                ? new SolidColorBrush(Color.FromRgb(0x86, 0xEF, 0xAC))
                : muted;
        }

        text.Inlines.Add(new Run(stat) { Foreground = statBrush });
        return text;
    }

    // ================================================================ 一键复制（给队友/群聊）

    private void BtnCopyEnemy_Click(object sender, RoutedEventArgs e)
    {
        var d = _display;
        if (d.EnemyPlayers.Count == 0)
        {
            SetCopyFeedback("暂无数据：请先开局并查询战力");
            return;
        }

        var sb = new StringBuilder();
        sb.AppendLine($"【双方战力】我方 {FormatPrPlain(d.Ally)} VS 敌方 {FormatPrPlain(d.Enemy)}" +
                      $"（敌方剩 {d.EnemyAlive} 人 / 共 {d.EnemyTotal} 人）");
        sb.AppendLine("敌方：");

        for (int i = 0; i < d.EnemyPlayers.Count; i++)
        {
            var p = d.EnemyPlayers[i];
            string stat = p.IsBot
                ? "AI"
                : p.HasStats && p.PrValue > 0
                    ? $"PR {p.PrValue}｜胜率 {p.WinRate:0.0}%"
                    : "无战绩";
            string ship = string.IsNullOrWhiteSpace(p.ShipName) ? "?" : p.ShipName;
            string dead = p.IsAlive ? string.Empty : "（已阵亡）";
            sb.AppendLine($"{i + 1}. {p.Name}｜{ship}｜{stat}{dead}");
        }

        try
        {
            Clipboard.SetText(sb.ToString());
            SetCopyFeedback($"✅ 已复制敌方 {d.EnemyPlayers.Count} 人战力");
        }
        catch (Exception ex)
        {
            SetCopyFeedback($"❌ 复制失败: {ex.Message}");
        }
    }

    private static string FormatPrPlain(PowerTeamDisplay team)
        => team.AveragePr is int pr ? (team.Partial ? $"~{pr}" : pr.ToString()) : "—";

    /// <summary>复制反馈：按钮文字短暂变化后恢复。</summary>
    private void SetCopyFeedback(string text)
    {
        const string original = "📋 复制";
        BtnCopyEnemy.Content = text;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2.2) };
        timer.Tick += (_, _) =>
        {
            BtnCopyEnemy.Content = original;
            timer.Stop();
        };
        timer.Start();
    }

    // ================================================================ 交互

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        _mouseDownPos = e.GetPosition(this);
        _dragging = false;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (e.LeftButton != MouseButtonState.Pressed) return;

        var pos = e.GetPosition(this);
        if (!_dragging && (Math.Abs(pos.X - _mouseDownPos.X) > DragThreshold ||
                           Math.Abs(pos.Y - _mouseDownPos.Y) > DragThreshold))
        {
            _dragging = true;
        }
        if (_dragging)
        {
            Left += pos.X - _mouseDownPos.X;
            Top += pos.Y - _mouseDownPos.Y;
        }
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        if (_dragging)
        {
            _dragging = false;
            DragCompleted?.Invoke();
        }
        else
        {
            ToggleExpand();
        }
    }

    protected override void OnMouseRightButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseRightButtonUp(e);
        Hide();
        UserHidden?.Invoke();
    }

    private void ToggleExpand()
    {
        _expanded = !_expanded;
        if (_expanded)
        {
            DetailPanel.Visibility = Visibility.Visible;
            Height = CalculateExpandedHeight(_display.EnemyPlayers.Count);
        }
        else
        {
            DetailPanel.Visibility = Visibility.Collapsed;
            Height = CollapsedHeight;
        }
    }

    /// <summary>展开高度跟着人数走：人少时不铺满一大块空面板。</summary>
    private static double CalculateExpandedHeight(int playerCount)
        => Math.Min(ExpandedHeight, 88 + Math.Max(0, playerCount) * 12);
}
