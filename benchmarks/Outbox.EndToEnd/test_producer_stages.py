import unittest

from producer_stages import analyze_run

FIELDS = 'scheduledMs offeredMs startedMs acquiredMs preparedMs businessMs committedMs releasedMs'.split()


def op(key, *times):
    return dict(operationId=key, **dict(zip(FIELDS, times)))


def sample(k, flush, insert, step=10):
    # The middle of before..after is step * k.
    return dict(sample=k, beforeMs=step*k - 1, afterMs=step*k + 1, serverEpochMs=0, insertLsn=insert, flushLsn=flush,
                walSyncs='', walSyncMs='', gcPauseMs=0, pendingWorkItems=k, threadPoolThreads=8)


def wait(k, role, statement, state, event, old, backends):
    return dict(sample=k, role=role, statement=statement, state=state, wait=event, old=old, backends=backends)


class ProducerStagesTests(unittest.TestCase):
    def setUp(self):
        self.report = dict(producers=2, producerTransactions=3, offeredMessages=15, admittedMessages=15,
                           droppedBeforeCommit=0, measurementWindowSeconds=.3, producerDiagnostics=dict(error=None))
        # A spans windows 0 and 1. C waits in the queue from 50 to 120, so window 0 grows. Window 2 is empty.
        self.ops = [op(1, 0, 0, 0, 10, 20, 40, 150, 160), op(6, 10, 10, 10, 10, 10, 20, 30, 30),
                    op(11, 50, 50, 120, 120, 120, 130, 180, 190)]
        flush = {k: 1000*k for k in range(20)}
        flush.update({2: 2000, 3: 2000, 4: 2000, 6: 6000, 7: 6000})  # held for 20 ms, then for 10 ms
        self.samples = [sample(k, flush[k], flush[k] + (0 if 10 <= k <= 14 else 5)) for k in range(20)]
        self.waits = [wait(1, 'producer', 'commit', 'active', 'IO:WalSync', 1, 3),
                      wait(1, 'producer', 'other', 'idle in transaction', 'Client:ClientRead', 0, 1),
                      wait(1, 'inbox', 'other', 'active', 'running', 0, 2),
                      wait(12, 'producer', 'commit', 'active', 'running', 0, 2)]

    def run_case(self):
        return analyze_run('case', self.report, self.ops, self.samples, self.waits)

    def test_windows_split_slot_time_and_classify_growth(self):
        windows = self.run_case()['windows']
        self.assertEqual([w['period'] for w in windows], ['growing', 'steady', 'steady'])
        self.assertEqual([w['queuedEnd'] for w in windows], [1, 0, 0])
        self.assertEqual([w['writeAndCommitMs'] for w in windows], [70, 100, 0])
        self.assertEqual([w['releaseMs'] for w in windows], [0, 20, 0])
        self.assertEqual([w['idleMs'] for w in windows], [80, 70, 200])
        self.assertEqual([w['samples'] for w in windows], [10, 10, 0])

    def test_a_full_queue_that_no_longer_grows_is_backlog_and_not_steady(self):
        self.report['producers'] = 1
        self.report['producerTransactions'] = 4
        # Three wait at the end of window 0. In window 1 one is admitted and one starts, so three still wait.
        self.ops = [op(1, 0, 0, 0, 0, 0, 0, 110, 110), op(6, 0, 10, 110, 110, 110, 110, 210, 210),
                    op(11, 0, 20, 210, 210, 210, 210, 220, 220), op(16, 0, 120, 220, 220, 220, 220, 230, 230)]
        result = self.run_case()
        self.assertEqual([w['queuedEnd'] for w in result['windows']], [2, 2, 0])
        self.assertEqual([w['period'] for w in result['windows']], ['growing', 'backlog', 'steady'])
        self.assertEqual((result['run']['backlogWindows'], result['run']['steadyWindows']), (1, 0))

    def test_an_offer_recorded_just_before_its_schedule_is_valid(self):
        self.ops[1]['scheduledMs'] = 10.0001  # The harness waits with 100 ns resolution and the clock has 1 ns.
        self.assertEqual(self.run_case()['run']['operations'], 3)

    def test_period_shares_follow_the_slot_time_in_its_windows(self):
        stages = {row['cohort']: row for row in self.run_case()['stages']}
        self.assertEqual(stages['growing']['operations'], 2)
        self.assertAlmostEqual(stages['growing']['writeAndCommitShare'], 70 / 120)
        self.assertAlmostEqual(stages['growing']['acquireShare'], 10 / 120)
        self.assertAlmostEqual(stages['steady']['writeAndCommitShare'], 100 / 130)
        self.assertEqual(stages['slowest1pct']['operations'], 1)
        self.assertEqual(stages['all']['queueWaitP99Ms'], 70)

    def test_flush_stall_needs_two_sampler_intervals_and_unflushed_wal(self):
        result = self.run_case()
        run = result['run']
        self.assertEqual((run['stalls'], run['longestStallMs']), (1, 20))
        self.assertEqual((run['growingStallMs'], run['steadyStallMs']), (20, 0))
        self.assertEqual([w['flushStallMs'] for w in result['windows']], [20, 0, 0])

    def test_two_intervals_of_a_slightly_fast_sampler_are_a_stall(self):
        self.samples = [sample(k, 2000 if 2 <= k <= 4 else 1000*k, 1000*k + 5, step=9.7) for k in range(20)]
        run = self.run_case()['run']
        self.assertEqual((run['stalls'], run['longestStallMs']), (1, 19.4))

    def test_stalls_after_the_last_offer_are_not_counted(self):
        self.report['measurementWindowSeconds'] = .1
        self.samples = [sample(k, 15000 if 15 <= k <= 18 else 1000*k, 1000*k + 5) for k in range(20)]
        self.assertEqual(self.run_case()['run']['stalls'], 0)

    def test_wait_shares_and_windows_without_samples_are_left_out(self):
        result = self.run_case()
        shares = {(w['period'], w['role'], w['wait']): w['share'] for w in result['waits']}
        self.assertEqual(shares, {('growing', 'producer', 'IO:WalSync'): .75,
                                  ('growing', 'producer', 'Client:ClientRead'): .25,
                                  ('growing', 'inbox', 'running'): 1, ('steady', 'producer', 'running'): 1})
        self.assertEqual((result['run']['growingWindows'], result['run']['steadyWindows']), (1, 1))

    def test_reject_more_active_operations_than_producers(self):
        self.report['producers'] = 1
        with self.assertRaisesRegex(ValueError, 'case'):
            self.run_case()

    def test_reject_a_wrong_operation_count(self):
        self.report['producerTransactions'] = 4
        with self.assertRaisesRegex(ValueError, 'case'):
            self.run_case()


if __name__ == '__main__':
    unittest.main()
