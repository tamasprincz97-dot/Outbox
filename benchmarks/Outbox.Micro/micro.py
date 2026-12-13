#!/usr/bin/env python3
"""Pairs the micro-optimization benchmarks' arms and says, per audit item, what the rounds showed.

  micro.py report BDN_ARTIFACTS OUTPUT_MD [--host-class shared|dedicated|bare-metal] [--session DIR]

The benchmarks are the classes of Princz.Outbox.Benchmark/Benchmarks/Micro. One class is one item of ITEMS below (the
audit of 2026-11-16 that first listed them, micro-optimization-audit.md, was removed in c685dd8; what shipped is in
docs/performance/release-notes.md): its name starts with the item's id, its Control method is the code before the change
and every other method is a candidate, except ControlAgain: a second copy of Control (A/A) whose differences are the
host's, reported apart as a calibration of the threshold. A class may have a second control, Control<Suffix>: a
candidate whose name ends in <Suffix> is judged against it instead (N09's ThreadSlotAlternating against
ControlAlternating). OUTBOX_MICRO_ROUNDS repeats every case, and
BenchmarkDotNet runs the arms of one round next to each other, so each round gives one ratio of a candidate to its
control. Those ratios are judged with the rule of benchmarks/Outbox.Gates/gates.py: a candidate is faster when it is ahead
in every round (nine of ten) and the median gain is at least what the host class can show, slower when it is behind in as
many. Allocation compares the lowest sample of each arm.

Pairing cancels what the host does over time: a slow minute lands on both arms of a round. It does not cancel a process
that lands in a speed mode of its own, because each arm runs in its own process and the mode belongs to that process, not
to the round. An arm whose processes are steady within themselves but whose round medians fall into such modes, and whose rounds
lie on both sides of the threshold (or of minus it) so that the modes can move the verdict, is marked
"launch modes: owner decides" and gets no recommendation; nor does a candidate whose Control is marked.

--session reads a base-and-head session of benchmarks/Outbox.Gates (the dispatcher through the library as it was before
the audit and as it is now). With OUTBOX_GATES_ROUNDS its rounds run base and head next to each other and are judged
paired; without, its launches are not paired and its ranges are judged.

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

AUDIT = "ITEMS in benchmarks/Outbox.Micro/micro.py"
# Item id -> (what changes, where it stands). M is the rank in the audit of 2026-11-16; N is an idea found after it.
# "applied": in the library (release-notes.md); "left out": not applied, or applied and reverted.
ITEMS = {
    "M01": ("Read ids from descriptors in the Npgsql store", "applied"),
    "M02": ("Decode the id's timestamp without a big-endian copy", "applied"),
    "M03": ("Size the RabbitMQ and Kafka waiter arrays by the in-flight window", "left out"),
    "M04": ("Pack the dispatcher's private publish result (32 B to 24 B)", "applied"),
    "M05": ("Keep the Npgsql insert holders as values in their list", "applied"),
    "M06": ("Enumerate large values by readonly reference", "applied"),
    "M07": ("Sequential layout for the batch descriptor (64 B to 60 B)", "applied"),
    "M08": ("Compare purge ids with Guid.CompareTo", "applied"),
    "M09": ("Skip zeroing the ownership check's stack scratch", "applied"),
    "M10": ("Fetch a failed row once", "applied"),
    "M11": ("Embed the Dekaf header state in its waiter", "applied"),
    "M12": ("Cap the Dekaf free list and track live waiters", "left out"),
    "M13": ("Value slots in the RabbitMQ channel array", "left out"),
    "M14": ("Value entries for a bound context's pending events", "applied"),
    "M15": ("Return dead-letter rows as values", "applied"),
    "M16": ("Store partition catalog pairs as values", "left out"),
    "M17": ("Format a type id straight to UTF-8", "applied"),
    "M18": ("Unsafe.SkipInit on the timestamp buffer", "applied"),
    "M19": ("Force inlining of the timestamp reader", "left out"),
    "M20": ("Repack the public retry row's nullable delay", "applied"),
    "M21": ("Search the batch's ids as a span on a routing miss", "applied"),
    "M22": ("Monotonic ULIDs", "left out"),
    "M23": ("Read ids, not rows, in the dispatcher", "applied"),
    "M24": ("Split the Dekaf append result into out values", "left out"),
    "N01": ("Ownership check: one merge walk in batch order, sorts as the fallback", "applied"),
    "N02": ("Copy a batch's ids with one liveness check", "applied"),
    "N03": ("Clear only the outcome slots a batch used", "applied"),
    "N04": ("Fetch the row in Classify only when it is read", "applied"),
    "N05": ("Reserve the payload slab once in CopyFrom", "applied"),
    "N06": ("Content type bytes by format, not by text lookup", "applied"),
    "N07": ("Time-order check on ticks", "applied"),
    "N08": ("Type id from a generic static field", "applied"),
    "N09": ("JSON writer in a thread slot instead of an object pool", "applied"),
    "N11": ("Read batch.Count once per in-flight window", "applied"),
    "N12": ("Five clock readings per batch instead of eight", "applied"),
    "N13": ("Pending flag in front of the notifier's channel", "applied"),
    "N14": ("Kafka: return the waiter's task instead of awaiting it", "applied"),
    "N15": ("NATS and AMQP 1.0: one state machine per publish instead of two", "applied"),
    "N16": ("Kafka: in-flight set as a slot list, count outside the lock", "applied"),
    "N17": ("RabbitMQ: count sends with interlocked operations", "applied"),
    "N18": ("RabbitMQ: unconfirmed sends in a ring by sequence number", "applied"),
    "N19": ("Batch writer: clear only the inserts a unit bound", "applied"),
    "N20": ("EF unit of work: compare-exchange instead of a semaphore", "applied"),
    "N21": ("One clock reading per unit of work", "applied"),
    # Informational: per-type serializers shipped, and neither arm is the code before them (Control is the shipped writer
    # without a selector), so a verdict prices the selector and does not say revert.
    "N22": ("Per-type serializers: what a selector costs the Array writer", "informational"),
    "N23": ("Wolverine: wait for a pending send with Task.WaitAsync or ValueTaskSupplement WhenAny", "applied"),
    "N24": ("Kafka: keep a second payload array for alternating lengths", "applied"),
    "N25": ("AMQP 1.0: count sends with interlocked operations instead of a read lock", "applied"),
    # Informational: Control is the DotNext lock the channel used before D1. D1 (owner, 2026-12-02) shipped SemaphoreSlim,
    # so these rounds apply neither arm: the owner's run on a quiet Linux host compares Own with Semaphore, the Yield cases
    # for bytes per contended acquire and the Try cases for TrySend's uncontended path.
    "N26": ("RabbitMQ 0.9.1: SemaphoreSlim (shipped, D1) or an own lock instead of the DotNext send lock", "informational"),
    # Informational: Control is the notifier before the wake relay, Relayed the shipped relay. Measurement plan B10 decides:
    # Relayed slower by 3% or more at 4 or 16 threads in 9 of 10 rounds, or allocating, moves the relay's re-arm point.
    "N27": ("A producer's signal while a relayed drain reads the notifier, against a notifier left pending", "informational"),
    # N28 (497df7a) shipped both: GenericStatic in front of the dictionary for the per-delivery lookup, Direct for the first one.
    "N28": ("Inbox consumer id: a static first-type cache and a string-free first hash", "applied"),
    # B12 (bfc0bd0) shipped DeadlineWait; Direct, an await with no deadline, is the floor (INFORMATIONAL_ARMS).
    "N29": ("AMQP 1.0: a pooled deadline wait instead of Task.WaitAsync and ContinueWith", "applied"),
    # The review of 2026-12-09's three-arm notifier comparison: Control is the channel notifier before P08 (ab913e8),
    # WakeEvent the shipped AsyncWakeEvent notifier, DotNext the external control (INFORMATIONAL_ARMS). Pending and
    # Suspended wakes (one real suspension each) at 1 and 4 lanes, one notifier per lane; B/op is bytes per wake.
    "N30": ("Notifier: the shipped wake event against the old channel, with DotNext's auto-reset event as control", "applied"),
    "I01": ("Interop: the MassTransit envelope against the stored bytes, per message", "new"),
    "I02": ("Interop: a Wolverine-native AMQP property setup against a plain one", "new"),
    "I03": ("Interop: AMQP 1.0 Wolverine-native message construction against plain JSON", "new"),
    "I04": ("Interop: Confluent Kafka MassTransit rider header setup against plain JSON", "new"),
    "I05": ("Interop: Dekaf Kafka MassTransit rider header setup against plain JSON", "new"),
    "I06": ("Interop: NATS Wolverine-native header setup against plain JSON", "new"),
    "P01": ("ProtoPromise: the per-message publish method as async Promise, Task and ValueTask", "new"),
    "P03": ("ProtoPromise: the RabbitMQ publisher's two async layers per message as promises", "new"),
    "P04": ("ProtoPromise: the per-message publish method with confirms on another thread", "new"),
    "P06": ("ProtoPromise: AsyncLock instead of DotNext's AsyncExclusiveLock for the send lock", "new"),
    # Informational: diagnostic for Stage 1 (docs/performance/protopromise-stage1-plan-2026-12-07.md); the end-to-end
    # totals decide adoption.
    "P07": ("Stage 1: what a scheduled resume costs the pooling and the shared-pool ValueTask builders", "informational"),
    # ProtoPromise adoption, 2026-12-09 (docs/performance/protopromise-adoption-candidates-2026-12-09.md). P08 shipped on its
    # allocation (about 98 B less per worker wake); its time is for the owner's Linux run. P09's pool is not wired in.
    "P08": ("ProtoPromise adoption: the notifier's wait on an auto-reset event instead of a bounded channel", "applied"),
    "P09": ("ProtoPromise adoption: an intrusive spin-locked pool instead of a locked array or stack", "informational"),
}
# Arms of an applied item that the library does not have: judged as candidates, not as the applied change.
REFINEMENTS = {("M02", "DirectRead"), ("M15", "ValueRows"), ("M21", "SpanIndexOf"), ("M21", "Vector128Compare"),
               ("M23", "IdPerRow"), ("N01", "MergeWalk"), ("N23", "WhenAny"), ("N28", "Snapshot")}
# Diagnostic arms: measured for the record, never recommended (docs/performance/protopromise-stage1-plan-2026-12-07.md).
# N29's Direct awaits the send with no deadline: the floor of both waits, not a change anyone would apply.
# N30's DotNext is the review's external control for the notifier, a package the library does not use.
INFORMATIONAL_ARMS = {("P01", "SharedPoolGeneric"), ("P04", "SharedPoolGeneric"), ("N29", "Direct"), ("N30", "DotNext")}
# Items whose cases run contending threads: item -> the parameter that counts them. A case with more threads than the
# runner's cores minus one (physical cores where recorded) measures the scheduler, not the change, so it is reported and
# not judged. Such an item is judged by its cases above one thread; its one-thread case shows the uncontended cost only.
CONTENDED = {"N25": "Threads", "N27": "Threads", "P09": "Threads"}
CONTROL = "Control"
CALIBRATION = "ControlAgain"  # the A/A arm: the same code as Control
FASTER, LEVEL, SLOWER, MISSING = "faster", "no difference shown", "slower", "not measured"
OVERSUBSCRIBED = "oversubscribed: not judged"
# A case whose A/A arm strays further from Control in some round than the candidate's median does: the host moved more
# than the change, so the candidate's verdict would be the host's.
AA_WIDER = "not judged: the A/A arm moves more than the candidate"
AA_MISSING = "not judged: missing same-case A/A"
STATES = {gates.MET: FASTER, gates.NOT_SHOWN: LEVEL, gates.UNCLEAR: LEVEL, gates.WORSE: SLOWER, gates.MISSING: MISSING}
# Launch modes: every process steady (CV below MODE_CV), but the round medians apart by more than MODE_RATIO (max / min).
MODE_CV, MODE_RATIO = 0.02, 1.15
# Five rounds need every round on one side, so one process in another speed mode decides them: "keep" and "reconsider" wait for ten.
DECIDING_ROUNDS = 10
LAUNCH_MODES = "launch modes: owner decides"
Arm = namedtuple("Arm", "item case method")
# modes: the arms of the row (its control, the candidate) whose rounds fell into launch modes. paired: a session row judged by
# rounds. against: the control arm the candidate was judged against (Control, or a Control<Suffix>, see control_of).
Row = namedtuple("Row", "item case arm state text control candidate bytes_before bytes_after modes paired against",
                 defaults=((), True, CONTROL))


def is_control(method):
    """Control, or a second control Control<Suffix> of a class; ControlAgain is the A/A arm, not a control."""
    return method.startswith(CONTROL) and method != CALIBRATION


def control_named(method, methods):
    """The control a candidate method is judged against, among the methods of its case: Control<Suffix> when the case has
    that method and the candidate's name ends in <Suffix> (N09's ThreadSlotAlternating against ControlAlternating), the
    longest such suffix first; Control otherwise. counters.py uses the same rule."""
    controls = sorted((m for m in set(methods) if is_control(m) and m != CONTROL and method.endswith(m[len(CONTROL):])),
                      key=len, reverse=True)
    return controls[0] if controls else CONTROL


def control_of(arm, cells):
    """The control a candidate is judged against (see control_named), among the arms of its item and case."""
    return control_named(arm.method, (c.method for c in cells if c.item == arm.item and c.case == arm.case))


def recommend(decision, speed, bytes_before, bytes_after, rounds):
    """What to do with one arm, given the audit's decision for its item and what the rounds showed.

    decision: "applied" (already in the library), "follow-up", "left out", "new" (candidates the library does not have) or
    "informational" (measured for the record while an owner decision stands: never "apply").
    speed: FASTER, LEVEL, SLOWER or MISSING. bytes_before, bytes_after: allocated bytes per operation, lowest sample.
    rounds: the rounds that measured both arms; keeping an applied item or reconsidering a left-out one needs DECIDING_ROUNDS.
    Returns a short text for the report's last column, or "" to leave the cell to the reader.
    """
    if speed == MISSING:
        return "measure again"
    if decision == "informational":
        return "informational: the owner's decision stands"
    known = bytes_before is not None and bytes_after is not None
    saves, costs = known and bytes_after < bytes_before, known and bytes_after > bytes_before
    if (speed == FASTER and costs) or (speed == SLOWER and saves):
        return ""  # time against memory: the rounds cannot settle a trade
    gain = speed == FASTER or (speed == LEVEL and saves)
    loss = speed == SLOWER or (speed == LEVEL and costs)
    pending = "" if rounds >= DECIDING_ROUNDS else f" pending {DECIDING_ROUNDS} rounds"
    if decision == "applied":
        return f"keep{pending}" if gain else "revert" if loss else "keep unless the old code reads better"
    if decision == "left out":
        return f"reconsider{pending}" if gain else "stays left out"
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
    """Returns ({Arm: {"ns": {round: median ns}, "cv": {round: within-process CV}, "alloc": {round: bytes}}}, [failed cases])."""
    cells, failures = {}, []
    for report in sorted(Path(directory).glob("**/*-report-full.json")):
        for benchmark in json.loads(report.read_text(encoding="utf-8"))["Benchmarks"]:
            item = re.match(r"[IMNP]\d+", benchmark["Type"])
            if not item:
                continue
            case, round_number = _parameters(benchmark.get("Parameters"))
            arm = Arm(item.group(0), case, benchmark["Method"])
            if not benchmark.get("Statistics"):
                failures.append(f"{benchmark['Type']}.{arm.method} ({benchmark.get('Parameters') or 'no parameters'}) produced no result.")
                continue
            cell = cells.setdefault(arm, {"ns": {}, "cv": {}, "alloc": {}})
            statistics_ = benchmark["Statistics"]
            cell["ns"][round_number] = statistics_["Median"]
            if statistics_.get("StandardDeviation") is not None and statistics_.get("Mean"):
                cell["cv"][round_number] = statistics_["StandardDeviation"] / statistics_["Mean"]
            memory = benchmark.get("Memory") or {}
            if memory.get("BytesAllocatedPerOperation") is not None:
                cell["alloc"][round_number] = memory["BytesAllocatedPerOperation"]
    return cells, failures


# ---------------------------------------------------------------------------------------------------------- judging
def launch_modes(cell, threshold):
    """True when an arm's processes are steady but land in different speed modes.

    Every round's within-process CV is below MODE_CV, and the round medians lie more than MODE_RATIO apart (max / min) or a
    round median lies further than the threshold from the arm's median. Without a CV for every round nothing is flagged.
    """
    medians, cvs = cell["ns"], cell.get("cv", {})
    if len(medians) < 2 or cvs.keys() != medians.keys() or max(cvs.values()) >= MODE_CV:
        return False
    values = list(medians.values())
    middle = statistics.median(values)
    return max(values) / min(values) > MODE_RATIO or any(abs(v / middle - 1) > threshold for v in values)


def threads(item, case):
    """The contending thread count of a CONTENDED item's case; None for other items."""
    name = CONTENDED.get(item)
    match = name and re.search(rf"\b{name}=(\d+)", case)
    return int(match.group(1)) if match else None


def oversubscribed(arm, processors):
    """True when a case of a CONTENDED item runs more threads than the runner's cores minus one, which is left for the
    harness, the OS and the GC (unknown: above one)."""
    count = threads(arm.item, arm.case)
    return count is not None and count > max(1, (processors or 1) - 1)


def contended(rows):
    """The judged cases (faster, level or slower) of a CONTENDED item with more than one thread."""
    return [row for row in rows if row.state in (FASTER, LEVEL, SLOWER) and (threads(row.item, row.case) or 0) > 1]


def uncontended_only(rows):
    """True when a CONTENDED item has no judged case with more than one thread: its verdict says nothing about contention."""
    return bool(rows) and rows[0].item in CONTENDED and not contended(rows)


def processor_count(directory):
    """The runner's cores from the full JSONs' HostEnvironmentInfo: physical where recorded (SMT siblings share a core's
    caches, a different contention regime), else logical; the smallest over the files; None when not recorded."""
    counts = [info.get("PhysicalCoreCount") or info.get("LogicalCoreCount")
              for p in sorted(Path(directory).glob("**/*-report-full.json"))
              for info in [json.loads(p.read_text(encoding="utf-8")).get("HostEnvironmentInfo", {})]]
    counts = [c for c in counts if c]
    return min(counts) if counts else None


def wider_than(again, control, candidate):
    """True when the A/A arm's largest |ratio - 1| over its rounds is at least the candidate's |median ratio - 1|."""
    if not again:
        return False
    aa = [again["ns"][r] / control["ns"][r] for r in again["ns"].keys() & control["ns"].keys()]
    arm = [candidate["ns"][r] / control["ns"][r] for r in candidate["ns"].keys() & control["ns"].keys()]
    return bool(aa and arm) and max(abs(r - 1) for r in aa) >= abs(statistics.median(arm) - 1)


def judge(cells, threshold, calibration=False, processors=None):
    """One Row per candidate arm and case, in item order; with calibration, one per A/A arm (ControlAgain) instead.

    processors: the runner's cores (see processor_count); an oversubscribed case (see oversubscribed) gets OVERSUBSCRIBED.
    """
    rows = []
    for arm in sorted(cells):
        if is_control(arm.method) or (arm.method == CALIBRATION) != calibration:
            continue
        against = control_of(arm, cells)
        control, candidate = cells.get(arm._replace(method=against), {"ns": {}, "alloc": {}}), cells[arm]
        check = gates.Check(arm.item, arm.method, "ns", "faster", None, None, ahead_share=0.9)
        verdict = gates.judge(check, control["ns"], candidate["ns"], threshold)
        before, after = (min(c["alloc"].values()) if c["alloc"] else None for c in (control, candidate))
        # Modes matter only where they can move the verdict: the rounds lie on both sides of the threshold (or of minus it). An
        # arm whose times drift but whose every round clears the line (M02 at +86%, N21 at +38% to +95%) is not flagged.
        shared = control["ns"].keys() & candidate["ns"].keys()
        gains = [1 - candidate["ns"][r] / control["ns"][r] for r in shared]
        reaches = len(gains) > 1 and any(min(gains) < line <= max(gains) for line in (threshold, -threshold))
        modes = tuple(name for name, cell in ((against, control), (arm.method, candidate)) if reaches and launch_modes(cell, threshold))
        state, text = STATES[verdict.state], verdict.text
        again = cells.get(arm._replace(method=CALIBRATION))
        if oversubscribed(arm, processors):
            state, text, modes = OVERSUBSCRIBED, f"more threads than the runner's {processors or 'unrecorded'} cores minus one; {text}", ()
        elif (arm.item == "N30" and arm.method == "WakeEvent" and not calibration and state != MISSING
              and len(shared & (again or {}).get("ns", {}).keys()) < gates.MIN_SAMPLES):
            state, text, modes = AA_MISSING, "too few rounds measured both arms and the A/A control", ()
        elif (not calibration and against == CONTROL and state in (FASTER, SLOWER)
              and wider_than(again, control, candidate)):
            state, text, modes = AA_WIDER, AA_WIDER, ()
        rows.append(Row(arm.item, arm.case, arm.method, state, text, control["ns"], candidate["ns"], before, after, modes, True, against))
    return rows


def judge_session(directory, threshold):
    """The dispatcher benchmarks of Outbox.Gates, base job against head job.

    Rounds (OUTBOX_GATES_ROUNDS) run base and head next to each other, so both jobs with rounds are judged by the per-round
    ratios, with the micro arms' rule; launches are not paired, so their ranges are judged.
    """
    cells, failures = gates.load_bdn(directory)
    rows = []
    for key in sorted(k for k in cells if k[1] == "head"):
        base, head = cells.get(("bdn", "base", key[2]), {}), cells[key]
        paired = bool(base.get("paired") and head.get("paired"))
        check = gates.Check("session", key[2], "ns", "faster", None, None, ahead_share=0.9)
        verdict = gates.judge(check, base.get("ns", {}), head["ns"], threshold, paired=paired)
        rows.append(Row("session", "", key[2], STATES[verdict.state], verdict.text, base.get("ns", {}), head["ns"], None, None, (), paired))
    return rows, failures


def item_state(rows):
    """An item's arms can differ; this is the best any arm showed, and 'slower' only when every arm lost. Oversubscribed
    cases do not count, unless they are all there is; an arm not measured makes the item not measured. A contended item
    is judged by its cases above one thread only; with none judged (the runner has too few cores) it is oversubscribed."""
    rows = [row for row in rows if (row.item, row.arm) not in INFORMATIONAL_ARMS]
    if not rows:
        return MISSING
    states = {row.state for row in rows} - {OVERSUBSCRIBED, AA_WIDER, AA_MISSING}
    if not states:
        if any(row.state == AA_MISSING for row in rows):
            return AA_MISSING
        return AA_WIDER if any(row.state == AA_WIDER for row in rows) else OVERSUBSCRIBED
    if MISSING in states:
        return MISSING
    if rows[0].item in CONTENDED:
        states = {row.state for row in contended(rows)}
        if not states:
            return OVERSUBSCRIBED
    if FASTER in states:
        return FASTER
    return SLOWER if states == {SLOWER} else LEVEL


def unmeasured(rows):
    """The items the summary shows as not measured; each fails the run."""
    return [item for item in ITEMS if not (mine := [row for row in rows if row.item == item]) or item_state(mine) == MISSING]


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


def _shared(row):
    return sorted(row.control.keys() & row.candidate.keys())


def _gains(row):
    """Per round, how much less time the arm took than its control."""
    return [1 - row.candidate[r] / row.control[r] for r in _shared(row)]


def host_context(directory):
    """The report header's line on the run: runtime and CPU from the full JSON, the GC mode from BenchmarkDotNet's log (the
    full JSON does not carry it), and the DOTNET_/COMPlus_ environment that ci/micro-measure.sh wrote to environment.txt."""
    directory = Path(directory)
    host = next((json.loads(p.read_text(encoding="utf-8")).get("HostEnvironmentInfo") or {} for p in sorted(directory.glob("**/*-report-full.json"))), {})
    logs = [p for p in sorted(directory.glob("*.log")) + [directory.with_name(directory.name + ".log")] if p.is_file()]
    gc = next((m.group(1).strip() for log in logs for m in [re.search(r"^// GC=(.+)$", log.read_text(encoding="utf-8", errors="replace"), re.M)] if m), "not recorded")
    environment = directory / "environment.txt"
    if environment.is_file():
        variables = [line.strip() for line in environment.read_text(encoding="utf-8", errors="replace").splitlines() if line.strip()]
        inherited = ", ".join(f"`{v}`" for v in variables) or "none set"
    else:
        inherited = "not recorded (no environment.txt)"
    return (f"Runtime: {host.get('RuntimeVersion', 'not recorded')}. GC: {gc}. CPU: {host.get('ProcessorName', 'not recorded')}. "
            f"DOTNET_ and COMPlus_ variables of the run: {inherited}.")


def render(rows, session, failures, host_class, calibration=(), context=""):
    threshold = gates.HOST_CLASSES[host_class]
    rounds = max((len(row.candidate) for row in rows), default=0)
    lines = ["# Micro-optimization benchmarks", "",
             f"Items: `{AUDIT}`. Host class `{host_class}`: a difference below {threshold:.0%} is not trusted here. Rounds: {rounds}.", ""]
    lines += [context, ""] if context else []
    lines += ["One operation is one batch (see each benchmark's summary), so read the change, not the absolute time. "
              f"**{FASTER}**: ahead in every round (nine of ten) by at least the threshold. **{SLOWER}**: behind in every round (nine of ten) by at least it. "
              f"**{LEVEL}**: neither, on this host. **{MISSING}**: an arm or its control has fewer than {gates.MIN_SAMPLES} rounds. "
              f"**{OVERSUBSCRIBED}**: a case with more contending threads than the runner's cores minus one (physical cores where "
              "recorded), shown but not judged; an item with contending threads is judged by its cases above one thread. "
              f"**{AA_WIDER}**: the case has a `{CALIBRATION}` arm, and in some round it lies further from `{CONTROL}` than the "
              "candidate's median does; the arm does not count toward its item. "
              f"**{AA_MISSING}**: N30's WakeEvent requires at least {gates.MIN_SAMPLES} rounds with both arms and the same-case A/A.", "",
              f"**{LAUNCH_MODES}**: the arm or its control is steady within each process (CV below {MODE_CV:.0%}), but its round medians lie "
              f"more than {MODE_RATIO - 1:.0%} apart, or a round lies further than the threshold from the arm's median. Its processes landed in "
              "different speed modes, which the pairing by round does not cancel, so no recommendation is made. "
              f"Keeping an applied item or reconsidering a left-out one needs {DECIDING_ROUNDS} rounds.", "",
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
    uncontended = {row.item for row in rows if uncontended_only([r for r in rows if r.item == row.item])}
    for row in rows:
        decision = ("informational" if (row.item, row.arm) in INFORMATIONAL_ARMS else "follow-up" if (row.item, row.arm) in REFINEMENTS
                    else ITEMS.get(row.item, ("", "new"))[1])
        single = row.item in CONTENDED and (threads(row.item, row.case) or 0) <= 1 and row.state != MISSING
        advice = "not judged" if row.state in (OVERSUBSCRIBED, AA_WIDER, AA_MISSING) else "uncontended cost only" + ("; no contended case judged" if row.item in uncontended else "") if single else LAUNCH_MODES if row.modes else recommend(decision, row.state, row.bytes_before, row.bytes_after, len(_shared(row))) or "owner decides"
        arm = row.arm if row.against == CONTROL else f"{row.arm} (against {row.against})"
        lines.append(f"| {row.item} | {row.case or 'one case'} | {arm} | {_time(row.control)} | {_time(row.candidate)} | "
                     f"{_bytes(row.bytes_before, row.bytes_after)} | **{row.state}**: {row.text} | {advice} |")
    lines.append("")
    flagged = {(row.item, row.case, arm): row.candidate if arm == row.arm else row.control for row in rows for arm in row.modes}
    if flagged:
        lines += ["## Launch modes", "",
                  "Arms whose round medians fall into speed modes of their processes. Investigate these only: more launches, the "
                  "disassembly, or a job with `DOTNET_TieredPGO=0`.", "",
                  "| Item | Case | Arm | Round medians (ns) |", "| --- | --- | --- | --- |"]
        lines += [f"| {item} | {case or 'one case'} | {arm} | {', '.join(f'{r}: {v:,.1f}' for r, v in sorted(values.items()))} |"
                  for (item, case, arm), values in flagged.items()]
        lines.append("")
    if calibration:
        lines += ["## Calibration (A/A)", "",
                  f"`{CALIBRATION}` runs the same code as `{CONTROL}`, so every difference between them is the host's. "
                  "Ratio is the A/A arm's time against Control's, per round.", "",
                  "| Item | Case | Per-round ratio | Median gain | Ahead | Result |", "| --- | --- | --- | --- | --- | --- |"]
        worst = 0.0
        for row in calibration:
            gains, ratios = _gains(row), [row.candidate[r] / row.control[r] for r in _shared(row)]
            if not gains:
                lines.append(f"| {row.item} | {row.case or 'one case'} | not measured | | | {row.state} |")
                continue
            middle = statistics.median(gains)
            worst = max(worst, abs(middle))
            lines.append(f"| {row.item} | {row.case or 'one case'} | {min(ratios):.3f} to {max(ratios):.3f} | {middle:+.1%} | "
                         f"{sum(1 for g in gains if g > 0)} of {len(gains)} | {row.state} |")
        lines += ["", f"Suggested threshold for this host: {max(threshold, 2 * worst):.1%}, the larger of the class's {threshold:.0%} and "
                      f"twice the worst A/A median gain ({worst:.1%}). Advice only: the verdicts above use the class's threshold.", ""]
    if session:
        how = ("Each round runs base and head next to each other, each in its own process, and the job that goes first flips "
               "every round, so the per-round ratios are judged." if all(row.paired for row in session)
               else "The launches of one job run before the other's, so the ranges are judged.")
        lines += ["## The dispatcher, before the audit and now", "",
                  "`benchmarks/Outbox.Gates` built against the commit before the audit (base) and against this one (head): one batch of "
                  f"100 through the real dispatcher with a memory store. {how}", "",
                  "| Benchmark | Base | Head | Result |", "| --- | --- | --- | --- |"]
        lines += [f"| {row.arm} | {_time(row.control)} | {_time(row.candidate)} | **{row.state}**: {row.text} |" for row in session]
        lines.append("")
    return "\n".join(lines)


def report(args):
    threshold = gates.HOST_CLASSES[args.host_class]
    cells, failures = load(args.results)
    processors = processor_count(args.results)
    rows, calibration = judge(cells, threshold, processors=processors), judge(cells, threshold, calibration=True)
    session = []
    if args.session:
        session, session_failures = judge_session(args.session, threshold)
        failures += session_failures
    text = render(rows, session, failures, args.host_class, calibration, host_context(args.results))
    Path(args.output).write_text(text, encoding="utf-8")
    missing = [row for row in calibration + session if row.state == MISSING] + unmeasured(rows)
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
