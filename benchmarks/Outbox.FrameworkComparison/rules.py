"""Every judgement of the comparison, without a process or a container, so test_framework_comparison.py can show that each one
turns red. The rules were fixed before the first run: docs/design/2026-12-28-steps-3-to-8-guide.md, section 6, and Q18, Q22
and Q24 of docs/design/2026-12-26-adoption-questions-q5-q30.md.
"""
import math
import statistics
import sys
from collections import defaultdict
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent.parent))
from quiet_run import LIMIT_MS, percentile  # noqa: E402

REFERENCE = 'direct'          # no outbox: judged by the faults, but never excluded for them
TUNED = 'native-tuned'        # the arm that every claim compares with
# The owner's rule of 2026-12-30, before any measured run. Status of that arm when its only fault is events lost in no-route.
QUEUES_FIRST = 'failed, counts only where every queue exists first'
RUNS_PER_STEP = 3
STEP = 1.10                   # neighbouring rates of the grid
GRID = [round(100 * STEP ** n, 1) for n in range(42)]  # 100 to about 5,000 events per second, fixed before the first run
HALVES_FROM_RATE = 100        # below it a half has too few events for a p99 of its own (Q22)
PAIRS, PAIRS_AHEAD, MEDIAN_GAIN = 10, 9, 0.05
RATE_FACTOR, CPU_SAVING = 1.5, 0.30


# ---------------------------------------------------------------------- effects

def read_ledger(lines):
    """The producer's ledger (Shared/ProducerLoop.cs): sequence -> dict(id, fingerprint, headers, state, due, committed).
    A transaction without an end, of a killed producer, is unknown, and so is one that ended with an error."""
    events = {}
    for line in lines:
        kind, *rest = line.split()
        sequence = int(rest[0])
        if kind == 'b' and len(rest) == 4:
            events[sequence] = dict(id=rest[1], fingerprint=rest[2], headers=rest[3], state='unknown', due=None, committed=None)
        elif kind == 'c' and len(rest) == 3:
            events[sequence].update(state='committed', due=int(rest[1]), committed=int(rest[2]))
        elif kind == 'r':
            events[sequence]['state'] = 'rolled back'
        elif kind == 'd':
            events[sequence] = dict(id=None, fingerprint=None, headers=None, state='dropped', due=None, committed=None)
    return events


def check_effects(events, orders, effects):
    """What is wrong, as (kind, sequence, text). `orders` are the ids of the business rows, `effects` the rows of the consumer
    as dicts with order_id, fingerprint and headers.

    A confirmed commit has exactly one effect, with the content and the headers that were sent. A rolled back one has none.
    For an unknown one the business row tells what happened: with the row the event must have its one effect, as the two were one
    transaction; without it, none. So "none or one" is allowed, but not an order whose event is gone."""
    problems = []
    found = defaultdict(list)
    for effect in effects:
        found[effect['order_id']].append(effect)
    for sequence, event in sorted(events.items()):
        if event['state'] == 'dropped':
            continue
        mine, stored = found.pop(event['id'], []), event['id'] in orders
        if event['state'] == 'committed' and not stored:
            problems.append(('no order', sequence, 'the commit was confirmed and the business row is gone'))
        if event['state'] == 'rolled back' and stored:
            problems.append(('rolled back', sequence, 'the business row of a rolled back transaction exists'))
        expected = event['state'] == 'committed' or event['state'] == 'unknown' and stored
        if not expected and mine:
            problems.append(('rolled back', sequence, f"{len(mine)} effect(s) of a transaction that did not commit ({event['state']})"))
        elif expected and not mine:
            problems.append(('lost', sequence, f"no effect of a commit ({event['state']})"))
        elif len(mine) > 1:
            problems.append(('doubled', sequence, f'{len(mine)} effects'))
        for effect in mine:
            if effect['fingerprint'] != event['fingerprint']:
                problems.append(('content', sequence, 'the content is not what was sent'))
            if effect['headers'] != event['headers']:
                problems.append(('headers', sequence, f"{effect['headers']} instead of {event['headers']}"))
    problems += [('foreign', None, f'{len(rows)} effect(s) of {order}, which nobody produced') for order, rows in found.items()]
    return problems


def describe(problems, show=3):
    """'lost 12 (events 5, 6, 7, ...)' for each kind."""
    kinds = defaultdict(list)
    for kind, sequence, _ in problems:
        kinds[kind].append(sequence)
    return '; '.join(f"{kind} {len(which)} (events {', '.join(map(str, which[:show]))}{', ...' if len(which) > show else ''})"
                     for kind, which in kinds.items())


# ---------------------------------------------------------------------- faults

def judge_fault(arm, fault, proved, proof, problems):
    """(status, reason). Without the proof that the fault happened at its point the run is void, whatever else it shows."""
    if not proved:
        return 'void', f'the fault is not proved: {proof}'
    if arm == REFERENCE and fault == 'stop-after-commit':
        # This one must lose: else the test finds nothing in the other arms either.
        lost = [p for p in problems if p[0] == 'lost']
        return ('failed', f'as it must, {describe(problems)}. {proof}') if lost else ('void', f'the direct arm lost nothing. {proof}')
    if arm == TUNED and fault == 'no-route' and problems and all(kind == 'lost' for kind, *_ in problems):
        return QUEUES_FIRST, f'{describe(problems)}. {proof}'
    return ('failed', f'{describe(problems)}. {proof}') if problems else ('passed', proof)


def speed_allowed(arm, statuses, faults):
    """(allowed, reason) from fault -> status of this arm. Every fault must have run and passed; with QUEUES_FIRST the arm is allowed
    and the reason is the mark that its results carry."""
    if arm == REFERENCE:
        lost = statuses.get('stop-after-commit') == 'failed'
        return lost, 'reference only' if lost else 'the kill between commit and send did not show a lost event'
    open_ones = [f"{f}: {statuses.get(f, 'not run')}" for f in faults if statuses.get(f) not in ('passed', 'not applicable', QUEUES_FIRST)]
    return not open_ones, '; '.join(open_ones) or (QUEUES_FIRST if QUEUES_FIRST in statuses.values() else '')


def control_result(planted, problems):
    """(passed, text): the harness must find the planted fault, that one only, and nothing in a run without one."""
    expected = {'': [], 'loss': [('lost', 3)], 'duplicate': [('doubled', 3)], 'rolled-back': [('rolled back', 3)]}[planted]
    found = [(kind, sequence) for kind, sequence, _ in problems]
    return found == expected, f"planted {planted or 'nothing'}, found {describe(problems) or 'nothing'}"


# ---------------------------------------------------------------------- one measured run

def latencies(events, effects, done, frequency, warmup):
    """Per measured event, in ms and in the order of their schedule: the wait from the schedule to the commit, from the commit
    to the handler, and from the schedule to the consumer's commit. `done` is message id -> time the delivery left the pipe."""
    first = {}
    for effect in effects:
        first.setdefault(effect['order_id'], effect)
    found, scale = [], 1000 / frequency
    for sequence, event in sorted(events.items()):
        effect = first.get(event['id'])
        if sequence < warmup or event['state'] != 'committed' or not effect:
            continue
        end = done.get(effect['message_id'])
        found.append(((event['committed'] - event['due']) * scale, (effect['handled'] - event['committed']) * scale,
                      (end - event['due']) * scale if end else None))
    return found


def recovery(events, effects, done, frequency, returned, good_seconds, bucket_seconds=10):
    """Both times of Q27, in seconds from the return of the broker (`returned`, a time of Stopwatch): to the last business commit of
    the backlog, which is every event committed before the return, and to the end of the first `good_seconds` in a row in which every
    interval of `bucket_seconds` held both limits. None when it did not happen: an event without an effect is never normal."""
    first = {}
    for effect in effects:
        first.setdefault(effect['order_id'], effect)
    backlog, buckets = [], defaultdict(list)
    for event in events.values():
        if event['state'] != 'committed':
            continue
        effect = first.get(event['id'])
        if event['committed'] < returned:
            backlog.append(done.get(effect['message_id']) if effect else None)
        if event['due'] >= returned:
            buckets[int((event['due'] - returned) / frequency // bucket_seconds)].append(
                (event['committed'] - event['due'], effect['handled'] - event['committed'] if effect else math.inf))
    good, normal, scale = 0, None, 1000 / frequency
    for number in range(max(buckets, default=-1) + 1):
        good = good + 1 if number in buckets and not any(over(what, percentile(leg, .99) * scale) for what, leg in zip(
            ('schedule to commit', 'commit to handler'), zip(*buckets[number]))) else 0
        if good * bucket_seconds >= good_seconds:
            normal = (number + 1) * bucket_seconds
            break
    return dict(backlog=len(backlog), backlogSeconds=(max(backlog) - returned) / frequency if backlog and None not in backlog else None,
                normalSeconds=normal)


def outage_status(during, problems, found, dropped):
    """An outage run needs events during the outage, both times of `recovery`, no wrong effect and, as `judge_run`, no dropped event."""
    return 'void' if not during else 'failed' if problems or dropped or None in found.values() else 'passed'


def outside_cpu_window(events, effects, done, warmup, before, after):
    """(warm-up events that ended after the first reading of the CPU time, measured events that did not end before the second).
    The first add their rest to the figure. The second are missing in it, so with one of them the figure decides nothing."""
    message = {}
    for effect in effects:
        message.setdefault(effect['order_id'], effect['message_id'])
    ends = {s: done.get(message.get(e['id'])) for s, e in events.items() if e['state'] == 'committed'}
    return (sum(s < warmup and (end is None or end > before) for s, end in ends.items()),
            sum(s >= warmup and (end is None or end > after) for s, end in ends.items()))


def over(what, p99):
    """The limits of the pass rule (Q22): at most 100 ms before the commit, below 100 ms from the commit to the handler."""
    return p99 >= LIMIT_MS if what.endswith('commit to handler') else p99 > LIMIT_MS


def judge_run(rate, expected, rows, dropped, problems, void, late=0):
    """status, reasons and figures of one measured run. A void run decides nothing, also when it looks good. With `late` events
    still on their way when the waiting ended the run failed, but nobody knows of a loss."""
    half = len(rows) // 2
    parts = {'run': rows}
    if rate >= HALVES_FROM_RATE:
        parts |= {'first half': rows[:half], 'second half': rows[half:]}
    p99 = {f'{name}, {what}': percentile([r[column] for r in part], 0.99)
           for name, part in parts.items() for column, what in ((0, 'schedule to commit'), (1, 'commit to handler'))}
    ends = [r[2] for r in rows if r[2] is not None]
    reasons = [f'p99 {name}: {value:.1f} ms' for name, value in p99.items() if value is not None and over(name, value)]
    if dropped:
        reasons.append(f'{dropped} events dropped by the producer or ended with an error')
    if late:
        reasons.append(f'{late} events were still on their way when the waiting for the backlog ended')
        problems = [p for p in problems if p[0] != 'lost']
    if problems:
        reasons.append(describe(problems))
    if len(rows) < expected and not problems and not dropped and not late:
        void = [*void, f'{len(rows)} of {expected} events have all their times']
    if len(ends) < len(rows):
        void = [*void, f'{len(rows) - len(ends)} events without the time of the consumer\'s commit']
    return dict(status='void' if void else 'failed' if reasons else 'passed', reasons=[*void, *reasons], p99Ms=p99,
                meanMs=statistics.fmean(ends) if ends else None, events=len(rows))


# ---------------------------------------------------------------------- the highest steady rate

def next_step(runs):
    """What to run next, from grid index -> list of the statuses of its runs. Returns ('run', index) or
    ('result', highest index that passed or None, lowest index that failed or None).

    A step passes when three runs pass and fails with the first that fails; void runs do not count. The two ends of the result
    are neighbours of the grid, so at most 10% apart. It halves the open part of the grid, which takes a higher rate to
    be harder than a lower one. One pass is enough to look higher: only the rate that becomes the result needs all three."""
    passed = [n for n, s in runs.items() if 'passed' in s and 'failed' not in s]
    failed = [n for n, s in runs.items() if 'failed' in s]
    low, high = max(passed, default=-1), min(failed, default=len(GRID))
    if high - low > 1:
        return 'run', (low + high) // 2
    if low >= 0 and runs[low].count('passed') < RUNS_PER_STEP:
        return 'run', low
    return 'result', low if low >= 0 else None, high if high < len(GRID) else None


def rate_claim(library, native):
    """The main result (Q24), from the highest rates that passed. With steps of 10% each a factor of 1.5 can stand for 1.36 to 1.65.
    A side that passed the last rate of the grid may hold more."""
    if library is None or native is None:
        return 'undecided', 'one side has no rate that passed'
    factor = library / native
    if native >= GRID[-1]:
        return 'undecided', f'the tuned native path passed {native:g} per second, the last rate of the grid'
    if library >= GRID[-1]:
        text = f'at least {library:g}, the last rate of the grid, against {native:g} per second, a factor of at least {factor / STEP:.2f}'
        return ('reached' if factor >= RATE_FACTOR else 'undecided'), text
    text = f'{library:g} against {native:g} per second, a factor of {factor:.2f} ({factor / STEP:.2f} to {factor * STEP:.2f} with steps of 10%)'
    return ('reached' if factor >= RATE_FACTOR else 'missed'), text


# ---------------------------------------------------------------------- pairs

def faster(pairs):
    """'Faster' needs nine of ten pairs and a median gain of 5%. `pairs` are (native ms, library ms), only those
    in which both runs passed: a failed run has lost, dropped or late events, so its mean decides nothing."""
    if len(pairs) < PAIRS:
        return 'undecided', f'{len(pairs)} of {PAIRS} pairs count'
    gains = [1 - library / native for native, library in pairs]
    ahead, median = sum(g > 0 for g in gains), statistics.median(gains)
    text = f'ahead in {ahead} of {len(gains)} pairs, median gain {median:.1%}'
    if ahead >= PAIRS_AHEAD * len(gains) / PAIRS and median >= MEDIAN_GAIN:
        return 'library faster', text
    if sum(g < 0 for g in gains) >= PAIRS_AHEAD * len(gains) / PAIRS and statistics.median(
            [1 - native / library for native, library in pairs]) >= MEDIAN_GAIN:
        return 'native faster', text
    return 'no difference shown', text


def single_message(verdict):
    """The goal for one message at a time (C21), from the verdict of `faster` in the sparse cell, where every event is alone: a
    framework that is still faster there means a missed goal."""
    return {'library faster': 'reached', 'native faster': 'missed'}.get(verdict, 'undecided')


def cpu_claim(pairs):
    """30% less CPU time per event in producer, dispatcher and consumer together: the median of what each pair saved. No claim
    when in the median pair PostgreSQL and the broker rise by more than was saved. Only pairs in which both runs passed. `pairs` are ((roles, servers) native, (roles, servers) library)."""
    if len(pairs) < PAIRS:
        return 'undecided', f'{len(pairs)} of {PAIRS} pairs count'
    native_roles, native_servers, library_roles, library_servers = (
        statistics.median(p[side][part] for p in pairs) for side in (0, 1) for part in (0, 1))
    saved = statistics.median((native[0] - library[0]) / native[0] for native, library in pairs)
    net = statistics.median(sum(native) - sum(library) for native, library in pairs)
    text = (f'{saved:.0%} less in the median pair, {library_roles:.3f} against {native_roles:.3f} ms per event, '
            f'PostgreSQL and broker {library_servers:.3f} against {native_servers:.3f} ms')
    if saved < CPU_SAVING:
        return 'missed', text
    return ('no claim, the servers rose by more than was saved' if net < 0 else 'reached'), text
