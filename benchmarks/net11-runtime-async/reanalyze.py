#!/usr/bin/env python3
"""Second-pass reanalysis of a .NET 11 runtime-async session (the numbers behind
docs/performance/net11-runtime-async-analysis-2026-12-09.md, sections 1-3). Read only; prints markdown to stdout.

  python3 -B reanalyze.py <session-dir> [--clean screen|p99|wal]

--clean picks the stall rule for lane B in sections 2 and 3: screen (default) drops runs that failed the sustainable
screen, p99 drops runs with p99 > 25 ms, wal drops runs with msPerWalSync > 1.0 ms.

Sections: (1) lane B screen failures and WAL sync per run, (2) paired effects for C1-C5, all pairs and pairs where
neither lane B run failed the screen, with sign test and seeded bootstrap CI, (3) clean lane B medians per arm,
(4) lane A CPU .NET 10 vs .NET 11 per round, (5) step-down events from matrix.log.
"""
import argparse, json, random, re, statistics, sys
from math import comb
from pathlib import Path

sys.dont_write_bytecode = True
sys.path.insert(0, str(Path(__file__).resolve().parent))
from analyze import COMPARISONS, METRICS, TRANSPORTS, ROUNDS, load, value  # noqa: E402

REFERENCE, BOOT, SEED = "n10-shared", 2000, 20261209
med = statistics.median
CLEAN = "screen"


def stalled(s):
    if CLEAN == "p99": return s["p99"] > 25
    if CLEAN == "wal": return (s.get("wal") or 0) > 1.0
    return s.get("screen") is False


def sign_p(effects):
    """Two-sided exact sign test over non-zero effects."""
    xs = [e for e in effects if e]
    n, k = len(xs), sum(1 for e in xs if e > 0)
    if not n: return 1.0
    tail = sum(comb(n, i) for i in range(0, min(k, n - k) + 1)) / 2 ** n
    return min(1.0, 2 * tail)


def boot_ci(effects):
    """Percentile 95% CI of the median, resampling the paired effects (fixed seed)."""
    if len(effects) < 2: return None
    rng = random.Random(SEED)
    ms = sorted(med(rng.choices(effects, k=len(effects))) for _ in range(BOOT))
    return ms[int(0.025 * BOOT)], ms[int(0.975 * BOOT) - 1]


def stats(effects):
    if not effects: return "- | 0 | - | - | -"
    m = med(effects)
    s = (m > 0) - (m < 0)
    agree = sum(1 for e in effects if (e > 0) - (e < 0) == s)
    ci = boot_ci(effects)
    return (f"{m:+.1f} | {len(effects)} | {agree}/{len(effects)} | {sign_p(effects):.3f} | "
            + (f"[{ci[0]:+.1f}, {ci[1]:+.1f}]" if ci else "-"))


def b_runs(out):
    """Every lane B run in runs.jsonl with the fields of its report file."""
    runs = []
    for line in open(out / "runs.jsonl"):
        e = json.loads(line)
        if e["lane"] != "B" or not e.get("raw"): continue
        p = e["path"]
        rep = json.loads((out / p[p.index("laneB/"):]).read_text())["report"]
        lat = lambda h: ((rep.get(h) or {}).get("entryLatencyByCommitCohort") or {}).get("p99")
        runs.append(dict(e, run=Path(p).name[:4], wal=(rep.get("postgresDisk") or {}).get("msPerWalSync"),
                         p99=e["raw"]["p99"], screen=e["raw"]["screen"], h1=lat("measuredFirstHalf"),
                         h2=lat("measuredSecondHalf"), lag=(rep.get("producerScheduleLagMs") or {}).get("p99")))
    return runs


def section1(runs, data):
    final = {t: d["rate"] for t, d in data.get("B", {}).items()}
    L = ["## 1. Lane B screen failures and WAL sync", "",
         "Failures per arm at the final rate (rounds + A/A, final attempts):", "",
         "| Transport | Rate | " + " | ".join(sorted({r['arm'] for r in runs})) + " |", "| --- | --- |" + " --- |" * len({r['arm'] for r in runs})]
    arms = sorted({r["arm"] for r in runs})
    for t in TRANSPORTS:
        cells = []
        for a in arms:
            rs = [r for r in runs if r["transport"] == t and r["arm"] == a and r["rate"] == final.get(t) and r["final"] and r["phase"] in ("round", "aa")]
            cells.append(f"{sum(1 for r in rs if r['screen'] is False)}/{len(rs)}")
        L.append(f"| {t} | {final.get(t)} | " + " | ".join(cells) + " |")
    fails = [r for r in runs if r["screen"] is False]
    passing = [r for r in runs if r["screen"] is True]
    L += ["", f"All lane B runs (every rate, phase and attempt): {len(runs)}, failed {len(fails)} "
          f"(arms: {', '.join(sorted({r['arm'] for r in fails}))}).", "",
          "| Run | Transport | Rate | Phase | Arm | p99 ms | 1st/2nd half p99 | Sched. lag p99 | ms/WAL sync |", "| --- |" + " --- |" * 8]
    for r in fails:
        L.append(f"| {r['run']} | {r['transport']} | {r['rate']} | {r['phase']}{r['slot']} | {r['arm']} | {r['p99']:.1f} | "
                 f"{r['h1']:.1f} / {r['h2']:.1f} | {r['lag']:.1f} | {r['wal']:.2f} |")
    session_med = med(r["wal"] for r in runs)
    pw = sorted(r["wal"] for r in passing)
    L += ["", f"ms/WAL sync median: passing {med(pw):.2f} (max {pw[-1]:.2f}, run "
          f"{max(passing, key=lambda r: r['wal'])['run']}), failed {med(r['wal'] for r in fails):.2f}, session {session_med:.2f}.", "",
          "| Threshold | Failures flagged | Passing runs flagged | Flagged among p99 <= 15 ms |", "| --- | --- | --- | --- |"]
    for label, cut in (("> 1.0 ms", 1.0), (f"> 1.3 x session median ({1.3 * session_med:.2f} ms)", 1.3 * session_med)):
        low = [r for r in runs if r["p99"] <= 15]
        L.append(f"| {label} | {sum(r['wal'] > cut for r in fails)}/{len(fails)} | {sum(r['wal'] > cut for r in passing)}/{len(passing)} | "
                 f"{sum(r['wal'] > cut for r in low)}/{len(low)} |")
    return L


def pairs(d, arm, against, metric, clean, rel=False):
    ra, rc = d["rounds"].get(arm, {}), d["rounds"].get(against, {})
    out = []
    for r in range(1, ROUNDS + 1):
        sa, sc = ra.get(r), rc.get(r)
        a, c = value(sa, metric), value(sc, metric)
        if a is None or c is None: continue
        if clean and (stalled(sa) or stalled(sc)): continue
        out.append(a / c - 1 if rel else a - c)
    return out


def relmed(d, arm, against, metric):
    r = pairs(d, arm, against, metric, True, rel=True)
    return f"{med(r):+.1%}" if r else "-"


def section2(data):
    L = [f"## 2. Paired effects (arm - against), all pairs vs clean pairs (stall rule: {CLEAN})", "",
         f"Columns: median | n | sign agreement | two-sided sign-test p | bootstrap 95% CI of the median (seed {SEED}, {BOOT} resamples). "
         "Rel. = median of clean-pair arm/against - 1. Lane A is never filtered.", ""]
    for cid, arm, against, _ in COMPARISONS:
        L += [f"### {cid}: {arm} - {against}", "",
              "| Transport | Metric | All: median | n | agree | p | CI | Clean: median | n | agree | p | CI | Rel. |", "| --- |" + " --- |" * 12]
        for t in TRANSPORTS:
            for lane, metric, label, _, _ in METRICS:
                d = data.get(lane, {}).get(t)
                if metric == "screenFail" or not d: continue
                allp = pairs(d, arm, against, metric, False)
                clean = (stats(pairs(d, arm, against, metric, True)) + " | " + relmed(d, arm, against, metric)
                         if lane == "B" else "(not filtered) | | | | |")
                L.append(f"| {t} | {label} | {stats(allp)} | {clean} |")
        L.append("")
    L += ["### Extra: ra-all - ra-keep-pubra (lane B alloc only)", "",
          "| Transport | All: median | n | agree | p | CI | Clean: median | n | agree | p | CI |", "| --- |" + " --- |" * 10]
    for t in TRANSPORTS:
        d = data.get("B", {}).get(t)
        if d: L.append(f"| {t} | {stats(pairs(d, 'ra-all', 'ra-keep-pubra', 'allocBytesPerMsg', False))} | "
                       f"{stats(pairs(d, 'ra-all', 'ra-keep-pubra', 'allocBytesPerMsg', True))} |")
    return L + [""]


def section3(data):
    L = [f"## 3. Clean lane B medians (final rate, rounds, stall rule: {CLEAN})", "",
         "| Transport | Arm | n | alloc B/msg | CPU us/msg | p99 ms |", "| --- | --- | --- | --- | --- | --- |"]
    for t in TRANSPORTS:
        d = data.get("B", {}).get(t)
        if not d: continue
        for a in sorted(d["rounds"]):
            ss = [s for s in d["rounds"][a].values() if s and s.get("screen") is not None and not stalled(s)]
            if ss:
                L.append(f"| {t} | {a} | {len(ss)} | {med(s['allocBytesPerMsg'] for s in ss):,.0f} | "
                         f"{med(s['cpuMicrosecondsPerMsg'] for s in ss):.1f} | {med(s['p99'] for s in ss):.2f} |")
    return L + [""]


def section4(data):
    arms = ["n10-bcl", "n10-shared", "n11-bcl", "n11-shared"]
    L = ["## 4. Lane A CPU us/msg per round, .NET 10 vs .NET 11", ""]
    for t in TRANSPORTS:
        d = data.get("A", {}).get(t)
        if not d: continue
        L += [f"### {t}", "", "| Arm | " + " | ".join(f"r{r}" for r in range(1, ROUNDS + 1)) + " |", "| --- |" + " --- |" * ROUNDS]
        for a in arms:
            L.append(f"| {a} | " + " | ".join(f"{value(d['rounds'].get(a, {}).get(r), 'cpuMicrosecondsPerMsg') or 0:.1f}" for r in range(1, ROUNDS + 1)) + " |")
        both = []
        L += ["", "| Pair | median | n | agree | p | CI |", "| --- | --- | --- | --- | --- | --- |"]
        for new, old in (("n11-bcl", "n10-bcl"), ("n11-shared", "n10-shared")):
            e = pairs(d, new, old, "cpuMicrosecondsPerMsg", False)
            both += e
            L.append(f"| {new} - {old} | {stats(e)} |")
        L += [f"| both pooled | {stats(both)} |", ""]
    return L


def section5(out, runs):
    L = ["## 5. Step-down events (matrix.log)", "", "| Time | Transport | From | To | Trigger | Run | p99 ms | ms/WAL sync |",
         "| --- |" + " --- |" * 7]
    transport = None
    for line in open(out / "matrix.log"):
        m = re.search(r"== lane B (\S+) at", line)
        if m: transport = m.group(1); continue
        m = re.match(r"(\S+)\s+(\S+) fails the screen at (\d+) \((\D+)(\d+)\); stepping down by (\d+)", line)
        if not m: continue
        ts, arm, rate, phase, slot, step = m.groups()
        hit = [r for r in runs if (r["transport"], r["rate"], r["phase"], r["slot"], r["arm"]) == (transport, int(rate), phase, int(slot), arm)]
        r = hit[-1] if hit else None
        L.append(f"| {ts} | {transport} | {rate} | {int(rate) - int(step)} | {arm} {phase}{slot} | "
                 + (f"{r['run']} | {r['p99']:.1f} | {r['wal']:.2f} |" if r else "- | - | - |"))
    return L + [""]


def main():
    global CLEAN
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("session")
    ap.add_argument("--clean", choices=["screen", "p99", "wal"], default="screen")
    args = ap.parse_args()
    CLEAN = args.clean
    assert abs(sign_p([1] * 7) - 0.015625) < 1e-12 and sign_p([1, -1]) == 1.0  # 7/7 is p = 0.016
    out = Path(args.session).expanduser()
    data, runs = load(out), b_runs(out)
    for r in runs:  # give the round summaries their WAL sync for the wal rule
        d = data.get("B", {}).get(r["transport"])
        s = d and r["final"] and r["rate"] == d["rate"] and d["rounds"].get(r["arm"], {}).get(r["slot"]) if r["phase"] == "round" else None
        if s: s["wal"] = r["wal"]
    print("\n".join([f"# Second-pass reanalysis ({out.name})", "", f"Lane B stall rule for sections 2 and 3: **{CLEAN}**.", ""] + section1(runs, data) + [""] + section2(data)
                    + section3(data) + section4(data) + section5(out, runs)))


if __name__ == "__main__":
    main()
