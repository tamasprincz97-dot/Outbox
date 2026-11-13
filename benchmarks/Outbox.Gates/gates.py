#!/usr/bin/env python3
"""Measures the changes that wait for a decision and says, per plan item, whether its gate was met.

  gates.py run OUTPUT --head-comparisons DLL [--base-comparisons DLL] [--head-tuning DLL] [--rounds 10] [--items A,B] [--steps a,b]
  gates.py report RESULTS OUTPUT_MD [--host-class shared|dedicated|bare-metal] [--bdn DIR] [--items A,B]
  gates.py experiments OUTPUT_MD --e3-base DIR --e3 DIR [--e3-batch DIR]
  gates.py pending [--items A,B]

run: every round measures each arm of each step once, in its own process, and the order of the arms turns with the
round, so A and B are interleaved and a slow minute of the host lands on both. Builds happen before, never during.
--items picks the items (empty: all); a run measures only the arms their checks read, and the report judges only them.
report: exit 0 when every gate could be judged (met or not), 2 when a measurement is missing or failed.
experiments: duplicates after a broker stall (E3), this build against the base commit.
pending: says what the selected items would measure (lanes, bdn, base), so the workflow can skip a run that would
measure nothing and leave the base commit unbuilt when no arm reads it.

The rule: A and B interleaved, at least five rounds, and the ratio of B to A judged round by round. A difference is
shown when B is ahead in every round and the median of the per-round ratios is at least what the host class can show:
5% on shared vCPUs, 3% on dedicated cores, 1% on tuned bare metal. A slow minute of the host lands on both arms of a
round and leaves their ratio alone. A check can allow a share of the rounds behind (ahead_share; 0.9 is nine of ten,
and still every round of five): on the hosted runner one lane lost one or two rounds of ten in most runs to a single
slow or fast sample while its median gain was 7% to 19%. Arms that are not measured in pairs (BenchmarkDotNet
launches) keep the rule of .claude/rules/benchmarks.md: ranges that do not overlap, and a difference above the noise
floor, the larger spread ((max - min) / median) of the two arms. Absolute times are never judged: a plan's absolute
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
from urllib.parse import urlsplit, urlunsplit

HOST_CLASSES = {"shared": 0.05, "dedicated": 0.03, "bare-metal": 0.01}
MIN_SAMPLES = 5
ALLOCATION_TOLERANCE = 0.01
# The allocation spread a cell may have and still be judged: the comparison workflow's allocation limit
# (ALLOCATION_LIMIT_RATIO in benchmarks/Outbox.Comparisons/compare_results.py).
STEADY_SPREAD = 0.10
PLAN = "docs/superpowers/plans/2026-11-11-overtake-remaining-lanes.md"
DEFAULT_CONNECTION = "Host=127.0.0.1;Port=55432;Database=outbox_compare;Username=postgres;Password=outbox_compare"
# Outbox.Comparisons' broker defaults: RabbitMQ.Client reads the first, MassTransit the second (BrokerComparison.cs).
DEFAULT_AMQP = "amqp://compare:compare@localhost:55672/"
DEFAULT_RABBITMQ = "rabbitmq://localhost:55672/"

# ---- What one round runs. An arm is one process: a build ("base" or "head") and, where the lane can filter, one row.
#   Step("process", "comparisons", ["--process", "--iterations", "40"], "process", [Arm("base", None), Arm("head", None)])
# harness is "comparisons" or "tuning"; lane is the folder the harness writes its samples.json into ("" when the harness
# writes one folder per lane itself). delay is "" (direct), "database" (PostgreSQL through delay_proxy.py, --delay-ms) or
# "broker" (RabbitMQ through delay_proxy.py, --broker-delay-ms).
# An arm's variant names a second arm of the same build and row that differs by `connection`, text appended to the
# connection string. Its cells carry the build as "head+variant".
# A run measures only the arms that the selected items' checks read (--items), so one run per item measures one thing.
Arm = namedtuple("Arm", "build row variant connection", defaults=(None, ""))
Step = namedtuple("Step", "name harness args lane arms delay", defaults=("",))
# D1: Npgsql 10's default Read Buffer Size is 8192 bytes, smaller than one 8 KB row with its DataRow framing, so every
# such value is read across the buffer's end and may wait for the socket. 65536 holds several rows per socket read. A
# buffer for a whole batch of 100 (about 830 KB) would be held by every pooled connection, so it is not the candidate.
READ_BUFFER = 65536
STEPS = [
    # T1 (base input d7bc78e), B1 (base input 07a1aab) and P1 (the head arm alone) read this lane.
    Step("process", "comparisons", ["--process", "--iterations", "40"], "process", [Arm("base", None), Arm("head", None)]),
    # B1: the in-flight window end to end against the commit before PR #10.
    Step("endtoend", "comparisons", ["--broker", "--iterations", "10"], "endtoend",
         [Arm("base", "PrinczDispatcher-p64"), Arm("head", "PrinczDispatcher-p64")]),
    # C1: RabbitMQ through delay_proxy.py, so every AMQP round trip costs as with a broker on another machine.
    Step("endtoend-remote", "comparisons", ["--broker", "--iterations", "10"], "endtoend",
         [Arm("head", "PrinczDispatcher-p16"), Arm("head", "PrinczDispatcher-p16-batch"),
          Arm("head", "PrinczDispatcher-p64"), Arm("head", "PrinczDispatcher-p64-batch")], delay="broker"),
    # Through delay_proxy.py: C2's saved round trip has to cost 1 ms or more, so run it with delay_ms 0.5 or 1.0.
    Step("chain", "tuning", ["--stage", "chain", "--payloads", "512", "--iterations", "20"], "chain",
         [Arm("head", "drain-unchained-cb1"), Arm("head", "drain-chained-cb1"), Arm("head", "drain-unchained-cb4"), Arm("head", "drain-chained-cb4")],
         delay="database"),
    # A1H: the complete lane's rows as A1 had them.
    Step("storage", "comparisons", ["--storage", "--iterations", "10"], "",
         [Arm("head", "Princz-delete"), Arm("head", "EricksonLopez"), Arm("head", "Wolverine"), Arm("head", "Princz")]),
    # D1: the Princz row with the default read buffer and with a larger one. Its samples are the rounds: run it with 20.
    Step("readbuffer", "comparisons", ["--storage", "--iterations", "10"], "",
         [Arm("head", "Princz"), Arm("head", "Princz", f"rb{READ_BUFFER // 1024}k", f"Read Buffer Size={READ_BUFFER}")]),
]

# ---- What decides an item. A cell is (step, build, lane, row, payload bytes, batch); payload None takes the lane's only one.
# A BenchmarkDotNet cell is ("bdn", job, method).
#   Check("B1", "Process lane, 512 B: this build against the base commit", "rate", "faster",
#         ("process", "base", "process", "Princz", 512, 100), ("process", "head", "process", "Princz", 512, 100))
# rule: faster (B must beat A), not_slower (B must not lose to A), alloc_not_above (lowest samples), alloc_steadier
# (B's allocation spread, (max - min) / median over its samples, within STEADY_SPREAD and not above A's).
# ahead_share: the share of rounds a faster check needs B ahead in; 1.0 is every round.
# min_samples: the samples (rounds) each arm needs before the check decides anything; MIN_SAMPLES unless the item asks more.
# An item whose checks are all supporting (required=False) is a measurement for the owner, not a gate: its verdict is
# "measured", and the report prints the absolute numbers of every cell it reads.
Check = namedtuple("Check", "item text metric rule a b required min_gain ahead_share min_samples", defaults=(True, 0.0, 1.0, MIN_SAMPLES))

# The items of PLAN (B1, C1, C2, E1, A1, A2) were decided on 2026-11-12: docs/performance/decision-gates-2026-11-12.md
# has the runs and the decisions. What waits is from docs/performance/not-measured-2026-11-12.md, one run per item
# (--items): T1 and B1 compare against different base commits, and the runner each item needs differs.
ITEMS = {
    "T1": "A batch reuses its time limits (OutboxPhaseDeadline) instead of three new sources; base input = d7bc78e",
    "B1": "The dispatcher's in-flight window, fixed (ea2feda), on a quiet host; base input = 07a1aab",
    "C1": "Batch publish (OutboxOptions.BatchPublish) with the broker on another machine (RabbitMQ through delay_proxy.py)",
    "C2": "Save and next claim in one round trip (OutboxOptions.ClaimWithSave) at a database round trip of 1 ms or more",
    "D1": f"A larger Npgsql read buffer (Read Buffer Size={READ_BUFFER}) steadies the 8 KB read cells; 20 rounds",
    "A1H": "Owner question: DeleteMessage (Princz-delete) as the headline completion row; numbers, no gate",
    "P1": "Owner question: a single-process figure for the README (process lane); numbers, no gate",
}
B1_AHEAD_SHARE = 0.9
# What an item's question is asked against. A run against another base commit, or C2 at a shorter delay, answers a
# different question with believable numbers, so `inputs` stops such a manual run in the decide job, and `report` gives
# the item's checks "not measured" when host.json shows the run did not meet them. D1 asks for 20 samples per arm.
ITEM_BASES = {"T1": "d7bc78e", "B1": "07a1aab"}
ITEM_MIN_DELAY_MS = {"C2": 0.5}
D1_SAMPLES = 20


def _process(build, row):
    return ("process", build, "process", row, 512, 100)


def _endtoend(build, row, step="endtoend"):
    return (step, build, "endtoend", row, 512, 100)


def _remote(row):
    return _endtoend("head", row, "endtoend-remote")


def _chain(row):
    return ("chain", "head", "chain", row, 512, 100)


def _complete(row):
    return ("storage", "head", "complete", row, 512, 100)


def _read(build, batch):
    return ("readbuffer", build, "read", "Princz", 8192, batch)


_LARGE_BUFFER = f"head+rb{READ_BUFFER // 1024}k"
CHECKS = [
    Check("T1", "Process lane, 512 B: allocation per batch not above the commit before the change", "alloc", "alloc_not_above",
          _process("base", "Princz"), _process("head", "Princz")),
    Check("T1", "Process lane, 512 B: not slower than the commit before the change", "rate", "not_slower",
          _process("base", "Princz"), _process("head", "Princz")),

    # As before e4f74df, without the checks against other libraries and the BenchmarkDotNet ones (measured and decided).
    Check("B1", "Process lane, 512 B: this build against the base commit", "rate", "faster", _process("base", "Princz"), _process("head", "Princz"),
          ahead_share=B1_AHEAD_SHARE),
    Check("B1", "Process lane, 512 B: allocation per batch not above the base commit's", "alloc", "alloc_not_above",
          _process("base", "Princz"), _process("head", "Princz")),
    # The base commit has no parallelism-16 row, so the window is priced at 64. Both rows publish message by message.
    Check("B1", "End to end, 512 B x 100, parallelism 64: not below the base commit", "rate", "not_slower",
          _endtoend("base", "PrinczDispatcher-p64"), _endtoend("head", "PrinczDispatcher-p64")),
    # BenchmarkDotNet showed 1.5x the base's allocation when publishes complete later; this is the answer with a real broker.
    Check("B1", "End to end, 512 B x 100, parallelism 64: allocation per batch not above the base commit's", "alloc", "alloc_not_above",
          _endtoend("base", "PrinczDispatcher-p64"), _endtoend("head", "PrinczDispatcher-p64")),

    Check("C1", "End to end, remote broker, 512 B x 100, parallelism 16: batch path not slower than its per-message twin", "rate", "not_slower",
          _remote("PrinczDispatcher-p16"), _remote("PrinczDispatcher-p16-batch")),
    Check("C1", "End to end, remote broker, 512 B x 100, parallelism 64: batch path not slower than its per-message twin", "rate", "not_slower",
          _remote("PrinczDispatcher-p64"), _remote("PrinczDispatcher-p64-batch")),
    Check("C1", "End to end, remote broker, 512 B x 100, parallelism 16: batch path against per message", "rate", "faster",
          _remote("PrinczDispatcher-p16"), _remote("PrinczDispatcher-p16-batch"), required=False),

    Check("C2", "Drain, 512 B x 100, one lane, delayed database: chained at least 10% above unchained", "rate", "faster",
          _chain("drain-unchained-cb1"), _chain("drain-chained-cb1"), min_gain=0.10),
    Check("C2", "Drain, 512 B x 100, four lanes, delayed database: chained against unchained", "rate", "faster",
          _chain("drain-unchained-cb4"), _chain("drain-chained-cb4"), required=False, min_gain=0.10),

    Check("D1", "Read, 8 KB x 100: allocation steadier with the larger buffer", "alloc", "alloc_steadier", _read("head", 100), _read(_LARGE_BUFFER, 100), min_samples=D1_SAMPLES),
    Check("D1", "Read, 8 KB x 1: allocation steadier with the larger buffer", "alloc", "alloc_steadier", _read("head", 1), _read(_LARGE_BUFFER, 1), min_samples=D1_SAMPLES),
    Check("D1", "Read, 8 KB x 100: allocation not above the default buffer's", "alloc", "alloc_not_above", _read("head", 100), _read(_LARGE_BUFFER, 100), min_samples=D1_SAMPLES),
    Check("D1", "Read, 8 KB x 1: allocation not above the default buffer's", "alloc", "alloc_not_above", _read("head", 1), _read(_LARGE_BUFFER, 1), min_samples=D1_SAMPLES),
    Check("D1", "Read, 8 KB x 100: time against the default buffer", "time", "not_slower", _read("head", 100), _read(_LARGE_BUFFER, 100), required=False, min_samples=D1_SAMPLES),

    Check("A1H", "Complete, 512 B x 100: Princz-delete against Wolverine", "time", "not_slower", _complete("Wolverine"), _complete("Princz-delete"), required=False),
    Check("A1H", "Complete, 512 B x 100: Princz-delete against EricksonLopez", "time", "not_slower", _complete("EricksonLopez"), _complete("Princz-delete"),
          required=False),
    Check("A1H", "Complete, 512 B x 100: Princz (mark processed) against Wolverine", "time", "not_slower", _complete("Wolverine"), _complete("Princz"),
          required=False),
    Check("A1H", "Complete, 512 B x 100: Princz-delete against Princz (mark processed)", "time", "faster", _complete("Princz"), _complete("Princz-delete"),
          required=False),

    Check("P1", "Process lane, 512 B: Princz against Wolverine-envelope", "rate", "faster", _process("head", "Wolverine-envelope"), _process("head", "Princz"),
          required=False),
    Check("P1", "Process lane, 512 B: Princz against MassTransit-send-pipe", "rate", "faster", _process("head", "MassTransit-send-pipe"), _process("head", "Princz"),
          required=False),
    Check("P1", "Process lane, 512 B: Princz against SlimMessageBus-replica", "rate", "faster", _process("head", "SlimMessageBus-replica"),
          _process("head", "Princz"), required=False),
    Check("P1", "Process lane, 512 B: Princz against EricksonLopez-manual-dispatcher", "rate", "faster",
          _process("head", "EricksonLopez-manual-dispatcher"), _process("head", "Princz"), required=False),
]



# ---------------------------------------------------------------------------------------------------------- selection
def select_items(text):
    """The items a comma list names, in ITEMS order; empty names them all. An unknown name is an error."""
    names = [n.strip() for n in (text or "").split(",") if n.strip()]
    unknown = [n for n in names if n not in ITEMS]
    if unknown:
        raise SystemExit(f"unknown item(s) {', '.join(unknown)}; gates.py knows {', '.join(ITEMS) or 'none'}")
    return [item for item in ITEMS if not names or item in names]


def checks_of(items):
    return [c for c in CHECKS if c.item in items]


def arm_key(arm):
    """The build a cell of this arm carries: "head", "base", or "head+variant"."""
    return f"{arm.build}+{arm.variant}" if arm.variant else arm.build


def arm_name(arm):
    return f"{arm_key(arm)}-{arm.row}" if arm.row else arm_key(arm)


def _reads(check, step, arm):
    return any(cell[0] == step.name and cell[1] == arm_key(arm) and (arm.row is None or cell[3] == arm.row) for cell in (check.a, check.b))


def plan_steps(checks, names=""):
    """The steps, each with only the arms the checks read; steps no check reads are left out. names: a comma list of steps."""
    wanted = [n for n in names.split(",") if n] if names else []
    plan = []
    for step in STEPS:
        arms = [arm for arm in step.arms if any(_reads(c, step, arm) for c in checks)]
        if arms and (not wanted or step.name in wanted):
            plan.append(step._replace(arms=arms))
    return plan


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
        if len(a) < check.min_samples or len(b) < check.min_samples:
            return Verdict(MISSING, f"{len(a)} and {len(b)} samples, {check.min_samples} each are needed", a, b)
        low_a, low_b = min(a.values()), min(b.values())
        ok = low_b <= low_a * (1 + ALLOCATION_TOLERANCE)
        return Verdict(MET if ok else WORSE, f"lowest sample {low_b:,.0f} B against {low_a:,.0f} B ({low_b / low_a - 1:+.1%})" if low_a else f"lowest sample {low_b:,.0f} B", a, b)
    if check.rule == "alloc_steadier":
        return _judge_steadiness(a, b, check.min_samples)
    return (_judge_rounds if paired else _judge_ranges)(check, a, b, threshold)


def _judge_rounds(check, a, b, threshold):
    """The rule for arms measured in the same rounds: every round's ratio on one side, and their median large enough."""
    rounds = sorted(a.keys() & b.keys())
    if len(rounds) < check.min_samples:
        return Verdict(MISSING, f"{len(rounds)} rounds measured both arms, {check.min_samples} are needed", a, b)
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
    if len(a) < check.min_samples or len(b) < check.min_samples:
        return Verdict(MISSING, f"{len(a)} and {len(b)} samples, {check.min_samples} each are needed", a, b)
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


def _judge_steadiness(a, b, need=MIN_SAMPLES):
    """Whether B's allocation is steadier than A's: its spread over the samples ((max - min) / median) is within
    STEADY_SPREAD, so the comparison workflow could judge the cell, and not above A's. Worse: B spreads more than A
    and more than STEADY_SPREAD. Rounds need not pair: the spread of each arm is its own."""
    if len(a) < need or len(b) < need:
        return Verdict(MISSING, f"{len(a)} and {len(b)} samples, {need} each are needed", a, b)
    spread_a, spread_b = spread(list(a.values())), spread(list(b.values()))
    facts = f"spread {spread_b:.1%} against {spread_a:.1%} over {len(b)} and {len(a)} samples, steady means at most {STEADY_SPREAD:.0%}"
    if spread_b <= STEADY_SPREAD and spread_b <= spread_a:
        return Verdict(MET, f"steady: {facts}", a, b)
    if spread_b > spread_a and spread_b > STEADY_SPREAD:
        return Verdict(WORSE, f"less steady: {facts}", a, b)
    return Verdict(NOT_SHOWN, f"not steady enough: {facts}" if spread_b > STEADY_SPREAD else f"steady, but not steadier: {facts}", a, b)


def _reads_base(check):
    return any(cell and cell[1] == "base" for cell in (check.a, check.b))


def unmet_condition(check, host):
    """Why this run cannot answer the check's item, from host.json; "" when it can. The base commit counts only when
    host.json records it (a run by hand without --base-commit is taken at the owner's word)."""
    expected, measured = ITEM_BASES.get(check.item), host.get("base_commit") or ""
    if expected and _reads_base(check) and measured and not measured.startswith(expected):
        return f"measured against base commit {measured[:12]}, {check.item} compares against {expected}"
    least = ITEM_MIN_DELAY_MS.get(check.item)
    delay = host.get("delay_ms")
    if least is not None and delay is not None and delay < least:
        return f"delay {delay:g} ms each way, {check.item} needs at least {least:g} ms"
    return ""


def input_problems(items, base, delay_ms, rounds):
    """What keeps a manual run of these items from answering them: a base commit (a full id, resolved) or delay that is
    not the item's, two items that need different bases, or fewer rounds than a check needs."""
    problems = []
    bases = {item: ITEM_BASES[item] for item in items if item in ITEM_BASES and any(_reads_base(c) for c in checks_of([item]))}
    if len(set(bases.values())) > 1:
        problems.append(f"{' and '.join(bases)} compare against different base commits ({', '.join(f'{i} {b}' for i, b in bases.items())}): "
                        "start one run per item with the input items")
    else:
        for item, expected in bases.items():
            if not base.startswith(expected):
                problems.append(f"{item} compares against {expected}, but the base commit is {base[:12] or 'empty'}: set the input base to {expected}")
    for item, least in ITEM_MIN_DELAY_MS.items():
        if item in items and delay_ms < least:
            problems.append(f"{item} needs delay_ms of at least {least:g}, not {delay_ms:g}")
    for item in items:
        need = max((c.min_samples for c in checks_of([item])), default=MIN_SAMPLES)
        if rounds < need:
            problems.append(f"{item} needs rounds of at least {need}, not {rounds}")
    return problems


def item_verdict(verdicts):
    """verdicts: [(Check, Verdict)] of one item. An item with no required check is a measurement, not a gate."""
    required = [v for c, v in verdicts if c.required]
    if not required:
        return "not measured" if not verdicts or any(v.state == MISSING for _, v in verdicts) else "measured"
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


def figures(cells, checks):
    """Table lines with the absolute numbers of every cell the checks read, at every payload and batch the lane measured:
    what a README or a published comparison would quote. Medians over the rounds, with their range."""
    rows = list(dict.fromkeys(cell[:4] for c in checks for cell in (c.a, c.b) if cell[0] != "bdn"))
    keys = sorted((k for k in cells if k[:4] in rows), key=lambda k: (rows.index(k[:4]), k[4] or 0, k[5] or 0))
    if not keys:
        return []
    lines = ["Absolute numbers on this host (median of the rounds, range in brackets). Quote them with the host and the rounds.", "",
             "| Row (build) | Lane | Payload x batch | Messages per second | ms per operation | Allocated per operation |",
             "| --- | --- | --- | --- | --- | --- |"]
    for key in keys:
        cell = cells[key]
        lines.append(f"| {key[3]} ({key[1]}) | {key[2]} | {key[4]} B x {key[5]} | {describe(cell.get('rate', {}), 'rate')} | "
                     f"{describe(cell.get('time', {}), 'time')} | {describe(cell.get('alloc', {}), 'alloc')} |")
    return lines + [""]


def render(results, failures, host, bdn_table, read_split, noise, items=None, cells=None):
    items = ITEMS if items is None else items
    threshold = HOST_CLASSES[host["class"]]
    lines = ["# Decision gates", "",
             f"Plan: `{PLAN}`. Host class `{host['class']}`: a difference below {threshold:.0%} is not trusted here. "
             f"Rounds: {host.get('rounds', '?')}, base and pull request measured in turns. {host.get('cpu', '')}".strip(), ""]
    if host.get("base_commit"):
        lines += [f"Base commit `{host['base_commit']}`.", ""]
    if host.get("runner") or host.get("harness_cpus"):
        lines += [f"Runner `{host.get('runner') or 'not recorded'}`; harness on CPUs `{host.get('harness_cpus') or 'any'}`, "
                  f"PostgreSQL and RabbitMQ on CPUs `{host.get('services_cpus') or 'any'}`.", ""]
    if host.get("class_note"):
        lines += [f"**Host class:** {host['class_note']}", ""]
    lines += ["Read B against A round by round, not the absolute numbers. **gate met**: every required check passed, the change earned its place. "
              "**worse**: a required check lost in every round. **gate not met**: no harm shown and no gain shown, on this host. "
              "**measured**: an item with no required check, numbers for the owner. **not measured**: a measurement is missing or failed.", ""]
    if not items:
        lines += ["Nothing waits for a decision: `ITEMS` and `CHECKS` in `gates.py` are empty.", ""]
    lines += ["| Item | Change | Verdict | Why |", "| --- | --- | --- | --- |"] if items else []
    for item, title in items.items():
        verdicts = [(c, v) for c, v in results if c.item == item]
        verdict = item_verdict(verdicts)
        required = [(c, v) for c, v in verdicts if c.required]
        blocking = [f"{c.text}: {v.state}" for c, v in required if v.state != MET]
        if required:
            why = f"{len(required) - len(blocking)} of {len(required)} required checks passed" + (f". First open one: {blocking[0]}" if blocking else "")
        else:
            why = f"no gate: {len(verdicts)} supporting comparisons and the absolute numbers below"
        lines.append(f"| {item} | {title} | **{verdict}** | {why} |")
    lines.append("")
    if failures:
        lines += ["**Failed measurements:**", ""] + [f"- {f}" for f in failures] + [""]
    for item, title in items.items():
        lines += [f"## {item}: {title}", ""]
        of_item = [c for c, _ in results if c.item == item]
        if item in ITEM_BASES and any(_reads_base(c) for c in of_item):
            measured = host.get("base_commit")
            lines += [f"Base: measured against `{measured[:12] if measured else 'a commit host.json does not record'}`; "
                      f"{item} compares against `{ITEM_BASES[item]}`.", ""]
        if item in ITEM_MIN_DELAY_MS:
            lines += [f"Delay: {host.get('delay_ms', '?')} ms each way; {item} needs at least {ITEM_MIN_DELAY_MS[item]:g} ms.", ""]
        lines += ["| Check | A | B | Result |", "| --- | --- | --- | --- |"]
        for c, v in results:
            if c.item != item:
                continue
            metric = c.metric
            lines.append(f"| {c.text}{'' if c.required else ' (supporting)'} | {cell_name(c.a)}: {describe(v.a, metric)} | "
                         f"{cell_name(c.b)}: {describe(v.b, metric)} | **{v.state}**: {v.text} |")
        lines.append("")
        lines += figures(cells or {}, [c for c, _ in results if c.item == item])
    if bdn_table:
        lines += ["## BenchmarkDotNet: base and head in one session", "",
                  "Ratio is head against base; the Mann-Whitney column calls a difference only beyond its margin.", "", bdn_table.strip(), ""]
    if read_split:
        lines += ["## One-message read, split (--read-split)", ""]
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


DEDICATED_RUNNER = "xlarge"
DEDICATED_STEAL_PERCENT = 1.0


def host_class(requested, host, runs):
    """The host class the report may use, and a note when it is not the one asked for.

    On a CI runner (host.json records the runner), "dedicated" holds only on the xlarge runner with the harness pinned
    to its own cores and the mean steal of the harness processes under 1%. Elsewhere the owner's word stands."""
    if requested != "dedicated" or not host.get("runner"):
        return requested, ""
    steal = [r["steal_percent"] for r in runs if r.get("steal_percent") is not None]
    reasons = []
    if host["runner"] != DEDICATED_RUNNER:
        reasons.append(f"the runner is {host['runner']}, not {DEDICATED_RUNNER}")
    if not host.get("harness_cpus"):
        reasons.append("the harness was not pinned to its own cores")
    if not steal:
        reasons.append("no steal was recorded")
    elif statistics.mean(steal) >= DEDICATED_STEAL_PERCENT:
        reasons.append(f"the mean steal was {statistics.mean(steal):.2f}%, not under {DEDICATED_STEAL_PERCENT:g}%")
    if reasons:
        return "shared", f"`dedicated` was asked for and `shared` is used, because {'; '.join(reasons)}."
    return "dedicated", f"`dedicated`: {DEDICATED_RUNNER} runner, harness pinned, mean steal {statistics.mean(steal):.2f}%."


def report(args):
    root = Path(args.results)
    items = {item: ITEMS[item] for item in select_items(getattr(args, "items", ""))}
    checks = checks_of(items)
    cells, failures = load_rounds(root)
    bdn, bdn_failures = load_bdn(args.bdn)
    cells.update(bdn)
    failures += bdn_failures
    host = json.loads((root / "host.json").read_text(encoding="utf-8")) if (root / "host.json").is_file() else {}
    runs = [json.loads(p.read_text(encoding="utf-8")) for p in sorted(root.glob("rounds/*/round-*/*/run.json"))]
    host["class"], host["class_note"] = host_class(args.host_class, host, runs)
    threshold = HOST_CLASSES[host["class"]]
    # BenchmarkDotNet runs every launch of one job before the other's, so its launches are not pairs.
    results = []
    for c in checks:
        a, b = samples_of(cells, c.a, c.metric), samples_of(cells, c.b, c.metric)
        unmet = unmet_condition(c, host)
        results.append((c, Verdict(MISSING, unmet, a, b) if unmet else judge(c, a, b, threshold, paired=c.a[0] != "bdn")))
    tables = sorted(Path(args.bdn).glob("**/*-report-github.md")) if args.bdn else []
    read_split = [(p.parent.name, p.read_text(encoding="utf-8")) for p in sorted(root.glob("read-split/*/read-split.md"))]
    text = render(results, failures, host, tables[0].read_text(encoding="utf-8") if tables else "", read_split, noise_section(root), items, cells)
    Path(args.output).write_text(text, encoding="utf-8")
    if host["class_note"]:
        print(f"host class: {host['class_note']}")
    incomplete = False
    for item in items:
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
    """Prints what a workflow run of the selected items would measure: lanes (any step an item's checks read), bdn (any
    check on a BenchmarkDotNet cell) and base (any arm of the base commit, which then has to be built)."""
    checks = checks_of(select_items(getattr(args, "items", "")))
    plan = plan_steps(checks)
    print(f"lanes={'true' if plan else 'false'}")
    print(f"bdn={'true' if any(c.a[0] == 'bdn' or c.b[0] == 'bdn' for c in checks) else 'false'}")
    print(f"base={'true' if any(arm.build == 'base' for step in plan for arm in step.arms) or any(c.a[:2] == ('bdn', 'base') for c in checks) else 'false'}")
    return 0


def inputs(args):
    """Exits 1, naming each problem, when a manual run's inputs cannot answer its items (input_problems)."""
    problems = input_problems(select_items(args.items), args.base, args.delay_ms, args.rounds)
    for problem in problems:
        print(problem, file=sys.stderr)
    return 1 if problems else 0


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


def delayed_amqp(uri, port):
    """The broker address with host and port replaced by the local proxy's, user and path kept."""
    parts = urlsplit(uri)
    user = parts.netloc.rsplit("@", 1)[0] + "@" if "@" in parts.netloc else ""
    return urlunsplit(parts._replace(netloc=f"{user}127.0.0.1:{port}"))


def _start_proxy(listen_port, host, port, delay_ms, cpus):
    command = [sys.executable, str(Path(__file__).with_name("delay_proxy.py")), str(listen_port), host, str(port), str(delay_ms)]
    return subprocess.Popen((["taskset", "-c", cpus] if cpus else []) + command)


def run(args):
    root = Path(args.output).resolve()
    root.mkdir(parents=True, exist_ok=True)
    harness = {("comparisons", "head"): args.head_comparisons, ("comparisons", "base"): args.base_comparisons, ("tuning", "head"): args.head_tuning}
    items = select_items(args.items)
    steps = plan_steps(checks_of(items), args.steps)
    missing = sorted({f"--{a.build}-{s.harness}" for s in steps for a in s.arms if not harness.get((s.harness, a.build))})
    if missing:
        raise SystemExit(f"the selected items need {', '.join(missing)}")
    perf = _perf_available()
    cpus = os.environ.get("GATES_HARNESS_CPUS", "")
    # The proxies stand in for the network and the remote host, so they run beside the services, not on the harness's cores.
    proxy_cpus = os.environ.get("GATES_PROXY_CPUS", "")
    connection = os.environ.get("OUTBOX_COMPARISON_CONNECTION", DEFAULT_CONNECTION)
    amqp = os.environ.get("OUTBOX_COMPARISON_AMQP", DEFAULT_AMQP)
    rabbitmq = os.environ.get("OUTBOX_COMPARISON_RABBITMQ", DEFAULT_RABBITMQ)
    proxies, delayed_connection, delayed_broker = [], None, {}
    if any(s.delay == "database" for s in steps):
        target = dict(part.split("=", 1) for part in connection.split(";") if "=" in part)
        proxies.append(_start_proxy(args.proxy_port, target.get("Host", "127.0.0.1"), target.get("Port", "5432"), args.delay_ms, proxy_cpus))
        delayed_connection = re.sub(r"Host=[^;]*", "Host=127.0.0.1", re.sub(r"Port=\d+", f"Port={args.proxy_port}", connection))
    if any(s.delay == "broker" for s in steps):
        # One proxy for both clients: RabbitMQ.Client (PrinczDispatcher-* rows, the raw consumer) and MassTransit's bus.
        target = urlsplit(amqp)
        proxies.append(_start_proxy(args.broker_proxy_port, target.hostname or "127.0.0.1", target.port or 5672, args.broker_delay_ms, proxy_cpus))
        delayed_broker = {"OUTBOX_COMPARISON_AMQP": delayed_amqp(amqp, args.broker_proxy_port),
                          "OUTBOX_COMPARISON_RABBITMQ": delayed_amqp(rabbitmq, args.broker_proxy_port)}
    if proxies:
        time.sleep(1)
    cpu = next((line.split(":", 1)[1].strip() for line in open("/proc/cpuinfo", encoding="utf-8") if line.startswith("model name")), "")
    (root / "host.json").write_text(json.dumps({"rounds": args.rounds, "cpu": f"{cpu}, {os.cpu_count()} logical CPUs.", "perf": perf,
                                                "delay_ms": args.delay_ms, "broker_delay_ms": args.broker_delay_ms, "harness_cpus": cpus,
                                                "services_cpus": os.environ.get("GATES_SERVICES_CPUS", ""), "runner": os.environ.get("GATES_RUNNER", ""),
                                                "items": items, "steps": [s.name for s in steps],
                                                "base_commit": getattr(args, "base_commit", "") if any(a.build == "base" for s in steps for a in s.arms) else ""}),
                                     encoding="utf-8")
    print(f"items {', '.join(items)}; steps {', '.join(f'{s.name} ({len(s.arms)} arms)' for s in steps) or 'none'}", flush=True)
    failed = 0
    try:
        for round_number in range(1, args.rounds + 1):
            for step in steps:
                # The order turns with the round, so no arm always runs first or always follows the same neighbour.
                shift = (round_number - 1) % len(step.arms)
                for arm in step.arms[shift:] + step.arms[:shift]:
                    name = arm_name(arm)
                    arm_dir = root / "rounds" / step.name / f"round-{round_number:02d}" / name
                    env = dict(os.environ)
                    command = ["dotnet", harness[(step.harness, arm.build)], *step.args, "--samples", "1", "--output", str(arm_dir / step.lane)]
                    if step.harness == "tuning":
                        command += ["--only", arm.row]
                    elif arm.row:
                        env["OUTBOX_COMPARISON_LIBRARIES"] = arm.row
                    if step.delay == "database":
                        env["OUTBOX_COMPARISON_CONNECTION"] = delayed_connection
                    elif step.delay == "broker":
                        env.update(delayed_broker)
                    if arm.connection:
                        env["OUTBOX_COMPARISON_CONNECTION"] = env.get("OUTBOX_COMPARISON_CONNECTION", connection).rstrip(";") + ";" + arm.connection
                    failed += _run_arm(command, env, arm_dir, {"step": step.name, "round": round_number, "arm": name, "build": arm_key(arm)}, perf, cpus) != 0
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
        for proxy in proxies:
            proxy.terminate()
    print(f"{failed} failed runs")
    return 0


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    commands = parser.add_subparsers(dest="command", required=True)
    r = commands.add_parser("run")
    r.add_argument("output")
    r.add_argument("--head-comparisons", required=True)
    r.add_argument("--base-comparisons", help="needed only when a selected item reads the base commit")
    r.add_argument("--head-tuning", help="needed only when a selected item reads the chain stage")
    r.add_argument("--base-commit", default=os.environ.get("GATES_BASE_COMMIT", ""),
                   help="the full id of the base build, recorded in host.json and checked against the item's base")
    r.add_argument("--rounds", type=int, default=10)
    r.add_argument("--items", default="", help="comma list of ITEMS to measure; empty measures them all")
    r.add_argument("--steps", default="", help="comma list of steps, to run a part of what the items need")
    r.add_argument("--delay-ms", type=float, default=0.25, help="delay in front of PostgreSQL for steps with delay database, ms each way")
    r.add_argument("--proxy-port", type=int, default=55440)
    r.add_argument("--broker-delay-ms", type=float, default=0.25, help="delay in front of RabbitMQ for steps with delay broker, ms each way")
    r.add_argument("--broker-proxy-port", type=int, default=55441)
    r.add_argument("--read-split", type=int, default=0, help="iterations of the read-split probe after the rounds, 0 to skip")
    r.set_defaults(action=run)
    p = commands.add_parser("report")
    p.add_argument("results")
    p.add_argument("output")
    p.add_argument("--host-class", choices=HOST_CLASSES, default="shared")
    p.add_argument("--bdn")
    p.add_argument("--items", default="", help="comma list of ITEMS to report; empty reports them all")
    p.set_defaults(action=report)
    e = commands.add_parser("experiments")
    e.add_argument("output")
    e.add_argument("--e3-base", help="E3 results of the base commit")
    e.add_argument("--e3", help="E3 results of this build, default path")
    e.add_argument("--e3-batch", help="E3 results of this build with --batch-publish")
    e.set_defaults(action=experiments)
    n = commands.add_parser("pending")
    n.add_argument("--items", default="")
    n.set_defaults(action=pending)
    i = commands.add_parser("inputs", help="check a manual run's inputs against its items (ci/gates-decide.sh)")
    i.add_argument("--items", default="")
    i.add_argument("--base", default="", help="the resolved full id of the base commit")
    i.add_argument("--delay-ms", type=float, default=0.25)
    i.add_argument("--rounds", type=int, default=10)
    i.set_defaults(action=inputs)
    args = parser.parse_args()
    return args.action(args)


if __name__ == "__main__":
    sys.exit(main())
