"""Shows that every judgement of the comparison turns red, and that the proxy holds back what it says. No container, no process.

    python3 -m unittest -v test_framework_comparison
"""
import contextlib
import io
import socket
import struct
import tempfile
import time
import unittest
from pathlib import Path
from unittest import mock

import framework_comparison as runner
import rules
from amqp_proxy import AmqpProxy, Tags, properties

LEDGER = """\
b 0 a F0 h0
c 0 1000 2000
b 1 b F1 h1
r 1
b 2 c F2 h2
e 2
b 3 d F3 h3
d 4""".splitlines()


def effect(order, fingerprint, headers, handled=5000, message=None):
    return dict(order_id=order, fingerprint=fingerprint, headers=headers, handled=handled, message_id=message or order)


class Effects(unittest.TestCase):
    good = [effect('a', 'F0', 'h0')]

    def kinds(self, effects, orders=('a',)):
        return [(kind, sequence) for kind, sequence, _ in rules.check_effects(rules.read_ledger(LEDGER), set(orders), effects)]

    def test_ledger(self):
        states = {n: e['state'] for n, e in rules.read_ledger(LEDGER).items()}
        # 2 ended with an error and 3 has no end, as after a kill: nobody knows whether they committed.
        self.assertEqual({0: 'committed', 1: 'rolled back', 2: 'unknown', 3: 'unknown', 4: 'dropped'}, states)

    def test_one_effect_of_each_commit_is_right(self):
        self.assertEqual([], self.kinds(self.good))

    def test_loss_and_second_effect(self):
        self.assertEqual([('lost', 0)], self.kinds([]))
        self.assertEqual([('doubled', 0)], self.kinds(self.good * 2))

    def test_an_effect_of_a_rolled_back_transaction(self):
        self.assertEqual([('rolled back', 1)], self.kinds([*self.good, effect('b', 'F1', 'h1')]))

    def test_an_unknown_commit_has_none_or_one_effect_as_its_business_row_says(self):
        both = [*self.good, effect('c', 'F2', 'h2')]
        self.assertEqual([], self.kinds(both, 'ac'))
        self.assertEqual([('lost', 2)], self.kinds(self.good, 'ac'))
        self.assertEqual([('rolled back', 2)], self.kinds(both, 'a'))
        self.assertEqual([('doubled', 2)], self.kinds([*both, both[1]], 'ac'))

    def test_wrong_content_wrong_headers_and_an_event_that_nobody_sent(self):
        self.assertEqual([('content', 0)], self.kinds([effect('a', 'FX', 'h0')]))
        self.assertEqual([('headers', 0)], self.kinds([effect('a', 'F0', '')]))
        self.assertEqual([('foreign', None)], self.kinds([*self.good, effect('z', 'F', 'h')]))

    def test_a_confirmed_commit_that_the_database_forgot(self):
        self.assertEqual([('no order', 0), ('lost', 0)], self.kinds([], ''))


class Faults(unittest.TestCase):
    lost = [('lost', 7, 'x')]

    def test_without_proof_a_run_is_void_and_never_passed(self):
        self.assertEqual('void', rules.judge_fault('native-tuned', 'no-route', False, 'nothing sent', [])[0])
        self.assertEqual('void', rules.judge_fault('native-tuned', 'no-route', False, 'nothing sent', self.lost)[0])

    def test_problems_fail_a_proved_run(self):
        self.assertEqual('passed', rules.judge_fault('library-library', 'no-route', True, '', [])[0])
        self.assertEqual('failed', rules.judge_fault('library-library', 'no-route', True, '', self.lost)[0])

    def test_the_direct_arm_must_lose_an_event_at_the_kill(self):
        self.assertEqual('failed', rules.judge_fault('direct', 'stop-after-commit', True, '', self.lost)[0])
        self.assertEqual('void', rules.judge_fault('direct', 'stop-after-commit', True, '', [])[0])
        self.assertEqual('void', rules.judge_fault('direct', 'stop-after-commit', True, '', [('doubled', 1, '')])[0])

    def test_a_failed_void_or_missing_fault_test_takes_the_speed_result(self):
        faults = ('stop-after-commit', 'no-route')
        good = dict.fromkeys(faults, 'passed')
        self.assertTrue(rules.speed_allowed('native-tuned', good, faults)[0])
        for status in ('failed', 'void'):
            self.assertFalse(rules.speed_allowed('native-tuned', good | {'no-route': status}, faults)[0])
        self.assertFalse(rules.speed_allowed('native-tuned', {'no-route': 'passed'}, faults)[0])
        self.assertTrue(rules.speed_allowed('direct', {'stop-after-commit': 'failed', 'no-route': 'failed'}, faults)[0])
        self.assertFalse(rules.speed_allowed('direct', {'stop-after-commit': 'void'}, faults)[0])

    def test_only_the_tuned_native_arm_keeps_its_speed_result_after_losing_events_without_a_queue(self):
        faults = ('stop-after-commit', 'no-route')

        def allowed(arm, fault, problems):
            status = rules.judge_fault(arm, fault, True, '', problems)[0]
            return rules.speed_allowed(arm, dict.fromkeys(faults, 'passed') | {fault: status}, faults)
        self.assertEqual((True, rules.QUEUES_FIRST), allowed('native-tuned', 'no-route', self.lost))
        self.assertEqual((True, ''), allowed('native-tuned', 'no-route', []))
        self.assertFalse(allowed('native-tuned', 'no-route', self.lost + [('doubled', 8, 'x')])[0])
        self.assertFalse(allowed('native-tuned', 'stop-after-commit', self.lost)[0])
        for arm in ('native-default', 'library-native', 'library-library'):
            self.assertFalse(allowed(arm, 'no-route', self.lost)[0])

    def test_the_control_accepts_only_the_planted_fault(self):
        self.assertTrue(rules.control_result('', [])[0])
        self.assertFalse(rules.control_result('', self.lost)[0])
        self.assertTrue(rules.control_result('loss', [('lost', 3, '')])[0])
        self.assertFalse(rules.control_result('loss', [])[0])
        self.assertFalse(rules.control_result('duplicate', [('doubled', 3, ''), ('lost', 5, '')])[0])


class MeasuredRun(unittest.TestCase):
    def judge(self, rows, rate=500, dropped=0, problems=(), void=()):
        return rules.judge_run(rate, 1000, rows, dropped, list(problems), list(void))

    def test_latencies(self):
        events = rules.read_ledger(['b 0 a F h', 'c 0 100 300', 'b 1 b F h', 'c 1 200 500'])
        effects = [effect('a', 'F', 'h', 400), effect('b', 'F', 'h', 900, 'm'), effect('b', 'F', 'h', 9000, 'n')]
        # Event 0 is part of the warm-up, and only the first effect of an event counts.
        self.assertEqual([(3, 4, 10)], rules.latencies(events, effects, {'m': 1200}, 100_000, 1))

    def test_both_limits(self):
        good = [(5, 5, 20)] * 1000
        self.assertEqual('passed', self.judge(good)['status'])
        self.assertEqual('failed', self.judge([(101, 5, 120)] * 11 + good[11:])['status'])
        self.assertEqual('failed', self.judge(good[11:] + [(5, 101, 120)] * 11)['status'])

    def test_exactly_100_ms_passes_before_the_commit_and_fails_after_it(self):
        self.assertEqual('passed', self.judge([(100, 5, 120)] * 1000)['status'])
        self.assertEqual('failed', self.judge([(5, 100, 120)] * 1000)['status'])

    def test_a_half_counts_but_not_in_the_sparse_cell(self):
        late = [(5, 5, 20)] * 992 + [(5, 200, 220)] * 8  # 0.8% of the run, 1.6% of its second half
        self.assertEqual('failed', self.judge(late)['status'])
        self.assertEqual('passed', self.judge(late, rate=10)['status'])

    def test_a_dropped_or_lost_event_fails(self):
        good = [(5, 5, 20)] * 999
        self.assertEqual('failed', self.judge(good, dropped=1)['status'])
        self.assertEqual('failed', self.judge(good, problems=[('lost', 3, '')])['status'])

    def test_a_backlog_fails_the_run_and_is_not_called_a_loss(self):
        result = rules.judge_run(500, 1000, [(5, 5, 20)] * 900, 0, [('lost', 3, '')] * 100, [], late=100)
        self.assertEqual('failed', result['status'])
        self.assertNotIn('lost', ' '.join(result['reasons']))

    def test_void_wins_over_everything(self):
        self.assertEqual('void', self.judge([(5, 5, 20)] * 1000, void=['steal 2%'])['status'])
        self.assertEqual('void', self.judge([(5, 500, 520)] * 1000, void=['steal 2%'])['status'])
        self.assertEqual('void', self.judge([(5, 5, 20)] * 900)['status'])   # times are missing without a reason
        self.assertEqual('void', self.judge([(5, 5, None)] * 1000)['status'])


class HighestRate(unittest.TestCase):
    def search(self, limit):
        """Runs the search against a system that holds every rate up to grid index `limit`."""
        runs, count = {}, 0
        while True:
            what, *value = rules.next_step(runs)
            if what == 'result':
                return value, count, runs
            runs.setdefault(value[0], []).append('passed' if value[0] <= limit else 'failed')
            count += 1

    def test_steps_are_at_most_ten_percent_apart(self):
        for low, high in zip(rules.GRID, rules.GRID[1:]):
            self.assertLessEqual(high / low, 1.1011)

    def test_the_search_finds_every_limit(self):
        for limit in range(-1, len(rules.GRID)):
            (passed, failed), count, runs = self.search(limit)
            self.assertEqual(None if limit < 0 else limit, passed)
            self.assertEqual(limit + 1 if limit + 1 < len(rules.GRID) else None, failed)
            self.assertLessEqual(count, 8)
            if passed is not None:
                self.assertEqual(['passed'] * 3, runs[passed])

    def test_all_three_runs_must_pass(self):
        middle = rules.next_step({})[1]
        self.assertGreater(rules.next_step({middle: ['passed']})[1], middle)  # one pass is enough to look higher
        above = {middle + 1: ['failed']}
        self.assertEqual(('run', middle), rules.next_step(above | {middle: ['passed', 'passed']}))
        self.assertEqual(('result', middle, middle + 1), rules.next_step(above | {middle: ['passed'] * 3}))
        self.assertLess(rules.next_step(above | {middle: ['passed', 'passed', 'failed']})[1], middle)

    def test_a_rate_that_fails_its_confirmation_sends_the_search_down_again(self):
        runs = {10: ['passed'], 15: ['passed', 'failed'], 16: ['failed']}
        self.assertEqual(('run', 12), rules.next_step(runs))
        self.assertEqual(('run', 14), rules.next_step(runs | {14: ['passed', 'passed']}))
        self.assertEqual(('result', 14, 15), rules.next_step(runs | {14: ['passed'] * 3}))

    def test_void_runs_do_not_count(self):
        middle = rules.next_step({})[1]
        self.assertEqual(('run', middle), rules.next_step({middle: ['void']}))
        self.assertEqual(('run', middle), rules.next_step({middle: ['void', 'passed', 'void', 'passed'], middle + 1: ['failed']}))

    def test_the_main_result(self):
        self.assertEqual('reached', rules.rate_claim(1500, 1000)[0])
        self.assertEqual('missed', rules.rate_claim(1499, 1000)[0])
        self.assertIn('1.36 to 1.65', rules.rate_claim(1500, 1000)[1])
        self.assertEqual('undecided', rules.rate_claim(1500, None)[0])

    def test_the_end_of_the_grid_is_no_highest_rate(self):
        top = rules.GRID[-1]
        self.assertEqual('undecided', rules.rate_claim(top, top)[0])          # the native path may hold more
        self.assertEqual('undecided', rules.rate_claim(top, top / 1.2)[0])    # this library may hold more
        self.assertEqual('reached', rules.rate_claim(top, top / 2)[0])
        self.assertIn('at least', rules.rate_claim(top, top / 2)[1])


class Recovery(unittest.TestCase):
    """One event per second, 1,000 ticks a second. The broker was away from 100 s to 200 s."""

    def recovery(self, latency, seconds=600, waits=lambda s: 1, broken=(), good=300):
        events = {s: dict(id=str(s), state='committed', due=s * 1000, committed=s * 1000 + waits(s)) for s in range(seconds)}
        effects = [dict(order_id=str(s), message_id=str(s), handled=e['committed'] + latency(s)) for s, e in events.items() if s not in broken]
        done = {e['message_id']: e['handled'] + 1 for e in effects}
        return rules.recovery(events, effects, done, 1000, 200_000, good)

    @staticmethod
    def outage(second):
        """Events of the outage are handled at 230 s, those that follow wait behind them until 250 s."""
        return 230_000 - second * 1000 if 100 <= second < 200 else 40_000 if 200 <= second < 210 else 5

    def test_an_outage_run_with_a_dropped_event_fails(self):
        found = dict(backlogSeconds=1.0, normalSeconds=2.0)
        self.assertEqual('passed', rules.outage_status(10, [], found, 0))
        self.assertEqual('failed', rules.outage_status(10, [], found, 1))
        self.assertEqual('failed', rules.outage_status(10, ['lost 1'], found, 0))
        self.assertEqual('failed', rules.outage_status(10, [], found | dict(normalSeconds=None), 0))
        self.assertEqual('void', rules.outage_status(0, [], found, 1))

    def test_both_times_count_from_the_return_of_the_broker(self):
        found = self.recovery(self.outage)
        self.assertEqual(200, found['backlog'])
        self.assertAlmostEqual(30, found['backlogSeconds'], delta=0.1)
        # Good from the interval that starts 10 s after the return, and then for 300 s.
        self.assertEqual(310, found['normalSeconds'])

    def test_a_relapse_starts_the_good_minutes_again(self):
        self.assertEqual(360, self.recovery(lambda s: 5000 if s == 255 else self.outage(s))['normalSeconds'])

    def test_the_wait_before_the_commit_counts_too(self):
        self.assertEqual(360, self.recovery(self.outage, waits=lambda s: 500 if s == 255 else 1)['normalSeconds'])

    def test_without_five_good_minutes_there_is_no_time(self):
        self.assertIsNone(self.recovery(self.outage, seconds=450)['normalSeconds'])

    def test_an_event_without_an_effect_is_not_normal_and_leaves_no_recovery_time(self):
        self.assertEqual(360, self.recovery(self.outage, broken=(255,))['normalSeconds'])
        self.assertIsNone(self.recovery(self.outage, broken=(150,))['backlogSeconds'])


class Pairs(unittest.TestCase):
    def test_nine_of_ten_and_five_percent(self):
        self.assertEqual('library faster', rules.faster([(100, 94)] * 9 + [(100, 101)])[0])
        self.assertEqual('no difference shown', rules.faster([(100, 90)] * 8 + [(100, 101)] * 2)[0])
        self.assertEqual('no difference shown', rules.faster([(100, 96)] * 10)[0])
        self.assertEqual('native faster', rules.faster([(94, 100)] * 9 + [(101, 100)])[0])
        self.assertEqual('undecided', rules.faster([(100, 50)] * 9)[0])

    def test_cpu_time(self):
        self.assertEqual('reached', rules.cpu_claim([((1.0, 0.5), (0.7, 0.6))] * 10)[0])
        self.assertEqual('missed', rules.cpu_claim([((1.0, 0.5), (0.71, 0.5))] * 10)[0])
        self.assertTrue(rules.cpu_claim([((1.0, 0.5), (0.6, 1.0))] * 10)[0].startswith('no claim'))
        self.assertEqual('undecided', rules.cpu_claim([((1.0, 0.5), (0.5, 0.5))] * 9)[0])

    def test_cpu_time_is_judged_by_pair(self):
        # The medians of the columns say 40% less. The median pair saves 25%.
        verdict, text = rules.cpu_claim([((1, 1), (0.9, 1))] * 5 + [((100, 1), (60, 1))] * 5)
        self.assertEqual('missed', verdict)
        self.assertIn('25%', text)

    def test_cpu_time_of_events_that_end_after_the_reading(self):
        events = rules.read_ledger(['b 0 a F h', 'c 0 100 200', 'b 1 b F h', 'c 1 300 400', 'b 2 c F h', 'c 2 500 600'])
        effects = [effect(order, 'F', 'h', message=order) for order in 'abc']
        done = {'a': 350, 'b': 450, 'c': 700}
        self.assertEqual((1, 0), rules.outside_cpu_window(events, effects, done, 1, 300, 800))   # the warm-up event ended inside
        self.assertEqual((0, 1), rules.outside_cpu_window(events, effects, done, 1, 360, 650))   # a late tail
        self.assertEqual((0, 1), rules.outside_cpu_window(events, effects, {'a': 350, 'b': 450}, 1, 360, 800))   # no time at all


class SingleMessage(unittest.TestCase):
    def test_a_gap_that_stays_is_a_missed_goal(self):
        self.assertEqual('missed', rules.single_message('native faster'))
        self.assertEqual('reached', rules.single_message('library faster'))
        # No difference is no gain, and too few pairs show nothing.
        self.assertEqual('undecided', rules.single_message('no difference shown'))
        self.assertEqual('undecided', rules.single_message('undecided'))


class Frameworks(unittest.TestCase):
    def setUp(self):
        self.addCleanup(runner.select, 'masstransit')

    def test_every_framework_has_its_executable_and_complete_arms(self):
        programs = set()
        for name in runner.FRAMEWORKS:
            runner.select(name)
            programs |= {arm['exe'] for arm in runner.ARMS.values()}
            self.assertEqual([], [row for row in runner.SEARCHED if row.split(',')[0] not in runner.ARMS])
            self.assertIn('native-tuned', runner.ARMS)
            for arm in runner.ARMS.values():
                # An outbox of this library always has a dispatcher, and a system that waits has a query for its waiting messages.
                self.assertTrue(arm['producer'][0] != 'library' or arm['dispatcher'])
                self.assertTrue(arm['producer'][0] == 'direct' or runner.FRAMEWORK['waiting'][arm['producer'][0]])
        self.assertEqual(len(runner.FRAMEWORKS), len(programs))

    def test_masstransit_stays_the_default_with_the_arms_of_part_one(self):
        self.assertEqual(['direct', 'native-default', 'native-tuned', 'library-native', 'library-library'], list(runner.ARMS))
        self.assertEqual(9, len(runner.SEARCHED))
        self.assertEqual(('native', True), runner.ARMS['native-tuned']['dispatcher'])

    def test_a_framework_that_sends_from_its_producer_has_no_native_dispatcher(self):
        for name in ('wolverine6', 'wolverine7', 'cap'):
            runner.select(name)
            self.assertIsNone(runner.ARMS['native-tuned']['dispatcher'])
            self.assertNotIn('native-tuned, dispatch in the producer', runner.SEARCHED)

    def test_wolverine_7_has_no_arm_with_the_inbox_of_this_library(self):
        runner.select('wolverine7')
        self.assertNotIn('library-library', runner.ARMS)
        self.assertEqual(('library-native',), runner.COMPARED)
        with contextlib.redirect_stderr(io.StringIO()), self.assertRaises(SystemExit):
            runner.main(['faults', '--framework', 'wolverine7', '--arms', 'library-library'])

    def test_the_plan_counts_the_rows_of_the_framework(self):
        plans = []
        for name in ('masstransit', 'wolverine7'):
            with contextlib.redirect_stdout(io.StringIO()) as out:
                runner.main(['session', '--plan', '--framework', name])
            plans.append(out.getvalue())
        self.assertIn('3 rows', plans[0])
        self.assertIn('2 rows', plans[1])
        with contextlib.redirect_stdout(io.StringIO()) as out:
            runner.main(['session', '--plan', '--every-row'])
        self.assertIn('9 rows', out.getvalue())


class Session(unittest.TestCase):
    LIMITS = {'direct': 1000, 'native-default': 0, 'native-tuned': 500, 'library-native': 900, 'library-library': 900}

    def summary(self, faults=None, control=True, void=(), limits=None, cpu_late=(), every_row=False):
        """The summary of a session whose runs are made up: an arm holds every rate up to its limit."""
        statuses = {a: {f: dict(status='passed', reason='') for f in runner.FAULTS} for a in runner.ARMS}
        statuses['direct']['stop-after-commit']['status'] = 'failed'
        for (arm, fault), status in (faults or {}).items():
            statuses[arm][fault] = dict(status=status, reason='planted')
        self.runs, limits = [], self.LIMITS | (limits or {})

        def measure(servers, folder, arm, rate, seconds, **mode):
            self.runs.append(arm)
            status = 'void' if arm in void else 'passed' if rate <= limits[arm] else 'failed'
            return dict(status=status, reasons=[] if status == 'passed' else ['made up'], meanMs=10 if arm.startswith('library') else 20,
                        cpuWindow=dict(carriedIn=0, endedAfter=int(arm in cpu_late)),
                        cpuMsPerEvent=dict(producer=1, dispatcher=0.2 if arm.startswith('library') else 1, consumer=1, postgresql=1, broker=1))

        options = mock.Mock(seconds=120, sparse_seconds=300, steady_rate=500, every_row=every_row)
        with (tempfile.TemporaryDirectory() as folder, mock.patch.multiple(
                runner, Servers=lambda nodes: contextlib.nullcontext(), run_control=lambda *_: control,
                run_faults=lambda *_: statuses, measure=measure), contextlib.redirect_stdout(io.StringIO())):
            runner.session(Path(folder), options)
            return (Path(folder) / 'summary.md').read_text()

    def test_a_whole_session(self):
        text = self.summary()
        self.assertIn('library-native, 1.5 times the tuned native path: reached', text)
        self.assertIn("**library-library, schedule to the consumer's commit:** library faster", text)
        self.assertNotIn('| native-default | none | 100 |', text)
        self.assertEqual({'native-tuned', 'library-native', 'library-library'}, set(self.runs))
        self.assertIn('| native-default | none | 100 |', self.summary(every_row=True))
        self.assertIn('Version 9 was not run', text)

    def test_a_session_of_wolverine(self):
        self.addCleanup(runner.select, 'masstransit')
        runner.select('wolverine6')
        text = self.summary()
        self.assertIn('Wolverine 6', text)
        self.assertNotIn('MassTransit', text)
        self.assertIn('**library-library, one message at a time (C21):** reached', text)
        # Wolverine sends in the producer anyway, so that is what this library's dispatcher in the producer is compared with.
        self.assertIn('library-library, dispatch in the producer, 1.5 times the tuned native path: reached', self.summary(every_row=True))
        self.assertIn('one message at a time (C21): undecided', self.summary({('native-tuned', 'no-route'): 'failed'}))

    def test_the_single_message_is_judged_against_wolverine_only(self):
        self.assertNotIn('C21', self.summary())

    def test_failed_runs_give_no_claim(self):
        # Failed runs look faster here: 10 ms against 20 ms, and less CPU time.
        for limits in ({'library-library': 450}, {'native-tuned': 450}):
            steady = self.summary(limits=limits).split('## Pairs, steady')[1]
            self.assertIn("**library-library, schedule to the consumer's commit:** undecided: 0 of 10", steady)
            self.assertIn('**library-library, CPU time:** undecided: 0 of 10', steady)
            self.assertIn('(failed: made up)', steady)

    def test_a_late_tail_takes_only_the_cpu_claim(self):
        text = self.summary(cpu_late=('library-library',))
        self.assertIn("**library-library, schedule to the consumer's commit:** library faster", text)
        self.assertIn('**library-library, CPU time:** undecided: 0 of 10', text)
        self.assertIn('**library-native, CPU time:** missed: 27% less', text)  # the other arm still gets its result

    def test_the_summary_says_why_a_rate_failed(self):
        self.assertIn('- native-default, 100 per second: made up', self.summary(every_row=True))

    def test_an_arm_that_failed_a_fault_gets_no_run(self):
        text = self.summary({('library-native', 'no-route'): 'failed'})
        self.assertIn('**library-native gets no speed result:** no-route: failed', text)
        self.assertNotIn('library-native', self.runs)

    def test_a_native_arm_that_needs_its_queues_first_is_compared_and_marked(self):
        text = self.summary({('native-tuned', 'no-route'): rules.QUEUES_FIRST})
        self.assertIn('- native-tuned, no-route: failed, counts only where every queue exists first. planted', text)
        self.assertIn('library-native, 1.5 times the tuned native path: reached', text)
        self.assertIn("**library-library, schedule to the consumer's commit:** library faster", text)
        self.assertEqual(3, text.count('**Only where every queue exists before the first event.**'))  # the rates and both cells
        self.assertNotIn('**Only where', self.summary())

    def test_an_arm_whose_pair_failed_gets_no_further_pair(self):
        def steady_runs():
            return {a: self.runs[-60:].count(a) for a in ('native-tuned', 'library-native', 'library-library')}
        self.summary()
        self.assertEqual({'native-tuned': 10, 'library-native': 10, 'library-library': 10},
                         {a: n // 2 for a, n in steady_runs().items()})  # both cells
        whole = len(self.runs)
        text = self.summary(limits={'library-library': 450})
        self.assertIn("**library-native, schedule to the consumer's commit:** library faster", text.split('## Pairs, steady')[1])
        self.assertEqual(1, text.split('## Pairs, steady')[1].count('library-library 10.00 ms'))
        text = self.summary(limits={'native-tuned': 450})
        self.assertEqual(['library-library', 'library-native', 'native-tuned'], sorted(self.runs[-3:]))
        self.assertLess(len(self.runs), whole - 20)

    def test_a_failed_control_stops_the_session(self):
        self.assertIn('nothing was compared', self.summary(control=False))
        self.assertEqual([], self.runs)

    def test_void_runs_are_repeated_three_times_and_give_no_result(self):
        text = self.summary(void=('library-library',))
        self.assertIn('4 void runs in a row', text)
        self.assertIn('library-library, 1.5 times the tuned native path: undecided', text)
        self.assertIn("**library-library, schedule to the consumer's commit:** undecided", text)


# ---------------------------------------------------------------------- proxy

def frame(kind, channel, payload):
    return struct.pack('>BHI', kind, channel, len(payload)) + payload + b'\xce'


def publish(message_id):
    text = message_id.encode()
    header = struct.pack('>HHQH', 60, 0, 1, 1 << 12 | 1 << 7) + b'\x02' + bytes([len(text)]) + text
    return frame(1, 1, struct.pack('>HH', 60, 40) + b'\0' * 5) + frame(2, 1, header) + frame(3, 1, b'x')


def ack(tag, multiple=False):
    return frame(1, 1, struct.pack('>HHQ?', 60, 80, tag, multiple))


HEARTBEAT = frame(8, 0, b'')


class Proxy(unittest.TestCase):
    def setUp(self):
        self.server = socket.create_server(('127.0.0.1', 0))
        self.proxy = AmqpProxy(self.server.getsockname()[1])
        self.client = socket.create_connection(('127.0.0.1', self.proxy.port))
        self.broker = self.server.accept()[0]
        for s in (self.client, self.broker):
            s.settimeout(5)
        self.client.sendall(b'AMQP\0\0\x09\x01' + frame(1, 1, struct.pack('>HH?', 85, 10, False)))
        self.read(self.broker, 8 + 13)

    def tearDown(self):
        for s in (self.client, self.broker, self.server):
            s.close()
        self.proxy.close()

    @staticmethod
    def read(sock, size):
        data = b''
        while len(data) < size:
            data += sock.recv(size - len(data))
        return data

    def until(self, condition):
        end = time.monotonic() + 5
        while not condition():
            self.assertLess(time.monotonic(), end)
            time.sleep(0.01)

    def test_a_held_back_confirmation_leaves_the_connection_open(self):
        sent = publish('m1') + publish('m2') + publish('m3')
        self.client.sendall(sent)
        self.assertEqual(sent, self.read(self.broker, len(sent)))
        self.broker.sendall(ack(1))
        self.assertEqual(ack(1), self.read(self.client, len(ack(1))))
        self.proxy.drop_confirms = True
        self.broker.sendall(ack(3, multiple=True) + HEARTBEAT)
        self.assertEqual(HEARTBEAT, self.read(self.client, len(HEARTBEAT)))  # the confirmation is gone, the rest passes
        self.assertEqual({'m2', 'm3'}, self.proxy.withheld_confirms)
        self.assertEqual({'m1', 'm2', 'm3'}, self.proxy.confirmed)
        self.assertEqual({2: 3}, dict(self.proxy.modes))
        self.assertIsNone(self.proxy.connections[0]['closed'])

    def test_a_held_back_publish_is_not_counted_as_sent(self):
        self.proxy.hold_publishes = True
        self.client.sendall(publish('m1'))
        self.until(lambda: self.proxy.count['publishes_held'])
        self.assertEqual(0, len(self.proxy.published))

    def test_a_held_back_acknowledgement_names_its_message(self):
        deliver = frame(1, 1, struct.pack('>HH', 60, 60) + b'\x02ct' + struct.pack('>Q?', 9, True) + b'\0\0')
        sent = deliver + publish('m9')[len(frame(1, 1, b'\0' * 9)):]
        self.broker.sendall(sent)
        self.assertEqual(sent, self.read(self.client, len(sent)))
        self.assertEqual({'m9'}, self.proxy.redelivered)
        self.proxy.drop_acks = True
        self.client.sendall(ack(9) + HEARTBEAT)
        self.assertEqual(HEARTBEAT, self.read(self.broker, len(HEARTBEAT)))
        self.assertEqual({'m9'}, self.proxy.withheld_acks)

    def test_a_cut_ends_the_connection_and_refuses_the_next(self):
        self.proxy.cut()
        self.assertEqual(b'', self.client.recv(1))
        with socket.create_connection(('127.0.0.1', self.proxy.port), 5) as refused:
            self.assertEqual(b'', refused.recv(1))
        self.proxy.restore()
        with socket.create_connection(('127.0.0.1', self.proxy.port), 5) as again:
            again.sendall(b'AMQP\0\0\x09\x01' + HEARTBEAT)
            with self.server.accept()[0] as broker:
                broker.settimeout(5)
                self.assertEqual(HEARTBEAT, self.read(broker, 8 + len(HEARTBEAT))[8:])

    def test_who_closed(self):
        self.client.close()
        self.until(lambda: self.proxy.connections[0]['closed'])
        self.assertEqual('client', self.proxy.connections[0]['closed_by'])


class Frames(unittest.TestCase):
    def test_properties_after_a_table(self):
        flags = 1 << 15 | 1 << 13 | 1 << 12 | 1 << 11 | 1 << 7
        payload = struct.pack('>HHQH', 60, 0, 1, flags) + b'\x04json' + struct.pack('>I', 3) + b'abc' + b'\x02\x05' + b'\x02id'
        self.assertEqual((2, 'id'), properties(payload))
        self.assertEqual((None, None), properties(struct.pack('>HHQH', 60, 0, 1, 0)))

    def test_tags(self):
        tags = Tags()
        for name in 'abcd':
            tags.add(name)
        self.assertEqual(['b'], tags.take(struct.pack('>HHQ?', 60, 80, 2, False)))
        self.assertEqual(['a', 'c'], tags.take(struct.pack('>HHQ?', 60, 80, 3, True)))
        self.assertEqual({4: 'd'}, tags.open)


if __name__ == '__main__':
    unittest.main()
