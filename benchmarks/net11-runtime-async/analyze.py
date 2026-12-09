#!/usr/bin/env python3
"""Analysis of the .NET 11 runtime-async benchmark. Reads SESSION/runs.jsonl written by matrix.py (and, for lane B,
the report files it points at) and prints the C1-C5 tables, Q1/Q2 and the lane C table.

Two rules (--rule):
  exact (default; review backlog B7)  effect = Hodges-Lehmann estimate (HL) of the paired effects (arm - comparison arm,
      paired by round) with its exact Walsh interval. Noise floor = 1.4826 x MAD of the within-arm deviations over all
      seven arms (per lane, transport and metric, after the --clean rule). A metric moves when the exact signed-rank
      p <= 0.05 and |HL| > max(floor / 2, per-metric minimum: 25 B/msg, 2% CPU, 3% throughput, 2 ms p99). A/A pairs are
      a diagnostic only. Below six usable pairs no signed-rank p can reach 0.05: such a cell is "inconclusive".
  plan  the rule fixed before the runs (docs/performance/net11-runtime-async-plan-2026-12-09.md, Analysis): effect =
      median paired effect; noise = max(|A/A difference of the comparison arm|, half the larger of the two arms'
      ranges); a metric moves when |median| > noise and at least 6 of 7 effects share its sign. With --clean none (its
      default) this reproduces docs/performance/net11-runtime-async-results-2026-12-09-tables.md from line 2.

--clean picks which lane B runs are dropped (lane A is never filtered): s2c (default for exact; review B2/H1:
scheduledToProducerCommitMs.p99 > 20 ms or droppedBeforeCommit > 0), screen (failed the sustainable screen), p99
(p99 > 25 ms; refused for the p99 metric itself), wal (msPerWalSync > 1.0 ms), none (default for plan). The rule is
applied to round and A/A runs alike, and every exact cell prints its n and the dropped run ids.

Output is printed. It is written only with --out PATH, or to SESSION/results.md when SESSION is outside a git work
tree (a host session directory) and --no-write is not given; a committed snapshot is never written to.

  python3 -B analyze.py docs/performance/data/net11-runtime-async-2026-12-09
  python3 -B analyze.py --rule plan --no-write docs/performance/data/net11-runtime-async-2026-12-09
  python3 -B analyze.py ~/net11-runs/2026-12-10 --out ~/net11-runs/2026-12-10/results.md
  python3 -B analyze.py --self-test
"""
import argparse, json, statistics, subprocess, sys
from pathlib import Path

sys.dont_write_bytecode = True
sys.path.insert(0, str(Path(__file__).resolve().parent))
import stats  # noqa: E402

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
# Per-metric minimum effect for the exact rule: ("abs", value) or ("rel", fraction of the comparison arm's median).
MINIMUM = {"allocBytesPerMsg": ("abs", 25.0), "cpuMicrosecondsPerMsg": ("rel", 0.02), "messagesPerSecond": ("rel", 0.03),
           "p99": ("abs", 2.0)}
TRANSPORTS = ["amqp10", "dekaf", "nats"]
ARMS = ["n10-bcl", "n10-shared", "n11-bcl", "n11-shared", "ra-all", "ra-keep", "ra-keep-pubra"]
ROUNDS, AGREE, Q1_SAVING, Q2_ALLOC, Q2_CPU, Q2_P99 = 7, 6, 50.0, 25.0, 0.03, 0.10
ALPHA = 0.05

# Disturbance rules for lane B (review B2, H1, N3). A summary is the runs.jsonl summary enriched by b_fields().
RULES = {
    "s2c": lambda s: (s.get("producerCommitP99") or 0) > 20 or (s.get("dropped") or 0) > 0,
    "screen": lambda s: s.get("screen") is False,
    "p99": lambda s: (s.get("p99") or 0) > 25,
    "wal": lambda s: (s.get("msPerWalSync") or 0) > 1.0,
    "none": lambda s: False,
}


def disturbed(summary, rule):
    return summary is not None and RULES[rule](summary)


def value(summary, metric):
    if summary is None: return None
    if metric == "screenFail": return None if summary.get("screen") is None else (0 if summary["screen"] else 1)
    return summary.get(metric)


def local_path(out, path):
    """runs.jsonl holds the host's absolute paths; map one into this session directory."""
    p = Path(path)
    for lane in ("laneA", "laneB", "laneC"):
        if lane in p.parts: return Path(out).joinpath(*p.parts[p.parts.index(lane):])
    return p


def run_id(path): return Path(path).name[:4]


def b_fields(report):
    """The lane B report fields the disturbance rules and the model need (review B2). matrix.py's summary does not
    carry them for the 2026-12-09 session, so they are read from the report file."""
    disk = report.get("postgresDisk") or {}
    cohort = lambda h: ((report.get(h) or {}).get("entryLatencyByCommitCohort") or {}).get("p99")
    hist = report.get("inboxGroupHistogram") or []
    groups = sum(g["count"] for g in hist)
    admitted = report.get("admittedMessages")
    return {
        "producerCommitP99": (report.get("scheduledToProducerCommitMs") or {}).get("p99"),
        "dropped": report.get("droppedBeforeCommit"),
        "msPerWalSync": disk.get("msPerWalSync"), "walSyncs": disk.get("walSyncs"), "walSyncMs": disk.get("walSyncMs"),
        "commits": disk.get("commits"), "admittedMessages": admitted,
        "commitsPerMessage": disk["commits"] / admitted if disk.get("commits") is not None and admitted else None,
        "firstHalfP99": cohort("measuredFirstHalf"), "secondHalfP99": cohort("measuredSecondHalf"),
        "slopeFirstHalf": report.get("committedToEntryBacklogSlopeInFirstHalf"),
        "slopeSecondHalf": report.get("committedToEntryBacklogSlopeInSecondHalf"),
        "inboxMeanGroup": sum(g["size"] * g["count"] for g in hist) / groups if groups else None,
        "scheduleLagP99": (report.get("producerScheduleLagMs") or {}).get("p99"),
    }


def enrich(out, e):
    """The entry's summary plus its run id and, for lane B, the report fields (keys already in the summary win)."""
    s = e.get("summary")
    if s is None: return None
    s = dict(s, run=run_id(e["path"]))
    if e["lane"] == "B" and "producerCommitP99" not in s:
        p = local_path(out, e["path"])
        if p.exists(): s = dict(b_fields(json.loads(p.read_text())["report"]), **s)
    return s


def b_runs(out):
    """Every lane B run in runs.jsonl (all rates, phases and attempts) with its report fields, in sequence order."""
    rows = []
    for line in open(Path(out) / "runs.jsonl"):
        e = json.loads(line)
        if e["lane"] != "B" or not e.get("raw"): continue
        rep = json.loads(local_path(out, e["path"]).read_text())["report"]
        row = dict(e["raw"], handlerRate=e["raw"].get("rate"))  # the summary's "rate" is the measured handler rate
        row.update(b_fields(rep))
        row.update(e, run=run_id(e["path"]), seq=int(run_id(e["path"])))  # the cell's offered rate, phase, arm, ...
        rows.append(row)
    return rows


def load(out):
    """data[lane][transport] = {"rate": r, "aa": {arm: {slot: summary}}, "rounds": {arm: {round: summary}}}"""
    finals = {}
    for line in open(Path(out) / "runs.jsonl"):
        e = json.loads(line)
        if e.get("final") and e["lane"] in ("A", "B"):
            e["summary"] = enrich(out, e)
            finals[e["key"]] = e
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
            data[lane][t] = {"rate": rate, "aa": aa, "rounds": by_round, "lane": lane}
    return data


# ---------- the plan's rule ----------
def compare(d, arm, against, metric, worse_high, lane="A", clean="none"):
    """The plan's rule for one transport, metric and comparison (lane B pairs dropped under the clean rule)."""
    rounds_arm, rounds_cmp = d["rounds"].get(arm, {}), d["rounds"].get(against, {})
    keep = lambda s: lane == "A" or not disturbed(s, clean)
    pairs = [(value(rounds_arm.get(r), metric), value(rounds_cmp.get(r), metric)) for r in range(1, ROUNDS + 1)
             if keep(rounds_arm.get(r)) and keep(rounds_cmp.get(r))]
    pairs = [(a, c) for a, c in pairs if a is not None and c is not None]
    if not pairs: return None
    effects = [a - c for a, c in pairs]
    med = statistics.median(effects)
    aa = {k: v for k, v in d["aa"].get(against, {}).items() if keep(v)}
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


# ---------- the exact rule (review B7) ----------
def effects(d, arm, against, metric, lane="A", clean="none"):
    """Paired effects arm - against over the rounds, dropping lane B pairs with a disturbed run."""
    return paired(d, arm, against, metric, lane, clean)[0]


def paired(d, arm, against, metric, lane="A", clean="none"):
    """(effects, relative effects, dropped run ids) over the rounds."""
    ra, rc = d["rounds"].get(arm, {}), d["rounds"].get(against, {})
    eff, rel, dropped = [], [], []
    for r in range(1, ROUNDS + 1):
        sa, sc = ra.get(r), rc.get(r)
        a, c = value(sa, metric), value(sc, metric)
        if a is None or c is None: continue
        if lane == "B":
            bad = [s["run"] for s in (sa, sc) if disturbed(s, clean)]
            if bad:
                dropped += bad; continue
        eff.append(a - c)
        if c: rel.append(a / c - 1)
    return eff, rel, dropped


def noise_floor(d, metric, lane="A", clean="none"):
    """1.4826 x MAD of the within-arm deviations (value - arm median over the rounds), pooled over all arms."""
    devs = []
    for arm, rounds in d["rounds"].items():
        vs = [value(s, metric) for s in rounds.values() if not (lane == "B" and disturbed(s, clean))]
        vs = [v for v in vs if v is not None]
        if len(vs) >= 2:
            m = statistics.median(vs)
            devs += [v - m for v in vs]
    return stats.mad_sd(devs) if devs else 0.0


def minimum_effect(d, against, metric, lane="A", clean="none"):
    kind, v = MINIMUM.get(metric, ("abs", 0.0))
    if kind == "abs": return v
    vs = [value(s, metric) for s in d["rounds"].get(against, {}).values() if not (lane == "B" and disturbed(s, clean))]
    vs = [x for x in vs if x is not None]
    return v * abs(statistics.median(vs)) if vs else 0.0


def min_signed_rank_p(n): return 2 / 2 ** n if n else 1.0


def compare_exact(d, arm, against, metric, worse_high, lane="A", clean="s2c"):
    """The exact rule for one transport, metric and comparison. verdict: REGRESSES | improves | no move |
    inconclusive (n too small for p <= 0.05) | refused (p99 rule on the p99 metric) | no data."""
    if lane == "B" and clean == "p99" and metric == "p99":
        return {"verdict": "refused", "n": 0, "dropped": [], "moves": False, "regresses": False, "improves": False}
    eff, rel, dropped = paired(d, arm, against, metric, lane, clean)
    if not eff: return None
    s = stats.paired_summary(eff, ALPHA)
    floor = noise_floor(d, metric, lane, clean)
    minimum = minimum_effect(d, against, metric, lane, clean)
    threshold = max(floor / 2, minimum)
    p = s["p"] if s["p"] is not None else 1.0
    moves = p <= ALPHA and abs(s["hl"]) > threshold
    regresses = moves and ((s["hl"] > 0) == worse_high)
    if moves: verdict = "REGRESSES" if regresses else "improves"
    elif min_signed_rank_p(len([e for e in eff if e])) > ALPHA: verdict = "inconclusive"
    else: verdict = "no move"
    return dict(s, effects=eff, median=s["hl"], noise=threshold, floor=floor, minimum=minimum, moves=moves,
                regresses=regresses, improves=moves and not regresses, verdict=verdict, dropped=dropped,
                medianRelative=statistics.median(rel) if rel else None, aaMissing=False)


def analyze(data, rule="plan", clean="none"):
    res = {}
    for cid, arm, against, _ in COMPARISONS:
        for t in TRANSPORTS:
            for lane, metric, label, worse_high, guard in METRICS:
                d = data.get(lane, {}).get(t)
                if not d: res[(cid, t, k(lane, metric))] = None; continue
                res[(cid, t, k(lane, metric))] = (compare_exact(d, arm, against, metric, worse_high, lane, clean) if rule == "exact"
                                                  else compare(d, arm, against, metric, worse_high, lane, clean))
    return res


def k(lane, metric): return metric if lane == "A" else "B." + metric


def guard_regressions(res, cid, t):
    return [label for lane, metric, label, _, guard in METRICS if guard and (res.get((cid, t, k(lane, metric))) or {}).get("regresses")]


def q1(res, t, rule="plan"):
    r = res.get(("C1", t, "allocBytesPerMsg"))
    if r is None: return "no data", []
    saving = -r["median"]
    savings_positive = sum(1 for e in r["effects"] if e < 0)
    guards = guard_regressions(res, "C1", t)
    agrees = r["improves"] if rule == "exact" else savings_positive >= AGREE
    ok = saving >= Q1_SAVING and saving > r["noise"] and agrees and not guards
    label = "HL" if rule == "exact" else "median"
    why = [f"{label} saving {saving:.1f} B/msg (rule >= {Q1_SAVING:.0f}), noise {r['noise']:.1f}, {savings_positive}/{r['n']} pairs save"]
    if rule == "exact": why.append(f"signed-rank p {r['p']:.3f}")
    if guards: why.append("guard rails regress: " + ", ".join(guards))
    return ("adopt" if ok else "do not adopt"), why


def q2(res, t):
    alloc = res.get(("C5", t, "allocBytesPerMsg"))
    cpu_a, cpu_b, p99 = (res.get(("C5", t, m)) for m in ("cpuMicrosecondsPerMsg", "B.cpuMicrosecondsPerMsg", "B.p99"))
    if None in (alloc, cpu_a, cpu_b, p99) or any(r.get("medianRelative") is None for r in (cpu_a, cpu_b, p99)):
        return "undecided", ["a metric has no data"]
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


def comparison_rows_plan(res, cid):
    lines = ["| Transport | Metric | Median effect | Noise | Agree | Rel. | Verdict |", "| --- | --- | --- | --- | --- | --- | --- |"]
    for t in TRANSPORTS:
        for lane, metric, label, _, _ in METRICS:
            r = res.get((cid, t, k(lane, metric)))
            if r is None:
                lines.append(f"| {t} | {label} | - | - | - | - | no data |"); continue
            verdict = "REGRESSES" if r["regresses"] else "improves" if r["improves"] else "no move"
            rel = f"{r['medianRelative']:+.1%}" if r["medianRelative"] is not None else "-"
            lines.append(f"| {t} | {label} | {r['median']:+.2f} | {r['noise']:.2f} | {r['agree']}/{r['n']} | {rel} | {verdict}"
                         + (" (no A/A)" if r["aaMissing"] else "") + " |")
    return lines


def comparison_rows_exact(res, cid):
    lines = ["| Transport | Metric | HL | Exact interval (level) | Signed-rank p | Signs | min..max | Floor | Min. effect | n | Dropped runs | Rel. | Verdict |",
             "| --- |" + " --- |" * 12]
    for t in TRANSPORTS:
        for lane, metric, label, _, _ in METRICS:
            r = res.get((cid, t, k(lane, metric)))
            if r is None:
                lines.append(f"| {t} | {label} |" + " - |" * 10 + " no data |"); continue
            if r["verdict"] == "refused":
                lines.append(f"| {t} | {label} |" + " - |" * 10 + " refused (p99 rule on p99) |"); continue
            ci = (f"[{r['lo']:+.2f}, {r['hi']:+.2f}] {r['level']:.1%}" if r["level"] >= stats.MIN_LEVEL
                  else f"n too small ({r['level']:.1%})")
            rel = f"{r['medianRelative']:+.1%}" if r["medianRelative"] is not None else "-"
            p = f"{r['p']:.3f}" if r["p"] is not None else "-"
            lines.append(f"| {t} | {label} | {r['hl']:+.2f} | {ci} | {p} | {r['pos']}+/{r['neg']}- | {r['min']:+.2f}..{r['max']:+.2f} | "
                         f"{r['floor']:.2f} | {r['minimum']:.2f} | {r['n']} | {', '.join(sorted(set(r['dropped']))) or '-'} | {rel} | {r['verdict']} |")
    return lines


def aa_rows(data, clean):
    """A/A diagnostic: |difference| of each A/A pair against the comparison arm's floor, with the clean flags."""
    lines = ["| Lane | Transport | Arm | Metric | A/A 1 | A/A 2 | Abs. difference | Disturbed |", "| --- |" + " --- |" * 7]
    for lane in ("A", "B"):
        for t in TRANSPORTS:
            d = data.get(lane, {}).get(t)
            if not d: continue
            for arm in sorted(d["aa"]):
                s1, s2 = d["aa"][arm].get(1), d["aa"][arm].get(2)
                v1, v2 = value(s1, "allocBytesPerMsg"), value(s2, "allocBytesPerMsg")
                flags = [s["run"] for s in (s1, s2) if lane == "B" and disturbed(s, clean)]
                diff = f"{abs(v1 - v2):.1f}" if v1 is not None and v2 is not None else "-"
                lines.append(f"| {lane} | {t} | {arm} | alloc B/msg | {v1 if v1 is None else f'{v1:,.1f}'} | "
                             f"{v2 if v2 is None else f'{v2:,.1f}'} | {diff} | {', '.join(flags) or '-'} |")
    return lines


def report(out, data, res, rule="plan", clean="none"):
    if rule == "plan":
        rule_text = ("Rule: a metric moves when |median paired effect| > noise and at least 6 of 7 paired effects share its sign. "
                     "Lane B CPU and allocation cover the whole process, so the publishers' share is diluted (detection floor).")
        if clean != "none": rule_text += f" Lane B pairs with a run disturbed under rule {clean} are dropped."
    else:
        rule_text = (f"Rule (exact): a metric moves when the exact signed-rank p <= {ALPHA} and |HL| > max(floor / 2, minimum effect); "
                     "floor = 1.4826 x MAD of within-arm deviations over all arms; minimum 25 B/msg, 2% CPU, 3% throughput, 2 ms p99. "
                     f"Lane B runs disturbed under rule **{clean}** are dropped (rounds and A/A). Intervals are exact Walsh intervals "
                     "with their achieved level. Lane B CPU and allocation cover the whole process.")
    lines = [f"# .NET 11 runtime-async results ({Path(out).name})", "", rule_text, ""]
    for lane in ("A", "B"):
        for t in TRANSPORTS:
            d = data.get(lane, {}).get(t)
            if d: lines.append(f"- Lane {lane} {t}: rate {d['rate']}, rounds per arm " +
                               ", ".join(f"{a} {len(v)}" for a, v in sorted(d['rounds'].items())))
    lines += [""]
    for cid, arm, against, question in COMPARISONS:
        lines += [f"## {cid}: {arm} against {against} ({question})", ""]
        lines += comparison_rows_exact(res, cid) if rule == "exact" else comparison_rows_plan(res, cid)
        lines.append("")
    lines += ["## Q1: does Stage 1 still pay on .NET 11 without runtime async (C1)", ""]
    for t in TRANSPORTS:
        verdict, why = q1(res, t, rule)
        lines.append(f"- {t}: **{verdict}**; " + "; ".join(why))
    lines += ["", "## Q2: shared pool against runtime async on the publishers (C5)", ""]
    q2s = {t: q2(res, t) for t in TRANSPORTS}
    for t, (verdict, why) in q2s.items():
        lines.append(f"- {t}: **{verdict}**; " + "; ".join(why))
    go = all(v == "at least as good" for v, _ in q2s.values())
    lines += ["", "Pool code at a .NET 11 move: " + ("**may go** (all three transports at least as good)." if go else
              "**stays**: the publishers keep the pool with [RuntimeAsyncMethodGeneration(false)]."), ""]
    if rule == "exact":
        tested = [r for r in res.values() if r and r.get("verdict") not in ("refused", None)]
        testable = [r for r in tested if r["verdict"] != "inconclusive"]
        moved = [r for r in tested if r["moves"]]
        lines += ["## Multiplicity", "",
                  f"{len(tested)} cells, {len(testable)} with enough pairs for p <= {ALPHA}, {len(moved)} move. "
                  f"At p <= {ALPHA} alone about {ALPHA * len(testable):.1f} false positives would be expected among the testable "
                  "cells; the minimum-effect gate carries the rest of the control.", "",
                  "## A/A pairs (diagnostic only)", ""] + aa_rows(data, clean) + [""]
    micro = micro_table(out)
    if micro: lines += ["## Lane C (explains, decides nothing)", ""] + micro + [""]
    return "\n".join(lines)


def in_git_work_tree(path):
    try:
        p = subprocess.run(["git", "-C", str(path), "rev-parse", "--is-inside-work-tree"], capture_output=True, text=True)
        return p.returncode == 0 and p.stdout.strip() == "true"
    except OSError:
        return False


def self_test():
    """Synthetic data for the plan rule, and the real NATS CPU vectors for the exact rule."""
    def s(alloc, cpu=10.0, p99=20.0, screen=True):
        return {"allocBytesPerMsg": alloc, "cpuMicrosecondsPerMsg": cpu, "messagesPerSecond": 5000.0, "p99": p99, "gen0": 3,
                "pauseMs": 5.0, "screen": screen, "run": "0000"}
    base = {"n10-bcl": 400, "n10-shared": 300, "n11-bcl": 400, "n11-shared": 300, "ra-all": 500, "ra-keep": 300, "ra-keep-pubra": 310}
    d = {"rate": 3000, "aa": {a: {1: s(base[a]), 2: s(base[a] + 1)} for a in ARMS},
         "rounds": {a: {r: s(base[a] + (r % 3)) for r in range(1, 8)} for a in ARMS}}
    data = {"A": {t: d for t in TRANSPORTS}, "B": {t: d for t in TRANSPORTS}}
    res = analyze(data)
    assert q1(res, "amqp10")[0] == "adopt", q1(res, "amqp10")
    assert res[("C4", "amqp10", "allocBytesPerMsg")]["regresses"]
    assert not res[("C2", "amqp10", "allocBytesPerMsg")]["moves"]
    assert q2(res, "nats")[0] == "at least as good", q2(res, "nats")  # +10 B/msg is within the 25 B/msg margin
    d["rounds"]["ra-keep-pubra"] = {r: s(340 + (r % 3), cpu=11.0) for r in range(1, 8)}
    res = analyze(data)
    assert q2(res, "nats")[0] == "worse", q2(res, "nats")

    # Exact rule. Real lane A NATS CPU (us/msg) per round: n11-shared against n10-shared moves (7/7, p = 0.016).
    n10 = [81.3, 82.2, 79.6, 80.5, 85.8, 81.7, 82.0]
    n11 = [91.7, 91.1, 138.4, 93.7, 86.6, 89.2, 95.0]
    rounds = {"n10-shared": {r + 1: {"cpuMicrosecondsPerMsg": v, "run": "0000"} for r, v in enumerate(n10)},
              "n11-shared": {r + 1: {"cpuMicrosecondsPerMsg": v, "run": "0000"} for r, v in enumerate(n11)}}
    r = compare_exact({"rounds": rounds, "aa": {}}, "n11-shared", "n10-shared", "cpuMicrosecondsPerMsg", True, "A")
    assert r["moves"] and r["verdict"] == "REGRESSES" and abs(r["p"] - 1 / 64) < 1e-12, r
    # Null case with one outlier: the arms differ only by noise, one round has a huge spike; nothing moves.
    a = [100.0, 101.0, 99.0, 100.5, 99.5, 100.0, 100.0]
    b = [100.5, 100.0, 99.5, 100.0, 100.0, 99.0, 160.0]
    rounds = {"x": {i + 1: {"cpuMicrosecondsPerMsg": v, "run": "0000"} for i, v in enumerate(a)},
              "y": {i + 1: {"cpuMicrosecondsPerMsg": v, "run": "0000"} for i, v in enumerate(b)}}
    r = compare_exact({"rounds": rounds, "aa": {}}, "y", "x", "cpuMicrosecondsPerMsg", True, "A")
    assert not r["moves"] and r["verdict"] == "no move", r
    print("self-test ok")


def main(argv=None):
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("session", nargs="?")
    ap.add_argument("--rule", choices=["exact", "plan"], default="exact")
    ap.add_argument("--clean", choices=sorted(RULES), help="lane B disturbance rule (default: s2c for exact, none for plan)")
    ap.add_argument("--out", help="write the report here as well as printing it")
    ap.add_argument("--no-write", action="store_true", help="only print")
    ap.add_argument("--self-test", action="store_true")
    a = ap.parse_args(argv)
    if a.self_test: return self_test()
    if not a.session: ap.error("a session directory is required")
    clean = a.clean or ("s2c" if a.rule == "exact" else "none")
    out = Path(a.session).expanduser()
    data = load(out)
    text = report(out, data, analyze(data, a.rule, clean), a.rule, clean)
    print(text)
    if a.out and not a.no_write:
        Path(a.out).expanduser().write_text(text)
    elif not a.no_write and not in_git_work_tree(out):
        (out / "results.md").write_text(text)
    elif not a.no_write:
        print(f"(not written: {out.name} is inside a git work tree; use --out PATH)", file=sys.stderr)


if __name__ == "__main__":
    main()
