"""Offline analysis of quiet-20261207T033124Z/results/producer. No broker or DB."""
import argparse
import csv
import json
import sys
from bisect import bisect_right
from pathlib import Path
from statistics import median


# P99 by nearest rank. Work in 100 ns units to compare timestamps near 100 ms.
def p99(values):
    return sorted(values)[len(values) - 1 - len(values) // 100] / 10000


def summarize(path, producers, capacity):
    with path.open() as stream:
        data = json.load(stream)
    r, rows = data['report'], data['results']
    n, drops = r['admittedMessages'], r['droppedBeforeCommit']
    expected = dict(offeredMessages=180000, measurementWindowSeconds=60, offeredMessagesPerSecond=3000, producerBatch=5,
                    producers=producers, producerQueueGroups=capacity, inboxBatch=4, prefetch=256, consumers=8,
                    concurrentBatches=4, encodedBodyBytes=8192, handlerAttempts=n,
                    duplicateDeliveriesObservedThroughLastAck=0, broker='rabbitmq',
                    postgresFsync='on', postgresSynchronousCommit='on', commitWithInsert=False)
    if n + drops != 180000 or len(rows) != n or any(r[k] != v for k, v in expected.items()):
        raise ValueError(f'{path}: wrong configuration or cohort')

    # Producer commit is the client's return, NOT the server's WAL flush. Receipt
    # can precede that return; preserve signed intervals and flag such observations.
    fields = ('scheduledAtMs', 'offeredAtMs', 'producerCommitAtMs', 'producerTransactionMs',
              'brokerReceivedAtMs', 'firstHandlerAtMs', 'businessCommitAtMs', 'acknowledgedAtMs')
    stages = dict.fromkeys(('offer', 'start', 'commit', 'receive', 'handler'), 0)
    limit = 100 * 10000
    before, after, end, ack, wait = [], [], [], [], []
    receipts, entries, commits, settlements, late_deadlines = [], [], [], [], []
    early = after_late = wait_late = slow_own_transaction = 0
    for row in rows:
        due, offer, commit, duration, receive, handler, business, settled = (
            round(row[key] * 10000) for key in fields)
        start = commit - duration
        # Each archived interval is truncated separately to 100 ns.
        if not (due - 1 <= offer <= start + 2 and receive <= handler <= business <= settled):
            raise ValueError(f'{path}: inconsistent timestamps for {row["messageId"]}')
        early += receive < commit
        wait.append(start - offer)
        before.append(commit - due)
        after.append(handler - commit)
        end.append(handler - due)
        ack.append(settled - due)
        after_late += after[-1] > limit
        wait_late += wait[-1] > limit
        receipts.append(receive)
        entries.append(handler)
        commits.append(business)
        settlements.append(settled)
        if receive - commit > limit:
            late_deadlines.append(commit + limit)
        if end[-1] > limit:
            slow_own_transaction += duration > limit // 2
            for name, time in zip(stages, (offer, start, commit, receive, handler)):
                if time - due > limit:
                    stages[name] += 1
                    break

    # Count [callback, ack submission) intervals still open when a message
    # crosses 100 ms without a callback. Not a broker credit measurement.
    receipts.sort()
    entries.sort()
    commits.sort()
    settlements.sort()
    outstanding, pending, executing, acking = [], [], [], []
    for t in late_deadlines:
        received, entered, done, submitted = (
            bisect_right(times, t) for times in (receipts, entries, commits, settlements))
        outstanding.append(received - submitted)
        pending.append(received - entered)
        executing.append(entered - done)
        acking.append(done - submitted)
    # Fixed-time reference, independent of how fast messages are committing.
    # Sample the original 60 s offer window, not the variable drain.
    high_samples = sum(bisect_right(receipts, t) - bisect_right(entries, t) >= 192
                       for t in range(5000, 60 * 1000 * 10000, 10000))
    pre, post = p99(before), p99(after)
    for observed, key in [(pre, 'scheduledToProducerCommitMs'), (post, 'producerCommitToFirstHandlerMs')]:
        if abs(observed - r[key]['p99']) > .0002:
            raise ValueError(f'{path}: {key} p99 differs from report')
    return dict(run=path.stem, admitted=n, drops=drops, historicalScreen=r['sustainableScreen'],
                waitP99=p99(wait), dueCommitP99=pre, commitHandlerP99=post,
                dueHandlerP99=p99(end), dueAckP99=p99(ack), dueHandlerLate=sum(stages.values()),
                **{f'cross_{name}': count for name, count in stages.items()},
                waitLate=wait_late, lateOwnTxOver50=slow_own_transaction,
                commitHandlerLate=after_late, commitReceiveLate=len(late_deadlines),
                openAtLeast90Pct=sum(x >= 231 for x in outstanding),
                openBelow10Pct=sum(x <= 25 for x in outstanding),
                pendingMedian=median(pending) if pending else None,
                executingMedian=median(executing) if executing else None,
                ackingMedian=median(acking) if acking else None,
                pendingAtLeast75Pct=sum(x >= 192 for x in pending),
                highPendingSamples=high_samples, receiveBeforeCommit=early)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('producer', type=Path, help='archived producer directory')
    args = parser.parse_args()
    writer = None
    for arm, producers, capacity in [('queue2048', 4, 2048), ('control', 4, 256),
                                     ('producers8', 8, 256), ('producers16', 16, 256)]:
        for i in range(1, 6):
            summary = summarize(args.producer / f'r{i}-{arm}.json', producers, capacity)
            if writer is None:
                writer = csv.DictWriter(sys.stdout, summary.keys(), lineterminator='\n')
                writer.writeheader()
            writer.writerow(summary)
            sys.stdout.flush()


if __name__ == '__main__':
    main()
