#!/usr/bin/env python3
"""Analysis of the .NET 11 runtime-async benchmark, as fixed before the runs (Analysis section of
docs/performance/net11-runtime-async-plan-2026-12-09.md). Reads OUT/runs.jsonl written by matrix.py and writes
OUT/results.md (and prints it).

Per transport, metric and comparison: effect = median over the rounds of (arm - comparison arm), paired by round. Noise =
max(|A/A difference of the comparison arm|, half the larger of the two arms' ranges over the rounds). A metric moves when
|median effect| > noise and at least 6 of the 7 paired effects share the median's sign.

  python3 analyze.py ~/net11-runs/2026-12-10
  python3 analyze.py --self-test
"""
import json, statistics, sys
from pathlib import Path

COMPARISONS = [  # id, arm, against, question
    ("C1", "n11-shared", "n11-bcl", "Q1: Stage 1 on .NET 11 without runtime async"),
    ("C2", "n11-shared", "n10-shared", "What the .NET 11 runtime alone changes"),
    ("C3", "ra-keep", "n11-shared", "Cost of turning runtime async on with pools kept"),
    ("C4", "ra-all", "n11-shared", "Cost of the plain switch (all pools lost)"),
    ("C5", "ra-keep-pubra", "ra-keep", "Q2: shared pool against runtime async on the publishers"),
]
# lane, metric, label, worse when higher, guard rail
METRICS = [
    ("A", "allocBytesPerMsg", "A alloc B/msg (primary)", True, False),
    ("A", "cpuMicrosecondsPerMsg", "A CPU us/msg", True, True),
    ("A", "messagesPerSecond", "A throughput msg/s", False, True),
    ("B", "p99", "B p99 ms", True, True),
    ("B", "gen0", "B gen0", True, True),
    ("B", "pauseMs", "B GC pause ms", True, True),
    ("B", "cpuMicrosecondsPerMsg", "B CPU us/msg (whole process)", True, True),
    ("B", "screenFail", "B screen failures", True, True),
    ("B", "allocBytesPerMsg", "B alloc B/msg (whole process, info)", True, False),
]
TRANSPORTS = ["amqp10", "dekaf", "nats"]
ROUNDS, AGREE, Q1_SAVING, Q2_ALLOC, Q2_CPU, Q2_P99 = 7, 6, 50.0, 25.0, 0.03, 0.10


def value(summary, metric):
    if summary is None: return None
    if metric == "screenFail": return None if summary.get("screen") is None else (0 if summary["screen"] else 1)
    return summary.get(metric)


def load(out):
    """data[lane][transport] = {"rate": r, "aa": {arm: [v1, v2]}, "rounds": {arm: {round: summary}}}"""
    finals = {}
    for line in open(Path(out) / "runs.jsonl"):
        e = json.loads(line)
        if e.get("final") and e["lane"] in ("A", "B"): finals[e["key"]] = e
    data = {}
    for e in finals.values():
        lane, t = e["lane"], e["transport"]
        d = data.setdefault(lane, {}).setdefault(t, {"rates": set(), "cells": []})
        d["rates"].add(e["rate"]); d["cells"].append(e)
    for lane in data:
        for t, d in data[lane].items():
            rounds = [e for e in d["cells"] if e["phase"] == "round"]
            rate = min(e["rate"] for e in rounds) if rounds else None  # lane B steps down only, so the last rate is the lowest
            cells = [e for e in d["cells"] if e["rate"] == rate]
            aa, by_round = {}, {}
            for e in cells:
                if e["phase"] == "aa": aa.setdefault(e["arm"], {})[e["slot"]] = e["summary"]
                if e["phase"] == "round": by_round.setdefault(e["arm"], {})[e["slot"]] = e["summary"]
            data[lane][t] = {"rate": rate, "aa": aa, "rounds": by_round}
    return data


def compare(d, arm, against, metric, worse_high):
    """The plan's rule for one transport, metric and comparison."""
    rounds_arm, rounds_cmp = d["rounds"].get(arm, {}), d["rounds"].get(against, {})
    pairs = [(value(rounds_arm.get(r), metric), value(rounds_cmp.get(r), metric)) for r in range(1, ROUNDS + 1)]
    pairs = [(a, c) for a, c in pairs if a is not None and c is not None]
    if not pairs: return None
    effects = [a - c for a, c in pairs]
    med = statistics.median(effects)
    aa = d["aa"].get(against, {})
    aa1, aa2 = value(aa.get(1), metric), value(aa.get(2), metric)
    aa_diff = abs(aa1 - aa2) if aa1 is not None and aa2 is not None else 0.0
    arm_vals, cmp_vals = [a for a, _ in pairs], [c for _, c in pairs]
    noise = max(aa_diff, max(max(arm_vals) - min(arm_vals), max(cmp_vals) - min(cmp_vals)) / 2)
    sign = (med > 0) - (med < 0)
    agree = sum(1 for e in effects if (e > 0) - (e < 0) == sign) if sign else 0
    moves = abs(med) > noise and agree >= AGREE
    regresses = moves and ((med > 0) == worse_high)
    rel = [a / c - 1 for a, c in pairs if c]
    return {"n": len(pairs), "effects": effects, "median": med, "noise": noise, "agree": agree, "moves": moves,
            "regresses": regresses, "improves": moves and not regresses,
            "medianRelative": statistics.median(rel) if rel else None, "aaMissing": aa1 is None or aa2 is None}


def analyze(data):
    res = {}
    for cid, arm, against, _ in COMPARISONS:
        for t in TRANSPORTS:
            for lane, metric, label, worse_high, guard in METRICS:
                d = data.get(lane, {}).get(t)
                res[(cid, t, metric if lane == "A" else "B." + metric)] = compare(d, arm, against, metric, worse_high) if d else None
    return res


def k(lane, metric): return metric if lane == "A" else "B." + metric


def guard_regressions(res, cid, t):
    return [label for lane, metric, label, _, guard in METRICS if guard and (res.get((cid, t, k(lane, metric))) or {}).get("regresses")]


def q1(res, t):
    r = res.get(("C1", t, "allocBytesPerMsg"))
    if r is None: return "no data", []
    saving = -r["median"]
    savings_positive = sum(1 for e in r["effects"] if e < 0)
    guards = guard_regressions(res, "C1", t)
    ok = saving >= Q1_SAVING and saving > r["noise"] and savings_positive >= AGREE and not guards
    why = [f"median saving {saving:.1f} B/msg (rule >= {Q1_SAVING:.0f}), noise {r['noise']:.1f}, {savings_positive}/{r['n']} pairs save"]
    if guards: why.append("guard rails regress: " + ", ".join(guards))
    return ("adopt" if ok else "do not adopt"), why


def q2(res, t):
    alloc = res.get(("C5", t, "allocBytesPerMsg"))
    cpu_a, cpu_b, p99 = (res.get(("C5", t, m)) for m in ("cpuMicrosecondsPerMsg", "B.cpuMicrosecondsPerMsg", "B.p99"))
    if None in (alloc, cpu_a, cpu_b, p99): return "undecided", ["a metric has no data"]
    # Worse: a guard rail regresses, or the allocation regresses by the rule and beyond the 25 B/msg margin (a regression
    # inside the margin is what the margin allows; plan, Analysis, clarified 2026-12-09).
    regressed = guard_regressions(res, "C5", t)
    if alloc["regresses"] and alloc["median"] > Q2_ALLOC: regressed.insert(0, "A alloc B/msg (primary)")
    within = sum(1 for e in alloc["effects"] if e <= Q2_ALLOC)
    checks = {
        f"A alloc <= +{Q2_ALLOC:.0f} B/msg in {within}/{alloc['n']} pairs": within >= AGREE,
        f"A CPU median {cpu_a['medianRelative']:+.1%} (<= +3%)": cpu_a["medianRelative"] <= Q2_CPU,
        f"B CPU median {cpu_b['medianRelative']:+.1%} (<= +3%)": cpu_b["medianRelative"] <= Q2_CPU,
        f"B p99 median {p99['medianRelative']:+.1%} (<= +10%)": p99["medianRelative"] <= Q2_P99,
    }
    why = [f"{text}: {'ok' if ok else 'no'}" for text, ok in checks.items()]
    if regressed: return "worse", why + ["regresses: " + ", ".join(regressed)]
    return ("at least as good" if all(checks.values()) else "undecided"), why


def micro_table(out):
    """Lane C: mean ns/op and B/op per case and arm, from BenchmarkDotNet's full JSON reports."""
    cells, arms = {}, []
    for arm_dir in sorted((Path(out) / "laneC").glob("*")):
        for report in arm_dir.glob("BenchmarkDotNet.Artifacts/results/*-report-full.json"):
            for b in json.loads(report.read_text()).get("Benchmarks", []):
                case = f"{b.get('Type')}.{b.get('Method')}({b.get('Parameters') or ''})"
                mean = (b.get("Statistics") or {}).get("Mean")
                alloc = (b.get("Memory") or {}).get("BytesAllocatedPerOperation")
                cells[(case, arm_dir.name)] = f"{mean:,.1f} ns, {alloc} B" if mean is not None else "-"
        if any(a == arm_dir.name for _, a in cells): arms.append(arm_dir.name)
    if not cells: return []
    lines = ["| Case | " + " | ".join(arms) + " |", "| --- |" + " --- |" * len(arms)]
    for case in sorted({c for c, _ in cells}):
        lines.append(f"| {case} | " + " | ".join(cells.get((case, a), "-") for a in arms) + " |")
    return lines


def report(out, data, res):
    lines = [f"# .NET 11 runtime-async results ({out})", "",
             "Rule: a metric moves when |median paired effect| > noise and at least 6 of 7 paired effects share its sign. "
             "Lane B CPU and allocation cover the whole process, so the publishers' share is diluted (detection floor).", ""]
    for lane in ("A", "B"):
        for t in TRANSPORTS:
            d = data.get(lane, {}).get(t)
            if d: lines.append(f"- Lane {lane} {t}: rate {d['rate']}, rounds per arm " +
                               ", ".join(f"{a} {len(v)}" for a, v in sorted(d['rounds'].items())))
    lines += [""]
    for cid, arm, against, question in COMPARISONS:
        lines += [f"## {cid}: {arm} against {against} ({question})", "",
                  "| Transport | Metric | Median effect | Noise | Agree | Rel. | Verdict |", "| --- | --- | --- | --- | --- | --- | --- |"]
        for t in TRANSPORTS:
            for lane, metric, label, _, _ in METRICS:
                r = res.get((cid, t, k(lane, metric)))
                if r is None:
                    lines.append(f"| {t} | {label} | - | - | - | - | no data |"); continue
                verdict = "REGRESSES" if r["regresses"] else "improves" if r["improves"] else "no move"
                rel = f"{r['medianRelative']:+.1%}" if r["medianRelative"] is not None else "-"
                lines.append(f"| {t} | {label} | {r['median']:+.2f} | {r['noise']:.2f} | {r['agree']}/{r['n']} | {rel} | {verdict}"
                             + (" (no A/A)" if r["aaMissing"] else "") + " |")
        lines.append("")
    lines += ["## Q1: does Stage 1 still pay on .NET 11 without runtime async (C1)", ""]
    for t in TRANSPORTS:
        verdict, why = q1(res, t)
        lines.append(f"- {t}: **{verdict}**; " + "; ".join(why))
    lines += ["", "## Q2: shared pool against runtime async on the publishers (C5)", ""]
    q2s = {t: q2(res, t) for t in TRANSPORTS}
    for t, (verdict, why) in q2s.items():
        lines.append(f"- {t}: **{verdict}**; " + "; ".join(why))
    go = all(v == "at least as good" for v, _ in q2s.values())
    lines += ["", "Pool code at a .NET 11 move: " + ("**may go** (all three transports at least as good)." if go else
              "**stays**: the publishers keep the pool with [RuntimeAsyncMethodGeneration(false)]."), ""]
    micro = micro_table(out)
    if micro: lines += ["## Lane C (explains, decides nothing)", ""] + micro + [""]
    text = "\n".join(lines)
    (Path(out) / "results.md").write_text(text)
    print(text)


def self_test():
    """Synthetic data: n11-shared saves 100 B/msg against n11-bcl with noise of 2; everything else equal."""
    def s(alloc, cpu=10.0, p99=20.0, screen=True):
        return {"allocBytesPerMsg": alloc, "cpuMicrosecondsPerMsg": cpu, "messagesPerSecond": 5000.0, "p99": p99, "gen0": 3,
                "pauseMs": 5.0, "screen": screen}
    arms = ["n10-bcl", "n10-shared", "n11-bcl", "n11-shared", "ra-all", "ra-keep", "ra-keep-pubra"]
    base = {"n10-bcl": 400, "n10-shared": 300, "n11-bcl": 400, "n11-shared": 300, "ra-all": 500, "ra-keep": 300, "ra-keep-pubra": 310}
    d = {"rate": 3000, "aa": {a: {1: s(base[a]), 2: s(base[a] + 1)} for a in arms},
         "rounds": {a: {r: s(base[a] + (r % 3)) for r in range(1, 8)} for a in arms}}
    data = {"A": {t: d for t in TRANSPORTS}, "B": {t: d for t in TRANSPORTS}}
    res = analyze(data)
    assert q1(res, "amqp10")[0] == "adopt", q1(res, "amqp10")
    assert res[("C4", "amqp10", "allocBytesPerMsg")]["regresses"]
    assert not res[("C2", "amqp10", "allocBytesPerMsg")]["moves"]
    assert q2(res, "nats")[0] == "at least as good", q2(res, "nats")  # +10 B/msg is within the 25 B/msg margin
    d["rounds"]["ra-keep-pubra"] = {r: s(340 + (r % 3), cpu=11.0) for r in range(1, 8)}
    res = analyze(data)
    assert q2(res, "nats")[0] == "worse", q2(res, "nats")
    print("self-test ok")


if __name__ == "__main__":
    if sys.argv[1:] == ["--self-test"]: self_test()
    elif len(sys.argv) == 2:
        out = Path(sys.argv[1]).expanduser()
        data = load(out)
        report(out, data, analyze(data))
    else: sys.exit(__doc__)
