"""Reads what benchmarks/quiet-run.sh left in a results folder and writes summary.md.

    python3 benchmarks/quiet_run.py summary <results folder>
    python3 benchmarks/quiet_run.py fsync-line <pg_test_fsync output> <wal_sync_method>
    python3 benchmarks/quiet_run.py pilot <results folder>                         the pilot's verdict, one word or more
    python3 benchmarks/quiet_run.py replacements <results folder> <group> <pairs>  the numbers of the pairs to run again
    python3 benchmarks/quiet_run.py controls <results folder>                      the controls that did not pass, or nothing

summary exits with 4 when it was written but a verdict of a full --step4 session failed or is undecided, else with 3 when a
run that ended with exit 0 left a missing or damaged file.

Every judgement of the session is in this file, so test_quiet_run.py can show that each one turns red. The rules are the
ones of Q21 and Q22 (docs/design/2026-12-26-adoption-questions-q5-q30.md): commit to handler p99 below 100 ms, wait before
the commit p99 at most 100 ms, no dropped event; both limits also for each half of a run except in the sparse cell.
The pairs of step 4 (quiet-run.sh --step4) are judged by the rules of Q22 and Q23 below "Step 4".
"""
import csv
import json
import math
import re
import statistics
import sys
from datetime import datetime, timezone
from pathlib import Path

LIMIT_MS = 100
STEAL_LIMIT_PERCENT = 1.0
# The dispatcher's shortcut covers ids up to about 10 s old (Q7). An id older than that at commit is not the normal case.
ID_AGE_LIMIT_MS = 10_000
WINDOW_S = 60
# A bad window that begins this soon after a normal checkpoint ended leaves the pilot undecided.
AFTER_CHECKPOINT_S = 30
# The sampler reads /proc/stat every 10 s; a longer gap averages a short steal away, so it proves nothing.
SAMPLE_GAP_S = 30
# Rows put off during a pause wait 15 minutes before the retry lane touches them again and moves them to 1 hour.
SECOND_ROUND_AFTER_S = 900
HANG_SHORT_MIN_S = 600
HANG_ACCEPTANCE_RATE = 500
HANG_PAYLOAD_BYTES = 8192
HANG_EXPECTED = (
    ('hang-10m-single', 'single', HANG_SHORT_MIN_S, False),
    ('hang-10m-split', 'split', HANG_SHORT_MIN_S, False),
    ('hang-16m-single', 'single', SECOND_ROUND_AFTER_S, True),
    ('hang-16m-split', 'split', SECOND_ROUND_AFTER_S, True),
)
HANG_BY_NAME = {name: (layout, min_s, needs_second) for name, layout, min_s, needs_second in HANG_EXPECTED}


def percentile(values, p):
    """Nearest rank, as the harness computes it (Program.Percentile). None for no values."""
    ordered = sorted(values)
    return ordered[math.ceil(len(ordered) * p) - 1] if ordered else None


def fsync_line(text, method):
    """The line of `method` in pg_test_fsync's first comparison, one 8 kB write, or None."""
    section = False
    for line in text.splitlines():
        if line.startswith('Compare file sync methods using one 8kB write'):
            section = True
        elif section and line.startswith('Compare'):
            return None
        elif section and line.split()[:1] == [method]:
            return line.strip()
    return None


def parse_time(text):
    """An ISO time with up to seven fractional digits, as .NET writes it, or a PostgreSQL log time with ' UTC'."""
    text = text.strip().replace(' UTC', '+00:00').replace('Z', '+00:00')
    text = re.sub(r'(\.\d{6})\d+', r'\1', text)
    value = datetime.fromisoformat(text)
    return value if value.tzinfo else value.replace(tzinfo=timezone.utc)


CHECKPOINT_LINE = re.compile(r'^(\d{4}-\d\d-\d\d \d\d:\d\d:\d\d(?:\.\d+)? UTC) \[\d+\] LOG:\s+checkpoint (starting|complete): ?(.*)$')


def checkpoints(log_text):
    """Each checkpoint of the server log: start, end (None while running), reason and the rest of its complete line."""
    found, open_one = [], None
    for line in log_text.splitlines():
        match = CHECKPOINT_LINE.match(line.strip())
        if not match:
            continue
        at, kind, rest = parse_time(match[1]), match[2], match[3]
        if kind == 'starting':
            open_one = dict(start=at, end=None, reason=rest.strip(), detail='')
            found.append(open_one)
        elif open_one is not None:
            open_one.update(end=at, detail=rest.strip())
            open_one = None
    return found


def normal(checkpoint):
    """A checkpoint the server started itself, by time or by WAL volume. The script's own CHECKPOINT says 'immediate'."""
    return 'immediate' not in checkpoint['reason'] and ('time' in checkpoint['reason'] or 'wal' in checkpoint['reason'])


def steal_percent(before, after):
    """CPU steal between two `cpu` lines of /proc/stat, as a share of all CPU time, or None."""
    try:
        a = [int(x) for x in before.split()[1:9]]
        b = [int(x) for x in after.split()[1:9]]
    except (ValueError, AttributeError):
        return None
    total = sum(b) - sum(a)
    return None if total <= 0 else 100.0 * (b[7] - a[7]) / total


def steal_text(before, after, wsl):
    """The steal share for the table. On WSL2 the counter often never moves since boot, so a 0 there means nothing;
    on other Linux a 0 is a measured 0."""
    try:
        if wsl and int(after.split()[8]) == 0:
            return 'not measurable here'
    except (ValueError, AttributeError, IndexError):
        return 'none'
    share = steal_percent(before, after)
    return 'none' if share is None else f'{fmt(share, 2)}%'


def read_stat_samples(folder):
    """The sampler's lines of stat-samples.tsv: (time, cpu line). A damaged line is skipped."""
    path = folder / 'stat-samples.tsv'
    found = []
    for line in path.read_text(encoding='utf-8', errors='replace').splitlines() if path.is_file() else []:
        at, _, cpu = line.partition('\t')
        try:
            found.append((parse_time(at), cpu))
        except ValueError:
            continue
    return found


def intervals(samples, started, ended):
    """Every 10 s interval of the sampler, a pair of neighbouring lines, that overlaps [started, ended]. The first and the
    last can reach a little outside the run, which is the safe direction. Empty without times."""
    try:
        low, high = parse_time(started), parse_time(ended)
    except (ValueError, AttributeError):
        return []
    return [(a, b) for a, b in zip(samples, samples[1:]) if a[0] < high and b[0] > low]


def steal_covered(samples, started, ended):
    """Whether the sampler looked at the whole run: a sampler that ended early or stood still leaves a hole."""
    try:
        low, high = parse_time(started), parse_time(ended)
    except (ValueError, AttributeError):
        return False
    # The times are whole seconds, so an interval that only touches the run counts too.
    spans = [(a, b) for a, b in zip(samples, samples[1:]) if a[0] <= high and b[0] >= low]
    return (bool(spans) and spans[0][0][0] <= low and spans[-1][1][0] >= high
            and all((b[0] - a[0]).total_seconds() <= SAMPLE_GAP_S for a, b in spans))


def peak_steal(samples, started, ended):
    """The highest steal of one sampler interval that overlaps [started, ended], as (percent, interval start), or None."""
    shares = [(steal_percent(a[1], b[1]), a[0]) for a, b in intervals(samples, started, ended)]
    shares = [s for s in shares if s[0] is not None]
    return max(shares, key=lambda s: s[0]) if shares else None


def host_reasons(run, samples, wsl):
    """Why the host disturbed one run: steal over the run or in one 10 s interval, and what the script noted around it
    (containers of others, build processes, a failed CHECKPOINT). Empty when nothing did."""
    reasons = []
    if steal_text(run.get('stat_before'), run.get('stat_after'), wsl) != 'not measurable here':
        steal = steal_percent(run.get('stat_before'), run.get('stat_after'))
        if steal is not None and steal >= STEAL_LIMIT_PERCENT:
            reasons.append(f'steal {steal:.2f}%')
        peak = peak_steal(samples, run.get('started'), run.get('ended'))
        if peak and peak[0] >= STEAL_LIMIT_PERCENT:
            reasons.append(f'steal {peak[0]:.2f}% in the 10 s from {peak[1]:%H:%M:%S}')
    notes = [n.strip() for n in (run.get('notes') or '').split(';') if n.strip()]
    if notes:
        reasons.append('; '.join(notes))
    return reasons


def read_json(path):
    """The document at path, or None when it is missing or damaged: a killed process can leave half a file."""
    try:
        return json.loads(Path(path).read_text(encoding='utf-8'))
    except (OSError, ValueError):
        return None


def id_time_ms(message_id):
    """The Unix time in ms in the first 48 bits of a ULID or UUIDv7 written as a uuid."""
    return int(message_id.replace('-', '')[:12], 16)


def load_report(path):
    """The report and results of an end-to-end run, or None when the file is missing or damaged."""
    document = read_json(path)
    try:
        return document['report'], document['results']
    except (TypeError, KeyError):
        return None


# Only these cells judge each half; an empty half there means the run cannot show that the limits held.
HALVES_REQUIRED = ('steady', 'capacity', 'pilot', 'soak')


def judge_run(report, results, phase):
    """The limits of one end-to-end run. Halves split the measurement window in two half-open intervals, the first leg by
    schedule and the second by producer commit, as the harness's CountWindow does; a commit after the window belongs to
    no half but stays in the whole-run figures. A run of a million messages has no results (--result-rows 0); its figures
    come from the report. Returns the figures and the list of limits that failed."""
    if phase == 'hang' and report.get('hang'):
        healthy = report['hang'].get('healthyDuringHang') or {}
        return judge_limits(report, phase, dict(
            admitted=report.get('admittedMessages'), dropped=report.get('droppedBeforeCommit'),
            entryP99=p99_of(healthy, 'commitToHandlerMs'), waitP99=p99_of(healthy, 'scheduledToProducerCommitMs'),
            entryP99Halves=[None, None], waitP99Halves=[None, None],
            screenReasons=screens(report)))
    if results is None:
        return judge_limits(report, phase, dict(
            admitted=report.get('admittedMessages'), dropped=report.get('droppedBeforeCommit'),
            entryP99=p99_of(report, 'producerCommitToFirstHandlerMs'), waitP99=p99_of(report, 'scheduledToProducerCommitMs'),
            entryP99Halves=[p99_of(report.get(half), 'entryLatencyByCommitCohort') for half in ('measuredFirstHalf', 'measuredSecondHalf')],
            waitP99Halves=[p99_of(report.get(half), 'scheduledToProducerCommit') for half in ('measuredFirstHalf', 'measuredSecondHalf')],
            screenReasons=screens(report)))
    window_ms = (report.get('measurementWindowSeconds') or 0) * 1000
    middle = window_ms / 2
    halves = ((0, middle), (middle, window_ms))
    wait = [r['scheduledToProducerCommitMs'] for r in results if r.get('scheduledToProducerCommitMs') is not None]
    entry = [r['producerCommitToFirstHandlerMs'] for r in results]
    figures = dict(
        admitted=report.get('admittedMessages'), dropped=report.get('droppedBeforeCommit'),
        entryP99=percentile(entry, .99), waitP99=percentile(wait, .99),
        entryP99Halves=[percentile([r['producerCommitToFirstHandlerMs'] for r in results
                                    if low <= r['producerCommitAtMs'] < high], .99) for low, high in halves],
        waitP99Halves=[percentile([r['scheduledToProducerCommitMs'] for r in results
                                   if r.get('scheduledAtMs') is not None and low <= r['scheduledAtMs'] < high], .99)
                       for low, high in halves],
        screenReasons=screens(report))
    return judge_limits(report, phase, figures)


def p99_of(part, name):
    return ((part or {}).get(name) or {}).get('p99')


def screens(report):
    return list(report.get('sustainableScreenReasons') or []) + list(report.get('durableScreenReasons') or [])


def judge_limits(report, phase, figures):
    # The limit from commit to handler is for the full path only. A direct path that drops, queues or falls behind has a wrong
    # mean, which would hide the cost of the outbox, so everything else holds for it too.
    direct = report.get('path') == 'direct'
    sparse = phase == 'sparse'
    failed = []
    # Q22: delay and backlog must not grow, in every cell. The harness names a growing backlog in sustainableScreenReasons.
    # A hang run intentionally holds back the hanging destination's rows until heal, so overall backlog growth is expected.
    growth = [] if phase == 'hang' else [r for r in report.get('sustainableScreenReasons') or [] if r.startswith('backlogSlope')]
    if growth:
        failed.append('backlog grows: ' + '; '.join(growth))
    if figures['dropped']:
        failed.append(f"{figures['dropped']} dropped")
    if not direct and (figures['entryP99'] is None or figures['entryP99'] >= LIMIT_MS):
        failed.append(f"commit to handler p99 {fmt(figures['entryP99'])} ms")
    if figures['waitP99'] is None or figures['waitP99'] > LIMIT_MS:
        failed.append(f"wait before commit p99 {fmt(figures['waitP99'])} ms")
    if phase in HALVES_REQUIRED:
        for name, entry_p99, wait_p99 in zip(('first', 'second'), figures['entryP99Halves'], figures['waitP99Halves']):
            if entry_p99 is None or wait_p99 is None:
                failed.append(f'the {name} half has no commit or no scheduled event, so its limits are not shown')
    if not sparse:
        for name, value in zip(('first', 'second'), figures['entryP99Halves']):
            if not direct and value is not None and value >= LIMIT_MS:
                failed.append(f'commit to handler p99 {fmt(value)} ms in the {name} half')
        for name, value in zip(('first', 'second'), figures['waitP99Halves']):
            if value is not None and value > LIMIT_MS:
                failed.append(f'wait before commit p99 {fmt(value)} ms in the {name} half')
    return figures, failed


def old_ids(report, results):
    """The share of events whose id was older than ID_AGE_LIMIT_MS at their producer commit, or None without a start time."""
    if not report.get('startedAtUtc') or not results:
        return None
    start_ms = parse_time(report['startedAtUtc']).timestamp() * 1000
    old = sum(1 for r in results if start_ms + r['producerCommitAtMs'] - id_time_ms(r['messageId']) > ID_AGE_LIMIT_MS)
    return old / len(results)


def run_span(report):
    start = parse_time(report['startedAtUtc'])
    return start.timestamp(), start.timestamp() + (report.get('measurementWindowSeconds') or 0)


def overlaps(checkpoint, start_s, end_s):
    cp_start = checkpoint['start'].timestamp()
    cp_end = checkpoint['end'].timestamp() if checkpoint['end'] else math.inf
    return cp_start < end_s and cp_end > start_s


def windows(report, results, all_checkpoints, size_s=WINDOW_S):
    """Windows of size_s over the measurement window: the p99 of both legs and whether a normal checkpoint ran in it."""
    start_s, end_s = run_span(report)
    count = max(1, math.ceil((end_s - start_s) / size_s))
    timeline = (report.get('stall') or {}).get('timeline')
    rows = []
    for index in range(count):
        low, high = index * size_s * 1000, (index + 1) * size_s * 1000
        entry = [r['producerCommitToFirstHandlerMs'] for r in results if low <= r['producerCommitAtMs'] < high]
        wait = [r['scheduledToProducerCommitMs'] for r in results
                if r.get('scheduledAtMs') is not None and low <= r['scheduledAtMs'] < high]
        w_start, w_end = start_s + index * size_s, min(end_s, start_s + (index + 1) * size_s)
        in_window = [t for t in timeline or [] if low <= t['second'] * 1000 < high]
        rows.append(dict(index=index, start=w_start, seconds=w_end - w_start, events=len(entry), entryP99=percentile(entry, .99),
                         waitP99=percentile(wait, .99),
                         # Offered events stand for scheduled ones where the timeline has them; dropped ones were scheduled too.
                         scheduled=(sum(t.get('offered') or 0 for t in in_window) if timeline is not None else len(wait)),
                         dropped=None if timeline is None else sum(t.get('dropped') or 0 for t in in_window),
                         checkpoint=any(normal(c) and overlaps(c, w_start, w_end) for c in all_checkpoints)))
    return rows


def pilot_verdict(report, results, all_checkpoints):
    """Whether a whole normal checkpoint ran inside the pilot, and whether it broke a 100 ms limit in its windows. A dropped
    event breaks the window it was dropped in (Q22): it has no result, so the window's p99 cannot show it."""
    start_s, end_s = run_span(report)
    whole = [c for c in all_checkpoints if normal(c) and c['end'] and start_s <= c['start'].timestamp()
             and c['end'].timestamp() <= end_s]
    rows = windows(report, results, all_checkpoints)
    if not whole:
        return 'undecided', 'No whole checkpoint started and ended inside the measured window, so the pilot decides nothing.', rows
    dropped = report.get('droppedBeforeCommit') or 0
    placed = sum(w['dropped'] or 0 for w in rows)

    def bad(w):
        # A window that had scheduled events but no commit or no p99 cannot show that it kept the limits.
        missing = w['scheduled'] > 0 and (w['entryP99'] is None or w['waitP99'] is None)
        return (missing or (w['entryP99'] is not None and w['entryP99'] >= LIMIT_MS)
                or (w['waitP99'] is not None and w['waitP99'] > LIMIT_MS) or (w['dropped'] or 0) > 0)
    names = lambda ws: ', '.join(str(w['index']) for w in ws)
    with_cp = [w for w in rows if w['checkpoint'] and bad(w)]
    without = [w for w in rows if not w['checkpoint'] and bad(w)]
    if with_cp and without:
        return ('missed, also without a checkpoint', f'Windows with a normal checkpoint ({names(with_cp)}) and windows without '
                f'one ({names(without)}) broke a 100 ms limit or dropped events, so the checkpoint is not shown to be the cause. '
                'Look at the disk and the load first.', rows)
    if with_cp:
        return 'breaks', (f'A normal checkpoint broke a 100 ms limit or dropped events (windows {names(with_cp)}). '
                          'Q22 says: stop and ask the owner again about C8.'), rows
    if placed != dropped:
        # Drops outside every window (a late scheduler, or no timeline) could have come from the checkpoint.
        return 'undecided', (f'The pilot dropped {dropped} events and its windows place {placed} of them, so it cannot hold.'
                             + ('' if rows[0]['dropped'] is not None else ' Its report has no stall.timeline.')), rows
    # A checkpoint that ends just before a window border can leave its slow tail in the next window, which then counts as
    # one without a checkpoint.
    after = [w for w in without if any(normal(c) and c['end'] and 0 <= w['start'] - c['end'].timestamp() <= AFTER_CHECKPOINT_S
                                       for c in all_checkpoints)]
    if after:
        return 'undecided', (f'Windows {names(after)} began within {AFTER_CHECKPOINT_S} s after a normal checkpoint ended and broke '
                             'a 100 ms limit or dropped events. The checkpoint may have caused it or not; the pilot cannot '
                             'tell, so it cannot hold.'), rows
    text = 'A normal checkpoint ran inside the window and no window it touched broke a 100 ms limit or dropped an event.'
    if without:
        return 'missed without a checkpoint', (text + f' Windows without a checkpoint ({names(without)}) did; the pilot does not '
                                               'show why. The pairs would miss the limits too, so it does not hold.'), rows
    return 'holds', text, rows


def undisturbed(verdict, reasons):
    """A disturbed pilot cannot hold: it must not start the pairs or support the promise."""
    return 'undecided' if verdict == 'holds' and reasons else verdict


# ---- Step 4: the same load with and without the outbox, in pairs (Q22, Q23). A run of a pair is named <group>-p<number>-<arm>.
# Odd pairs run the first arm of ARMS first, even pairs the second. The report shows every attempted pair.

PAIR = re.compile(r'^(.+)-p(\d+)-(a|b|direct|full)$')
ARMS = (('direct', 'full'), ('a', 'b'))  # the difference of a pair is the second arm minus the first
SERIES_PAIRS, SERIES_T = 10, 1.833  # one-sided 95% value of Student's t; another number of pairs needs another value
SAME_PAIRS, SAME_T = 8, 2.365  # two-sided 95%
EXTRA_LIMIT_MS, EXTRA_GOAL_MS = 30, 20
SAME_LIMIT_MS = 5
PLANTED_MS = (25, 45)
ALLOCATION_LIMIT = 10_000
# Written before the series: only a void pair is run again, in its own order, and at most this many in a group.
MAX_REPLACEMENTS = 3
# The harness writes this line for every check that finds an event or its effect lost, doubled, wrong or unfinished
# (EffectFailure.cs). Such a full run fails; it is no harness error.
EFFECT_MARKER = 'EFFECT FAILURE'
CONTROLS = ('same-sparse', 'same-steady', 'planted-sparse', 'planted-stall')


def broken(failures):
    return 'fail', 'A run broke a limit, and one is enough: ' + '; '.join(failures) + '.'


def series_verdict(differences, failures):
    """The promise of at most 30 ms extra over ten pair differences, and `failures`, the limits that its runs broke."""
    if failures:
        return broken(failures)
    if len(differences) != SERIES_PAIRS:
        return 'undecided', f'{len(differences)} valid pairs, and the rule needs {SERIES_PAIRS}.'
    mean, spread = statistics.mean(differences), statistics.stdev(differences)
    bound = mean + SERIES_T * spread / math.sqrt(SERIES_PAIRS)
    return ('pass' if bound <= EXTRA_LIMIT_MS else 'fail',
            f'Mean {fmt(mean)} ms, standard deviation {fmt(spread)} ms, 95% bound {fmt(bound)} ms, limit {EXTRA_LIMIT_MS} ms. '
            f"{EXTRA_GOAL_MS} ms: {'met' if bound <= EXTRA_GOAL_MS else 'not met'}.")


def same_build_verdict(a_first, b_first, failures=()):
    """The same build in both arms: the 95% interval of the difference must stay within 5 ms of 0, and no run may break a limit."""
    if failures:
        return broken(failures)
    if len(a_first) != SAME_PAIRS / 2 or len(b_first) != SAME_PAIRS / 2:
        return 'undecided', f'{len(a_first)} and {len(b_first)} valid pairs in the two orders, and the rule needs {SAME_PAIRS // 2} in each.'
    differences = a_first + b_first
    mean = statistics.mean(differences)
    half = SAME_T * statistics.stdev(differences) / math.sqrt(SAME_PAIRS)
    return ('pass' if -SAME_LIMIT_MS <= mean - half and mean + half <= SAME_LIMIT_MS else 'fail',
            f'95% interval {fmt(mean - half)} to {fmt(mean + half)} ms, allowed -{SAME_LIMIT_MS} to {SAME_LIMIT_MS} ms. Mean by order: '
            f'{fmt(statistics.mean(a_first))} ms with a first and {fmt(statistics.mean(b_first))} ms with b first.')


def planted_verdict(difference, failures=()):
    if failures:
        return broken(failures)
    if difference is None:
        return 'undecided', 'No valid pair.'
    low, high = PLANTED_MS
    return ('pass' if low <= difference <= high else 'fail',
            f'The planted delay of 35 ms shows as {fmt(difference)} ms; {low} to {high} ms is right.')


def allocation_verdict(differences):
    if len(differences) != SERIES_PAIRS:
        return 'undecided', f'{len(differences)} valid pairs, and the rule needs {SERIES_PAIRS}.'
    mean = statistics.mean(differences)
    return ('pass' if mean <= ALLOCATION_LIMIT else 'fail',
            f'Mean {fmt(mean, 0)} bytes extra per effect over {len(differences)} pairs, limit {ALLOCATION_LIMIT}. '
            'A verdict of its own, which does not decide the latency.')


def soak_verdict(found):
    """The soak with cleanup: the limits of its run, and cleanups that removed rows under the load and never failed."""
    if not found['report']:
        return 'fail', f"The run failed: {found['error']}."
    cleanups = found['report'].get('cleanups') or []
    failures = found['limits'] + [f"a cleanup failed: {c['error']}" for c in cleanups if c.get('error')]
    if not cleanups:
        failures.append('no cleanup ran')
    # The one at the start of the service runs before the load and finds nothing to remove.
    elif not all(sum(c[rows] for c in cleanups if c['startedAtMs'] >= 0) for rows in ('processed', 'inbox')):
        failures.append('no cleanup removed messages and inbox markers during the measured run')
    if failures:
        return 'fail', '; '.join(failures) + '.'
    if found['void']:
        return 'undecided', 'The run was disturbed: ' + '; '.join(found['void']) + '.'
    return 'pass', f'{len(cleanups)} cleanups ran without an error, and the run kept the limits.'


def hang_verdict(found, quiet_warnings=(), *, wsl=False, has_preflight=True, full_mode=True):
    """Step 6.6 verdict: correctness on any host (no loss, no retry spent, no dead letter, no healthy pause, actual duration,
    required evidence, and pre-heal same-row second-round proof above 15 minutes), and the 100 ms limit for the 10-minute hang
    at the full 500/s acceptance workload on a quiet Linux host only. Returns (correctness, latency, text)."""
    if not found.get('report'):
        return 'fail', 'undecided', f"The run failed: {found.get('error')}."
    report = found['report']
    iso = report.get('isolation') or {}
    hang = report.get('hang') or {}
    if not iso or not hang:
        return 'fail', 'undecided', 'The report has no isolation or hang section.'
    failures = []
    if report.get('broker') != 'rabbitmq':
        failures.append(f"broker was {report.get('broker')!r}, expected 'rabbitmq'")
    if report.get('rabbitQueue') != 'quorum':
        failures.append(f"rabbitQueue was {report.get('rabbitQueue')!r}, expected 'quorum'")
    if report.get('separateConnection') is not True:
        failures.append('separateConnection was not enabled')
    expected = HANG_BY_NAME.get(found.get('name'))
    if expected and report.get('outboxLayout') != expected[0]:
        failures.append(f"outboxLayout was {report.get('outboxLayout')!r}, expected {expected[0]!r}")
    if report.get('droppedBeforeCommit'):
        failures.append(f"{report['droppedBeforeCommit']} dropped before commit")
    if not iso.get('active'):
        failures.append('isolation was not active')
    if (iso.get('connectionsOpened') or 0) < 2:
        failures.append(f"only {iso.get('connectionsOpened') or 0} broker connection(s) opened")
    if iso.get('healthyDestinationEverPaused'):
        failures.append('the healthy destination was paused')
    if not iso.get('hangingDestinationPaused'):
        failures.append('the hanging destination was never paused')
    paused_end = iso.get('pausedDestinationsAtEnd') or []
    if paused_end:
        failures.append('still paused at end: ' + ', '.join(paused_end))
    if (iso.get('retriedRowsAtEnd') or 0) > 0:
        failures.append(f"{iso['retriedRowsAtEnd']} outbox row(s) spent a retry")
    if (iso.get('messagesRetried') or 0) > 0:
        failures.append(f"{iso['messagesRetried']} retry counter increment(s)")
    if (iso.get('deadLettersAtEnd') or 0) > 0:
        failures.append(f"{iso['deadLettersAtEnd']} dead letter row(s)")
    if (iso.get('messagesFailedPermanently') or 0) > 0:
        failures.append(f"{iso['messagesFailedPermanently']} permanent failure counter increment(s)")
    before = hang.get('beforeHeal') or {}
    if (before.get('pausedRows') or 0) <= 0:
        failures.append('no paused rows were in PostgreSQL before heal')
    if (before.get('retriedRows') or 0) > 0:
        failures.append(f"{before['retriedRows']} row(s) retried before heal")
    if (before.get('deadLetters') or 0) > 0:
        failures.append(f"{before['deadLetters']} dead letter(s) before heal")
    put_off = iso.get('messagesPutOffByDestination') or {}
    pause_starts = iso.get('pauseStartsByDestination') or {}
    healthy_dest = iso.get('healthyDestination')
    hanging_dest = iso.get('hangingDestination')
    if healthy_dest and (put_off.get(healthy_dest) or 0) > 0:
        failures.append(f"{put_off[healthy_dest]} healthy message(s) put off")
    if healthy_dest and (pause_starts.get(healthy_dest) or 0) > 0:
        failures.append(f"healthy destination logged {pause_starts[healthy_dest]} pause start(s)")
    if (hang.get('healthyCount') or 0) <= 0 or (hang.get('hangingCount') or 0) <= 0:
        failures.append('missing healthy or hanging observations')
    if (hang.get('healthyDuringHangCount') or 0) <= 0 or (hang.get('hangingDuringHangCount') or 0) <= 0:
        failures.append('missing healthy or hanging observations during the hang window')
    first10 = hang.get('healthyFirst10s') or {}
    if first10.get('oldestCommitToHandlerMs') is None:
        failures.append('oldest healthy message of the first 10 s was not recorded')
    healthy = hang.get('healthyDuringHang') or {}
    entry_p99 = p99_of(healthy, 'commitToHandlerMs')
    wait_p99 = p99_of(healthy, 'scheduledToProducerCommitMs')
    if entry_p99 is None or wait_p99 is None:
        failures.append('healthy during-hang latency percentiles were not recorded')
    recovery = hang.get('recovery') or {}
    if recovery.get('lastHangingBusinessCommitAtMs') is None or recovery.get('lastHangingAcknowledgedAtMs') is None:
        failures.append('last hanging business commit or settlement timestamp was not recorded')
    if recovery.get('toLastBusinessCommitSeconds') is None:
        failures.append('recovery to last business commit was not recorded')
    if recovery.get('toLastBacklogBusinessCommitSeconds') is None:
        failures.append('backlog recovery to last pre-heal business commit was not recorded')

    planned = hang.get('plannedHangSeconds') or 0
    actual = hang.get('actualHangSeconds') or 0
    is_long = expected[2] if (full_mode and expected) else (planned > SECOND_ROUND_AFTER_S)
    if full_mode:
        if is_long:
            if planned <= SECOND_ROUND_AFTER_S or actual <= SECOND_ROUND_AFTER_S:
                failures.append(f'hang lasted {fmt(actual)} s (planned {fmt(planned, 0)} s), not over 15 minutes')
        else:
            if planned < HANG_SHORT_MIN_S or actual < HANG_SHORT_MIN_S:
                failures.append(f'hang lasted {fmt(actual)} s (planned {fmt(planned, 0)} s), below required {HANG_SHORT_MIN_S} s')
    elif actual < max(1.0, planned - 1.0):
        failures.append(f'hang lasted {fmt(actual)} s, shorter than planned {fmt(planned, 0)} s')

    if is_long:
        first_round = before.get('firstRoundRows') or 0
        second_round = before.get('secondRoundRows') or 0
        hanging_paused = before.get('hangingPausedRows') or 0
        put_off_before_heal = before.get('hangingPutOffsBeforeHeal')
        if first_round <= 0:
            failures.append('no first-round rows (<= 20 min next_retry_at) before heal, so 15-minute first put-off is not shown')
        if second_round <= 0:
            failures.append('no rows reached the second round (> 30 min next_retry_at) before heal')
        if hanging_paused <= 0 or put_off_before_heal is None:
            failures.append('pre-heal hanging paused row or put-off count missing, so repeated put-off is not shown')
        elif put_off_before_heal <= hanging_paused:
            failures.append(f'pre-heal hanging put-offs ({put_off_before_heal}) did not exceed distinct paused hanging rows '
                            f'({hanging_paused}), so a second put-off of the same row is not shown')
    correctness = 'fail' if failures else 'pass'

    disturbed = list(found.get('void') or []) + list(found.get('uncovered') or []) + list(quiet_warnings or ())
    if wsl and not has_preflight:
        disturbed.append('WSL2 session has no preflight.txt')
    if full_mode and not is_long:
        rate = report.get('offeredMessagesPerSecond') or 0
        if rate < HANG_ACCEPTANCE_RATE:
            disturbed.append(f'offered rate {rate}/s is below the {HANG_ACCEPTANCE_RATE}/s acceptance workload')
        payload_bytes = report.get('encodedBodyBytes')
        if payload_bytes != HANG_PAYLOAD_BYTES:
            disturbed.append(f'payload size {payload_bytes} B is not {HANG_PAYLOAD_BYTES} B')
        if actual < HANG_SHORT_MIN_S:
            disturbed.append(f'hang lasted {fmt(actual)} s (< {HANG_SHORT_MIN_S} s)')
        if (hang.get('hangSharePercent') or 0) <= 0:
            disturbed.append('hangSharePercent missing')

    if is_long:
        latency = 'not-gated'
        lat_note = f'healthy p99 {fmt(entry_p99)} ms (over-15-min check, 100 ms limit not gated here)'
    elif disturbed:
        latency = 'undecided'
        lat_note = (f'healthy p99 {fmt(entry_p99)} ms, wait p99 {fmt(wait_p99)} ms '
                    '(100 ms limit undecided: ' + '; '.join(disturbed) + ')')
    elif entry_p99 is not None and entry_p99 < LIMIT_MS and wait_p99 is not None and wait_p99 <= LIMIT_MS:
        latency = 'pass'
        lat_note = f'healthy p99 {fmt(entry_p99)} ms (< {LIMIT_MS} ms), wait p99 {fmt(wait_p99)} ms'
    else:
        latency = 'fail'
        lat_note = (f'healthy p99 {fmt(entry_p99)} ms, wait p99 {fmt(wait_p99)} ms '
                    f'(limit < {LIMIT_MS} ms commit to handler, <= {LIMIT_MS} ms wait)')
    corr_note = ('correctness failed: ' + '; '.join(failures) if failures
                 else 'correctness passed (0 lost, 0 retries, 0 dead letters, healthy never paused)')
    return correctness, latency, f'{corr_note}; {lat_note}.'


def inspect(folder, run, stat_samples, wsl):
    """What one end-to-end run left: its report and figures, the limits it broke (limits), why the host or others disturbed
    it (reasons), and the reasons that void its pair (void): foreign database activity, CPU steal, a harness error."""
    path = folder / run['report'] if run.get('report') else None
    found = dict(run=run, name=run['name'], report=None, results=None, figures=None, limits=[], reasons=[], void=[], share=None,
                 error=None, unexpected=False, uncovered=[])
    loaded = load_report(path) if run['exit'] == '0' and path else None
    try:
        if loaded:
            report, results = loaded
            found['figures'], found['limits'] = judge_run(report, results, phase=run['phase'])
            found['share'] = old_ids(report, results)
            found['span'] = run_span(report)
            found['report'], found['results'] = report, results
    except (TypeError, KeyError, ValueError, AttributeError):
        found['report'] = None
    if found['report'] is None:
        reason = failure_reason(folder, run)
        if run['exit'] == '0':
            reason += ', but its report is ' + ('damaged' if path and path.is_file() else 'missing')
            found['unexpected'] = True
        incomplete = Path(str(path) + '.incomplete.json') if path else None
        if incomplete and incomplete.is_file():
            document = read_json(incomplete)
            try:
                reason += '; ' + str(document['report'].get('incompleteReason'))
            except (TypeError, KeyError, AttributeError):
                reason += '; its .incomplete.json is damaged'
        found['error'] = reason
        log = folder / run['log'] if run.get('log') else None
        text = log.read_text(encoding='utf-8', errors='replace') if log and log.is_file() else ''
        lost = not run['name'].endswith('-direct') and EFFECT_MARKER in text
        found['limits' if lost else 'void'] = [reason]
        return found
    disk = report.get('postgresDisk') or {}
    foreign = []
    if disk.get('otherClients'):
        foreign.append(f"{disk['otherClients']} other client(s)")
    if disk.get('otherDatabaseWrites'):
        foreign.append(f"{disk['otherDatabaseWrites']} row writes in other databases")
    found['reasons'] = host_reasons(run, stat_samples, wsl) + foreign
    found['void'] = host_reasons(dict(run, notes=''), stat_samples, wsl) + foreign
    if 'CHECKPOINT before the run failed' in (run.get('notes') or ''):
        found['void'].append('CHECKPOINT before the run failed')
    pair = PAIR.match(run['name'])
    if pair and report.get('path') != ('direct' if pair[3] == 'direct' else 'outbox'):
        found['void'].append(f"the report says path {report.get('path')}")
    if not steal_covered(stat_samples, run.get('started'), run.get('ended')):
        found['uncovered'].append('steal')
    if disk.get('otherClients') is None or disk.get('otherDatabaseWrites') is None:
        found['uncovered'].append('foreign database activity')
    if run['phase'] == 'memory':
        if report.get('gcDynamicAdaptationMode') != '0':
            found['void'].append('the number of GC heaps was not fixed')
        if report.get('allocationCounterPlausible') is not True:
            found['void'].append('the allocation counter is below what the payload check alone allocated')
    return found


def pair_groups(inspected):
    """The pairs of a session by group: {group: [dict(number, arms={arm: run}, first, void, difference, values)]}."""
    groups = {}
    for found in inspected:
        match = PAIR.match(found['name'])
        if match:
            pair = groups.setdefault(match[1], {}).setdefault(int(match[2]), dict(number=int(match[2]), arms={}, first=match[3]))
            pair['arms'][match[3]] = found
    for pairs in groups.values():
        for pair in pairs.values():
            base, other = next(a for a in ARMS if pair['first'] in a)
            pair['void'] = [f"{reason} ({arm})" for arm, found in pair['arms'].items() for reason in found['void']]
            pair['void'] += [f'the {arm} run did not take place' for arm in (base, other) if arm not in pair['arms']]
            pair['values'] = [pair_value(pair['arms'].get(arm)) for arm in (base, other)]
            complete = None not in pair['values']
            pair['difference'] = pair['values'][1] - pair['values'][0] if complete else None
            pair['valid'] = complete and not pair['void']
    return {group: [pairs[number] for number in sorted(pairs)] for group, pairs in groups.items()}


def pair_value(found):
    """What a pair compares: bytes per effect in the allocation pairs, else the mean from the scheduled arrival to the
    consumer's business commit, in ms."""
    report = (found or {}).get('report')
    if not report:
        return None
    if found['run']['phase'] == 'memory':
        return report['cpu']['allocatedBytes'] / report['businessCommitted'] if report['businessCommitted'] else None
    return (report.get('scheduledToBusinessCommitMs') or {}).get('mean')


def group_verdict(group, pairs):
    """The verdict of a group of pairs, or None for the pairs that are published without one."""
    valid = [p for p in pairs if p['valid']]
    differences = [p['difference'] for p in valid]
    # A void run decides nothing, so its limits do not count either. A lost effect is no reason to void.
    failures = [f"{found['name']}: {limit}" for p in pairs for found in p['arms'].values() if not found['void']
                for limit in found['limits']]
    if group.startswith('series-'):
        verdict = series_verdict(differences, failures)
        uncovered = [f"{found['name']} ({', '.join(found['uncovered'])})" for p in valid for found in p['arms'].values()
                     if found['uncovered']]
        if verdict[0] == 'pass' and uncovered:
            # Without the evidence nobody knows whether the pair should have been void.
            return 'does not count', f"Runs not covered: {'; '.join(uncovered)}. {verdict[1]}"
        return verdict
    if group.startswith('same-'):
        return same_build_verdict(*([p['difference'] for p in valid if p['first'] == arm] for arm in 'ab'), failures)
    if group.startswith('planted-'):
        return planted_verdict(differences[0] if differences else None, failures)
    if group.startswith('memory-'):
        # The goal does not depend on the latency (Q23), but arms that did different work cannot be compared.
        dropped = [found['name'] for p in valid for found in p['arms'].values() if found['report'].get('droppedBeforeCommit')]
        if dropped:
            return 'undecided', f"Runs dropped events, so the arms did not do the same work: {', '.join(dropped)}."
        return allocation_verdict(differences)
    return None


def judge_session(inspected, meta, preflight):
    """Every verdict of a --step4 session by name: (verdict, text)."""
    verdicts = {}
    for group, pairs in pair_groups(inspected).items():
        verdict = group_verdict(group, pairs)
        if verdict and 'WSL2' in meta.get('machine', '') and not preflight and group.startswith('series-'):
            verdict = 'does not count', 'A series on WSL2 needs its preflight.txt, and this folder has none. ' + verdict[1]
        if verdict:
            verdicts[group] = verdict
    for found in inspected:
        if found['name'] == 'planted-stall':
            dropped = (found['report'] or {}).get('droppedBeforeCommit')
            verdicts['planted-stall'] = ('pass' if dropped else 'fail', 'The producer stood still for 1.5 s, and the harness '
                                         f"reported {'nothing' if dropped is None else dropped} dropped events; it must report some.")
            if dropped and found['void']:
                verdicts['planted-stall'] = 'undecided', 'The run was disturbed: ' + '; '.join(found['void']) + '.'
        if found['run']['phase'] == 'soak':
            verdicts['soak'] = soak_verdict(found)
    return verdicts


def not_passed(verdicts, names):
    return [f'{name} {verdict}' for name in names for verdict in [verdicts.get(name, ('missing',))[0]] if verdict != 'pass']


def open_controls(folder):
    """The controls of a running session that did not pass. The series would prove nothing after one of them."""
    folder = Path(folder)
    meta = read_json(folder / 'session.json') or {}
    samples = read_stat_samples(folder)
    runs = [r for r in read_runs(folder) if r['name'].startswith(('same-', 'planted-'))]
    inspected = [inspect(folder, r, samples, 'WSL2' in meta.get('machine', '')) for r in runs]
    return not_passed(judge_session(inspected, meta, True), CONTROLS)


def pairs_section(inspected, runs, meta, verdicts, pilot_text):
    """The part of the summary for step 4, or nothing when the session holds no pairs."""
    groups = pair_groups(inspected)
    out = []
    if not groups:
        return out
    out += ['## Pairs with and without the outbox (step 4)', '',
            'The direct path writes, commits and then sends, without an outbox and without an inbox marker. It is **not crash-safe**: '
            'a crash between the commit and the broker\'s confirm loses the event. A pair compares the mean from the scheduled arrival '
            'to the consumer\'s business commit. The load comes at even intervals; real traffic comes in bursts, so the highest '
            'steady rate in practice is lower. Every attempted pair is listed. Only foreign database activity, CPU steal of 1% or '
            f'more and a harness error void a pair; a checkpoint does not. A void pair is run again, at most {MAX_REPLACEMENTS} times in a group.', '']
    for group, pairs in groups.items():
        memory = group.startswith('memory-')
        unit, digits = ('bytes', 0) if memory else ('ms', 2)
        base, other = next(a for a in ARMS if pairs[0]['first'] in a)
        out += [f'| Group | Pair | First | {base} {unit} | {other} {unit} | Difference {unit} | p99.9 {base} / {other} ms | '
                f'Commit to handler mean of {other}, ms | Status |', '|---|---|---|---|---|---|---|---|---|']
        for p in pairs:
            report = lambda arm: (p['arms'].get(arm) or {}).get('report') or {}
            p999 = [(report(arm).get('scheduledToBusinessCommitMs') or {}).get('p999') for arm in (base, other)]
            out.append(f"| {group} | {p['number']} | {p['first']} | {fmt(p['values'][0], digits)} | {fmt(p['values'][1], digits)} | "
                       f"{fmt(p['difference'], digits)} | {fmt(p999[0])} / {fmt(p999[1])} | "
                       f"{fmt((report(other).get('producerCommitToFirstHandlerMs') or {}).get('mean'), 2)} | "
                       f"{'void: ' + '; '.join(p['void']) if p['void'] else 'counts' if p['valid'] else 'failed'} |")
        verdict = verdicts.get(group)
        out += ['', f'Verdict of {group}: **{verdict[0]}**. {verdict[1]}' if verdict else f'{group} is published without a verdict.', '']
    if 'planted-stall' in verdicts:
        out += ['Verdict of planted-stall: **{}**. {}'.format(*verdicts['planted-stall']), '']
    by_name = {found['name']: found for found in inspected}
    longer = [pair_value(by_name.get(name)) for name in ('pilot-direct', 'pilot')]
    if None not in longer:
        out += [f'The longer pair, with a checkpoint in it: direct {fmt(longer[0], 2)} ms, full {fmt(longer[1], 2)} ms, difference '
                f'{fmt(longer[1] - longer[0], 2)} ms. It is published and does not count among the ten.', '']
    # The promise needs both cells, and controls that show that the harness sees a difference.
    open_ = not_passed(verdicts, ('series-sparse', 'series-steady', *CONTROLS, *(['soak'] if 'soak' in verdicts else [])))
    open_ += [f"counters {verdict}" for verdict in [next(('pass' if r['exit'] == '0' else 'fail' for r in runs
                                                          if r['phase'] == 'counters'), 'missing')] if verdict != 'pass']
    if pilot_text != 'holds':
        open_.append(f"pilot {pilot_text or 'missing'}")
    failed = any(verdicts.get(name, ('missing',))[0] == 'fail' for name in ('series-sparse', 'series-steady'))
    out += [f"The promise of at most {EXTRA_LIMIT_MS} ms extra: **{'fail' if failed else 'not shown' if open_ else 'pass'}**."
            + (f" Not passed: {', '.join(open_)}." if open_ else '')
            + (' A smoke run decides nothing.' if 'smoke' in meta.get('mode', '') else ''), '']
    return out


def half_section(inspected):
    """Checkpoints by reason and WAL of each half, which the harness reads from the server (postgresWindow)."""
    rows = [(f['name'], f['report']['postgresWindow']) for f in inspected if f['report'] and f['report'].get('postgresWindow')]
    if not rows:
        return []
    cells = lambda h: f"{h['checkpointsTimed']} timed, {h['checkpointsRequested']} requested | {fmt(h['walBytes'] / 1e6)}"
    return ['## Checkpoints and WAL by half', '',
            'A timed checkpoint started because checkpoint_timeout passed, a requested one because the WAL reached max_wal_size or '
            'somebody asked. A checkpoint is counted in the half in which it started and can run on into the next; pg.log has both ends.', '',
            '| Run | First half | WAL, MB | Second half | WAL, MB |', '|---|---|---|---|---|',
            *(f"| {name} | {cells(w['firstHalf'])} | {cells(w['secondHalf'])} |" for name, w in rows), '']


def soak_section(inspected, verdicts):
    out = []
    for found in inspected:
        if found['run']['phase'] != 'soak':
            continue
        report = found['report'] or {}
        out += [f"## Cleanup and memory of {found['name']}", '', 'Verdict of soak: **{}**. {}'.format(*verdicts['soak']), '']
        if not report.get('cleanups'):
            continue
        out += [f"Duplicate deliveries up to the last settlement: {report.get('duplicateDeliveriesObservedThroughLastAck')}.", '',
                f"{report.get('seedRows')} published messages and as many inbox markers ran out of their retention evenly during the run.", '',
                '| Start, s | Duration, ms | Processed | Failed | Inbox | Partitions dropped |', '|---|---|---|---|---|---|']
        out += [f"| {fmt(c['startedAtMs'] / 1000)} | {fmt(c['durationMs'])} | {c['processed']} | {c['failed']} | {c['inbox']} | "
                f"{c['partitionsDropped']} |{' ' + c['error'] if c.get('error') else ''}" for c in report['cleanups']]
        out += ['', '| After a full collection | Live, MB | Committed, MB | Resident, MB |', '|---|---|---|---|']
        out += [f"| {when} the run | " + ' | '.join(fmt(m[key] / 1e6) for key in ('liveBytes', 'committedBytes', 'residentBytes')) + ' |'
                for when, m in (('before', report['memoryBefore']), ('after', report['memoryAfter']))]
        out += ['', 'The process also holds the harness\'s own record of every message, made before the first figure. Only the resident '
                'figure can show a leak outside .NET.', '']
    return out


def hang_section(inspected, meta, has_preflight=True):
    """The part of the summary for step 6.6 (quiet-run.sh --hang), and its open verdicts."""
    mode = meta.get('mode') or ''
    is_hang_session = mode.startswith('hang')
    full_mode = is_hang_session and 'smoke' not in mode
    wsl = 'WSL2' in meta.get('machine', '')
    runs = [found for found in inspected if found['run']['phase'] == 'hang']
    if not runs and not is_hang_session:
        return [], []
    quiet_warnings = meta.get('quietWarnings') or []
    shared_host = any('QR_SHARED_HOST=1' in w for w in quiet_warnings)
    out = ['## Long-hang isolation checks (step 6.6)', '',
           'Correctness (no event lost, no attempt spent by the pause, no dead letter, no healthy destination paused, and '
           'pre-heal repeated put-off evidence when the hang exceeds 15 minutes) is decided on any host. The 100 ms limit '
           '(commit to handler p99 for the healthy destination over the whole 10-minute hang at the 500/s acceptance workload) '
           'is decided only on a quiet Linux host; on a shared or disturbed host its figures are leads and the 100 ms verdict '
           'stays undecided.', '',
           '| Run | Layout | Hang planned / actual, s | Healthy p99, ms | Oldest healthy first 10 s, ms | Wait p99, ms | '
           'Duplicates healthy / hanging | Paused / 2nd-round rows | Backlog recovery, s | Correctness | 100 ms limit |',
           '|---|---|---|---|---|---|---|---|---|---|---|']
    details = []
    open_verdicts = []
    seen = set()
    for found in runs:
        seen.add(found['name'])
        corr, lat, text = hang_verdict(found, quiet_warnings, wsl=wsl, has_preflight=has_preflight, full_mode=full_mode)
        report = found.get('report') or {}
        hang = report.get('hang') or {}
        before = hang.get('beforeHeal') or {}
        recovery = hang.get('recovery') or {}
        healthy = hang.get('healthyDuringHang') or {}
        first10 = hang.get('healthyFirst10s') or {}
        layout = report.get('outboxLayout') or '?'
        backlog_rec = recovery.get('toLastBacklogBusinessCommitSeconds')
        if backlog_rec is None:
            backlog_rec = recovery.get('toLastBusinessCommitSeconds')
        out.append(f"| {found['name']} | {layout} | {fmt(hang.get('plannedHangSeconds'), 0)} / {fmt(hang.get('actualHangSeconds'))} | "
                   f"{fmt(p99_of(healthy, 'commitToHandlerMs'))} | {fmt(first10.get('oldestCommitToHandlerMs'))} | "
                   f"{fmt(p99_of(healthy, 'scheduledToProducerCommitMs'))} | "
                   f"{hang.get('healthyDuplicates', 'none')} / {hang.get('hangingDuplicates', 'none')} | "
                   f"{before.get('pausedRows', 'none')} / {before.get('secondRoundRows', 'none')} | "
                   f"{fmt(backlog_rec)} | **{corr}** | **{lat}** |")
        details.append(f"- {found['name']}: {text}")
        if corr != 'pass':
            open_verdicts.append(f"{found['name']} correctness {corr}")
        if lat == 'fail' or (lat == 'undecided' and not shared_host):
            open_verdicts.append(f"{found['name']} 100ms {lat}")
    if full_mode:
        for expected_name, _, _, _ in HANG_EXPECTED:
            if expected_name not in seen:
                details.append(f'- {expected_name}: missing from session.')
                open_verdicts.append(f'{expected_name} missing')
    out += ['', *details, '']
    return out, open_verdicts


def replacements(folder, group, wanted):
    """The numbers of the pairs to run in place of void ones, so that each order has half of `wanted` valid pairs. A number has
    the parity of the pair it replaces, because the parity decides the order."""
    folder = Path(folder)
    wsl = 'WSL2' in (read_json(folder / 'session.json') or {}).get('machine', '')
    samples = read_stat_samples(folder)
    runs = [r for r in read_runs(folder) if (PAIR.match(r['name']) or [None, None])[1] == group]
    pairs = pair_groups([inspect(folder, r, samples, wsl) for r in runs]).get(group, [])
    used, found = {p['number'] for p in pairs}, []
    left = MAX_REPLACEMENTS - max(0, len(pairs) - wanted)
    for parity in (1, 0):
        # A pair that failed a limit is not void: it stays.
        short = (wanted + parity) // 2 - sum(1 for p in pairs if not p['void'] and p['number'] % 2 == parity)
        number = wanted + 1
        while short > 0 and len(found) < left:
            if number % 2 == parity and number not in used:
                found.append(number)
                short -= 1
            number += 1
    return found


def fmt(value, digits=1):
    if value is None:
        return 'none'
    return f'{value:.{digits}f}'


def read_runs(folder):
    path = folder / 'runs.tsv'
    if not path.is_file():
        return []
    with open(path, encoding='utf-8', newline='') as stream:
        return list(csv.DictReader(stream, delimiter='\t'))


def failure_reason(folder, run):
    log = folder / run['log'] if run.get('log') else None
    lines = log.read_text(encoding='utf-8', errors='replace').splitlines() if log and log.is_file() else []
    hit = next((line.strip() for line in lines if 'Exception' in line or 'error' in line.lower()), None)
    return f"exit {run['exit']}" + (f': {hit[:240]}' if hit else '')


def median_or_none(values):
    values = [v for v in values if v is not None]
    return statistics.median(values) if values else None


def lane_of(run):
    """The broker control row runs in a process of its own, but it belongs to the broker lane."""
    return 'broker' if run['lane'] == 'broker-control' else run['lane']


def short_version(text):
    return (text or '').split('+')[0]


def frameworks(folder, runs, stat_samples=(), wsl=False):
    """Per lane, row and cell: each build's per-process median by round, the processes that failed, the versions each
    build really loaded, and the processes the host disturbed. Only a process with exit 0, the requested Wolverine loaded
    and every sample it was asked for enters the medians; the rest stays in its raw files and is listed."""
    cells, failed, versions, disturbed = {}, [], {}, []
    for run in (r for r in runs if r['phase'] == 'frameworks'):
        build, lane, name = run['build'], lane_of(run), run['name']
        out = folder / run['report']
        round_ = int(re.match(r'r(\d+)-', name)[1]) if re.match(r'r(\d+)-', name) else 0
        expected = [row for row in run.get('rows', '').split(',') if row]
        problems = [failure_reason(folder, run)] if run['exit'] != '0' else []
        samples = read_json(out / 'samples.json')
        count = {}
        try:
            for sample in samples or []:
                key = (sample['Library'], sample['PayloadBytes'], sample['BatchSize'])
                count[key] = count.get(key, 0) + 1
                if not {'MessagesPerSecond', 'MeanMilliseconds'} <= sample.keys():
                    raise KeyError('MessagesPerSecond')
        except (TypeError, KeyError):
            samples = None
        if samples is None:
            if (out / 'samples.json').is_file():
                problems.append('samples.json is damaged')
            elif run['exit'] == '0':
                problems.append('it wrote no samples.json')
            samples, count = [], {}
        environment = read_json(out / 'environment.json')
        if isinstance(environment, dict):
            loaded = environment.get('loadedFrameworks') or environment.get('packages') or {}
            for package in ('Wolverine', 'Npgsql'):
                if loaded.get(package):
                    versions.setdefault(build, {}).setdefault(package, set()).add(short_version(loaded[package]))
            if short_version(loaded.get('Wolverine')) != run.get('version'):
                problems.append(f"loaded Wolverine {short_version(loaded.get('Wolverine')) or 'none'}, not the requested "
                                f"{run.get('version')}")
        elif run['exit'] == '0':
            problems.append('environment.json is missing or damaged, so the loaded version is unknown')
        payloads = [int(x) for x in (run.get('payloads') or '').split(',') if x]
        batches = [int(x) for x in (run.get('batches') or '').split(',') if x]
        wanted = int(run['samples']) if run.get('samples') else 1
        for row in expected:
            if not any(key[0] == row for key in count):
                problems.append(f'row {row} has no sample')
                continue
            short = [f'{p} B x {b} has {count.get((row, p, b), 0)} of {wanted} samples'
                     for p in payloads for b in batches if count.get((row, p, b), 0) < wanted]
            if short:
                problems.append(f'row {row}, ' + ', '.join(short))
        if problems:
            failed.append(f"{name}: {'; '.join(problems)}; its figures are left out")
            continue
        reasons = host_reasons(run, stat_samples, wsl)
        if reasons:
            disturbed.append(f"{name}: disturbed, {', '.join(reasons)}; left out of the ratios")
            continue
        per_cell = {}
        for sample in samples:
            per_cell.setdefault((lane, sample['Library'], sample['PayloadBytes'], sample['BatchSize']), []).append(sample)
        for key, group in per_cell.items():
            cells.setdefault(key, {}).setdefault(build, {})[round_] = (
                statistics.median(x['MessagesPerSecond'] for x in group), statistics.median(x['MeanMilliseconds'] for x in group))
    return cells, failed, versions, disturbed


CONTROL_ROWS = {'producer': 'PrinczArray', 'broker': 'PrinczDispatcher-p16'}
# When this library's broker row has no figures in one build, the row that ran in both builds stands in, and the summary says so.
SUBSTITUTE_ROWS = {'broker': 'MassTransit'}


def paired_rounds(builds):
    """The rounds in which both builds have a figure; a ratio compares only those. The order of the builds alternates by
    round (w6 first in odd rounds), so when rounds are lost the rest can hold one order more often and the order can tilt a
    ratio. The table shows the rounds and says when that happened."""
    return sorted(set(builds.get('w6', {})) & set(builds.get('w7', {})))


def build_median(builds, build, index=0):
    return median_or_none([builds[build][r][index] for r in paired_rounds(builds)])


def control_drift(cells, library, lane):
    """The w7 / w6 ratios of one row in one lane, per cell, where the row has figures in both builds."""
    ratios = []
    for (cell_lane, cell_library, _, _), builds in sorted(cells.items()):
        if cell_lane == lane and cell_library == library:
            w6, w7 = build_median(builds, 'w6'), build_median(builds, 'w7')
            if w6 and w7:
                ratios.append(w7 / w6)
    return ratios


def summary(folder):
    """Writes summary.md. Returns its path, the number of runs that ended with exit 0 but left a missing or damaged file, and
    the verdicts of a full --step4 session that did not pass."""
    folder = Path(folder)
    runs = read_runs(folder)
    disturbed_list = []
    # Runs that ended with exit 0 but left a missing or damaged file; the shell does not see them, so main reports them.
    unexpected = 0
    meta = read_json(folder / 'session.json')
    if not isinstance(meta, dict):
        if (folder / 'session.json').is_file():
            disturbed_list.append('session.json is damaged, so the facts of the session are unknown')
            unexpected += 1
        meta = {}
    wsl = 'WSL2' in meta.get('machine', '')
    stat_samples = read_stat_samples(folder)
    log_text = (folder / 'pg.log').read_text(encoding='utf-8', errors='replace') if (folder / 'pg.log').is_file() else ''
    all_checkpoints = checkpoints(log_text)
    out = [f"# Quiet run {meta.get('started', '')} ({meta.get('mode', 'unknown')} mode)", '']
    planned_path = folder / 'planned.txt'
    planned = planned_path.read_text(encoding='utf-8').split() if planned_path.is_file() else []
    done = {r['name'] for r in runs}
    missing = [name for name in planned if name not in done]
    # Exit 6 and 8 mean that the session ran to its end and some runs or verdicts failed; they are listed below. Exit 8 before
    # that end means that the controls stopped it.
    unfinished = meta.get('interrupted') or meta.get('exitCode') not in (0, 6, None) and not (meta.get('exitCode') == 8 and not missing)
    if unfinished:
        what = 'it was interrupted' if meta.get('interrupted') else f"it ended with exit {meta.get('exitCode')}"
        out += [f"This session did not finish: {what}" + (f", after: {meta['lastMessage']}" if meta.get('lastMessage') else '')
                + f". {len(missing)} of {len(planned)} planned runs did not take place.", '']
    machine = meta.get('machine', 'unknown machine')
    out += [f"Machine: {machine}. Commit {meta.get('commit', '?')}{' with uncommitted changes' if meta.get('dirty') else ''}.",
            'Every figure below was taken on this machine and names it through this line. The three RabbitMQ nodes ran on this '
            'machine and shared its disk, with no real network between them.', '']
    if 'smoke' in (meta.get('mode') or ''):
        out += ['**This was a smoke run.** Its sizes are tiny and the machine was not checked for quiet. It shows that every '
                'phase works. Its figures decide nothing.', '']
    if meta.get('quietWarnings'):
        out += ['Quiet check: ' + '; '.join(meta['quietWarnings']), '']
    fsync_text = (folder / 'facts' / 'pg_test_fsync.txt')
    method = meta.get('walSyncMethod', 'fdatasync')
    line = fsync_line(fsync_text.read_text(encoding='utf-8', errors='replace'), method) if fsync_text.is_file() else None
    out += ['## Disk and PostgreSQL', '',
            f"pg_test_fsync on the volume that holds pg_wal, line of the active method ({method}): `{line or 'not found'}`. "
            'It measures an idle disk and cannot replace the pilot.', '',
            f"max_wal_size {meta.get('maxWalSize') or '?'}, checkpoint_timeout {meta.get('checkpointTimeout') or '?'}, "
            f"checkpoint_completion_target {meta.get('checkpointCompletionTarget') or '?'}. The facts are in preflight.txt and facts/.", '']

    e2e = [r for r in runs if r['phase'] not in ('frameworks', 'facts', 'counters')]
    inspected = []
    has_pairs = any(PAIR.match(r['name']) for r in e2e)
    has_hang = any(r['phase'] == 'hang' for r in e2e)
    for r in runs:
        if r['phase'] == 'counters':
            out += [f"Counter check (--check-counters, --check-event-ids and --check-allocations): {'passed' if r['exit'] == '0' else 'FAILED, ' + failure_reason(folder, r)}.", '']
            if r['exit'] != '0':
                disturbed_list.append(f"counters: failed, {failure_reason(folder, r)}")
        elif r['phase'] == 'facts' and r['exit'] != '0':
            disturbed_list.append(f"{r['name']}: failed, {failure_reason(folder, r)}")
    steal_unmeasurable = False
    out += ['## End-to-end runs', '',
            ('The verdicts are in the section on the pairs. ' if has_pairs else
             'The step 6.6 verdicts are in the long-hang section below. ' if has_hang else
             'A run is a lead, not a verdict: this session holds no pairs with a direct arm (quiet-run.sh --step4 runs them), so the '
             'promise of at most 30 ms extra is not measured here. ')
            + 'These rows say whether the two 100 ms limits and zero drops held in a run.', '',
            'Every run used --separate-connection 1: the consumers have a connection of their own, as in a real application, '
            'because the broker blocks a whole connection. Figures from before 2026-12-28 used one shared connection, so they '
            'are not comparable. The sparse-poll1 runs poll every 1 s (Q21), all other runs every 5 s.', '',
            '| Run | Status | Commit to handler p99 (halves) | Wait before commit p99 (halves) | Dropped | Ids older than 10 s | Checkpoints | Steal | Limits |',
            '|---|---|---|---|---|---|---|---|---|']
    pilot = None
    for run in e2e:
        steal_cell = steal_text(run.get('stat_before'), run.get('stat_after'), wsl)
        steal_unmeasurable = steal_unmeasurable or steal_cell == 'not measurable here'
        found = inspect(folder, run, stat_samples, wsl)
        inspected.append(found)
        unexpected += found['unexpected']
        if found['error']:
            out.append(f"| {run['name']} | failed: {found['error']} | | | | | | {steal_cell} | |")
            disturbed_list.append(f"{run['name']}: failed, {found['error']}")
            continue
        report, figures, failed, share, reasons = (found[key] for key in ('report', 'figures', 'limits', 'share', 'reasons'))
        start_s, end_s = found['span']
        if run['phase'] == 'pilot':
            pilot = (run, report, found['results'], reasons)
        found['results'] = None  # a session holds millions of rows
        inside = [c for c in all_checkpoints if overlaps(c, start_s, end_s)]
        if reasons:
            disturbed_list.append(f"{run['name']}: disturbed, {', '.join(reasons)}")
        halves = lambda values: ' / '.join(fmt(v) for v in values)
        out.append(f"| {run['name']} | {'disturbed' if reasons else 'ok'} | {fmt(figures['entryP99'])} ({halves(figures['entryP99Halves'])}) | "
                   f"{fmt(figures['waitP99'])} ({halves(figures['waitP99Halves'])}) | {figures['dropped']} | "
                   f"{fmt(None if share is None else 100 * share)}% ({report.get('eventIds')}) | "
                   f"{len([c for c in inside if normal(c)])} normal, {len(inside) - len([c for c in inside if normal(c)])} forced | "
                   f"{steal_cell} | "
                   f"{'held' if not failed else 'missed: ' + '; '.join(failed)}"
                   f"{' (screens: ' + '; '.join(figures['screenReasons']) + ')' if figures['screenReasons'] else ''} |")
    out += ['', 'The halves count for the steady, the capacity and the pilot cells, and not for the sparse cell (Q22); a half '
            'is a half-open interval of the window, as in the harness, and a commit after the window belongs to no half. An '
            'empty half fails those cells. Checkpoints are '
            'counted apart and do not void a run. A growing backlog (the harness\'s backlogSlope screens) fails every cell; a growing delay in the sparse cell shows in its halves but is not judged by a rule. The screens of the harness are quoted in the Limits column. Forced checkpoints are the script\'s own CHECKPOINT before each run. The '
            'column of old ids shows the share of events whose id was more than 10 s old at their commit; a run with '
            '`upfront` ids is the control of the old behaviour and is expected to show a large share in a long run.', '']

    out += half_section(inspected)
    out += ['## Checkpoint pilot (Q22)', '']
    verdict = None
    if pilot is None:
        out += ['The pilot has no report, so nothing is known about checkpoints.', '']
    else:
        run, report, results, reasons = pilot
        verdict, text, rows = pilot_verdict(report, results, all_checkpoints)
        if reasons:
            verdict = undisturbed(verdict, reasons)
            text += f" The pilot was disturbed ({', '.join(reasons)}), so this verdict is a lead only."
        out += [f'Verdict: **{verdict}**. {text}', '',
                '| Window (60 s) | Events | Dropped | Commit to handler p99 | Wait before commit p99 | Normal checkpoint in it |', '|---|---|---|---|---|---|']
        out += [f"| {w['index']} ({w['seconds']:.0f} s) | {w['events']} | {'none' if w['dropped'] is None else w['dropped']} | {fmt(w['entryP99'])} | {fmt(w['waitP99'])} | {'yes' if w['checkpoint'] else 'no'} |" for w in rows]
        start_s, end_s = run_span(report)
        out += ['', 'Checkpoints that touched the pilot:', '']
        out += [f"- {c['start']:%H:%M:%S} to {'running' if not c['end'] else format(c['end'], '%H:%M:%S')} ({c['reason']}): {c['detail']}"
                for c in all_checkpoints if overlaps(c, start_s, end_s)] or ['- none']
        out += ['']

    has_preflight = (folder / 'preflight.txt').is_file()
    verdicts = judge_session(inspected, meta, has_preflight)
    out += pairs_section(inspected, runs, meta, verdicts, verdict)
    out += soak_section(inspected, verdicts)
    hang_lines, hang_open = hang_section(inspected, meta, has_preflight)
    out += hang_lines
    open_verdicts = []
    if (meta.get('mode') or '').startswith('step4') and 'smoke' not in meta['mode']:
        open_verdicts = not_passed(verdicts, ('series-sparse', 'series-steady', *CONTROLS, 'memory-steady', 'soak'))
        disturbed_list += ['verdict of {}: {}'.format(*item.split(' ', 1)) for item in open_verdicts]
    elif (meta.get('mode') or '').startswith('hang') and 'smoke' not in meta['mode']:
        open_verdicts = hang_open
        disturbed_list += ['verdict of {}: {}'.format(*item.split(' ', 1)) for item in open_verdicts]
    cells, failed_rows, versions, disturbed_rows = frameworks(folder, runs, stat_samples, wsl)
    zero_exit = {r['name'] for r in runs if r['phase'] == 'frameworks' and r['exit'] == '0'}
    unexpected += sum(1 for item in failed_rows if item.split(':')[0] in zero_exit)
    if cells or failed_rows or any(r['phase'] == 'frameworks' for r in runs):
        out += ['## Frameworks (a lead, not the verdict of step 7)', '',
                'benchmarks/Outbox.Comparisons runs producer and consumer in one process and does not measure equal work, so '
                'these figures show where to look. Each build ran in its own processes, the two in turns with alternating order. '
                'All broker rows use classic queues, so their times cannot be set beside the end-to-end rows, which use quorum '
                'queues.', '']
        for build in sorted(versions):
            loaded = versions[build]
            out.append(f"- Build {build} loaded Wolverine {', '.join(sorted(loaded.get('Wolverine', {'none'})))} and Npgsql "
                       f"{', '.join(sorted(loaded.get('Npgsql', {'none'})))} (read from the assemblies).")
        npgsql = {build: loaded.get('Npgsql', set()) for build, loaded in versions.items()}
        if npgsql.get('w6') and npgsql.get('w7') and npgsql['w6'] != npgsql['w7']:
            out.append(f"- The builds loaded different Npgsql versions, so a w7 / w6 ratio measures Wolverine 7 together with "
                       f"Npgsql {', '.join(sorted(npgsql['w7']))} in place of {', '.join(sorted(npgsql['w6']))}, also in this "
                       "library's own rows.")
        for lane in ('producer', 'broker'):
            if not any(key[0] == lane for key in cells):
                continue
            drift = control_drift(cells, CONTROL_ROWS[lane], lane)
            if drift:
                out.append(f"- Control of the {lane} lane, this library's {CONTROL_ROWS[lane]} (w7 / w6 messages per second by "
                           f"cell): {', '.join(f'{x:.3f}' for x in drift)}. A Wolverine difference smaller than this drift says nothing.")
                continue
            substitute = SUBSTITUTE_ROWS.get(lane)
            drift = control_drift(cells, substitute, lane) if substitute else []
            out.append(f"- This library has no control in the {lane} lane: {CONTROL_ROWS[lane]} has no figures in both builds. "
                       + (f"{substitute}, which ran in both builds, stands in (w7 / w6: {', '.join(f'{x:.3f}' for x in drift)}); "
                          "it is not this library's code, so it is a weaker control." if drift else 'No row stands in for it.'))
        out += ['', 'Only processes with exit 0, the requested Wolverine loaded, every sample and an undisturbed host enter '
                'the table; the medians and ratios use only the rounds that both builds have (the column "both").', '',
                '| Lane | Row | Bytes | Batch | Rounds w6 / w7 / both | w6 msg/s | w7 msg/s | w7 / w6 | w7 / w6 by round | w6 mean ms | w7 mean ms |',
                '|---|---|---|---|---|---|---|---|---|---|---|']
        tilted = 0
        for key in sorted(cells):
            builds = cells[key]
            w6, w7 = build_median(builds, 'w6'), build_median(builds, 'w7')
            paired = paired_rounds(builds)
            by_round = [(r, builds['w7'][r][0] / builds['w6'][r][0]) for r in paired if builds['w6'][r][0]]
            w6_first = sum(r % 2 for r in paired)
            tilted += w6_first * 2 != len(paired)
            out.append(f"| {key[0]} | {key[1]} | {key[2]} | {key[3]} | {len(builds.get('w6', {}))} / {len(builds.get('w7', {}))} / "
                       f"{len(paired)} | "
                       f"{fmt(w6, 0)} | {fmt(w7, 0)} | {fmt(w7 / w6 if w6 and w7 else None, 3)} | "
                       f"{', '.join(f'r{r} {x:.2f}' for r, x in by_round) or 'none'} | {fmt(build_median(builds, 'w6', 1), 3)} | "
                       f"{fmt(build_median(builds, 'w7', 1), 3)} |")
        if tilted:
            out += ['', f'In {tilted} of {len(cells)} cells the paired rounds do not hold each build order equally often (w6 runs '
                    'first in odd rounds, w7 in even ones), so the order of the builds can tilt their ratios; the column '
                    '"w7 / w6 by round" names the rounds.']
        if not cells:
            out += ['', 'No process entered the table; each one is listed with its reasons under Failed or disturbed.']
        out += ['', 'CAP has a producer row only: the broker lane has no CAP row.', '']
        disturbed_list += failed_rows + disturbed_rows

    out += ['## Failed or disturbed', '']
    if unfinished:
        disturbed_list.insert(0, f"session: {what}" + (f", after: {meta['lastMessage']}" if meta.get('lastMessage') else ''))
    disturbed_list += [f'{name}: planned, did not take place' for name in missing]
    out += [f'- {item}' for item in disturbed_list] or ['- none']
    # Missing evidence must not read as a quiet host.
    uncovered = [r['name'] for r in runs if r['phase'] not in ('counters', 'facts') and r.get('started') and r.get('ended')
                 and not steal_covered(stat_samples, r['started'], r['ended'])]
    out += ['', '## What these figures may decide', '',
            '- Allocation and counts (drops, duplicates) are results on any host. Times and rates are leads unless the host is '
            'quiet Linux with steal below 1% for the whole run, as benchmark-rules.md says; keep preflight.txt and facts/ '
            'with any figure.',
            *(['- For the long-hang checks, correctness counts are results on any host; the 100 ms limit for the 10-minute hang '
               'requires a quiet Linux host.'] if has_hang else []),
            *(['- The steal counter of /proc/stat never moved on this host (WSL2), so steal is not measurable here.'] if steal_unmeasurable else []),
            *([f"- The 10 s intervals of the sampler (stat-samples.tsv) do not cover {', '.join(uncovered)}, so the steal of each "
               '10 s of these runs was not checked.'] if uncovered else []),
            '- The quiet check and the steal column see only this Linux machine. Load on a Windows host under WSL2 is not detected.',
            *([] if has_pairs else ['- No figure here measures "at most 30 ms extra": that needs the ten pairs of quiet-run.sh --step4.']),
            '- The pilot decides only whether a normal checkpoint breaks a 100 ms limit on this machine.',
            '- The capacity runs show whether 3,000 events per second with 5 per commit kept both limits here. They do not block a release (C9).',
            '- The framework rows are a lead for step 7, not its verdict.', '']
    (folder / 'summary.md').write_text('\n'.join(out), encoding='utf-8')
    return folder / 'summary.md', unexpected, open_verdicts


def main(argv):
    if len(argv) == 3 and argv[1] == 'summary':
        path, unexpected, open_verdicts = summary(argv[2])
        print(path)
        return 4 if open_verdicts else 3 if unexpected else 0
    if len(argv) == 4 and argv[1] == 'fsync-line':
        print(fsync_line(Path(argv[2]).read_text(encoding='utf-8', errors='replace'), argv[3]) or '')
        return 0
    if len(argv) == 3 and argv[1] == 'pilot':
        folder = Path(argv[2])
        run = next((r for r in read_runs(folder) if r['phase'] == 'pilot'), None)
        wsl = 'WSL2' in (read_json(folder / 'session.json') or {}).get('machine', '')
        found = inspect(folder, run, read_stat_samples(folder), wsl) if run else None
        print(undisturbed(pilot_verdict(found['report'], found['results'], checkpoints(
            (folder / 'pg.log').read_text(encoding='utf-8', errors='replace')))[0], found['reasons'])
              if found and found['report'] else 'failed')
        return 0
    if len(argv) == 3 and argv[1] == 'controls':
        print(', '.join(open_controls(argv[2])))
        return 0
    if len(argv) == 5 and argv[1] == 'replacements':
        print(' '.join(str(number) for number in replacements(argv[2], argv[3], int(argv[4]))))
        return 0
    print(__doc__, file=sys.stderr)
    return 2


if __name__ == '__main__':
    sys.exit(main(sys.argv))
