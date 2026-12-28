"""python3 -m unittest benchmarks/test_quiet_run.py, or from benchmarks/: python3 -m unittest test_quiet_run"""
import json
import sys
import tempfile
import unittest
from datetime import datetime, timedelta, timezone
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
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


def run(seconds=120, rate=10, entry=5.0, wait=2.0, slow=None, dropped=0, id_age_ms=0):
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
    return report, results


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
        _, failed = q.judge_run(*run(), sparse=False)
        self.assertEqual(failed, [])

    def test_commit_to_handler_of_exactly_100_fails_and_wait_of_exactly_100_holds(self):
        _, failed = q.judge_run(*run(entry=100.0), sparse=False)
        self.assertTrue(any('commit to handler' in f for f in failed))
        _, failed = q.judge_run(*run(wait=100.0), sparse=False)
        self.assertEqual(failed, [])
        _, failed = q.judge_run(*run(wait=100.5), sparse=False)
        self.assertTrue(any('wait before commit' in f for f in failed))

    def test_a_slow_half_fails_steady_but_not_sparse(self):
        # 1.5 s slow in the second half: 0.75% of the run, so the p99 of the whole run holds and the half fails.
        report, results = run(seconds=200, slow=(150_000, 151_500, 300.0, 2.0))
        figures, failed = q.judge_run(report, results, sparse=False)
        self.assertLess(figures['entryP99'], 100)
        self.assertTrue(any('second half' in f for f in failed))
        _, failed = q.judge_run(report, results, sparse=True)
        self.assertEqual(failed, [])

    def test_dropped_events_fail(self):
        _, failed = q.judge_run(*run(dropped=3), sparse=False)
        self.assertIn('3 dropped', failed)

    def test_old_ids_are_found(self):
        self.assertEqual(q.old_ids(*run()), 0)
        self.assertEqual(q.old_ids(*run(id_age_ms=20_000)), 1)


class Pilot(unittest.TestCase):
    def test_a_checkpoint_that_breaks_the_limit(self):
        report, results = run(seconds=600, slow=(330_000, 350_000, 250.0, 2.0))
        log = q.checkpoints(server_log((START + timedelta(seconds=300), START + timedelta(seconds=570), 'time')))
        verdict, _, rows = q.pilot_verdict(report, results, log)
        self.assertEqual(verdict, 'breaks')
        self.assertEqual(len(rows), 10)
        self.assertTrue(rows[5]['checkpoint'] and not rows[0]['checkpoint'])

    def test_a_checkpoint_that_holds(self):
        report, results = run(seconds=600)
        log = q.checkpoints(server_log((START + timedelta(seconds=300), START + timedelta(seconds=570), 'time')))
        self.assertEqual(q.pilot_verdict(report, results, log)[0], 'holds')

    def test_slow_windows_without_a_checkpoint_do_not_count_as_a_checkpoint_verdict(self):
        report, results = run(seconds=600, slow=(30_000, 50_000, 250.0, 2.0))
        log = q.checkpoints(server_log((START + timedelta(seconds=300), START + timedelta(seconds=570), 'time')))
        self.assertEqual(q.pilot_verdict(report, results, log)[0], 'holds')

    def test_no_whole_checkpoint_is_undecided(self):
        report, results = run(seconds=600)
        unfinished = q.checkpoints(server_log((START + timedelta(seconds=500), START + timedelta(seconds=770), 'time')))
        forced = q.checkpoints(server_log((START + timedelta(seconds=100), START + timedelta(seconds=101), 'immediate force wait')))
        self.assertEqual(q.pilot_verdict(report, results, unfinished)[0], 'undecided')
        self.assertEqual(q.pilot_verdict(report, results, forced)[0], 'undecided')


class Summary(unittest.TestCase):
    def test_summary_lists_every_failure(self):
        with tempfile.TemporaryDirectory() as directory:
            folder = Path(directory)
            (folder / 'facts').mkdir()
            (folder / 'facts' / 'pg_test_fsync.txt').write_text(FSYNC)
            (folder / 'e2e').mkdir()
            report, results = run(seconds=600, slow=(330_000, 350_000, 250.0, 2.0))
            (folder / 'e2e' / 'pilot.json').write_text(json.dumps(dict(report=report, results=results)))
            (folder / 'e2e' / 'steady-1.log').write_text('Unhandled exception. System.InvalidOperationException: boom\n')
            (folder / 'pg.log').write_text(server_log((START + timedelta(seconds=300), START + timedelta(seconds=570), 'time')))
            for build, mps in (('w6', 100.0), ('w7', 110.0)):
                lane = folder / 'frameworks' / f'r1-{build}-producer'
                lane.mkdir(parents=True)
                (lane / 'samples.json').write_text(json.dumps([dict(Library='PrinczArray', PayloadBytes=512, BatchSize=1,
                                                                    MessagesPerSecond=mps, MeanMilliseconds=1.0)]))
                (lane / 'environment.json').write_text(json.dumps(dict(loadedFrameworks=dict(Wolverine=build))))
            stat = 'cpu  100 0 100 700 0 0 0 0 0 0'
            rows = ['phase\tname\tbuild\tlane\texit\tstat_before\tstat_after\treport\tlog\trows',
                    f'pilot\tpilot\t\t\t0\t{stat}\tcpu  200 0 200 1500 0 0 0 100 0 0\te2e/pilot.json\te2e/pilot.log\t',
                    f'steady\tsteady-1\t\t\t1\t{stat}\t{stat}\te2e/steady-1.json\te2e/steady-1.log\t',
                    f'frameworks\tr1-w6-producer\tw6\tproducer\t0\t\t\tframeworks/r1-w6-producer\tx.log\tPrinczArray,CAP',
                    f'frameworks\tr1-w7-producer\tw7\tproducer\t0\t\t\tframeworks/r1-w7-producer\tx.log\tPrinczArray']
            (folder / 'runs.tsv').write_text('\n'.join(rows) + '\n')
            (folder / 'session.json').write_text(json.dumps(dict(mode='full', machine='test box')))
            text = q.summary(folder).read_text()
            self.assertIn('Verdict: **breaks**', text)
            self.assertIn('steady-1: failed, exit 1: Unhandled exception', text)
            self.assertIn('pilot: disturbed, steal 9.09%', text)
            self.assertIn('row CAP has no sample', text)
            self.assertIn('Control drift', text)
            self.assertIn('1.100', text)
            self.assertIn('not measured here', text)
            self.assertIn('`fdatasync                          1467.726', text)


if __name__ == '__main__':
    unittest.main()
