# Micro-optimization benchmarks

Items: `docs/performance/micro-optimization-audit.md`. Host class `shared`: a difference below 5% is not trusted here. Rounds: 10.

Runtime: .NET 10.0.15 (10.0.15, 10.0.1526.53008). GC: Concurrent Workstation. CPU: AMD Ryzen 9 9900X. DOTNET_ and COMPlus_ variables of the run: none set.

One operation is one batch (see each benchmark's summary), so read the change, not the absolute time. **faster**: ahead in every round (nine of ten) by at least the threshold. **slower**: behind in every round (nine of ten) by at least it. **no difference shown**: neither, on this host. **not measured**: an arm or its control has fewer than 5 rounds. **oversubscribed: not judged**: a case with more contending threads than the runner's cores minus one (physical cores where recorded), shown but not judged; an item with contending threads is judged by its cases above one thread. **not judged: the A/A arm moves more than the candidate**: the case has a `ControlAgain` arm, and in some round it lies further from `Control` than the candidate's median does; the arm does not count toward its item.

**launch modes: owner decides**: the arm or its control is steady within each process (CV below 2%), but its round medians lie more than 15% apart, or a round lies further than the threshold from the arm's median. Its processes landed in different speed modes, which the pairing by round does not cancel, so no recommendation is made. Keeping an applied item or reconsidering a left-out one needs 10 rounds.

| Item | Change | Audit | Arms | Result |
| --- | --- | --- | --- | --- |
| M01 | Read ids from descriptors in the Npgsql store | applied | none ran | **not measured** |
| M02 | Decode the id's timestamp without a big-endian copy | applied | none ran | **not measured** |
| M03 | Size the RabbitMQ and Kafka waiter arrays by the in-flight window | follow-up | none ran | **not measured** |
| M04 | Pack the dispatcher's private publish result (32 B to 24 B) | applied | none ran | **not measured** |
| M05 | Keep the Npgsql insert holders as values in their list | applied | none ran | **not measured** |
| M06 | Enumerate large values by readonly reference | applied | none ran | **not measured** |
| M07 | Sequential layout for the batch descriptor (64 B to 60 B) | applied | none ran | **not measured** |
| M08 | Compare purge ids with Guid.CompareTo | applied | none ran | **not measured** |
| M09 | Skip zeroing the ownership check's stack scratch | applied | none ran | **not measured** |
| M10 | Fetch a failed row once | applied | none ran | **not measured** |
| M11 | Embed the Dekaf header state in its waiter | follow-up | none ran | **not measured** |
| M12 | Cap the Dekaf free list and track live waiters | follow-up | none ran | **not measured** |
| M13 | Value slots in the RabbitMQ channel array | follow-up | none ran | **not measured** |
| M14 | Value entries for a bound context's pending events | follow-up | none ran | **not measured** |
| M15 | Return dead-letter rows as values | follow-up | none ran | **not measured** |
| M16 | Store partition catalog pairs as values | follow-up | none ran | **not measured** |
| M17 | Format a type id straight to UTF-8 | follow-up | none ran | **not measured** |
| M18 | Unsafe.SkipInit on the timestamp buffer | applied | none ran | **not measured** |
| M19 | Force inlining of the timestamp reader | left out | none ran | **not measured** |
| M20 | Repack the public retry row's nullable delay | applied | none ran | **not measured** |
| M21 | Search the batch's ids as a span on a routing miss | applied | none ran | **not measured** |
| M22 | Monotonic ULIDs | left out | none ran | **not measured** |
| M23 | Read ids, not rows, in the dispatcher | follow-up | none ran | **not measured** |
| M24 | Split the Dekaf append result into out values | left out | none ran | **not measured** |
| N01 | Ownership check: one merge walk in batch order, sorts as the fallback | applied | none ran | **not measured** |
| N02 | Copy a batch's ids with one liveness check | new | none ran | **not measured** |
| N03 | Clear only the outcome slots a batch used | new | none ran | **not measured** |
| N04 | Fetch the row in Classify only when it is read | new | none ran | **not measured** |
| N05 | Reserve the payload slab once in CopyFrom | new | none ran | **not measured** |
| N06 | Content type bytes by format, not by text lookup | new | none ran | **not measured** |
| N07 | Time-order check on ticks | new | none ran | **not measured** |
| N08 | Type id from a generic static field | new | none ran | **not measured** |
| N09 | JSON writer in a thread slot instead of an object pool | new | none ran | **not measured** |
| N11 | Read batch.Count once per in-flight window | new | none ran | **not measured** |
| N12 | Five clock readings per batch instead of eight | new | none ran | **not measured** |
| N13 | Pending flag in front of the notifier's channel | new | none ran | **not measured** |
| N14 | Kafka: return the waiter's task instead of awaiting it | new | none ran | **not measured** |
| N15 | NATS and AMQP 1.0: one state machine per publish instead of two | new | none ran | **not measured** |
| N16 | Kafka: in-flight set as a slot list, count outside the lock | new | none ran | **not measured** |
| N17 | RabbitMQ: count sends with interlocked operations | new | none ran | **not measured** |
| N18 | RabbitMQ: unconfirmed sends in a ring by sequence number | new | none ran | **not measured** |
| N19 | Batch writer: clear only the inserts a unit bound | new | none ran | **not measured** |
| N20 | EF unit of work: compare-exchange instead of a semaphore | new | none ran | **not measured** |
| N21 | One clock reading per unit of work | new | none ran | **not measured** |
| N22 | Per-type serializers: what a selector costs the Array writer | new | none ran | **not measured** |
| N23 | Wolverine: wait for a pending send with Task.WaitAsync or ValueTaskSupplement WhenAny | new | none ran | **not measured** |
| N24 | Kafka: keep a second payload array for alternating lengths | applied | none ran | **not measured** |
| N25 | AMQP 1.0: count sends with interlocked operations instead of a read lock | new | none ran | **not measured** |
| N26 | RabbitMQ 0.9.1: SemaphoreSlim instead of the DotNext send lock | informational | none ran | **not measured** |
| I01 | Interop: the MassTransit envelope against the stored bytes, per message | new | none ran | **not measured** |
| I02 | Interop: a Wolverine-native AMQP property setup against a plain one | new | none ran | **not measured** |
| I03 | Interop: AMQP 1.0 Wolverine-native message construction against plain JSON | new | none ran | **not measured** |
| I04 | Interop: Confluent Kafka MassTransit rider header setup against plain JSON | new | none ran | **not measured** |
| I05 | Interop: Dekaf Kafka MassTransit rider header setup against plain JSON | new | none ran | **not measured** |
| I06 | Interop: NATS Wolverine-native header setup against plain JSON | new | none ran | **not measured** |
| P01 | ProtoPromise: the per-message publish method as async Promise, Task and ValueTask | new | AsyncPromise, DefaultValueTask, PlainTask, PromiseAsValueTask, PromiseFlowingContext | **faster** |
| P02 | ProtoPromise: a phase deadline from CancelationSource instead of the reused source | new | CancelationSourceToBcl, ProtoTokenOnly | **slower** |
| P03 | ProtoPromise: the RabbitMQ publisher's two async layers per message as promises | new | PromiseFlowingContext, PromiseInnerLayer, PromiseLayers | **no difference shown** |
| P04 | ProtoPromise: the per-message publish method with confirms on another thread | new | AsyncPromise, PlainTask, PromiseAsValueTask, PromiseFlowingContext | **no difference shown** |
| P05 | ProtoPromise: the inbox repository's begin and commit as promises behind ValueTask | new | PromiseAsValueTask, PromiseFlowingContext | **slower** |
| P06 | ProtoPromise: AsyncLock instead of DotNext's AsyncExclusiveLock for the send lock | new | ProtoPromiseAsyncLock, Semaphore | **faster** |

## Every arm

| Item | Case | Arm | Control | Candidate | Allocated | Result | Recommendation |
| --- | --- | --- | --- | --- | --- | --- | --- |
| P01 | InFlight=1, Pending=False | AsyncPromise | 19.7 ns (19.6 to 20.3, n=10) | 18.6 ns (17.7 to 25.2, n=10) | 0 B | **not judged: the A/A arm moves more than the candidate**: not judged: the A/A arm moves more than the candidate | not judged |
| P01 | InFlight=1, Pending=False | DefaultValueTask | 19.7 ns (19.6 to 20.3, n=10) | 19.0 ns (18.1 to 32.2, n=10) | 0 B | **no difference shown**: ahead in enough rounds (9 are needed), but the gain is below what is needed: B better by 3.6% (median of the rounds, -61.7% to +10.6%), ahead in 9 of 10 rounds, needs 5.0% | launch modes: owner decides |
| P01 | InFlight=1, Pending=False | PlainTask | 19.7 ns (19.6 to 20.3, n=10) | 15.6 ns (15.5 to 25.7, n=10) | 0 B | **not judged: the A/A arm moves more than the candidate**: not judged: the A/A arm moves more than the candidate | not judged |
| P01 | InFlight=1, Pending=False | PromiseAsValueTask | 19.7 ns (19.6 to 20.3, n=10) | 18.5 ns (17.7 to 27.9, n=10) | 0 B | **no difference shown**: ahead in too few rounds (9 are needed): B better by 6.1% (median of the rounds, -41.9% to +10.7%), ahead in 7 of 10 rounds, needs 5.0% | drop, or measure on a quieter host |
| P01 | InFlight=1, Pending=False | PromiseFlowingContext | 19.7 ns (19.6 to 20.3, n=10) | 19.9 ns (19.5 to 20.8, n=10) | 0 B | **no difference shown**: ahead in too few rounds (9 are needed): B worse by 0.8% (median of the rounds, -4.6% to +2.2%), ahead in 3 of 10 rounds, needs 5.0% | drop, or measure on a quieter host |
| P01 | InFlight=1, Pending=True | AsyncPromise | 45.1 ns (44.5 to 50.1, n=10) | 46.9 ns (46.2 to 58.9, n=10) | 0 B | **no difference shown**: ahead in too few rounds (9 are needed): B worse by 4.6% (median of the rounds, -24.5% to +7.8%), ahead in 2 of 10 rounds, needs 5.0% | launch modes: owner decides |
| P01 | InFlight=1, Pending=True | DefaultValueTask | 45.1 ns (44.5 to 50.1, n=10) | 52.5 ns (51.6 to 63.0, n=10) | 0 B to 152 B | **slower**: B is behind in every round: B worse by 15.7% (median of the rounds, -41.0% to -6.1%), ahead in 0 of 10 rounds, needs 5.0% | drop |
| P01 | InFlight=1, Pending=True | PlainTask | 45.1 ns (44.5 to 50.1, n=10) | 53.6 ns (52.8 to 60.9, n=10) | 0 B to 152 B | **slower**: B is behind in every round: B worse by 19.5% (median of the rounds, -36.4% to -6.3%), ahead in 0 of 10 rounds, needs 5.0% | drop |
| P01 | InFlight=1, Pending=True | PromiseAsValueTask | 45.1 ns (44.5 to 50.1, n=10) | 62.6 ns (62.0 to 65.1, n=10) | 0 B | **slower**: B is behind in every round: B worse by 38.6% (median of the rounds, -43.9% to -28.5%), ahead in 0 of 10 rounds, needs 5.0% | drop |
| P01 | InFlight=1, Pending=True | PromiseFlowingContext | 45.1 ns (44.5 to 50.1, n=10) | 53.0 ns (50.5 to 63.2, n=10) | 0 B | **slower**: B is behind in every round: B worse by 16.4% (median of the rounds, -35.6% to -4.4%), ahead in 0 of 10 rounds, needs 5.0% | launch modes: owner decides |
| P01 | InFlight=16, Pending=False | AsyncPromise | 14.6 ns (14.5 to 19.8, n=10) | 14.1 ns (13.7 to 24.6, n=10) | 0 B | **no difference shown**: ahead in too few rounds (9 are needed): B better by 3.5% (median of the rounds, -69.9% to +30.8%), ahead in 8 of 10 rounds, needs 5.0% | launch modes: owner decides |
| P01 | InFlight=16, Pending=False | DefaultValueTask | 14.6 ns (14.5 to 19.8, n=10) | 14.6 ns (14.4 to 18.4, n=10) | 0 B | **no difference shown**: ahead in too few rounds (9 are needed): B better by 0.7% (median of the rounds, -27.5% to +26.3%), ahead in 7 of 10 rounds, needs 5.0% | launch modes: owner decides |
| P01 | InFlight=16, Pending=False | PlainTask | 14.6 ns (14.5 to 19.8, n=10) | 16.3 ns (15.5 to 26.0, n=10) | 0 B | **no difference shown**: ahead in too few rounds (9 are needed): B worse by 11.5% (median of the rounds, -79.1% to +17.9%), ahead in 2 of 10 rounds, needs 5.0% | launch modes: owner decides |
| P01 | InFlight=16, Pending=False | PromiseAsValueTask | 14.6 ns (14.5 to 19.8, n=10) | 14.0 ns (13.9 to 14.0, n=10) | 0 B | **no difference shown**: ahead in every round, but the gain is below what is needed: B better by 4.5% (median of the rounds, +3.2% to +29.7%), ahead in 10 of 10 rounds, needs 5.0% | launch modes: owner decides |
| P01 | InFlight=16, Pending=False | PromiseFlowingContext | 14.6 ns (14.5 to 19.8, n=10) | 14.2 ns (13.9 to 26.2, n=10) | 0 B | **no difference shown**: ahead in too few rounds (9 are needed): B better by 3.1% (median of the rounds, -45.2% to +29.6%), ahead in 8 of 10 rounds, needs 5.0% | launch modes: owner decides |
| P01 | InFlight=16, Pending=True | AsyncPromise | 54.3 ns (53.2 to 58.0, n=10) | 48.8 ns (48.0 to 59.8, n=10) | 133 B to 0 B | **faster**: ahead in enough rounds (9 are needed): B better by 10.3% (median of the rounds, -3.3% to +15.8%), ahead in 9 of 10 rounds, needs 5.0% | launch modes: owner decides |
| P01 | InFlight=16, Pending=True | DefaultValueTask | 54.3 ns (53.2 to 58.0, n=10) | 53.9 ns (53.0 to 56.9, n=10) | 133 B to 152 B | **no difference shown**: ahead in too few rounds (9 are needed): B better by 1.3% (median of the rounds, -7.1% to +6.6%), ahead in 8 of 10 rounds, needs 5.0% | launch modes: owner decides |
| P01 | InFlight=16, Pending=True | PlainTask | 54.3 ns (53.2 to 58.0, n=10) | 53.8 ns (51.5 to 63.2, n=10) | 133 B to 152 B | **no difference shown**: ahead in too few rounds (9 are needed): B better by 0.6% (median of the rounds, -16.2% to +10.4%), ahead in 6 of 10 rounds, needs 5.0% | launch modes: owner decides |
| P01 | InFlight=16, Pending=True | PromiseAsValueTask | 54.3 ns (53.2 to 58.0, n=10) | 62.4 ns (62.0 to 67.6, n=10) | 133 B to 0 B | **slower**: B is behind in every round: B worse by 14.2% (median of the rounds, -25.0% to -7.8%), ahead in 0 of 10 rounds, needs 5.0% | owner decides |
| P01 | InFlight=16, Pending=True | PromiseFlowingContext | 54.3 ns (53.2 to 58.0, n=10) | 50.7 ns (50.2 to 55.1, n=10) | 133 B to 0 B | **no difference shown**: ahead in too few rounds (9 are needed): B better by 6.4% (median of the rounds, -2.9% to +13.4%), ahead in 8 of 10 rounds, needs 5.0% | launch modes: owner decides |
| P01 | InFlight=64, Pending=False | AsyncPromise | 14.7 ns (14.5 to 24.2, n=10) | 14.2 ns (14.0 to 19.0, n=10) | 0 B | **no difference shown**: ahead in enough rounds (9 are needed), but the gain is below what is needed: B better by 3.8% (median of the rounds, -28.3% to +41.1%), ahead in 9 of 10 rounds, needs 5.0% | launch modes: owner decides |
| P01 | InFlight=64, Pending=False | DefaultValueTask | 14.7 ns (14.5 to 24.2, n=10) | 14.7 ns (14.7 to 22.4, n=10) | 0 B | **no difference shown**: ahead in too few rounds (9 are needed): B worse by 0.3% (median of the rounds, -51.7% to +39.3%), ahead in 5 of 10 rounds, needs 5.0% | launch modes: owner decides |
| P01 | InFlight=64, Pending=False | PlainTask | 14.7 ns (14.5 to 24.2, n=10) | 16.6 ns (15.9 to 23.2, n=10) | 0 B | **not judged: the A/A arm moves more than the candidate**: not judged: the A/A arm moves more than the candidate | not judged |
| P01 | InFlight=64, Pending=False | PromiseAsValueTask | 14.7 ns (14.5 to 24.2, n=10) | 14.2 ns (14.2 to 18.3, n=10) | 0 B | **no difference shown**: ahead in enough rounds (9 are needed), but the gain is below what is needed: B better by 3.4% (median of the rounds, -25.4% to +41.2%), ahead in 9 of 10 rounds, needs 5.0% | launch modes: owner decides |
| P01 | InFlight=64, Pending=False | PromiseFlowingContext | 14.7 ns (14.5 to 24.2, n=10) | 14.3 ns (14.0 to 27.2, n=10) | 0 B | **no difference shown**: ahead in too few rounds (9 are needed): B better by 3.7% (median of the rounds, -87.0% to +40.9%), ahead in 8 of 10 rounds, needs 5.0% | launch modes: owner decides |
| P01 | InFlight=64, Pending=True | AsyncPromise | 53.8 ns (53.3 to 57.1, n=10) | 49.0 ns (48.0 to 60.3, n=10) | 147 B to 0 B | **no difference shown**: ahead in too few rounds (9 are needed): B better by 8.4% (median of the rounds, -11.6% to +10.8%), ahead in 7 of 10 rounds, needs 5.0% | launch modes: owner decides |
| P01 | InFlight=64, Pending=True | DefaultValueTask | 53.8 ns (53.3 to 57.1, n=10) | 54.1 ns (52.4 to 63.6, n=10) | 147 B to 152 B | **no difference shown**: ahead in too few rounds (9 are needed): B better by 0.1% (median of the rounds, -19.3% to +5.2%), ahead in 5 of 10 rounds, needs 5.0% | launch modes: owner decides |
| P01 | InFlight=64, Pending=True | PlainTask | 53.8 ns (53.3 to 57.1, n=10) | 53.3 ns (52.1 to 61.0, n=10) | 147 B to 152 B | **no difference shown**: ahead in too few rounds (9 are needed): B better by 1.2% (median of the rounds, -13.9% to +8.0%), ahead in 6 of 10 rounds, needs 5.0% | launch modes: owner decides |
| P01 | InFlight=64, Pending=True | PromiseAsValueTask | 53.8 ns (53.3 to 57.1, n=10) | 62.8 ns (61.8 to 63.5, n=10) | 147 B to 0 B | **slower**: B is behind in every round: B worse by 16.4% (median of the rounds, -18.0% to -10.1%), ahead in 0 of 10 rounds, needs 5.0% | owner decides |
| P01 | InFlight=64, Pending=True | PromiseFlowingContext | 53.8 ns (53.3 to 57.1, n=10) | 50.7 ns (50.2 to 61.4, n=10) | 147 B to 0 B | **no difference shown**: ahead in too few rounds (9 are needed): B better by 5.8% (median of the rounds, -15.2% to +7.9%), ahead in 8 of 10 rounds, needs 5.0% | launch modes: owner decides |
| P02 | one case | CancelationSourceToBcl | 37.6 ns (37.2 to 38.6, n=10) | 294.2 ns (292.6 to 306.3, n=10) | 0 B to 86 B | **slower**: B is behind in every round: B worse by 682.1% (median of the rounds, -702.5% to -663.9%), ahead in 0 of 10 rounds, needs 5.0% | drop |
| P02 | one case | ProtoTokenOnly | 37.6 ns (37.2 to 38.6, n=10) | 156.6 ns (156.2 to 158.0, n=10) | 0 B | **slower**: B is behind in every round: B worse by 316.3% (median of the rounds, -321.0% to -307.9%), ahead in 0 of 10 rounds, needs 5.0% | drop |
| P03 | LockPending=False | PromiseFlowingContext | 94.2 ns (91.9 to 97.0, n=10) | 112.9 ns (110.6 to 126.0, n=10) | 280 B to 0 B | **slower**: B is behind in every round: B worse by 19.1% (median of the rounds, -35.8% to -16.0%), ahead in 0 of 10 rounds, needs 5.0% | owner decides |
| P03 | LockPending=False | PromiseInnerLayer | 94.2 ns (91.9 to 97.0, n=10) | 97.7 ns (95.6 to 100.3, n=10) | 280 B to 210 B | **no difference shown**: ahead in too few rounds (9 are needed): B worse by 3.5% (median of the rounds, -5.3% to -0.3%), ahead in 0 of 10 rounds, needs 5.0% | apply |
| P03 | LockPending=False | PromiseLayers | 94.2 ns (91.9 to 97.0, n=10) | 105.6 ns (104.5 to 114.1, n=10) | 280 B to 0 B | **slower**: B is behind in every round: B worse by 12.9% (median of the rounds, -19.7% to -8.1%), ahead in 0 of 10 rounds, needs 5.0% | owner decides |
| P03 | LockPending=True | PromiseFlowingContext | 119.6 ns (114.6 to 123.2, n=10) | 134.5 ns (129.7 to 155.7, n=10) | 280 B to 0 B | **slower**: B is behind in every round: B worse by 12.9% (median of the rounds, -30.5% to -5.6%), ahead in 0 of 10 rounds, needs 5.0% | owner decides |
| P03 | LockPending=True | PromiseInnerLayer | 119.6 ns (114.6 to 123.2, n=10) | 115.1 ns (111.7 to 134.4, n=10) | 280 B to 210 B | **no difference shown**: ahead in too few rounds (9 are needed): B better by 2.4% (median of the rounds, -14.5% to +8.0%), ahead in 8 of 10 rounds, needs 5.0% | launch modes: owner decides |
| P03 | LockPending=True | PromiseLayers | 119.6 ns (114.6 to 123.2, n=10) | 121.2 ns (119.4 to 126.0, n=10) | 280 B to 0 B | **no difference shown**: ahead in too few rounds (9 are needed): B worse by 0.4% (median of the rounds, -7.4% to +1.7%), ahead in 5 of 10 rounds, needs 5.0% | apply |
| P04 | InFlight=1 | AsyncPromise | 305.9 ns (255.8 to 314.3, n=10) | 298.7 ns (279.4 to 308.3, n=10) | 0 B | **no difference shown**: ahead in enough rounds (9 are needed), but the gain is below what is needed: B better by 1.7% (median of the rounds, -14.0% to +8.7%), ahead in 9 of 10 rounds, needs 5.0% | drop, or measure on a quieter host |
| P04 | InFlight=1 | PlainTask | 305.9 ns (255.8 to 314.3, n=10) | 355.4 ns (260.9 to 394.7, n=10) | 0 B to 152 B | **no difference shown**: ahead in too few rounds (9 are needed): B worse by 16.2% (median of the rounds, -39.4% to +14.6%), ahead in 2 of 10 rounds, needs 5.0% | drop |
| P04 | InFlight=1 | PromiseAsValueTask | 305.9 ns (255.8 to 314.3, n=10) | 334.5 ns (309.8 to 336.9, n=10) | 0 B | **not judged: the A/A arm moves more than the candidate**: not judged: the A/A arm moves more than the candidate | not judged |
| P04 | InFlight=1 | PromiseFlowingContext | 305.9 ns (255.8 to 314.3, n=10) | 291.9 ns (271.5 to 339.7, n=10) | 0 B | **no difference shown**: ahead in too few rounds (9 are needed): B better by 5.6% (median of the rounds, -20.5% to +11.3%), ahead in 7 of 10 rounds, needs 5.0% | drop, or measure on a quieter host |
| P04 | InFlight=16 | AsyncPromise | 87.2 ns (83.9 to 90.0, n=10) | 83.2 ns (80.2 to 85.5, n=10) | 133 B to 0 B | **no difference shown**: ahead in every round, but the gain is below what is needed: B better by 4.6% (median of the rounds, +1.9% to +7.5%), ahead in 10 of 10 rounds, needs 5.0% | apply |
| P04 | InFlight=16 | PlainTask | 87.2 ns (83.9 to 90.0, n=10) | 85.0 ns (84.0 to 86.4, n=10) | 133 B to 152 B | **no difference shown**: ahead in enough rounds (9 are needed), but the gain is below what is needed: B better by 2.3% (median of the rounds, -1.7% to +5.5%), ahead in 9 of 10 rounds, needs 5.0% | drop |
| P04 | InFlight=16 | PromiseAsValueTask | 87.2 ns (83.9 to 90.0, n=10) | 97.0 ns (92.2 to 100.3, n=10) | 133 B to 0 B | **slower**: B is behind in every round: B worse by 11.0% (median of the rounds, -15.7% to -4.6%), ahead in 0 of 10 rounds, needs 5.0% | owner decides |
| P04 | InFlight=16 | PromiseFlowingContext | 87.2 ns (83.9 to 90.0, n=10) | 89.4 ns (82.2 to 91.1, n=10) | 133 B to 0 B | **no difference shown**: ahead in too few rounds (9 are needed): B worse by 0.6% (median of the rounds, -7.3% to +4.9%), ahead in 4 of 10 rounds, needs 5.0% | apply |
| P05 | Deliveries=1 | PromiseAsValueTask | 147.1 ns (144.8 to 150.8, n=10) | 173.8 ns (171.9 to 184.9, n=10) | 144 B | **slower**: B is behind in every round: B worse by 17.6% (median of the rounds, -26.6% to -14.4%), ahead in 0 of 10 rounds, needs 5.0% | drop |
| P05 | Deliveries=1 | PromiseFlowingContext | 147.1 ns (144.8 to 150.8, n=10) | 188.1 ns (184.2 to 206.5, n=10) | 144 B | **slower**: B is behind in every round: B worse by 28.1% (median of the rounds, -40.0% to -22.8%), ahead in 0 of 10 rounds, needs 5.0% | drop |
| P05 | Deliveries=16 | PromiseAsValueTask | 156.0 ns (151.9 to 167.0, n=10) | 171.4 ns (169.6 to 183.6, n=10) | 410 B to 144 B | **slower**: B is behind in every round: B worse by 10.4% (median of the rounds, -20.8% to -5.6%), ahead in 0 of 10 rounds, needs 5.0% | owner decides |
| P05 | Deliveries=16 | PromiseFlowingContext | 156.0 ns (151.9 to 167.0, n=10) | 184.4 ns (180.6 to 199.2, n=10) | 410 B to 144 B | **slower**: B is behind in every round: B worse by 18.6% (median of the rounds, -30.0% to -10.3%), ahead in 0 of 10 rounds, needs 5.0% | owner decides |
| P06 | Waiters=0 | ProtoPromiseAsyncLock | 27.9 ns (25.9 to 28.3, n=10) | 14.7 ns (14.7 to 14.8, n=10) | 1 B | **faster**: ahead in every round: B better by 47.1% (median of the rounds, +43.2% to +47.8%), ahead in 10 of 10 rounds, needs 5.0% | apply |
| P06 | Waiters=0 | Semaphore | 27.9 ns (25.9 to 28.3, n=10) | 17.9 ns (17.7 to 18.2, n=10) | 1 B | **faster**: ahead in every round: B better by 35.6% (median of the rounds, +31.3% to +36.9%), ahead in 10 of 10 rounds, needs 5.0% | apply |
| P06 | Waiters=15 | ProtoPromiseAsyncLock | 1,061.2 ns (1,053.3 to 1,122.7, n=10) | 523.2 ns (518.1 to 602.5, n=10) | 1 B | **faster**: ahead in every round: B better by 50.8% (median of the rounds, +43.7% to +53.4%), ahead in 10 of 10 rounds, needs 5.0% | apply |
| P06 | Waiters=15 | Semaphore | 1,061.2 ns (1,053.3 to 1,122.7, n=10) | 511.8 ns (506.7 to 520.1, n=10) | 1 B to 1,321 B | **faster**: ahead in every round: B better by 51.7% (median of the rounds, +51.5% to +54.3%), ahead in 10 of 10 rounds, needs 5.0% | owner decides |

## Launch modes

Arms whose round medians fall into speed modes of their processes. Investigate these only: more launches, the disassembly, or a job with `DOTNET_TieredPGO=0`.

| Item | Case | Arm | Round medians (ns) |
| --- | --- | --- | --- |
| P01 | InFlight=1, Pending=False | DefaultValueTask | 1: 32.2, 2: 18.2, 3: 19.2, 4: 18.9, 5: 19.1, 6: 19.3, 7: 18.1, 8: 19.1, 9: 19.0, 10: 19.0 |
| P01 | InFlight=1, Pending=True | Control | 1: 44.7, 2: 44.5, 3: 50.1, 4: 49.5, 5: 44.7, 6: 45.2, 7: 44.6, 8: 45.0, 9: 46.8, 10: 46.6 |
| P01 | InFlight=1, Pending=True | AsyncPromise | 1: 46.2, 2: 49.6, 3: 46.2, 4: 58.9, 5: 46.9, 6: 50.4, 7: 46.4, 8: 46.8, 9: 46.7, 10: 58.1 |
| P01 | InFlight=1, Pending=True | PromiseFlowingContext | 1: 52.7, 2: 55.0, 3: 52.3, 4: 55.0, 5: 51.9, 6: 50.5, 7: 50.6, 8: 53.2, 9: 54.7, 10: 63.2 |
| P01 | InFlight=16, Pending=False | Control | 1: 14.6, 2: 14.5, 3: 16.5, 4: 14.6, 5: 14.5, 6: 18.1, 7: 19.8, 8: 14.6, 9: 15.8, 10: 14.5 |
| P01 | InFlight=16, Pending=False | AsyncPromise | 1: 13.9, 2: 24.6, 3: 14.0, 4: 14.1, 5: 14.0, 6: 17.4, 7: 13.7, 8: 14.0, 9: 19.0, 10: 14.3 |
| P01 | InFlight=16, Pending=False | DefaultValueTask | 1: 14.5, 2: 18.4, 3: 14.6, 4: 14.5, 5: 14.6, 6: 14.5, 7: 14.6, 8: 15.8, 9: 14.5, 10: 14.4 |
| P01 | InFlight=16, Pending=False | PlainTask | 1: 16.3, 2: 16.1, 3: 15.5, 4: 16.3, 5: 16.3, 6: 20.9, 7: 16.3, 8: 16.3, 9: 16.6, 10: 26.0 |
| P01 | InFlight=16, Pending=False | PromiseFlowingContext | 1: 14.2, 2: 15.0, 3: 14.2, 4: 14.2, 5: 14.2, 6: 26.2, 7: 14.0, 8: 14.1, 9: 13.9, 10: 14.0 |
| P01 | InFlight=16, Pending=True | Control | 1: 54.2, 2: 54.8, 3: 58.0, 4: 54.1, 5: 57.9, 6: 54.3, 7: 53.2, 8: 54.4, 9: 54.6, 10: 53.7 |
| P01 | InFlight=16, Pending=True | AsyncPromise | 1: 49.0, 2: 48.0, 3: 48.8, 4: 48.1, 5: 59.8, 6: 48.7, 7: 48.9, 8: 48.9, 9: 48.9, 10: 48.2 |
| P01 | InFlight=16, Pending=True | DefaultValueTask | 1: 53.0, 2: 53.3, 3: 54.2, 4: 53.8, 5: 54.3, 6: 53.7, 7: 56.9, 8: 53.8, 9: 53.9, 10: 54.8 |
| P01 | InFlight=16, Pending=True | PromiseFlowingContext | 1: 50.6, 2: 51.0, 3: 54.4, 4: 50.7, 5: 50.2, 6: 50.6, 7: 54.7, 8: 50.3, 9: 55.1, 10: 50.7 |
| P01 | InFlight=64, Pending=False | Control | 1: 14.7, 2: 14.7, 3: 14.8, 4: 14.7, 5: 14.7, 6: 24.2, 7: 14.6, 8: 14.7, 9: 16.1, 10: 14.5 |
| P01 | InFlight=64, Pending=False | AsyncPromise | 1: 14.3, 2: 14.2, 3: 19.0, 4: 14.2, 5: 14.2, 6: 14.3, 7: 14.0, 8: 14.0, 9: 14.2, 10: 14.1 |
| P01 | InFlight=64, Pending=False | DefaultValueTask | 1: 14.9, 2: 14.7, 3: 14.7, 4: 14.7, 5: 14.9, 6: 14.7, 7: 14.7, 8: 22.4, 9: 14.7, 10: 21.9 |
| P01 | InFlight=64, Pending=False | PromiseAsValueTask | 1: 14.6, 2: 14.2, 3: 14.3, 4: 14.2, 5: 14.2, 6: 14.2, 7: 18.3, 8: 14.2, 9: 14.2, 10: 14.3 |
| P01 | InFlight=64, Pending=False | PromiseFlowingContext | 1: 22.0, 2: 14.0, 3: 14.4, 4: 14.4, 5: 14.0, 6: 14.3, 7: 14.3, 8: 14.0, 9: 14.9, 10: 27.2 |
| P01 | InFlight=64, Pending=True | Control | 1: 57.1, 2: 54.0, 3: 53.5, 4: 53.3, 5: 54.5, 6: 54.2, 7: 53.5, 8: 53.6, 9: 53.6, 10: 54.2 |
| P01 | InFlight=64, Pending=True | AsyncPromise | 1: 60.3, 2: 60.3, 3: 49.0, 4: 48.9, 5: 48.9, 6: 48.9, 7: 52.0, 8: 56.4, 9: 48.0, 10: 48.4 |
| P01 | InFlight=64, Pending=True | DefaultValueTask | 1: 54.1, 2: 53.6, 3: 54.1, 4: 63.6, 5: 54.2, 6: 54.3, 7: 58.2, 8: 54.1, 9: 52.4, 10: 54.0 |
| P01 | InFlight=64, Pending=True | PlainTask | 1: 52.5, 2: 56.2, 3: 53.9, 4: 54.7, 5: 52.1, 6: 53.1, 7: 52.1, 8: 61.0, 9: 53.4, 10: 52.2 |
| P01 | InFlight=64, Pending=True | PromiseFlowingContext | 1: 57.5, 2: 50.2, 3: 50.3, 4: 61.4, 5: 50.2, 6: 50.7, 7: 50.7, 8: 50.7, 9: 50.7, 10: 50.3 |
| P03 | LockPending=True | PromiseInnerLayer | 1: 113.4, 2: 120.0, 3: 115.1, 4: 128.3, 5: 116.6, 6: 115.1, 7: 112.5, 8: 111.7, 9: 113.0, 10: 134.4 |

## Calibration (A/A)

`ControlAgain` runs the same code as `Control`, so every difference between them is the host's. Ratio is the A/A arm's time against Control's, per round.

| Item | Case | Per-round ratio | Median gain | Ahead | Result |
| --- | --- | --- | --- | --- | --- |
| P01 | InFlight=1, Pending=False | 0.966 to 1.220 | -0.3% | 4 of 10 | no difference shown |
| P01 | InFlight=1, Pending=True | 0.894 to 1.055 | -0.5% | 3 of 10 | no difference shown |
| P01 | InFlight=16, Pending=False | 0.737 to 1.553 | +0.4% | 8 of 10 | no difference shown |
| P01 | InFlight=16, Pending=True | 0.924 to 1.046 | +0.5% | 8 of 10 | no difference shown |
| P01 | InFlight=64, Pending=False | 0.664 to 1.103 | +0.1% | 7 of 10 | no difference shown |
| P01 | InFlight=64, Pending=True | 0.934 to 1.131 | -0.7% | 4 of 10 | no difference shown |
| P02 | one case | 0.989 to 1.031 | -0.7% | 4 of 10 | no difference shown |
| P03 | LockPending=False | 0.958 to 1.117 | -1.4% | 3 of 10 | no difference shown |
| P03 | LockPending=True | 0.938 to 1.045 | +0.6% | 6 of 10 | no difference shown |
| P04 | InFlight=1 | 0.900 to 1.243 | -1.1% | 4 of 10 | no difference shown |
| P04 | InFlight=16 | 0.898 to 1.043 | -0.1% | 5 of 10 | no difference shown |
| P05 | Deliveries=1 | 0.963 to 1.086 | -2.5% | 4 of 10 | no difference shown |
| P05 | Deliveries=16 | 0.910 to 1.053 | +0.8% | 7 of 10 | no difference shown |
| P06 | Waiters=0 | 0.913 to 1.270 | +0.5% | 6 of 10 | no difference shown |
| P06 | Waiters=15 | 0.951 to 1.072 | -0.2% | 4 of 10 | no difference shown |

Suggested threshold for this host: 5.1%, the larger of the class's 5% and twice the worst A/A median gain (2.5%). Advice only: the verdicts above use the class's threshold.
