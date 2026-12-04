# Micro-optimization benchmarks

Items: `ITEMS in benchmarks/Outbox.Micro/micro.py`. Host class `shared`: a difference below 5% is not trusted here. Rounds: 1.

Runtime: .NET 10.0.15 (10.0.15, 10.0.1526.53008). GC: Concurrent Workstation. CPU: Intel Xeon Processor 2.10GHz. DOTNET_ and COMPlus_ variables of the run: not recorded (no environment.txt).

One operation is one batch (see each benchmark's summary), so read the change, not the absolute time. **faster**: ahead in every round (nine of ten) by at least the threshold. **slower**: behind in every round (nine of ten) by at least it. **no difference shown**: neither, on this host. **not measured**: an arm or its control has fewer than 5 rounds. **oversubscribed: not judged**: a case with more contending threads than the runner's cores minus one (physical cores where recorded), shown but not judged; an item with contending threads is judged by its cases above one thread. **not judged: the A/A arm moves more than the candidate**: the case has a `ControlAgain` arm, and in some round it lies further from `Control` than the candidate's median does; the arm does not count toward its item.

**launch modes: owner decides**: the arm or its control is steady within each process (CV below 2%), but its round medians lie more than 15% apart, or a round lies further than the threshold from the arm's median. Its processes landed in different speed modes, which the pairing by round does not cancel, so no recommendation is made. Keeping an applied item or reconsidering a left-out one needs 10 rounds.

| Item | Change | Audit | Arms | Result |
| --- | --- | --- | --- | --- |
| M01 | Read ids from descriptors in the Npgsql store | applied | none ran | **not measured** |
| M02 | Decode the id's timestamp without a big-endian copy | applied | none ran | **not measured** |
| M03 | Size the RabbitMQ and Kafka waiter arrays by the in-flight window | left out | none ran | **not measured** |
| M04 | Pack the dispatcher's private publish result (32 B to 24 B) | applied | none ran | **not measured** |
| M05 | Keep the Npgsql insert holders as values in their list | applied | none ran | **not measured** |
| M06 | Enumerate large values by readonly reference | applied | none ran | **not measured** |
| M07 | Sequential layout for the batch descriptor (64 B to 60 B) | applied | none ran | **not measured** |
| M08 | Compare purge ids with Guid.CompareTo | applied | none ran | **not measured** |
| M09 | Skip zeroing the ownership check's stack scratch | applied | none ran | **not measured** |
| M10 | Fetch a failed row once | applied | none ran | **not measured** |
| M11 | Embed the Dekaf header state in its waiter | applied | none ran | **not measured** |
| M12 | Cap the Dekaf free list and track live waiters | left out | none ran | **not measured** |
| M13 | Value slots in the RabbitMQ channel array | left out | none ran | **not measured** |
| M14 | Value entries for a bound context's pending events | applied | none ran | **not measured** |
| M15 | Return dead-letter rows as values | applied | none ran | **not measured** |
| M16 | Store partition catalog pairs as values | left out | none ran | **not measured** |
| M17 | Format a type id straight to UTF-8 | applied | none ran | **not measured** |
| M18 | Unsafe.SkipInit on the timestamp buffer | applied | none ran | **not measured** |
| M19 | Force inlining of the timestamp reader | left out | none ran | **not measured** |
| M20 | Repack the public retry row's nullable delay | applied | none ran | **not measured** |
| M21 | Search the batch's ids as a span on a routing miss | applied | none ran | **not measured** |
| M22 | Monotonic ULIDs | left out | none ran | **not measured** |
| M23 | Read ids, not rows, in the dispatcher | applied | none ran | **not measured** |
| M24 | Split the Dekaf append result into out values | left out | none ran | **not measured** |
| N01 | Ownership check: one merge walk in batch order, sorts as the fallback | applied | none ran | **not measured** |
| N02 | Copy a batch's ids with one liveness check | applied | none ran | **not measured** |
| N03 | Clear only the outcome slots a batch used | applied | none ran | **not measured** |
| N04 | Fetch the row in Classify only when it is read | applied | none ran | **not measured** |
| N05 | Reserve the payload slab once in CopyFrom | applied | none ran | **not measured** |
| N06 | Content type bytes by format, not by text lookup | applied | none ran | **not measured** |
| N07 | Time-order check on ticks | applied | none ran | **not measured** |
| N08 | Type id from a generic static field | applied | none ran | **not measured** |
| N09 | JSON writer in a thread slot instead of an object pool | applied | ThreadSlot, ThreadSlotAlternating | **not measured** |
| N11 | Read batch.Count once per in-flight window | applied | none ran | **not measured** |
| N12 | Five clock readings per batch instead of eight | applied | none ran | **not measured** |
| N13 | Pending flag in front of the notifier's channel | applied | none ran | **not measured** |
| N14 | Kafka: return the waiter's task instead of awaiting it | applied | none ran | **not measured** |
| N15 | NATS and AMQP 1.0: one state machine per publish instead of two | applied | none ran | **not measured** |
| N16 | Kafka: in-flight set as a slot list, count outside the lock | applied | none ran | **not measured** |
| N17 | RabbitMQ: count sends with interlocked operations | applied | none ran | **not measured** |
| N18 | RabbitMQ: unconfirmed sends in a ring by sequence number | applied | none ran | **not measured** |
| N19 | Batch writer: clear only the inserts a unit bound | applied | none ran | **not measured** |
| N20 | EF unit of work: compare-exchange instead of a semaphore | applied | none ran | **not measured** |
| N21 | One clock reading per unit of work | applied | none ran | **not measured** |
| N22 | Per-type serializers: what a selector costs the Array writer | informational | none ran | **not measured** |
| N23 | Wolverine: wait for a pending send with Task.WaitAsync or ValueTaskSupplement WhenAny | applied | none ran | **not measured** |
| N24 | Kafka: keep a second payload array for alternating lengths | applied | none ran | **not measured** |
| N25 | AMQP 1.0: count sends with interlocked operations instead of a read lock | applied | none ran | **not measured** |
| N26 | RabbitMQ 0.9.1: SemaphoreSlim (shipped, D1) or an own lock instead of the DotNext send lock | informational | Own, Semaphore | **not measured** |
| N27 | A producer's signal while a relayed drain reads the notifier, against a notifier left pending | informational | Relayed | **not measured** |
| I01 | Interop: the MassTransit envelope against the stored bytes, per message | new | none ran | **not measured** |
| I02 | Interop: a Wolverine-native AMQP property setup against a plain one | new | none ran | **not measured** |
| I03 | Interop: AMQP 1.0 Wolverine-native message construction against plain JSON | new | none ran | **not measured** |
| I04 | Interop: Confluent Kafka MassTransit rider header setup against plain JSON | new | none ran | **not measured** |
| I05 | Interop: Dekaf Kafka MassTransit rider header setup against plain JSON | new | none ran | **not measured** |
| I06 | Interop: NATS Wolverine-native header setup against plain JSON | new | none ran | **not measured** |
| P01 | ProtoPromise: the per-message publish method as async Promise, Task and ValueTask | new | none ran | **not measured** |
| P03 | ProtoPromise: the RabbitMQ publisher's two async layers per message as promises | new | none ran | **not measured** |
| P04 | ProtoPromise: the per-message publish method with confirms on another thread | new | none ran | **not measured** |
| P06 | ProtoPromise: AsyncLock instead of DotNext's AsyncExclusiveLock for the send lock | new | none ran | **not measured** |

## Every arm

| Item | Case | Arm | Control | Candidate | Allocated | Result | Recommendation |
| --- | --- | --- | --- | --- | --- | --- | --- |
| N09 | one case | ThreadSlot | 25,101.7 µs (25,101.7 to 25,101.7, n=1) | 24,193.9 µs (24,193.9 to 24,193.9, n=1) | 0 B | **not measured**: 1 rounds measured both arms, 5 are needed | measure again |
| N09 | one case | ThreadSlotAlternating (against ControlAlternating) | 38,295.9 µs (38,295.9 to 38,295.9, n=1) | 24,050.8 µs (24,050.8 to 24,050.8, n=1) | 0 B to 272 B | **not measured**: 1 rounds measured both arms, 5 are needed | measure again |
| N26 | Tasks=1, Hold=Sync | Own | 3,318.9 µs (3,318.9 to 3,318.9, n=1) | 2,153.7 µs (2,153.7 to 2,153.7, n=1) | 64 B | **not measured**: 1 rounds measured both arms, 5 are needed | measure again |
| N26 | Tasks=1, Hold=Sync | Semaphore | 3,318.9 µs (3,318.9 to 3,318.9, n=1) | 1,428.8 µs (1,428.8 to 1,428.8, n=1) | 64 B | **not measured**: 1 rounds measured both arms, 5 are needed | measure again |
| N26 | Tasks=1, Hold=Try | Own | 2,909.7 µs (2,909.7 to 2,909.7, n=1) | 1,323.5 µs (1,323.5 to 1,323.5, n=1) | 64 B | **not measured**: 1 rounds measured both arms, 5 are needed | measure again |
| N26 | Tasks=1, Hold=Try | Semaphore | 2,909.7 µs (2,909.7 to 2,909.7, n=1) | 1,565.5 µs (1,565.5 to 1,565.5, n=1) | 64 B to 400 B | **not measured**: 1 rounds measured both arms, 5 are needed | measure again |
| N26 | Tasks=1, Hold=Yield | Own | 10,352.2 µs (10,352.2 to 10,352.2, n=1) | 5,228.0 µs (5,228.0 to 5,228.0, n=1) | 232 B to 264 B | **not measured**: 1 rounds measured both arms, 5 are needed | measure again |
| N26 | Tasks=1, Hold=Yield | Semaphore | 10,352.2 µs (10,352.2 to 10,352.2, n=1) | 8,111.9 µs (8,111.9 to 8,111.9, n=1) | 232 B to 224 B | **not measured**: 1 rounds measured both arms, 5 are needed | measure again |
| N26 | Tasks=4, Hold=Sync | Own | 3,569.2 µs (3,569.2 to 3,569.2, n=1) | 2,004.9 µs (2,004.9 to 2,004.9, n=1) | 136 B | **not measured**: 1 rounds measured both arms, 5 are needed | measure again |
| N26 | Tasks=4, Hold=Sync | Semaphore | 3,569.2 µs (3,569.2 to 3,569.2, n=1) | 1,616.7 µs (1,616.7 to 1,616.7, n=1) | 136 B | **not measured**: 1 rounds measured both arms, 5 are needed | measure again |
| N26 | Tasks=4, Hold=Try | Own | 2,820.9 µs (2,820.9 to 2,820.9, n=1) | 1,845.7 µs (1,845.7 to 1,845.7, n=1) | 136 B | **not measured**: 1 rounds measured both arms, 5 are needed | measure again |
| N26 | Tasks=4, Hold=Try | Semaphore | 2,820.9 µs (2,820.9 to 2,820.9, n=1) | 1,598.8 µs (1,598.8 to 1,598.8, n=1) | 136 B | **not measured**: 1 rounds measured both arms, 5 are needed | measure again |
| N26 | Tasks=4, Hold=Yield | Own | 15,146.0 µs (15,146.0 to 15,146.0, n=1) | 6,601.0 µs (6,601.0 to 6,601.0, n=1) | 680 B to 744 B | **not measured**: 1 rounds measured both arms, 5 are needed | measure again |
| N26 | Tasks=4, Hold=Yield | Semaphore | 15,146.0 µs (15,146.0 to 15,146.0, n=1) | 11,932.8 µs (11,932.8 to 11,932.8, n=1) | 680 B to 388,520 B | **not measured**: 1 rounds measured both arms, 5 are needed | measure again |
| N26 | Tasks=8, Hold=Sync | Own | 3,430.2 µs (3,430.2 to 3,430.2, n=1) | 1,941.6 µs (1,941.6 to 1,941.6, n=1) | 136 B | **not measured**: 1 rounds measured both arms, 5 are needed | measure again |
| N26 | Tasks=8, Hold=Sync | Semaphore | 3,430.2 µs (3,430.2 to 3,430.2, n=1) | 1,618.2 µs (1,618.2 to 1,618.2, n=1) | 136 B | **not measured**: 1 rounds measured both arms, 5 are needed | measure again |
| N26 | Tasks=8, Hold=Try | Own | 2,557.2 µs (2,557.2 to 2,557.2, n=1) | 1,621.0 µs (1,621.0 to 1,621.0, n=1) | 136 B | **not measured**: 1 rounds measured both arms, 5 are needed | measure again |
| N26 | Tasks=8, Hold=Try | Semaphore | 2,557.2 µs (2,557.2 to 2,557.2, n=1) | 2,230.4 µs (2,230.4 to 2,230.4, n=1) | 136 B | **not measured**: 1 rounds measured both arms, 5 are needed | measure again |
| N26 | Tasks=8, Hold=Yield | Own | 21,459.5 µs (21,459.5 to 21,459.5, n=1) | 7,098.8 µs (7,098.8 to 7,098.8, n=1) | 5,040 B to 3,456 B | **not measured**: 1 rounds measured both arms, 5 are needed | measure again |
| N26 | Tasks=8, Hold=Yield | Semaphore | 21,459.5 µs (21,459.5 to 21,459.5, n=1) | 9,705.5 µs (9,705.5 to 9,705.5, n=1) | 5,040 B to 386,944 B | **not measured**: 1 rounds measured both arms, 5 are needed | measure again |
| N27 | Threads=1 | Relayed | 359.1 µs (359.1 to 359.1, n=1) | 1,056.9 µs (1,056.9 to 1,056.9, n=1) | 0 B | **not measured**: 1 rounds measured both arms, 5 are needed | measure again |
| N27 | Threads=16 | Relayed | 1,648.3 µs (1,648.3 to 1,648.3, n=1) | 3,139.7 µs (3,139.7 to 3,139.7, n=1) | 0 B to 64 B | **oversubscribed: not judged**: more threads than the runner's 4 cores minus one; 1 rounds measured both arms, 5 are needed | not judged |
| N27 | Threads=4 | Relayed | 945.3 µs (945.3 to 945.3, n=1) | 2,428.3 µs (2,428.3 to 2,428.3, n=1) | 0 B | **oversubscribed: not judged**: more threads than the runner's 4 cores minus one; 1 rounds measured both arms, 5 are needed | not judged |

## Calibration (A/A)

`ControlAgain` runs the same code as `Control`, so every difference between them is the host's. Ratio is the A/A arm's time against Control's, per round.

| Item | Case | Per-round ratio | Median gain | Ahead | Result |
| --- | --- | --- | --- | --- | --- |
| N27 | Threads=1 | 1.099 to 1.099 | -9.9% | 0 of 1 | not measured |
| N27 | Threads=16 | 1.281 to 1.281 | -28.1% | 0 of 1 | oversubscribed: not judged |
| N27 | Threads=4 | 1.207 to 1.207 | -20.7% | 0 of 1 | oversubscribed: not judged |

Suggested threshold for this host: 56.3%, the larger of the class's 5% and twice the worst A/A median gain (28.1%). Advice only: the verdicts above use the class's threshold.
