#!/usr/bin/env python3
"""Pairs the micro-optimization benchmarks' arms and says, per audit item, what the rounds showed.

  micro.py report BDN_ARTIFACTS OUTPUT_MD [--host-class shared|dedicated|bare-metal] [--session DIR]

The benchmarks are the classes of Princz.Outbox.Benchmark/Benchmarks/Micro. One class is one item of
docs/performance/micro-optimization-audit.md: its name starts with the item's id, its Control method is the code before
the change and every other method is a candidate. OUTBOX_MICRO_ROUNDS repeats every case, and BenchmarkDotNet runs the
arms of one round next to each other, so each round gives one ratio of a candidate to its control. Those ratios are
judged with the rule of benchmarks/Outbox.Gates/gates.py: a candidate is faster when it is ahead in every round (nine of
ten) and the median gain is at least what the host class can show. Allocation compares the lowest sample of each arm.

--session reads a base-and-head session of benchmarks/Outbox.Gates (the dispatcher through the library as it was before
the audit and as it is now); its launches are not paired, so its ranges are judged.

Exit 0 when every case could be judged, 2 when a measurement is missing or failed. Standard library only.
"""
import argparse
import json
import re
import statistics
import sys
from collections import namedtuple
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent.parent / "Outbox.Gates"))
import gates  # noqa: E402  (the judging rule lives there, and one rule is enough)

AUDIT = "docs/performance/micro-optimization-audit.md"
# Item id -> (what changes, where the audit left it). M is the audit's rank; N is an idea found after it.
ITEMS = {
    "M01": ("Read ids from descriptors in the Npgsql store", "applied"),
    "M02": ("Decode the id's timestamp without a big-endian copy", "applied"),
    "M03": ("Size the RabbitMQ and Kafka waiter arrays by the in-flight window", "follow-up"),
    "M04": ("Pack the dispatcher's private publish result (32 B to 24 B)", "applied"),
    "M05": ("Keep the Npgsql insert holders as values in their list", "applied"),
    "M06": ("Enumerate large values by readonly reference", "applied"),
    "M07": ("Sequential layout for the batch descriptor (64 B to 60 B)", "applied"),
    "M08": ("Compare purge ids with Guid.CompareTo", "applied"),
    "M09": ("Skip zeroing the ownership check's stack scratch", "applied"),
    "M10": ("Fetch a failed row once", "applied"),
    "M11": ("Embed the Dekaf header state in its waiter", "follow-up"),
    "M12": ("Cap the Dekaf free list and track live waiters", "follow-up"),
    "M13": ("Value slots in the RabbitMQ channel array", "follow-up"),
    "M14": ("Value entries for a bound context's pending events", "follow-up"),
    "M15": ("Return dead-letter rows as values", "follow-up"),
    "M16": ("Store partition catalog pairs as values", "follow-up"),
    "M17": ("Format a type id straight to UTF-8", "follow-up"),
    "M18": ("Unsafe.SkipInit on the timestamp buffer", "left out"),
    "M19": ("Force inlining of the timestamp reader", "left out"),
    "M20": ("Repack the public retry row's nullable delay", "left out"),
    "M21": ("Hand-vectorize the id search", "left out"),
    "M22": ("Monotonic ULIDs", "left out"),
    "M23": ("Read ids, not rows, in the dispatcher", "follow-up"),
    "M24": ("Split the Dekaf append result into out values", "left out"),
    "N01": ("Ownership check: one merge walk instead of two sorts", "new"),
    "N02": ("Copy a batch's ids with one liveness check", "new"),
    "N03": ("Clear only the outcome slots a batch used", "new"),
    "N04": ("Fetch the row in Classify only when it is read", "new"),
    "N05": ("Reserve the payload slab once in CopyFrom", "new"),
    "N06": ("Content type bytes by format, not by text lookup", "new"),
    "N07": ("Time-order check on ticks", "new"),
    "N08": ("Type id from a generic static field", "new"),
    "N09": ("JSON writer in a thread slot instead of an object pool", "new"),
    "N11": ("Read batch.Count once per in-flight window", "new"),
    "N12": ("Five clock readings per batch instead of eight", "new"),
    "N13": ("Pending flag in front of the notifier's channel", "new"),
    "N14": ("Kafka: return the waiter's task instead of awaiting it", "new"),
    "N15": ("NATS and AMQP 1.0: one state machine per publish instead of two", "new"),
    "N16": ("Kafka: in-flight set as a slot list, count outside the lock", "new"),
    "N17": ("RabbitMQ: count sends with interlocked operations", "new"),
    "N18": ("RabbitMQ: unconfirmed sends in a ring by sequence number", "new"),
    "N19": ("Batch writer: clear only the inserts a unit bound", "new"),
    "N20": ("EF unit of work: compare-exchange instead of a semaphore", "new"),
    "N21": ("One clock reading per unit of work", "new"),
}
# Arms of an applied item that the library does not have: judged as candidates, not as the applied change.
REFINEMENTS = {("M02", "DirectRead")}
CONTROL = "Control"
FASTER, LEVEL, SLOWER, MISSING = "faster", "no difference shown", "slower", "not measured"
STATES = {gates.MET: FASTER, gates.NOT_SHOWN: LEVEL, gates.UNCLEAR: LEVEL, gates.WORSE: SLOWER, gates.MISSING: MISSING}
Arm = namedtuple("Arm", "item case method")
Row = namedtuple("Row", "item case arm state text control candidate bytes_before bytes_after")


def recommend(decision, speed, bytes_before, bytes_after):
    """What to do with one arm, given the audit's decision for its item and what the rounds showed.

    decision: "applied" (already in the library), "follow-up", "left out" or "new" (candidates the library does not have).
    speed: FASTER, LEVEL, SLOWER or MISSING. bytes_before, bytes_after: allocated bytes per operation, lowest sample.
    Returns a short text for the report's last column, or "" to leave the cell to the reader.
    """
    if speed == MISSING:
        return "measure again"
    known = bytes_before is not None and bytes_after is not None
    saves, costs = known and bytes_after < bytes_before, known and bytes_after > bytes_before
    if (speed == FASTER and costs) or (speed == SLOWER and saves):
        return ""  # time against memory: the rounds cannot settle a trade
    gain = speed == FASTER or (speed == LEVEL and saves)
    loss = speed == SLOWER or (speed == LEVEL and costs)
    if decision == "applied":
        return "keep" if gain else "revert" if loss else "keep unless the old code reads better"
    if decision == "left out":
        return "reconsider" if gain else "stays left out"
    return "apply" if gain else "drop" if loss else "drop, or measure on a quieter host"


# ---------------------------------------------------------------------------------------------------------- loading
def _parameters(text):
    """'Count=100&Round=2', as BenchmarkDotNet's full JSON writes it -> ('Count=100', 2). No Round counts as round 1."""
    rest, round_number = [], 1
    for part in filter(None, (p.strip() for p in re.split("[&,]", text or ""))):
        name, _, value = part.partition("=")
        if name == "Round":
            round_number = int(value)
        else:
            rest.append(part)
    return ", ".join(rest), round_number


def load(directory):
    """Returns ({Arm: {"ns": {round: median ns}, "alloc": {round: bytes}}}, [failed cases])."""
    cells, failures = {}, []
    for report in sorted(Path(directory).glob("**/*-report-full.json")):
        for benchmark in json.loads(report.read_text(encoding="utf-8"))["Benchmarks"]:
            item = re.match(r"[MN]\d+", benchmark["Type"])
            if not item:
                continue
            case, round_number = _parameters(benchmark.get("Parameters"))
            arm = Arm(item.group(0), case, benchmark["Method"])
            if not benchmark.get("Statistics"):
                failures.append(f"{benchmark['Type']}.{arm.method} ({benchmark.get('Parameters') or 'no parameters'}) produced no result.")
                continue
            cell = cells.setdefault(arm, {"ns": {}, "alloc": {}})
            cell["ns"][round_number] = benchmark["Statistics"]["Median"]
            memory = benchmark.get("Memory") or {}
            if memory.get("BytesAllocatedPerOperation") is not None:
                cell["alloc"][round_number] = memory["BytesAllocatedPerOperation"]
    return cells, failures


# ---------------------------------------------------------------------------------------------------------- judging
def judge(cells, threshold):
    """One Row per candidate arm and case, in item order."""
    rows = []
    for arm in sorted(cells):
        if arm.method == CONTROL:
            continue
        control, candidate = cells.get(arm._replace(method=CONTROL), {"ns": {}, "alloc": {}}), cells[arm]
        check = gates.Check(arm.item, arm.method, "ns", "faster", None, None, ahead_share=0.9)
        verdict = gates.judge(check, control["ns"], candidate["ns"], threshold)
        before, after = (min(c["alloc"].values()) if c["alloc"] else None for c in (control, candidate))
        rows.append(Row(arm.item, arm.case, arm.method, STATES[verdict.state], verdict.text, control["ns"], candidate["ns"], before, after))
    return rows


def judge_session(directory, threshold):
    """The dispatcher benchmarks of Outbox.Gates, base job against head job. Launches are not paired."""
    cells, failures = gates.load_bdn(directory)
    rows = []
    for key in sorted(k for k in cells if k[1] == "head"):
        base, head = cells.get(("bdn", "base", key[2]), {}).get("ns", {}), cells[key]["ns"]
        check = gates.Check("session", key[2], "ns", "faster", None, None)
        verdict = gates.judge(check, base, head, threshold, paired=False)
        rows.append(Row("session", "", key[2], STATES[verdict.state], verdict.text, base, head, None, None))
    return rows, failures


def item_state(rows):
    """An item's arms can differ; this is the best any arm showed, and 'slower' only when every arm lost."""
    states = {row.state for row in rows}
    for state in (MISSING, FASTER):
        if state in states:
            return state
    return SLOWER if states == {SLOWER} else LEVEL


# ---------------------------------------------------------------------------------------------------------- report
def _time(values):
    if not values:
        return "no samples"
    v = list(values.values())
    middle = statistics.median(v)
    unit, scale = ("µs", 1e3) if middle >= 1e4 else ("ns", 1)
    return f"{middle / scale:,.1f} {unit} ({min(v) / scale:,.1f} to {max(v) / scale:,.1f}, n={len(v)})"


def _bytes(before, after):
    if before is None or after is None:
        return "not read"
    return f"{before:,} B" if before == after else f"{before:,} B to {after:,} B"


def render(rows, session, failures, host_class):
    threshold = gates.HOST_CLASSES[host_class]
    rounds = max((len(row.candidate) for row in rows), default=0)
    lines = ["# Micro-optimization benchmarks", "",
             f"Items: `{AUDIT}`. Host class `{host_class}`: a difference below {threshold:.0%} is not trusted here. Rounds: {rounds}.", "",
             "One operation is one batch (see each benchmark's summary), so read the change, not the absolute time. "
             f"**{FASTER}**: ahead in every round (nine of ten) by at least the threshold. **{SLOWER}**: behind in every round by at least it. "
             f"**{LEVEL}**: neither, on this host. **{MISSING}**: an arm or its control has fewer than {gates.MIN_SAMPLES} rounds.", "",
             "| Item | Change | Audit | Arms | Result |", "| --- | --- | --- | --- | --- |"]
    for item, (title, decision) in ITEMS.items():
        mine = [row for row in rows if row.item == item]
        arms = ", ".join(dict.fromkeys(row.arm for row in mine)) or "none ran"
        lines.append(f"| {item} | {title} | {decision} | {arms} | **{item_state(mine) if mine else MISSING}** |")
    unknown = sorted({row.item for row in rows} - ITEMS.keys())
    if unknown:
        lines += ["", f"Benchmarks without an entry in `ITEMS`: {', '.join(unknown)}."]
    lines.append("")
    if failures:
        lines += ["**Failed measurements:**", ""] + [f"- {f}" for f in failures] + [""]
    lines += ["## Every arm", "", "| Item | Case | Arm | Control | Candidate | Allocated | Result | Recommendation |",
              "| --- | --- | --- | --- | --- | --- | --- | --- |"]
    for row in rows:
        decision = "follow-up" if (row.item, row.arm) in REFINEMENTS else ITEMS.get(row.item, ("", "new"))[1]
        advice = recommend(decision, row.state, row.bytes_before, row.bytes_after) or "owner decides"
        lines.append(f"| {row.item} | {row.case or 'one case'} | {row.arm} | {_time(row.control)} | {_time(row.candidate)} | "
                     f"{_bytes(row.bytes_before, row.bytes_after)} | **{row.state}**: {row.text} | {advice} |")
    lines.append("")
    if session:
        lines += ["## The dispatcher, before the audit and now", "",
                  "`benchmarks/Outbox.Gates` built against the commit before the audit (base) and against this one (head): one batch of "
                  "100 through the real dispatcher with a memory store. The launches of one job run before the other's, so the ranges are judged.", "",
                  "| Benchmark | Base | Head | Result |", "| --- | --- | --- | --- |"]
        lines += [f"| {row.arm} | {_time(row.control)} | {_time(row.candidate)} | **{row.state}**: {row.text} |" for row in session]
        lines.append("")
    return "\n".join(lines)


def report(args):
    threshold = gates.HOST_CLASSES[args.host_class]
    cells, failures = load(args.results)
    rows = judge(cells, threshold)
    session = []
    if args.session:
        session, session_failures = judge_session(args.session, threshold)
        failures += session_failures
    Path(args.output).write_text(render(rows, session, failures, args.host_class), encoding="utf-8")
    missing = [row for row in rows + session if row.state == MISSING] + [item for item in ITEMS if not any(row.item == item for row in rows)]
    return 2 if failures or missing else 0


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    commands = parser.add_subparsers(dest="command", required=True)
    r = commands.add_parser("report")
    r.add_argument("results", help="the --artifacts directory of the BenchmarkDotNet run")
    r.add_argument("output")
    r.add_argument("--host-class", choices=gates.HOST_CLASSES, default="shared")
    r.add_argument("--session", help="the --artifacts directory of an Outbox.Gates base-and-head session")
    args = parser.parse_args()
    return report(args)


if __name__ == "__main__":
    sys.exit(main())
