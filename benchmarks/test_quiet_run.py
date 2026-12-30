"""python3 -m unittest benchmarks/test_quiet_run.py, or from benchmarks/: python3 -m unittest test_quiet_run"""
import csv
import contextlib
import io
import json
import os
import re
import shutil
import signal
import subprocess
import sys
import tempfile
import time
import unittest
from unittest import mock
from datetime import datetime, timedelta, timezone
from pathlib import Path

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE))
import quiet_run as q  # noqa: E402

START = datetime(2026, 12, 28, 12, 0, 0, tzinfo=timezone.utc)
FSYNC = """
Compare file sync methods using one 8kB write:
(in "wal_sync_method" preference order, except fdatasync is Linux's default)
        open_datasync                      1488.890 ops/sec     672 usecs/op
        fdatasync                          1467.726 ops/sec     681 usecs/op
        fsync                              1158.385 ops/sec     863 usecs/op

Compare file sync methods using two 8kB writes:
        fdatasync                          1447.792 ops/sec     691 usecs/op
"""
# The header quiet-run.sh writes, read from the script so that the tests cannot drift from it.
HEADER = re.search(r"printf '(phase\\t[^']*)\\n' > \"\$runs\"", (HERE / 'quiet-run.sh').read_text())[1].replace('\\t', '\t')


def row(**values):
    """One line of runs.tsv in the real column order; missing columns are empty."""
    return '\t'.join(str(values.get(name, '')) for name in HEADER.split('\t'))


def runs_of(lines):
    return list(csv.DictReader([HEADER] + lines, delimiter='\t'))


def log_time(at):
    return at.strftime('%Y-%m-%d %H:%M:%S.%f')[:-3] + ' UTC'


def server_log(*checkpoints):
    lines = ['2026-12-28 11:59:00.000 UTC [1] LOG:  database system is ready to accept connections']
    for start, end, reason in checkpoints:
        lines.append(f'{log_time(start)} [27] LOG:  checkpoint starting: {reason}')
        if end:
            lines.append(f'{log_time(end)} [27] LOG:  checkpoint complete: wrote 9 buffers (0.0%); write=1.0 s, sync=0.1 s, total=1.1 s')
    return '\n'.join(lines)


def make_id(ms):
    raw = f'{ms:012x}' + '0' * 20
    return f'{raw[:8]}-{raw[8:12]}-{raw[12:16]}-{raw[16:20]}-{raw[20:]}'


def run(seconds=120, rate=10, entry=5.0, wait=2.0, slow=None, dropped=0, id_age_ms=0, drops_at=None, timeline=True):
    """A report and results: one event every 1000 / rate ms. slow = (from_ms, to_ms, entry, wait) overrides a span."""
    results = []
    step = 1000 / rate
    for i in range(int(seconds * rate)):
        at = i * step
        e, w = entry, wait
        if slow and slow[0] <= at < slow[1]:
            e, w = slow[2], slow[3]
        commit = at + w
        results.append(dict(messageId=make_id(int(START.timestamp() * 1000 + commit) - id_age_ms), scheduledAtMs=at,
                            producerCommitAtMs=commit, scheduledToProducerCommitMs=w, producerCommitToFirstHandlerMs=e))
    report = dict(startedAtUtc=START.isoformat(), measurementWindowSeconds=seconds, admittedMessages=len(results),
                  droppedBeforeCommit=dropped, eventIds='admitted')
    if timeline:
        # drops_at = {second: dropped}; the harness's stall.timeline has one line per second up to the last handler entry.
        last = max([seconds - 1] + list(drops_at or {}))
        report['stall'] = dict(timeline=[dict(second=i, offered=rate if i < seconds else 0, dropped=(drops_at or {}).get(i, 0))
                                         for i in range(last + 1)])
    return report, results


def stat(user, idle, steal):
    return f'cpu  {user} 0 0 {idle} 0 0 0 {steal} 0 0'


class Basics(unittest.TestCase):
    def test_percentile_is_nearest_rank(self):
        self.assertEqual(q.percentile(list(range(1, 101)), .99), 99)
        self.assertEqual(q.percentile([5], .99), 5)
        self.assertIsNone(q.percentile([], .99))

    def test_fsync_line_of_the_active_method_in_the_one_write_section(self):
        self.assertIn('1467.726', q.fsync_line(FSYNC, 'fdatasync'))
        self.assertIn('1488.890', q.fsync_line(FSYNC, 'open_datasync'))
        self.assertIsNone(q.fsync_line(FSYNC, 'open_sync'))

    def test_steal(self):
        before = 'cpu  100 0 100 700 0 0 0 100 0 0'
        self.assertAlmostEqual(q.steal_percent(before, 'cpu  200 0 200 1490 0 0 0 110 0 0'), 1.0)
        self.assertIsNone(q.steal_percent(before, before))
        self.assertIsNone(q.steal_percent(None, before))

    def test_steal_text_is_unmeasurable_only_on_wsl_when_the_counter_never_moved(self):
        zero = stat(100, 700, 0)
        self.assertEqual(q.steal_text(zero, stat(200, 1500, 0), wsl=True), 'not measurable here')
        self.assertEqual(q.steal_text(zero, stat(200, 1500, 0), wsl=False), '0.00%')
        self.assertEqual(q.steal_text(zero, stat(200, 1490, 10), wsl=True), '1.11%')

    def test_time_with_seven_digits(self):
        self.assertEqual(q.parse_time('2026-12-28T12:00:00.1234567+00:00'), START + timedelta(microseconds=123456))

    def test_checkpoints_pair_start_and_end(self):
        found = q.checkpoints(server_log((START, START + timedelta(seconds=270), 'time'),
                                         (START + timedelta(seconds=300), None, 'immediate force wait')))
        self.assertEqual(len(found), 2)
        self.assertTrue(q.normal(found[0]))
        self.assertFalse(q.normal(found[1]))
        self.assertIsNone(found[1]['end'])


class Limits(unittest.TestCase):
    def test_a_quiet_run_holds(self):
        _, failed = q.judge_run(*run(), phase='steady')
        self.assertEqual(failed, [])

    def test_commit_to_handler_of_exactly_100_fails_and_wait_of_exactly_100_holds(self):
        _, failed = q.judge_run(*run(entry=100.0), phase='steady')
        self.assertTrue(any('commit to handler' in f for f in failed))
        _, failed = q.judge_run(*run(wait=100.0), phase='steady')
        self.assertEqual(failed, [])
        _, failed = q.judge_run(*run(wait=100.5), phase='steady')
        self.assertTrue(any('wait before commit' in f for f in failed))

    def test_a_slow_half_fails_steady_but_not_sparse(self):
        # 1.5 s slow in the second half: 0.75% of the run, so the p99 of the whole run holds and the half fails.
        report, results = run(seconds=200, slow=(150_000, 151_500, 300.0, 2.0))
        figures, failed = q.judge_run(report, results, phase='steady')
        self.assertLess(figures['entryP99'], 100)
        self.assertTrue(any('second half' in f for f in failed))
        _, failed = q.judge_run(report, results, phase='sparse')
        self.assertEqual(failed, [])

    def test_a_commit_after_the_window_belongs_to_no_half(self):
        # The review's counterexample: 5,000 commits in the first half, 4,999 in the second with 50 at 100 ms, and one fast
        # commit after the window. The second half's p99 is 100 ms; with the late commit counted it would read 1 ms.
        results = [dict(producerCommitAtMs=i * 10, producerCommitToFirstHandlerMs=1.0) for i in range(5000)]
        results += [dict(producerCommitAtMs=50_000 + i * 10, producerCommitToFirstHandlerMs=100.0 if i < 50 else 1.0)
                    for i in range(4999)]
        results.append(dict(producerCommitAtMs=100_001, producerCommitToFirstHandlerMs=1.0))
        for r in results:
            r.update(scheduledAtMs=r['producerCommitAtMs'] - 1 if r['producerCommitAtMs'] < 100_000 else 99_999,
                     scheduledToProducerCommitMs=1.0)
        report = dict(measurementWindowSeconds=100, droppedBeforeCommit=0)
        figures, failed = q.judge_run(report, results, phase='steady')
        self.assertEqual(figures['entryP99Halves'], [1.0, 100.0])
        self.assertIn('commit to handler p99 100.0 ms in the second half', failed)
        self.assertLess(figures['entryP99'], 100)

    def test_an_empty_half_fails_steady_capacity_and_pilot_but_not_sparse(self):
        report, results = run(seconds=100)
        results = [r for r in results if r['producerCommitAtMs'] < 50_000]
        for phase in ('steady', 'capacity', 'pilot'):
            _, failed = q.judge_run(report, results, phase=phase)
            self.assertTrue(any('second half has no' in f for f in failed), phase)
        _, failed = q.judge_run(report, results, phase='sparse')
        self.assertEqual(failed, [])

    def test_dropped_events_fail(self):
        _, failed = q.judge_run(*run(dropped=3), phase='steady')
        self.assertIn('3 dropped', failed)

    def test_a_growing_backlog_fails_also_the_sparse_cell(self):
        report, results = run()
        report['sustainableScreenReasons'] = ['backlogSlopeSecondHalf: 0.5 > 0.1 msg/s']
        figures, failed = q.judge_run(report, results, phase='sparse')
        self.assertTrue(any('backlog grows' in f for f in failed))
        self.assertIn('backlogSlopeSecondHalf: 0.5 > 0.1 msg/s', figures['screenReasons'])

    def test_old_ids_are_found(self):
        self.assertEqual(q.old_ids(*run()), 0)
        self.assertEqual(q.old_ids(*run(id_age_ms=20_000)), 1)


CHECKPOINT_300_570 = server_log((START + timedelta(seconds=300), START + timedelta(seconds=570), 'time'))


class Verdicts(unittest.TestCase):
    """The gate of step 4 (Q22, Q23), with made-up pairs: it must be able to turn red."""

    def test_the_series_passes_at_0_and_25_ms_and_fails_at_35(self):
        for mean, verdict in ((0, 'pass'), (25, 'pass'), (35, 'fail')):
            pairs = [mean + (1 if i % 2 else -1) for i in range(10)]
            self.assertEqual(q.series_verdict(pairs, [])[0], verdict, mean)

    def test_the_bound_decides_and_not_the_mean(self):
        # Mean 25 ms and standard deviation 10.54: the bound is 25 + 1.833 * 10.54 / sqrt(10) = 31.1.
        pairs = [15, 35] * 5
        verdict, text = q.series_verdict(pairs, [])
        self.assertEqual(verdict, 'fail')
        self.assertIn('31.1', text)
        self.assertIn('20 ms: not met', text)

    def test_one_run_over_100_ms_fails_the_series(self):
        verdict, text = q.series_verdict([5.0] * 10, ['series-steady-p03-full: commit to handler p99 101.0 ms'])
        self.assertEqual(verdict, 'fail')
        self.assertIn('p03', text)

    def test_another_number_of_pairs_decides_nothing(self):
        self.assertEqual(q.series_verdict([5.0] * 9, [])[0], 'undecided')
        self.assertEqual(q.series_verdict([], [])[0], 'undecided')
        # A run over a limit is enough, however many pairs are left.
        self.assertEqual(q.series_verdict([5.0] * 9, ['x'])[0], 'fail')

    def test_the_same_build_must_stay_within_5_ms_and_shows_both_orders(self):
        a_first, b_first = [1.0, 1.2, 0.8, 1.0], [-1.0, -1.2, -0.8, -1.0]
        verdict, text = q.same_build_verdict(a_first, b_first)
        self.assertEqual(verdict, 'pass')
        self.assertIn('1.0 ms with a first and -1.0 ms with b first', text)
        # The mean is 0 and the spread is large: a harness that cannot see 30 ms must not pass.
        self.assertEqual(q.same_build_verdict([10.0] * 4, [-10.0] * 4)[0], 'fail')
        self.assertEqual(q.same_build_verdict([6.0] * 4, [6.0] * 4)[0], 'fail')
        self.assertEqual(q.same_build_verdict([0.0] * 5, [0.0] * 3)[0], 'undecided')

    def test_the_planted_delay_must_be_found(self):
        for value, verdict in ((35.0, 'pass'), (25.0, 'pass'), (45.0, 'pass'), (24.9, 'fail'), (45.1, 'fail'), (None, 'undecided')):
            self.assertEqual(q.planted_verdict(value)[0], verdict, value)

    def test_allocation_is_judged_by_the_mean_of_its_pairs(self):
        self.assertEqual(q.allocation_verdict([9_000, 11_000] * 5)[0], 'pass')
        self.assertEqual(q.allocation_verdict([9_000, 11_002] * 5)[0], 'fail')
        self.assertEqual(q.allocation_verdict([9_000] * 9)[0], 'undecided')


class Pairs(unittest.TestCase):
    """The pairs in a results folder: which count, which are void, and that every one is published."""

    def setUp(self):
        self.directory = tempfile.TemporaryDirectory()
        self.folder = Path(self.directory.name)
        (self.folder / 'e2e').mkdir()
        self.lines = []

    def tearDown(self):
        self.directory.cleanup()

    def arm(self, name, mean, phase='sparse', exit_code=0, log='', entry=5.0, bytes_=0, **extra):
        report, results = run(seconds=10, entry=entry)
        report.update(scheduledToBusinessCommitMs=dict(mean=mean), businessCommitted=100, gcDynamicAdaptationMode='0',
                      allocationCounterPlausible=True, cpu=dict(allocatedBytes=100 * bytes_),
                      postgresDisk=dict(otherClients=0, otherDatabaseWrites=0),
                      path='direct' if name.endswith('-direct') else 'outbox')
        report.update(extra.pop('report', {}))
        if exit_code == 0:
            (self.folder / 'e2e' / f'{name}.json').write_text(json.dumps(dict(report=report, results=results)))
        (self.folder / 'e2e' / f'{name}.log').write_text(log)
        self.lines = [line for line in self.lines if line.split('\t')[1] != name]  # a second call replaces the run
        extra = dict(dict(started=f'{START:%FT%TZ}', ended=f'{START + timedelta(seconds=10):%FT%TZ}'), **extra)
        self.lines.append(row(phase=phase, name=name, exit=exit_code, report=f'e2e/{name}.json', log=f'e2e/{name}.log', **extra))

    def series(self, cell='sparse', extra=5.0, count=10):
        for i in range(1, count + 1):
            for arm in ('direct', 'full') if i % 2 else ('full', 'direct'):
                self.arm(f'series-{cell}-p{i:02}-{arm}', 10.0 + (extra if arm == 'full' else 0), phase=cell)

    def same(self, **last):
        for i in range(1, 9):
            for arm in 'ab' if i % 2 else 'ba':
                self.arm(f'same-sparse-p{i:02}-{arm}', 10.0, **(last if (i, arm) == (8, 'b') else {}))

    def summary(self, preflight=True, samples=range(-10, 40, 10), **meta):
        (self.folder / 'stat-samples.tsv').write_text(''.join(
            f'{START + timedelta(seconds=at):%FT%TZ}\t{stat(at + 10, 10 * at + 100, 0)}\n' for at in samples))
        if preflight:
            (self.folder / 'preflight.txt').write_text('facts')
        write_summary_folder(self.folder, self.lines, dict(dict(mode='step4', machine='test box', exitCode=0), **meta))
        return q.summary(self.folder)[0].read_text()

    def test_ten_pairs_pass_and_every_pair_is_published(self):
        self.series()
        text = self.summary()
        self.assertIn('Verdict of series-sparse: **pass**', text)
        self.assertEqual(text.count('| series-sparse | '), 10)
        self.assertIn('not crash-safe', text)
        self.assertNotIn('there is no direct arm', text)

    def test_a_planted_delay_in_the_full_arm_turns_the_series_red(self):
        self.series(extra=35.0)
        self.assertIn('Verdict of series-sparse: **fail**', self.summary())

    def test_foreign_activity_voids_a_pair_and_a_checkpoint_does_not(self):
        self.series()
        self.arm('series-sparse-p10-full', 15.0, report=dict(postgresDisk=dict(otherClients=2, checkpointsInWindow=3)))
        self.arm('series-sparse-p09-full', 15.0, report=dict(postgresDisk=dict(otherClients=0, checkpointsInWindow=3)))
        text = self.summary()
        self.assertIn('void: 2 other client(s)', text)
        self.assertEqual(text.count('| void: '), 1)
        self.assertIn('Verdict of series-sparse: **undecided**', text)
        self.assertEqual(text.count('| series-sparse | '), 10)

    def test_a_harness_error_voids_and_a_lost_effect_fails(self):
        self.series(count=9)
        self.arm('series-sparse-p10-direct', 10.0)
        self.arm('series-sparse-p10-full', 15.0, exit_code=1, log='Unhandled exception. BrokerUnreachableException: none')
        self.assertIn('Verdict of series-sparse: **undecided**', self.summary())
        # The harness writes one marker for every check of an effect, whatever the text of the check is.
        (self.folder / 'e2e' / 'series-sparse-p10-full.log').write_text(
            'EFFECT FAILURE: a text that nobody listed\nUnhandled exception. Outbox.EndToEnd.EffectException: a text that nobody listed')
        self.assertIn('Verdict of series-sparse: **fail**', self.summary())
        self.assertEqual(q.replacements(self.folder, 'series-sparse', 10), [])
        # The direct path is not crash-safe and promises nothing, so its lost effect is only a void pair.
        self.arm('series-sparse-p10-full', 15.0)
        self.arm('series-sparse-p10-direct', 10.0, exit_code=1, log='EFFECT FAILURE: lost')
        self.assertIn('Verdict of series-sparse: **undecided**', self.summary())

    def test_a_direct_arm_that_queues_or_falls_behind_fails_the_series(self):
        # Direct mean 400 ms and full mean 90 ms would hide the cost of the outbox.
        slow = run(seconds=10, wait=520.0)
        for name, change in (('wait before commit p99 520.0 ms', None),
                             ('backlog grows', dict(sustainableScreenReasons=['backlogSlopeFirstHalf: 40 > 5 msg/s']))):
            with self.subTest(name=name):
                self.series()
                self.arm('series-sparse-p10-direct', 400.0, report=change or {})
                if change is None:
                    path = self.folder / 'e2e' / 'series-sparse-p10-direct.json'
                    path.write_text(json.dumps(dict(json.loads(path.read_text()), results=slow[1])))
                text = self.summary()
                self.assertIn('Verdict of series-sparse: **fail**', text)
                self.assertIn(f'series-sparse-p10-direct: {name}', text)

    def test_a_report_of_the_wrong_path_voids_its_pair(self):
        self.series()
        self.arm('series-sparse-p10-direct', 10.0, report=dict(path='outbox'))
        text = self.summary()
        self.assertIn('void: the report says path outbox (direct)', text)
        self.assertIn('Verdict of series-sparse: **undecided**', text)

    def test_a_series_without_steal_or_database_evidence_does_not_support_the_promise(self):
        self.series()
        for samples in ((), (-10, 0), (-10, 0, 3600)):  # none, one that ended early, one that stood still
            text = self.summary(samples=samples)
            self.assertIn('Verdict of series-sparse: **does not count**', text)
            self.assertIn('not covered: series-sparse-p01-direct (steal)', text)
        self.arm('series-sparse-p03-full', 15.0, report=dict(postgresDisk=None))
        text = self.summary()
        self.assertIn('Verdict of series-sparse: **does not count**', text)
        self.assertIn('not covered: series-sparse-p03-full (foreign database activity)', text)
        self.arm('series-sparse-p03-full', 15.0, report=dict(droppedBeforeCommit=1))
        self.assertIn('Verdict of series-sparse: **fail**', self.summary(samples=()))

    def test_same_build_fails_when_a_run_broke_a_limit(self):
        self.same(report=dict(droppedBeforeCommit=20_000))
        text = self.summary()
        self.assertIn('Verdict of same-sparse: **fail**', text)
        self.assertIn('same-sparse-p08-b: 20000 dropped', text)
        self.same(entry=150.0)
        self.assertIn('Verdict of same-sparse: **fail**', self.summary())

    def test_only_a_full_session_reports_verdicts_that_did_not_pass(self):
        self.series()
        self.summary(mode='step4 full')
        _, unexpected, open_ = q.summary(self.folder)
        self.assertEqual(unexpected, 0)
        self.assertIn('same-sparse missing', open_)
        self.assertIn('soak missing', open_)
        self.assertNotIn('series-sparse', ' '.join(open_))
        self.assertEqual(q.main(['quiet_run.py', 'summary', str(self.folder)]), 4)
        self.assertIn('- verdict of same-sparse: missing', (self.folder / 'summary.md').read_text())
        self.summary(mode='step4 smoke')
        self.assertEqual(q.main(['quiet_run.py', 'summary', str(self.folder)]), 0)

    def test_the_controls_are_open_until_each_one_passed(self):
        self.same()
        self.summary()
        self.assertEqual(q.open_controls(self.folder), ['same-steady missing', 'planted-sparse missing', 'planted-stall missing'])
        self.same(report=dict(droppedBeforeCommit=1))
        self.summary()
        self.assertEqual(q.open_controls(self.folder)[0], 'same-sparse fail')

    def test_a_full_run_over_a_limit_fails_and_a_direct_run_has_no_such_limit(self):
        self.series(count=9)
        self.arm('series-sparse-p10-direct', 10.0, entry=150.0)
        self.arm('series-sparse-p10-full', 15.0)
        self.assertIn('Verdict of series-sparse: **pass**', self.summary())
        self.arm('series-sparse-p10-full', 15.0, entry=150.0)
        self.assertIn('Verdict of series-sparse: **fail**', self.summary())

    def test_a_series_on_wsl_without_its_preflight_does_not_count(self):
        self.series()
        self.assertIn('Verdict of series-sparse: **does not count**', self.summary(preflight=False, machine='x, WSL2 Ubuntu'))
        self.assertIn('Verdict of series-sparse: **pass**', self.summary(machine='x, WSL2 Ubuntu'))

    def test_same_build_and_planted_pairs_are_judged(self):
        self.same()
        self.arm('planted-sparse-p01-a', 10.0)
        self.arm('planted-sparse-p01-b', 45.5)
        self.arm('planted-stall', 10.0, phase='planted', report=dict(droppedBeforeCommit=486))
        text = self.summary()
        for name in ('same-sparse', 'planted-sparse', 'planted-stall'):
            self.assertIn(f'Verdict of {name}: **pass**', text)
        disturbed = dict(droppedBeforeCommit=5, postgresDisk=dict(otherClients=4, otherDatabaseWrites=0))
        self.arm('planted-stall', 10.0, phase='planted', report=disturbed)
        self.assertIn('Verdict of planted-stall: **undecided**', self.summary())
        self.arm('planted-stall', 10.0, phase='planted')
        self.assertIn('Verdict of planted-stall: **fail**', self.summary())
        self.arm('planted-sparse-p01-full', 45.0, phase='planted', report=dict(droppedBeforeCommit=300))
        self.assertIn('Verdict of planted-sparse: **fail**', self.summary())

    def test_allocation_pairs_reject_a_counter_that_lost_bytes(self):
        for i in range(1, 11):
            for arm, size in (('direct', 20_000), ('full', 26_000)):
                self.arm(f'memory-steady-p{i:02}-{arm}', 1.0, phase='memory', bytes_=size)
        text = self.summary()
        self.assertIn('Verdict of memory-steady: **pass**', text)
        self.assertIn('6000', text)
        self.arm('memory-steady-p01-full', 1.0, phase='memory', bytes_=26_000, report=dict(droppedBeforeCommit=300))
        self.assertIn('Verdict of memory-steady: **undecided**', self.summary())
        self.arm('memory-steady-p01-full', 1.0, phase='memory', bytes_=26_000, report=dict(allocationCounterPlausible=False))
        self.assertIn('Verdict of memory-steady: **undecided**', self.summary())

    def test_a_soak_without_rows_is_judged_from_its_report(self):
        half = dict(entryLatencyByCommitCohort=dict(p99=20.0), scheduledToProducerCommit=dict(p99=10.0))
        report = dict(measuredFirstHalf=half, measuredSecondHalf=half, producerCommitToFirstHandlerMs=dict(p99=20.0),
                      scheduledToProducerCommitMs=dict(p99=10.0), admittedMessages=5, droppedBeforeCommit=0,
                      measurementWindowSeconds=10, startedAtUtc=START.isoformat())
        self.assertEqual(q.judge_run(report, None, 'soak')[1], [])
        slow = dict(half, scheduledToProducerCommit=dict(p99=150.0))
        self.assertEqual(q.judge_run(dict(report, measuredSecondHalf=slow), None, 'soak')[1],
                         ['wait before commit p99 150.0 ms in the second half'])
        report.update(cleanups=[dict(startedAtMs=100.0, durationMs=5.0, processed=1, failed=0, inbox=2, partitionsDropped=0, error=None)],
                      memoryBefore=dict(liveBytes=1_000_000, committedBytes=2_000_000, residentBytes=3_000_000),
                      memoryAfter=dict(liveBytes=1_500_000, committedBytes=2_000_000, residentBytes=3_000_000), seedRows=10,
                      duplicateDeliveriesObservedThroughLastAck=3)
        (self.folder / 'e2e' / 'soak.json').write_text(json.dumps(dict(report=report, results=None)))
        self.lines.append(row(phase='soak', name='soak', exit=0, report='e2e/soak.json', log='e2e/soak.log'))
        text = self.summary()
        self.assertIn('| 0.1 | 5.0 | 1 | 0 | 2 | 0 |', text)
        self.assertIn('Live', text)
        self.assertIn('Verdict of soak: **pass**', text)
        self.assertIn('Duplicate deliveries up to the last settlement: 3', text)
        for change, reason in ((dict(cleanups=[]), 'no cleanup ran'),
                               (dict(cleanups=[dict(report['cleanups'][0], startedAtMs=-100.0)]), 'no cleanup removed'),
                               (dict(cleanups=[dict(report['cleanups'][0], inbox=0)]), 'no cleanup removed'),
                               (dict(cleanups=[dict(report['cleanups'][0], error='deadlock detected')]), 'deadlock detected'),
                               (dict(droppedBeforeCommit=4), '4 dropped')):
            with self.subTest(reason=reason):
                (self.folder / 'e2e' / 'soak.json').write_text(json.dumps(dict(report=dict(report, **change), results=None)))
                text = self.summary()
                self.assertIn('Verdict of soak: **fail**', text)
                self.assertIn(reason, text)
        (self.folder / 'e2e' / 'soak.json').unlink()
        self.assertIn('Verdict of soak: **fail**', self.summary())

    def test_a_disturbed_pilot_does_not_start_the_pairs(self):
        (self.folder / 'pg.log').write_text('')
        for clients, printed in ((0, 'holds'), (4, 'undecided')):
            self.arm('pilot', 10.0, phase='pilot', report=dict(postgresDisk=dict(otherClients=clients, otherDatabaseWrites=0)))
            self.summary()  # writes the folder
            with self.subTest(clients=clients), mock.patch.object(q, 'pilot_verdict', return_value=('holds', '', [])), \
                    contextlib.redirect_stdout(io.StringIO()) as out:
                q.main(['quiet_run.py', 'pilot', str(self.folder)])
                self.assertEqual(out.getvalue().strip(), printed)

    def test_checkpoints_and_wal_are_shown_by_half(self):
        self.arm('steady-1', 10.0, phase='steady', report=dict(postgresWindow=dict(
            firstHalf=dict(checkpointsTimed=1, checkpointsRequested=0, walBytes=5_000_000),
            secondHalf=dict(checkpointsTimed=0, checkpointsRequested=2, walBytes=7_000_000),
            maxWalSize='4GB', checkpointTimeout='5min', checkpointCompletionTarget='0.9')))
        self.assertIn('| steady-1 | 1 timed, 0 requested | 5.0 | 0 timed, 2 requested | 7.0 |', self.summary())

    def test_a_void_pair_is_replaced_in_its_own_order_and_only_three_times(self):
        self.series(count=9)
        self.arm('series-sparse-p10-direct', 10.0)
        self.arm('series-sparse-p10-full', 15.0, exit_code=1, log='BrokerUnreachableException')
        self.summary()
        self.assertEqual(q.replacements(self.folder, 'series-sparse', 10), [12])
        for arm in ('full', 'direct'):
            self.arm(f'series-sparse-p12-{arm}', 10.0)
        self.assertIn('Verdict of series-sparse: **pass**', self.summary())
        self.assertEqual(q.replacements(self.folder, 'series-sparse', 10), [])
        for number in (1, 3, 5, 7):
            self.arm(f'series-sparse-p{number:02}-full', 15.0, exit_code=1, log='BrokerUnreachableException')
        self.summary()
        self.assertEqual(q.replacements(self.folder, 'series-sparse', 10), [11, 13])


class Pilot(unittest.TestCase):
    def test_a_checkpoint_that_breaks_the_limit(self):
        report, results = run(seconds=600, slow=(330_000, 350_000, 250.0, 2.0))
        verdict, _, rows = q.pilot_verdict(report, results, q.checkpoints(CHECKPOINT_300_570))
        self.assertEqual(verdict, 'breaks')
        self.assertEqual(len(rows), 10)
        self.assertTrue(rows[5]['checkpoint'] and not rows[0]['checkpoint'])

    def test_a_checkpoint_that_holds(self):
        report, results = run(seconds=600)
        self.assertEqual(q.pilot_verdict(report, results, q.checkpoints(CHECKPOINT_300_570))[0], 'holds')

    def test_slow_windows_without_a_checkpoint_are_no_checkpoint_verdict_and_do_not_hold(self):
        report, results = run(seconds=600, slow=(30_000, 50_000, 250.0, 2.0))
        verdict, text, _ = q.pilot_verdict(report, results, q.checkpoints(CHECKPOINT_300_570))
        self.assertEqual(verdict, 'missed without a checkpoint')
        self.assertIn('0', text)

    def test_no_whole_checkpoint_is_undecided(self):
        report, results = run(seconds=600)
        unfinished = q.checkpoints(server_log((START + timedelta(seconds=500), START + timedelta(seconds=770), 'time')))
        forced = q.checkpoints(server_log((START + timedelta(seconds=100), START + timedelta(seconds=101), 'immediate force wait')))
        self.assertEqual(q.pilot_verdict(report, results, unfinished)[0], 'undecided')
        self.assertEqual(q.pilot_verdict(report, results, forced)[0], 'undecided')

    def test_a_standstill_that_drops_events_in_a_checkpoint_is_not_holds(self):
        # 1.5 s standstill at 400 s inside a normal checkpoint from 280 s to 550 s: the queue of 256 fills and 494 events
        # are dropped. They have no result, so the p99 of the window stays low; only the drops show the stall.
        report, results = run(seconds=720, dropped=494, drops_at={400: 250, 401: 244})
        log = q.checkpoints(server_log((START + timedelta(seconds=280), START + timedelta(seconds=550), 'time')))
        verdict, text, rows = q.pilot_verdict(report, results, log)
        self.assertEqual(verdict, 'breaks')
        self.assertIn('6', text)
        self.assertEqual(rows[6]['dropped'], 494)

    def test_drops_that_cannot_be_placed_leave_the_pilot_undecided(self):
        report, results = run(seconds=600, dropped=10, timeline=False)
        self.assertEqual(q.pilot_verdict(report, results, q.checkpoints(CHECKPOINT_300_570))[0], 'undecided')

    def test_drops_offered_after_the_nominal_window_are_never_holds(self):
        # A late scheduler offers events after the window; the timeline places their drops there, outside every window.
        report, results = run(seconds=600, dropped=5, drops_at={600: 5})
        verdict, text, _ = q.pilot_verdict(report, results, q.checkpoints(CHECKPOINT_300_570))
        self.assertEqual(verdict, 'undecided')
        self.assertIn('5', text)

    def test_unplaced_drops_do_not_hide_a_checkpoint_that_breaks(self):
        report, results = run(seconds=600, slow=(330_000, 350_000, 250.0, 2.0), dropped=5, drops_at={600: 5})
        self.assertEqual(q.pilot_verdict(report, results, q.checkpoints(CHECKPOINT_300_570))[0], 'breaks')

    def test_a_window_with_scheduled_events_and_no_result_is_bad(self):
        report, results = run(seconds=600)
        results = [r for r in results if not 420_000 <= r['scheduledAtMs'] < 480_000]
        verdict, text, _ = q.pilot_verdict(report, results, q.checkpoints(CHECKPOINT_300_570))
        self.assertEqual(verdict, 'breaks')
        self.assertIn('7', text)

    def test_a_bad_window_right_after_a_checkpoint_leaves_the_pilot_undecided(self):
        # The checkpoint ends 0.1 s before the border of window 9, whose first 5 s are slow: that window counts as one
        # without a checkpoint, but the checkpoint's tail may be the cause.
        report, results = run(seconds=720, slow=(540_000, 545_000, 400.0, 300.0))
        log = q.checkpoints(server_log((START + timedelta(seconds=300), START + timedelta(seconds=539.9), 'time')))
        verdict, text, rows = q.pilot_verdict(report, results, log)
        self.assertFalse(rows[9]['checkpoint'])
        self.assertEqual(verdict, 'undecided')
        self.assertIn('9', text)
        self.assertNotIn("checkpoint's doing", text)

    def test_no_cause_is_named_for_windows_without_a_checkpoint(self):
        report, results = run(seconds=600, slow=(30_000, 50_000, 250.0, 2.0))
        verdict, text, _ = q.pilot_verdict(report, results, q.checkpoints(CHECKPOINT_300_570))
        self.assertEqual(verdict, 'missed without a checkpoint')
        self.assertNotIn("doing", text)

    def test_slow_everywhere_is_not_blamed_on_the_checkpoint(self):
        report, results = run(seconds=720, entry=150.0)
        log = q.checkpoints(server_log((START + timedelta(seconds=280), START + timedelta(seconds=550), 'time')))
        verdict, text, _ = q.pilot_verdict(report, results, log)
        self.assertEqual(verdict, 'missed, also without a checkpoint')
        self.assertIn('0, 1, 2, 3', text)


def framework_run(folder, name, build, version, lane, rows, samples, loaded=None, exit_code=0, npgsql='10.0.3+abc',
                  payloads='512', batches='1,100', expected_samples=1, key='loadedFrameworks', environment=True, **extra):
    """One framework process in a results folder; samples = [(library, payload, batch, msg/s)]. Returns its runs.tsv line."""
    out = folder / 'frameworks' / name
    out.mkdir(parents=True)
    (out / 'samples.json').write_text(json.dumps([dict(Library=lib, PayloadBytes=p, BatchSize=b, MessagesPerSecond=m,
                                                       MeanMilliseconds=1000 / m) for lib, p, b, m in samples]))
    if environment:
        (out / 'environment.json').write_text(json.dumps({key: dict(Wolverine=f"{loaded or version}+abc", Npgsql=npgsql)}))
    (folder / 'frameworks' / f'{name}.log').write_text('Unhandled exception. System.MissingMethodException: gone\n' if exit_code else '')
    return row(phase='frameworks', name=name, build=build, lane=lane, exit=exit_code, report=f'frameworks/{name}',
               log=f'frameworks/{name}.log', rows=rows, version=version, payloads=payloads, batches=batches,
               samples=expected_samples, **extra)


class Frameworks(unittest.TestCase):
    def setUp(self):
        self.directory = tempfile.TemporaryDirectory()
        self.folder = Path(self.directory.name)

    def tearDown(self):
        self.directory.cleanup()

    def test_a_row_that_crashed_halfway_is_listed_by_cell_and_left_out(self):
        line = framework_run(self.folder, 'r1-w6-producer', 'w6', '6.59.1', 'producer', 'PrinczArray,CAP,MassTransit',
                             [('PrinczArray', 512, 1, 500.0), ('PrinczArray', 512, 100, 9000.0), ('CAP', 512, 1, 600.0)],
                             exit_code=134, environment=False)
        cells, failed, _, _ = q.frameworks(self.folder, runs_of([line]))
        text = '\n'.join(failed)
        self.assertIn('CAP', text)
        self.assertIn('512 B x 100', text)
        self.assertIn('row MassTransit has no sample', text)
        self.assertNotIn('PrinczArray', text)
        self.assertEqual(cells, {})

    def test_a_failed_process_with_one_of_five_samples_and_no_environment_is_left_out(self):
        line = framework_run(self.folder, 'r1-w7-producer', 'w7', '7.4.3', 'producer', 'CAP', [('CAP', 512, 1, 100.0)],
                             exit_code=1, batches='1', expected_samples=5, environment=False)
        cells, failed, _, _ = q.frameworks(self.folder, runs_of([line]))
        self.assertEqual(cells, {})
        self.assertTrue(any('r1-w7-producer' in f and 'left out' in f for f in failed))

    def test_exit_0_with_too_few_samples_is_left_out(self):
        line = framework_run(self.folder, 'r1-w6-producer', 'w6', '6.59.1', 'producer', 'CAP', [('CAP', 512, 1, 100.0)],
                             batches='1', expected_samples=2)
        cells, failed, _, _ = q.frameworks(self.folder, runs_of([line]))
        self.assertEqual(cells, {})
        self.assertTrue(any('1 of 2 samples' in f for f in failed))

    def test_a_wrong_loaded_version_leaves_the_figures_out(self):
        lines = [framework_run(self.folder, 'r1-w6-producer', 'w6', '6.59.1', 'producer', 'PrinczArray', [('PrinczArray', 512, 1, 500.0)], batches='1'),
                 framework_run(self.folder, 'r1-w7-producer', 'w7', '7.4.3', 'producer', 'PrinczArray', [('PrinczArray', 512, 1, 600.0)],
                               loaded='6.59.1', batches='1')]
        cells, failed, _, _ = q.frameworks(self.folder, runs_of(lines))
        self.assertTrue(any('r1-w7-producer' in f and '6.59.1' in f and '7.4.3' in f for f in failed))
        self.assertNotIn('w7', cells[('producer', 'PrinczArray', 512, 1)])

    def test_both_environment_keys_are_read(self):
        # The producer harness writes "packages", the broker harness "loadedFrameworks".
        lines = [framework_run(self.folder, 'r1-w6-producer', 'w6', '6.59.1', 'producer', 'PrinczArray',
                               [('PrinczArray', 512, 1, 500.0)], batches='1', key='packages'),
                 framework_run(self.folder, 'r1-w6-broker', 'w6', '6.59.1', 'broker', 'MassTransit',
                               [('MassTransit', 512, 1, 50.0)], batches='1', key='loadedFrameworks')]
        cells, failed, versions, _ = q.frameworks(self.folder, runs_of(lines))
        self.assertEqual(failed, [])
        self.assertEqual(versions['w6']['Wolverine'], {'6.59.1'})
        self.assertEqual(len(cells), 2)

    def test_build_failed_and_reset_failed_are_listed(self):
        lines = [row(phase='frameworks', name='r1-w6-producer', build='w6', lane='producer', exit='build-failed',
                     report='frameworks/r1-w6-producer', log='build/comparisons-w6.log', rows='CAP', version='6.59.1'),
                 row(phase='frameworks', name='r1-w7-producer', build='w7', lane='producer', exit='reset-failed',
                     report='frameworks/r1-w7-producer', rows='CAP', version='7.4.3')]
        cells, failed, _, _ = q.frameworks(self.folder, runs_of(lines))
        self.assertEqual(cells, {})
        self.assertTrue(any('r1-w6-producer' in f and 'build-failed' in f for f in failed))
        self.assertTrue(any('r1-w7-producer' in f and 'reset-failed' in f for f in failed))

    def test_damaged_samples_or_environment_mark_the_process_failed(self):
        lines = [framework_run(self.folder, 'r1-w6-producer', 'w6', '6.59.1', 'producer', 'CAP', [('CAP', 512, 1, 1.0)], batches='1'),
                 framework_run(self.folder, 'r1-w7-producer', 'w7', '7.4.3', 'producer', 'CAP', [('CAP', 512, 1, 1.0)], batches='1')]
        (self.folder / 'frameworks' / 'r1-w6-producer' / 'samples.json').write_text('[{"Library": "CAP", "Payl')
        (self.folder / 'frameworks' / 'r1-w7-producer' / 'environment.json').write_text('{"loadedFr')
        cells, failed, _, _ = q.frameworks(self.folder, runs_of(lines))
        self.assertEqual(cells, {})
        self.assertTrue(any('r1-w6-producer' in f and 'samples.json' in f for f in failed))
        self.assertTrue(any('r1-w7-producer' in f and 'environment.json' in f for f in failed))

    def test_ratios_use_only_the_rounds_both_builds_have(self):
        lines = []
        for round_, build, version, mps in ((1, 'w6', '6.59.1', 100.0), (1, 'w7', '7.4.3', 110.0), (2, 'w6', '6.59.1', 300.0)):
            lines.append(framework_run(self.folder, f'r{round_}-{build}-producer', build, version, 'producer', 'PrinczArray',
                                       [('PrinczArray', 512, 1, mps)], batches='1'))
        cells, _, _, _ = q.frameworks(self.folder, runs_of(lines))
        self.assertEqual(q.control_drift(cells, 'PrinczArray', 'producer'), [1.1])

    def test_steal_or_foreign_load_in_a_framework_process_leaves_it_out_visibly(self):
        lines = [framework_run(self.folder, 'r1-w6-producer', 'w6', '6.59.1', 'producer', 'PrinczArray',
                               [('PrinczArray', 512, 1, 100.0)], batches='1', stat_before=stat(100, 700, 0),
                               stat_after=stat(200, 1500, 50)),
                 framework_run(self.folder, 'r1-w7-producer', 'w7', '7.4.3', 'producer', 'PrinczArray',
                               [('PrinczArray', 512, 1, 100.0)], batches='1', notes='containers of others before: x;')]
        cells, failed, _, disturbed = q.frameworks(self.folder, runs_of(lines), wsl=False)
        self.assertEqual(cells, {})
        self.assertTrue(any('r1-w6-producer' in d and 'steal 5.' in d and 'left out of the ratios' in d for d in disturbed))
        self.assertTrue(any('r1-w7-producer' in d and 'containers of others' in d for d in disturbed))


def write_summary_folder(folder, rows, meta=None):
    (folder / 'runs.tsv').write_text('\n'.join([HEADER] + rows) + '\n')
    (folder / 'session.json').write_text(json.dumps(meta or dict(mode='full', machine='test box, not WSL', exitCode=0)))


class Summary(unittest.TestCase):
    def setUp(self):
        self.directory = tempfile.TemporaryDirectory()
        self.folder = Path(self.directory.name)
        (self.folder / 'e2e').mkdir()

    def tearDown(self):
        self.directory.cleanup()

    def failed_part(self, text):
        return text.split('## Failed or disturbed')[1].split('## What')[0]

    def e2e_row(self, name, phase='steady', **extra):
        report, results = run(seconds=100)
        report.update(extra.pop('report', {}))
        (self.folder / 'e2e' / f'{name}.json').write_text(json.dumps(dict(report=report, results=results)))
        return row(phase=phase, name=name, exit=0, report=f'e2e/{name}.json', log=f'e2e/{name}.log', **extra)

    def test_an_unfinished_session_says_so_and_lists_what_did_not_run(self):
        (self.folder / 'planned.txt').write_text('pilot\nsteady-1\nr1-w6-producer\n')
        write_summary_folder(self.folder, [], dict(mode='full', machine='test box', exitCode=4, interrupted=False,
                                                   lastMessage='the services did not start'))
        text = q.summary(self.folder)[0].read_text()
        self.assertTrue(text.split('\n', 2)[2].startswith('This session did not finish'))
        self.assertIn('the services did not start', text)
        self.assertIn('steady-1', self.failed_part(text))
        self.assertIn('session: it ended with exit 4', self.failed_part(text))

    def test_broker_lane_without_control_and_npgsql_versions_are_named(self):
        f = self.folder
        lines = [framework_run(f, 'r1-w6-broker-control', 'w6', '6.59.1', 'broker-control', 'PrinczDispatcher-p16',
                               [('PrinczDispatcher-p16', 512, 1, 400.0)], batches='1'),
                 framework_run(f, 'r1-w7-broker-control', 'w7', '7.4.3', 'broker-control', 'PrinczDispatcher-p16', [],
                               exit_code=134, batches='1', environment=False),
                 framework_run(f, 'r1-w6-broker', 'w6', '6.59.1', 'broker', 'MassTransit', [('MassTransit', 512, 1, 100.0)], batches='1'),
                 framework_run(f, 'r1-w7-broker', 'w7', '7.4.3', 'broker', 'MassTransit', [('MassTransit', 512, 1, 90.0)],
                               npgsql='11.0.0+def', batches='1')]
        write_summary_folder(f, lines)
        path, unexpected, _ = q.summary(f)
        text = path.read_text()
        self.assertIn('no control in the broker lane', text)
        self.assertIn('MassTransit', text.split('no control in the broker lane')[1].split('\n')[0])
        self.assertIn('Npgsql 11.0.0', text)
        self.assertIn('classic queues', text)
        self.assertIn('r1-w7-broker-control', self.failed_part(text))
        self.assertEqual(unexpected, 0)

    def test_summary_lists_every_failure(self):
        f = self.folder
        (f / 'facts').mkdir()
        (f / 'facts' / 'pg_test_fsync.txt').write_text(FSYNC)
        report, results = run(seconds=600, slow=(330_000, 350_000, 250.0, 2.0))
        (f / 'e2e' / 'pilot.json').write_text(json.dumps(dict(report=report, results=results)))
        (f / 'e2e' / 'steady-1.log').write_text('Unhandled exception. System.InvalidOperationException: boom\n')
        (f / 'pg.log').write_text(CHECKPOINT_300_570)
        lines = [row(phase='pilot', name='pilot', exit=0, stat_before=stat(100, 700, 0), stat_after=stat(200, 1500, 100),
                     report='e2e/pilot.json', log='e2e/pilot.log'),
                 row(phase='steady', name='steady-1', exit=1, report='e2e/steady-1.json', log='e2e/steady-1.log'),
                 framework_run(f, 'r1-w6-producer', 'w6', '6.59.1', 'producer', 'PrinczArray', [('PrinczArray', 512, 1, 100.0)], batches='1'),
                 framework_run(f, 'r1-w7-producer', 'w7', '7.4.3', 'producer', 'PrinczArray', [('PrinczArray', 512, 1, 110.0)], batches='1'),
                 framework_run(f, 'r2-w6-producer', 'w6', '6.59.1', 'producer', 'PrinczArray,CAP', [('PrinczArray', 512, 1, 500.0)], batches='1')]
        write_summary_folder(f, lines)
        text = q.summary(f)[0].read_text()
        self.assertIn('Verdict: **breaks**', text)
        self.assertIn('steady-1: failed, exit 1: Unhandled exception', text)
        self.assertIn('pilot: disturbed, steal 10.00%', text)
        self.assertIn('row CAP has no sample', text)
        self.assertIn('Control of the producer lane', text)
        self.assertIn('1.100', text)
        self.assertIn('not measured here', text)
        self.assertIn('--separate-connection 1', text)
        self.assertIn('`fdatasync                          1467.726', text)

    def test_a_failed_counter_check_is_listed_under_failed(self):
        (self.folder / 'e2e' / 'counters.log').write_text('error: counter drift\n')
        write_summary_folder(self.folder, [row(phase='counters', name='counters', exit=1, log='e2e/counters.log')])
        self.assertIn('counters: failed, exit 1', self.failed_part(q.summary(self.folder)[0].read_text()))

    def test_other_clients_and_other_writes_disturb_a_run(self):
        line = self.e2e_row('steady-1', report=dict(postgresDisk=dict(otherClients=2, otherDatabaseWrites=40)))
        write_summary_folder(self.folder, [line])
        part = self.failed_part(q.summary(self.folder)[0].read_text())
        self.assertIn('2 other client(s)', part)
        self.assertIn('40 row writes in other databases', part)

    def test_notes_of_the_script_disturb_a_run(self):
        write_summary_folder(self.folder, [self.e2e_row('steady-1', notes='CHECKPOINT before the run failed;')])
        self.assertIn('steady-1: disturbed, CHECKPOINT before the run failed', self.failed_part(q.summary(self.folder)[0].read_text()))

    def test_an_empty_framework_table_says_why(self):
        line = framework_run(self.folder, 'r1-w6-producer', 'w6', '6.59.1', 'producer', 'PrinczArray',
                             [('PrinczArray', 512, 1, 100.0)], batches='1', notes='1 build processes before;')
        write_summary_folder(self.folder, [line])
        self.assertIn('No process entered the table', q.summary(self.folder)[0].read_text())

    def test_several_notes_read_as_a_list(self):
        notes = 'containers of others before: a b ;2 build processes before;1 build processes after;'
        write_summary_folder(self.folder, [self.e2e_row('steady-1', notes=notes)])
        self.assertIn('steady-1: disturbed, containers of others before: a b; 2 build processes before; 1 build processes after\n',
                      self.failed_part(q.summary(self.folder)[0].read_text()))

    def test_steal_on_wsl_that_never_moved_is_not_measurable_and_zero_elsewhere(self):
        line = self.e2e_row('steady-1', stat_before=stat(100, 700, 0), stat_after=stat(200, 1500, 0))
        write_summary_folder(self.folder, [line], dict(mode='full', machine='x, WSL2 Ubuntu, y', exitCode=0))
        self.assertIn('not measurable here', q.summary(self.folder)[0].read_text())
        write_summary_folder(self.folder, [line], dict(mode='full', machine='x, not WSL, y', exitCode=0))
        text = q.summary(self.folder)[0].read_text()
        self.assertNotIn('not measurable here', text)
        self.assertIn('| 0.00% |', text)

    def test_one_10_s_interval_with_steal_marks_the_run_disturbed(self):
        # 0.02% over the whole run, but one interval of 10 s at 2%.
        times = [START + timedelta(seconds=10 * i) for i in range(11)]
        lines = []
        user = idle = st = 0
        for i, t in enumerate(times):
            lines.append(f'{t:%Y-%m-%dT%H:%M:%SZ}\t{stat(user, idle, st)}')
            user, idle, st = user + 10, idle + (88 if i == 4 else 90), st + (2 if i == 4 else 0)
        (self.folder / 'stat-samples.tsv').write_text('\n'.join(lines) + '\n')
        line = self.e2e_row('steady-1', started=f'{times[0]:%Y-%m-%dT%H:%M:%SZ}', ended=f'{times[-1]:%Y-%m-%dT%H:%M:%SZ}',
                            stat_before=stat(0, 0, 0), stat_after=stat(1000, 8998, 2))
        write_summary_folder(self.folder, [line])
        part = self.failed_part(q.summary(self.folder)[0].read_text())
        self.assertIn('steady-1: disturbed', part)
        self.assertIn('2.00% in the 10 s from 12:00:40', part)

    def test_steal_in_the_interval_that_holds_the_start_of_a_run_marks_it_disturbed(self):
        # Samples at -14, -4, 6, ... s; 9% steal from -4 to 6 s, 50% before the run (not counted), none later.
        lines, user, idle, st = [], 0, 0, 0
        for i in range(15):
            at = START + timedelta(seconds=-14 + 10 * i)
            lines.append(f'{at:%Y-%m-%dT%H:%M:%SZ}\t{stat(user, idle, st)}')
            steal = 50 if i == 0 else 9 if i == 1 else 0
            user, idle, st = user + 10, idle + 90 - steal, st + steal
        (self.folder / 'stat-samples.tsv').write_text('\n'.join(lines) + '\n')
        samples = q.read_stat_samples(self.folder)
        started, ended = f'{START:%Y-%m-%dT%H:%M:%SZ}', f'{START + timedelta(seconds=120):%Y-%m-%dT%H:%M:%SZ}'
        self.assertAlmostEqual(q.peak_steal(samples, started, ended)[0], 9.0)
        write_summary_folder(self.folder, [self.e2e_row('steady-1', started=started, ended=ended)])
        self.assertIn('steady-1: disturbed, steal 9.00% in the 10 s from 11:59:56', self.failed_part(q.summary(self.folder)[0].read_text()))

    def test_a_run_without_a_sampler_interval_says_so(self):
        write_summary_folder(self.folder, [self.e2e_row('steady-1', started=f'{START:%Y-%m-%dT%H:%M:%SZ}',
                                                         ended=f'{START + timedelta(seconds=100):%Y-%m-%dT%H:%M:%SZ}')])
        self.assertIn('The 10 s intervals of the sampler (stat-samples.tsv) do not cover steady-1', q.summary(self.folder)[0].read_text())

    def test_failed_facts_are_listed_under_failed(self):
        (self.folder / 'facts').mkdir()
        (self.folder / 'facts' / 'pg_test_fsync.txt').write_text('')
        write_summary_folder(self.folder, [row(phase='facts', name='pg_test_fsync', exit=1, log='facts/pg_test_fsync.txt'),
                                           row(phase='facts', name='postgres-settings', exit=0, log='facts/postgres-settings.txt')])
        part = self.failed_part(q.summary(self.folder)[0].read_text())
        self.assertIn('pg_test_fsync: failed, exit 1', part)
        self.assertNotIn('postgres-settings', part)

    def test_the_framework_table_names_the_rounds_and_an_unequal_build_order(self):
        f = self.folder
        lines = [framework_run(f, f'r{r}-{b}-producer', b, v, 'producer', 'PrinczArray', [('PrinczArray', 512, 1, m)], batches='1')
                 for r, b, v, m in ((1, 'w6', '6.59.1', 100.0), (1, 'w7', '7.4.3', 110.0), (2, 'w6', '6.59.1', 100.0),
                                    (3, 'w6', '6.59.1', 100.0), (3, 'w7', '7.4.3', 110.0))]
        write_summary_folder(f, lines)
        text = q.summary(f)[0].read_text()
        self.assertIn('| r1 1.10, r3 1.10 |', text)
        self.assertIn('In 1 of 1 cells the paired rounds do not hold each build order equally often', text)
        lines.append(framework_run(f, 'r2-w7-producer', 'w7', '7.4.3', 'producer', 'PrinczArray', [('PrinczArray', 512, 1, 110.0)], batches='1'))
        lines.append(framework_run(f, 'r4-w6-producer', 'w6', '6.59.1', 'producer', 'PrinczArray', [('PrinczArray', 512, 1, 100.0)], batches='1'))
        lines.append(framework_run(f, 'r4-w7-producer', 'w7', '7.4.3', 'producer', 'PrinczArray', [('PrinczArray', 512, 1, 110.0)], batches='1'))
        write_summary_folder(f, lines)
        self.assertNotIn('equally often', q.summary(f)[0].read_text())

    def test_damaged_files_mark_runs_failed_and_never_stop_the_summary(self):
        f = self.folder
        (f / 'e2e' / 'steady-1.json').write_text('{"report": {"startedAt')
        (f / 'e2e' / 'steady-2.json.incomplete.json').write_text('{"rep')
        lines = [row(phase='steady', name='steady-1', exit=0, report='e2e/steady-1.json', log='e2e/steady-1.log'),
                 row(phase='steady', name='steady-2', exit=1, report='e2e/steady-2.json', log='e2e/steady-2.log'),
                 row(phase='steady', name='steady-3', exit=0, report='e2e/steady-3.json', log='e2e/steady-3.log'),
                 self.e2e_row('steady-4')]
        write_summary_folder(f, lines)
        (f / 'session.json').write_text('{"mode": "fu')
        path, unexpected, _ = q.summary(f)
        part = self.failed_part(path.read_text())
        self.assertIn('steady-1: failed', part)
        self.assertIn('damaged', part)
        self.assertIn('steady-2: failed', part)
        self.assertIn('steady-3: failed', part)
        self.assertIn('session.json', part)
        self.assertNotIn('steady-4', part)
        self.assertEqual(unexpected, 3)
        self.assertEqual(q.main(['quiet_run.py', 'summary', str(f)]), 3)


# ---- The shell script, with stubs for docker, dotnet and sleep: no Docker, no build, a few seconds a case.

DOCKER_STUB = r'''#!/usr/bin/env bash
d=$STUB_DIR; state=$d/state; touch "$state"
echo "$*" >> "$d/calls"
hang() { echo "$1" > "$d/hanging"; /bin/sleep 300 & echo $! > "$d/child.pid"; wait; }
IFS=, read -ra fails <<< "${STUB_DOCKER_FAIL:-}"
case "$1" in
  info) exit "${STUB_DOCKER_INFO:-0}" ;;
  ps) if [ "${2:-}" = -a ]; then cat "$state"
      else [ -z "${STUB_PS_FAIL:-}" ] || exit 1; grep -v '^qr-lock' "$state" | cut -f1; [ -z "${STUB_FOREIGN:-}" ] || echo "$STUB_FOREIGN"; fi ;;
  create) shift; name=; label=
    while [ $# -gt 0 ]; do case "$1" in --name) name=$2; shift ;; --label) label=${2#*=}; shift ;; esac; shift; done
    if cut -f1 "$state" | grep -qx "$name"; then echo "Conflict. The container name /$name is already in use" >&2; exit 125; fi
    if [ "${STUB_DOCKER_HANG:-}" = create-late ]; then # the daemon finishes the create after its client ended
      setsid -f bash -c '/bin/sleep 1.5; printf "%s\t%s\n" "$1" "$2" >> "$3"' _ "$name" "$label" "$state"; hang create
    fi
    printf '%s\t%s\n' "$name" "$label" >> "$state"
    [ "${STUB_DOCKER_HANG:-}" = create ] && hang create ;;
  rm) shift; for n in "$@"; do case "$n" in -f|-v) continue ;; esac; grep -v "^$n	" "$state" > "$state.t"; mv "$state.t" "$state"; done ;;
  compose) case " $* " in
    *" up "*) [ "${STUB_DOCKER_HANG:-}" = up ] && hang up
      for n in qr-pg qr-r1 qr-r2 qr-r3; do printf '%s\t%s\n' "$n" "${QR_TOKEN:-}" >> "$state"; done ;;
    *" down "*) if [ "${STUB_DOCKER_HANG:-}" = down ] && [ -s "$d/ran" ]; then echo down > "$d/hanging"; /bin/sleep 2; fi
      grep -v '^qr-\(pg\|r[123]\)	' "$state" > "$state.t"; mv "$state.t" "$state"; echo down-done >> "$d/calls" ;;
  esac ;;
  exec) if [ -n "${STUB_EXEC_HANG:-}" ]; then case "$*" in *"$STUB_EXEC_HANG"*) hang exec ;; esac; fi
    for f in "${fails[@]}"; do case "$*" in *"$f"*) exit 1 ;; esac; done
    # STUB_RESET_FAIL_AT=n: the n-th reset of the comparison database fails.
    case "$*" in *"DROP DATABASE"*) echo x >> "$d/drops"; [ "$(wc -l < "$d/drops")" = "${STUB_RESET_FAIL_AT:-0}" ] && exit 1 ;; esac
    case "$*" in
      *cluster_status*) echo '{"running_nodes": ["r1", "r2", "r3"]}' ;;
      *list_vhosts*) echo / ;;
      *psql*) echo 1 ;;
    esac ;;
  logs) [ "$2" != qr-pg ] || cat "$d/pg.log" 2> /dev/null ;;
esac
exit 0
'''

DOTNET_STUB = r'''#!/usr/bin/env python3
import json, os, re, subprocess, sys, time
from datetime import datetime, timedelta, timezone
d, args, env = os.environ['STUB_DIR'], sys.argv[1:], os.environ
def hang(what):
    child = subprocess.Popen(['/bin/sleep', '300'])
    open(f'{d}/child.pid', 'w').write(str(child.pid))
    open(f'{d}/hanging', 'w').write(what)
    time.sleep(300)
def value(name):
    return args[args.index(name) + 1]
if args[:1] == ['build']:
    if env.get('STUB_HANG') == 'build': hang('build')
    sys.exit(1 if env.get('STUB_BUILD_FAIL') and any(env['STUB_BUILD_FAIL'] in a for a in args) else 0)
if not args or args[0] == '--info': sys.exit(0)
if len(args) == 2 and args[1].startswith('--check-'):
    if env.get('STUB_HANG') == 'counters': hang('counters')
    sys.exit(0)
open(f'{d}/ran', 'a').write(' '.join(args) + '\n')
if args[0].endswith('Outbox.EndToEnd.dll'):
    if env.get('STUB_HANG') == 'e2e': hang('e2e')
    now = datetime.now(timezone.utc)
    ms = int(now.timestamp() * 1000)
    rid = lambda at: f'{ms + at:012x}' + '0' * 20
    results = [dict(messageId=rid(at), scheduledAtMs=at, producerCommitAtMs=at + 1, scheduledToProducerCommitMs=1,
                    producerCommitToFirstHandlerMs=5) for at in (0, 1500)]
    name = os.path.basename(value('--output'))
    if name == 'pilot.json':  # one whole checkpoint inside the window of 2 s
        for at, text in ((.5, 'checkpoint starting: time'), (1.5, 'checkpoint complete: wrote 1 buffers')):
            open(f'{d}/pg.log', 'a').write(f'{now + timedelta(seconds=at):%Y-%m-%d %H:%M:%S.%f}'[:-3] + f' UTC [1] LOG:  {text}\n')
    delay = 35 if '--plant-delay-ms' in args and not env.get('STUB_BLIND') else 0
    if name.startswith('series-') and name.endswith('-full.json'): delay = int(env.get('STUB_EXTRA_MS', '0'))
    memory = dict(liveBytes=1, committedBytes=1, residentBytes=1)
    report = dict(startedAtUtc=now.isoformat(), measurementWindowSeconds=2, admittedMessages=2,
                  droppedBeforeCommit=5 if '--plant-stall-ms' in args else 0, path='direct' if '--path' in args else 'outbox',
                  scheduledToBusinessCommitMs=dict(mean=10.0 + delay), businessCommitted=2, cpu=dict(allocatedBytes=2),
                  gcDynamicAdaptationMode='0', allocationCounterPlausible=True, postgresDisk=dict(otherClients=0, otherDatabaseWrites=0),
                  cleanups=[dict(startedAtMs=1, durationMs=1, processed=1, failed=0, inbox=1, partitionsDropped=0, error=None)] if '--cleanup' in args else None,
                  memoryBefore=memory, memoryAfter=memory,
                  eventIds='admitted', stall=dict(timeline=[dict(second=0, offered=1, dropped=0), dict(second=1, offered=1, dropped=0)]))
    if '--hang-duration-seconds' in args:
        planned = int(value('--hang-duration-seconds'))
        layout = value('--outbox-layout') if '--outbox-layout' in args else 'single'
        retried = int(env.get('STUB_HANG_RETRIED', '0'))
        entry_p99 = float(env.get('STUB_HANG_P99', '12.5'))
        rate = int(value('--offered-rate')) if '--offered-rate' in args else 500
        payload_bytes = int(value('--bytes')) if '--bytes' in args else 8192
        first_round = 90 if planned > 900 else 100
        second_round = 10 if planned > 900 else 0
        put_off_before_heal = 110 if planned > 900 else 100
        put_off_hanging = 115 if planned > 900 else 105
        report['broker'] = value('--broker') if '--broker' in args else 'rabbitmq'
        report['rabbitQueue'] = value('--rabbit-queue') if '--rabbit-queue' in args else 'quorum'
        report['separateConnection'] = '--separate-connection' in args and value('--separate-connection') == '1'
        report['offeredMessagesPerSecond'] = rate
        report['encodedBodyBytes'] = payload_bytes
        report['outboxLayout'] = layout
        report['isolation'] = dict(
            active=True, destinationTimeoutMs=int(value('--destination-timeout-ms')),
            publisherType='RabbitMqConnectingPublisher', connectionsOpened=2,
            healthyDestination='queue q', hangingDestination='queue q-hang',
            pausedDestinationsSeen=['queue q-hang'], healthyDestinationEverPaused=False,
            hangingDestinationPaused=True, pausedDestinationsAtEnd=[],
            pauseStartsByDestination={'queue q-hang': 1},
            messagesPutOffByDestination={'queue q-hang': put_off_hanging},
            earlyClaimsByResult=dict(no_answer=2, confirmed=1), pathsReplacedByPath=dict(channel=1),
            messagesRetried=retried, messagesFailedPermanently=0, publisherOutages=0,
            peakMessagesPausedGauge=100, retriedRowsAtEnd=retried, deadLettersAtEnd=0)
        report['hang'] = dict(
            hangSharePercent=int(value('--hang-share-percent')), hangNode=value('--hang-node'),
            hangAfterSeconds=int(value('--hang-after-seconds')), plannedHangSeconds=planned,
            hangStartedAtMs=10_000.0, hangEndedAtMs=(10 + planned + 0.2) * 1000.0, actualHangSeconds=planned + 0.2,
            healthyCount=900, hangingCount=100, healthyDuringHangCount=850, hangingDuringHangCount=100,
            healthyDuplicates=0, hangingDuplicates=2,
            healthyFirst10s=dict(samples=50, oldestCommitToHandlerMs=1200.0, oldestScheduledToBusinessCommitMs=1202.0),
            healthyDuringHang=dict(samples=850, commitToHandlerMs=dict(p99=entry_p99), scheduledToProducerCommitMs=dict(p99=4.0)),
            beforeHeal=dict(pausedRows=100, hangingPausedRows=100, firstRoundRows=first_round, secondRoundRows=second_round,
                            hangingPutOffsBeforeHeal=put_off_before_heal, repeatedPutOffsBeforeHeal=max(0, put_off_before_heal - 100),
                            retriedRows=retried, deadLetters=0, healthyPendingRows=0),
            recovery=dict(backlogCount=100, lastBacklogBusinessCommitAtMs=(10 + planned + 5.0) * 1000.0,
                          lastBacklogAcknowledgedAtMs=(10 + planned + 5.1) * 1000.0,
                          toLastBacklogBusinessCommitSeconds=5.0, toLastBacklogAcknowledgementSeconds=5.1,
                          lastHangingBusinessCommitAtMs=(10 + planned + 15.0) * 1000.0,
                          lastHangingAcknowledgedAtMs=(10 + planned + 15.1) * 1000.0,
                          toLastBusinessCommitSeconds=15.0, toLastAcknowledgementSeconds=15.1))
        if '--result-rows' in args and value('--result-rows') == '0':
            results = None
    json.dump(dict(report=report, results=results), open(value('--output'), 'w'))
    if env.get('STUB_E2E_DAMAGED'): open(value('--output'), 'w').write('{"rep')
    sys.exit(int(env.get('STUB_E2E_EXIT', '0')))
version = re.search(r'cmp-([0-9.]+)/', args[0])[1]
broker = '--broker' in args
rows = env['OUTBOX_COMPARISON_LIBRARIES'].split(',')
out = value('--output')
if env.get('STUB_HANG', '').startswith('r') and out.endswith('/' + env['STUB_HANG']): hang('framework')
if version.startswith('7') and rows == ['PrinczDispatcher-p16']:
    if env.get('STUB_W7_ERROR'):
        print('Unhandled exception. System.MissingMethodException: Npgsql'); sys.exit(134)
lane = 'BROKER' if broker else 'PRODUCER'
payloads = env[f'OUTBOX_COMPARISON_{lane}_PAYLOADS'].split(',')
batches = env[f'OUTBOX_COMPARISON_{lane}_BATCH_SIZES'].split(',')
os.makedirs(out, exist_ok=True)
samples = [dict(Library=r, PayloadBytes=int(p), BatchSize=int(b), MessagesPerSecond=100.0, MeanMilliseconds=1.0)
           for r in rows for p in payloads for b in batches for _ in range(int(value('--samples')))]
json.dump(samples, open(f'{out}/samples.json', 'w'))
key = 'loadedFrameworks' if broker else 'packages'
json.dump({key: dict(Wolverine=version + '+abc', Npgsql='10.0.3')}, open(f'{out}/environment.json', 'w'))
'''

# The script's waits sleep 2 or 10 s; here every sleep is short, so a case takes seconds.
SLEEP_STUB = '#!/bin/sh\nexec /bin/sleep 0.02\n'


def alive(pid):
    try:
        return Path(f'/proc/{pid}/stat').read_text().split(') ')[1][0] != 'Z'
    except (OSError, IndexError):
        return False


@unittest.skipUnless(sys.platform.startswith('linux') and shutil.which('flock') and shutil.which('bash'), 'needs Linux')
class Shell(unittest.TestCase):
    def setUp(self):
        self.directory = tempfile.TemporaryDirectory()
        self.root = Path(self.directory.name)
        self.stubs = self.root / 'stubs'
        self.stubs.mkdir()
        for name, text in (('docker', DOCKER_STUB), ('dotnet', DOTNET_STUB), ('sleep', SLEEP_STUB)):
            (self.stubs / name).write_text(text)
            (self.stubs / name).chmod(0o755)
        self.procs = []

    def tearDown(self):
        for proc in self.procs:
            if proc.poll() is None:
                os.killpg(proc.pid, signal.SIGKILL)
                proc.wait()
        pid = self.read('child.pid')
        if pid and alive(int(pid)):
            os.kill(int(pid), signal.SIGKILL)
        self.directory.cleanup()

    def read(self, name):
        path = self.stubs / name
        return path.read_text() if path.is_file() else ''

    def start(self, home='home', mode='--smoke', extra=(), **env):
        home = self.root / home
        home.mkdir(exist_ok=True)
        environment = dict(os.environ, PATH=f'{self.stubs}:{os.environ["PATH"]}', HOME=str(home), STUB_DIR=str(self.stubs),
                           RESULTS=str(home / 'results'), **env)
        environment.pop('DOTNET_ROOT', None)
        # A session of its own, so a signal to its group is what Ctrl+C on a terminal does.
        proc = subprocess.Popen(['bash', str(HERE / 'quiet-run.sh'), mode, *extra], env=environment, stdout=subprocess.PIPE,
                                stderr=subprocess.PIPE, text=True, start_new_session=True)
        self.procs.append(proc)
        return proc

    def finish(self, proc, timeout=90):
        out, err = proc.communicate(timeout=timeout)
        return proc.returncode, out + err

    def wait_for(self, name, timeout=60):
        deadline = time.time() + timeout
        while not self.read(name):
            self.assertLess(time.time(), deadline, f'{name} never appeared')
            time.sleep(0.05)
        time.sleep(0.2)

    def interrupt_while_hanging(self, **env):
        proc = self.start(**env)
        self.wait_for('hanging')
        child = int(self.read('child.pid'))
        os.killpg(proc.pid, signal.SIGINT)
        code, text = self.finish(proc)
        self.assertEqual(code, 130, text)
        self.assertFalse(alive(child), 'the child of the step still runs')
        self.assertEqual(self.read('state'), '', 'the services were not removed')
        return text

    def test_plan_stays_under_four_hours_and_names_the_new_runs(self):
        code, text = self.finish(self.start(mode='--plan'))
        self.assertEqual(code, 0)
        minutes = int(re.search(r'Calculated duration: about (\d+) minutes', text)[1])
        self.assertLess(minutes, 240)
        self.assertIn('End-to-end runs: 19.', text)
        self.assertIn('sparse-poll1', text)
        self.assertIn('--separate-connection 1', text)
        self.assertLess(text.index('control with the old ids'), text.index('classic queue'))

    def test_the_step_4_plan_names_its_parts_and_its_own_duration(self):
        code, text = self.finish(self.start(mode='--step4', extra=['--plan']))
        self.assertEqual(code, 0)
        minutes = int(re.search(r'Calculated duration: about (\d+) minutes', text)[1])
        self.assertGreater(minutes, 252, 'the pairs alone take 4.2 hours (Q22)')
        for part in ('eight pairs', 'planted', 'ten pairs', 'classic', 'poll of 1 s', 'EF Core inbox', 'allocation', 'soak'):
            self.assertIn(part, text)
        self.assertEqual(self.finish(self.start(mode='--step4', extra=['--nonsense']))[0], 2)

    def test_a_step_4_smoke_run_alternates_the_order_and_writes_every_pair(self):
        code, text = self.finish(self.start(mode='--step4', extra=['--smoke']), timeout=180)
        self.assertEqual(code, 0, text)
        names = [line.split('\t')[1] for line in (self.root / 'home/results/runs.tsv').read_text().splitlines()[1:]]
        arms = [n.rsplit('-', 1)[1] for n in names if n.startswith('series-sparse-')]
        self.assertEqual(arms[:4], ['direct', 'full', 'full', 'direct'])
        self.assertEqual([n for n in (self.root / 'home/results/planned.txt').read_text().split() if n not in names], [])
        ran = self.read('ran').splitlines()
        self.assertFalse([line for line in ran if 'Outbox.Comparisons' in line], 'the framework phase does not belong to step 4')
        self.assertTrue(all(('--path direct' in line) == ('direct' in line.split('--output')[1]) for line in ran), ran)
        self.assertEqual(sum('--plant-delay-ms 35' in line for line in ran), 1)
        self.assertEqual(sum('--plant-stall-ms 1500' in line for line in ran), 1)
        self.assertEqual(sum('--seed-rows' in line and '--cleanup 1' in line for line in ran), 1)
        # The edge runs (A14, C14): the poll of 1 s, and pairs whose full arm has the EF Core inbox.
        self.assertTrue(all(('--poll-ms 1000' in line) == ('sparse-poll1' in line) for line in ran), ran)
        self.assertTrue(any('--poll-ms 1000' in line for line in ran), ran)
        self.assertTrue(all(('--inbox ef ' in line) == ('/ef-' in line and '-full' in line) for line in ran), ran)
        self.assertTrue(any('--inbox ef ' in line for line in ran), ran)
        self.assertIn('Verdict of series-sparse', (self.root / 'home/results/summary.md').read_text())

    def full_step4(self, **env):
        # The quiet check of a full run looks for build processes and load of others; neither belongs to this test.
        (self.stubs / 'pgrep').write_text('#!/bin/sh\nexit 1\n')
        (self.stubs / 'pgrep').chmod(0o755)
        code, text = self.finish(self.start(mode='--step4', QR_MAX_BUSY_PERCENT='100', **env), timeout=600)
        return code, text, (self.root / 'home/results/summary.md').read_text()

    def test_a_full_step_4_session_that_passes_exits_0(self):
        code, text, summary = self.full_step4()
        self.assertEqual(code, 0, text + summary)
        self.assertIn('ms extra: **pass**', summary)

    def test_a_full_step_4_session_with_a_failed_verdict_exits_8(self):
        code, text, summary = self.full_step4(STUB_EXTRA_MS='50')
        self.assertEqual(code, 8, text)
        self.assertIn('Verdict of series-sparse: **fail**', summary)
        self.assertNotIn('did not finish', summary)
        self.assertIn('soak.json', self.read('ran'))
        self.assertEqual(json.loads((self.root / 'home/results/session.json').read_text())['exitCode'], 8)

    def test_controls_that_do_not_pass_stop_a_full_session_before_the_series(self):
        code, text, summary = self.full_step4(STUB_BLIND='1')
        self.assertEqual(code, 8, text)
        self.assertIn('planted-sparse fail', text)
        self.assertIn('did not finish', summary)
        self.assertNotIn('series-', self.read('ran'))

    def test_a_smoke_run_that_works_exits_0_and_cleans_an_own_leftover(self):
        home = self.root / 'home'
        (home / '.cache').mkdir(parents=True)
        (home / '.cache' / 'outbox-quiet-run.lock').write_text('old-token\n')
        (self.stubs / 'state').write_text('qr-lock\told-token\nqr-pg\told-token\n')
        code, text = self.finish(self.start())
        self.assertEqual(code, 0, text)
        # -v: the image of qr-lock declares a volume, which docker rm keeps without it.
        calls = self.read('calls').splitlines()
        self.assertIn('rm -f -v qr-lock qr-pg', calls)
        self.assertIn('rm -f -v qr-lock', calls)
        self.assertFalse([c for c in calls if c.startswith('rm ') and ' -v ' not in c], calls)
        self.assertEqual(self.read('state'), '')
        self.assertEqual(json.loads((home / 'results' / 'session.json').read_text())['exitCode'], 0)
        ran = self.read('ran')
        e2e = [line for line in ran.splitlines() if 'Outbox.EndToEnd.dll' in line]
        self.assertTrue(e2e and all('--separate-connection 1' in line for line in e2e))
        self.assertEqual(sum('--poll-ms 1000' in line for line in e2e), 1)
        summary = (home / 'results' / 'summary.md').read_text()
        self.assertNotIn('- r1-w7-broker-control: exit', summary)
        self.assertRegex((home / 'results' / 'runs.tsv').read_text(), r'\tr1-w7-broker-control\tw7\tbroker-control\t0\t')
        samples = (home / 'results' / 'stat-samples.tsv').read_text().splitlines()
        self.assertGreater(len(samples), 1)
        last_run = (home / 'results' / 'runs.tsv').read_text().splitlines()[-1].split('\t')
        self.assertGreaterEqual(samples[-1].split('\t')[0], last_run[6], 'the end of the last run lies in no interval')

    def test_a_second_home_is_refused_and_harms_nothing(self):
        first = self.start(home='one', STUB_HANG='counters')
        self.wait_for('hanging')
        state = self.read('state')
        self.assertIn('qr-lock', state)
        code, text = self.finish(self.start(home='two'))
        self.assertEqual(code, 3, text)
        self.assertIn('docker rm -f -v qr-lock', text)
        self.assertEqual(self.read('state'), state)
        self.assertNotIn('down', self.read('calls').split('ps -a')[-1])
        child = int(self.read('child.pid'))
        os.killpg(first.pid, signal.SIGINT)
        code, text = self.finish(first)
        self.assertEqual(code, 130, text)
        self.assertFalse(alive(child))
        self.assertEqual(self.read('state'), '')

    def test_interrupt_at_start_up(self):
        self.interrupt_while_hanging(STUB_DOCKER_HANG='up')

    def test_interrupt_in_the_build(self):
        self.interrupt_while_hanging(STUB_HANG='build')

    def test_interrupt_after_docker_create_made_the_lock_leaves_no_lock(self):
        self.interrupt_while_hanging(STUB_DOCKER_HANG='create')

    def test_a_lock_that_the_daemon_makes_after_the_interrupt_is_removed_too(self):
        self.interrupt_while_hanging(STUB_DOCKER_HANG='create-late')
        self.assertIn('rm -f -v qr-lock', self.read('calls').splitlines())

    def test_interrupt_during_a_step_under_timeout_ends_its_command(self):
        # GNU timeout without --foreground leaves the group of the step, so the docker child would live on.
        self.interrupt_while_hanging(STUB_EXEC_HANG='CHECKPOINT')

    def test_interrupt_during_a_framework_process_ends_it_and_its_children(self):
        self.interrupt_while_hanging(STUB_HANG='r1-w6-broker')

    def test_a_framework_process_that_hangs_is_ended_with_124_and_the_session_goes_on(self):
        code, text = self.finish(self.start(STUB_HANG='r1-w6-producer', QR_FW_LIMIT_SECONDS='2'))
        self.assertEqual(code, 6, text)
        runs = {r['name']: r for r in csv.DictReader((self.root / 'home' / 'results' / 'runs.tsv').read_text().splitlines(), delimiter='\t')}
        self.assertEqual(runs['r1-w6-producer']['exit'], '124')
        self.assertEqual(runs['r2-w6-producer']['exit'], '0')
        self.assertFalse(alive(int(self.read('child.pid'))), 'a child of the ended process still runs')

    def test_a_hanging_postgres_stops_with_4_within_the_wait(self):
        started = time.time()
        code, text = self.finish(self.start(STUB_EXEC_HANG='SELECT 1', QR_WAIT_SECONDS='3'))
        self.assertEqual(code, 4, text)
        self.assertLess(time.time() - started, 40)
        self.assertEqual(self.read('state'), '')

    def test_a_failing_docker_ps_is_a_problem_of_the_quiet_check_and_a_note_on_each_run(self):
        code, text = self.finish(self.start(home='full', mode='', STUB_PS_FAIL='1'))
        self.assertEqual(code, 3, text)
        self.assertIn('docker ps failed', text)
        code, text = self.finish(self.start(STUB_PS_FAIL='1'))
        self.assertEqual(code, 0, text)
        runs = list(csv.DictReader((self.root / 'home' / 'results' / 'runs.tsv').read_text().splitlines(), delimiter='\t'))
        measured = [r for r in runs if r['phase'] not in ('counters', 'facts') and r['exit'] == '0']
        self.assertTrue(measured and all('docker ps failed before' in r['notes'] for r in measured))

    def test_a_leftover_harness_process_stops_a_full_run_and_is_named(self):
        leftover = subprocess.Popen(['bash', '-c', 'exec -a "dotnet /x/Outbox.EndToEnd.dll" /bin/sleep 60'])
        try:
            time.sleep(0.3)
            code, text = self.finish(self.start(mode=''))
            self.assertEqual(code, 3, text)
            self.assertRegex(text, rf'process ids [0-9 ]*\b{leftover.pid}\b')
        finally:
            leftover.kill()
            leftover.wait()

    def test_no_failure_of_this_librarys_broker_row_is_excused(self):
        for name, env in (('reset', dict(STUB_RESET_FAIL_AT='5')), ('other', dict(STUB_W7_ERROR='1')),
                          ('build', dict(STUB_BUILD_FAIL='7.4.3'))):
            (self.stubs / 'drops').unlink(missing_ok=True)
            code, text = self.finish(self.start(home=name, **env))
            self.assertEqual(code, 6, f'{name}: {text}')
            results = self.root / name / 'results'
            runs = {r['name']: r for r in csv.DictReader((results / 'runs.tsv').read_text().splitlines(), delimiter='\t')}
            self.assertEqual(runs['r1-w7-broker-control']['exit'], dict(reset='reset-failed', other='134', build='build-failed')[name])
            self.assertIn('\n- r1-w7-broker-control: ', (results / 'summary.md').read_text(), name)

    def test_failed_facts_count(self):
        code, text = self.finish(self.start(STUB_DOCKER_FAIL='pg_test_fsync,pg_settings'))
        self.assertEqual(code, 6, text)
        part = (self.root / 'home' / 'results' / 'summary.md').read_text().split('## Failed or disturbed')[1]
        self.assertIn('pg_test_fsync: failed', part)
        self.assertIn('postgres-settings: failed', part)

    def test_session_json_keeps_the_final_exit_code(self):
        # Every report is damaged: only the summary finds it, after session.json was first written.
        code, text = self.finish(self.start(STUB_E2E_DAMAGED='1'))
        self.assertEqual(code, 6, text)
        self.assertEqual(json.loads((self.root / 'home' / 'results' / 'session.json').read_text())['exitCode'], 6)

    def test_the_run_cut_short_is_recorded_and_not_called_missing(self):
        self.interrupt_while_hanging(STUB_HANG='e2e')
        results = self.root / 'home' / 'results'
        pilot = [line.split('\t') for line in (results / 'runs.tsv').read_text().splitlines() if line.startswith('pilot\t')]
        self.assertEqual([line[4] for line in pilot], ['130'])
        summary = (results / 'summary.md').read_text()
        self.assertNotIn('pilot: planned, did not take place', summary)
        self.assertIn('control-upfront-ids: planned, did not take place', summary)

    def test_a_second_ctrl_c_during_the_removal_is_ignored(self):
        proc = self.start(STUB_DOCKER_HANG='down')
        self.wait_for('hanging')
        os.killpg(proc.pid, signal.SIGINT)
        code, text = self.finish(proc)
        self.assertNotEqual(code, 130, text)
        self.assertIn('down-done', self.read('calls'))
        self.assertEqual(self.read('state'), '')

    def test_docker_that_does_not_answer_stops_with_2(self):
        code, text = self.finish(self.start(STUB_DOCKER_INFO='1'))
        self.assertEqual(code, 2)
        self.assertIn('Docker does not answer', text)

    def test_postgres_or_the_rabbitmq_login_not_ready_stops_with_4(self):
        for fail in ('SELECT 1', 'authenticate_user'):
            code, text = self.finish(self.start(home=fail.replace(' ', ''), STUB_DOCKER_FAIL=fail, QR_WAIT_SECONDS='2'))
            self.assertEqual(code, 4, text)
            self.assertEqual(self.read('state'), '')

    def test_failed_resets_and_checkpoints_are_recorded_and_the_session_goes_on(self):
        code, text = self.finish(self.start(STUB_DOCKER_FAIL='add_vhost,CHECKPOINT'))
        self.assertEqual(code, 6, text)
        runs = list(csv.DictReader((self.root / 'home' / 'results' / 'runs.tsv').read_text().splitlines(), delimiter='\t'))
        frameworks = [r for r in runs if r['phase'] == 'frameworks']
        self.assertTrue(frameworks and all(r['exit'] == 'reset-failed' for r in frameworks))
        self.assertTrue(all('CHECKPOINT' in r['notes'] for r in runs if r['phase'] not in ('frameworks', 'counters', 'facts')))
        self.assertNotIn('Comparisons.dll', self.read('ran'))

    def test_a_failed_list_of_vhosts_is_a_failed_reset(self):
        # add_vhost on the old vhost succeeds and keeps its queues, so the list must not read as "no vhost".
        code, text = self.finish(self.start(STUB_DOCKER_FAIL='list_vhosts'))
        self.assertEqual(code, 6, text)
        runs = list(csv.DictReader((self.root / 'home' / 'results' / 'runs.tsv').read_text().splitlines(), delimiter='\t'))
        frameworks = [r for r in runs if r['phase'] == 'frameworks']
        self.assertTrue(frameworks and all(r['exit'] == 'reset-failed' for r in frameworks))
        self.assertNotIn('Comparisons.dll', self.read('ran'))

    def test_a_failed_run_ends_the_session_with_6(self):
        code, text = self.finish(self.start(STUB_E2E_EXIT='1'))
        self.assertEqual(code, 6, text)

    def test_the_hang_plan_names_both_durations_and_both_layouts(self):
        code, text = self.finish(self.start(mode='--hang', extra=['--plan']))
        self.assertEqual(code, 0, text)
        for token in ('600 s', '960 s', 'single', 'split', '100 ms', '15 minutes'):
            self.assertIn(token, text)
        self.assertIn('End-to-end runs: 4.', text)
        plan_full = subprocess.run(['bash', str(HERE / 'full-benchmark.sh'), '--plan'], capture_output=True, text=True)
        self.assertEqual(plan_full.returncode, 0, plan_full.stderr)
        self.assertIn('== hang', plan_full.stdout)

    def test_a_hang_smoke_run_runs_both_durations_and_both_layouts(self):
        code, text = self.finish(self.start(mode='--hang', extra=['--smoke']), timeout=180)
        self.assertEqual(code, 0, text)
        names = [line.split('\t')[1] for line in (self.root / 'home/results/runs.tsv').read_text().splitlines()[1:]]
        self.assertEqual([n for n in names if n.startswith('hang-')],
                         ['hang-10m-single', 'hang-10m-split', 'hang-16m-single', 'hang-16m-split'])
        ran = [line for line in self.read('ran').splitlines() if 'Outbox.EndToEnd.dll' in line]
        self.assertEqual(len(ran), 4)
        self.assertTrue(all('--destination-timeout-ms 1000' in line for line in ran), ran)
        self.assertTrue(all('--hang-node qr-r3' in line for line in ran), ran)
        self.assertEqual(sum('--outbox-layout single' in line for line in ran), 2)
        self.assertEqual(sum('--outbox-layout split' in line for line in ran), 2)
        summary = (self.root / 'home/results/summary.md').read_text()
        self.assertIn('## Long-hang isolation checks (step 6.6)', summary)

    def test_full_hang_exit_codes_on_shared_host(self):
        (self.stubs / 'pgrep').write_text('#!/bin/sh\nexit 1\n')
        (self.stubs / 'pgrep').chmod(0o755)
        # Shared host: correctness passes even with high latency or host steal, leaving 100 ms undecided -> exit 0.
        code, text = self.finish(self.start(home='shared-ok', mode='--hang', QR_SHARED_HOST='1', STUB_HANG_P99='180.0'), timeout=180)
        self.assertEqual(code, 0, text)
        shared_summary = (self.root / 'shared-ok/results/summary.md').read_text()
        self.assertIn('| **pass** | **undecided** |', shared_summary)
        # Shared host: correctness failure still exits 8.
        code, text = self.finish(self.start(home='shared-fail', mode='--hang', QR_SHARED_HOST='1', STUB_HANG_RETRIED='1'), timeout=180)
        self.assertEqual(code, 8, text)
        self.assertIn('correctness fail', (self.root / 'shared-fail/results/summary.md').read_text())

    def test_shared_host_is_refused_outside_hang(self):
        for mode in ('--step4', ''):
            with self.subTest(mode=mode or 'default'):
                code, text = self.finish(self.start(home='bad-shared-' + (mode.lstrip('-') or 'def'),
                                                    mode=mode, extra=['--plan'], QR_SHARED_HOST='1'))
                self.assertEqual(code, 2, text)
                self.assertIn('QR_SHARED_HOST is only supported with --hang', text)


def hang_report(planned_s=600, actual_s=600.2, entry_p99=12.5, wait_p99=4.0, first10_oldest=1350.0,
                active=True, connections=2, healthy_paused=False, hanging_paused=True, paused_at_end=(),
                retried_db=0, retried_metric=0, dead_db=0, dead_metric=0, paused_before=100,
                hanging_paused_before=None, first_round=None, second_round=0,
                put_off_before_heal=None, put_off_hanging=105, put_off_healthy=0,
                pause_starts_healthy=0, hanging_count=100, hanging_during=100, dropped=0,
                backlog_recovery_s=5.0, recovery_s=15.0, layout='single', rate=500,
                payload_bytes=8192, broker='rabbitmq', rabbit_queue='quorum', separate_connection=True):
    healthy_dest, hanging_dest = 'queue q', 'queue q-hang'
    if hanging_paused_before is None:
        hanging_paused_before = paused_before
    if first_round is None:
        first_round = max(0, hanging_paused_before - second_round)
    if put_off_before_heal is None:
        put_off_before_heal = hanging_paused_before + second_round
    put_off = {hanging_dest: put_off_hanging}
    if put_off_healthy:
        put_off[healthy_dest] = put_off_healthy
    pause_starts = {hanging_dest: 1}
    if pause_starts_healthy:
        pause_starts[healthy_dest] = pause_starts_healthy
    return dict(
        startedAtUtc=START.isoformat(), measurementWindowSeconds=planned_s + 40,
        broker=broker, rabbitQueue=rabbit_queue, separateConnection=separate_connection,
        offeredMessagesPerSecond=rate, encodedBodyBytes=payload_bytes,
        admittedMessages=1000, droppedBeforeCommit=dropped, eventIds='admitted',
        outboxLayout=layout,
        postgresDisk=dict(otherClients=0, otherDatabaseWrites=0),
        isolation=dict(
            active=active, destinationTimeoutMs=1000, publisherType='RabbitMqConnectingPublisher',
            connectionsOpened=connections, healthyDestination=healthy_dest, hangingDestination=hanging_dest,
            pausedDestinationsSeen=[hanging_dest] + ([healthy_dest] if healthy_paused else []),
            healthyDestinationEverPaused=healthy_paused, hangingDestinationPaused=hanging_paused,
            pausedDestinationsAtEnd=list(paused_at_end),
            pauseStartsByDestination=pause_starts,
            messagesPutOffByDestination=put_off,
            earlyClaimsByResult=dict(no_answer=5, confirmed=2, empty=1),
            pathsReplacedByPath=dict(channel=1),
            messagesRetried=retried_metric, messagesFailedPermanently=dead_metric,
            publisherOutages=0, peakMessagesPausedGauge=paused_before,
            retriedRowsAtEnd=retried_db, deadLettersAtEnd=dead_db,
        ),
        hang=dict(
            hangSharePercent=10, hangNode='qr-r3', hangAfterSeconds=10, plannedHangSeconds=planned_s,
            hangStartedAtMs=10_000.0, hangEndedAtMs=(10 + actual_s) * 1000.0, actualHangSeconds=actual_s,
            nodeReturnedAtMs=(12 + actual_s) * 1000.0, pauseEndedAtMs=(18 + actual_s) * 1000.0,
            healthyCount=900, hangingCount=hanging_count,
            healthyDuringHangCount=850, hangingDuringHangCount=hanging_during,
            healthyDuplicates=0, hangingDuplicates=4,
            healthyFirst10s=dict(samples=50, oldestCommitToHandlerMs=first10_oldest,
                                 oldestScheduledToBusinessCommitMs=(None if first10_oldest is None else first10_oldest + 2.0),
                                 commitToHandlerMs=dict(p99=first10_oldest, max=first10_oldest)),
            healthyDuringHang=dict(samples=850,
                                   commitToHandlerMs=dict(p50=3.0, p95=8.0, p99=entry_p99, p999=entry_p99 * 2, max=first10_oldest),
                                   scheduledToProducerCommitMs=dict(p99=wait_p99),
                                   scheduledToBusinessCommitMs=dict(mean=5.0, p99=entry_p99 + wait_p99)),
            healthyAfterFirst10s=dict(samples=800, commitToHandlerMs=dict(p99=8.0, max=25.0)),
            beforeHeal=dict(pausedRows=paused_before, hangingPausedRows=hanging_paused_before,
                            firstRoundRows=first_round, secondRoundRows=second_round,
                            hangingPutOffsBeforeHeal=put_off_before_heal,
                            repeatedPutOffsBeforeHeal=max(0, put_off_before_heal - hanging_paused_before),
                            retriedRows=retried_db, deadLetters=dead_db, healthyPendingRows=0),
            recovery=dict(backlogCount=hanging_during,
                          lastBacklogBusinessCommitAtMs=(None if backlog_recovery_s is None else (10 + actual_s + backlog_recovery_s) * 1000.0),
                          lastBacklogAcknowledgedAtMs=(None if backlog_recovery_s is None else (10 + actual_s + backlog_recovery_s + 0.1) * 1000.0),
                          toLastBacklogBusinessCommitSeconds=backlog_recovery_s,
                          toLastBacklogAcknowledgementSeconds=(None if backlog_recovery_s is None else backlog_recovery_s + 0.1),
                          lastHangingBusinessCommitAtMs=(10 + actual_s + recovery_s) * 1000.0,
                          lastHangingAcknowledgedAtMs=(10 + actual_s + recovery_s + 0.1) * 1000.0,
                          toLastBusinessCommitSeconds=recovery_s,
                          toLastAcknowledgementSeconds=recovery_s + 0.1),
        ),
    )


class HangVerdicts(unittest.TestCase):
    """Step 6.6 judgements: correctness on any host, 100 ms limit only on a quiet host at the full acceptance profile."""

    def make_found(self, report, void=(), uncovered=(), name='hang-10m-single'):
        return dict(name=name, run=dict(phase='hang', name=name, exit='0'),
                    report=report, results=None, figures=None, limits=[], reasons=list(void),
                    void=list(void), uncovered=list(uncovered), error=None)

    def test_clean_ten_minute_hang_passes_both_correctness_and_latency(self):
        corr, lat, text = q.hang_verdict(self.make_found(hang_report()), quiet_warnings=())
        self.assertEqual((corr, lat), ('pass', 'pass'), text)

    def test_shared_or_disturbed_host_decides_correctness_and_leaves_100ms_undecided(self):
        corr, lat, text = q.hang_verdict(self.make_found(hang_report(entry_p99=180.0), void=['steal 2.50%']), quiet_warnings=())
        self.assertEqual((corr, lat), ('pass', 'undecided'), text)
        corr2, lat2, text2 = q.hang_verdict(self.make_found(hang_report(entry_p99=180.0)),
                                            quiet_warnings=['CPUs were 15% busy'])
        self.assertEqual((corr2, lat2), ('pass', 'undecided'), text2)

    def test_ten_minute_hang_at_or_above_100ms_fails_latency_on_quiet_host(self):
        for p99 in (100.0, 145.2):
            corr, lat, text = q.hang_verdict(self.make_found(hang_report(entry_p99=p99)), quiet_warnings=())
            self.assertEqual((corr, lat), ('pass', 'fail'), text)

    def test_full_profile_rejects_low_rate_short_hang_wrong_layout_and_missing_wsl_preflight(self):
        # 10/s cannot pass the 500/s acceptance gate even on a quiet host.
        corr, lat, text = q.hang_verdict(self.make_found(hang_report(rate=10)), quiet_warnings=())
        self.assertEqual((corr, lat), ('pass', 'undecided'), text)
        self.assertIn('500/s', text)

        # 20 s actual hang cannot pass a full 10-minute check.
        corr, lat, text = q.hang_verdict(self.make_found(hang_report(planned_s=20, actual_s=20.2)), quiet_warnings=())
        self.assertEqual((corr, lat), ('fail', 'undecided'), text)
        self.assertIn('600 s', text)

        # Wrong layout for canonical case name fails correctness.
        corr, _, text = q.hang_verdict(self.make_found(hang_report(layout='split'), name='hang-10m-single'), quiet_warnings=())
        self.assertEqual(corr, 'fail', text)
        self.assertIn('outboxLayout', text)

        # Wrong payload size cannot pass 100 ms acceptance gate.
        corr, lat, text = q.hang_verdict(self.make_found(hang_report(payload_bytes=512)), quiet_warnings=())
        self.assertEqual((corr, lat), ('pass', 'undecided'), text)
        self.assertIn('8192 B', text)

        # WSL2 without preflight.txt leaves 100 ms undecided.
        corr, lat, text = q.hang_verdict(self.make_found(hang_report()), quiet_warnings=(), wsl=True, has_preflight=False)
        self.assertEqual((corr, lat), ('pass', 'undecided'), text)
        self.assertIn('preflight.txt', text)

    def test_correctness_violations_fail_even_on_shared_host(self):
        cases = (
            dict(active=False),
            dict(connections=1),
            dict(healthy_paused=True),
            dict(pause_starts_healthy=1),
            dict(hanging_paused=False),
            dict(paused_at_end=['queue q-hang']),
            dict(retried_db=1),
            dict(retried_metric=1),
            dict(dead_db=1),
            dict(dead_metric=1),
            dict(paused_before=0),
            dict(put_off_healthy=1),
            dict(dropped=2),
            dict(first10_oldest=None),
            dict(backlog_recovery_s=None),
            dict(broker='kafka'),
            dict(rabbit_queue='classic'),
            dict(separate_connection=False),
        )
        for overrides in cases:
            with self.subTest(overrides=overrides):
                corr, _, text = q.hang_verdict(self.make_found(hang_report(**overrides), void=['steal 2.00%']),
                                               quiet_warnings=['busy'])
                self.assertEqual(corr, 'fail', text)

    def test_over_fifteen_minute_hang_requires_pre_heal_same_row_second_round(self):
        # No second-round rows at all fails.
        without = hang_report(planned_s=960, actual_s=960.5, first_round=100, second_round=0,
                              put_off_before_heal=100, put_off_hanging=108, hanging_during=100)
        corr, _, text = q.hang_verdict(self.make_found(without, name='hang-16m-single'), quiet_warnings=())
        self.assertEqual(corr, 'fail', text)
        self.assertIn('second round', text)

        # Regression: 1-hour deadline on FIRST put-off (0 first-round rows, 100 first-time put-offs before heal)
        # plus 8 post-heal first-time put-offs (total 108 > 100) MUST still fail!
        one_hour_first_put_off = hang_report(planned_s=960, actual_s=960.5, paused_before=100, hanging_paused_before=100,
                                             first_round=0, second_round=100, put_off_before_heal=100, put_off_hanging=108,
                                             hanging_during=100)
        corr, _, text = q.hang_verdict(self.make_found(one_hour_first_put_off, name='hang-16m-single'), quiet_warnings=())
        self.assertEqual(corr, 'fail', text)
        self.assertIn('15-minute first put-off', text)
        self.assertIn('second put-off of the same row', text)

        # Valid second round: both first-round and second-round rows present, and pre-heal put-offs > distinct paused rows.
        with_second = hang_report(planned_s=960, actual_s=960.5, paused_before=100, hanging_paused_before=100,
                                  first_round=75, second_round=25, put_off_before_heal=125, put_off_hanging=130,
                                  hanging_during=100)
        corr, lat, text = q.hang_verdict(self.make_found(with_second, name='hang-16m-single'), quiet_warnings=())
        self.assertEqual(corr, 'pass', text)
        self.assertEqual(lat, 'not-gated')

    def test_summary_exit_codes_for_quiet_shared_missing_cases_and_wsl_preflight(self):
        def run_case(entry_p99=12.5, steal=0, quiet_warnings=(), retried=0, rate=500,
                     cases=('hang-10m-single', 'hang-10m-split', 'hang-16m-single', 'hang-16m-split'),
                     machine='x, not WSL, y', write_preflight=True):
            with tempfile.TemporaryDirectory() as tmp:
                folder = Path(tmp)
                (folder / 'e2e').mkdir()
                if write_preflight:
                    (folder / 'preflight.txt').write_text('preflight ok\n')
                t0, t1 = START, START + timedelta(seconds=20)
                (folder / 'stat-samples.tsv').write_text(
                    f'{t0:%Y-%m-%dT%H:%M:%SZ}\t{stat(0, 1000, 0)}\n'
                    f'{t1:%Y-%m-%dT%H:%M:%SZ}\t{stat(100, 1900 - steal, steal)}\n')
                s0, s1 = f'{t0:%Y-%m-%dT%H:%M:%SZ}', f'{t1:%Y-%m-%dT%H:%M:%SZ}'
                rows = []
                for name in cases:
                    layout = 'split' if name.endswith('-split') else 'single'
                    is_16m = '-16m-' in name
                    rep = hang_report(
                        planned_s=960 if is_16m else 600, actual_s=960.5 if is_16m else 600.2,
                        entry_p99=entry_p99, layout=layout, rate=rate,
                        first_round=80 if is_16m else 100, second_round=20 if is_16m else 0,
                        put_off_before_heal=120 if is_16m else 100, put_off_hanging=125 if is_16m else 105,
                        hanging_during=100, retried_db=retried, retried_metric=retried)
                    (folder / f'e2e/{name}.json').write_text(json.dumps(dict(report=rep, results=None)))
                    rows.append(row(phase='hang', name=name, exit=0, started=s0, ended=s1,
                                    stat_before=stat(0, 1000, 0), stat_after=stat(100, 1900 - steal, steal),
                                    report=f'e2e/{name}.json', log=f'e2e/{name}.log'))
                write_summary_folder(folder, rows, dict(mode='hang full', machine=machine, exitCode=0,
                                                        quietWarnings=list(quiet_warnings)))
                code = q.main(['quiet_run.py', 'summary', str(folder)])
                return code, (folder / 'summary.md').read_text()

        # Quiet host, full 4-case 500/s session: pass -> exit 0.
        code, text = run_case(entry_p99=12.5, steal=0)
        self.assertEqual(code, 0, text)
        self.assertIn('| **pass** | **pass** |', text)
        self.assertIn('| **pass** | **not-gated** |', text)

        # Missing 3 of the 4 cases -> exit 4 with missing cases listed.
        code, text = run_case(cases=('hang-10m-single',))
        self.assertEqual(code, 4, text)
        for missing in ('verdict of hang-10m-split: missing', 'verdict of hang-16m-single: missing',
                        'verdict of hang-16m-split: missing'):
            self.assertIn(missing, text)

        # Quiet host at 10/s -> undecided -> exit 4.
        code, text = run_case(rate=10)
        self.assertEqual(code, 4, text)
        self.assertIn('500/s acceptance workload', text)

        # WSL2 without preflight.txt -> undecided -> exit 4; with preflight.txt -> exit 0.
        code, text = run_case(machine='x, WSL2 Ubuntu, y', write_preflight=False)
        self.assertEqual(code, 4, text)
        self.assertIn('preflight.txt', text)
        code, text = run_case(machine='x, WSL2 Ubuntu, y', write_preflight=True)
        self.assertEqual(code, 0, text)

        code, text = run_case(entry_p99=120.0, steal=0)
        self.assertEqual(code, 4, text)
        self.assertIn('100ms fail', text)

        code, text = run_case(entry_p99=12.5, steal=50)
        self.assertEqual(code, 4, text)
        self.assertIn('100ms undecided', text)

        # Shared host at 10/s with all 4 cases passing correctness -> exit 0 (100 ms undecided).
        code, text = run_case(entry_p99=180.0, steal=50, rate=10,
                              quiet_warnings=['shared host (QR_SHARED_HOST=1): correctness is judged here'])
        self.assertEqual(code, 0, text)
        self.assertIn('| **pass** | **undecided** |', text)

        # Shared host with correctness failure -> exit 4.
        code, text = run_case(entry_p99=12.5, steal=50, rate=10, retried=1,
                              quiet_warnings=['shared host (QR_SHARED_HOST=1): correctness is judged here'])
        self.assertEqual(code, 4, text)
        self.assertIn('correctness fail', text)


if __name__ == '__main__':
    unittest.main()
