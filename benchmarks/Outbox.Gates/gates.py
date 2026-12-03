#!/usr/bin/env python3
"""Measures the changes that wait for a decision and says, per plan item, whether its gate was met.

  gates.py run OUTPUT --head-comparisons DLL --base-comparisons DLL --head-tuning DLL [--rounds 10] [--steps a,b]
  gates.py report RESULTS OUTPUT_MD [--host-class shared|dedicated|bare-metal] [--bdn DIR]
  gates.py experiments OUTPUT_MD --e3-base DIR --e3 DIR [--e3-batch DIR]
  gates.py pending

run: every round measures each arm of each step once, in its own process, and the order of the arms turns with the
round, so A and B are interleaved and a slow minute of the host lands on both. Builds happen before, never during.
report: exit 0 when every gate could be judged (met or not), 2 when a measurement is missing or failed.
experiments: duplicates after a broker stall (E3), this build against the base commit.
pending: says whether STEPS and CHECKS hold anything, so the workflow can skip a run that would measure nothing.

The rule: A and B interleaved, at least five rounds, and the ratio of B to A judged round by round. A difference is
shown when B is ahead in every round and the median of the per-round ratios is at least what the host class can show:
5% on shared vCPUs, 3% on dedicated cores, 1% on tuned bare metal. Pairing cancels what the host does over time: a slow
minute lands on both arms of a round and leaves their ratio alone. It does not cancel a process that lands in a speed mode
of its own (each arm runs in its own process, and the mode belongs to that process), so such a round moves the ratio as
much as a real difference would. A check can allow a share of the rounds behind (ahead_share; 0.9 is nine of ten,
and still every round of five): on the hosted runner one lane lost one or two rounds of ten in most runs to a single
slow or fast sample while its median gain was 7% to 19%. Arms that are not measured in pairs (BenchmarkDotNet
launches) keep the older rule: ranges that do not overlap, and a gap between the ranges (between
the nearest samples of the two arms) of at least the threshold. Absolute times are never judged: a plan's absolute
targets were read on another machine. Standard library only.
"""
import argparse
import csv
import json
import math
import os
import re
import shutil
import statistics
import subprocess
import sys
import time
from collections import namedtuple
from pathlib import Path

HOST_CLASSES = {"shared": 0.05, "dedicated": 0.03, "bare-metal": 0.01}
MIN_SAMPLES = 5
ALLOCATION_TOLERANCE = 0.01
# The items below come from decision O-3, recorded in that README section; the items of 2026-11-11 were decided on 2026-11-12.
PLAN = "benchmarks/Outbox.Comparisons/README.md, What counts as overtaken (decision O-3)"
DEFAULT_CONNECTION = "Host=127.0.0.1;Port=55432;Database=outbox_compare;Username=postgres;Password=outbox_compare"

# ---- What one round runs. An arm is one process: a build ("base" or "head") and, where the lane can filter, one row.
#   Step("process", "comparisons", ["--process", "--iterations", "40"], "process", [Arm("base", None), Arm("head", None)])
# harness is "comparisons" or "tuning"; lane is the folder the harness writes its samples.json into; delayed=True runs the
# step through delay_proxy.py.
Arm = namedtuple("Arm", "build row")
Step = namedtuple("Step", "name harness args lane arms delayed", defaults=(False,))
# Decision O-3: each default Princz row against each Wolverine target of its lane, all on this build, one row per process.
# MarkProcessed is the completion default again (since 0.1.1; 0.1.0 briefly defaulted to DeleteMessage). "Princz" (storage
# step) and "PrinczDispatcher-p16" (endtoend step: the shipped defaults, parallelism 16, four channels, MarkProcessed) are the
# default rows, and their checks are the required ones of O3-complete and O3-endtoend; "Princz" is also the required O3-read row.
# "Princz-delete" and "PrinczDispatcher-p16-delete" pin OutboxCompletion.DeleteMessage, the opt-in: still measured, their
# complete and endtoend checks are supporting and decide nothing.
# The by-design rows (*-asynccommit, Wolverine-native-store-batch, end to end at batch 1 against Wolverine-native,
# -native-asynccommit and -native-confirmed) are not targets, so they are not measured here.
STEPS = [
    Step("producer", "comparisons", ["--iterations", "20"], "producer",
         [Arm("head", "PrinczArray"), Arm("head", "Princz"), Arm("head", "Wolverine"), Arm("head", "Wolverine-native-publish"),
          Arm("head", "Wolverine-native-publish-batched")]),
    Step("storage", "comparisons", ["--storage", "--iterations", "10"], "", [Arm("head", "Princz"), Arm("head", "Princz-delete"), Arm("head", "Princz-deleteinline"), Arm("head", "Princz-readbuffer"), Arm("head", "Wolverine")]),
    Step("endtoend", "comparisons", ["--broker", "--iterations", "10"], "endtoend",
         [Arm("head", "PrinczDispatcher-p16-delete"), Arm("head", "PrinczDispatcher-p16"), Arm("head", "Wolverine-native-pass")]),
    Step("inbox", "comparisons", ["--inbox", "--iterations", "20"], "", [Arm("head", "Princz-repository"), Arm("head", "Wolverine-store")], delayed=True),
]

# ---- What decides an item. A cell is (step, build, lane, row, payload bytes, batch); payload None takes the lane's only one.
# A BenchmarkDotNet cell is ("bdn", job, method).
#   Check("B1", "Process lane, 512 B: this build against the base commit", "rate", "faster",
#         ("process", "base", "process", "Princz", 512, 100), ("process", "head", "process", "Princz", 512, 100))
# rule: faster (B must beat A), not_slower (B must not lose to A), alloc_not_above (lowest samples).
# ahead_share: the share of rounds a faster check needs B ahead in; 1.0 is every round.
Check = namedtuple("Check", "item text metric rule a b required min_gain ahead_share", defaults=(True, 0.0, 1.0))

# The items of plan 2026-11-11 (B1, C1, C2, E1, A1, A2) were decided on 2026-11-12: docs/performance/decision-gates-2026-11-12.md
# has the runs and the decisions, and this file's history has their steps and checks. An undecided change adds its item here,
# its arms to STEPS and its checks to CHECKS.
ITEMS = {
    "O3-producer": "Saving: PrinczArray (the default writer) past Wolverine, Wolverine-native-publish and -publish-batched",
    "O3-read": "Reading: Princz past Wolverine",
    "O3-complete": "Completing: Princz (MarkProcessed, the default) past Wolverine",
    "O3-endtoend": "End to end: PrinczDispatcher-p16 (the shipped defaults) past Wolverine-native-pass",
    "O3-inbox": "Inbox, delayed database: Princz-repository past Wolverine-store",
    "O1": "Opt-in DeleteInline completion past Wolverine",
    "R3": "Read Buffer Size 64 KiB on the dispatch source (decision O-5)",
}
_CELLS = [(payload, batch) for payload in (512, 8192) for batch in (1, 100)]


def _past(item, step, lane, target, row, payload, batch, required=True):
    """B (head's Princz row) faster than A (head's Wolverine target) in the same rounds, nine rounds of ten."""
    where = f"{payload} B x {batch}" if payload else lane
    return Check(item, f"{where}: {row} past {target}", "rate", "faster", (step, "head", lane, target, payload, batch),
                 (step, "head", lane, row, payload, batch), required, ahead_share=0.9)


CHECKS = (
    [_past("O3-producer", "producer", "producer", target, "PrinczArray", p, b)
     for target in ("Wolverine", "Wolverine-native-publish", "Wolverine-native-publish-batched") for p, b in _CELLS]
    + [_past("O3-producer", "producer", "producer", "Wolverine", "Princz", p, b, required=False) for p, b in _CELLS]
    + [_past("O3-read", "storage", "read", "Wolverine", "Princz", p, b) for p, b in _CELLS]
    + [_past("O3-complete", "storage", "complete", "Wolverine", "Princz", p, b) for p, b in _CELLS]
    + [_past("O3-complete", "storage", "complete", "Wolverine", "Princz-delete", p, b, required=False) for p, b in _CELLS]
    + [_past("O1", "storage", "complete", "Wolverine", "Princz-deleteinline", p, b) for p, b in _CELLS]
    # At 8 KiB DeleteInline marks the rows processed (they are above its 2,000-byte limit), which is what the default does at
    # every size, so the two should tie there. This keeps the O1 question (does DeleteInline beat the default at 8 KiB) against
    # the default row, "Princz" (MarkProcessed); while 0.1.0 defaulted to DeleteMessage the default row was "Princz-delete".
    # Supporting: O1's required rule is against Wolverine.
    + [Check("O1", f"Complete 8192 B x {b}: Princz-deleteinline faster than Princz (the default)", "rate", "faster",
             ("storage", "head", "complete", "Princz", 8192, b), ("storage", "head", "complete", "Princz-deleteinline", 8192, b),
             required=False, ahead_share=0.9) for b in (1, 100)]
    + [_past("O3-read", "storage", "read", "Wolverine", "Princz-readbuffer", 8192, b, required=False) for b in (1, 100)]
    + [_past("O3-endtoend", "endtoend", "endtoend", "Wolverine-native-pass", "PrinczDispatcher-p16", p, b) for p, b in _CELLS]
    + [_past("O3-endtoend", "endtoend", "endtoend", "Wolverine-native-pass", "PrinczDispatcher-p16-delete", p, b, required=False) for p, b in _CELLS]
    + [_past("O3-inbox", "inbox", lane, "Wolverine-store", "Princz-repository", None, 1) for lane in ("inbox-first", "inbox-duplicate")]
    # The larger buffer must earn its place where a payload outgrows the default 8 KiB buffer, and cost nothing at 512 B.
    + [Check("R3", f"Read 8192 B x {b}: Princz-readbuffer faster than Princz", "rate", "faster", ("storage", "head", "read", "Princz", 8192, b),
             ("storage", "head", "read", "Princz-readbuffer", 8192, b), ahead_share=0.9) for b in (1, 100)]
    + [Check("R3", f"Read 512 B x {b}: Princz-readbuffer not slower than Princz", "rate", "not_slower", ("storage", "head", "read", "Princz", 512, b),
             ("storage", "head", "read", "Princz-readbuffer", 512, b)) for b in (1, 100)]
    + [Check("R3", f"Read 8192 B x {b}: allocation not above Princz", "alloc", "alloc_not_above", ("storage", "head", "read", "Princz", 8192, b),
             ("storage", "head", "read", "Princz-readbuffer", 8192, b), required=False) for b in (1, 100)]
)

MET, NOT_SHOWN, WORSE, UNCLEAR, MISSING = "met", "not shown", "worse", "unclear", "not measured"
HIGHER_IS_BETTER = {"rate": True, "time": False, "alloc": False, "ns": False}
UNITS = {"rate": ("msg/s", 0), "time": ("ms", 3), "alloc": ("B", 0), "ns": ("ns per batch", 0)}
Verdict = namedtuple("Verdict", "state text a b")


# ---------------------------------------------------------------------------------------------------------- judging
def spread(values):
    """The noise floor of one arm: how far its repeated runs lie apart, relative to their median."""
    middle = statistics.median(values)
    return (max(values) - min(values)) / middle if middle else 0.0


def judge(check, a, b, threshold, paired=True):
    """a and b map a round (or launch) to one value. Returns a Verdict.

    paired: both arms were measured in the same rounds, so each round gives one ratio of B to A and the ratios are judged.
    A slow minute of the host lands on both arms of a round and leaves their ratio alone, where it widens both ranges. A
    process that lands in a speed mode of its own is not cancelled: only its arm carries it, so it moves that round's ratio.
    Not paired (BenchmarkDotNet launches, E12 repetitions): the arms' ranges are judged.
    """
    if check.rule == "alloc_not_above":
        if len(a) < MIN_SAMPLES or len(b) < MIN_SAMPLES:
            return Verdict(MISSING, f"{len(a)} and {len(b)} samples, {MIN_SAMPLES} each are needed", a, b)
        low_a, low_b = min(a.values()), min(b.values())
        ok = low_b <= low_a * (1 + ALLOCATION_TOLERANCE)
        return Verdict(MET if ok else WORSE, f"lowest sample {low_b:,.0f} B against {low_a:,.0f} B ({low_b / low_a - 1:+.1%})" if low_a else f"lowest sample {low_b:,.0f} B", a, b)
    return (_judge_rounds if paired else _judge_ranges)(check, a, b, threshold)


def _judge_rounds(check, a, b, threshold):
    """The rule for arms measured in the same rounds: every round's ratio on one side, and their median large enough."""
    rounds = sorted(a.keys() & b.keys())
    minimum = 10 if check.item == "O1" else MIN_SAMPLES
    if len(rounds) < minimum:
        return Verdict(MISSING, f"{len(rounds)} rounds measured both arms, {minimum} are needed", a, b)
    sign = 1 if HIGHER_IS_BETTER[check.metric] else -1
    # Per round, how much better B was than A: more messages per second, or less time.
    gains = [(b[r] / a[r] - 1) * sign for r in rounds]
    middle, ahead, behind = statistics.median(gains), sum(1 for g in gains if g > 0), sum(1 for g in gains if g < 0)
    need = max(threshold, check.min_gain)
    facts = (f"B {'better' if middle >= 0 else 'worse'} by {abs(middle):.1%} (median of the rounds, {min(gains):+.1%} to {max(gains):+.1%}), "
             f"ahead in {ahead} of {len(gains)} rounds, needs {need:.1%}")
    # 0.9 of ten rounds is nine; of five it is still five. The same share decides a loss, so one round in which a fast
    # process put B ahead does not keep a loss.
    rounds_needed = math.ceil(check.ahead_share * len(gains) - 1e-9)
    if behind >= rounds_needed and -middle >= threshold:
        often = "every round" if behind == len(gains) else f"enough rounds ({rounds_needed} are needed)"
        return Verdict(WORSE, f"B is behind in {often}: {facts}", a, b)
    if check.rule == "not_slower":
        # Level means within what the host can tell apart. A larger loss that not every round shows is neither level nor lost.
        if -middle >= threshold:
            return Verdict(UNCLEAR, f"B is behind by more than this host calls level, but not in every round: {facts}", a, b)
        return Verdict(MET, f"{'ahead in every round' if ahead == len(gains) and middle >= threshold else 'ahead' if middle >= threshold else 'level'}: {facts}", a, b)
    often = "ahead in every round" if ahead == len(gains) else f"ahead in enough rounds ({rounds_needed} are needed)"
    if ahead >= rounds_needed and middle >= need:
        return Verdict(MET, f"{often}: {facts}", a, b)
    if ahead >= rounds_needed:
        return Verdict(NOT_SHOWN, f"{often}, but the gain is below what is needed: {facts}", a, b)
    if rounds_needed < len(gains):
        return Verdict(NOT_SHOWN, f"ahead in too few rounds ({rounds_needed} are needed): {facts}", a, b)
    return Verdict(NOT_SHOWN, f"not ahead in every round: {facts}", a, b)


def _judge_ranges(check, a, b, threshold):
    """The rule for arms not measured in pairs: ranges that do not overlap, and a gap between them of at least the threshold.

    The gap lies between the nearest samples of the two arms, so the width of the ranges counts once, in that gap, and not
    again as a floor that the median gain must also clear.
    """
    if len(a) < MIN_SAMPLES or len(b) < MIN_SAMPLES:
        return Verdict(MISSING, f"{len(a)} and {len(b)} samples, {MIN_SAMPLES} each are needed", a, b)
    av, bv = list(a.values()), list(b.values())
    higher = HIGHER_IS_BETTER[check.metric]
    change = statistics.median(bv) / statistics.median(av) - 1
    gain = change if higher else -change
    ahead = min(bv) > max(av) if higher else max(bv) < min(av)
    behind = max(bv) < min(av) if higher else min(bv) > max(av)
    # How much better B's worst sample is than A's best one (ahead), or how much worse B's best is than A's worst (behind).
    if ahead:
        gap = (min(bv) / max(av) if higher else min(av) / max(bv)) - 1
    elif behind:
        gap = (min(av) / max(bv) if higher else min(bv) / max(av)) - 1
    else:
        gap = 0.0
    need = max(threshold, check.min_gain)
    apart = f", ranges {gap:.1%} apart" if ahead or behind else ""
    facts = f"B {'better' if gain >= 0 else 'worse'} by {abs(gain):.1%} (medians){apart}, needs {need:.1%}"
    if behind and gap >= threshold:
        return Verdict(WORSE, f"B is behind, ranges apart: {facts}", a, b)
    if check.rule == "not_slower":
        if -gain >= threshold:
            why = "the ranges are apart by less than the threshold" if behind else "the ranges overlap"
            return Verdict(UNCLEAR, f"B is behind by more than this host calls level, but {why}: {facts}", a, b)
        return Verdict(MET, f"{'ahead, ranges apart' if ahead and gap >= threshold else 'ahead' if gain >= threshold else 'level'}: {facts}", a, b)
    if ahead and gap >= need:
        return Verdict(MET, f"ahead, ranges apart: {facts}", a, b)
    if ahead:
        return Verdict(NOT_SHOWN, f"ahead, ranges apart, but the gain is below what is needed: {facts}", a, b)
    if behind:
        return Verdict(NOT_SHOWN, f"behind, ranges apart, but by less than the threshold: {facts}", a, b)
    return Verdict(NOT_SHOWN, f"ranges overlap: {facts}", a, b)


def item_verdict(verdicts):
    """verdicts: [(Check, Verdict)] of one item."""
    required = [v for c, v in verdicts if c.required]
    if any(v.state == MISSING for v in required):
        return "not measured"
    if any(v.state == WORSE for v in required):
        return "worse"
    if all(v.state == MET for v in required):
        return "gate met"
    return "gate not met"


# ---------------------------------------------------------------------------------------------------------- loading
def _first(row, *names):
    for name in names:
        if name in row:
            return row[name]
    raise KeyError(names[0])


def load_rounds(root):
    """Returns ({(step, build, lane, row, payload, batch): {metric: {round: value}}}, [failed runs])."""
    cells, failures = {}, []
    for run_file in sorted(Path(root).glob("rounds/*/round-*/*/run.json")):
        run = json.loads(run_file.read_text(encoding="utf-8"))
        arm_dir = run_file.parent
        step, round_number = arm_dir.parent.parent.name, int(arm_dir.parent.name.split("-")[1])
        if run["exit"] != 0:
            failures.append(f"{step} round {round_number} {arm_dir.name}: exit {run['exit']}. {run.get('tail', '')}".strip())
            continue
        for samples_file in sorted(arm_dir.glob("**/samples.json")):
            for row in json.loads(samples_file.read_text(encoding="utf-8")):
                key = (step, run["build"], samples_file.parent.name, _first(row, "Library", "name"), _first(row, "PayloadBytes", "payloadBytes"), _first(row, "BatchSize", "batch"))
                cell = cells.setdefault(key, {"rate": {}, "time": {}, "alloc": {}})
                cell["rate"][round_number] = _first(row, "MessagesPerSecond", "messagesPerSecond")
                cell["time"][round_number] = _first(row, "MeanMilliseconds", "dispatchMilliseconds")
                cell["alloc"][round_number] = _first(row, "AllocatedBytesPerOperation", "allocatedBytesPerMessage")
    return cells, failures


def load_bdn(directory):
    """Returns ({("bdn", job, method): {"ns": {sample: median ns per operation}, "paired": bool}}, [failed benchmarks]).

    A benchmark whose parameters carry Round=N (OUTBOX_GATES_ROUNDS) is round N of its job: its samples are keyed by the
    round and gathered across the benchmark entries of the same job and method, and "paired" is True. Otherwise a sample
    is a launch (LaunchIndex) and "paired" is False.
    """
    cells, failures = {}, []
    # BenchmarkDotNet keeps the benchmark process's output in its own log; the first crash line says what failed.
    logs = sorted(Path(directory).glob("*.log")) + [Path(str(directory).rstrip("/") + ".log")] if directory else []
    logs = [log for log in logs if log.is_file()]
    crash = next((line.strip()[:400] for log in logs for line in log.read_text(encoding="utf-8", errors="replace").splitlines() if "Unhandled exception" in line), "")
    for report in sorted(Path(directory).glob("**/*-report-full.json")) if directory else []:
        for benchmark in json.loads(report.read_text(encoding="utf-8"))["Benchmarks"]:
            job = re.search(r": (\w+)", benchmark["DisplayInfo"])
            key = ("bdn", job.group(1) if job else "?", benchmark["Method"])
            round_number = re.search(r"(?:^|[&,])\s*Round=(\d+)", benchmark.get("Parameters") or "")
            if not benchmark.get("Statistics"):
                where = f" round {round_number.group(1)}" if round_number else ""
                failures.append(f"BenchmarkDotNet {key[2]} ({key[1]}){where} produced no result: its process failed. {crash}".strip())
                continue
            launches = {}
            for m in benchmark["Measurements"]:
                if m["IterationMode"] == "Workload" and m["IterationStage"] == "Result":
                    launches.setdefault(m["LaunchIndex"], []).append(m["Nanoseconds"] / m["Operations"])
            if round_number:
                cell = cells.setdefault(key, {"ns": {}, "paired": True})
                cell["ns"][int(round_number.group(1))] = statistics.median(v for values in launches.values() for v in values)
            else:
                cells[key] = {"ns": {launch: statistics.median(values) for launch, values in launches.items()}, "paired": False}
    return cells, failures


def samples_of(cells, key, metric):
    if key[0] != "bdn" and key[4] is None:
        matches = [k for k in cells if k[:4] == key[:4] and k[5] == key[5]]
        key = matches[0] if len(matches) == 1 else key
    return cells.get(key, {}).get(metric, {})


# ---------------------------------------------------------------------------------------------------------- report
def describe(values, metric):
    if not values:
        return "no samples"
    unit, digits = UNITS[metric]
    v = list(values.values())
    return f"{statistics.median(v):,.{digits}f} {unit} ({min(v):,.{digits}f} to {max(v):,.{digits}f}, n={len(v)})"


def cell_name(key):
    if key[0] == "bdn":
        return f"{key[2]} ({key[1]})"
    return f"{key[3]} ({key[1]})"


def render(results, failures, host, bdn_table, read_split, noise):
    threshold = HOST_CLASSES[host["class"]]
    lines = ["# Decision gates", "",
             f"Plan: `{PLAN}`. Host class `{host['class']}`: a difference below {threshold:.0%} is not trusted here. "
             f"Rounds: {host.get('rounds', '?')}, base and pull request measured in turns. {host.get('cpu', '')}".strip(), "",
             "Read B against A round by round, not the absolute numbers. **gate met**: every required check passed, the change earned its place. "
             "**worse**: a required check lost in every round (or nine of ten, where the check allows it).**gate not met**: no harm shown and no gain shown, on this host. "
             "**not measured**: a measurement is missing or failed.", ""]
    if not ITEMS:
        lines += ["Nothing waits for a decision: `ITEMS` and `CHECKS` in `gates.py` are empty.", ""]
    lines += ["| Item | Change | Verdict | Why |", "| --- | --- | --- | --- |"] if ITEMS else []
    for item, title in ITEMS.items():
        verdicts = [(c, v) for c, v in results if c.item == item]
        verdict = item_verdict(verdicts)
        required = [(c, v) for c, v in verdicts if c.required]
        blocking = [f"{c.text}: {v.state}" for c, v in required if v.state != MET]
        why = f"{len(required) - len(blocking)} of {len(required)} required checks passed" + (f". First open one: {blocking[0]}" if blocking else "")
        lines.append(f"| {item} | {title} | **{verdict}** | {why} |")
    lines.append("")
    if failures:
        lines += ["**Failed measurements:**", ""] + [f"- {f}" for f in failures] + [""]
    for item, title in ITEMS.items():
        lines += [f"## {item}: {title}", "", "| Check | A | B | Result |", "| --- | --- | --- | --- |"]
        for c, v in results:
            if c.item != item:
                continue
            metric = c.metric
            lines.append(f"| {c.text}{'' if c.required else ' (supporting)'} | {cell_name(c.a)}: {describe(v.a, metric)} | "
                         f"{cell_name(c.b)}: {describe(v.b, metric)} | **{v.state}**: {v.text} |")
        lines.append("")
    if bdn_table:
        lines += ["## BenchmarkDotNet: base and head in one session", "",
                  "Ratio is head against base; the Mann-Whitney column calls a difference only beyond its margin.", "", bdn_table.strip(), ""]
    if read_split:
        lines += ["## D1: one-message read, split", ""]
        for name, text in read_split:
            lines += [f"### {name}", "", re.sub(r"^# .*\n", "", text).strip(), ""]
    if noise:
        lines += ["## Host noise during the run", "", noise, ""]
    return "\n".join(lines)


def noise_section(root):
    runs = [json.loads(p.read_text(encoding="utf-8")) for p in sorted(Path(root).glob("rounds/*/round-*/*/run.json"))]
    if not runs:
        return ""
    lines = ["Steal is CPU time the hypervisor gave to someone else while a harness ran; pressure is `/proc/pressure/cpu` (some, avg10) at its end. "
             "Both near zero mean the host was quiet.", "",
             "| Step | Runs | Steal mean | Steal max | CPU pressure max | Seconds per run |", "| --- | ---: | ---: | ---: | ---: | ---: |"]
    for step in dict.fromkeys(r["step"] for r in runs):
        of_step = [r for r in runs if r["step"] == step]
        steal = [r["steal_percent"] for r in of_step if r.get("steal_percent") is not None]
        pressure = [r["pressure"] for r in of_step if r.get("pressure") is not None]
        lines.append(f"| {step} | {len(of_step)} | {statistics.mean(steal):.2f}% | {max(steal):.2f}% | "
                     f"{max(pressure) if pressure else float('nan'):.2f} | {statistics.median(r['seconds'] for r in of_step):.0f} |" if steal else f"| {step} | {len(of_step)} | | | | |")
    counted = [r for r in runs if r.get("instructions")]
    if counted:
        lines += ["", "User-mode instructions per harness process (`perf stat`), a count that barely moves between runs:", "",
                  "| Step | Arm | Median instructions | Spread |", "| --- | --- | ---: | ---: |"]
        for step, arm in dict.fromkeys((r["step"], r["arm"]) for r in counted):
            values = [r["instructions"] for r in counted if (r["step"], r["arm"]) == (step, arm)]
            lines.append(f"| {step} | {arm} | {statistics.median(values):,.0f} | {spread(values):.2%} |")
    else:
        lines += ["", "Instruction counts: `perf stat -e instructions:u` is not available on this host (usual on shared runners)."]
    return "\n".join(lines)


def report(args):
    root = Path(args.results)
    cells, failures = load_rounds(root)
    bdn, bdn_failures = load_bdn(args.bdn)
    cells.update(bdn)
    failures += bdn_failures
    host = json.loads((root / "host.json").read_text(encoding="utf-8")) if (root / "host.json").is_file() else {}
    host["class"] = args.host_class
    # BenchmarkDotNet runs every launch of one job before the other's, so its launches are not pairs; its rounds
    # (OUTBOX_GATES_ROUNDS) run base and head next to each other, so they are.
    def paired(c):
        return c.a[0] != "bdn" or all(cells.get(cell, {}).get("paired") for cell in (c.a, c.b))

    results = [(c, judge(c, samples_of(cells, c.a, c.metric), samples_of(cells, c.b, c.metric), HOST_CLASSES[args.host_class], paired=paired(c)))
               for c in CHECKS]
    tables = sorted(Path(args.bdn).glob("**/*-report-github.md")) if args.bdn else []
    read_split = [(p.parent.name, p.read_text(encoding="utf-8")) for p in sorted(root.glob("read-split/*/read-split.md"))]
    text = render(results, failures, host, tables[0].read_text(encoding="utf-8") if tables else "", read_split, noise_section(root))
    Path(args.output).write_text(text, encoding="utf-8")
    incomplete = False
    for item in ITEMS:
        verdict = item_verdict([(c, v) for c, v in results if c.item == item])
        print(f"{item}: {verdict}")
        incomplete |= verdict == "not measured"
    for failure in failures:
        print(f"::error::{failure}")
    return 2 if incomplete or failures else 0


# ---------------------------------------------------------------------------------------------------------- experiments
def stall_runs(directory):
    """{parallelism: [(duplicates, retries charged)]} of one E3 results folder. Processes that failed are left out."""
    runs = {}
    path = Path(directory) / "runs.csv" if directory else None
    for r in csv.DictReader(open(path, encoding="utf-8")) if path and path.is_file() else []:
        if not r.get("error") and r.get("stall_duplicates", "") != "":
            runs.setdefault(int(r["parallelism"]), []).append((int(r["stall_duplicates"]), int(r.get("stall_retries_charged") or 0)))
    return runs


def judge_stall(parallelism, base, candidate):
    """base and candidate: [(duplicates, retries charged)] at one parallelism. Returns (state, text).

    A stall leaves the messages in flight to be sent again: PublishParallelism duplicates. When the stalled batch already
    had a confirmed publish, each of them is also charged a retry (OutboxOptions.PublishParallelism), and the count is
    twice the parallelism. Both builds do this, and five runs can miss the second case, so a candidate that reached it
    where the base commit did not is unclear, not worse.
    """
    if len(base) < MIN_SAMPLES or len(candidate) < MIN_SAMPLES:
        return MISSING, f"{len(base)} and {len(candidate)} runs, {MIN_SAMPLES} each are needed"
    high_base, high = max(d for d, _ in base), max(d for d, _ in candidate)
    if high <= high_base:
        return MET, f"highest {high}, the base commit's is {high_base}"
    if high <= 2 * parallelism:
        return UNCLEAR, f"highest {high}, the base commit's is {high_base}: the base commit's runs did not reach the case that charges retries"
    return WORSE, f"highest {high}, the base commit's is {high_base}, and above twice the parallelism"


def experiments(args):
    """Duplicates after a broker stall, from E3's runs.csv: this build, and this build's batch path, against the base commit."""
    base = stall_runs(args.e3_base)
    candidates = [("pull request", stall_runs(args.e3))] + ([("pull request, BatchPublish", stall_runs(args.e3_batch))] if args.e3_batch else [])
    lines = ["# Decision gates: experiments", "",
             "## Duplicates after a broker stall (E3)", "",
             "Rule: the highest count of a build is not above the base commit's at the same `PublishParallelism`. "
             "Duplicates are the messages in flight plus the retries charged, so a build's runs give the parallelism or twice it. "
             "**unclear**: above the base commit's highest but within twice the parallelism, so the base commit's runs did not reach the charged case.", "",
             "| Parallelism | Build | Runs | Duplicates | Runs that charged retries | Result |", "| ---: | --- | ---: | --- | ---: | --- |"]
    incomplete = not base or not candidates[0][1]
    for parallelism in sorted(set(base) | {p for _, runs in candidates for p in runs}):
        control = base.get(parallelism, [])
        rows = [("base commit", control, None)] + [(name, runs.get(parallelism, []), judge_stall(parallelism, control, runs.get(parallelism, []))) for name, runs in candidates]
        for name, runs, verdict in rows:
            incomplete |= verdict is not None and verdict[0] == MISSING
            counts = ", ".join(str(d) for d, _ in sorted(runs))
            charged = sum(1 for _, c in runs if c > 0)
            lines.append(f"| {parallelism} | {name} | {len(runs)} | {counts} | {charged} | {'control' if verdict is None else f'**{verdict[0]}**: {verdict[1]}'} |")
    lines.append("")
    if incomplete:
        lines += ["**Not measured:** a build has no runs, or fewer than five at a parallelism.", ""]
    Path(args.output).write_text("\n".join(lines), encoding="utf-8")
    return 2 if incomplete else 0


def pending(args):
    """Prints what a workflow run would measure: lanes (any step), bdn (any check on a BenchmarkDotNet cell)."""
    print(f"lanes={'true' if STEPS else 'false'}")
    print(f"bdn={'true' if any(c.a[0] == 'bdn' or c.b[0] == 'bdn' for c in CHECKS) else 'false'}")
    return 0


# ---------------------------------------------------------------------------------------------------------- running
def _cpu_times():
    with open("/proc/stat", encoding="ascii") as f:
        fields = [int(x) for x in f.readline().split()[1:]]
    return sum(fields[:8]), fields[7]  # total without the guest columns, steal


def _pressure():
    try:
        with open("/proc/pressure/cpu", encoding="ascii") as f:
            return float(re.search(r"avg10=([\d.]+)", f.readline()).group(1))
    except (OSError, AttributeError):
        return None


def _perf_available():
    if not shutil.which("perf"):
        return False
    probe = subprocess.run(["perf", "stat", "-x,", "-e", "instructions:u", "--", "true"], capture_output=True, text=True)
    return probe.returncode == 0 and "<not" not in probe.stderr


def _run_arm(command, env, arm_dir, meta, perf, cpus):
    arm_dir.mkdir(parents=True, exist_ok=True)
    if perf:
        command = ["perf", "stat", "-x,", "-e", "instructions:u", "-o", str(arm_dir / "perf.csv"), "--"] + command
    if cpus:
        command = ["taskset", "-c", cpus] + command
    total, steal = _cpu_times()
    start = time.monotonic()
    with open(arm_dir / "run.log", "w", encoding="utf-8") as log:
        exit_code = subprocess.run(command, env=env, stdout=log, stderr=subprocess.STDOUT).returncode
    seconds = time.monotonic() - start
    total_after, steal_after = _cpu_times()
    meta.update(exit=exit_code, seconds=round(seconds, 1), pressure=_pressure(),
                steal_percent=round(100 * (steal_after - steal) / max(1, total_after - total), 3))
    if perf and (arm_dir / "perf.csv").is_file():
        counted = re.search(r"^(\d+),,instructions", (arm_dir / "perf.csv").read_text(encoding="utf-8"), re.M)
        meta["instructions"] = int(counted.group(1)) if counted else None
    if exit_code != 0:
        meta["tail"] = " ".join((arm_dir / "run.log").read_text(encoding="utf-8", errors="replace").split()[-60:])
    (arm_dir / "run.json").write_text(json.dumps(meta), encoding="utf-8")
    print(f"  {meta['step']:<10} round {meta['round']:>2} {meta['arm']:<40} {seconds:6.1f} s  steal {meta['steal_percent']:.2f}%  exit {exit_code}", flush=True)
    return exit_code


def run(args):
    root = Path(args.output).resolve()
    root.mkdir(parents=True, exist_ok=True)
    harness = {("comparisons", "head"): args.head_comparisons, ("comparisons", "base"): args.base_comparisons, ("tuning", "head"): args.head_tuning}
    steps = [s for s in STEPS if not args.steps or s.name in args.steps.split(",")]
    perf = _perf_available()
    cpus = os.environ.get("GATES_HARNESS_CPUS", "")
    connection = os.environ.get("OUTBOX_COMPARISON_CONNECTION", DEFAULT_CONNECTION)
    proxy, delayed_connection = None, None
    if any(s.delayed for s in steps):
        target = dict(part.split("=", 1) for part in connection.split(";") if "=" in part)
        proxy = subprocess.Popen([sys.executable, str(Path(__file__).with_name("delay_proxy.py")), str(args.proxy_port),
                                  target.get("Host", "127.0.0.1"), target.get("Port", "5432"), str(args.delay_ms)])
        delayed_connection = re.sub(r"Host=[^;]*", "Host=127.0.0.1", re.sub(r"Port=\d+", f"Port={args.proxy_port}", connection))
        time.sleep(1)
    cpu = next((line.split(":", 1)[1].strip() for line in open("/proc/cpuinfo", encoding="utf-8") if line.startswith("model name")), "")
    (root / "host.json").write_text(json.dumps({"rounds": args.rounds, "cpu": f"{cpu}, {os.cpu_count()} logical CPUs.", "perf": perf,
                                                "delay_ms": args.delay_ms, "harness_cpus": cpus}), encoding="utf-8")
    failed = 0
    try:
        for round_number in range(1, args.rounds + 1):
            for step in steps:
                # The order turns with the round, so no arm always runs first or always follows the same neighbour.
                shift = (round_number - 1) % len(step.arms)
                for arm in step.arms[shift:] + step.arms[:shift]:
                    name = f"{arm.build}-{arm.row}" if arm.row else arm.build
                    arm_dir = root / "rounds" / step.name / f"round-{round_number:02d}" / name
                    env = dict(os.environ)
                    command = ["dotnet", harness[(step.harness, arm.build)], *step.args, "--samples", "1", "--output", str(arm_dir / step.lane)]
                    if step.harness == "tuning":
                        command += ["--only", arm.row]
                    elif arm.row:
                        env["OUTBOX_COMPARISON_LIBRARIES"] = arm.row
                    if step.delayed:
                        env["OUTBOX_COMPARISON_CONNECTION"] = delayed_connection
                    failed += _run_arm(command, env, arm_dir, {"step": step.name, "round": round_number, "arm": name, "build": arm.build}, perf, cpus) != 0
        if args.read_split:
            for name, target in (("direct", connection), ("delayed", delayed_connection)):
                if target:
                    env = dict(os.environ, OUTBOX_COMPARISON_CONNECTION=target)
                    out = root / "read-split" / name
                    out.mkdir(parents=True, exist_ok=True)
                    with open(out / "run.log", "w", encoding="utf-8") as log:
                        subprocess.run(["dotnet", args.head_tuning, "--read-split", "--iterations", str(args.read_split), "--output", str(out)],
                                       env=env, stdout=log, stderr=subprocess.STDOUT)
    finally:
        if proxy:
            proxy.terminate()
    print(f"{failed} failed runs")
    return 0


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    commands = parser.add_subparsers(dest="command", required=True)
    r = commands.add_parser("run")
    r.add_argument("output")
    r.add_argument("--head-comparisons", required=True)
    r.add_argument("--base-comparisons", required=True)
    r.add_argument("--head-tuning", required=True)
    r.add_argument("--rounds", type=int, default=10)
    r.add_argument("--steps", default="")
    r.add_argument("--delay-ms", type=float, default=0.25)
    r.add_argument("--proxy-port", type=int, default=55440)
    r.add_argument("--read-split", type=int, default=0, help="iterations of the read-split probe after the rounds, 0 to skip")
    r.set_defaults(action=run)
    p = commands.add_parser("report")
    p.add_argument("results")
    p.add_argument("output")
    p.add_argument("--host-class", choices=HOST_CLASSES, default="shared")
    p.add_argument("--bdn")
    p.set_defaults(action=report)
    e = commands.add_parser("experiments")
    e.add_argument("output")
    e.add_argument("--e3-base", help="E3 results of the base commit")
    e.add_argument("--e3", help="E3 results of this build, default path")
    e.add_argument("--e3-batch", help="E3 results of this build with --batch-publish")
    e.set_defaults(action=experiments)
    commands.add_parser("pending").set_defaults(action=pending)
    args = parser.parse_args()
    return args.action(args)


if __name__ == "__main__":
    sys.exit(main())
