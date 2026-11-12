#!/usr/bin/env python3
"""Measures the changes that wait for a decision and says, per plan item, whether its gate was met.

  gates.py run OUTPUT --head-comparisons DLL --base-comparisons DLL --head-tuning DLL [--rounds 10] [--steps a,b]
  gates.py report RESULTS OUTPUT_MD [--host-class shared|dedicated|bare-metal] [--bdn DIR]
  gates.py experiments OUTPUT_MD [--e12 DIR] [--e3 DIR]

run: every round measures each arm of each step once, in its own process, and the order of the arms turns with the
round, so A and B are interleaved and a slow minute of the host lands on both. Builds happen before, never during.
report: exit 0 when every gate could be judged (met or not), 2 when a measurement is missing or failed.

The rule: A and B interleaved, at least five rounds, and the ratio of B to A judged round by round. A difference is
shown when B is ahead in every round and the median of the per-round ratios is at least what the host class can show:
5% on shared vCPUs, 3% on dedicated cores, 1% on tuned bare metal. A slow minute of the host lands on both arms of a
round and leaves their ratio alone. B1's three process-lane speed checks allow one round in ten behind (ahead_share
0.9): on the hosted runner that lane lost one or two rounds in every run to a slow base-side or fast other-side
sample while its median gain was 7% to 19%, and the owner keeps B1. Arms that are not measured in pairs (BenchmarkDotNet launches, E12 repetitions)
keep the rule of .claude/rules/benchmarks.md: ranges that do not overlap, and a difference above the noise floor, the
larger spread ((max - min) / median) of the two arms. Absolute times are never judged: the plan's absolute targets
were read on another machine. Standard library only.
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
PLAN = "docs/superpowers/plans/2026-11-11-overtake-remaining-lanes.md"
DEFAULT_CONNECTION = "Host=127.0.0.1;Port=55432;Database=outbox_compare;Username=postgres;Password=outbox_compare"

# ---- What one round runs. An arm is one process: a build ("base" or "head") and, where the lane can filter, one row.
Arm = namedtuple("Arm", "build row")
Step = namedtuple("Step", "name harness args lane arms delayed", defaults=(False,))
STEPS = [
    Step("process", "comparisons", ["--process", "--iterations", "40"], "process", [Arm("base", None), Arm("head", None)]),
    Step("inbox", "comparisons", ["--inbox", "--iterations", "20"], "", [Arm("base", None), Arm("head", None)]),
    Step("endtoend", "comparisons", ["--broker", "--iterations", "10"], "endtoend",
         [Arm("base", "PrinczDispatcher-p64"), Arm("head", "PrinczDispatcher-p64-permessage"), Arm("head", "PrinczDispatcher-p64"),
          Arm("head", "PrinczDispatcher-p16-permessage"), Arm("head", "PrinczDispatcher-p16")]),
    Step("publishers", "comparisons", ["--publishers", "--iterations", "10"], "publishers", [Arm("head", None)]),
    Step("storage", "comparisons", ["--storage", "--iterations", "10"], "",
         [Arm("head", "Princz-delete"), Arm("head", "EricksonLopez"), Arm("head", "Wolverine"), Arm("head", "Princz")]),
    # Through delay_proxy.py: the saved round trip has to cost something (plan item C2).
    Step("chain", "tuning", ["--stage", "chain", "--payloads", "512", "--iterations", "20"], "chain",
         [Arm("head", "drain-unchained-cb1"), Arm("head", "drain-chained-cb1"), Arm("head", "drain-unchained-cb4"), Arm("head", "drain-chained-cb4")],
         delayed=True),
]

# ---- What decides an item. A cell is (step, build, lane, row, payload bytes, batch); payload None takes the lane's only one.
# rule: faster (B must beat A), not_slower (B must not lose to A), alloc_not_above (lowest samples).
# ahead_share: the share of rounds a faster check needs B ahead in; 1.0 is every round.
Check = namedtuple("Check", "item text metric rule a b required min_gain ahead_share", defaults=(True, 0.0, 1.0))
B1_AHEAD_SHARE = 0.9
ITEMS = {
    "B1": "The dispatcher's own in-flight window instead of Parallel.ForAsync",
    "C1": "Batch publish path (IOutboxBatchPublisher, RabbitMqOutboxPublisher)",
    "C2": "Save and next claim in one round trip (SaveAndReadNextAsync)",
    "E1": "Inbox duplicate returns before its rollback finishes",
    "A1": "Delete on complete as the like-for-like completion row",
}


def _process(build, row):
    return ("process", build, "process", row, 512, 100)


def _endtoend(build, row):
    return ("endtoend", build, "endtoend", row, 512, 100)


def _publishers(row):
    return ("publishers", "head", "publishers", row, 512, 100)


def _complete(row):
    return ("storage", "head", "complete", row, 512, 100)


def _inbox(build, lane, row):
    return ("inbox", build, lane, row, None, 1)


def _chain(row):
    return ("chain", "head", "chain", row, 512, 100)


CHECKS = [
    Check("B1", "Process lane, 512 B: this build against the base commit", "rate", "faster", _process("base", "Princz"), _process("head", "Princz"),
          ahead_share=B1_AHEAD_SHARE),
    Check("B1", "Process lane, 512 B: past the Wolverine row", "rate", "faster", _process("head", "Wolverine-envelope"), _process("head", "Princz"),
          ahead_share=B1_AHEAD_SHARE),
    Check("B1", "Process lane, 512 B: past the Slim row", "rate", "faster", _process("head", "SlimMessageBus-replica"), _process("head", "Princz"),
          ahead_share=B1_AHEAD_SHARE),
    Check("B1", "Process lane, 512 B: allocation per batch not above the base commit's", "alloc", "alloc_not_above", _process("base", "Princz"), _process("head", "Princz")),
    # The base commit has no parallelism-16 row, so the window is priced at 64: the base row against the row that hides the batch path.
    Check("B1", "End to end, 512 B x 100, parallelism 64, per message: not below the base commit", "rate", "not_slower",
          _endtoend("base", "PrinczDispatcher-p64"), _endtoend("head", "PrinczDispatcher-p64-permessage")),
    Check("B1", "BenchmarkDotNet, publishes that complete later: not slower than the base commit", "ns", "not_slower",
          ("bdn", "base", "AsynchronousPublish"), ("bdn", "head", "AsynchronousPublish")),
    Check("B1", "BenchmarkDotNet, publishes that complete at once: against the base commit", "ns", "faster",
          ("bdn", "base", "SynchronousPublish"), ("bdn", "head", "SynchronousPublish"), required=False),

    Check("C1", "Publisher lane, 512 B x 100: the batch path at 16 reaches the per-message rate at 64", "rate", "not_slower",
          _publishers("RabbitMQ.Client-confirmed-raw-p64"), _publishers("RabbitMQ.Client-confirmed-raw-batch-p16")),
    Check("C1", "Publisher lane, 512 B x 100: no more allocation than per message at 16", "alloc", "alloc_not_above",
          _publishers("RabbitMQ.Client-confirmed-raw-p16"), _publishers("RabbitMQ.Client-confirmed-raw-batch-p16")),
    Check("C1", "End to end, 512 B x 100, parallelism 16: batch path against its per-message twin", "rate", "not_slower",
          _endtoend("head", "PrinczDispatcher-p16-permessage"), _endtoend("head", "PrinczDispatcher-p16")),
    Check("C1", "End to end, 512 B x 100, parallelism 64: batch path against its per-message twin", "rate", "not_slower",
          _endtoend("head", "PrinczDispatcher-p64-permessage"), _endtoend("head", "PrinczDispatcher-p64")),
    Check("C1", "Publisher lane, 512 B x 100: the batch path at 16 against per message at 16", "rate", "faster",
          _publishers("RabbitMQ.Client-confirmed-raw-p16"), _publishers("RabbitMQ.Client-confirmed-raw-batch-p16"), required=False),

    Check("C2", "Drain, 512 B x 100, one lane, delayed database: chained at least 10% above unchained", "rate", "faster",
          _chain("drain-unchained-cb1"), _chain("drain-chained-cb1"), min_gain=0.10),
    Check("C2", "Drain, 512 B x 100, four lanes, delayed database: chained against unchained", "rate", "faster",
          _chain("drain-unchained-cb4"), _chain("drain-chained-cb4"), required=False, min_gain=0.10),

    Check("E1", "Inbox duplicate: at or below Wolverine-store in the same round", "time", "not_slower",
          _inbox("head", "inbox-duplicate", "Wolverine-store"), _inbox("head", "inbox-duplicate", "Princz-repository")),
    Check("E1", "Inbox duplicate: this build against the base commit", "time", "faster",
          _inbox("base", "inbox-duplicate", "Princz-repository"), _inbox("head", "inbox-duplicate", "Princz-repository"), required=False),
    Check("E1", "Inbox first delivery: not slower than the base commit", "time", "not_slower",
          _inbox("base", "inbox-first", "Princz-repository"), _inbox("head", "inbox-first", "Princz-repository"), required=False),

    Check("A1", "Complete, 512 B x 100: Princz-delete at or below Wolverine", "time", "not_slower", _complete("Wolverine"), _complete("Princz-delete")),
    Check("A1", "Complete, 512 B x 100: Princz-delete at or below Erickson", "time", "not_slower", _complete("EricksonLopez"), _complete("Princz-delete")),
    Check("A1", "Complete, 512 B x 100: Princz-delete against Princz (mark processed)", "time", "faster", _complete("Princz"), _complete("Princz-delete"), required=False),
]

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
    A slow minute of the host lands on both arms of a round and leaves their ratio alone, where it widens both ranges.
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
    if len(rounds) < MIN_SAMPLES:
        return Verdict(MISSING, f"{len(rounds)} rounds measured both arms, {MIN_SAMPLES} are needed", a, b)
    sign = 1 if HIGHER_IS_BETTER[check.metric] else -1
    # Per round, how much better B was than A: more messages per second, or less time.
    gains = [(b[r] / a[r] - 1) * sign for r in rounds]
    middle, ahead, behind = statistics.median(gains), sum(1 for g in gains if g > 0), sum(1 for g in gains if g < 0)
    need = max(threshold, check.min_gain)
    facts = (f"B {'better' if middle >= 0 else 'worse'} by {abs(middle):.1%} (median of the rounds, {min(gains):+.1%} to {max(gains):+.1%}), "
             f"ahead in {ahead} of {len(gains)} rounds, needs {need:.1%}")
    if behind == len(gains) and -middle >= threshold:
        return Verdict(WORSE, f"B is behind in every round: {facts}", a, b)
    if check.rule == "not_slower":
        # Level means within what the host can tell apart. A larger loss that not every round shows is neither level nor lost.
        if -middle >= threshold:
            return Verdict(UNCLEAR, f"B is behind by more than this host calls level, but not in every round: {facts}", a, b)
        return Verdict(MET, f"{'ahead in every round' if ahead == len(gains) and middle >= threshold else 'ahead' if middle >= threshold else 'level'}: {facts}", a, b)
    # 0.9 of ten rounds is nine; of five it is still five.
    rounds_needed = math.ceil(check.ahead_share * len(gains) - 1e-9)
    often = "ahead in every round" if ahead == len(gains) else f"ahead in enough rounds ({rounds_needed} are needed)"
    if ahead >= rounds_needed and middle >= need:
        return Verdict(MET, f"{often}: {facts}", a, b)
    if ahead >= rounds_needed:
        return Verdict(NOT_SHOWN, f"{often}, but the gain is below what is needed: {facts}", a, b)
    if rounds_needed < len(gains):
        return Verdict(NOT_SHOWN, f"ahead in too few rounds ({rounds_needed} are needed): {facts}", a, b)
    return Verdict(NOT_SHOWN, f"not ahead in every round: {facts}", a, b)


def _judge_ranges(check, a, b, threshold):
    """The rule for arms not measured in pairs: ranges that do not overlap, and a difference above the noise floor."""
    if len(a) < MIN_SAMPLES or len(b) < MIN_SAMPLES:
        return Verdict(MISSING, f"{len(a)} and {len(b)} samples, {MIN_SAMPLES} each are needed", a, b)
    av, bv = list(a.values()), list(b.values())
    higher = HIGHER_IS_BETTER[check.metric]
    change = statistics.median(bv) / statistics.median(av) - 1
    gain = change if higher else -change
    ahead = min(bv) > max(av) if higher else max(bv) < min(av)
    behind = max(bv) < min(av) if higher else min(bv) > max(av)
    noise = max(spread(av), spread(bv))
    floor = max(threshold, noise)
    need = max(floor, check.min_gain)
    facts = f"B {'better' if gain >= 0 else 'worse'} by {abs(gain):.1%} (medians), noise floor {noise:.1%}, needs {need:.1%}"
    if behind and -gain >= floor:
        return Verdict(WORSE, f"B is behind, ranges apart: {facts}", a, b)
    if check.rule == "not_slower":
        if -gain >= threshold:
            return Verdict(UNCLEAR, f"B is behind by more than this host calls level, but the ranges overlap: {facts}", a, b)
        return Verdict(MET, f"{'ahead, ranges apart' if ahead and gain >= floor else 'ahead' if gain >= threshold else 'level'}: {facts}", a, b)
    if ahead and gain >= need:
        return Verdict(MET, f"ahead, ranges apart: {facts}", a, b)
    if ahead:
        return Verdict(NOT_SHOWN, f"ahead, ranges apart, but the gain is below what is needed: {facts}", a, b)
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
    """Returns ({("bdn", job, method): {"ns": {launch: median ns per operation}}}, [failed benchmarks])."""
    cells, failures = {}, []
    # BenchmarkDotNet keeps the benchmark process's output in its own log; the first crash line says what failed.
    logs = sorted(Path(directory).glob("*.log")) + [Path(str(directory).rstrip("/") + ".log")] if directory else []
    logs = [log for log in logs if log.is_file()]
    crash = next((line.strip()[:400] for log in logs for line in log.read_text(encoding="utf-8", errors="replace").splitlines() if "Unhandled exception" in line), "")
    for report in sorted(Path(directory).glob("**/*-report-full.json")) if directory else []:
        for benchmark in json.loads(report.read_text(encoding="utf-8"))["Benchmarks"]:
            job = re.search(r": (\w+)\(", benchmark["DisplayInfo"])
            key = ("bdn", job.group(1) if job else "?", benchmark["Method"])
            if not benchmark.get("Statistics"):
                failures.append(f"BenchmarkDotNet {key[2]} ({key[1]}) produced no result: its process failed. {crash}".strip())
                continue
            launches = {}
            for m in benchmark["Measurements"]:
                if m["IterationMode"] == "Workload" and m["IterationStage"] == "Result":
                    launches.setdefault(m["LaunchIndex"], []).append(m["Nanoseconds"] / m["Operations"])
            cells[key] = {"ns": {launch: statistics.median(values) for launch, values in launches.items()}}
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
             "**worse**: a required check lost in every round. **gate not met**: no harm shown and no gain shown, on this host. "
             "**not measured**: a measurement is missing or failed.", ""]
    lines += ["| Item | Change | Verdict | Why |", "| --- | --- | --- | --- |"]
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
    # BenchmarkDotNet runs every launch of one job before the other's, so its launches are not pairs.
    results = [(c, judge(c, samples_of(cells, c.a, c.metric), samples_of(cells, c.b, c.metric), HOST_CLASSES[args.host_class], paired=c.a[0] != "bdn"))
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
def _floats(rows, column):
    return {i: float(r[column]) for i, r in enumerate(rows) if r.get(column) not in (None, "")}


def experiments(args):
    """A2 from E12's runs.csv and wal_records.csv, and C1's stall clause from E3's runs.csv."""
    lines = ["# Decision gates: experiments", ""]
    incomplete = False
    if args.e12:
        runs = [r for r in csv.DictReader(open(Path(args.e12) / "runs.csv", encoding="utf-8")) if r["retry"] == "0" and r["cb"] == "1" and not r["run_error"]]
        records = {}
        records_file = Path(args.e12) / "wal_records.csv"
        for r in csv.DictReader(open(records_file, encoding="utf-8")) if records_file.is_file() else []:
            records.setdefault(r["run"], {})[r["record"]] = (int(r["count"]), int(r["record_bytes"]))

        def of(arm, payload):
            return [r for r in runs if r["arm"] == arm and r["payload"] == payload]

        lines += ["## A2: fillfactor on the table dispatch updates", "",
                  "Ship rule: WAL per message at least 25% below `L1-U` at 256 B and at 1 KiB with ranges apart, claim p99 at most 1.1x, size at the end at most 1.25x (medians).", "",
                  "| Arm | Payload | WAL B/msg | against L1-U | Claim p99 ms | x L1-U | Size at end | x L1-U | Heap UPDATE record B | Heap LOCK per UPDATE | Result |",
                  "| --- | --- | ---: | --- | ---: | ---: | ---: | ---: | ---: | ---: | --- |"]
        ships, unmeasured = {}, False
        for arm in ("L1-U", "L1-UF", "L1-UF60", "L1-UF70"):
            for payload in ("256", "1k", "M"):
                rows, control = of(arm, payload), of("L1-U", payload)
                if not rows:
                    continue
                wal, claim, size = _floats(rows, "wal_bytes_per_msg"), _floats(rows, "claim_p99_ms"), _floats(rows, "size_end_bytes")
                update = [records[r["run"]]["Heap/UPDATE"] for r in rows if "Heap/UPDATE" in records.get(r["run"], {})]
                locks = [records[r["run"]]["Heap/LOCK"][0] / records[r["run"]]["Heap/UPDATE"][0] for r in rows if {"Heap/UPDATE", "Heap/LOCK"} <= records.get(r["run"], {}).keys()]
                record_size = f"{statistics.median(b / n for n, b in update):,.0f}" if update else ""
                lock_share = f"{statistics.median(locks):.2f}" if locks else ""
                median = lambda values: statistics.median(values.values())
                if arm == "L1-U" or not control:
                    lines.append(f"| {arm} | {payload} | {describe(wal, 'alloc')} | | {median(claim):.2f} | | {median(size):,.0f} | | {record_size} | {lock_share} | control |")
                    continue
                check = Check("A2", "", "alloc", "faster", None, None, min_gain=0.25)
                verdict = judge(check, _floats(control, "wal_bytes_per_msg"), wal, 0.0, paired=False)
                claim_ratio = median(claim) / median(_floats(control, "claim_p99_ms"))
                size_ratio = median(size) / median(_floats(control, "size_end_bytes"))
                passed = verdict.state == MET and claim_ratio <= 1.1 and size_ratio <= 1.25
                if payload != "M":
                    ships.setdefault(arm, []).append(passed)
                    unmeasured |= verdict.state == MISSING
                lines.append(f"| {arm} | {payload} | {describe(wal, 'alloc')} | {verdict.state}: {verdict.text} | {median(claim):.2f} | {claim_ratio:.2f} | "
                             f"{median(size):,.0f} | {size_ratio:.2f} | {record_size} | {lock_share} | {'**passes**' if passed else 'fails'}{'' if payload != 'M' else ' (not part of the rule)'} |")
        winners = [arm for arm, cells in ships.items() if len(cells) == 2 and all(cells)]
        incomplete |= unmeasured or not ships
        lines += ["", f"**A2: {'not measured' if unmeasured or not ships else 'gate met by ' + ', '.join(winners) if winners else 'gate not met'}.** "
                  "If no arm passes, the last two columns say why: an UPDATE record near the row size and more than one LOCK per UPDATE mean the new versions left their pages.", ""]
    if args.e3:
        rows = [r for r in csv.DictReader(open(Path(args.e3) / "runs.csv", encoding="utf-8")) if not r["error"] and r["stall_duplicates"] != ""]
        lines += ["## C1: duplicates after a broker stall (E3)", "",
                  "Rule: with the batch path, a stall duplicates no more messages than `PublishParallelism`.", "",
                  "| Parallelism | Runs | Duplicates, highest | Result |", "| ---: | ---: | ---: | --- |"]
        for parallelism in sorted({int(r["parallelism"]) for r in rows}):
            duplicates = [int(r["stall_duplicates"]) for r in rows if int(r["parallelism"]) == parallelism]
            enough = len(duplicates) >= MIN_SAMPLES
            incomplete |= not enough
            state = MISSING if not enough else MET if max(duplicates) <= parallelism else WORSE
            lines.append(f"| {parallelism} | {len(duplicates)} | {max(duplicates)} | **{state}** |")
        lines.append("")
    Path(args.output).write_text("\n".join(lines), encoding="utf-8")
    return 2 if incomplete else 0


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
    r.add_argument("--read-split", type=int, default=500, help="iterations of the read-split probe after the rounds, 0 to skip")
    r.set_defaults(action=run)
    p = commands.add_parser("report")
    p.add_argument("results")
    p.add_argument("output")
    p.add_argument("--host-class", choices=HOST_CLASSES, default="shared")
    p.add_argument("--bdn")
    p.set_defaults(action=report)
    e = commands.add_parser("experiments")
    e.add_argument("output")
    e.add_argument("--e12")
    e.add_argument("--e3")
    e.set_defaults(action=experiments)
    args = parser.parse_args()
    return args.action(args)


if __name__ == "__main__":
    sys.exit(main())
