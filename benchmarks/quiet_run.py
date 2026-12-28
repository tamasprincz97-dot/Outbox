"""Reads what benchmarks/quiet-run.sh left in a results folder and writes summary.md.

    python3 benchmarks/quiet_run.py summary <results folder>
    python3 benchmarks/quiet_run.py fsync-line <pg_test_fsync output> <wal_sync_method>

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


def steal_text(before, after):
    """The steal share for the table. On WSL2 the counter has never moved since boot, so a 0 there means nothing."""
    try:
        if int(after.split()[8]) == 0:
            return 'not measurable here'
    except (ValueError, AttributeError, IndexError):
        return 'none'
    return f'{fmt(steal_percent(before, after), 2)}%'


def id_time_ms(message_id):
    """The Unix time in ms in the first 48 bits of a ULID or UUIDv7 written as a uuid."""
    return int(message_id.replace('-', '')[:12], 16)


def load_report(path):
    with open(path, encoding='utf-8') as stream:
        document = json.load(stream)
    return document['report'], document['results']


def judge_run(report, results, sparse):
    """The limits of one end-to-end run. Halves split the measurement window in two, the first leg by schedule and the
    second by producer commit, as the harness splits them. Returns the figures and the list of limits that failed."""
    window_ms = (report.get('measurementWindowSeconds') or 0) * 1000
    middle = window_ms / 2
    wait = [r['scheduledToProducerCommitMs'] for r in results if r.get('scheduledToProducerCommitMs') is not None]
    entry = [r['producerCommitToFirstHandlerMs'] for r in results]
    figures = dict(
        admitted=report.get('admittedMessages'), dropped=report.get('droppedBeforeCommit'),
        entryP99=percentile(entry, .99), waitP99=percentile(wait, .99),
        entryP99Halves=[percentile([r['producerCommitToFirstHandlerMs'] for r in results
                                    if (r['producerCommitAtMs'] < middle) == first], .99) for first in (True, False)],
        waitP99Halves=[percentile([r['scheduledToProducerCommitMs'] for r in results
                                   if r.get('scheduledAtMs') is not None and (r['scheduledAtMs'] < middle) == first], .99)
                       for first in (True, False)],
        screenReasons=list(report.get('sustainableScreenReasons') or []) + list(report.get('durableScreenReasons') or []))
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
        rows.append(dict(index=index, seconds=w_end - w_start, events=len(entry), entryP99=percentile(entry, .99),
                         waitP99=percentile(wait, .99),
                         dropped=None if timeline is None else sum(t.get('dropped') or 0 for t in timeline
                                                                   if low <= t['second'] * 1000 < high),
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
    if dropped and any(w['dropped'] is None for w in rows):
        return 'undecided', f'The pilot dropped {dropped} events and its report has no stall.timeline to place them in windows.', rows

    def bad(w):
        return ((w['entryP99'] is not None and w['entryP99'] >= LIMIT_MS) or (w['waitP99'] is not None and w['waitP99'] > LIMIT_MS)
                or (w['dropped'] or 0) > 0)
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
    text = 'A normal checkpoint ran inside the window and no window it touched broke a 100 ms limit or dropped an event.'
    if without:
        text += f' Windows without a checkpoint ({names(without)}) did; that is not the checkpoint\'s doing.'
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


def frameworks(folder, runs):
    """Per lane, row and cell: each build's per-process median by round, the processes or cells that failed, and the
    versions each build really loaded. A process whose loaded Wolverine is not the one it was built for is left out."""
    cells, failed, versions = {}, [], {}
    for run in (r for r in runs if r['phase'] == 'frameworks'):
        build, lane = run['build'], lane_of(run)
        out = folder / run['report']
        round_ = int(re.match(r'r(\d+)-', run['name'])[1]) if re.match(r'r(\d+)-', run['name']) else 0
        expected = [name for name in run.get('rows', '').split(',') if name]
        reason = failure_reason(folder, run) if run['exit'] != '0' else None
        samples = json.loads((out / 'samples.json').read_text(encoding='utf-8')) if (out / 'samples.json').is_file() else []
        if (out / 'environment.json').is_file():
            environment = json.loads((out / 'environment.json').read_text(encoding='utf-8'))
            loaded = environment.get('loadedFrameworks') or environment.get('packages') or {}
            for package in ('Wolverine', 'Npgsql'):
                if loaded.get(package):
                    versions.setdefault(build, {}).setdefault(package, set()).add(short_version(loaded[package]))
            if run.get('version') and short_version(loaded.get('Wolverine')) != run['version']:
                failed.append(f"{run['name']}: loaded Wolverine {short_version(loaded.get('Wolverine')) or 'none'}, not the "
                              f"requested {run['version']}; its figures are left out")
                continue
        elif run['exit'] == '0':
            failed.append(f"{run['name']}: no environment.json, so the loaded version is unknown; its figures are left out")
            continue
        payloads = [int(x) for x in (run.get('payloads') or '').split(',') if x]
        batches = [int(x) for x in (run.get('batches') or '').split(',') if x]
        wanted = int(run['samples']) if run.get('samples') else 1
        count = {}
        for sample in samples:
            count[(sample['Library'], sample['PayloadBytes'], sample['BatchSize'])] = count.get(
                (sample['Library'], sample['PayloadBytes'], sample['BatchSize']), 0) + 1
        for name in expected:
            if not any(key[0] == name for key in count):
                failed.append(f"{run['name']}: row {name} has no sample ({reason or 'not in samples.json'})")
                continue
            short = [f'{p} B x {b} has {count.get((name, p, b), 0)} of {wanted} samples'
                     for p in payloads for b in batches if count.get((name, p, b), 0) < wanted]
            if short:
                failed.append(f"{run['name']}: row {name}, " + ', '.join(short) + f" ({reason or 'not in samples.json'})")
        if reason and all(name in {key[0] for key in count} for name in expected):
            failed.append(f"{run['name']}: {reason}")
        per_cell = {}
        for sample in samples:
            per_cell.setdefault((lane, sample['Library'], sample['PayloadBytes'], sample['BatchSize']), []).append(sample)
        for key, group in per_cell.items():
            cells.setdefault(key, {}).setdefault(build, {})[round_] = (
                statistics.median(x['MessagesPerSecond'] for x in group), statistics.median(x['MeanMilliseconds'] for x in group))
    return cells, failed, versions


CONTROL_ROWS = {'producer': 'PrinczArray', 'broker': 'PrinczDispatcher-p16'}
# When this library's broker row cannot run in one build, the row that ran in both builds stands in, and the summary says so.
SUBSTITUTE_ROWS = {'broker': 'MassTransit'}


def build_median(builds, build, index=0):
    return median_or_none([x[index] for x in builds.get(build, {}).values()])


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
    meta = json.loads((folder / 'session.json').read_text(encoding='utf-8')) if (folder / 'session.json').is_file() else {}
    log_text = (folder / 'pg.log').read_text(encoding='utf-8', errors='replace') if (folder / 'pg.log').is_file() else ''
    all_checkpoints = checkpoints(log_text)
    out = [f"# Quiet run {meta.get('started', '')} ({meta.get('mode', 'unknown')} mode)", '']
    planned_path = folder / 'planned.txt'
    planned = planned_path.read_text(encoding='utf-8').split() if planned_path.is_file() else []
    done = {r['name'] for r in runs}
    missing = [name for name in planned if name not in done]
    unfinished = meta.get('interrupted') or meta.get('exitCode') not in (0, None)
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
    disturbed_list = []
    steal_unmeasurable = False
    out += ['## End-to-end runs', '',
            'A run is a lead, not a verdict: there is no direct arm without an outbox yet (step 4), so the promise of at most '
            '30 ms extra is not measured here. These rows say whether the two 100 ms limits and zero drops held in a run.', '',
            '| Run | Status | Commit to handler p99 (halves) | Wait before commit p99 (halves) | Dropped | Ids older than 10 s | Checkpoints | Steal | Limits |',
            '|---|---|---|---|---|---|---|---|---|']
    pilot = None
    for run in e2e:
        steal = steal_percent(run.get('stat_before'), run.get('stat_after'))
        report_path = folder / run['report'] if run.get('report') else None
        if run['exit'] != '0' or not report_path or not report_path.is_file():
            reason = failure_reason(folder, run)
            incomplete = Path(str(report_path) + '.incomplete.json') if report_path else None
            if incomplete and incomplete.is_file():
                reason += '; ' + str(json.loads(incomplete.read_text(encoding='utf-8'))['report'].get('incompleteReason'))
            out.append(f"| {run['name']} | failed: {reason} | | | | | | {steal_text(run.get('stat_before'), run.get('stat_after'))} | |")
            disturbed_list.append(f"{run['name']}: failed, {reason}")
            continue
        report, results = load_report(report_path)
        figures, failed = judge_run(report, results, sparse=run['phase'] == 'sparse')
        share = old_ids(report, results)
        start_s, end_s = run_span(report)
        inside = [c for c in all_checkpoints if overlaps(c, start_s, end_s)]
        disk = report.get('postgresDisk') or {}
        reasons = []
        if steal_text(run.get('stat_before'), run.get('stat_after')) == 'not measurable here':
            steal_unmeasurable = True
        elif steal is not None and steal >= STEAL_LIMIT_PERCENT:
            reasons.append(f'steal {steal:.2f}%')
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
                   f"{steal_text(run.get('stat_before'), run.get('stat_after'))} | "
                   f"{'held' if not failed else 'missed: ' + '; '.join(failed)}"
                   f"{' (screens: ' + '; '.join(figures['screenReasons']) + ')' if figures['screenReasons'] else ''} |")
        if run['phase'] == 'pilot':
            pilot = (run, report, results, reasons)
    out += ['', 'The halves count for the steady and the capacity cells, and not for the sparse cell (Q22). Checkpoints are '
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

    cells, failed_rows, versions = frameworks(folder, runs)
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
        out += ['', '| Lane | Row | Bytes | Batch | Rounds w6 / w7 | w6 msg/s | w7 msg/s | w7 / w6 | w7 / w6 by round | w6 mean ms | w7 mean ms |',
                '|---|---|---|---|---|---|---|---|---|---|---|']
        for key in sorted(cells):
            builds = cells[key]
            w6, w7 = build_median(builds, 'w6'), build_median(builds, 'w7')
            by_round = [builds['w7'][r] [0] / builds['w6'][r][0] for r in sorted(set(builds.get('w6', {})) & set(builds.get('w7', {})))
                        if builds['w6'][r][0]]
            out.append(f"| {key[0]} | {key[1]} | {key[2]} | {key[3]} | {len(builds.get('w6', {}))} / {len(builds.get('w7', {}))} | "
                       f"{fmt(w6, 0)} | {fmt(w7, 0)} | {fmt(w7 / w6 if w6 and w7 else None, 3)} | "
                       f"{', '.join(f'{x:.2f}' for x in by_round) or 'none'} | {fmt(build_median(builds, 'w6', 1), 3)} | "
                       f"{fmt(build_median(builds, 'w7', 1), 3)} |")
        out += ['', 'CAP has a producer row only: the broker lane has no CAP row.', '']
        disturbed_list += failed_rows

    out += ['## Failed or disturbed', '']
    if unfinished:
        disturbed_list.insert(0, f"session: {what}" + (f", after: {meta['lastMessage']}" if meta.get('lastMessage') else ''))
    disturbed_list += [f'{name}: planned, did not take place' for name in missing]
    out += [f'- {item}' for item in disturbed_list] or ['- none']
    out += ['', '## What these figures may decide', '',
            '- Allocation and counts (drops, duplicates) are results on any host. Times and rates are leads unless the host is '
            'quiet Linux with steal below 1% for the whole run, as benchmark-rules.md says; keep preflight.txt and facts/ '
            'with any figure.',
            *(['- The steal counter of /proc/stat never moved on this host (WSL2), so steal is not measurable here.'] if steal_unmeasurable else []),
            '- The quiet check and the steal column see only this Linux machine. Load on a Windows host under WSL2 is not detected.',
            '- No figure here measures "at most 30 ms extra": that needs the direct arm and the ten pairs of step 4.',
            '- The pilot decides only whether a normal checkpoint breaks a 100 ms limit on this machine.',
            '- The capacity runs show whether 3,000 events per second with 5 per commit kept both limits here. They do not block a release (C9).',
            '- The framework rows are a lead for step 7, not its verdict.', '']
    (folder / 'summary.md').write_text('\n'.join(out), encoding='utf-8')
    return folder / 'summary.md'


def main(argv):
    if len(argv) == 3 and argv[1] == 'summary':
        print(summary(argv[2]))
        return 0
    if len(argv) == 4 and argv[1] == 'fsync-line':
        print(fsync_line(Path(argv[2]).read_text(encoding='utf-8', errors='replace'), argv[3]) or '')
        return 0
    print(__doc__, file=sys.stderr)
    return 2


if __name__ == '__main__':
    sys.exit(main(sys.argv))
