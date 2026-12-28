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
        # drops_at = {second: dropped}; the harness's stall.timeline has one line per second of the run.
        report['stall'] = dict(timeline=[dict(second=i, dropped=(drops_at or {}).get(i, 0)) for i in range(seconds)])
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

    def test_a_growing_backlog_fails_also_the_sparse_cell(self):
        report, results = run()
        report['sustainableScreenReasons'] = ['backlogSlopeSecondHalf: 0.5 > 0.1 msg/s']
        figures, failed = q.judge_run(report, results, sparse=True)
        self.assertTrue(any('backlog grows' in f for f in failed))
        self.assertIn('backlogSlopeSecondHalf: 0.5 > 0.1 msg/s', figures['screenReasons'])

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
        log = q.checkpoints(server_log((START + timedelta(seconds=300), START + timedelta(seconds=570), 'time')))
        self.assertEqual(q.pilot_verdict(report, results, log)[0], 'undecided')

    def test_slow_everywhere_is_not_blamed_on_the_checkpoint(self):
        report, results = run(seconds=720, entry=150.0)
        log = q.checkpoints(server_log((START + timedelta(seconds=280), START + timedelta(seconds=550), 'time')))
        verdict, text, _ = q.pilot_verdict(report, results, log)
        self.assertEqual(verdict, 'missed, also without a checkpoint')
        self.assertIn('0, 1, 2, 3', text)


def framework_run(folder, name, build, version, lane, rows, samples, loaded=None, exit_code=0, npgsql='10.0.3+abc',
                  payloads='512', batches='1,100', expected_samples=1):
    """One framework process in a results folder; samples = [(library, payload, batch, msg/s)]."""
    out = folder / 'frameworks' / name
    out.mkdir(parents=True)
    (out / 'samples.json').write_text(json.dumps([dict(Library=lib, PayloadBytes=p, BatchSize=b, MessagesPerSecond=m,
                                                       MeanMilliseconds=1000 / m) for lib, p, b, m in samples]))
    if exit_code == 0:
        (out / 'environment.json').write_text(json.dumps(dict(loadedFrameworks=dict(Wolverine=f"{loaded or version}+abc",
                                                                                     Npgsql=npgsql))))
    (folder / 'frameworks' / f'{name}.log').write_text('Unhandled exception. System.MissingMethodException: gone\n' if exit_code else '')
    return '\t'.join(['frameworks', name, build, lane, str(exit_code), '', '', f'frameworks/{name}', f'frameworks/{name}.log',
                      rows, version, payloads, batches, str(expected_samples)])


FW_HEADER = 'phase\tname\tbuild\tlane\texit\tstat_before\tstat_after\treport\tlog\trows\tversion\tpayloads\tbatches\tsamples'


class Frameworks(unittest.TestCase):
    def test_a_row_that_crashed_halfway_is_listed_by_cell(self):
        with tempfile.TemporaryDirectory() as directory:
            folder = Path(directory)
            line = framework_run(folder, 'r1-w6-producer', 'w6', '6.59.1', 'producer', 'PrinczArray,CAP,MassTransit',
                                 [('PrinczArray', 512, 1, 500.0), ('PrinczArray', 512, 100, 9000.0), ('CAP', 512, 1, 600.0)],
                                 exit_code=134)
            cells, failed, _ = q.frameworks(folder, list(__import__('csv').DictReader([FW_HEADER, line], delimiter='\t')))
            text = '\n'.join(failed)
            self.assertIn('CAP', text)
            self.assertIn('512 B x 100', text)
            self.assertIn('row MassTransit has no sample', text)
            self.assertNotIn('PrinczArray', text)

    def test_a_wrong_loaded_version_leaves_the_figures_out(self):
        with tempfile.TemporaryDirectory() as directory:
            folder = Path(directory)
            lines = [framework_run(folder, 'r1-w6-producer', 'w6', '6.59.1', 'producer', 'PrinczArray', [('PrinczArray', 512, 1, 500.0)], batches='1'),
                     framework_run(folder, 'r1-w7-producer', 'w7', '7.4.3', 'producer', 'PrinczArray', [('PrinczArray', 512, 1, 600.0)],
                                   loaded='6.59.1', batches='1')]
            cells, failed, _ = q.frameworks(folder, list(__import__('csv').DictReader([FW_HEADER] + lines, delimiter='\t')))
            self.assertTrue(any('r1-w7-producer' in f and '6.59.1' in f and '7.4.3' in f for f in failed))
            self.assertNotIn('w7', cells[('producer', 'PrinczArray', 512, 1)])


class Summary(unittest.TestCase):
    def test_an_unfinished_session_says_so_and_lists_what_did_not_run(self):
        with tempfile.TemporaryDirectory() as directory:
            folder = Path(directory)
            (folder / 'runs.tsv').write_text('phase\tname\tbuild\tlane\texit\n')
            (folder / 'planned.txt').write_text('pilot\nsteady-1\nr1-w6-producer\n')
            (folder / 'session.json').write_text(json.dumps(dict(mode='full', machine='test box', exitCode=4, interrupted=False,
                                                                 lastMessage='the services did not start')))
            text = q.summary(folder).read_text()
            self.assertTrue(text.split('\n', 2)[2].startswith('This session did not finish'))
            self.assertIn('the services did not start', text)
            self.assertIn('steady-1', text.split('## Failed or disturbed')[1])
            self.assertIn('session: it ended with exit 4', text.split('## Failed or disturbed')[1])
            self.assertNotIn('- none', text.split('## Failed or disturbed')[1])

    def test_broker_lane_without_control_and_npgsql_versions_are_named(self):
        with tempfile.TemporaryDirectory() as directory:
            folder = Path(directory)
            lines = [framework_run(folder, 'r1-w6-broker-control', 'w6', '6.59.1', 'broker-control', 'PrinczDispatcher-p16',
                                   [('PrinczDispatcher-p16', 512, 1, 400.0)], batches='1'),
                     framework_run(folder, 'r1-w7-broker-control', 'w7', '7.4.3', 'broker-control', 'PrinczDispatcher-p16', [],
                                   exit_code=134, batches='1'),
                     framework_run(folder, 'r1-w6-broker', 'w6', '6.59.1', 'broker', 'MassTransit', [('MassTransit', 512, 1, 100.0)], batches='1'),
                     framework_run(folder, 'r1-w7-broker', 'w7', '7.4.3', 'broker', 'MassTransit', [('MassTransit', 512, 1, 90.0)],
                                   npgsql='11.0.0+def', batches='1')]
            (folder / 'runs.tsv').write_text('\n'.join([FW_HEADER] + lines) + '\n')
            (folder / 'session.json').write_text(json.dumps(dict(mode='full', machine='test box', exitCode=0)))
            text = q.summary(folder).read_text()
            self.assertIn('no control in the broker lane', text)
            self.assertIn('MassTransit', text.split('no control in the broker lane')[1].split('\n')[0])
            self.assertIn('Npgsql 11.0.0', text)
            self.assertNotIn("rows ran in both builds and are the control", text)
            self.assertIn('classic queues', text)

    def test_steal_that_never_moved_is_not_measurable(self):
        zero = 'cpu  100 0 100 700 0 0 0 0 0 0'
        self.assertEqual(q.steal_text(zero, 'cpu  200 0 200 1500 0 0 0 0 0 0'), 'not measurable here')
        self.assertEqual(q.steal_text(zero, 'cpu  200 0 200 1490 0 0 0 10 0 0'), '1.00%')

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
                (lane / 'environment.json').write_text(json.dumps(dict(loadedFrameworks=dict(Wolverine=dict(w6='6.59.1', w7='7.4.3')[build] + '+x'))))
            stat = 'cpu  100 0 100 700 0 0 0 0 0 0'
            rows = [FW_HEADER,
                    f'pilot\tpilot\t\t\t0\t{stat}\tcpu  200 0 200 1500 0 0 0 100 0 0\te2e/pilot.json\te2e/pilot.log\t\t\t\t\t',
                    f'steady\tsteady-1\t\t\t1\t{stat}\t{stat}\te2e/steady-1.json\te2e/steady-1.log\t\t\t\t\t',
                    f'frameworks\tr1-w6-producer\tw6\tproducer\t0\t\t\tframeworks/r1-w6-producer\tx.log\tPrinczArray,CAP\t6.59.1\t512\t1\t1',
                    f'frameworks\tr1-w7-producer\tw7\tproducer\t0\t\t\tframeworks/r1-w7-producer\tx.log\tPrinczArray\t7.4.3\t512\t1\t1']
            (folder / 'runs.tsv').write_text('\n'.join(rows) + '\n')
            (folder / 'session.json').write_text(json.dumps(dict(mode='full', machine='test box', exitCode=0)))
            text = q.summary(folder).read_text()
            self.assertIn('Verdict: **breaks**', text)
            self.assertIn('steady-1: failed, exit 1: Unhandled exception', text)
            self.assertIn('pilot: disturbed, steal 9.09%', text)
            self.assertIn('row CAP has no sample', text)
            self.assertIn('Control of the producer lane', text)
            self.assertIn('1.100', text)
            self.assertIn('not measured here', text)
            self.assertIn('`fdatasync                          1467.726', text)


if __name__ == '__main__':
    unittest.main()
