using System;
using System.Collections.Generic;
using System.Linq;

namespace WoWSBattleAssistant.Services;

/// <summary>
/// 收益模型系数（需求 14）。
///
/// 【为什么是"系数"而不是"公式"】
/// 客户端里的收益实现（`me2012623/BattleRewards`、`m4b5804ee/BattleResultsSystem`、
/// `RewardSourceSystem`、`RewardsStackSystem`、`ShipEconomicAttributesSystem`）全是
/// Lesta 加密 pyc，方法名和常量都读不出来；`Tools/gun_data.json` 里也只有
/// 口径/弹速/弹重/射程/装填，**没有 alphaDamage**，更没有 creditsFactor。
/// 所以这里先用"社区经验值 + 可调系数"做出**可解释的估算**，等真机数据攒够
/// （`results_&lt;tag&gt;.json` 一到手）再用最小二乘把系数拟合回来。
///
/// 所有字段都可以在设置里改 —— 拟合前它们是假设，拟合后它们就是参数。
/// </summary>
public sealed class EconomyCoefficients
{
    // ---- 银币（收入）----
    /// <summary>每点伤害获得的银币（10 级基准）。社区经验：10 级 BB 场均 6 万伤害 ≈ 25 万银币（含加成前约 12 万）。</summary>
    public double CreditsPerDamage { get; set; } = 2.0;

    /// <summary>每次击杀的银币。</summary>
    public double CreditsPerKill { get; set; } = 1200;

    /// <summary>胜利/失败基础银币。</summary>
    public double CreditsWin { get; set; } = 3500;
    public double CreditsLose { get; set; } = 1200;

    /// <summary>每条绶带的银币（占点、点亮、鱼雷命中…）。</summary>
    public double CreditsPerRibbon { get; set; } = 40;

    // ---- 银币（支出）----
    /// <summary>每点承受伤害的修理费（10 级大修 ≈ 满血 3 万 → 约 3.6 万银币）。</summary>
    public double RepairCostPerDamage { get; set; } = 1.15;

    /// <summary>每轮齐射的弹药费（按口径加权在 <see cref="ShellCostFor"/> 里算）。</summary>
    public double ShellCostPerSalvo { get; set; } = 45;

    // ---- 经验 ----
    public double ExpPerDamage { get; set; } = 0.33;
    public double ExpPerKill { get; set; } = 120;
    public double ExpWin { get; set; } = 500;
    public double ExpLose { get; set; } = 180;
    public double ExpPerRibbon { get; set; } = 8;

    /// <summary>等级缩放：低级船收益更低（1~5 级 ≈ 0.35~0.8，10 级 = 1.0+）。</summary>
    public double TierFactor(int tier) => tier switch
    {
        <= 0 => 1.0,
        1 => 0.30,
        2 => 0.38,
        3 => 0.46,
        4 => 0.55,
        5 => 0.65,
        6 => 0.75,
        7 => 0.85,
        8 => 0.95,
        9 => 1.05,
        10 => 1.20,
        _ => 1.20,
    };

    /// <summary>按口径估弹药费（毫米）：127→0.4，203→1.0，305→2.2，406→3.6，460→4.5 倍基准。</summary>
    public double ShellCostFor(double caliberMm)
    {
        if (caliberMm <= 0) return ShellCostPerSalvo;
        double relative = Math.Pow(caliberMm / 203.0, 2.2);
        return Math.Round(ShellCostPerSalvo * Math.Clamp(relative, 0.3, 6.0), 0);
    }
}

/// <summary>一局的收益估算快照。</summary>
public sealed class EconomySnapshot
{
    public long DealtDamage;
    public long TakenDamage;
    public int Kills;
    public int Salvos;
    public int Ribbons;

    public double CreditsIncome;
    public double CreditsCost;
    public double ExpIncome;

    /// <summary>净收益（银币）。</summary>
    public double CreditsNet => CreditsIncome - CreditsCost;

    /// <summary>最近一次变化（一炮命中后的增量），用于悬浮面板的"刚才这一炮值多少"。</summary>
    public double LastShotCredits;
    public double LastShotExp;
    public string LastShotNote = "";

    public string Summary =>
        $"伤害 {DealtDamage}｜银币 {CreditsNet:0}（收 {CreditsIncome:0} / 支 {CreditsCost:0}）｜经验 {ExpIncome:0}";
}

/// <summary>
/// 实时收益跟踪（需求 14 的"每开一炮就能看到值多少"）。
///
/// 输入全部来自探针已经采到的东西：
///   · `ProbeEvent`（Shooter/Victim/Damage）→ 造成伤害、承受伤害、击杀
///   · 齐射次数（按开火事件估）→ 弹药费
///   · 绶带计数 → 绶带收益
/// 输出是**估算**：系数见 <see cref="EconomyCoefficients"/>，等真实结算数据到手再拟合。
/// </summary>
public sealed class EconomyTracker
{
    private readonly EconomyCoefficients _coef;
    private readonly object _lock = new();

    private long _lastDealt;
    private long _lastTaken;
    private int _lastSalvos;
    private int _lastRibbons;
    private int _lastAliveEnemies = -1;

    public EconomySnapshot Snapshot { get; } = new();

    /// <summary>本局是否胜利（未知时 null，不参与计算）。</summary>
    public bool? Won { get; set; }

    public int Tier { get; set; }
    public double CaliberMm { get; set; }

    public EconomyTracker(EconomyCoefficients? coef = null) => _coef = coef ?? new EconomyCoefficients();

    /// <summary>重置（新对局）。</summary>
    public void Reset(int tier, double caliberMm)
    {
        lock (_lock)
        {
            Tier = tier;
            CaliberMm = caliberMm;
            _lastDealt = _lastTaken = 0;
            _lastSalvos = _lastRibbons = 0;
            _lastAliveEnemies = -1;
            Snapshot.DealtDamage = 0;
            Snapshot.TakenDamage = 0;
            Snapshot.Kills = 0;
            Snapshot.Salvos = 0;
            Snapshot.Ribbons = 0;
            Snapshot.CreditsIncome = 0;
            Snapshot.CreditsCost = 0;
            Snapshot.ExpIncome = 0;
            Snapshot.LastShotCredits = 0;
            Snapshot.LastShotExp = 0;
            Snapshot.LastShotNote = "";
            Won = null;
        }
    }

    /// <summary>
    /// 用当前累计值刷新。delta 由调用方给（相对上一拍的增量），
    /// 这样既能"每炮即时反映"，也不会因为重复传同样的总量而重复计费。
    /// </summary>
    public void Update(long dealtTotal, long takenTotal, int salvosTotal, int ribbonsTotal, int aliveEnemies)
    {
        lock (_lock)
        {
            long dDealt = Math.Max(0, dealtTotal - _lastDealt);
            long dTaken = Math.Max(0, takenTotal - _lastTaken);
            int dSalvo = Math.Max(0, salvosTotal - _lastSalvos);
            int dRibbon = Math.Max(0, ribbonsTotal - _lastRibbons);
            int dKill = 0;
            if (_lastAliveEnemies >= 0 && aliveEnemies >= 0 && aliveEnemies < _lastAliveEnemies)
                dKill = _lastAliveEnemies - aliveEnemies;   // 敌方减员 ≈ 我方击杀（近似）

            _lastDealt = dealtTotal;
            _lastTaken = takenTotal;
            _lastSalvos = salvosTotal;
            _lastRibbons = ribbonsTotal;
            _lastAliveEnemies = aliveEnemies;

            double tf = _coef.TierFactor(Tier);

            Snapshot.DealtDamage += dDealt;
            Snapshot.TakenDamage += dTaken;
            Snapshot.Salvos += dSalvo;
            Snapshot.Ribbons += dRibbon;
            Snapshot.Kills += dKill;

            double creditsIn = dDealt * _coef.CreditsPerDamage * tf
                             + dKill * _coef.CreditsPerKill * tf
                             + dRibbon * _coef.CreditsPerRibbon * tf;
            double creditsOut = dTaken * _coef.RepairCostPerDamage * tf
                              + dSalvo * _coef.ShellCostFor(CaliberMm) * tf;
            double expIn = dDealt * _coef.ExpPerDamage * tf
                         + dKill * _coef.ExpPerKill * tf
                         + dRibbon * _coef.ExpPerRibbon * tf;

            Snapshot.CreditsIncome += creditsIn;
            Snapshot.CreditsCost += creditsOut;
            Snapshot.ExpIncome += expIn;

            if (dDealt > 0 || dSalvo > 0)
            {
                Snapshot.LastShotCredits = creditsIn - creditsOut;
                Snapshot.LastShotExp = expIn;
                Snapshot.LastShotNote = dDealt > 0
                    ? $"+{dDealt} 伤害 → {creditsIn:0} 银币 / {expIn:0} 经验" +
                      (dSalvo > 0 ? $"，弹药 -{dSalvo * _coef.ShellCostFor(CaliberMm) * tf:0}" : "")
                    : $"空放 {dSalvo} 轮 → {creditsOut:0} 银币";
            }
        }
    }

    /// <summary>结算时把胜负加成补上（未知胜负就按失败算，宁可低估）。</summary>
    public void ApplyResult(bool won)
    {
        lock (_lock)
        {
            Won = won;
            double tf = _coef.TierFactor(Tier);
            Snapshot.CreditsIncome += (won ? _coef.CreditsWin : _coef.CreditsLose) * tf;
            Snapshot.ExpIncome += (won ? _coef.ExpWin : _coef.ExpLose) * tf;
        }
    }
}
