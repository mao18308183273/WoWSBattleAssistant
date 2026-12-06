#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""
revenue_fit.py —— 战舰世界助手「收益公式」拟合脚手架（需求 14）

================================================================================
一、这个脚本解决什么问题
================================================================================
客户端里的收益实现（BattleRewards / BattleResultsSystem / RewardSourceSystem /
RewardsStackSystem / ShipEconomicAttributesSystem）是 Lesta 加密 pyc，读不出公式；
所以只能**用自己采集的对局数据反推**：
    输入 x = 这一局干了什么（伤害/击沉/点亮/绶带/胜负/等级/金币船…）
    输出 y = 结算真实给了多少（credits 或 exp）
本脚本读 `records.jsonl`（每局一行，由 Services/RevenueCollector.cs 落盘），
先导出特征矩阵 CSV，再做最小二乘 / 岭回归，打印系数与 R²。

================================================================================
二、数据从哪来 / 哪些字段可用
================================================================================
默认路径（Windows）：
    %APPDATA%\\WoWSBattleAssistant\\revenue\\records.jsonl
每条记录的关键字段（缺失一律是 null，**不是 0**）：

    目标 y：
        credits     结算净银币（privateData.init_economics.credits）
        exp         结算经验（privateData.init_economics.exp）
        注意：只有捕获到 stats_<tag>.json 的局才有 y；没有 y 的局会被丢弃，
        脚本会明确打印"因缺 y 丢弃 N 局"。

    自变量 x（本脚本默认全部尝试，缺失用**中位数填补**并记日志）：
        myDamage        我方造成的伤害
        dmgAp/He/Sap    主炮 AP/HE/SAP 伤害
        dmgTorpedo      鱼雷伤害
        dmgFire/Flood   点火/进水伤害
        dmgRam          撞击伤害
        dmgSecondary    副炮伤害
        dmgCarrier      航母/航空伤害
        kills           击沉数
        citadels        核心区
        hits / shots    主炮命中/开火数
        hitRate         命中率
        fires / floods  造成起火/进水次数
        receivedDamage  承受伤害
        potentialDamage 潜在伤害（agro_total）
        receivedFires / receivedFloods  被点火/进水次数
        spots           点亮数（首亮）
        ribbonTotal     绶带总数
        baseExp         基础经验（经济系统里的"中间量"，拟合 exp 时很有用）
        expModifiers / creditsModifiers  结算里的加成汇总（信号旗/迷彩/加成卡混在一起）
        spendings       结算扣费（修理/弹药/补给，负值）
        shipTier        舰船等级
        durationMin     对局时长（分钟）
        win             胜负（1/0，胜负未知的局填中位数并在 CSV 里标出）

    独热编码（类别变量）：
        mode            随机战/排位战/行动/大乱斗…
        shipClass       战列舰/巡洋舰/驱逐舰/航母/潜艇
        isPremiumShip   金币舰
        isSpecialShip   特种舰

    **不放进特征**：shipDisplay（舰船身份）。原因见下面"过拟合"一节：
    按舰船记忆系数会得到"这艘船昨天打了 8 万所以今天也 8 万"的伪规律，
    舰船只用来做 GroupKFold 分组和残差检查。

================================================================================
三、怎么避免过拟合（重要）
================================================================================
1. 样本门槛：< 50 局直接拒绝（退出码 2）。20 个特征 + 50 局已经接近饱和，
   少于 50 局拟合出来的系数没有统计意义，纯属自欺。
2. 按舰船分组的交叉验证（GroupKFold by ship）：同一艘船的多局高度相关
   （玩家水平、船的特性、常玩模式都一样），随机 KFold 会把"同一条船的不同局"
   同时放进训练/测试，导致 R² 虚高。这里按 shipDisplay 分组，保证测试集里的船
   训练时一次都没见过，得到的才是"换一艘船还能不能算准"。
3. VIF（方差膨胀因子）检查：伤害、命中、开火数、绶带之间强相关，
   直接最小二乘会让系数正负乱跳（例如 myDamage 系数变成负数）。
   VIF > 10 的特征会打印出来；**优先删特征而不是加特征**。
4. 时间切分（前 70% 训练 / 后 30% 测试）：收益公式会随版本/活动变，
   随机切分会让"未来"泄漏进训练。时间切分模拟真实使用场景："用过去的数据预测下一局"。
5. 岭回归（--ridge）自带 L2 惩罚，配合标准化使用；alpha 越大系数越保守。
6. 系数符号的合理性检查：伤害的系数必须 > 0、spendings 必须 <= 0，
   否则说明共线性/样本偏差严重，先别用这套系数。

================================================================================
四、用法
================================================================================
    python revenue_fit.py                        # 默认拟合 credits
    python revenue_fit.py --target exp
    python revenue_fit.py --target credits --ridge 1.0
    python revenue_fit.py --input "D:\\data\\records.jsonl" --csv "D:\\data\\features.csv"
    python revenue_fit.py --min-samples 50       # 门槛可调，但 <50 不建议
    python revenue_fit.py --diagnose             # 只跑诊断，不拟合（0 样本也能跑）
    python revenue_fit.py --quality              # 只输出数据质量报告

五、诊断模式与数据质量报告（2026-11-14 新增）
================================================================================
【为什么要加】
原来的脚本 < 50 局直接 exit 2，用户看到的只有一句「样本不足」，
不知道还差什么、缺哪个字段、数据到底烂在哪。现在：

  1. 样本 < min-samples 时不再直接退出，而是自动切到「诊断模式」：
       · 数据质量报告（多少局有完整结算 / 多少局缺关键字段 / 字段缺失率排行）
       · 特征统计（每个特征有多少非空、中位数、分位数）
       · 相关性矩阵（特征两两相关 + 与 y 的相关）
       · 离群检测（按 y 的修正 z 分数 MAD 挑出可疑局）
     0 样本时只提示「没有任何数据」，但仍然 exit 0（不算崩溃）。
  2. --diagnose / --quality 可以显式只跑诊断，不看门槛。

退出码：
    0  成功（含「诊断模式」和「0 样本」——只要没崩就返回 0）
    2  用户显式要求拟合（--no-diagnose）但样本不足
    1  其它错误（文件不存在等）

数据质量报告看什么：
    y 覆盖率：有 y（银币/经验）的局数 / 总局数。这是能不能拟合的唯一硬指标。
    完整结算率：statsCaptured 为 true 的局数占比。
    关键字段缺失率排行：PotentialDamage / MyDamage / ReceivedDamage 等
      最重要的字段各自的缺失百分比，直接告诉你「还差多少局 / 哪个字段没采到」。
    agro 专项：agro_art / agro_air 的覆盖率，以及
      PotentialDamage == agro_art + agro_air 的校验通过率。

依赖：Python 3.6+，只用标准库。装了 numpy 会自动用（更快），没装也能跑。
================================================================================
"""

from __future__ import annotations

import argparse
import csv
import io
import json
import math
import os
import sys
from collections import Counter, OrderedDict

# Windows 控制台默认 GBK，直接 print 中文/特殊字符会 UnicodeEncodeError。
# 这里强制改成 UTF-8；老 Python 没有 reconfigure 就忽略。
try:
    sys.stdout.reconfigure(encoding="utf-8", errors="replace")
    sys.stderr.reconfigure(encoding="utf-8", errors="replace")
except Exception:
    pass


# ==============================================================================
#  记录读取 / 字段提取
# ==============================================================================

def default_input_path() -> str:
    appdata = os.environ.get("APPDATA") or os.path.expanduser("~")
    return os.path.join(appdata, "WoWSBattleAssistant", "revenue", "records.jsonl")


def load_records(path: str):
    """逐行读 JSONL；坏行跳过（采集端是追加写，崩溃时可能留半行）。"""
    records = []
    bad = 0
    with io.open(path, "r", encoding="utf-8-sig") as f:
        for line in f:
            line = line.strip()
            if not line:
                continue
            try:
                obj = json.loads(line)
            except Exception:
                bad += 1
                continue
            if isinstance(obj, dict):
                records.append(obj)
    return records, bad


def as_num(value):
    """把 JSON 里的数字/数字字符串转 float；其它（None/布尔/空串）返回 None。"""
    if value is None or isinstance(value, bool):
        return None
    if isinstance(value, (int, float)):
        f = float(value)
        return f if math.isfinite(f) else None
    if isinstance(value, str):
        try:
            f = float(value.strip())
            return f if math.isfinite(f) else None
        except Exception:
            return None
    return None


def get(obj, key, default=None):
    v = obj.get(key, default)
    return v if v is not None else default


def duration_min(obj):
    sec = as_num(obj.get("durationSec"))
    return None if sec is None else sec / 60.0


def win_flag(obj):
    won = obj.get("won")
    if won is True:
        return 1.0
    if won is False:
        return 0.0
    return None


# 数值特征：name -> 提取函数（返回 float 或 None）
NUMERIC_FEATURES = OrderedDict([
    ("myDamage", lambda r: as_num(r.get("myDamage"))),
    # ---- 伤害分项（结算 me.damage_* 逐项拆开）----
    ("dmgMain", lambda r: as_num(r.get("dmgMain"))),
    ("dmgAp", lambda r: as_num(r.get("dmgAp"))),
    ("dmgHe", lambda r: as_num(r.get("dmgHe"))),
    ("dmgSap", lambda r: as_num(r.get("dmgSap"))),
    ("dmgTorpedo", lambda r: as_num(r.get("dmgTorpedo"))),
    ("dmgTpdDeep", lambda r: as_num(r.get("dmgTpdDeep"))),
    ("dmgFire", lambda r: as_num(r.get("dmgFire"))),
    ("dmgFlood", lambda r: as_num(r.get("dmgFlood"))),
    ("dmgRam", lambda r: as_num(r.get("dmgRam"))),
    ("dmgSecondary", lambda r: as_num(r.get("dmgSecondary"))),
    ("dmgCarrier", lambda r: as_num(r.get("dmgCarrier"))),
    ("dmgTbomb", lambda r: as_num(r.get("dmgTbomb"))),
    ("dmgOther", lambda r: as_num(r.get("dmgOther"))),
    ("kills", lambda r: as_num(r.get("kills"))),
    ("citadels", lambda r: as_num(r.get("citadels"))),
    ("hits", lambda r: as_num(r.get("hits"))),
    ("shots", lambda r: as_num(r.get("shots"))),
    ("hitRate", lambda r: as_num(r.get("hitRate"))),
    ("fires", lambda r: as_num(r.get("fires"))),
    ("floods", lambda r: as_num(r.get("floods"))),
    # ---- 承伤（结算 me.received_* / module_*）----
    ("receivedDamage", lambda r: as_num(r.get("receivedDamage"))),
    ("receivedDamageFire", lambda r: as_num(r.get("receivedDamageFire"))),
    ("receivedDamageByHe", lambda r: as_num(r.get("receivedDamageByHe"))),
    ("receivedHitsByArtillery", lambda r: as_num(r.get("receivedHitsByArtillery"))),
    # 潜在伤害 = agro_art + agro_air（不是 agro_total，结算里没有这个键）
    ("potentialDamage", lambda r: as_num(r.get("potentialDamage"))),
    ("agroArt", lambda r: as_num(r.get("agroArt"))),
    ("agroAir", lambda r: as_num(r.get("agroAir"))),
    ("receivedFires", lambda r: as_num(r.get("receivedFires"))),
    ("receivedFloods", lambda r: as_num(r.get("receivedFloods"))),
    # ---- 模块（隐藏数据，扛伤换收益的核心证据）----
    ("moduleMajorCrits", lambda r: as_num(r.get("moduleMajorCrits"))),
    ("moduleBreaks", lambda r: as_num(r.get("moduleBreaks"))),
    # ---- 团队 / 点亮 / 占点 ----
    ("spots", lambda r: as_num(r.get("spots"))),
    ("firstSpots", lambda r: as_num(r.get("firstSpots"))),
    ("teamShipsKilled", lambda r: as_num(r.get("teamShipsKilled"))),
    ("cpCapturePoints", lambda r: as_num(r.get("cpCapturePoints"))),
    ("planesKilledByPlane", lambda r: as_num(r.get("planesKilledByPlane"))),
    ("ribbonTotal", lambda r: as_num(r.get("ribbonTotal"))),
    ("baseExp", lambda r: as_num(r.get("baseExp"))),
    ("expModifiers", lambda r: as_num(r.get("expModifiers"))),
    ("creditsModifiers", lambda r: as_num(r.get("creditsModifiers"))),
    ("spendings", lambda r: as_num(r.get("spendings"))),
    ("shipTier", lambda r: as_num(r.get("shipTier"))),
    ("durationMin", duration_min),
    ("win", win_flag),
])

# 类别特征：name -> 提取函数（返回字符串或 None）
CATEGORICAL_FEATURES = OrderedDict([
    ("mode", lambda r: get(r, "mode")),
    ("shipClass", lambda r: get(r, "shipClass")),
    ("isPremiumShip", lambda r: None if r.get("isPremiumShip") is None else ("1" if r.get("isPremiumShip") else "0")),
    ("isSpecialShip", lambda r: None if r.get("isSpecialShip") is None else ("1" if r.get("isSpecialShip") else "0")),
])

TARGET_FIELD = {
    "credits": "credits",
    "exp": "exp",
}

MIN_SAMPLES_DEFAULT = 50


# ==============================================================================
#  线性代数（纯标准库；有 numpy 时优先用 numpy）
# ==============================================================================

def _solve_pure(a, b):
    """高斯消元解 a x = b（a 会被复制）。返回 x；奇异返回 None。"""
    n = len(a)
    m = [row[:] + [b[i]] for i, row in enumerate(a)]
    for col in range(n):
        # 选主元
        pivot = max(range(col, n), key=lambda r: abs(m[r][col]))
        if abs(m[pivot][col]) < 1e-12:
            return None
        if pivot != col:
            m[col], m[pivot] = m[pivot], m[col]
        pv = m[col][col]
        for r in range(col + 1, n):
            factor = m[r][col] / pv
            if factor == 0:
                continue
            for c in range(col, n + 1):
                m[r][c] -= factor * m[col][c]
    x = [0.0] * n
    for r in range(n - 1, -1, -1):
        s = m[r][n]
        for c in range(r + 1, n):
            s -= m[r][c] * x[c]
        x[r] = s / m[r][r]
    return x


def _transpose(x):
    return [list(col) for col in zip(*x)]


def _matmul(a, b):
    bt = _transpose(b)
    return [[sum(av * bv for av, bv in zip(row, col)) for col in bt] for row in a]


def _matvec(a, v):
    return [sum(av * bv for av, bv in zip(row, v)) for row in a]


def _dot(a, b):
    return sum(x * y for x, y in zip(a, b))


def fit_linear(x, y, ridge=0.0):
    """
    最小二乘 / 岭回归：x 已标准化、不含常数项；返回 (intercept, coefs)。
    岭回归只惩罚斜率，不惩罚截距。
    """
    n = len(x)
    if n == 0:
        return None, None
    p = len(x[0])

    try:
        import numpy as np  # 可选依赖
        xa = np.asarray(x, dtype=float)
        ya = np.asarray(y, dtype=float)
        if ridge > 0:
            xtx = xa.T @ xa + ridge * np.eye(p)
        else:
            xtx = xa.T @ xa
        xty = xa.T @ ya
        try:
            beta = np.linalg.solve(xtx, xty)
        except Exception:
            beta = np.linalg.lstsq(xtx, xty, rcond=None)[0]
        intercept = float(ya.mean())
        return intercept, [float(b) for b in beta]
    except Exception:
        pass

    # ---- 纯 Python 回退 ----
    xt = _transpose(x)
    xtx = _matmul(xt, x)
    if ridge > 0:
        for i in range(p):
            xtx[i][i] += ridge
    xty = _matvec(xt, y)
    beta = _solve_pure(xtx, xty)
    if beta is None:
        return None, None
    intercept = sum(y) / n
    return intercept, beta


def predict(intercept, coefs, row):
    return intercept + _dot(coefs, row)


def r_squared(y_true, y_pred):
    n = len(y_true)
    if n == 0:
        return float("nan")
    mean = sum(y_true) / n
    ss_tot = sum((v - mean) ** 2 for v in y_true)
    ss_res = sum((t - p) ** 2 for t, p in zip(y_true, y_pred))
    if ss_tot <= 1e-12:
        return float("nan")
    return 1.0 - ss_res / ss_tot


# ==============================================================================
#  特征工程
# ==============================================================================

def median(values):
    vals = sorted(v for v in values if v is not None)
    if not vals:
        return 0.0
    mid = len(vals) // 2
    return vals[mid] if len(vals) % 2 == 1 else (vals[mid - 1] + vals[mid]) / 2.0


def build_matrix(records, target, verbose=True):
    """
    返回 (rows, feature_names, y, meta, warnings)
      rows: 每行是 float 列表（缺失已用中位数填补）
      meta: 每行对应的 collectedAt / ship / mode / map（写 CSV + 分组用）

    verbose=False 时把"逐特征中位数填补"那一大串提示压成一行汇总。
    诊断模式用它：那时候用户关心的是"整体缺多少"，不是 30 行同一个意思的提示。
    """
    target_key = TARGET_FIELD[target]
    warnings = []

    # 先筛出有 y 的局
    usable = []
    dropped_no_target = 0
    for r in records:
        y = as_num(r.get(target_key))
        if y is None:
            dropped_no_target += 1
            continue
        usable.append((r, y))

    if dropped_no_target:
        warnings.append("因缺 %s 丢弃 %d 局（这些局没捕获到 stats 结算）" % (target_key, dropped_no_target))

    if not usable:
        return [], [], [], [], warnings

    # ---- 数值特征：先算每列中位数 ----
    values_by_feature = OrderedDict()
    for name, extractor in NUMERIC_FEATURES.items():
        values_by_feature[name] = [extractor(r) for r, _ in usable]

    medians = OrderedDict((name, median(vals)) for name, vals in values_by_feature.items())
    missing_counts = OrderedDict(
        (name, sum(1 for v in vals if v is None)) for name, vals in values_by_feature.items()
    )
    if verbose:
        for name, cnt in missing_counts.items():
            if cnt:
                warnings.append("特征 %-16s 缺失 %d/%d，已用中位数 %.4g 填补"
                                % (name, cnt, len(usable), medians[name]))
    else:
        n_affected = sum(1 for cnt in missing_counts.values() if cnt)
        if n_affected:
            warnings.append("%d/%d 个特征有缺失（明细见下方「特征统计」），已用中位数填补"
                            % (n_affected, len(missing_counts)))

    # ---- 类别特征：收集取值（出现次数 >= 2 才建哑变量，避免为 1 局建一列） ----
    cat_values = OrderedDict()
    for name, extractor in CATEGORICAL_FEATURES.items():
        counter = Counter(extractor(r) for r, _ in usable if extractor(r) is not None)
        kept = sorted(k for k, v in counter.items() if v >= 2)
        cat_values[name] = kept
        skipped = [k for k, v in counter.items() if v < 2]
        if skipped:
            warnings.append("类别 %-12s 里出现 <2 次的取值已忽略：%s" % (name, ", ".join(skipped)))

    feature_names = list(NUMERIC_FEATURES.keys())
    for name, kept in cat_values.items():
        # 与下面组装矩阵时的规则保持一致：最后一个取值作为基准类，不进矩阵
        # （全部放进去会形成"哑变量之和 = 1"，和截距完全共线，矩阵直接奇异）
        for value in kept[:-1]:
            feature_names.append("%s=%s" % (name, value))

    # ---- 组装矩阵 ----
    rows, ys, meta = [], [], []
    for r, y in usable:
        row = []
        for name in NUMERIC_FEATURES:
            v = NUMERIC_FEATURES[name](r)
            row.append(medians[name] if v is None else v)
        for name, kept in cat_values.items():
            cur = CATEGORICAL_FEATURES[name](r)
            for value in kept:
                # 基准类（最后一个取值）不进矩阵，避免完全共线
                if value == kept[-1]:
                    continue
                row.append(1.0 if cur == value else 0.0)
        rows.append(row)
        ys.append(y)
        meta.append({
            "collectedAt": r.get("collectedAt") or "",
            "tag": r.get("tag") or "",
            "ship": r.get("shipDisplay") or r.get("shipInternal") or "",
            "mode": r.get("mode") or "",
            "map": r.get("map") or "",
            "won": "" if r.get("won") is None else ("1" if r.get("won") else "0"),
        })

    # 独热列数量要与 feature_names 对齐检查
    expected = sum(len(kept) - 1 for kept in cat_values.values() if len(kept) >= 2)
    expected += len(NUMERIC_FEATURES)
    if rows and len(rows[0]) != expected:
        warnings.append("内部警告：特征列数 %d 与列名数 %d 不一致" % (len(rows[0]), expected))

    return rows, feature_names, ys, meta, warnings


def standardize(rows):
    """按列 z-score；常数列返回 std=0（后续不缩放）。"""
    n = len(rows)
    p = len(rows[0]) if n else 0
    means, stds = [], []
    for j in range(p):
        col = [rows[i][j] for i in range(n)]
        mu = sum(col) / n
        var = sum((v - mu) ** 2 for v in col) / n
        sd = math.sqrt(var)
        means.append(mu)
        stds.append(sd if sd > 1e-12 else 0.0)
    out = []
    for row in rows:
        out.append([(row[j] - means[j]) / stds[j] if stds[j] > 0 else 0.0 for j in range(p)])
    return out, means, stds


def write_csv(path, rows, feature_names, y, meta, target, warnings):
    """导出特征矩阵（拟合用的就是这份数据，方便用 Excel/别的脚本复核）。"""
    directory = os.path.dirname(os.path.abspath(path))
    if directory and not os.path.isdir(directory):
        os.makedirs(directory)
    with io.open(path, "w", encoding="utf-8", newline="") as f:
        writer = csv.writer(f)
        writer.writerow(["collectedAt", "tag", "ship", "mode", "map", "won", target] + feature_names)
        for i, row in enumerate(rows):
            m = meta[i]
            writer.writerow([m["collectedAt"], m["tag"], m["ship"], m["mode"], m["map"],
                             m["won"], y[i]] + ["%g" % v for v in row])
    return path


# ==============================================================================
#  诊断：VIF / 分组交叉验证 / 时间切分
# ==============================================================================

def compute_vif(rows_std, feature_names, warnings):
    """
    VIF = 1/(1-R²_j)，R²_j 是把第 j 列对其余列回归得到的。

    常数列（全缺失被中位数填补后恒定、或某个特征所有样本都一样）无法回归，
    直接跳过——否则会输出一堆 ∞ 把真正的高共线性特征淹掉。
    """
    n = len(rows_std)
    p = len(rows_std[0]) if n else 0
    if p < 2 or n <= p + 1:
        warnings.append("样本/特征比不足，跳过 VIF 检查")
        return []

    const_idx = {j for j in range(p) if all(abs(row[j]) < 1e-12 for row in rows_std)}

    out = []
    for j in range(p):
        if j in const_idx:
            continue
        others = [[row[c] for c in range(p) if c != j] for row in rows_std]
        target = [row[j] for row in rows_std]
        inter, coefs = fit_linear(others, target, ridge=0.0)
        if coefs is None:
            out.append((feature_names[j], float("inf")))
            continue
        preds = [predict(inter, coefs, r) for r in others]
        r2 = r_squared(target, preds)
        if not math.isfinite(r2):
            out.append((feature_names[j], float("inf")))
        elif r2 >= 1.0 - 1e-9:
            out.append((feature_names[j], float("inf")))
        else:
            out.append((feature_names[j], 1.0 / max(1e-9, 1.0 - r2)))
    return out


def group_kfold_r2(rows, y, meta, ridge, k=5):
    """按舰船分组 K 折：同一艘船不会同时出现在训练集和测试集。"""
    groups = OrderedDict()
    for i, m in enumerate(meta):
        ship = m.get("ship") or "(unknown)"
        groups.setdefault(ship, []).append(i)

    ship_names = list(groups.keys())
    if len(ship_names) < 3:
        return None, 0, "舰船种类不足 3 种，无法做 GroupKFold"

    k = min(k, len(ship_names))
    fold_of_ship = {name: idx % k for idx, name in enumerate(ship_names)}

    scores = []
    for fold in range(k):
        test_idx = [i for i, m in enumerate(meta)
                    if fold_of_ship.get(m.get("ship") or "(unknown)") == fold]
        train_idx = [i for i in range(len(rows)) if i not in set(test_idx)]
        if not test_idx or len(train_idx) <= len(rows[0]):
            continue

        train_rows = [rows[i] for i in train_idx]
        train_y = [y[i] for i in train_idx]
        std_rows, means, stds = standardize(train_rows)
        inter, coefs = fit_linear(std_rows, train_y, ridge=ridge)
        if coefs is None:
            continue

        preds = []
        truth = []
        for i in test_idx:
            row_std = [(rows[i][j] - means[j]) / stds[j] if stds[j] > 0 else 0.0
                       for j in range(len(rows[i]))]
            preds.append(predict(inter, coefs, row_std))
            truth.append(y[i])
        r2 = r_squared(truth, preds)
        if math.isfinite(r2):
            scores.append(r2)

    if not scores:
        return None, 0, "分组交叉验证没有产生有效折"
    mean = sum(scores) / len(scores)
    if len(scores) > 1:
        var = sum((s - mean) ** 2 for s in scores) / (len(scores) - 1)
        sd = math.sqrt(var)
    else:
        sd = 0.0
    return mean, sd, "%d 折（按舰船分组）" % len(scores)


def time_split_r2(rows, y, ridge, ratio=0.7):
    """按采集顺序切分（前 ratio 训练、后面测试），模拟"用过去预测未来"。"""
    n = len(rows)
    cut = int(n * ratio)
    if cut < len(rows[0]) + 2 or n - cut < 5:
        return None, "样本太少，无法做时间切分"

    train_rows, train_y = rows[:cut], y[:cut]
    test_rows, test_y = rows[cut:], y[cut:]
    std_rows, means, stds = standardize(train_rows)
    inter, coefs = fit_linear(std_rows, train_y, ridge=ridge)
    if coefs is None:
        return None, "时间切分训练失败（矩阵奇异）"

    preds = []
    for row in test_rows:
        row_std = [(row[j] - means[j]) / stds[j] if stds[j] > 0 else 0.0
                   for j in range(len(row))]
        preds.append(predict(inter, coefs, row_std))
    return r_squared(test_y, preds), "前 %d 局训练 / 后 %d 局测试" % (cut, n - cut)


# ==============================================================================
#  诊断 / 数据质量报告（2026-11-14 新增）
#
#  这段是"为什么拟合不出来"的答案所在：用户看这一屏就知道
#  还差多少局、缺哪个字段、哪一局的数据可疑。
#  所有函数都保证：空输入不崩、单条脏数据不影响整体。
# ==============================================================================

# 关键字段：缺了会导致"拟合不出可信公式"的那一批，按重要度排序。
CRITICAL_FIELDS = [
    ("credits", "目标 y：净银币"),
    ("exp", "目标 y：经验"),
    ("myDamage", "我方伤害"),
    ("potentialDamage", "潜在伤害（agro_art + agro_air）"),
    ("agroArt", "火炮仇恨 agro_art"),
    ("agroAir", "航空仇恨 agro_air"),
    ("dmgMain", "主炮伤害 damage_main"),
    ("receivedDamage", "承受伤害 received_damage_sum"),
    ("kills", "击沉 ships_killed"),
    ("firstSpots", "首亮 first_ships_spotted"),
    ("ribbonTotal", "绶带总数"),
    ("shipTier", "舰船等级"),
    ("durationSec", "对局时长"),
]


def _pct(part, whole):
    return 0.0 if whole <= 0 else 100.0 * part / whole


def _is_present(rec, key):
    """字段是否"有值"（None / 空串都算缺）。"""
    v = rec.get(key)
    return v is not None and v != ""


def data_quality_report(records, target):
    """
    数据质量报告：多少局有完整结算、多少局缺关键字段、字段缺失率排行。

    这个报告在 0 样本时也能跑 —— 它会明确告诉你"一条记录都没有"，
    以及"如果你要拟合 credits，需要先解决什么"。
    """
    print("")
    print("-" * 78)
    print("数据质量报告")
    print("-" * 78)

    n = len(records)
    if n == 0:
        print("  ⚠ 没有任何记录（records.jsonl 是空的或不存在）。")
        print("    先打一局游戏，让采集器落一条记录；或检查 --input 指向的路径。")
        print("")
        print("  要能拟合 %s，需要满足：目标 y = %s 有值。" % (target, TARGET_FIELD[target]))
        return

    # ---- 1) 结算覆盖率 ----
    stats_ok = sum(1 for r in records if r.get("statsCaptured") is True)
    results_ok = sum(1 for r in records if r.get("resultsCaptured") is True)
    print("  记录总数：%d 局" % n)
    print("  · 捕获到结算 stats：%d 局（%.1f%%）" % (stats_ok, _pct(stats_ok, n)))
    print("  · 捕获到 results_<tag>.json：%d 局（%.1f%%）" % (results_ok, _pct(results_ok, n)))

    # ---- 2) y 覆盖率（能不能拟合的唯一硬指标）----
    target_key = TARGET_FIELD[target]
    y_ok = sum(1 for r in records if as_num(r.get(target_key)) is not None)
    other = "exp" if target_key == "credits" else "credits"
    other_ok = sum(1 for r in records if as_num(r.get(other)) is not None)
    print("")
    print("  目标 y（%s）可用的局数：%d / %d（%.1f%%）" % (target_key, y_ok, n, _pct(y_ok, n)))
    print("  另一个 y（%s）可用的局数：%d / %d" % (other, other_ok, n))
    if y_ok == 0:
        print("  ⚠ 没有任何一局有 %s → 无法拟合，只能做诊断。" % target_key)
        print("    这就是「公式拟合不出来」的直接原因：没有 y。")
        print("    已实测：本版本 onBattleStatsReceived 的结算 dict 里**没有**")
        print("    credits/exp/xp/silver/base_exp 任何一个键；onReceiveBattleResults 事件")
        print("    在本版本「not present」→ results_<tag>.json 永远不会出现。")
        print("    → 要拿到真值，只能另找来源（战斗结算界面 UI 文本/官方 API），")
        print("      或者接受「只推算不拟合」（见 docs/收益计算_打通记录_20261114.md）。")

    # ---- 3) 关键字段缺失率排行 ----
    print("")
    print("  关键字段缺失率排行（按缺失率降序）：")
    print("    %-22s %-34s %s" % ("字段", "含义", "缺失"))
    rows = []
    for key, desc in CRITICAL_FIELDS:
        miss = sum(1 for r in records if not _is_present(r, key))
        rows.append((key, desc, miss, n - miss))
    rows.sort(key=lambda x: (-x[2], x[0]))
    for key, desc, miss, ok in rows:
        bar = "" if miss == 0 else ("  ← 缺 %d 局" % miss)
        print("    %-22s %-34s %5.1f%%（%d/%d 缺）%s"
              % (key, desc, _pct(miss, n), miss, n, bar))

    # ---- 4) agro 专项：潜在伤害口径校验 ----
    print("")
    print("  agro 专项（潜在伤害 = agro_art + agro_air）：")
    both = 0
    verified = 0
    mismatch = []
    no_pot = []
    for r in records:
        art = as_num(r.get("agroArt"))
        air = as_num(r.get("agroAir"))
        pot = as_num(r.get("potentialDamage"))
        if art is None and air is None:
            continue
        both += 1
        expect = (art or 0.0) + (air or 0.0)
        # 容差用相对值：agro 是几十万量级的浮点数，舍入误差允许 0.5%；
        # 只追固定 0.5 会把 114880 vs 114879 这种正常舍入误报成口径错误。
        tol = max(0.5, abs(expect) * 0.005)
        if pot is None:
            no_pot.append(r.get("tag") or "?")
        elif abs(pot - expect) > tol:
            mismatch.append((r.get("tag") or "?", pot, expect))
        else:
            verified += 1
    print("    · agro_art/agro_air 至少一个非空：%d / %d 局" % (both, n))
    if both == 0:
        print("    · ⚠ 一条都没有 → 结算根本没解析到（检查 stats 文件名 / repr 形态）")
    else:
        if verified:
            print("    · ✓ %d 局校验通过：potentialDamage == agro_art + agro_air" % verified)
        if mismatch:
            print("    · ⚠ %d 局 potentialDamage ≠ agro_art + agro_air：" % len(mismatch))
            for tag, got, expect in mismatch[:5]:
                print("        tag %-12s potentialDamage=%.0f，但 agro 之和=%.0f" % (tag, got, expect))
        if no_pot:
            print("    · ⚠ %d 局有 agro 分项但 potentialDamage 为空（采集端没做加法？）：%s"
                  % (len(no_pot), ", ".join(str(t) for t in no_pot[:5])))

    # ---- 5) 缺字段原因（采集端写在 missing 里）----
    reasons = Counter()
    for r in records:
        m = r.get("missing")
        if isinstance(m, dict):
            for k in m:
                reasons[k] += 1
    if reasons:
        print("")
        print("  采集端记录的缺失原因 TOP 10（key → 多少局用到这条说明）：")
        for k, c in reasons.most_common(10):
            print("    %-24s %d 局" % (k, c))


def feature_statistics(records):
    """每个数值特征的非空数 / 中位数 / 分位数（缺失率之外还想看分布）。"""
    print("")
    print("-" * 78)
    print("特征统计（非空数 / 缺失率 / 分位数）")
    print("-" * 78)
    if not records:
        print("  （无记录）")
        return

    n = len(records)
    print("  %-22s %6s %8s %12s %12s %12s"
          % ("特征", "非空", "缺失率", "P25", "中位数", "P75"))
    for name, extractor in NUMERIC_FEATURES.items():
        vals = [extractor(r) for r in records]
        good = sorted(v for v in vals if v is not None)
        if not good:
            print("  %-22s %6d %7.1f%%  %s" % (name, 0, 100.0, "（全缺，拟合时会被中位数填成常数）"))
            continue
        p25 = quantile(good, 0.25)
        p50 = quantile(good, 0.50)
        p75 = quantile(good, 0.75)
        print("  %-22s %6d %7.1f%% %12.4g %12.4g %12.4g"
              % (name, len(good), _pct(n - len(good), n), p25, p50, p75))


def quantile(sorted_vals, q):
    """线性插值分位数（sorted_vals 已排序且非空）。"""
    if not sorted_vals:
        return float("nan")
    if len(sorted_vals) == 1:
        return sorted_vals[0]
    pos = (len(sorted_vals) - 1) * q
    lo = int(math.floor(pos))
    hi = int(math.ceil(pos))
    if lo == hi:
        return sorted_vals[lo]
    return sorted_vals[lo] * (hi - pos) + sorted_vals[hi] * (pos - lo)


def _pearson(xs, ys):
    """皮尔逊相关系数；样本 < 3 或某列方差为 0 时返回 None。"""
    pairs = [(x, y) for x, y in zip(xs, ys) if x is not None and y is not None]
    if len(pairs) < 3:
        return None
    mx = sum(p[0] for p in pairs) / len(pairs)
    my = sum(p[1] for p in pairs) / len(pairs)
    sxx = sum((p[0] - mx) ** 2 for p in pairs)
    syy = sum((p[1] - my) ** 2 for p in pairs)
    if sxx <= 1e-12 or syy <= 1e-12:
        return None
    sxy = sum((p[0] - mx) * (p[1] - my) for p in pairs)
    return sxy / math.sqrt(sxx * syy)


def correlation_matrix(records, target):
    """
    相关性矩阵：特征两两相关（只打印 |r| >= 0.5 的强相关对）+ 每个特征与 y 的相关。

    没有 y 的时候照样能算"特征之间"的相关 —— 这已经能暴露"两个特征其实是同一个量"
    （比如 myDamage 与 dmgMain+dmgTorpedo 高度相关），提示该删哪个。
    """
    print("")
    print("-" * 78)
    print("相关性分析")
    print("-" * 78)
    n = len(records)
    if n < 3:
        print("  （记录少于 3 局，相关系数没有意义）")
        return

    target_key = TARGET_FIELD[target]
    y = [as_num(r.get(target_key)) for r in records]
    has_y = sum(1 for v in y if v is not None)

    # ---- 与 y 的相关 ----
    if has_y >= 3:
        print("  与 %s 的相关（|r| 降序，只用有 y 的 %d 局）：" % (target_key, has_y))
        corrs = []
        for name, ex in NUMERIC_FEATURES.items():
            xs = [ex(r) for r in records]
            r_ = _pearson(xs, y)
            if r_ is not None:
                corrs.append((name, r_))
        corrs.sort(key=lambda kv: abs(kv[1]), reverse=True)
        if corrs:
            for name, r_ in corrs[:15]:
                print("    %-22s %+0.3f" % (name, r_))
        else:
            print("    （没有可算的列：要么全是常数，要么与 y 重叠样本 < 3）")
    else:
        print("  与 y 的相关：不可用（有 y 的局数 %d < 3）" % has_y)

    # ---- 特征两两强相关 ----
    print("")
    print("  特征之间 |r| >= 0.8 的高度相关对（这类特征一起进模型会让系数乱跳，建议只留一个）：")
    names = list(NUMERIC_FEATURES.keys())
    cols = {name: [NUMERIC_FEATURES[name](r) for r in records] for name in names}
    strong = []
    for i in range(len(names)):
        for j in range(i + 1, len(names)):
            a, b = names[i], names[j]
            r_ = _pearson(cols[a], cols[b])
            if r_ is not None and abs(r_) >= 0.8:
                strong.append((a, b, r_))
    if strong:
        strong.sort(key=lambda t: abs(t[2]), reverse=True)
        for a, b, r_ in strong[:20]:
            print("    %-20s ↔ %-20s %+0.3f" % (a, b, r_))
    else:
        print("    （没有达到 0.8 的对）")


def detect_outliers(records, target):
    """
    离群检测：用 y 的修正 z 分数（median + MAD）挑出可疑局。

    为什么用 MAD 而不是标准差：收益数据里偶尔有一局挂了高级账号 +
    全套信号旗 + 首胜 5 倍，银币直接是平时的十几倍；标准差会被这几局带跑，
    MAD 不受影响。|修正 z| > 3.5 视为离群（与 Iglewicz-Hoaglin 的常用阈值一致）。
    """
    print("")
    print("-" * 78)
    print("离群检测（%s，MAD 修正 z 分数）" % TARGET_FIELD[target])
    print("-" * 78)

    target_key = TARGET_FIELD[target]
    pts = [(r, as_num(r.get(target_key))) for r in records]
    pts = [(r, v) for r, v in pts if v is not None]
    if len(pts) < 5:
        print("  （有 y 的局数 %d < 5，离群检测没有意义）" % len(pts))
        return

    vals = sorted(v for _, v in pts)
    med = median(vals)
    devs = sorted(abs(v - med) for v in vals)
    mad = median(devs)
    if mad <= 1e-12:
        print("  中位数 %.4g，MAD 为 0（一半以上的局 y 完全相同），无法做离群检测。" % med)
        return
    # 0.6745 是正态分布下 MAD 与 σ 的换算常数
    scale = 1.4826 * mad

    flagged = []
    for r, v in pts:
        z = 0.6745 * (v - med) / mad
        if abs(z) > 3.5:
            flagged.append((abs(z), z, r, v))
    flagged.sort(reverse=True)

    print("  中位数 %.4g｜MAD %.4g｜稳健尺度 σ≈%.4g｜样本 %d 局" % (med, mad, scale, len(pts)))
    if not flagged:
        print("  ✓ 没有 |修正 z| > 3.5 的离群局。")
        return
    print("  ⚠ 发现 %d 局离群（疑似首胜/活动加成/挂机/异常局）：" % len(flagged))
    print("    %-9s %-18s %-20s %12s" % ("修正z", "时间", "舰船", target_key))
    for absz, z, r, v in flagged[:10]:
        print("    %+8.2f %-18s %-20s %12.0f"
              % (z, (r.get("collectedAt") or "")[:16],
                 (r.get("shipDisplay") or r.get("shipInternal") or "")[:18], v))
    print("    建议：拟合前用 --exclude-outliers 剔除，或单独用它们检验「加成卡」的乘数。")


def run_diagnostics(records, target, mode_note):
    """
    跑完整诊断（数据质量 + 特征统计 + 相关 + 离群）。

    mode_note 说明为什么进诊断模式，直接印在标题下，避免用户以为是脚本坏了。
    """
    print("")
    print("=" * 78)
    print("诊断模式（不拟合，只看数据）")
    print("=" * 78)
    print("  " + mode_note)
    data_quality_report(records, target)
    feature_statistics(records)
    correlation_matrix(records, target)
    detect_outliers(records, target)

    # ---- 结论：还差多少 ----
    print("")
    print("-" * 78)
    print("结论：还差什么才能拟合")
    print("-" * 78)
    n = len(records)
    target_key = TARGET_FIELD[target]
    y_ok = sum(1 for r in records if as_num(r.get(target_key)) is not None)
    print("  · 当前 %d 局记录，其中 %d 局有 y（%s）。" % (n, y_ok, target_key))
    if y_ok == 0:
        print("  · y 一局都没有 → **先解决 y 的来源**，否则补多少局都没用。")
        print("    见 docs/收益计算_打通记录_20261114.md「还缺什么才能拟合」一节。")
    else:
        print("  · 按 50 局门槛，还差 %d 局。" % max(0, 50 - y_ok))
    pot_ok = sum(1 for r in records if as_num(r.get("potentialDamage")) is not None)
    print("  · 潜在伤害（agro_art+agro_air）已有 %d/%d 局 → %s"
          % (pot_ok, n, "✓ 已打通" if pot_ok > 0 else "✗ 还没解析到"))


# ==============================================================================
#  主流程
# ==============================================================================


def main(argv=None):
    parser = argparse.ArgumentParser(
        description="收益公式拟合脚手架：读 records.jsonl → 特征矩阵 CSV → 最小二乘/岭回归",
        formatter_class=argparse.RawDescriptionHelpFormatter,
        epilog="样本不足时默认切到「诊断模式」并返回 0；加 --no-diagnose 才会返回 2。",
    )
    parser.add_argument("--input", default=None,
                        help="records.jsonl 路径（默认 %%APPDATA%%\\WoWSBattleAssistant\\revenue\\records.jsonl）")
    parser.add_argument("--target", choices=["credits", "exp"], default="credits",
                        help="拟合目标：credits（银币）或 exp（经验）")
    parser.add_argument("--ridge", type=float, default=0.0,
                        help="岭回归 L2 系数（0 = 普通最小二乘；建议 0.1~10，配合标准化）")
    parser.add_argument("--csv", default=None,
                        help="特征矩阵输出路径（默认与输入同目录的 revenue_features_<target>.csv）")
    parser.add_argument("--min-samples", type=int, default=MIN_SAMPLES_DEFAULT,
                        help="最小样本数（默认 50；不足时切诊断模式，见 --no-diagnose）")
    parser.add_argument("--diagnose", action="store_true",
                        help="只跑诊断（数据质量/特征统计/相关/离群），不拟合；0 样本也能跑")
    parser.add_argument("--quality", action="store_true",
                        help="只输出数据质量报告（诊断的子集）")
    parser.add_argument("--no-diagnose", action="store_true",
                        help="样本不足时直接退出（退出码 2），不自动进诊断模式")
    parser.add_argument("--quiet", action="store_true", help="只打印结果，不打印提示")
    args = parser.parse_args(argv)

    path = args.input or default_input_path()
    if not os.path.isfile(path):
        print("找不到数据文件：%s" % path, file=sys.stderr)
        print("先打几局让采集器落盘，或用 --input 指定 records.jsonl。", file=sys.stderr)
        # 没文件也算"没崩"：仍然返回 1 表示"没法算"，但给出可操作建议
        return 1

    records, bad_lines = load_records(path)
    print("=" * 78)
    print("收益拟合：%s" % path)
    print("记录总数：%d（坏行 %d）｜目标：%s" % (len(records), bad_lines, args.target))

    # ---- 显式只要质量报告 ----
    if args.quality:
        data_quality_report(records, args.target)
        return 0

    # ---- 显式只要诊断 ----
    if args.diagnose:
        run_diagnostics(records, args.target, "（用户用 --diagnose 显式指定）")
        return 0

    rows, feature_names, y, meta, warnings = build_matrix(records, args.target,
                                                          verbose=not args.quiet)

    if not args.quiet:
        for w in warnings:
            print("  · %s" % w)

    # ---- 样本不足：不再直接退出，改跑诊断 ----
    if len(y) < args.min_samples:
        if args.no_diagnose:
            print("", file=sys.stderr)
            print("样本不足，需 %d+（当前可用于拟合 %d 局）。" % (args.min_samples, len(y)),
                  file=sys.stderr)
            print("说明：没有 %s 的局会被丢弃——它们没拿到真值结算。"
                  % TARGET_FIELD[args.target], file=sys.stderr)
            return 2

        print("", file=sys.stderr)
        print("样本不足：需 %d+，当前可用于拟合 %d 局。"
              % (args.min_samples, len(y)), file=sys.stderr)
        print("→ 自动切换诊断模式（看数据缺什么，而不是直接失败）。", file=sys.stderr)
        run_diagnostics(records, args.target,
                        "原因：%s 的可用样本 %d 局 < 门槛 %d 局"
                        % (TARGET_FIELD[args.target], len(y), args.min_samples))
        return 0

    if not feature_names:
        print("没有可用的特征列，无法拟合。下面给出诊断：", file=sys.stderr)
        run_diagnostics(records, args.target, "原因：特征列为空")
        return 0

    # ---- 导出特征矩阵 ----
    csv_path = args.csv
    if not csv_path:
        csv_path = os.path.join(os.path.dirname(os.path.abspath(path)),
                                "revenue_features_%s.csv" % args.target)
    write_csv(csv_path, rows, feature_names, y, meta, args.target, warnings)
    print("特征矩阵：%s（%d 行 × %d 列）" % (csv_path, len(rows), len(feature_names)))

    # ---- 标准化后拟合 ----
    std_rows, means, stds = standardize(rows)
    inter, coefs = fit_linear(std_rows, y, ridge=args.ridge)
    if coefs is None:
        print("拟合失败：设计矩阵奇异（特征之间完全共线？）。", file=sys.stderr)
        return 1

    preds = [predict(inter, coefs, row) for row in std_rows]
    r2 = r_squared(y, preds)
    n, p = len(rows), len(feature_names)
    adj_r2 = None
    if n > p + 1:
        adj_r2 = 1.0 - (1.0 - r2) * (n - 1) / (n - p - 1)

    print("")
    print("-" * 78)
    print("模型：%s" % ("岭回归 alpha=%g" % args.ridge if args.ridge > 0 else "普通最小二乘（OLS）"))
    print("训练集 R²：%.4f%s" % (r2, "" if adj_r2 is None else "｜调整 R²：%.4f" % adj_r2))

    # ---- 时间切分 ----
    t_r2, t_note = time_split_r2(rows, y, args.ridge)
    if t_r2 is not None:
        print("时间切分 R²：%.4f（%s）" % (t_r2, t_note))
    else:
        print("时间切分 R²：不可用（%s）" % t_note)

    # ---- 分组交叉验证 ----
    g_r2, g_sd, g_note = group_kfold_r2(rows, y, meta, args.ridge)
    if g_r2 is not None:
        print("按舰船分组交叉验证 R²：%.4f ± %.4f（%s）" % (g_r2, g_sd, g_note))
        if g_r2 < 0.2:
            print("  ！分组 R² 很低：说明这些特征对「没见过的新船」几乎没有预测力，")
            print("    先别把系数当公式用；优先补充样本或删掉共线特征。")
    else:
        print("按舰船分组交叉验证：不可用（%s）" % g_note)

    # ---- 系数（还原到"每 +1 单位"的尺度）----
    print("")
    print("系数（对 %s 的影响，已还原到原始单位）:" % args.target)
    raw_coefs = []
    const_names = []
    # 截距也还原：y = c + Σ raw_j * x_j
    raw_inter = inter
    for j, name in enumerate(feature_names):
        if stds[j] == 0:
            # 常数列（这个特征在全部样本里都一样）对 y 没有解释力，列出来只会误导
            const_names.append(name)
            continue
        raw = coefs[j] / stds[j]
        raw_coefs.append((name, raw))
        raw_inter -= raw * means[j]

    raw_coefs.sort(key=lambda kv: abs(kv[1]), reverse=True)
    for name, raw in raw_coefs:
        flag = ""
        if name == "myDamage" and raw <= 0:
            flag = "  ！伤害系数应为正"
        if name == "spendings" and raw > 0:
            flag = "  ！扣费系数应为负"
        print("  %-26s %+12.4f%s" % (name, raw, flag))
    print("  %-26s %+12.4f" % ("(截距)", raw_inter))
    if const_names:
        print("  未列出 %d 个常数列（该特征所有样本取值相同，无解释力）：%s"
              % (len(const_names), ", ".join(const_names)))

    # ---- VIF ----
    vif = compute_vif(std_rows, feature_names, warnings)
    high = [(name, v) for name, v in vif if not math.isfinite(v) or v > 10.0]
    print("")
    if high:
        print("VIF > 10（共线性风险，系数会不稳，建议删特征）:")
        for name, v in sorted(high, key=lambda kv: (math.isinf(kv[1]), kv[1]), reverse=True):
            print("  %-26s %s" % (name, "∞" if not math.isfinite(v) else "%.2f" % v))
    else:
        print("VIF：全部 <= 10（无明显共线性）。")

    # ---- 结论提示 ----
    print("")
    print("-" * 78)
    if r2 > 0.9 and (g_r2 is None or g_r2 < 0.5):
        print("结论：训练集 R² 很高但分组 R² 低 → 过拟合。别用这组系数，先补样本/减特征。")
    elif g_r2 is not None and g_r2 >= 0.5:
        print("结论：分组 R² >= 0.5，这套特征有一定泛化能力；可把系数写进")
        print("      EconomyCoefficients（Services/EconomyTracker.cs）做初始估算，再用新数据滚动校验。")
    else:
        print("结论：样本仍偏少或特征不足，先把拟合结果当「参考方向」，不要直接上线。")
    print("提醒：收益公式会随版本/活动变；建议每月重跑一次，并保留时间切分 R² 做对比。")
    return 0


if __name__ == "__main__":
    sys.exit(main())
