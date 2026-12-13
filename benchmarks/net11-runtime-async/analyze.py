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

Binary guards (independent review 2026-12-09, new finding 1 and H1), under both rules:
  screenFail (the sustainable screen failed) and durableScreenFail (the durable screen failed) are 0/1 per run. They
  use the final eligible workload attempt, including drops that excluded numeric metrics. They are compared as failure
  counts over matched rounds with no numeric clean filter or A/A: the candidate regresses when it fails in more matched rounds than its
  comparison arm, by any count. A binary guard that no lane B run of the whole session records (durableScreenFail on
  sessions before the durable gate) is "not recorded" and printed as such; it does not count as missing coverage.
Lane B decision rate (PR 40 review 2026-12-13, P1a): the lowest rate with rounds that the session did not step down from
  (session.json stepDowns), or the accepted rate in session.json rateSearch. When the reference failed down to the floor
  (rateSearch outcome "no sustained rate") or the session stopped between a step-down and the next rate's first round,
  no rate survives: every lane B input is "no rate" and Q1/Q2 are "inconclusive", never adopt.
Runs without a report (P1b): a final lane B attempt that left only <report>.incomplete.json is classified by
  incomplete_outcome. "overload" (the harness's workload deadline expired, incompleteReason "workloadDeadline", with
  measured messages unfinished after some settled) behind a clean pre-run gate is a failed sustainable and durable screen
  in that round. "unresolved" (exit 124 from the outer timeout, a partial report without incompleteReason, a deadline
  before any settlement, or overload behind an unclean gate) makes the binary guards of every comparison of that arm, and
  of every comparison when it is the reference, "inconclusive (unresolved timeout)": no positive verdict. "infrastructure"
  (incompleteReason "error": broker or database errors; no partial report: a crash) is a missing run, not a failure.
Minimum coverage: Q1 (C1) needs its primary metric and every guard rail, Q2 (C5) its four inputs and every guard rail,
  each with at least MIN_PAIRS usable pairs (6) after the applicable filters. Q2's CPU and p99 checks require six
  usable relative pairs. The exact rule treats all-zero observed effects as no move and flags nonzero effects with
  insufficient signed-rank coverage as inconclusive. A regressing guard still decides "do not adopt" or "worse".
Measurement scope: lane B reports carry measurementScope ("load+drain" from the 2026-12 harness change); a report
  without it measured load+drain+verification. A comparison whose runs differ in scope is refused ("scope mismatch").
Batch-1 rows (lane A, one message per dispatch) are printed as information rows (b1*), from the summary or, for older
  sessions, from samples.json. The effect-vector section prints, per cell, the complete (unconditioned) vector with the
  rounds per arm and the vector the --clean rule keeps, with the pair count under every rule.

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
    ("B", "durableScreenFail", "B durable screen failures", True, True),
    ("A", "b1AllocBytesPerMsg", "A alloc B/dispatch, batch 1 (info)", True, False),
    ("A", "b1CpuMicrosecondsPerMsg", "A CPU us/dispatch, batch 1 (info)", True, False),
]
# Binary guard metrics: metric -> the summary field whose False is a failure (review finding 1).
BINARY = {"screenFail": "screen", "durableScreenFail": "durableScreen"}
OPTIONAL = {"durableScreenFail"}  # may be absent from a whole (older) session: "not recorded", not missing coverage
LEGACY_SCOPE = "load+drain+verification"  # a lane B report without measurementScope
LANE_A_ROW = {"amqp10": "RabbitMQ.AMQP.Client-confirmed-raw-p16", "dekaf": "Dekaf-confirmed-raw-p16",
              "nats": "NATS.JetStream-confirmed-raw-p16"}
# Per-metric minimum effect for the exact rule: ("abs", value) or ("rel", fraction of the comparison arm's median).
MINIMUM = {"allocBytesPerMsg": ("abs", 25.0), "cpuMicrosecondsPerMsg": ("rel", 0.02), "messagesPerSecond": ("rel", 0.03),
           "p99": ("abs", 2.0), "b1AllocBytesPerMsg": ("abs", 25.0), "b1CpuMicrosecondsPerMsg": ("rel", 0.02)}
TRANSPORTS = ["amqp10", "dekaf", "nats"]
ARMS = ["n10-bcl", "n10-shared", "n11-bcl", "n11-shared", "ra-all", "ra-keep", "ra-keep-pubra"]
REFERENCE_ARMS = ("n10-shared", "n10-shared#2")  # the arm whose screen sets the lane B rate (matrix.py), and its copy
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
    if metric in BINARY:
        outcome = summary.get(BINARY[metric])
        return None if outcome is None else (0 if outcome else 1)
    return summary.get(metric)


def scope_of(summary, lane):
    """The measurement scope of a run: lane B reports without the field measured load+drain+verification."""
    if summary is None: return None
    return summary.get("measurementScope") or (LEGACY_SCOPE if lane == "B" else None)


def scope_error(d, arm, against, lane):
    """None, or why the runs of one comparison (both arms' rounds and the comparison arm's A/A) cannot be paired."""
    seen = {}  # arm -> {scope: runs}
    for a in (arm, against):
        runs = list((d["rounds"].get(a) or {}).values()) + (list((d.get("aa") or {}).get(a, {}).values()) if a == against else [])
        for summary in (x for x in runs if x is not None):
            per = seen.setdefault(a, {})
            per[scope_of(summary, lane)] = per.get(scope_of(summary, lane), 0) + 1
    scopes = {sc for per in seen.values() for sc in per}
    if len(scopes) <= 1: return None
    return "measurement scope differs: " + "; ".join(
        f"{a} " + ", ".join(f"{sc or 'unrecorded'} ({n} runs)" for sc, n in sorted(per.items(), key=lambda x: str(x[0])))
        for a, per in seen.items())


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
        # walSyncTimeShare was renamed walSyncTimeRatio (review finding 4: it is a ratio, not a share)
        "walSyncTimeRatio": disk["walSyncTimeRatio"] if "walSyncTimeRatio" in disk else disk.get("walSyncTimeShare"),
        # the durable capacity gate (review finding 2); None on reports before it
        "durableScreen": report.get("durableScreen"),
        "durableScreenStatus": report.get("durableScreenStatus"),
        "durableScreenReasons": report.get("durableScreenReasons"),
        "sustainableScreenReasons": report.get("sustainableScreenReasons"),
        "durableP99": (report.get("scheduledToBusinessCommitMs") or {}).get("p99"),
        "settlementP99": (report.get("scheduledToSettlementMs") or {}).get("p99"),
        "windowBusinessCommits": report.get("windowBusinessCommits"), "windowSettlements": report.get("windowSettlements"),
        "durableScreenBudgetMs": report.get("durableScreenBudgetMs"),
        "measurementScope": report.get("measurementScope") or LEGACY_SCOPE, "processScopes": report.get("processScopes"),
    }


def batch1_fields(samples, row):
    """Medians of the lane A batch-1 rows (one message per dispatch, 8192 B) of a samples.json, as matrix.summarize_a
    writes them since B8; {} when the run has no five batch-1 rows."""
    b1 = [r for r in samples if r.get("Library") == row and r.get("PayloadBytes") == 8192 and r.get("BatchSize") == 1]
    if len(b1) != 5: return {}
    med = statistics.median
    return {"b1AllocBytesPerMsg": med(r["AllocatedBytesPerOperation"] for r in b1),
            "b1CpuMicrosecondsPerMsg": med(r["CpuMicrosecondsPerOperation"] for r in b1),
            "b1MessagesPerSecond": med(r["MessagesPerSecond"] for r in b1),
            "b1RoundTripMs": med(r["MeanMilliseconds"] for r in b1)}


def enrich(out, e, field="summary"):
    """The entry's summary plus its run id and, for lane B, the report fields (keys already in the summary win)."""
    s = e.get(field)
    if s is None: return None
    s = dict(s, run=run_id(e["path"]))
    if e["lane"] == "B" and "producerCommitP99" not in s:
        p = local_path(out, e["path"])
        if p.exists(): s = dict(b_fields(json.loads(p.read_text())["report"]), **s)
    if e["lane"] == "B": s.setdefault("measurementScope", LEGACY_SCOPE)
    if e["lane"] == "A" and "b1AllocBytesPerMsg" not in s and e.get("transport") in LANE_A_ROW:  # sessions before B8
        p = local_path(out, e["path"]) / "samples.json"
        if p.exists(): s = dict(batch1_fields(json.loads(p.read_text()), LANE_A_ROW[e["transport"]]), **s)
    return s


def b_runs(out):
    """Every lane B run in runs.jsonl (all rates, phases and attempts) with its report fields, in sequence order."""
    rows = []
    for line in (Path(out) / "runs.jsonl").read_text().splitlines():
        e = json.loads(line)
        if e["lane"] != "B" or not e.get("raw"): continue
        rep = json.loads(local_path(out, e["path"]).read_text())["report"]
        row = dict(e["raw"], handlerRate=e["raw"].get("rate"))  # the summary's "rate" is the measured handler rate
        row.update(b_fields(rep))
        row.update(e, run=run_id(e["path"]), seq=int(run_id(e["path"])))  # the cell's offered rate, phase, arm, ...
        rows.append(row)
    return rows


def partial_report(report_path):
    """The harness's <report>.incomplete.json "report" object, or None when absent or unreadable."""
    p = Path(str(report_path) + ".incomplete.json")
    try:
        return json.loads(p.read_text())["report"] if p.is_file() else None
    except (OSError, ValueError, KeyError, TypeError):
        return None


def incomplete_outcome(exit_code, partial):
    """Why a lane B attempt left no report (PR 40 review, P1b): {"kind", "reason", ...} with kind
      overload        the harness's own workload deadline expired (partial report incompleteReason "workloadDeadline")
                      with measured messages unfinished after settlement had started: the arm did not carry the load.
                      It counts as a failed screen (sustainable and durable) and as reference capacity evidence.
      unresolved      a timeout that cannot be attributed: exit 124 (the outer `timeout` killed the process), a partial
                      report without incompleteReason (a harness before it: a deadline and a crash look the same), or a
                      deadline before any measured message settled (a stalled broker looks the same). It withholds a
                      positive verdict for the comparisons of its arm (and for every comparison when it is the reference).
      infrastructure  any other failure: the harness recorded incompleteReason "error" (a broker or database error, a
                      failed check), or there is no partial report (a process crash, or a failure before the workload).
                      It is a missing run, never a screen failure: coverage counts only usable pairs."""
    reason = (partial or {}).get("incompleteReason")
    if reason == "workloadDeadline":
        dl = partial.get("workloadDeadline") or {}
        settled, unfinished = dl.get("settled") or 0, dl.get("unfinished") or 0
        text = f"workload deadline ({dl.get('phase', '?')}, {dl.get('seconds', '?')} s): {unfinished} unfinished, {settled} settled"
        kind = "overload" if settled > 0 and unfinished > 0 else "unresolved"
        if kind == "unresolved": text += " (no settlement progress or nothing pending: not attributable to load)"
        return {"kind": kind, "reason": text, "deadline": dl}
    if reason is not None:
        return {"kind": "infrastructure", "reason": f"{partial.get('errorType') or 'error'}: {partial.get('error')}"}
    if exit_code == 124:
        return {"kind": "unresolved", "reason": "exit 124: killed by the outer timeout"}
    if partial is not None:
        return {"kind": "unresolved", "reason": f"partial report without incompleteReason (exit {exit_code}): {partial.get('error')}"}
    return {"kind": "infrastructure", "reason": f"exit {exit_code}, no report"}


def overload_summary(e, outcome):
    """The binary-screen summary of a final attempt the workload deadline ended (both screens failed, no numeric value)."""
    why = [outcome["reason"]]
    return {"screen": False, "durableScreen": False, "sustainableScreenReasons": why, "durableScreenReasons": why,
            "workloadDeadline": outcome.get("deadline"), "run": run_id(e["path"])}


def rate_search(session, t, rates):
    """(rate, why) for lane B of transport t: the rate the session accepted, or None and the reason none survived (PR 40
    review, P1a). A rate the session stepped down from (session.json stepDowns) is rejected even when it holds every
    round; rateSearch (matrix.py since the review) records the accepted rate or that the floor was reached."""
    rejected = sorted({d.get("fromRate") for d in session.get("stepDowns") or [] if d.get("transport") == t}, reverse=True)
    search = (session.get("rateSearch") or {}).get(t) or {}
    if search.get("outcome") == "no sustained rate":
        return None, f"no sustained rate at or above {search.get('floor')} (stepped down from {', '.join(map(str, rejected))})"
    surviving = sorted(r for r in rates if r not in rejected)
    if search.get("rate") is not None and search["rate"] in surviving: return search["rate"], None
    if surviving: return surviving[0], None  # lane B steps down only, so the last rate is the lowest
    if not rejected: return None, "no rounds"
    last = min(rejected)
    nxt = next((d.get("toRate") for d in session.get("stepDowns") or [] if d.get("transport") == t and d.get("fromRate") == last), None)
    return None, (f"stepped down from {', '.join(map(str, rejected))}; no rounds at {nxt} (session stopped or below the floor)")


def load(out):
    """data[lane][transport] = {"rate": r, "aa": {arm: {slot: summary}}, "rounds": {arm: {round: summary}}}; lane B also
    "screen_rounds"/"screen_aa" (binary outcomes), "unresolved" ({arm: {round: reason}}), "attempts" and, when no rate
    survived the rate search, rate None with "noRate" (the reason)."""
    out = Path(out)
    session = json.loads((out / "session.json").read_text()) if (out / "session.json").is_file() else {}
    history = session.get("provenanceForced", [])
    boundary = history[-1].get("throughRun") if history else 0
    finals = {}
    attempts = {}
    records = (line for line in (out / "runs.jsonl").read_text().splitlines() if line.strip())
    for seq, line in enumerate(records, 1):
        e = json.loads(line)
        if e["lane"] == "B" and (not e.get("final") or e.get("status") != "complete"
                                  or (e.get("gate") is not None and not e["gate"].get("clean"))):
            attempts.setdefault(e["transport"], []).append(e)
        if e.get("final") and e["lane"] in ("A", "B"):
            # A forced build change creates a new measurement segment. Keep earlier cells visible as missing
            # in the verdict, even when the resumed runner skipped those already completed cells.
            gate_ok = e.get("gate") is None or e["gate"].get("clean") is True
            eligible = boundary is not None and seq > boundary and (e["lane"] != "B" or gate_ok)
            raw = e.get("raw") or {}
            external_disturbance = raw.get("disturbed") or raw.get("checkpointsInWindow")
            e["screen_summary"] = (enrich(out, e, "raw") or enrich(out, e)
                                   if eligible and e["lane"] == "B" and not external_disturbance
                                   and e.get("status") != "incomplete" else None)
            e["unresolved"] = None
            if e["lane"] == "B" and e.get("status") == "incomplete" and boundary is not None and seq > boundary:
                # P1b: a final attempt that left no report. Overload behind a clean gate is a failed screen; an
                # unattributable timeout (or overload behind an unclean gate) withholds; infrastructure is a missing run.
                outcome = e.get("workload") or incomplete_outcome(e.get("exit"), partial_report(local_path(out, e["path"])))
                e["workload"] = outcome
                if outcome["kind"] == "overload" and gate_ok: e["screen_summary"] = overload_summary(e, outcome)
                elif outcome["kind"] == "overload": e["unresolved"] = outcome["reason"] + "; pre-run fsync gate not clean"
                elif outcome["kind"] == "unresolved": e["unresolved"] = outcome["reason"]
            e["summary"] = enrich(out, e) if eligible else None
            finals[e["key"]] = e
    data = {}
    for e in finals.values():
        lane, t = e["lane"], e["transport"]
        d = data.setdefault(lane, {}).setdefault(t, {"rates": set(), "cells": []})
        d["rates"].add(e["rate"]); d["cells"].append(e)
    for lane in data:
        for t, d in data[lane].items():
            rounds = [e for e in d["cells"] if e["phase"] == "round"]
            no_rate = None
            if lane == "B": rate, no_rate = rate_search(session, t, {e["rate"] for e in rounds})
            else: rate = min(e["rate"] for e in rounds) if rounds else None
            cells = [e for e in d["cells"] if e["rate"] == rate] if rate is not None else []
            aa, by_round, screen_aa, screen_rounds, unresolved = {}, {}, {}, {}, {}
            for e in cells:
                if e.get("unresolved") and e["phase"] in ("round", "aa"):
                    unresolved.setdefault(e["arm"], {})[f"{e['phase']}{e['slot']}"] = f"{run_id(e['path'])}: {e['unresolved']}"
                if e["phase"] == "aa":
                    aa.setdefault(e["arm"], {})[e["slot"]] = e["summary"]
                    screen_aa.setdefault(e["arm"], {})[e["slot"]] = e["screen_summary"]
                if e["phase"] == "round":
                    by_round.setdefault(e["arm"], {})[e["slot"]] = e["summary"]
                    screen_rounds.setdefault(e["arm"], {})[e["slot"]] = e["screen_summary"]
            data[lane][t] = {"rate": rate, "aa": aa, "rounds": by_round, "lane": lane, "provenanceBoundary": boundary}
            if lane == "B":
                data[lane][t].update(screen_aa=screen_aa, screen_rounds=screen_rounds, attempts=attempts.get(t, []),
                                     unresolved=unresolved, noRate=no_rate)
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
            "medianRelative": statistics.median(rel) if rel else None, "nRelative": len(rel),
            "aaMissing": aa1 is None or aa2 is None}


# ---------- the exact rule (review B7) ----------
def effects(d, arm, against, metric, lane="A", clean="none"):
    """Paired effects arm - against over the rounds, dropping lane B pairs with a disturbed run."""
    return paired(d, arm, against, metric, lane, clean)[0]


def paired(d, arm, against, metric, lane="A", clean="none"):
    """(effects, relative effects, dropped run ids) over the rounds."""
    rounds = d.get("screen_rounds", d["rounds"]) if metric in BINARY else d["rounds"]
    ra, rc = rounds.get(arm, {}), rounds.get(against, {})
    eff, rel, dropped = [], [], []
    for r in range(1, ROUNDS + 1):
        sa, sc = ra.get(r), rc.get(r)
        a, c = value(sa, metric), value(sc, metric)
        if a is None or c is None: continue
        if lane == "B" and metric not in BINARY:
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


MIN_PAIRS = next(n for n in range(1, 64) if min_signed_rank_p(n) <= ALPHA)  # 6 at alpha 0.05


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
    elif any(eff) and min_signed_rank_p(sum(e != 0 for e in eff)) > ALPHA: verdict = "inconclusive"
    else: verdict = "no move"
    return dict(s, effects=eff, median=s["hl"], noise=threshold, floor=floor, minimum=minimum, moves=moves,
                regresses=regresses, improves=moves and not regresses, verdict=verdict, dropped=dropped,
                medianRelative=statistics.median(rel) if rel else None, nRelative=len(rel), aaMissing=False)


def compare_binary(d, arm, against, metric):
    """A binary guard (review finding 1): failure counts over the matched rounds, never filtered, no noise floor. The
    candidate regresses when it fails in more matched rounds than the comparison arm."""
    rounds = d.get("screen_rounds", d["rounds"])
    ra, rc = rounds.get(arm, {}), rounds.get(against, {})
    pairs = [(value(ra.get(r), metric), value(rc.get(r), metric)) for r in range(1, ROUNDS + 1)]
    pairs = [(a, c) for a, c in pairs if a is not None and c is not None]
    unresolved = unresolved_timeouts(d, arm, against)
    if not pairs:
        return placeholder("inconclusive (unresolved timeout)", binary=True, failsArm=0, failsAgainst=0, unresolved=unresolved) \
            if unresolved else None
    fa, fc = sum(a for a, _ in pairs), sum(c for _, c in pairs)
    regresses = fa > fc
    verdict = ("REGRESSES (blocks)" if regresses else "inconclusive (unresolved timeout)" if unresolved
               else "fewer failures" if fa < fc else "no move")
    return {"binary": True, "n": len(pairs), "effects": [a - c for a, c in pairs], "failsArm": fa, "failsAgainst": fc,
            "median": fa - fc, "moves": fa != fc, "regresses": regresses, "improves": fa < fc, "verdict": verdict,
            "unresolved": unresolved, "dropped": [], "medianRelative": None, "aaMissing": False}


def unresolved_timeouts(d, arm, against):
    """Final attempts at the decision rate whose timeout could not be attributed (P1b), in either arm of a comparison or in
    the reference (whose screen sets the rate): ["arm slot run: reason"]."""
    found = d.get("unresolved") or {}
    arms = list(dict.fromkeys((arm, against) + REFERENCE_ARMS))
    return [f"{a} {slot} {why}" for a in arms for slot, why in sorted(found.get(a, {}).items())]


def recorded(data, metric):
    """Whether any run of the session (either lane, any transport, rounds or A/A) has a value for the metric."""
    return any(value(summary, metric) is not None for lane in data.values() for d in lane.values()
               for part in ("rounds", "aa") for per in d.get(f"screen_{part}", d.get(part, {})).values() for summary in per.values())


def placeholder(verdict, **kw):
    return dict({"verdict": verdict, "n": 0, "effects": [], "dropped": [], "moves": False, "regresses": False,
                 "improves": False, "medianRelative": None, "aaMissing": False}, **kw)


def analyze(data, rule="plan", clean="none"):
    res = {}
    absent = {metric for _, metric, _, _, _ in METRICS if metric in OPTIONAL and not recorded(data, metric)}
    for cid, arm, against, _ in COMPARISONS:
        for t in TRANSPORTS:
            for lane, metric, label, worse_high, guard in METRICS:
                key = (cid, t, k(lane, metric))
                d = data.get(lane, {}).get(t)
                if d and d.get("noRate"): res[key] = placeholder("no rate", reason=d["noRate"]); continue
                if metric in absent:
                    res[key] = placeholder("not recorded") if d else None; continue
                if not d: res[key] = None; continue
                err = scope_error(d, arm, against, lane)
                if err: res[key] = placeholder("scope mismatch", scopeError=err); continue
                if metric in BINARY: res[key] = compare_binary(d, arm, against, metric)
                elif rule == "exact": res[key] = compare_exact(d, arm, against, metric, worse_high, lane, clean)
                else: res[key] = compare(d, arm, against, metric, worse_high, lane, clean)
    return res


def k(lane, metric): return metric if lane == "A" else "B." + metric


def label_of(lane, metric):
    return next(label for l, m, label, _, _ in METRICS if (l, m) == (lane, metric))


def guard_regressions(res, cid, t):
    out = []
    arm, against = next((a, b) for c, a, b, _ in COMPARISONS if c == cid)
    for lane, metric, label, _, guard in METRICS:
        r = res.get((cid, t, k(lane, metric))) or {}
        if not (guard and r.get("regresses")): continue
        out.append(f"{label} ({arm} {r['failsArm']}/{r['n']}, {against} {r['failsAgainst']}/{r['n']} matched rounds)"
                   if r.get("binary") else label)
    return out


def coverage(res, cid, t, needed):
    """(problems, not recorded) for the (lane, metric) cells a question needs: each must have at least MIN_PAIRS
    usable pairs, one measurement scope and, unless optional and absent from the whole session, data."""
    problems, absent = [], []
    for lane, metric in needed:
        label, r = label_of(lane, metric), res.get((cid, t, k(lane, metric)))
        verdict = (r or {}).get("verdict")
        if r is None: problems.append(f"{label}: no data")
        elif verdict == "not recorded": absent.append(label)
        elif verdict == "no rate":
            text = f"lane {lane}: {r['reason']}"
            if text not in problems: problems.append(text)
        elif r.get("unresolved"): problems.append(f"{label}: unresolved terminal timeout ({'; '.join(r['unresolved'])})")
        elif verdict == "scope mismatch": problems.append(f"{label}: {r['scopeError']}")
        elif verdict == "refused": problems.append(f"{label}: refused (the clean rule filters on this metric)")
        elif r["n"] < MIN_PAIRS: problems.append(f"{label}: {r['n']} usable pair{'' if r['n'] == 1 else 's'} < {MIN_PAIRS}")
        elif verdict == "inconclusive": problems.append(f"{label}: too few nonzero effects for the exact rule")
    return problems, absent


def guards(): return [(lane, metric) for lane, metric, _, _, guard in METRICS if guard]


def pct(v, spec="+.1%"): return "n/a" if v is None else format(v, spec)


def q1(res, t, rule="plan"):
    """adopt | do not adopt | inconclusive. A guard regression decides "do not adopt"; otherwise a primary or guard
    below the coverage minimum (or without data, refused or of mixed scope) decides "inconclusive"."""
    needed = [("A", "allocBytesPerMsg")] + guards()
    problems, absent = coverage(res, "C1", t, needed)
    blocked = guard_regressions(res, "C1", t)
    r = res.get(("C1", t, "allocBytesPerMsg"))
    why = []
    primary_ok = None
    if r is not None and r.get("verdict") not in ("scope mismatch", "refused", "not recorded", "no rate"):
        saving = -r["median"]
        savings_positive = sum(1 for e in r["effects"] if e < 0)
        agrees = r["improves"] if rule == "exact" else savings_positive >= AGREE
        primary_ok = saving >= Q1_SAVING and saving > r["noise"] and agrees
        label = "HL" if rule == "exact" else "median"
        why.append(f"{label} saving {saving:.1f} B/msg (rule >= {Q1_SAVING:.0f}), noise {r['noise']:.1f}, {savings_positive}/{r['n']} pairs save")
        if rule == "exact": why.append("signed-rank p " + ("n/a" if r.get("p") is None else f"{r['p']:.3f}"))
    b1 = res.get(("C1", t, "b1AllocBytesPerMsg"))
    if b1 and b1.get("n"):
        why.append(f"scope: batch 100; batch 1 (info) {'HL' if rule == 'exact' else 'median'} saving {-b1['median']:.1f} B/dispatch over {b1['n']} pairs")
    if blocked: why.append("guard rails regress: " + ", ".join(blocked))
    if problems: why.append("coverage: " + "; ".join(problems))
    if absent: why.append("not recorded in this session: " + ", ".join(absent))
    if blocked: return "do not adopt", why
    covered_primary = not any(p.startswith(label_of("A", "allocBytesPerMsg")) for p in problems)
    if primary_ok is False and covered_primary: return "do not adopt", why
    if problems: return "inconclusive", why
    return ("adopt" if primary_ok else "do not adopt"), why


def q2(res, t):
    """at least as good | worse | undecided | inconclusive (see q1 for the order of the rules)."""
    inputs = [("A", "allocBytesPerMsg"), ("A", "cpuMicrosecondsPerMsg"), ("B", "cpuMicrosecondsPerMsg"), ("B", "p99")]
    problems, absent = coverage(res, "C5", t, inputs + [g for g in guards() if g not in inputs])
    alloc, cpu_a, cpu_b, p99 = (res.get(("C5", t, k(lane, m))) for lane, m in inputs)
    # Worse: a guard rail regresses, or the allocation regresses by the rule and beyond the 25 B/msg margin (a regression
    # inside the margin is what the margin allows; plan, Analysis, clarified 2026-12-09).
    regressed = guard_regressions(res, "C5", t)
    usable = lambda r: r is not None and r.get("verdict") not in ("scope mismatch", "refused", "not recorded", "no rate")
    if usable(alloc) and alloc["regresses"] and alloc["median"] > Q2_ALLOC: regressed.insert(0, "A alloc B/msg (primary)")
    checks = {}
    if usable(alloc):
        within = sum(1 for e in alloc["effects"] if e <= Q2_ALLOC)
        checks[f"A alloc <= +{Q2_ALLOC:.0f} B/msg in {within}/{alloc['n']} pairs"] = within >= AGREE
    for (lane, m), r, limit, name in ((inputs[1], cpu_a, Q2_CPU, "A CPU"), (inputs[2], cpu_b, Q2_CPU, "B CPU"), (inputs[3], p99, Q2_P99, "B p99")):
        rel = r.get("medianRelative") if usable(r) else None
        n_relative = r.get("nRelative", 0) if usable(r) else 0
        if usable(r) and n_relative < MIN_PAIRS and n_relative < r["n"]:
            problems.append(f"{label_of(lane, m)}: {n_relative} usable relative pairs < {MIN_PAIRS} (zero or missing reference values)")
        checks[f"{name} median {pct(rel)} (<= +{limit:.0%})"] = None if rel is None else rel <= limit
    why = [f"{text}: {'n/a' if ok is None else 'ok' if ok else 'no'}" for text, ok in checks.items()]
    if problems: why.append("coverage: " + "; ".join(problems))
    if absent: why.append("not recorded in this session: " + ", ".join(absent))
    if regressed: return "worse", why + ["regresses: " + ", ".join(regressed)]
    if problems or None in checks.values(): return "inconclusive", why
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
            if r.get("binary"):
                lines.append(f"| {t} | {label} | {binary_text(r)} | binary: no floor | - | - | {r['verdict']} |"); continue
            if r.get("verdict") in ("not recorded", "scope mismatch", "no rate"):
                lines.append(f"| {t} | {label} | - | - | - | - | {special_text(r)} |"); continue
            verdict = "REGRESSES" if r["regresses"] else "improves" if r["improves"] else "no move"
            rel = pct(r["medianRelative"])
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
            if r.get("binary"):
                lines.append(f"| {t} | {label} | {binary_text(r)} | binary: no interval | - | {r['effects'].count(1)}+/{r['effects'].count(-1)}- | "
                             f"- | no floor | any extra failure | {r['n']} | not filtered | - | {r['verdict']} |"); continue
            if r["verdict"] in ("not recorded", "scope mismatch", "no rate"):
                lines.append(f"| {t} | {label} |" + " - |" * 10 + f" {special_text(r)} |"); continue
            ci = (f"[{r['lo']:+.2f}, {r['hi']:+.2f}] {r['level']:.1%}" if r["level"] >= stats.MIN_LEVEL
                  else f"n too small ({r['level']:.1%})")
            rel = pct(r["medianRelative"])
            p = f"{r['p']:.3f}" if r["p"] is not None else "-"
            lines.append(f"| {t} | {label} | {r['hl']:+.2f} | {ci} | {p} | {r['pos']}+/{r['neg']}- | {r['min']:+.2f}..{r['max']:+.2f} | "
                         f"{r['floor']:.2f} | {r['minimum']:.2f} | {r['n']} | {', '.join(sorted(set(r['dropped']))) or '-'} | {rel} | {r['verdict']} |")
    return lines


def binary_text(r):
    if "failsArm" not in r: return special_text(r)
    return f"fails {r['failsArm']}/{r['n']} vs {r['failsAgainst']}/{r['n']}"


def special_text(r):
    if r["verdict"] == "not recorded": return "not recorded in this session"
    if r["verdict"] == "no rate": return f"no rate: {r['reason']}"
    if r["verdict"] == "scope mismatch": return f"refused: {r['scopeError']}"
    return r["verdict"]


def arm_rounds(d, arm, metric, lane, clean=None):
    """Rounds of an arm with a value (and, with clean, not disturbed)."""
    rounds = d.get("screen_rounds", d["rounds"]) if metric in BINARY else d["rounds"]
    return sum(1 for s in rounds.get(arm, {}).values()
               if value(s, metric) is not None and not (clean and lane == "B" and metric not in BINARY and disturbed(s, clean)))


def vector(effects, binary=False):
    return "[" + ", ".join(f"{e:+d}" if binary else f"{e:+.2f}" for e in effects) + "]"


def vector_rows(data, clean):
    """Complete (unconditioned) and filtered effect vectors per cell with the pair counts per arm and per rule
    (review H1 and first action 1: unconditioned effects first, exclusions as sensitivity)."""
    lines = ["| Comparison | Transport | Metric | Complete (unconditioned) | Filtered (rule " + clean + ") | Pairs per rule |",
             "| --- |" + " --- |" * 5]
    for cid, arm, against, _ in COMPARISONS:
        for t in TRANSPORTS:
            for lane, metric, label, _, _ in METRICS:
                d = data.get(lane, {}).get(t)
                if not d: continue
                binary = metric in BINARY
                full, _, _ = paired(d, arm, against, metric, lane, "none")
                if not full and not (arm_rounds(d, arm, metric, lane) or arm_rounds(d, against, metric, lane)): continue
                err = scope_error(d, arm, against, lane)
                complete = (f"all: n {len(full)} ({arm} {arm_rounds(d, arm, metric, lane)}, {against} {arm_rounds(d, against, metric, lane)}): "
                            f"{vector(full, binary)}")
                if err: filtered, per_rule = f"refused: {err}", "-"
                elif lane == "A": filtered, per_rule = "not filtered (lane A)", "-"
                elif binary: filtered, per_rule = "never filtered (binary guard)", "-"
                elif clean == "p99" and metric == "p99": filtered, per_rule = "refused (p99 rule on p99)", "-"
                else:
                    eff, _, dropped = paired(d, arm, against, metric, lane, clean)
                    filtered = (f"{clean}: n {len(eff)} ({arm} {arm_rounds(d, arm, metric, lane, clean)}, {against} "
                                f"{arm_rounds(d, against, metric, lane, clean)}): {vector(eff)}"
                                + (f"; dropped {', '.join(sorted(set(dropped)))}" if dropped else ""))
                    per_rule = " · ".join(f"{rule} {'-' if (rule == 'p99' and metric == 'p99') else len(paired(d, arm, against, metric, lane, rule)[0])}"
                                          for rule in ("none", "s2c", "screen", "p99", "wal"))
                lines.append(f"| {cid} | {t} | {label} | {complete} | {filtered} | {per_rule} |")
    return lines


def screen_rows(data):
    """Lane B screen outcomes at the final rate (rounds and A/A), never filtered, with the failure reasons where the
    report gives them (review H1, finding 2)."""
    lines = ["| Transport | Rate | Arm | Sustainable screen failures | Durable screen failures | Measurement scope |", "| --- |" + " --- |" * 5]
    failed = []
    for t in TRANSPORTS:
        d = data.get("B", {}).get(t)
        if not d: continue
        if d.get("noRate"): lines.append(f"| {t} | none | - | no rate: {d['noRate']} | - | - |"); continue
        rounds, aa = d.get("screen_rounds", d["rounds"]), d.get("screen_aa", d["aa"])
        for arm in sorted(set(rounds) | set(aa)):
            runs = [(f"round{r}", s) for r, s in sorted(rounds.get(arm, {}).items())] + \
                   [(f"aa{r}", s) for r, s in sorted(aa.get(arm, {}).items())]
            runs = [(slot, s) for slot, s in runs if s is not None]
            sus = [s for _, s in runs if s.get("screen") is not None]
            dur = [s for _, s in runs if s.get("durableScreen") is not None]
            scopes = sorted({scope_of(s, "B") for _, s in runs if not s.get("workloadDeadline")}) or ["-"]
            lines.append(f"| {t} | {d['rate']} | {arm} | {sum(1 for s in sus if s['screen'] is False)}/{len(sus)} | "
                         + (f"{sum(1 for s in dur if s['durableScreen'] is False)}/{len(dur)}" if dur else "not recorded")
                         + f" | {', '.join(scopes)} |")
            failed += [(t, arm, slot, s) for slot, s in runs if s.get("screen") is False or s.get("durableScreen") is False]
    unresolved = [(t, arm, why) for t, d in data.get("B", {}).items() for arm, per in sorted((d.get("unresolved") or {}).items())
                  for why in per.values()]
    if unresolved:
        lines += ["", "Unresolved terminal timeouts (withhold a positive verdict for the comparisons of the arm; for every "
                  "comparison when it is the reference):", ""]
        lines += [f"- {t} {arm}: {why}" for t, arm, why in unresolved]
    attempts = [e for d in data.get("B", {}).values() for e in d.get("attempts", [])]
    if attempts:
        lines += ["", "| Run | Cell | Attempt | Status | Final | Flags |", "| --- | --- | --- | --- | --- | --- |"]
        for e in attempts:
            flags = ", ".join(list(e.get("flags") or ()) + ([f"{e['workload']['kind']}: {e['workload']['reason']}"]
                                                           if e.get("workload") else [])) or "-"
            cell = e["key"].replace("|", " / ")
            lines.append(f"| {run_id(e['path'])} | {cell} | {e.get('attempt', '-')} | {e.get('status', '-')} | {e.get('final')} | {flags} |")
    if not failed: return lines
    lines += ["", "| Run | Transport | Arm | Slot | Sustainable | Durable | Durable p99 / settlement p99 ms | Reasons |", "| --- |" + " --- |" * 7]
    outcome = lambda v: "n/a" if v is None else "pass" if v else "FAIL"
    for t, arm, slot, s in failed:
        reasons = list(s.get("sustainableScreenReasons") or []) + list(s.get("durableScreenReasons") or [])
        if s.get("sustainableScreenReasons") is None and s.get("durableScreenReasons") is None: text = "not recorded"
        else: text = "; ".join(map(str, reasons)) or "-"
        lines.append(f"| {s.get('run', '-')} | {t} | {arm} | {slot} | {outcome(s.get('screen'))} | {outcome(s.get('durableScreen'))} | "
                     f"{'n/a' if s.get('durableP99') is None else format(s['durableP99'], '.1f')} / "
                     f"{'n/a' if s.get('settlementP99') is None else format(s['settlementP99'], '.1f')} | {text} |")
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
    rule_text += (f" Binary guards (screen failures, durable screen failures) block when the candidate fails in more matched "
                  f"rounds than its comparison arm. They use final eligible workload outcomes before numeric clean rules "
                  f"and have no noise floor. Q1 and Q2 need at least {MIN_PAIRS} usable pairs in every input and guard rail, "
                  "including relative pairs for Q2's relative checks.")
    lines = [f"# .NET 11 runtime-async results ({Path(out).name})", "", rule_text, ""]
    segments = {d.get("provenanceBoundary", 0) for lane in data.values() for d in lane.values()} - {0}
    if segments:
        boundary = next(iter(segments))
        lines += [("Forced provenance resume: earlier rounds are excluded. Decision data starts after ledger line "
                   f"{boundary}." if boundary is not None else
                   "Forced provenance resume without a recorded boundary. Decision data is unavailable."), ""]
    for lane in ("A", "B"):
        for t in TRANSPORTS:
            d = data.get(lane, {}).get(t)
            if d and d.get("noRate"): lines.append(f"- Lane {lane} {t}: no rate ({d['noRate']}); no lane B verdict input")
            elif d: lines.append(f"- Lane {lane} {t}: rate {d['rate']}, rounds per arm " +
                               ", ".join(f"{a} {len(v)}" for a, v in sorted(d['rounds'].items())))
    scopes = {t: sorted({scope_of(x, "B") for part in ("rounds", "aa") for per in d[part].values() for x in per.values() if x})
              for t, d in data.get("B", {}).items()}
    if scopes:
        lines.append("- Lane B measurement scope: " + "; ".join(f"{t} {', '.join(v)}" for t, v in scopes.items())
                     + (f" ({LEGACY_SCOPE}: reports without measurementScope)" if any(LEGACY_SCOPE in v for v in scopes.values()) else ""))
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
        tested = [r for r in res.values() if r and not r.get("binary") and r.get("verdict") not in ("refused", "not recorded", "scope mismatch", "no rate", None)]
        testable = [r for r in tested if r["verdict"] != "inconclusive" and any(r["effects"])]
        moved = [r for r in tested if r["moves"]]
        lines += ["## Multiplicity", "",
                  f"{len(tested)} cells, {len(testable)} with enough pairs for p <= {ALPHA}, {len(moved)} move. "
                  f"At p <= {ALPHA} alone about {ALPHA * len(testable):.1f} false positives would be expected among the testable "
                  "cells; the minimum-effect gate carries the rest of the control.", "",
                  "## A/A pairs (diagnostic only)", ""] + aa_rows(data, clean) + [""]
    micro = micro_table(out)
    if micro: lines += ["## Lane C (explains, decides nothing)", ""] + micro + [""]
    if data.get("B"):
        lines += ["## Lane B screen outcomes (final rate, rounds and A/A; never filtered)", ""] + screen_rows(data) + [""]
    lines += ["## Effect vectors (complete and filtered, with pair counts)", "",
              "Complete = every round where both arms have the value; the counts in brackets are the rounds per arm. Filtered = "
              f"the pairs the rule {clean} keeps (lane B only). Pairs per rule = the lane B pair count under each clean rule.", ""]
    lines += vector_rows(data, clean) + [""]
    return "\n".join(lines)


def in_git_work_tree(path):
    try:
        p = subprocess.run(["git", "-C", str(path), "rev-parse", "--is-inside-work-tree"], capture_output=True, text=True)
        return p.returncode == 0 and p.stdout.strip() == "true"
    except OSError:
        return False


def synthetic_session(durable=False):
    """A clean synthetic session (every arm, transport and lane; seven rounds and two A/A slots; unique run ids) in
    which Q1 adopts and Q2 says at least as good under both rules. The self-test and test_verdicts.py derive the
    review's failure cases from it (finding 1)."""
    base = {"n10-bcl": 400, "n10-shared": 300, "n11-bcl": 400, "n11-shared": 300, "ra-all": 500, "ra-keep": 300, "ra-keep-pubra": 310}
    seq = iter(range(1, 10000))

    def run(lane, arm, r):
        x = {"allocBytesPerMsg": base[arm] + r % 3, "cpuMicrosecondsPerMsg": 10.0 + (r % 2) * 0.05, "messagesPerSecond": 5000.0 + r,
             "run": f"{next(seq):04d}"}
        if lane == "A": x.update(b1AllocBytesPerMsg=base[arm] / 10 + r % 2, b1CpuMicrosecondsPerMsg=50.0 + (r % 3) * 0.1)
        else:
            x.update(p99=20.0 + (r % 3) * 0.1, gen0=3, pauseMs=5.0 + (r % 2) * 0.01, screen=True, producerCommitP99=5.0, dropped=0)
            if durable: x["durableScreen"] = True
        return x

    return {lane: {t: {"rate": 3000, "lane": lane, "aa": {a: {i: run(lane, a, i) for i in (1, 2)} for a in ARMS},
                       "rounds": {a: {r: run(lane, a, r) for r in range(1, ROUNDS + 1)} for a in ARMS}} for t in TRANSPORTS}
            for lane in ("A", "B")}


def self_test():
    """Synthetic data for the plan rule, the real NATS CPU vectors for the exact rule, and the review's verdict cases
    (finding 1): seven newly failed screens, no lane B, sparse lane B, a zero reference p99, the durable screen and a
    measurement-scope mismatch."""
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

    # The review's verdict cases, under both rules.
    for rule, clean in (("plan", "none"), ("exact", "s2c")):
        def answers(data, t="amqp10"):
            res = analyze(data, rule, clean)
            report("self-test", data, res, rule, clean)  # renders without an exception
            return q1(res, t, rule)[0], q2(res, t)[0], res
        assert answers(synthetic_session())[:2] == ("adopt", "at least as good"), (rule, answers(synthetic_session())[:2])
        # 1. seven newly failed screens with a fail/pass A/A of the control (noise 1 for a 0/1 metric): blocks
        data = synthetic_session()
        data["B"]["amqp10"]["aa"]["n11-bcl"][1]["screen"] = False
        for x in data["B"]["amqp10"]["rounds"]["n11-shared"].values(): x["screen"] = False
        assert answers(data)[0] == "do not adopt", (rule, "seven failed screens")
        # one extra failure blocks as well; equal counts do not
        data = synthetic_session(); data["B"]["amqp10"]["rounds"]["n11-shared"][4]["screen"] = False
        assert answers(data)[0] == "do not adopt", (rule, "one extra failure")
        data["B"]["amqp10"]["rounds"]["n11-bcl"][6]["screen"] = False
        assert answers(data)[0] == "adopt", (rule, "equal failures")
        # 2. no lane B
        data = synthetic_session(); del data["B"]
        assert answers(data)[:2] == ("inconclusive", "inconclusive"), (rule, "no lane B")
        # 3. sparse lane B: six lane A pairs, one lane B pair
        data = synthetic_session()
        for t in TRANSPORTS:
            for per in data["A"][t]["rounds"].values(): per.pop(7)
            for per in data["B"][t]["rounds"].values():
                for i in range(2, 8): per.pop(i)
        assert answers(data)[:2] == ("inconclusive", "inconclusive"), (rule, "sparse lane B")
        # 4. zero reference p99 (both arms of C5): the relative check is n/a, no exception
        data = synthetic_session()
        for arm in ("ra-keep", "ra-keep-pubra"):
            for x in data["B"]["amqp10"]["rounds"][arm].values(): x["p99"] = 0.0
        _, verdict, res = answers(data)
        assert verdict == "inconclusive" and any("n/a" in w for w in q2(res, "amqp10")[1]), (rule, "zero p99")
        # 5. durable screen: not recorded in the session -> reported, not missing; recorded -> a failure blocks
        _, _, res = answers(synthetic_session())
        assert res[("C1", "amqp10", "B.durableScreenFail")]["verdict"] == "not recorded"
        data = synthetic_session(durable=True); data["B"]["amqp10"]["rounds"]["n11-shared"][2]["durableScreen"] = False
        assert answers(data)[0] == "do not adopt", (rule, "durable failure")
        # 6. a comparison whose runs differ in measurement scope is refused
        data = synthetic_session()
        for x in data["B"]["amqp10"]["rounds"]["n11-shared"].values(): x["measurementScope"] = "load+drain"
        assert answers(data)[0] == "inconclusive", (rule, "scope")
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
