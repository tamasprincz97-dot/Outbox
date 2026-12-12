#!/usr/bin/env python3
"""Second-pass reanalysis of a .NET 11 runtime-async session (the numbers behind
docs/performance/net11-runtime-async-analysis-2026-12-09.md and the review of 2026-12-09). Read only; prints markdown.

  python3 -B reanalyze.py <session-dir> [--clean s2c|screen|p99|wal|none] [--only 1,2,2b,...]

--clean picks the lane B disturbance rule for sections 2, 2b and 3 (rounds and A/A alike): s2c (default; review
B2/H1/N3: scheduledToProducerCommitMs.p99 > 20 ms or droppedBeforeCommit > 0), screen (failed the sustainable
screen), p99 (p99 > 25 ms; refused for the p99 metric itself, since it would filter a latency metric on itself), wal
(msPerWalSync > 1.0 ms), none.

Sections:
  1   lane B screen failures, WAL sync, the rules side by side, the disturbance episodes, the runs test and
      P(disturbed | previous run disturbed)
  2   paired effects for C1-C5 (lane B: all pairs and undisturbed pairs, with n and the dropped run ids): Hodges-Lehmann
      estimate, exact Walsh interval with its achieved level ("n too small" below 90%), exact signed-rank p, signs,
      min..max (stats.py; the old percentile bootstrap was an 87.5% interval at n = 7)
  2b  arm-effects model for lane B (value ~ arm, and + round), C1-C5, ra-all - ra-keep-pubra and n11 - n10, with t
      intervals, residual SD and df, the exact rank-sum p, covariate adjustment by commits per message (all-run and
      undisturbed slopes) and by msPerWalSync, and the residual lag-1 autocorrelation in sequence order
  3   undisturbed lane B medians per arm
  4   lane A CPU .NET 10 vs .NET 11 per round
  4b  lane A batch-1 rows (allocation, round trip, CPU per single dispatch), CPU under three per-run statistics,
      per-sample bursts and the run's seconds, ~1 MiB outlier samples
  4c  lane C launch-to-launch table over the identical-code pairs, beside the ra-keep - n11 deltas (F8)
  5   step-down events from matrix.log
"""
import argparse, itertools, json, re, statistics, sys, traceback
from pathlib import Path

sys.dont_write_bytecode = True
sys.path.insert(0, str(Path(__file__).resolve().parent))
import stats  # noqa: E402
from analyze import (ARMS, BINARY, COMPARISONS, METRICS, RULES, TRANSPORTS, ROUNDS, b_runs, disturbed, load, local_path,  # noqa: E402
                     run_id, scope_error, value)

REFERENCE = "n10-shared"
REFERENCE_ARMS = (REFERENCE, "n10-shared#2")
med = statistics.median
CLEAN = "s2c"
EXTRA = [("ra-all - ra-keep-pubra", "ra-all", "ra-keep-pubra"), ("n11-bcl - n10-bcl", "n11-bcl", "n10-bcl"),
         ("n11-shared - n10-shared", "n11-shared", "n10-shared")]
SAME_RUNTIME = {"C1", "C3", "C4", "C5", "ra-all - ra-keep-pubra"}  # commits per message is a covariate only here
LANE_A_ROW = {"amqp10": "RabbitMQ.AMQP.Client-confirmed-raw-p16", "dekaf": "Dekaf-confirmed-raw-p16",
              "nats": "NATS.JetStream-confirmed-raw-p16"}
BURST, OUTLIER_B = 1.2, 200.0


def stalled(s): return disturbed(s, CLEAN)


def na(reason): return f"not applicable: {reason}"


def num(v, spec, dash="-"):
    """v formatted with spec, or the dash when v is None."""
    return dash if v is None else format(v, spec)


def present(xs): return [x for x in xs if x is not None]


def fmt(effects, digits=1): return stats.format_paired(effects, digits)


HEAD = "HL | exact interval (level) | signed-rank p | signs | min..max | n"


# ---------- 1. disturbances ----------
def episodes(runs, rule):
    """Maximal stretches of consecutive disturbed lane B runs (adjacent sequence numbers) per transport."""
    out = []
    for t in TRANSPORTS:
        cur = []
        for r in sorted((r for r in runs if r["transport"] == t), key=lambda r: r["seq"]):
            if disturbed(r, rule):
                if cur and r["seq"] != cur[-1]["seq"] + 1:
                    out.append({"transport": t, "runs": cur}); cur = []
                cur.append(r)
            elif cur:
                out.append({"transport": t, "runs": cur}); cur = []
        if cur: out.append({"transport": t, "runs": cur})
    return out


def conditional(runs, rule, t=None):
    """(P(disturbed | previous run disturbed), base rate) within a transport's sequence."""
    hits = prev = total = flagged = 0
    for tt in ([t] if t else TRANSPORTS):
        seq = [disturbed(r, rule) for r in sorted((r for r in runs if r["transport"] == tt), key=lambda r: r["seq"])]
        total += len(seq); flagged += sum(seq)
        for a, b in zip(seq, seq[1:]):
            if a: prev += 1; hits += b
    return (hits / prev if prev else None), (flagged / total if total else None)


def section1(runs, data):
    head = ["## 1. Lane B disturbances, screen failures and WAL sync", ""]
    if not runs: return head + [na("no lane B runs in this session")]
    final = {t: d["rate"] for t, d in data.get("B", {}).items()}
    arms = sorted({r["arm"] for r in runs})
    L = head + [
         "Screen failures per arm at the final rate (rounds + A/A, final attempts). The reference arm cannot fail at the "
         "final rate by construction (a failure steps the rate down), so its cell is not a failure rate:", "",
         "| Transport | Rate | " + " | ".join(arms) + " |", "| --- | --- |" + " --- |" * len(arms)]
    for t in TRANSPORTS:
        if final.get(t) is None: continue  # no lane B rounds on this transport (not run, or soak runs only)
        cells = []
        for a in arms:
            rs = [r for r in runs if r["transport"] == t and r["arm"] == a and r["rate"] == final.get(t) and r["final"] and r["phase"] in ("round", "aa")]
            cells.append(f"{sum(1 for r in rs if r['screen'] is False)}/{len(rs)}" + (" (ref.)" if a in REFERENCE_ARMS else ""))
        L.append(f"| {t} | {final.get(t)} | " + " | ".join(cells) + " |")
    if not any(final.get(t) is not None for t in TRANSPORTS):
        L.append(f"| - | - | {na('no lane B rounds (soak or warm-up runs only)')} |" + " |" * (len(arms) - 1))
    fails = [r for r in runs if r["screen"] is False]
    passing = [r for r in runs if r["screen"] is True]
    L += ["", f"All lane B runs (every rate, phase and attempt): {len(runs)}, failed the screen {len(fails)}.", "",
          "### The rules side by side", "",
          "| Rule | Flagged | Flagged but pass the screen | Of them A/A runs |", "| --- | --- | --- | --- |"]
    for rule in ("s2c", "screen", "p99", "wal"):
        fl = [r for r in runs if disturbed(r, rule)]
        hidden = [r for r in fl if r["screen"] is True]
        aa = [r["run"] for r in hidden if r["phase"] == "aa"]
        L.append(f"| {rule} | {len(fl)} | {len(hidden)} | {len(aa)}" + (f" ({', '.join(aa)})" if aa else "") + " |")
    pc = sorted(present(r["producerCommitP99"] for r in runs))
    low = [v for v in pc if v <= 20]
    high = [v for v in pc if v > 20]
    dropped = f"; {sum(1 for r in runs if (r['dropped'] or 0) > 0)} runs dropped offers." if runs else "."
    if low and high:
        split = (f"Producer-commit p99 splits the runs with an empty gap: {len(low)} runs at or below {max(low):.1f} ms, "
                 f"{len(high)} at or above {min(high):.1f} ms" + dropped)
    else:
        split = (f"Producer-commit p99: {len(low)} runs at or below 20 ms" + (f" (max {max(low):.1f} ms)" if low else "")
                 + f", {len(high)} above" + (f" (min {min(high):.1f} ms)" if high else "")
                 + f"; the split is not applicable: {'no' if not pc else 'only one'} side populated" + dropped)
    L += ["", split, "",
          "| Run | Transport | Rate | Phase | Arm | Screen | p99 ms | Prod.-commit p99 | Dropped | 1st/2nd half p99 | Sched. lag p99 | ms/WAL sync |",
          "| --- |" + " --- |" * 11]
    for r in runs:
        if not (disturbed(r, "s2c") or r["screen"] is False): continue
        L.append(f"| {r['run']} | {r['transport']} | {r['rate']} | {r['phase']}{r['slot']} | {r['arm']} | {'pass' if r['screen'] else 'FAIL'} | "
                 f"{num(r['p99'], '.1f')} | {num(r['producerCommitP99'], '.1f')} | {r['dropped']} | "
                 f"{num(r['firstHalfP99'], '.1f')} / {num(r['secondHalfP99'], '.1f')} | "
                 f"{num(r['scheduleLagP99'], '.1f')} | {num(r['msPerWalSync'], '.2f')} |")
    reasoned = [r for r in runs if (r.get("screen") is False or r.get("durableScreen") is False)
                and (r.get("durableScreen") is not None or r.get("sustainableScreenReasons") is not None or r.get("durableScreenReasons") is not None)]
    if reasoned:  # reports with the durable gate (review finding 2); older reports print nothing here
        L += ["", "### Screen failures with their reasons (reports with the durable gate)", "",
              "| Run | Transport | Rate | Phase | Arm | Sustainable | Durable | Durable p99 | Settlement p99 | Window commits / settlements | Reasons |",
              "| --- |" + " --- |" * 10]
        pf = lambda v: "-" if v is None else "pass" if v else "FAIL"
        for r in reasoned:
            why = list(r.get("sustainableScreenReasons") or []) + list(r.get("durableScreenReasons") or [])
            L.append(f"| {r['run']} | {r['transport']} | {r['rate']} | {r['phase']}{r['slot']} | {r['arm']} | {pf(r.get('screen'))} | "
                     f"{pf(r.get('durableScreen'))} | {num(r.get('durableP99'), '.1f')} | {num(r.get('settlementP99'), '.1f')} | "
                     f"{num(r.get('windowBusinessCommits'), 'd')} / {num(r.get('windowSettlements'), 'd')} | {'; '.join(map(str, why)) or '-'} |")
    walled = [r for r in runs if r["msPerWalSync"] is not None]
    if not walled:
        L += ["", "ms/WAL sync: " + na("no run reports msPerWalSync")]
    else:
        session_med = med(r["msPerWalSync"] for r in walled)
        pwr = [r for r in passing if r["msPerWalSync"] is not None]
        fw = [r["msPerWalSync"] for r in fails if r["msPerWalSync"] is not None]
        pw = sorted(r["msPerWalSync"] for r in pwr)
        passing_text = (f"passing {med(pw):.2f} (max {pw[-1]:.2f}, run {max(pwr, key=lambda r: r['msPerWalSync'])['run']})" if pw
                        else "passing - (no passing run)")
        L += ["", f"ms/WAL sync median: {passing_text}, failed {num(med(fw) if fw else None, '.2f')}, session {session_med:.2f}.", "",
              "| Threshold | Failures flagged | Passing runs flagged | Flagged among p99 <= 15 ms |", "| --- | --- | --- | --- |"]
        wf, wp = [r for r in fails if r["msPerWalSync"] is not None], pwr
        for label, cut in (("> 1.0 ms", 1.0), (f"> 1.3 x session median ({1.3 * session_med:.2f} ms)", 1.3 * session_med)):
            lowp = [r for r in walled if r["p99"] is not None and r["p99"] <= 15]
            L.append(f"| {label} | {sum(r['msPerWalSync'] > cut for r in wf)}/{len(fails)} | {sum(r['msPerWalSync'] > cut for r in wp)}/{len(passing)} | "
                     f"{sum(r['msPerWalSync'] > cut for r in lowp)}/{len(lowp)} |")
    eps = episodes(runs, CLEAN if CLEAN != "none" else "s2c")
    rule = CLEAN if CLEAN != "none" else "s2c"
    L += ["", f"### Disturbance episodes (rule {rule}: consecutive disturbed runs in sequence order)", "",
          "| # | Transport | Runs | Length | Max prod.-commit p99 | Escalates | Arms |", "| --- |" + " --- |" * 6]
    if not eps: L.append(f"| - | {na('no disturbed lane B run under rule ' + rule)} | | | | | |")
    for i, e in enumerate(eps, 1):
        rs = e["runs"]
        esc = len(rs) > 1 and (rs[-1]["producerCommitP99"] or 0) > (rs[0]["producerCommitP99"] or 0)
        L.append(f"| {i} | {e['transport']} | {rs[0]['run']}-{rs[-1]['run']} | {len(rs)} | {num(max(present(r['producerCommitP99'] for r in rs), default=None), '.1f')} | "
                 f"{'yes' if esc else '-' if len(rs) == 1 else 'no'} | {', '.join(r['arm'] for r in rs)} |")
    L += ["", "| Transport | Runs | Disturbed | Runs test: runs (expected) | p (clustering, exact) | P(disturbed \\| previous disturbed) | Base rate |",
          "| --- |" + " --- |" * 6]
    for t in TRANSPORTS + [None]:
        seq = [disturbed(r, rule) for r in sorted((r for r in runs if t is None or r["transport"] == t), key=lambda r: r["seq"])]
        if t is not None and not seq: continue  # a transport this session did not run in lane B
        cp, base = conditional(runs, rule, t)
        if t is None:
            L.append(f"| all | {len(seq)} | {sum(seq)} | - | - | {num(cp, '.2f')} | {num(base, '.2f')} |"); continue
        rt = stats.runs_test(seq)
        test = (f"{rt['runs']} ({rt['expected']:.1f}) | {rt['p']:.4f}" if rt.get("expected") is not None
                else f"{rt['runs']} (-) | {na('every run ' + ('disturbed' if all(seq) else 'undisturbed'))}")
        L.append(f"| {t} | {len(seq)} | {sum(seq)} | {test} | " + num(cp, ".2f") + f" | {num(base, '.2f')} |")
    return L


# ---------- 2. paired effects ----------
def pairs(d, arm, against, metric, clean, rel=False):
    """Paired effects over the rounds; with clean, lane B pairs with a disturbed run are dropped. Returns (effects, dropped)."""
    ra, rc = d["rounds"].get(arm, {}), d["rounds"].get(against, {})
    out, dropped = [], []
    for r in range(1, ROUNDS + 1):
        sa, sc = ra.get(r), rc.get(r)
        a, c = value(sa, metric), value(sc, metric)
        if a is None or c is None: continue
        if clean and (stalled(sa) or stalled(sc)):
            dropped += [s["run"] for s in (sa, sc) if stalled(s)]; continue
        out.append(a / c - 1 if rel else a - c)
    return out, dropped


def relmed(d, arm, against, metric):
    r, _ = pairs(d, arm, against, metric, True, rel=True)
    return f"{med(r):+.1%}" if r else "-"


def section2(data):
    L = [f"## 2. Paired effects (arm - against), all pairs vs undisturbed pairs (rule: {CLEAN})", "",
         f"Columns per block: {HEAD}. Exact intervals are Walsh intervals for the HL estimate (95.3% at n = 7); "
         "\"n too small\" below a 90% achieved level. Dropped = run ids removed by the rule. Rel. = median of undisturbed "
         "arm/against - 1. Lane A is never filtered.", ""]
    lanes = [data.get(lane, {}).get(t) for lane in ("A", "B") for t in TRANSPORTS]
    have = {a for d in lanes if d for a in d["rounds"]}
    if not have: return L + [na("no lane A or lane B rounds in this session"), ""]
    for cid, arm, against, _ in COMPARISONS + [(x, a, b, "") for x, a, b in EXTRA[:1]]:
        if arm not in have or against not in have:
            L += [f"### {cid}: {arm} - {against}", "", na(f"{arm if arm not in have else against} has no rounds in this session"), ""]
            continue
        L += [f"### {cid}: {arm} - {against}", "",
              f"| Transport | Metric | All: {HEAD} | Undisturbed: {HEAD} | Dropped | Rel. |", "| --- |" + " --- |" * 15]
        for t in TRANSPORTS:
            for lane, metric, label, _, _ in METRICS:
                d = data.get(lane, {}).get(t)
                # binary guards are analyze.py's (never filtered); batch-1 rows are section 4b's
                if metric in BINARY or metric.startswith("b1") or not d: continue
                if cid.startswith("ra-all") and metric != "allocBytesPerMsg": continue
                err = scope_error(d, arm, against, lane)
                if err:
                    L.append(f"| {t} | {label} | refused: {err} | | | | | | refused | | | | | | - | - |"); continue
                allp, _ = pairs(d, arm, against, metric, False)
                if lane == "A":
                    clean = "(not filtered) | | | | | | - | -"
                elif CLEAN == "p99" and metric == "p99":
                    clean = "refused: the p99 rule filters on this metric | | | | | | - | -"
                else:
                    cp, dropped = pairs(d, arm, against, metric, True)
                    clean = f"{fmt(cp)} | {', '.join(sorted(set(dropped))) or '-'} | {relmed(d, arm, against, metric)}"
                L.append(f"| {t} | {label} | {fmt(allp)} | {clean} |")
        L.append("")
    return L


# ---------- 2b. arm-effects model ----------
def model_rows(d, metric, clean, include_disturbed=False):
    rows = []
    for arm, rounds in d["rounds"].items():
        for r, s in rounds.items():
            if s is None or value(s, metric) is None: continue
            if not include_disturbed and disturbed(s, clean): continue
            rows.append({"arm": arm, "round": r, "y": value(s, metric), "seq": int(s["run"]),
                         "cpm": s.get("commitsPerMessage"), "wal": s.get("msPerWalSync"), "run": s["run"]})
    return rows


def model_contrasts():
    """C1-C5 plus the extra contrasts, without repeating a pair (n11-shared - n10-shared is C2)."""
    out = [(cid, arm, against) for cid, arm, against, _ in COMPARISONS]
    return out + [x for x in EXTRA if (x[1], x[2]) not in {(a, b) for _, a, b in out}]


def cname(cid, arm, against): return f"{cid} {arm} - {against}" if cid.startswith("C") else cid


def model_fit(d, metric, clean, block=None, covariates=(), include_disturbed=False):
    rows = model_rows(d, metric, clean, include_disturbed)
    return stats.ols_contrasts(rows, "y", [(a, b) for _, a, b in model_contrasts()], block=block, covariates=covariates)


def adjusted(raw, rows, arm, against, slope):
    """Contrast adjusted for commits per message with an external slope: raw - slope x (mean cpm arm - mean cpm against)."""
    ca = [r["cpm"] for r in rows if r["arm"] == arm and r["cpm"] is not None]
    cb = [r["cpm"] for r in rows if r["arm"] == against and r["cpm"] is not None]
    if not ca or not cb or raw is None: return None
    return raw - slope * (statistics.fmean(ca) - statistics.fmean(cb))


def section2b(data):
    rule = CLEAN
    L = [f"## 2b. Arm-effects model for lane B (undisturbed final-rate rounds, rule {rule})", "",
         "Least squares of value on arm (cell means), pooled-SD t interval (95%); \"+ round\" adds round terms. Rank-sum p "
         "is the exact two-sided Wilcoxon rank-sum of the two arms' undisturbed values. Adjusted columns subtract slope x "
         "(difference in mean commits per message), with the slope fitted on undisturbed runs and on all final-rate rounds; "
         "for cross-runtime contrasts (n11 - n10, C2) commits per message is a mediator, so read the unadjusted value. "
         "\"+ wal\" adds msPerWalSync as a covariate.", ""]
    if not any((data.get("B", {}).get(t) or {}).get("rounds") for t in TRANSPORTS):
        return L + [na("no lane B rounds in this session"), ""]
    for metric, label in (("allocBytesPerMsg", "alloc B/msg"), ("cpuMicrosecondsPerMsg", "CPU us/msg")):
        for t in TRANSPORTS:
            d = data.get("B", {}).get(t)
            if not d or not d.get("rounds"): continue
            rows = model_rows(d, metric, rule)
            fit, fit_r = model_fit(d, metric, rule), model_fit(d, metric, rule, block="round")
            fit_cu = model_fit(d, metric, rule, covariates=["cpm"])
            fit_ca = model_fit(d, metric, rule, covariates=["cpm"], include_disturbed=True)
            fit_w = model_fit(d, metric, rule, covariates=["wal"])
            if not fit:
                L += [f"### {t} {label}", "", na(f"the model has no residual degrees of freedom ({len(rows)} undisturbed runs, "
                                                 f"{len({r['arm'] for r in rows})} arm(s))"), ""]
                continue
            ns = {a: sum(1 for r in rows if r["arm"] == a) for a in ARMS + sorted({r["arm"] for r in rows} - set(ARMS))}
            resid = [e for _, e in sorted(zip([r["seq"] for r in rows], fit["residuals"]))]
            ac = stats.lag1_autocorrelation(resid)
            slope_u = fit_cu["slopes"]["cpm"] if fit_cu else None
            slope_a = fit_ca["slopes"]["cpm"] if fit_ca else None
            L += [f"### {t} {label}", "",
                  f"n per arm: {', '.join(f'{a} {n}' for a, n in ns.items())}. Residual SD {fit['residualSd']:.1f} (df {fit['df']}); "
                  + (f"with round terms {fit_r['residualSd']:.1f} (df {fit_r['df']}); " if fit_r else "with round terms: singular; ")
                  + (f"residual lag-1 autocorrelation in sequence order {ac:+.2f}; " if ac is not None else "")
                  + (f"commits-per-message slope: undisturbed {slope_u:,.0f}, all runs {slope_a:,.0f}." if slope_u is not None and slope_a is not None else ""),
                  "", "| Contrast | Estimate [95% CI] | + round | Rank-sum p | Adj. (undist. slope) | Adj. (all-run slope) | + wal | n |",
                  "| --- |" + " --- |" * 7]
            for cid, arm, against in model_contrasts():
                c = fit["contrasts"].get((arm, against))
                if c is None:
                    L.append(f"| {cid} | no data | | | | | | |"); continue
                cr = fit_r["contrasts"].get((arm, against)) if fit_r else None
                cw = fit_w["contrasts"].get((arm, against)) if fit_w else None
                pa = [r["y"] for r in rows if r["arm"] == arm]
                pb = [r["y"] for r in rows if r["arm"] == against]
                adj_u = adjusted(c["estimate"], rows, arm, against, slope_u) if slope_u is not None else None
                adj_a = adjusted(c["estimate"], rows, arm, against, slope_a) if slope_a is not None else None
                note = "" if cid in SAME_RUNTIME else " (mediator)"
                L.append(f"| {cname(cid, arm, against)} | {c['estimate']:+.1f} [{c['lo']:+.1f}, {c['hi']:+.1f}] | "
                         + (f"{cr['estimate']:+.1f} [{cr['lo']:+.1f}, {cr['hi']:+.1f}]" if cr else "-") + " | "
                         f"{stats.ranksum_exact(pa, pb):.4f} | "
                         + (f"{adj_u:+.1f}{note}" if adj_u is not None else "-") + " | "
                         + (f"{adj_a:+.1f}{note}" if adj_a is not None else "-") + " | "
                         + (f"{cw['estimate']:+.1f} [{cw['lo']:+.1f}, {cw['hi']:+.1f}]" if cw else "-")
                         + f" | {c['n']}/{c['nAgainst']} |")
            L.append("")
    return L


# ---------- 3. medians ----------
def mid(ss, field, spec):
    vs = present(s.get(field) for s in ss)
    return num(med(vs) if vs else None, spec)


def section3(data):
    L = [f"## 3. Undisturbed lane B medians (final rate, rounds, rule: {CLEAN})", ""]
    if not any((data.get("B", {}).get(t) or {}).get("rounds") for t in TRANSPORTS):
        return L + [na("no lane B rounds in this session"), ""]
    L += ["| Transport | Arm | n | alloc B/msg | CPU us/msg | p99 ms | commits/msg | inbox mean group |", "| --- |" + " --- |" * 7]
    for t in TRANSPORTS:
        d = data.get("B", {}).get(t)
        if not d: continue
        for a in sorted(d["rounds"]):
            ss = [s for s in d["rounds"][a].values() if s and s.get("screen") is not None and not stalled(s)]
            if ss:
                L.append(f"| {t} | {a} | {len(ss)} | {mid(ss, 'allocBytesPerMsg', ',.0f')} | "
                         f"{mid(ss, 'cpuMicrosecondsPerMsg', '.1f')} | {mid(ss, 'p99', '.2f')} | "
                         f"{mid(ss, 'commitsPerMessage', '.3f')} | {mid(ss, 'inboxMeanGroup', '.2f')} |")
    return L + [""]


# ---------- 4. lane A ----------
def section4(data):
    arms = ["n10-bcl", "n10-shared", "n11-bcl", "n11-shared"]
    L = ["## 4. Lane A CPU us/msg per round, .NET 10 vs .NET 11", ""]
    ds = {t: data.get("A", {}).get(t) for t in TRANSPORTS}
    if not any(d and d.get("rounds") for d in ds.values()): return L + [na("no lane A rounds in this session"), ""]
    if not any(d and set(arms) & set(d["rounds"]) for d in ds.values()):
        return L + [na(f"none of {', '.join(arms)} ran lane A rounds in this session"), ""]
    for t in TRANSPORTS:
        d = ds[t]
        if not d or not d.get("rounds"): continue
        L += [f"### {t}", "", "| Arm | " + " | ".join(f"r{r}" for r in range(1, ROUNDS + 1)) + " |", "| --- |" + " --- |" * ROUNDS]
        for a in arms:
            if a not in d["rounds"]: L.append(f"| {a} |" + " - |" * ROUNDS); continue
            L.append(f"| {a} | " + " | ".join(f"{value(d['rounds'].get(a, {}).get(r), 'cpuMicrosecondsPerMsg') or 0:.1f}" for r in range(1, ROUNDS + 1)) + " |")
        L += ["", f"| Pair | {HEAD} |", "| --- |" + " --- |" * 6]
        for new, old in (("n11-bcl", "n10-bcl"), ("n11-shared", "n10-shared")):
            if new not in d["rounds"] or old not in d["rounds"]:
                L.append(f"| {new} - {old} | {na((new if new not in d['rounds'] else old) + ' has no lane A rounds')} | | | | | |"); continue
            L.append(f"| {new} - {old} | {fmt(pairs(d, new, old, 'cpuMicrosecondsPerMsg', False)[0])} |")
        L.append("")
    return L


def lane_a_runs(out):
    """Every lane A run with its batch-100 and batch-1 sample rows (row of the transport, 8192 B payload)."""
    rows = []
    for line in (Path(out) / "runs.jsonl").read_text().splitlines():
        e = json.loads(line)
        if e["lane"] != "A" or not e.get("raw"): continue
        samples = json.loads((local_path(out, e["path"]) / "samples.json").read_text())
        pick = lambda b: sorted((r for r in samples if r["Library"] == LANE_A_ROW[e["transport"]] and r["PayloadBytes"] == 8192
                                 and r["BatchSize"] == b), key=lambda r: r["SampleNumber"])
        rows.append(dict(e, run=run_id(e["path"]), b100=pick(100), b1=pick(1)))
    return rows


def lane_a_outliers(out):
    """(number of batch-100 samples, [(run, sample index, B/msg above the run median)]) for samples > 200 B/msg above."""
    n, hits = 0, []
    for r in lane_a_runs(out):
        vals = [s["AllocatedBytesPerOperation"] / 100 for s in r["b100"]]
        if not vals: continue
        m = med(vals)
        n += len(vals)
        hits += [(r["run"], i, v - m) for i, v in enumerate(vals) if v - m > OUTLIER_B]
    return n, hits


def section4b(out):
    runs = [r for r in lane_a_runs(out) if r["b100"]]
    if not runs:
        return ["## 4b. Lane A batch-1 rows, per-sample CPU and outlier samples", "", na("no lane A runs with batch-100 samples in this session"), ""]
    final = [r for r in runs if r["final"] and r["phase"] == "round"]
    by = {(r["transport"], r["arm"], r["slot"]): r for r in final}

    def b1(r, field):
        return med(s[field] for s in r["b1"]) if r["b1"] else None

    L = ["## 4b. Lane A batch-1 rows, per-sample CPU and outlier samples", "",
         "Batch-1 rows: one message per dispatch (allocation and CPU per dispatch, round trip = mean ms per dispatch), median of "
         "the run's five samples, paired by round. matrix.py's summary drops these rows.", ""]
    for field, label, digits in (("AllocatedBytesPerOperation", "alloc B/dispatch", 0), ("MeanMilliseconds", "round trip ms", 4),
                                 ("CpuMicrosecondsPerOperation", "CPU us/dispatch", 1)):
        L += [f"### Batch 1: {label}", "", f"| Contrast | Transport | {HEAD} | Rel. median |", "| --- | --- |" + " --- |" * 7]
        size = len(L)
        for cid, arm, against in model_contrasts():
            for t in TRANSPORTS:
                e, rel = [], []
                for slot in range(1, ROUNDS + 1):
                    ra, rc = by.get((t, arm, slot)), by.get((t, against, slot))
                    if not ra or not rc: continue
                    a, c = b1(ra, field), b1(rc, field)
                    if a is None or c is None: continue
                    e.append(a - c); rel.append(a / c - 1 if c else 0.0)
                if e: L.append(f"| {cname(cid, arm, against)} | {t} | {fmt(e, digits)} | {med(rel):+.1%} |")
        if len(L) == size: L.append(f"| - | - | {na('no contrast has both arms in lane A rounds with batch-1 rows')} | | | | | | |")
        L.append("")
    L += ["### Lane A CPU per run under three statistics (batch 100, us/msg)", "",
          "Burst = a sample above 1.2 x the run's minimum sample. Statistics: median of the five samples (the summary), "
          "minimum, and median of the non-burst samples.", "",
          "| Transport | Runs | Runs with a burst | Bursts by sample index | Burst size (median, us/msg) | Run seconds (min..max) | Shortest runs (median CPU us/msg) |",
          "| --- |" + " --- |" * 6]
    for t in TRANSPORTS:
        rs = [r for r in runs if r["transport"] == t]
        if not rs: continue  # a transport this session did not run in lane A
        idx, sizes, with_burst = {}, [], 0
        for r in rs:
            cpu = [s["CpuMicrosecondsPerOperation"] / 100 for s in r["b100"]]
            lo = min(cpu)
            b = [i for i, v in enumerate(cpu) if v > BURST * lo]
            with_burst += bool(b)
            for i in b: idx[i] = idx.get(i, 0) + 1; sizes.append(cpu[i] - med(cpu))
        secs = [r["seconds"] for r in rs]
        shortest = [f"{r['run']} {r['arm']} ({med(s['CpuMicrosecondsPerOperation'] / 100 for s in r['b100']):.1f})" for r in rs if r["seconds"] == min(secs)]
        L.append(f"| {t} | {len(rs)} | {with_burst} | {', '.join(f'{i}: {n}' for i, n in sorted(idx.items())) or '-'} | "
                 f"{med(sizes):+.1f} | {min(secs)}..{max(secs)} | {', '.join(shortest) or '-'} |" if sizes else
                 f"| {t} | {len(rs)} | 0 | - | - | {min(secs)}..{max(secs)} | {', '.join(shortest) or '-'} |")
    L += ["", f"| Pair | Transport | Statistic | {HEAD} |", "| --- | --- | --- |" + " --- |" * 6]

    def stat(r, which):
        cpu = [s["CpuMicrosecondsPerOperation"] / 100 for s in r["b100"]]
        if which == "median": return med(cpu)
        if which == "min": return min(cpu)
        return med([v for v in cpu if v <= BURST * min(cpu)])

    ran = {r["arm"] for r in final}
    lane_ts = [t for t in TRANSPORTS if any(r["transport"] == t for r in runs)]
    for new, old in (("n11-bcl", "n10-bcl"), ("n11-shared", "n10-shared"), ("ra-keep", "n11-shared"), ("ra-keep-pubra", "ra-keep")):
        if new not in ran or old not in ran:
            L.append(f"| {new} - {old} | - | - | {na((new if new not in ran else old) + ' has no lane A rounds')} | | | | | |"); continue
        for t in lane_ts:
            for which in ("median", "min", "non-burst median"):
                e = [stat(by[(t, new, s)], which) - stat(by[(t, old, s)], which) for s in range(1, ROUNDS + 1)
                     if (t, new, s) in by and (t, old, s) in by]
                L.append(f"| {new} - {old} | {t} | {which} | {fmt(e, 2)} |")
    n, hits = lane_a_outliers(out)
    L += ["", f"### ~1 MiB outlier samples (> {OUTLIER_B:.0f} B/msg above the run median)", "",
          f"{len(hits)} of {n} batch-100 samples. The run summary is the median of five samples, so one outlier per run does not move it.", "",
          "| Run | Sample | Above median (B/msg) |", "| --- | --- | --- |"]
    L += [f"| {r} | {i} | {v:+.1f} |" for r, i, v in hits]
    return L + [""]


# ---------- 4c. lane C ----------
def lane_c_results(out):
    """{arm: {(type, method, params): benchmark dict}} from the BenchmarkDotNet full JSON reports."""
    res = {}
    for arm_dir in sorted((Path(out) / "laneC").glob("*")):
        for f in arm_dir.glob("BenchmarkDotNet.Artifacts/results/*-report-full.json"):
            for b in json.loads(f.read_text()).get("Benchmarks", []):
                res.setdefault(arm_dir.name, {})[(b["Type"], b["Method"], b.get("Parameters") or "")] = b
    return res


def _callees(method):
    num, var = method.split("_")
    if num in ("M3x2", "M3x4"): return ["Layer" + var, "CaseM2" + var]
    if num == "M4": return ["CaseM2" + var]
    return ["Case" + num + var]


def lane_c_signature(check, case):
    """What decides a lane C case's code in an arm: runtime major version, lowering of the library's pooled methods,
    and the lowering of the case's own methods (RuntimeAsyncBenchmarks: benchmark method and callees, from the
    arm check's cases; P cases: the benchmark method, which follows the plain lowering of the benchmark assembly,
    and the pooled methods of its class)."""
    arm = check["arm"]
    major = arm["framework"].split(".")[1] if arm.get("framework", "").startswith(".NET ") else arm.get("framework")
    library = tuple(sorted({p["lowering"] for p in arm["pooled"] if p["assembly"] != "Princz.Outbox.Benchmark"}))
    t, m, _ = case
    if t == "RuntimeAsyncBenchmarks":
        own = (check["cases"][m],) + tuple(check["cases"][c] for c in _callees(m))
    else:
        plain = check["cases"].get("M1_Plain")
        own = (plain,) + tuple(sorted((p["method"], p["lowering"]) for p in arm["pooled"] if p["type"].endswith("." + t)))
    return major, library, own


def lane_c_check(out, label):
    """The lane C arm check that describes a label's launch: its own (a build arm or a roll-forward arm), else its build
    arm's (n10-shared#2, every label of a null session); None when neither exists."""
    for name in (label, build_of(out, label)):
        p = Path(out) / "arms" / name / "arm-check-C.json"
        if name and p.exists(): return json.loads(p.read_text())
    return None


def build_of(out, label):
    """The build arm a label runs (matrix.spec), with session.json's null-session flag."""
    try:
        import matrix
        meta = json.loads((Path(out) / "session.json").read_text()) if (Path(out) / "session.json").exists() else {}
        return matrix.spec(label, null=bool((meta.get("options") or {}).get("nullSession")))["build"]
    except (KeyError, ValueError):
        return None


def lane_c_pairs(out):
    """Identical-code launch pairs: for every case, every two arms with the same signature."""
    res = lane_c_results(out)
    checks = {a: lane_c_check(out, a) for a in res}
    res = {a: v for a, v in res.items() if checks[a] is not None}
    out_pairs = []
    for a, b in itertools.combinations(sorted(res), 2):
        for case in sorted(set(res[a]) & set(res[b])):
            if lane_c_signature(checks[a], case) != lane_c_signature(checks[b], case): continue
            x, y = res[a][case], res[b][case]
            ma, mb = x["Statistics"]["Mean"], y["Statistics"]["Mean"]
            se = (x["Statistics"]["StandardError"] ** 2 + y["Statistics"]["StandardError"] ** 2) ** 0.5
            out_pairs.append({"case": case, "arms": (a, b), "rel": abs(ma - mb) / min(ma, mb),
                              "se": abs(ma - mb) / se if se else float("inf"),
                              "allocEqual": x["Memory"]["BytesAllocatedPerOperation"] == y["Memory"]["BytesAllocatedPerOperation"]})
    return out_pairs


def section4c(out):
    head = ["## 4c. Lane C launch-to-launch spread over identical-code pairs", ""]
    res = lane_c_results(out)
    if not res: return head + [na("no lane C results in this session"), ""]
    ps = lane_c_pairs(out)
    if not ps:
        return head + [na(f"no identical-code pairs among the lane C arms ({', '.join(sorted(res))}): one arm, or no two arms "
                          "run the same code"), ""]
    L = head + [
         "A pair is two arms whose case runs the same code: same runtime, same lowering of the library's pooled methods and "
         "of the case's own methods (from arm-check-C.json). Relative = |difference| / smaller mean; SE = |difference| / "
         "combined BenchmarkDotNet standard error.", "",
         f"{len(ps)} pairs; allocation identical in {sum(p['allocEqual'] for p in ps)}; time differs by a median of "
         f"{med(p['se'] for p in ps):.1f} SE, more than 3 SE in {sum(p['se'] > 3 for p in ps)}.", "",
         "| Case family | Pairs | Median rel. | Max rel. | Median SE | > 3 SE | Alloc equal |", "| --- |" + " --- |" * 6]
    fam = lambda c: c[0] if c[0] != "RuntimeAsyncBenchmarks" else "M (single-thread)"
    for f in sorted({fam(p["case"]) for p in ps}):
        g = [p for p in ps if fam(p["case"]) == f]
        L.append(f"| {f} | {len(g)} | {med(p['rel'] for p in g):.1%} | {max(p['rel'] for p in g):.1%} | {med(p['se'] for p in g):.1f} | "
                 f"{sum(p['se'] > 3 for p in g)} | {sum(p['allocEqual'] for p in g)}/{len(g)} |")
    worst = sorted(ps, key=lambda p: -p["rel"])[:5]
    L += ["", "Largest: " + "; ".join(f"{p['case'][0]}.{p['case'][1]}({p['case'][2]}) {p['arms'][0]} vs {p['arms'][1]} {p['rel']:.1%}" for p in worst), "",
          "### ra-keep against .NET 11 classic (F8), beside the identical-code band", "",
          "| Case | ra-keep ns | - n11-shared | - n11-bcl | ra-keep B | n11-shared B | Same-case identical-code max rel. |", "| --- |" + " --- |" * 6]
    band = {}
    for p in ps: band[p["case"]] = max(band.get(p["case"], 0), p["rel"])
    family_band = {}
    for p in ps:
        if p["case"][0] == "RuntimeAsyncBenchmarks": family_band["M"] = max(family_band.get("M", 0), p["rel"])
    for case in sorted(c for c in res.get("ra-keep", {}) if c[0] == "RuntimeAsyncBenchmarks"):
        rk, ns, nb = res["ra-keep"][case], res.get("n11-shared", {}).get(case), res.get("n11-bcl", {}).get(case)
        if not ns or not nb: continue
        m = rk["Statistics"]["Mean"]
        L.append(f"| {case[1]} | {m:,.1f} | {m - ns['Statistics']['Mean']:+,.1f} | {m - nb['Statistics']['Mean']:+,.1f} | "
                 f"{rk['Memory']['BytesAllocatedPerOperation']} | {ns['Memory']['BytesAllocatedPerOperation']} | "
                 + (f"{band[case]:.1%}" if case in band else f"(M family {family_band.get('M', 0):.1%})") + " |")
    return L + [""]


# ---------- 5. step-downs ----------
def section5(out, runs):
    L = ["## 5. Step-down events (matrix.log)", ""]
    if not runs: return L + [na("no lane B runs in this session"), ""]
    if not (Path(out) / "matrix.log").exists(): return L + [na("no matrix.log in this session"), ""]
    L += ["| Time | Transport | From | To | Trigger | Run | p99 ms | Prod.-commit p99 | ms/WAL sync |", "| --- |" + " --- |" * 8]
    transport, events = None, 0

    def row(ts, rate, step, arm, phase, slot):
        hit = [r for r in runs if (r["transport"], r["rate"], r["phase"], r["slot"], r["arm"]) == (transport, int(rate), phase, int(slot), arm)]
        fails = [r for r in hit if r["screen"] is False]
        r = (fails or hit)[-1] if hit else None
        return (f"| {ts} | {transport} | {rate} | {int(rate) - int(step)} | {arm} {phase}{slot} | "
                + (f"{r['run']} | {num(r['p99'], '.1f')} | {num(r['producerCommitP99'], '.1f')} | {num(r['msPerWalSync'], '.2f')} |" if r else "- | - | - | - |"))

    for line in (Path(out) / "matrix.log").read_text().splitlines():
        m = re.search(r"== lane B (\S+) at", line)
        if m: transport = m.group(1); continue
        m = re.match(r"(\S+)\s+(\S+) fails the screen at (\d+) \((\D+)(\d+)\); stepping down by (\d+)", line)
        if m:  # the 2026-12-09 format: one triggering run
            ts, arm, rate, phase, slot, step = m.groups()
            L.append(row(ts, rate, step, arm, phase, slot)); events += 1; continue
        m = re.match(r"(\S+)\s+(\S+) fails the screen at (\d+) on \d+ clean attempts \((.*)\); stepping down by (\d+)", line)
        if m:  # matrix.py's B14 format: the cell keys of the reference failures that triggered it
            ts, _, rate, keys, step = m.groups()
            for key in keys.split(", "):
                parts = key.split("|")
                if len(parts) == 6: L.append(row(ts, rate, step, parts[5], parts[3], parts[4]))
            events += 1
    if not events: L.append(f"| - | {na('no step-down in matrix.log')} | | | | | | | |")
    return L + [""]


SECTIONS = ["1", "2", "2b", "3", "4", "4b", "4c", "5"]


def main(argv=None):
    global CLEAN
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("session")
    ap.add_argument("--clean", choices=sorted(RULES), default="s2c")
    ap.add_argument("--only", default=",".join(SECTIONS), help="comma-separated sections to print")
    args = ap.parse_args(argv)
    CLEAN = args.clean
    only = set(args.only.split(","))
    assert abs(stats.sign_exact([1] * 7) - 0.015625) < 1e-12 and stats.sign_exact([1, -1]) == 1.0  # 7/7 is p = 0.016
    out = Path(args.session).expanduser()
    data, runs = load(out), b_runs(out)
    L = [f"# Second-pass reanalysis ({out.name})", "", f"Lane B stall rule for sections 2 and 3: **{CLEAN}**.", ""]
    failed = []
    for name, make in (("1", lambda: section1(runs, data) + [""]), ("2", lambda: section2(data)), ("2b", lambda: section2b(data)),
                       ("3", lambda: section3(data)), ("4", lambda: section4(data)), ("4b", lambda: section4b(out)),
                       ("4c", lambda: section4c(out)), ("5", lambda: section5(out, runs))):
        if name not in only: continue
        try:
            L += make()
        except Exception as e:  # a section this session's data does not fit: say so, keep the others
            traceback.print_exc()
            failed.append(name)
            L += [f"## Section {name}", "", na(f"the section failed on this session ({type(e).__name__}: {e}); see stderr"), ""]
    print("\n".join(L))
    return 1 if failed else 0


if __name__ == "__main__":
    sys.exit(main())
