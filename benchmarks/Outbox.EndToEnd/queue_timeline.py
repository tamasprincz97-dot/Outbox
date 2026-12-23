"""Experiments 23–25: reconstruct paced per-operation runs from complete harness reports."""
import argparse
import csv
import json
from bisect import bisect_left, bisect_right
from collections import Counter, deque
from math import ceil
from pathlib import Path
from statistics import median


# Compare truncated .NET times as integer 100 ns ticks. Use half-open windows.
MS = 10_000
BIN = 100 * MS


def ticks(value):
    return round(value * MS)


def rank99(values):
    return sorted(values)[ceil(len(values) * .99) - 1] / MS


class BurstCheck:
    """100 ms of sustained high pending, after >=100 ms clear, sampled at 1 ms.

    Compare starts of those episodes with quiet points in the same load window.
    Look strictly backwards at commit returns; don't include the triggering sample.
    """
    def __init__(self):
        self.history = deque(maxlen=100)
        self.episodes = []
        self.quiet = []
        self.streak = 0
        self.candidate = None

    def sample(self, pending, commits_before):
        clear = len(self.history) == 100 and not any(self.history)
        if pending:
            if clear:
                self.candidate = commits_before
            self.streak += 1
            if self.streak == 100 and self.candidate is not None:
                self.episodes.append(self.candidate)
        else:
            if clear:
                self.quiet.append(commits_before)
            self.streak = 0
            self.candidate = None
        self.history.append(pending)

    def summary(self, target):
        return dict(onsets=len(self.episodes), burstOnsets=sum(n > target for n in self.episodes),
                    medianBeforeOnset=median(self.episodes) if self.episodes else None,
                    quietSamples=len(self.quiet), burstQuiet=sum(n > target for n in self.quiet),
                    medianQuiet=median(self.quiet) if self.quiet else None)


def timeline(rows, report):
    operations = {}
    sizes = Counter()
    received, decoded, dequeued, entered = [], [], [], []
    worker_wait, service, producer_wait = [], [], []
    for row in rows:
        key = row['producerOperationId']
        offer = ticks(row['offeredAtMs'])
        commit = ticks(row['producerCommitAtMs'])
        # December 7 reports only retained independently truncated durations.
        start = (ticks(row['producerStartedAtMs']) if 'producerStartedAtMs' in row else
                 commit - ticks(row['producerTransactionMs']))
        times = offer, start, commit
        if not key or operations.setdefault(key, times) != times or not offer <= start <= commit:
            raise ValueError('inconsistent operation boundary')
        sizes[key] += 1
        producer_wait.append(start - offer)
        received.append(ticks(row['brokerReceivedAtMs']))
        entered.append(ticks(row['firstHandlerAtMs']))
        if row.get('workerDequeuedAtMs') is not None:
            ready = ticks(row['decodeFinishedAtMs'])
            take = ticks(row['workerDequeuedAtMs'])
            business = ticks(row['businessCommitAtMs'])
            if not received[-1] <= ready <= take <= entered[-1] <= business:
                raise ValueError('inconsistent consumer timestamps')
            decoded.append(ready)
            dequeued.append(take)
            worker_wait.append(take - ready)
            service.append(business - take)
    if (len(rows) != report['admittedMessages'] or len(operations) != report['producerTransactions']
            or set(sizes.values()) != {report['producerBatch']} or len(dequeued) not in (0, len(rows))):
        raise ValueError('expected complete, full-size producer operations and consistent dequeue coverage')

    offers, starts, commits = (sorted(times) for times in zip(*operations.values()))
    for times in received, decoded, dequeued, entered:
        times.sort()
    end = ticks(report['measurementWindowSeconds'] * 1000)
    if end % BIN or not end:
        raise ValueError('expected a whole number of 100 ms offer windows')
    burst = BurstCheck()
    bins = []
    for lo in range(0, max(end, commits[-1]+1, entered[-1]+1), BIN):
        hi = lo + BIN
        arrivals, begun, done = (bisect_left(ts, hi) - bisect_left(ts, lo) for ts in (offers, starts, commits))
        waiting = full = pending = queued = 0
        for t in range(lo + MS // 2, hi, MS):
            started = bisect_right(starts, t)
            if bisect_right(offers, t) > started:
                waiting += 1
                full += started - bisect_right(commits, t) == report['producers']
            high = bisect_right(received, t) - bisect_right(entered, t) >= 192
            pending += high
            if t < end:
                burst.sample(high, bisect_left(commits, t) - bisect_left(commits, t - BIN))
            if dequeued:
                queued += bisect_right(decoded, t) - bisect_right(dequeued, t) >= 192
        bins.append(dict(ms=lo // MS, drain=lo >= end, admitted=arrivals, starts=begun, commits=done,
                         queuedEnd=bisect_left(offers, hi) - bisect_left(starts, hi),
                         activeEnd=bisect_left(starts, hi) - bisect_left(commits, hi),
                         waitingMs=waiting, waitingFullMs=full, highPendingMs=pending,
                         highWorkerQueueMs=queued if dequeued else None))
    window = bins[:end // BIN]
    stats = dict(operations=len(operations), producerWaitP99=rank99(producer_wait),
                 workerWaitP99=rank99(worker_wait) if dequeued else None,
                 serviceP99=rank99(service) if dequeued else None,
                 maxQueueAtBinEnd=max(b['queuedEnd'] for b in window),
                 commitsAfterWindow=len(operations)-bisect_left(commits, end))
    for field in ('waitingMs', 'waitingFullMs', 'highPendingMs', 'highWorkerQueueMs'):
        stats[field] = sum(b[field] for b in window) if window[0][field] is not None else None
    stats.update(burst.summary(report['offeredMessagesPerSecond'] / (10 * report['producerBatch'])))
    return stats, bins


def analyze(path):
    data = json.loads(path.read_bytes())
    r = data['report']
    expected = dict(broker='rabbitmq', inbox='npgsql', prefetch=256, producerBusinessMode='per-operation',
                    offeredMessagesPerSecond=3000, producerBatch=5, inboxBatch=4, consumers=8, concurrentBatches=4,
                    postgresFsync='on', postgresSynchronousCommit='on', dispatchSynchronousCommit='on',
                    encodedBodyBytes=8192, duplicateDeliveriesObservedThroughLastAck=0,
                    businessCommitted=r['admittedMessages'], handlerAttempts=r['admittedMessages'])
    if 'inboxBusinessMode' in r:
        expected.update(inboxReplayProbePassed=True, serverGc=True, producers=8, producerQueueGroups=256,
                        durableScreenStatus='evaluated', codec='json', publishParallelism=16)
        if r['inboxBusinessMode'] not in ('per-message', 'per-group'):
            raise ValueError(f'{path}: unexpected business mode')
    for key, value in expected.items():
        if r[key] != value:
            raise ValueError(f'{path}: unexpected {key}: {r[key]}')
    if r['offeredMessages'] != r['admittedMessages'] + r['droppedBeforeCommit']:
        raise ValueError(f'{path}: offers do not reconcile')
    stats, bins = timeline(data['results'], r)
    if 'inboxBusinessMode' in r and stats['workerWaitP99'] is None:
        raise ValueError(f'{path}: missing worker timestamps')
    hist = {g['size']: g['count'] for g in r['inboxGroupHistogram']}
    if sum(size * count for size, count in hist.items()) != r['admittedMessages']:
        raise ValueError(f'{path}: group histogram does not reconcile')
    stats.update(drops=r['droppedBeforeCommit'], mode=r.get('inboxBusinessMode', 'legacy'),
                 businessP99=r.get('scheduledToBusinessCommitMs', {}).get('p99'),
                 settlementP99=r.get('scheduledToSettlementMs', {}).get('p99'),
                 durable=r.get('durableScreen'), groups=sum(hist.values()),
                 sizeHistogram=':'.join(str(hist.get(i, 0)) for i in range(1, 5)),
                 disturbed=r.get('postgresDisk', {}).get('disturbed'))
    return stats, bins


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('output', type=Path, help='new directory for summary.csv and bins.csv')
    parser.add_argument('reports', type=Path, nargs='+')
    args = parser.parse_args()
    args.output.mkdir()
    with (args.output / 'summary.csv').open('x') as summary, (args.output / 'bins.csv').open('x') as detail:
        for i, path in enumerate(args.reports):
            stats, bins = analyze(path)
            if not i:
                runs = csv.DictWriter(summary, ['run', *stats], lineterminator='\n')
                windows = csv.DictWriter(detail, ['run', *bins[0]], lineterminator='\n')
                runs.writeheader()
                windows.writeheader()
            runs.writerow(dict(run=path.stem, **stats))
            windows.writerows(dict(run=path.stem, **b) for b in bins)


if __name__ == '__main__':
    main()
