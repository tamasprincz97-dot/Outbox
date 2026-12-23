import unittest

from queue_timeline import BurstCheck, timeline


def event(key, offer, start, commit):
    return dict(producerOperationId=key, offeredAtMs=offer, producerStartedAtMs=start,
                producerCommitAtMs=commit, brokerReceivedAtMs=commit, decodeFinishedAtMs=commit+1,
                workerDequeuedAtMs=commit+2, firstHandlerAtMs=commit+3, businessCommitAtMs=commit+4)


class TimelineTests(unittest.TestCase):
    def setUp(self):
        self.rows = [event(1, 0, 0, 100), event(2, 20, 105, 150)] * 2
        self.report = dict(offeredMessagesPerSecond=40, producers=1, producerTransactions=2, producerBatch=2,
                           admittedMessages=4, measurementWindowSeconds=.1)

    def test_siblings_count_once_and_boundary_commits_are_drain(self):
        stats, bins = timeline(self.rows, self.report)
        self.assertEqual(stats['commitsAfterWindow'], 2)
        self.assertEqual((stats['waitingMs'], stats['waitingFullMs']), (80, 80))
        self.assertEqual((stats['workerWaitP99'], stats['serviceP99']), (1, 2))
        self.assertEqual([b['admitted'] for b in bins], [2, 0])
        self.assertEqual([b['commits'] for b in bins], [0, 2])
        self.assertEqual([b['queuedEnd'] for b in bins], [1, 0])
        self.assertEqual([b['activeEnd'] for b in bins], [1, 0])
        self.assertTrue(bins[1]['drain'])
        self.assertEqual(bins[1]['waitingMs'], 5)
        self.assertEqual(bins[1]['waitingFullMs'], 0)

    def test_reject_inconsistent_siblings(self):
        self.rows[-1] = event(2, 20, 106, 150)
        with self.assertRaises(ValueError):
            timeline(self.rows, self.report)

    def test_legacy_is_not_a_zero_worker_wait(self):
        for row in self.rows[:2]:
            row['producerTransactionMs'] = row['producerCommitAtMs'] - row.pop('producerStartedAtMs')
            del row['workerDequeuedAtMs']
        stats, bins = timeline(self.rows, self.report)
        self.assertIsNone(stats['workerWaitP99'])
        self.assertIsNone(bins[0]['highWorkerQueueMs'])
        self.assertEqual(stats['producerWaitP99'], 85)


class BurstTests(unittest.TestCase):
    def test_onset_requires_a_full_clear_and_a_full_high_period(self):
        sample = BurstCheck()
        for high, duration, count in [(False, 99, 60), (True, 150, 90), (False, 102, 60),
                                      (True, 99, 90), (False, 100, 60), (True, 1, 61), (True, 180, 90)]:
            for _ in range(duration):
                sample.sample(high, count)
        self.assertEqual(sample.summary(60), dict(onsets=1, burstOnsets=1, medianBeforeOnset=61,
                                                  quietSamples=2, burstQuiet=0, medianQuiet=60))
