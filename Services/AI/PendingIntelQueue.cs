using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace WoWSBattleAssistant.Services.AI;

/// <summary>
/// 待插入情报队列 —— 本项目的「插话发送」实现。
///
/// 【语义（对齐 DSH 的 steer / followup / inject）】
/// DSH 的 agent-loop 维护两条队列：
///   · next-turn —— 下一「轮」处理（用户点了排队，等本轮跑完再来一轮）
///   · next-step —— 下一「步」处理（当前轮内、step 边界注入，不打断正在跑的模型请求）
/// 本项目是「单次请求/响应」架构，没有天然的 step 边界，所以：
///   · <see cref="EnqueueNextTurn"/>  →  等当前请求结束后自动续跑一次（= followup 语义）
///   · <see cref="EnqueueNextStep"/>  →  与 next-turn 同队列，但在「本轮正在跑」时立刻可用，
///     由调用方在请求结束后的第一个空档取走（= step 边界注入的退化实现）
///
/// 【为什么不直接打断】
/// 点亮是瞬时战术信息。AI 往返 1~3 秒；如果为了"插话"取消正在跑的完整分析，
/// 会浪费已经生成的 token、破坏上下文前缀，体验比"晚一点看到"更差。
/// 所以默认走「不打断、下一轮带上」的路线。
///
/// 【线程安全】
/// 事件引擎在后台线程写入，UI/分析线程读取，全部走锁。
/// </summary>
public sealed class PendingIntelQueue
{
    private readonly object _gate = new();

    /// <summary>下一轮要带上的一次性情报（next-turn 语义）。</summary>
    private readonly List<IntelItem> _nextTurn = new();

    /// <summary>下一「步」要带上的情报（next-step 语义，优先于 next-turn 被取走）。</summary>
    private readonly List<IntelItem> _nextStep = new();

    private long _seq;

    /// <summary>一条待插入的情报。</summary>
    public sealed record IntelItem(string Category, string Text, DateTime At, long Seq)
    {
        /// <summary>格式化成给模型看的行。</summary>
        public string ToLine() => $"· [{At:HH:mm:ss}] 【{Category}】{Text}";
    }

    /// <summary>当前是否积压了情报。</summary>
    public bool HasItems
    {
        get { lock (_gate) return _nextStep.Count > 0 || _nextTurn.Count > 0; }
    }

    /// <summary>积压条数（诊断用）。</summary>
    public int Count
    {
        get { lock (_gate) return _nextStep.Count + _nextTurn.Count; }
    }

    /// <summary>加入 next-turn 队列：等本轮跑完后随下一轮一起带上。</summary>
    public void EnqueueNextTurn(string category, string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        lock (_gate)
        {
            _nextTurn.Add(new IntelItem(category, text.Trim(), DateTime.Now, ++_seq));
        }
    }

    /// <summary>加入 next-step 队列：下一个空档就被取走（比 next-turn 更早生效）。</summary>
    public void EnqueueNextStep(string category, string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        lock (_gate)
        {
            _nextStep.Add(new IntelItem(category, text.Trim(), DateTime.Now, ++_seq));
        }
    }

    /// <summary>
    /// 取走全部积压情报并清空队列。
    /// 返回 null 表示没有情报，调用方不需要做任何事。
    /// </summary>
    public string? Drain()
    {
        lock (_gate)
        {
            if (_nextStep.Count == 0 && _nextTurn.Count == 0) return null;
            // next-step 优先（它更"新鲜"），再按序号排。
            var all = _nextStep.Concat(_nextTurn).OrderBy(i => i.Seq).ToList();
            _nextStep.Clear();
            _nextTurn.Clear();
            var sb = new StringBuilder();
            foreach (var i in all) sb.AppendLine(i.ToLine());
            return sb.ToString().TrimEnd();
        }
    }

    /// <summary>只 peek 不清空（诊断用）。</summary>
    public IReadOnlyList<IntelItem> Peek()
    {
        lock (_gate) return _nextStep.Concat(_nextTurn).OrderBy(i => i.Seq).ToList();
    }

    /// <summary>清空（新对局开始时调用，避免上一局的情报污染下一局）。</summary>
    public void Clear()
    {
        lock (_gate)
        {
            _nextStep.Clear();
            _nextTurn.Clear();
        }
    }
}
