# Micro-optimization benchmarks

Items: `ITEMS in benchmarks/Outbox.Micro/micro.py`. Host class `dedicated`: a difference below 3% is not trusted here. Rounds: 10.

Runtime: .NET 10.0.15 (10.0.15, 10.0.1526.53008). GC: Concurrent Server. CPU: AMD Ryzen 9 9900X. DOTNET_ and COMPlus_ variables of the run: `DOTNET_ROOT=/home/tamas/.dotnet`, `DOTNET_CLI_TELEMETRY_OPTOUT=1`, `DOTNET_CLI_USE_MSBUILD_SERVER=0`, `DOTNET_NOLOGO=1`.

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
| N09 | JSON writer in a thread slot instead of an object pool | applied | none ran | **not measured** |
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
| N26 | RabbitMQ 0.9.1: SemaphoreSlim (shipped, D1) or an own lock instead of the DotNext send lock | informational | none ran | **not measured** |
| N27 | A producer's signal while a relayed drain reads the notifier, against a notifier left pending | informational | none ran | **not measured** |
| N28 | Inbox consumer id: a static first-type cache and a string-free first hash | applied | none ran | **not measured** |
| N29 | AMQP 1.0: a pooled deadline wait instead of Task.WaitAsync and ContinueWith | applied | none ran | **not measured** |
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
| P07 | Stage 1: what a scheduled resume costs the pooling and the shared-pool ValueTask builders | informational | none ran | **not measured** |
| P08 | ProtoPromise adoption: the notifier's wait on an auto-reset event instead of a bounded channel | applied | none ran | **not measured** |
| P09 | ProtoPromise adoption: an intrusive spin-locked pool instead of a locked array or stack | informational | LinkedPool, LockStack | **faster** |

## Every arm

| Item | Case | Arm | Control | Candidate | Allocated | Result | Recommendation |
| --- | --- | --- | --- | --- | --- | --- | --- |
| P09 | Threads=1 | LinkedPool | 19.6 ns (19.6 to 19.7, n=10) | 8.9 ns (8.9 to 9.0, n=10) | 0 B | **faster**: ahead in every round: B better by 54.4% (median of the rounds, +54.3% to +54.6%), ahead in 10 of 10 rounds, needs 3.0% | uncontended cost only |
| P09 | Threads=1 | LockStack | 19.6 ns (19.6 to 19.7, n=10) | 19.3 ns (19.3 to 19.4, n=10) | 0 B | **no difference shown**: ahead in every round, but the gain is below what is needed: B better by 1.6% (median of the rounds, +1.1% to +2.2%), ahead in 10 of 10 rounds, needs 3.0% | uncontended cost only |
| P09 | Threads=4 | LinkedPool | 335.0 ns (304.7 to 362.7, n=10) | 135.1 ns (131.7 to 186.7, n=10) | 0 B | **faster**: ahead in every round: B better by 59.4% (median of the rounds, +44.6% to +62.6%), ahead in 10 of 10 rounds, needs 3.0% | informational: the owner's decision stands |
| P09 | Threads=4 | LockStack | 335.0 ns (304.7 to 362.7, n=10) | 346.2 ns (328.6 to 441.5, n=10) | 0 B | **no difference shown**: ahead in too few rounds (9 are needed): B worse by 7.1% (median of the rounds, -30.4% to +3.3%), ahead in 2 of 10 rounds, needs 3.0% | informational: the owner's decision stands |
| P09 | Threads=8 | LinkedPool | 1,197.9 ns (1,164.7 to 1,467.7, n=10) | 485.3 ns (473.4 to 527.7, n=10) | 0 B | **faster**: ahead in every round: B better by 59.1% (median of the rounds, +56.3% to +66.9%), ahead in 10 of 10 rounds, needs 3.0% | informational: the owner's decision stands |
| P09 | Threads=8 | LockStack | 1,197.9 ns (1,164.7 to 1,467.7, n=10) | 1,381.3 ns (1,175.7 to 1,506.9, n=10) | 0 B | **no difference shown**: ahead in too few rounds (9 are needed): B worse by 15.8% (median of the rounds, -27.5% to +14.7%), ahead in 4 of 10 rounds, needs 3.0% | informational: the owner's decision stands |

## Calibration (A/A)

`ControlAgain` runs the same code as `Control`, so every difference between them is the host's. Ratio is the A/A arm's time against Control's, per round.

| Item | Case | Per-round ratio | Median gain | Ahead | Result |
| --- | --- | --- | --- | --- | --- |
| P09 | Threads=1 | 0.995 to 1.002 | +0.0% | 5 of 10 | no difference shown |
| P09 | Threads=4 | 0.989 to 1.438 | -11.1% | 1 of 10 | oversubscribed: not judged |
| P09 | Threads=8 | 0.837 to 1.257 | -11.8% | 2 of 10 | oversubscribed: not judged |

Suggested threshold for this host: 23.6%, the larger of the class's 3% and twice the worst A/A median gain (11.8%). Advice only: the verdicts above use the class's threshold.
