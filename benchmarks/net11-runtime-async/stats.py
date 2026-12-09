#!/usr/bin/env python3
"""Exact small-sample statistics for the .NET 11 runtime-async analysis (review backlog B1). Standard library only.

Paired effects (n = 7 rounds, or fewer after dropping disturbed runs):
  sign_exact                  two-sided exact sign test over the non-zero effects
  wilcoxon_signed_rank_exact  (T+, two-sided p) by enumerating all 2^n sign patterns, n <= 12, zeros dropped,
                              ties get average ranks
  hodges_lehmann              median of the Walsh averages
  walsh_ci                    [W(C), W(N+1-C)] with C-1 the largest w where P(T+ <= w) <= alpha/2; returns the
                              achieved level 1 - 2 P(T+ <= C-1) (n = 7: 3rd from each end, 95.3%)
  order_stat_ci               [x(k), x(n+1-k)] for the median, largest k with level >= 1 - alpha, achieved level
                              (n = 7: [min, max], 98.4%)
Two groups and models:
  ranksum_exact               two-sided exact Wilcoxon rank-sum p (average ranks for ties)
  ols_contrasts               least squares of y on arm (+ block terms, + covariates) with pooled-SD t intervals
  runs_test                   Wald-Wolfowitz runs test, exact one-sided p of as few runs as observed (clustering)
  mad_sd, lag1_autocorrelation, t_quantile

A percentile bootstrap of the median at n = 7 covers 87.5%, not 95% (review N2); nothing here resamples.
"""
import math, statistics
from itertools import combinations

MIN_LEVEL = 0.90  # below this achieved level an interval is printed as "n too small"


def _nonzero(xs): return [x for x in xs if x != 0]


def sign_exact(effects):
    """Two-sided exact sign test over the non-zero effects (1.0 when none)."""
    xs = _nonzero(effects)
    n, k = len(xs), sum(1 for x in xs if x > 0)
    if not n: return 1.0
    tail = sum(math.comb(n, i) for i in range(0, min(k, n - k) + 1)) / 2 ** n
    return min(1.0, 2 * tail)


def _avg_ranks(values):
    """Average ranks (1-based) of values, ties sharing the mean rank."""
    order = sorted(range(len(values)), key=lambda i: values[i])
    ranks = [0.0] * len(values)
    i = 0
    while i < len(order):
        j = i
        while j + 1 < len(order) and values[order[j + 1]] == values[order[i]]: j += 1
        for m in range(i, j + 1): ranks[order[m]] = (i + j) / 2 + 1
        i = j + 1
    return ranks


def wilcoxon_signed_rank_exact(effects):
    """(T+, two-sided exact p). Zeros are dropped; |effects| ties get average ranks. Enumerates 2^n patterns."""
    xs = _nonzero(effects)
    n = len(xs)
    if n > 12: raise ValueError(f"exact enumeration is limited to n <= 12 (got {n})")
    if not n: return 0.0, 1.0
    ranks = _avg_ranks([abs(x) for x in xs])
    t = sum(r for r, x in zip(ranks, xs) if x > 0)
    eps = 1e-9
    le = ge = 0
    for mask in range(2 ** n):
        s = sum(ranks[i] for i in range(n) if mask >> i & 1)
        le += s <= t + eps
        ge += s >= t - eps
    return t, min(1.0, 2 * min(le, ge) / 2 ** n)


def walsh_averages(xs):
    return sorted((xs[i] + xs[j]) / 2 for i in range(len(xs)) for j in range(i, len(xs)))


def hodges_lehmann(xs):
    return statistics.median(walsh_averages(xs)) if xs else None


def _signed_rank_cdf(n):
    """cum[w] = P(T+ <= w) for n untied ranks 1..n."""
    counts = [1] + [0] * (n * (n + 1) // 2)
    for r in range(1, n + 1):
        for s in range(len(counts) - 1, r - 1, -1): counts[s] += counts[s - r]
    total, cum, acc = 2 ** n, [], 0
    for c in counts:
        acc += c; cum.append(acc / total)
    return cum


def walsh_ci(xs, alpha=0.05):
    """(lo, hi, achieved level) of the Hodges-Lehmann interval. C >= 1, so a tiny n returns [min, max] Walsh."""
    n = len(xs)
    if n == 0: return None, None, 0.0
    cum = _signed_rank_cdf(n)
    w = -1
    while w + 1 < len(cum) and cum[w + 1] <= alpha / 2 + 1e-12: w += 1
    c = max(w + 1, 1)
    walsh = walsh_averages(xs)
    return walsh[c - 1], walsh[len(walsh) - c], 1 - 2 * cum[c - 1]


def _binom_cdf_half(n, k):
    return sum(math.comb(n, i) for i in range(0, k + 1)) / 2 ** n if k >= 0 else 0.0


def order_stat_ci(xs, alpha=0.05):
    """(lo, hi, achieved level): [x(k), x(n+1-k)] for the median, the narrowest with level >= 1 - alpha (k >= 1)."""
    s, n = sorted(xs), len(xs)
    if n == 0: return None, None, 0.0
    k = 1
    while k + 1 <= (n + 1) // 2 and 1 - 2 * _binom_cdf_half(n, k) >= 1 - alpha: k += 1
    return s[k - 1], s[n - k], 1 - 2 * _binom_cdf_half(n, k - 1)


def ranksum_exact(a, b):
    """Two-sided exact Wilcoxon rank-sum p for groups a and b (average ranks for ties)."""
    m, n = len(a), len(b)
    if not m or not n: return 1.0
    ranks = _avg_ranks(list(a) + list(b))
    doubled = [round(2 * r) for r in ranks]
    s = sum(doubled[:m])
    # dist[k][t]: ways to pick k of the pooled ranks with doubled sum t
    top = sum(sorted(doubled)[-m:])
    dist = [[0] * (top + 1) for _ in range(m + 1)]
    dist[0][0] = 1
    for r in doubled:
        for k in range(m, 0, -1):
            row, prev = dist[k], dist[k - 1]
            for t in range(top, r - 1, -1):
                if prev[t - r]: row[t] += prev[t - r]
    total = math.comb(m + n, m)
    le = sum(dist[m][:s + 1])
    ge = sum(dist[m][s:])
    return min(1.0, 2 * min(le, ge) / total)


# ---------- Student t ----------
def _betacf(a, b, x):
    qab, qap, qam = a + b, a + 1, a - 1
    c, d = 1.0, 1 - qab * x / qap
    d = 1 / (d if abs(d) > 1e-300 else 1e-300)
    h = d
    for m in range(1, 300):
        m2 = 2 * m
        aa = m * (b - m) * x / ((qam + m2) * (a + m2))
        d = 1 + aa * d; d = 1 / (d if abs(d) > 1e-300 else 1e-300)
        c = 1 + aa / c if abs(1 + aa / c) > 1e-300 else 1e-300
        h *= d * c
        aa = -(a + m) * (qab + m) * x / ((a + m2) * (qap + m2))
        d = 1 + aa * d; d = 1 / (d if abs(d) > 1e-300 else 1e-300)
        c = 1 + aa / c if abs(1 + aa / c) > 1e-300 else 1e-300
        delta = d * c
        h *= delta
        if abs(delta - 1) < 1e-14: break
    return h


def _betai(a, b, x):
    if x <= 0: return 0.0
    if x >= 1: return 1.0
    lbt = math.lgamma(a + b) - math.lgamma(a) - math.lgamma(b) + a * math.log(x) + b * math.log(1 - x)
    if x < (a + 1) / (a + b + 2): return math.exp(lbt) * _betacf(a, b, x) / a
    return 1 - math.exp(lbt) * _betacf(b, a, 1 - x) / b


def t_cdf(t, df):
    p = 0.5 * _betai(df / 2, 0.5, df / (df + t * t))
    return 1 - p if t > 0 else p


def t_quantile(q, df):
    lo, hi = -1e3, 1e3
    for _ in range(200):
        mid = (lo + hi) / 2
        if t_cdf(mid, df) < q: lo = mid
        else: hi = mid
    return (lo + hi) / 2


# ---------- least squares ----------
def _solve_inverse(a):
    """Inverse of a small symmetric matrix by Gauss-Jordan with partial pivoting; None if singular."""
    n = len(a)
    m = [list(map(float, row)) + [1.0 if i == j else 0.0 for j in range(n)] for i, row in enumerate(a)]
    for col in range(n):
        piv = max(range(col, n), key=lambda r: abs(m[r][col]))
        if abs(m[piv][col]) < 1e-10 * max(1.0, max(abs(v) for row in a for v in row)): return None
        m[col], m[piv] = m[piv], m[col]
        p = m[col][col]
        m[col] = [v / p for v in m[col]]
        for r in range(n):
            if r != col and m[r][col]:
                f = m[r][col]
                m[r] = [v - f * w for v, w in zip(m[r], m[col])]
    return [row[n:] for row in m]


def ols_contrasts(rows, y, contrasts, block=None, covariates=(), level=0.95, arm_key="arm"):
    """Least squares of rows[y] on arm cell means (+ block dummies, + covariates), pooled-SD t intervals.

    rows: dicts with arm_key, y, and optionally block and covariate keys. contrasts: [(arm, against), ...].
    Returns {"contrasts": {(arm, against): {estimate, se, lo, hi, n, nAgainst} or None}, "residualSd", "df", "n",
    "slopes": {covariate: slope}, "residuals": [...] in row order}, or None when the design is singular or df < 1.
    """
    rows = [r for r in rows if r.get(y) is not None and all(r.get(c) is not None for c in covariates)]
    arms = sorted({r[arm_key] for r in rows})
    blocks = sorted({r[block] for r in rows}, key=str)[1:] if block else []
    cols = [("arm", a) for a in arms] + [("block", b) for b in blocks] + [("cov", c) for c in covariates]

    def xrow(r):
        out = []
        for kind, v in cols:
            if kind == "arm": out.append(1.0 if r[arm_key] == v else 0.0)
            elif kind == "block": out.append(1.0 if r[block] == v else 0.0)
            else: out.append(float(r[v]))
        return out

    X = [xrow(r) for r in rows]
    Y = [float(r[y]) for r in rows]
    p, n = len(cols), len(rows)
    df = n - p
    if p == 0 or df < 1: return None
    xtx = [[sum(X[k][i] * X[k][j] for k in range(n)) for j in range(p)] for i in range(p)]
    inv = _solve_inverse(xtx)
    if inv is None: return None
    xty = [sum(X[k][i] * Y[k] for k in range(n)) for i in range(p)]
    beta = [sum(inv[i][j] * xty[j] for j in range(p)) for i in range(p)]
    resid = [Y[k] - sum(X[k][i] * beta[i] for i in range(p)) for k in range(n)]
    s = math.sqrt(sum(e * e for e in resid) / df)
    tq = t_quantile(1 - (1 - level) / 2, df)
    out = {}
    for a, b in contrasts:
        if a not in arms or b not in arms:
            out[(a, b)] = None; continue
        c = [0.0] * p
        c[cols.index(("arm", a))] += 1; c[cols.index(("arm", b))] -= 1
        est = sum(ci * bi for ci, bi in zip(c, beta))
        var = sum(c[i] * inv[i][j] * c[j] for i in range(p) for j in range(p))
        se = s * math.sqrt(max(var, 0.0))
        out[(a, b)] = {"estimate": est, "se": se, "lo": est - tq * se, "hi": est + tq * se,
                       "n": sum(1 for r in rows if r[arm_key] == a), "nAgainst": sum(1 for r in rows if r[arm_key] == b)}
    slopes = {c: beta[cols.index(("cov", c))] for c in covariates}
    return {"contrasts": out, "residualSd": s, "df": df, "n": n, "slopes": slopes, "residuals": resid}


# ---------- sequences ----------
def runs_test(flags):
    """Wald-Wolfowitz runs test on a boolean sequence: {"runs", "expected", "n1", "n2", "p"}; p = exact P(R <= r),
    small when the True values cluster."""
    flags = [bool(f) for f in flags]
    n1, n2 = sum(flags), len(flags) - sum(flags)
    r = 1 + sum(1 for a, b in zip(flags, flags[1:]) if a != b) if flags else 0
    if not n1 or not n2: return {"runs": r, "expected": None, "n1": n1, "n2": n2, "p": 1.0}
    total = math.comb(n1 + n2, n1)

    def prob(k):
        if k % 2 == 0:
            h = k // 2
            return 2 * math.comb(n1 - 1, h - 1) * math.comb(n2 - 1, h - 1) / total
        h = (k - 1) // 2
        return (math.comb(n1 - 1, h) * math.comb(n2 - 1, h - 1) + math.comb(n1 - 1, h - 1) * math.comb(n2 - 1, h)) / total

    p = sum(prob(k) for k in range(2, r + 1))
    return {"runs": r, "expected": 1 + 2 * n1 * n2 / (n1 + n2), "n1": n1, "n2": n2, "p": min(1.0, p)}


def mad_sd(xs):
    """1.4826 x median absolute deviation from the median (a robust SD)."""
    m = statistics.median(xs)
    return 1.4826 * statistics.median(abs(x - m) for x in xs)


def lag1_autocorrelation(xs):
    if len(xs) < 3: return None
    m = statistics.fmean(xs)
    den = sum((x - m) ** 2 for x in xs)
    return sum((a - m) * (b - m) for a, b in zip(xs, xs[1:])) / den if den else None


# ---------- one-line summary of paired effects ----------
def paired_summary(effects, alpha=0.05):
    """Dict with n, HL, exact Walsh interval and level, signed-rank p, sign p, min, max, positives, negatives."""
    n = len(effects)
    if not n: return {"n": 0}
    lo, hi, level = walsh_ci(effects, alpha)
    nz = _nonzero(effects)
    return {"n": n, "hl": hodges_lehmann(effects), "lo": lo, "hi": hi, "level": level,
            "p": wilcoxon_signed_rank_exact(effects)[1] if len(nz) <= 12 else None, "signP": sign_exact(effects),
            "min": min(effects), "max": max(effects), "pos": sum(1 for e in effects if e > 0),
            "neg": sum(1 for e in effects if e < 0)}


def format_paired(effects, digits=1):
    """'HL | [lo, hi] level | p | pos+/neg- | min..max | n' for a markdown table (5 cells after HL)."""
    s = paired_summary(effects)
    if not s["n"]: return "- | - | - | - | - | 0"
    f = f"{{:+.{digits}f}}"
    ci = (f"[{f.format(s['lo'])}, {f.format(s['hi'])}] {s['level']:.1%}" if s["level"] >= MIN_LEVEL
          else f"n too small ({s['level']:.1%})")
    p = f"{s['p']:.3f}" if s["p"] is not None else "-"
    return (f"{f.format(s['hl'])} | {ci} | {p} | {s['pos']}+/{s['neg']}- | "
            f"{f.format(s['min'])}..{f.format(s['max'])} | {s['n']}")
