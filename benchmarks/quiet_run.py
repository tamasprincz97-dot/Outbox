"""Reads what benchmarks/quiet-run.sh left in a results folder and writes summary.md.

    python3 benchmarks/quiet_run.py summary <results folder>
    python3 benchmarks/quiet_run.py fsync-line <pg_test_fsync output> <wal_sync_method>

summary exits with 3 when it was written but a run that ended with exit 0 left a missing or damaged file.

Every judgement of the session is in this file, so test_quiet_run.py can show that each one turns red. The rules are the
ones of Q21 and Q22 (docs/design/2026-12-26-adoption-questions-q5-q30.md): commit to handler p99 below 100 ms, wait before
the commit p99 at most 100 ms, no dropped event; both limits also for each half of a run except in the sparse cell.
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
HALVES_REQUIRED = ('steady', 'capacity', 'pilot')


def judge_run(report, results, phase):
    """The limits of one end-to-end run. Halves split the measurement window in two half-open intervals, the first leg by
    schedule and the second by producer commit, as the harness's CountWindow does; a commit after the window belongs to
    no half but stays in the whole-run figures. Returns the figures and the list of limits that failed."""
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
        screenReasons=list(report.get('sustainableScreenReasons') or []) + list(report.get('durableScreenReasons') or []))
    sparse = phase == 'sparse'
    failed = []
    # Q22: delay and backlog must not grow, in every cell. The harness names a growing backlog in sustainableScreenReasons.
    growth = [r for r in report.get('sustainableScreenReasons') or [] if r.startswith('backlogSlope')]
    if growth:
        failed.append('backlog grows: ' + '; '.join(growth))
    if figures['dropped']:
        failed.append(f"{figures['dropped']} dropped")
    if figures['entryP99'] is None or figures['entryP99'] >= LIMIT_MS:
        failed.append(f"commit to handler p99 {fmt(figures['entryP99'])} ms")
    if figures['waitP99'] is None or figures['waitP99'] > LIMIT_MS:
        failed.append(f"wait before commit p99 {fmt(figures['waitP99'])} ms")
    if phase in HALVES_REQUIRED:
        for name, entry_p99, wait_p99 in zip(('first', 'second'), figures['entryP99Halves'], figures['waitP99Halves']):
            if entry_p99 is None or wait_p99 is None:
                failed.append(f'the {name} half has no commit or no scheduled event, so its limits are not shown')
    if not sparse:
        for name, value in zip(('first', 'second'), figures['entryP99Halves']):
            if value is not None and value >= LIMIT_MS:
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
        text += f' Windows without a checkpoint ({names(without)}) did; the pilot does not show why.'
    return 'holds', text, rows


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


# This library's broker row cannot run in the Wolverine 7 build until the Npgsql 11 repair; it is listed, not counted.
KNOWN_FAILURES = {('w7', 'broker-control')}


def known(folder, run):
    """Only a process of that row that ran and died of it: exit 134 and MissingMethodException in its log. A failed reset or
    build, a time-out or another exception is not the known failure. quiet-run.sh known_failure asks the same."""
    if (run['build'], run['lane']) not in KNOWN_FAILURES or run['exit'] != '134' or not run.get('log'):
        return False
    log = folder / run['log']
    return log.is_file() and 'MissingMethodException' in log.read_text(encoding='utf-8', errors='replace')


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
            failed.append(f"{name}: {'; '.join(problems)}; its figures are left out"
                          + (' (known failure until the Npgsql 11 repair)' if known(folder, run) else ''))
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
# When this library's broker row cannot run in one build, the row that ran in both builds stands in, and the summary says so.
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
    # Exit 6 means that the session ran to its end and some runs failed; they are listed below.
    unfinished = meta.get('interrupted') or meta.get('exitCode') not in (0, 6, None)
    if unfinished:
        what = 'it was interrupted' if meta.get('interrupted') else f"it ended with exit {meta.get('exitCode')}"
        out += [f"This session did not finish: {what}" + (f", after: {meta['lastMessage']}" if meta.get('lastMessage') else '')
                + f". {len(missing)} of {len(planned)} planned runs did not take place.", '']
    machine = meta.get('machine', 'unknown machine')
    out += [f"Machine: {machine}. Commit {meta.get('commit', '?')}{' with uncommitted changes' if meta.get('dirty') else ''}.",
            'Every figure below was taken on this machine and names it through this line. The three RabbitMQ nodes ran on this '
            'machine and shared its disk, with no real network between them.', '']
    if meta.get('mode') == 'smoke':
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
    for r in runs:
        if r['phase'] == 'counters':
            out += [f"Counter check (--check-counters and --check-event-ids): {'passed' if r['exit'] == '0' else 'FAILED, ' + failure_reason(folder, r)}.", '']
            if r['exit'] != '0':
                disturbed_list.append(f"counters: failed, {failure_reason(folder, r)}")
        elif r['phase'] == 'facts' and r['exit'] != '0':
            disturbed_list.append(f"{r['name']}: failed, {failure_reason(folder, r)}")
    steal_unmeasurable = False
    out += ['## End-to-end runs', '',
            'A run is a lead, not a verdict: there is no direct arm without an outbox yet (step 4), so the promise of at most '
            '30 ms extra is not measured here. These rows say whether the two 100 ms limits and zero drops held in a run.', '',
            'Every run used --separate-connection 1: the consumers have a connection of their own, as in a real application, '
            'because the broker blocks a whole connection. Figures from before 2026-12-28 used one shared connection, so they '
            'are not comparable. The sparse-poll1 runs poll every 1 s (Q21), all other runs every 5 s.', '',
            '| Run | Status | Commit to handler p99 (halves) | Wait before commit p99 (halves) | Dropped | Ids older than 10 s | Checkpoints | Steal | Limits |',
            '|---|---|---|---|---|---|---|---|---|']
    pilot = None
    for run in e2e:
        steal_cell = steal_text(run.get('stat_before'), run.get('stat_after'), wsl)
        steal_unmeasurable = steal_unmeasurable or steal_cell == 'not measurable here'
        report_path = folder / run['report'] if run.get('report') else None
        loaded = load_report(report_path) if run['exit'] == '0' and report_path else None
        try:
            if loaded:
                report, results = loaded
                figures, failed = judge_run(report, results, phase=run['phase'])
                share = old_ids(report, results)
                start_s, end_s = run_span(report)
        except (TypeError, KeyError, ValueError, AttributeError):
            loaded = None
        if not loaded:
            reason = failure_reason(folder, run)
            if run['exit'] == '0':
                reason += ', but its report is ' + ('damaged' if report_path and report_path.is_file() else 'missing')
                unexpected += 1
            incomplete = Path(str(report_path) + '.incomplete.json') if report_path else None
            if incomplete and incomplete.is_file():
                document = read_json(incomplete)
                try:
                    reason += '; ' + str(document['report'].get('incompleteReason'))
                except (TypeError, KeyError, AttributeError):
                    reason += '; its .incomplete.json is damaged'
            out.append(f"| {run['name']} | failed: {reason} | | | | | | {steal_cell} | |")
            disturbed_list.append(f"{run['name']}: failed, {reason}")
            continue
        inside = [c for c in all_checkpoints if overlaps(c, start_s, end_s)]
        disk = report.get('postgresDisk') or {}
        reasons = host_reasons(run, stat_samples, wsl)
        if disk.get('otherClients'):
            reasons.append(f"{disk['otherClients']} other client(s)")
        if disk.get('otherDatabaseWrites'):
            reasons.append(f"{disk['otherDatabaseWrites']} row writes in other databases")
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
        if run['phase'] == 'pilot':
            pilot = (run, report, results, reasons)
    out += ['', 'The halves count for the steady, the capacity and the pilot cells, and not for the sparse cell (Q22); a half '
            'is a half-open interval of the window, as in the harness, and a commit after the window belongs to no half. An '
            'empty half fails those cells. Checkpoints are '
            'counted apart and do not void a run. A growing backlog (the harness\'s backlogSlope screens) fails every cell; a growing delay in the sparse cell shows in its halves but is not judged by a rule. The screens of the harness are quoted in the Limits column. Forced checkpoints are the script\'s own CHECKPOINT before each run. The '
            'column of old ids shows the share of events whose id was more than 10 s old at their commit; a run with '
            '`upfront` ids is the control of the old behaviour and is expected to show a large share in a long run.', '']

    out += ['## Checkpoint pilot (Q22)', '']
    if pilot is None:
        out += ['The pilot has no report, so nothing is known about checkpoints.', '']
    else:
        run, report, results, reasons = pilot
        verdict, text, rows = pilot_verdict(report, results, all_checkpoints)
        if reasons:
            text += f" The pilot was disturbed ({', '.join(reasons)}), so this verdict is a lead only."
        out += [f'Verdict: **{verdict}**. {text}', '',
                '| Window (60 s) | Events | Dropped | Commit to handler p99 | Wait before commit p99 | Normal checkpoint in it |', '|---|---|---|---|---|---|']
        out += [f"| {w['index']} ({w['seconds']:.0f} s) | {w['events']} | {'none' if w['dropped'] is None else w['dropped']} | {fmt(w['entryP99'])} | {fmt(w['waitP99'])} | {'yes' if w['checkpoint'] else 'no'} |" for w in rows]
        start_s, end_s = run_span(report)
        out += ['', 'Checkpoints that touched the pilot:', '']
        out += [f"- {c['start']:%H:%M:%S} to {'running' if not c['end'] else format(c['end'], '%H:%M:%S')} ({c['reason']}): {c['detail']}"
                for c in all_checkpoints if overlaps(c, start_s, end_s)] or ['- none']
        out += ['']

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
                 and not intervals(stat_samples, r['started'], r['ended'])]
    out += ['', '## What these figures may decide', '',
            '- Allocation and counts (drops, duplicates) are results on any host. Times and rates are leads unless the host is '
            'quiet Linux with steal below 1% for the whole run, as benchmark-rules.md says; keep preflight.txt and facts/ '
            'with any figure.',
            *(['- The steal counter of /proc/stat never moved on this host (WSL2), so steal is not measurable here.'] if steal_unmeasurable else []),
            *([f"- No 10 s interval of the sampler (stat-samples.tsv) covers {', '.join(uncovered)}, so the steal of each "
               '10 s of these runs was not checked.'] if uncovered else []),
            '- The quiet check and the steal column see only this Linux machine. Load on a Windows host under WSL2 is not detected.',
            '- No figure here measures "at most 30 ms extra": that needs the direct arm and the ten pairs of step 4.',
            '- The pilot decides only whether a normal checkpoint breaks a 100 ms limit on this machine.',
            '- The capacity runs show whether 3,000 events per second with 5 per commit kept both limits here. They do not block a release (C9).',
            '- The framework rows are a lead for step 7, not its verdict.', '']
    (folder / 'summary.md').write_text('\n'.join(out), encoding='utf-8')
    return folder / 'summary.md', unexpected


def main(argv):
    if len(argv) == 3 and argv[1] == 'summary':
        path, unexpected = summary(argv[2])
        print(path)
        return 3 if unexpected else 0
    if len(argv) == 4 and argv[1] == 'fsync-line':
        print(fsync_line(Path(argv[2]).read_text(encoding='utf-8', errors='replace'), argv[3]) or '')
        return 0
    print(__doc__, file=sys.stderr)
    return 2


if __name__ == '__main__':
    sys.exit(main(sys.argv))
