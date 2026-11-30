# Micro-optimization benchmarks

Items: `docs/performance/micro-optimization-audit.md`. Host class `shared`: a difference below 5% is not trusted here. Rounds: 10.

Runtime: .NET 10.0.15 (10.0.15, 10.0.1526.53008). GC: Concurrent Workstation. CPU: AMD Ryzen 9 9900X. DOTNET_ and COMPlus_ variables of the run: none set.

One operation is one batch (see each benchmark's summary), so read the change, not the absolute time. **faster**: ahead in every round (nine of ten) by at least the threshold. **slower**: behind in every round (nine of ten) by at least it. **no difference shown**: neither, on this host. **not measured**: an arm or its control has fewer than 5 rounds. **oversubscribed: not judged**: a case with more contending threads than the runner's cores minus one (physical cores where recorded), shown but not judged; an item with contending threads is judged by its cases above one thread.

**launch modes: owner decides**: the arm or its control is steady within each process (CV below 2%), but its round medians lie more than 15% apart, or a round lies further than the threshold from the arm's median. Its processes landed in different speed modes, which the pairing by round does not cancel, so no recommendation is made. Keeping an applied item or reconsidering a left-out one needs 10 rounds.

| Item | Change | Audit | Arms | Result |
| --- | --- | --- | --- | --- |
| M01 | Read ids from descriptors in the Npgsql store | applied | GetId | **faster** |
| M02 | Decode the id's timestamp without a big-endian copy | applied | DirectRead, InlineArray | **faster** |
| M03 | Size the RabbitMQ and Kafka waiter arrays by the in-flight window | follow-up | ClearLiveOnly, WindowMasked, WindowSized | **faster** |
| M04 | Pack the dispatcher's private publish result (32 B to 24 B) | applied | Packed | **faster** |
| M05 | Keep the Npgsql insert holders as values in their list | applied | InlineHolders | **faster** |
| M06 | Enumerate large values by readonly reference | applied | RefReadonly | **no difference shown** |
| M07 | Sequential layout for the batch descriptor (64 B to 60 B) | applied | Sequential | **no difference shown** |
| M08 | Compare purge ids with Guid.CompareTo | applied | CompareTo | **faster** |
| M09 | Skip zeroing the ownership check's stack scratch | applied | SkipInit | **no difference shown** |
| M10 | Fetch a failed row once | applied | FetchOnce | **no difference shown** |
| M11 | Embed the Dekaf header state in its waiter | follow-up | Embedded | **faster** |
| M12 | Cap the Dekaf free list and track live waiters | follow-up | CappedAndTracked | **slower** |
| M13 | Value slots in the RabbitMQ channel array | follow-up | ValueSlots | **no difference shown** |
| M14 | Value entries for a bound context's pending events | follow-up | ValueEntries | **faster** |
| M15 | Return dead-letter rows as values | follow-up | Presized, ValueRows | **faster** |
| M16 | Store partition catalog pairs as values | follow-up | ValuesWithWriteBack | **slower** |
| M17 | Format a type id straight to UTF-8 | follow-up | DirectUtf8 | **faster** |
| M18 | Unsafe.SkipInit on the timestamp buffer | applied | SkipInit | **no difference shown** |
| M19 | Force inlining of the timestamp reader | left out | Blocked, Forced | **no difference shown** |
| M20 | Repack the public retry row's nullable delay | applied | Packed | **faster** |
| M21 | Search the batch's ids as a span on a routing miss | applied | CopyThenIndexOf, SpanIndexOf, Vector128Compare | **faster** |
| M22 | Monotonic ULIDs | left out | MonotonicIncrement, MonotonicRandom | **no difference shown** |
| M23 | Read ids, not rows, in the dispatcher | follow-up | BulkIds, IdPerRow | **faster** |
| M24 | Split the Dekaf append result into out values | left out | OutValues | **no difference shown** |
| N01 | Ownership check: one merge walk in batch order, sorts as the fallback | applied | GuardedMergeWalk, MergeWalk | **faster** |
| N02 | Copy a batch's ids with one liveness check | new | BulkCopy | **faster** |
| N03 | Clear only the outcome slots a batch used | new | ClearUsed | **faster** |
| N04 | Fetch the row in Classify only when it is read | new | FetchWhenRead | **faster** |
| N05 | Reserve the payload slab once in CopyFrom | new | ReserveOnce | **faster** |
| N06 | Content type bytes by format, not by text lookup | new | SwitchOnFormat | **faster** |
| N07 | Time-order check on ticks | new | TickArithmetic | **faster** |
| N08 | Type id from a generic static field | new | GenericStatic | **faster** |
| N09 | JSON writer in a thread slot instead of an object pool | new | ThreadSlot | **no difference shown** |
| N11 | Read batch.Count once per in-flight window | new | Hoisted | **faster** |
| N12 | Five clock readings per batch instead of eight | new | SharedInstants | **faster** |
| N13 | Pending flag in front of the notifier's channel | new | PendingFlag | **faster** |
| N14 | Kafka: return the waiter's task instead of awaiting it | new | WaiterIsThePublish | **faster** |
| N15 | NATS and AMQP 1.0: one state machine per publish instead of two | new | Merged | **faster** |
| N16 | Kafka: in-flight set as a slot list, count outside the lock | new | SlotList | **faster** |
| N17 | RabbitMQ: count sends with interlocked operations | new | CountThenCheck | **faster** |
| N18 | RabbitMQ: unconfirmed sends in a ring by sequence number | new | SequenceRing | **faster** |
| N19 | Batch writer: clear only the inserts a unit bound | new | BoundOnly | **faster** |
| N20 | EF unit of work: compare-exchange instead of a semaphore | new | CompareExchange | **faster** |
| N21 | One clock reading per unit of work | new | KeptUpperBound | **faster** |
| N22 | Per-type serializers: what a selector costs the Array writer | new | Selector | **no difference shown** |
| N23 | Wolverine: wait for a pending send with Task.WaitAsync or ValueTaskSupplement WhenAny | new | NoToken, WhenAny | **faster** |
| N24 | Kafka: keep a second payload array for alternating lengths | applied | Alternate, AlternateOff | **faster** |
| N25 | AMQP 1.0: count sends with interlocked operations instead of a read lock | new | CountThenCheck | **faster** |
| N26 | RabbitMQ 0.9.1: SemaphoreSlim instead of the DotNext send lock | informational | Semaphore | **faster** |
| I01 | Interop: the MassTransit envelope against the stored bytes, per message | new | Envelope | **slower** |
| I02 | Interop: a Wolverine-native AMQP property setup against a plain one | new | WolverineNative | **slower** |
| I03 | Interop: AMQP 1.0 Wolverine-native message construction against plain JSON | new | WolverineNative | **slower** |
| I04 | Interop: Confluent Kafka MassTransit rider header setup against plain JSON | new | MassTransit | **slower** |
| I05 | Interop: Dekaf Kafka MassTransit rider header setup against plain JSON | new | MassTransit | **slower** |
| I06 | Interop: NATS Wolverine-native header setup against plain JSON | new | WolverineNative | **slower** |
| P01 | ProtoPromise: the per-message publish method as async Promise, Task and ValueTask | new | AsyncPromise, DefaultValueTask, PlainTask, PromiseAsValueTask, PromiseFlowingContext | **faster** |
| P02 | ProtoPromise: a phase deadline from CancelationSource instead of the reused source | new | CancelationSourceToBcl, ProtoTokenOnly | **slower** |
| P03 | ProtoPromise: the RabbitMQ publisher's two async layers per message as promises | new | PromiseFlowingContext, PromiseInnerLayer, PromiseLayers | **no difference shown** |
| P04 | ProtoPromise: the per-message publish method with confirms on another thread | new | AsyncPromise, PlainTask, PromiseAsValueTask, PromiseFlowingContext | **no difference shown** |
| P05 | ProtoPromise: the inbox repository's begin and commit as promises behind ValueTask | new | PromiseAsValueTask, PromiseFlowingContext | **slower** |
| P06 | ProtoPromise: AsyncLock instead of DotNext's AsyncExclusiveLock for the send lock | new | ProtoPromiseAsyncLock, Semaphore | **faster** |

## Every arm

| Item | Case | Arm | Control | Candidate | Allocated | Result | Recommendation |
| --- | --- | --- | --- | --- | --- | --- | --- |
| I01 | Bytes=256 | Envelope | 8,093.5 ns (8,006.4 to 11,719.1, n=10) | 24.5 µs (24.4 to 24.6, n=10) | 0 B | **slower**: B is behind in every round: B worse by 202.3% (median of the rounds, -205.9% to -110.2%), ahead in 0 of 10 rounds, needs 5.0% | drop |
| I01 | Bytes=4096 | Envelope | 25.0 µs (24.5 to 32.4, n=10) | 43.5 µs (43.1 to 43.8, n=10) | 0 B | **slower**: B is behind in every round: B worse by 73.6% (median of the rounds, -78.7% to -35.1%), ahead in 0 of 10 rounds, needs 5.0% | drop |
| I02 | one case | WolverineNative | 20.2 µs (19.3 to 20.6, n=10) | 23.8 µs (23.3 to 24.0, n=10) | 98,304 B | **slower**: B is behind in every round: B worse by 17.3% (median of the rounds, -23.0% to -15.1%), ahead in 0 of 10 rounds, needs 5.0% | drop |
| I03 | one case | WolverineNative | 56.2 ns (55.6 to 67.9, n=10) | 69.3 ns (67.1 to 78.1, n=10) | 920 B | **slower**: B is behind in enough rounds (9 are needed): B worse by 23.6% (median of the rounds, -39.2% to +1.2%), ahead in 1 of 10 rounds, needs 5.0% | launch modes: owner decides |
| I04 | one case | MassTransit | 13.7 ns (13.5 to 15.4, n=10) | 17.8 ns (17.7 to 19.3, n=10) | 0 B | **slower**: B is behind in every round: B worse by 31.0% (median of the rounds, -41.4% to -14.9%), ahead in 0 of 10 rounds, needs 5.0% | drop |
| I05 | one case | MassTransit | 29.9 ns (28.8 to 30.2, n=10) | 38.5 ns (38.1 to 40.4, n=10) | 0 B | **slower**: B is behind in every round: B worse by 29.0% (median of the rounds, -36.2% to -26.0%), ahead in 0 of 10 rounds, needs 5.0% | drop |
| I06 | one case | WolverineNative | 56.8 ns (55.9 to 59.0, n=10) | 82.2 ns (79.7 to 88.9, n=10) | 328 B | **slower**: B is behind in every round: B worse by 45.4% (median of the rounds, -59.1% to -39.7%), ahead in 0 of 10 rounds, needs 5.0% | drop |
| M01 | one case | GetId | 878.1 ns (876.9 to 935.9, n=10) | 583.2 ns (581.7 to 585.7, n=10) | 0 B | **faster**: ahead in every round: B better by 33.6% (median of the rounds, +33.2% to +37.7%), ahead in 10 of 10 rounds, needs 5.0% | keep |
| M02 | one case | DirectRead | 3,993.6 ns (3,989.1 to 3,999.0, n=10) | 332.6 ns (324.0 to 353.7, n=10) | 0 B | **faster**: ahead in every round: B better by 91.7% (median of the rounds, +91.1% to +91.9%), ahead in 10 of 10 rounds, needs 5.0% | apply |
| M02 | one case | InlineArray | 3,993.6 ns (3,989.1 to 3,999.0, n=10) | 323.2 ns (311.0 to 440.2, n=10) | 0 B | **faster**: ahead in every round: B better by 91.9% (median of the rounds, +89.0% to +92.2%), ahead in 10 of 10 rounds, needs 5.0% | keep |
| M03 | one case | ClearLiveOnly | 1,792.3 ns (1,783.9 to 1,954.4, n=10) | 1,664.6 ns (1,660.0 to 1,668.6, n=10) | 0 B | **faster**: ahead in every round: B better by 7.3% (median of the rounds, +6.7% to +14.8%), ahead in 10 of 10 rounds, needs 5.0% | apply |
| M03 | one case | WindowMasked | 1,792.3 ns (1,783.9 to 1,954.4, n=10) | 1,667.9 ns (1,513.8 to 1,673.8, n=10) | 0 B | **faster**: ahead in every round: B better by 7.0% (median of the rounds, +6.4% to +22.5%), ahead in 10 of 10 rounds, needs 5.0% | apply |
| M03 | one case | WindowSized | 1,792.3 ns (1,783.9 to 1,954.4, n=10) | 1,671.6 ns (1,524.8 to 1,680.5, n=10) | 0 B | **faster**: ahead in every round: B better by 6.7% (median of the rounds, +6.4% to +21.6%), ahead in 10 of 10 rounds, needs 5.0% | apply |
| M04 | one case | Packed | 1,236.2 ns (1,233.8 to 1,238.5, n=10) | 1,153.4 ns (1,150.6 to 1,181.5, n=10) | 0 B | **faster**: ahead in every round: B better by 6.7% (median of the rounds, +4.5% to +6.8%), ahead in 10 of 10 rounds, needs 5.0% | keep |
| M05 | one case | InlineHolders | 629.7 ns (628.2 to 645.8, n=10) | 527.3 ns (524.9 to 531.7, n=10) | 0 B | **faster**: ahead in every round: B better by 16.3% (median of the rounds, +16.1% to +17.7%), ahead in 10 of 10 rounds, needs 5.0% | keep |
| M06 | one case | RefReadonly | 460.0 ns (459.5 to 460.6, n=10) | 452.3 ns (451.8 to 453.4, n=10) | 0 B | **no difference shown**: ahead in every round, but the gain is below what is needed: B better by 1.7% (median of the rounds, +1.4% to +1.9%), ahead in 10 of 10 rounds, needs 5.0% | keep unless the old code reads better |
| M07 | one case | Sequential | 4,645.6 ns (4,457.8 to 4,857.7, n=10) | 4,563.3 ns (4,339.1 to 4,795.7, n=10) | 0 B | **no difference shown**: ahead in too few rounds (9 are needed): B better by 2.0% (median of the rounds, -3.3% to +10.3%), ahead in 7 of 10 rounds, needs 5.0% | launch modes: owner decides |
| M08 | one case | CompareTo | 7,066.4 ns (7,043.4 to 7,090.7, n=10) | 759.9 ns (693.0 to 765.2, n=10) | 0 B | **faster**: ahead in every round: B better by 89.3% (median of the rounds, +89.2% to +90.2%), ahead in 10 of 10 rounds, needs 5.0% | keep |
| M09 | one case | SkipInit | 1,572.5 ns (1,527.4 to 1,613.4, n=10) | 1,560.4 ns (1,524.5 to 1,568.1, n=10) | 0 B | **no difference shown**: ahead in too few rounds (9 are needed): B better by 1.3% (median of the rounds, -2.2% to +5.5%), ahead in 7 of 10 rounds, needs 5.0% | keep unless the old code reads better |
| M10 | one case | FetchOnce | 10.3 µs (9.8 to 14.4, n=10) | 8,674.3 ns (8,603.1 to 12,352.0, n=10) | 0 B | **no difference shown**: ahead in too few rounds (9 are needed): B better by 12.9% (median of the rounds, -26.5% to +39.3%), ahead in 8 of 10 rounds, needs 5.0% | launch modes: owner decides |
| M11 | one case | Embedded | 323.8 ns (318.8 to 333.5, n=10) | 209.8 ns (209.0 to 216.7, n=10) | 4,096 B to 2,560 B | **faster**: ahead in every round: B better by 35.1% (median of the rounds, +33.0% to +37.3%), ahead in 10 of 10 rounds, needs 5.0% | apply |
| M12 | one case | CappedAndTracked | 18.4 µs (18.4 to 18.4, n=10) | 23.1 µs (23.0 to 23.2, n=10) | 0 B | **slower**: B is behind in every round: B worse by 25.7% (median of the rounds, -26.1% to -25.1%), ahead in 0 of 10 rounds, needs 5.0% | drop |
| M13 | one case | ValueSlots | 548.0 ns (545.7 to 551.8, n=10) | 565.1 ns (564.7 to 578.4, n=10) | 0 B | **no difference shown**: ahead in too few rounds (9 are needed): B worse by 3.1% (median of the rounds, -5.4% to -2.5%), ahead in 0 of 10 rounds, needs 5.0% | drop, or measure on a quieter host |
| M14 | one case | ValueEntries | 72.0 ns (71.2 to 73.8, n=10) | 36.6 ns (36.3 to 37.6, n=10) | 896 B to 0 B | **faster**: ahead in every round: B better by 49.1% (median of the rounds, +47.7% to +50.4%), ahead in 10 of 10 rounds, needs 5.0% | apply |
| M15 | one case | Presized | 7,460.1 ns (7,353.2 to 7,544.7, n=10) | 6,032.3 ns (5,631.3 to 6,120.1, n=10) | 131,288 B to 129,128 B | **faster**: ahead in every round: B better by 19.3% (median of the rounds, +16.9% to +24.5%), ahead in 10 of 10 rounds, needs 5.0% | apply |
| M15 | one case | ValueRows | 7,460.1 ns (7,353.2 to 7,544.7, n=10) | 6,427.7 ns (6,272.0 to 6,648.2, n=10) | 131,288 B to 139,352 B | **faster**: ahead in every round: B better by 13.8% (median of the rounds, +9.8% to +16.7%), ahead in 10 of 10 rounds, needs 5.0% | owner decides |
| M16 | one case | ValuesWithWriteBack | 157.1 ns (155.9 to 164.3, n=10) | 267.0 ns (264.0 to 273.7, n=10) | 816 B to 808 B | **slower**: B is behind in every round: B worse by 70.0% (median of the rounds, -73.6% to -61.5%), ahead in 0 of 10 rounds, needs 5.0% | owner decides |
| M17 | one case | DirectUtf8 | 601.1 ns (597.1 to 636.6, n=10) | 358.7 ns (356.1 to 372.9, n=10) | 4,504 B to 2,048 B | **faster**: ahead in every round: B better by 40.4% (median of the rounds, +37.9% to +44.0%), ahead in 10 of 10 rounds, needs 5.0% | apply |
| M18 | one case | SkipInit | 375.1 ns (374.8 to 441.2, n=10) | 373.9 ns (373.5 to 374.9, n=10) | 0 B | **no difference shown**: ahead in every round, but the gain is below what is needed: B better by 0.4% (median of the rounds, +0.0% to +15.3%), ahead in 10 of 10 rounds, needs 5.0% | launch modes: owner decides |
| M19 | one case | Blocked | 375.1 ns (374.6 to 440.4, n=10) | 1,112.5 ns (1,038.1 to 1,115.2, n=10) | 0 B | **slower**: B is behind in every round: B worse by 196.5% (median of the rounds, -197.7% to -136.2%), ahead in 0 of 10 rounds, needs 5.0% | stays left out |
| M19 | one case | Forced | 375.1 ns (374.6 to 440.4, n=10) | 375.2 ns (374.8 to 440.8, n=10) | 0 B | **no difference shown**: ahead in too few rounds (9 are needed): B worse by 0.0% (median of the rounds, -17.5% to +14.8%), ahead in 3 of 10 rounds, needs 5.0% | launch modes: owner decides |
| M20 | one case | Packed | 1,750.6 ns (1,738.1 to 1,758.7, n=10) | 1,650.5 ns (1,604.3 to 1,692.7, n=10) | 0 B | **faster**: ahead in every round: B better by 5.6% (median of the rounds, +3.8% to +8.2%), ahead in 10 of 10 rounds, needs 5.0% | keep |
| M21 | one case | CopyThenIndexOf | 398.1 ns (397.6 to 399.4, n=10) | 283.2 ns (281.1 to 288.7, n=10) | 0 B | **faster**: ahead in every round: B better by 28.9% (median of the rounds, +27.5% to +29.4%), ahead in 10 of 10 rounds, needs 5.0% | keep |
| M21 | one case | SpanIndexOf | 398.1 ns (397.6 to 399.4, n=10) | 259.9 ns (257.8 to 265.5, n=10) | 0 B | **faster**: ahead in every round: B better by 34.7% (median of the rounds, +33.5% to +35.4%), ahead in 10 of 10 rounds, needs 5.0% | apply |
| M21 | one case | Vector128Compare | 398.1 ns (397.6 to 399.4, n=10) | 341.4 ns (337.5 to 342.3, n=10) | 0 B | **faster**: ahead in every round: B better by 14.2% (median of the rounds, +14.0% to +15.5%), ahead in 10 of 10 rounds, needs 5.0% | apply |
| M22 | one case | MonotonicIncrement | 26.9 µs (26.8 to 27.1, n=10) | 27.7 µs (26.7 to 28.6, n=10) | 0 B | **no difference shown**: ahead in too few rounds (9 are needed): B worse by 2.6% (median of the rounds, -6.4% to +0.8%), ahead in 5 of 10 rounds, needs 5.0% | stays left out |
| M22 | one case | MonotonicRandom | 26.9 µs (26.8 to 27.1, n=10) | 30.6 µs (30.5 to 32.0, n=10) | 0 B | **slower**: B is behind in every round: B worse by 13.8% (median of the rounds, -19.1% to -12.8%), ahead in 0 of 10 rounds, needs 5.0% | stays left out |
| M23 | one case | BulkIds | 7,419.9 ns (6,772.9 to 15,529.8, n=10) | 891.5 ns (888.6 to 898.7, n=10) | 0 B | **faster**: ahead in every round: B better by 87.9% (median of the rounds, +86.8% to +94.3%), ahead in 10 of 10 rounds, needs 5.0% | apply |
| M23 | one case | IdPerRow | 7,419.9 ns (6,772.9 to 15,529.8, n=10) | 815.7 ns (804.2 to 913.5, n=10) | 0 B | **faster**: ahead in every round: B better by 89.0% (median of the rounds, +86.8% to +94.7%), ahead in 10 of 10 rounds, needs 5.0% | apply |
| M24 | one case | OutValues | 1,125.7 ns (1,123.5 to 1,130.9, n=10) | 1,124.7 ns (1,123.7 to 1,279.2, n=10) | 0 B | **no difference shown**: ahead in too few rounds (9 are needed): B better by 0.1% (median of the rounds, -13.2% to +0.6%), ahead in 6 of 10 rounds, needs 5.0% | launch modes: owner decides |
| N01 | Order=InBatchOrder | GuardedMergeWalk | 1,713.7 ns (1,689.4 to 1,770.4, n=10) | 68.3 ns (68.1 to 69.2, n=10) | 0 B | **faster**: ahead in every round: B better by 96.0% (median of the rounds, +96.0% to +96.1%), ahead in 10 of 10 rounds, needs 5.0% | keep |
| N01 | Order=InBatchOrder | MergeWalk | 1,713.7 ns (1,689.4 to 1,770.4, n=10) | 61.2 ns (60.7 to 61.4, n=10) | 0 B | **faster**: ahead in every round: B better by 96.4% (median of the rounds, +96.4% to +96.5%), ahead in 10 of 10 rounds, needs 5.0% | apply |
| N01 | Order=Shuffled | GuardedMergeWalk | 1,869.2 ns (1,818.2 to 1,904.5, n=10) | 1,845.4 ns (1,799.0 to 1,864.9, n=10) | 0 B | **no difference shown**: ahead in too few rounds (9 are needed): B better by 1.8% (median of the rounds, -1.7% to +5.2%), ahead in 8 of 10 rounds, needs 5.0% | keep unless the old code reads better |
| N01 | Order=Shuffled | MergeWalk | 1,869.2 ns (1,818.2 to 1,904.5, n=10) | 1,905.5 ns (1,895.5 to 1,967.2, n=10) | 0 B | **no difference shown**: ahead in too few rounds (9 are needed): B worse by 1.9% (median of the rounds, -6.3% to +0.1%), ahead in 1 of 10 rounds, needs 5.0% | drop, or measure on a quieter host |
| N02 | one case | BulkCopy | 42.7 ns (42.6 to 43.5, n=10) | 18.0 ns (17.9 to 18.0, n=10) | 0 B | **faster**: ahead in every round: B better by 58.0% (median of the rounds, +57.8% to +58.8%), ahead in 10 of 10 rounds, needs 5.0% | apply |
| N03 | Count=1 | ClearUsed | 6.9 ns (6.9 to 7.1, n=10) | 3.9 ns (3.9 to 4.3, n=10) | 0 B | **faster**: ahead in every round: B better by 43.7% (median of the rounds, +39.6% to +44.3%), ahead in 10 of 10 rounds, needs 5.0% | apply |
| N03 | Count=100 | ClearUsed | 70.7 ns (70.6 to 70.8, n=10) | 62.7 ns (61.7 to 63.7, n=10) | 0 B | **faster**: ahead in every round: B better by 11.3% (median of the rounds, +9.9% to +12.7%), ahead in 10 of 10 rounds, needs 5.0% | apply |
| N04 | one case | FetchWhenRead | 5,922.7 ns (5,753.3 to 9,841.9, n=10) | 1,285.0 ns (1,271.5 to 1,364.5, n=10) | 0 B | **faster**: ahead in every round: B better by 78.3% (median of the rounds, +76.3% to +86.9%), ahead in 10 of 10 rounds, needs 5.0% | apply |
| N05 | PayloadBytes=512 | ReserveOnce | 1,573.7 ns (1,563.6 to 1,590.9, n=10) | 1,010.3 ns (994.3 to 1,018.4, n=10) | 64 B | **faster**: ahead in every round: B better by 36.1% (median of the rounds, +35.4% to +37.5%), ahead in 10 of 10 rounds, needs 5.0% | apply |
| N05 | PayloadBytes=8192 | ReserveOnce | 24.4 µs (24.1 to 24.6, n=10) | 10.7 µs (10.6 to 10.9, n=10) | 64 B | **faster**: ahead in every round: B better by 55.8% (median of the rounds, +55.1% to +57.0%), ahead in 10 of 10 rounds, needs 5.0% | apply |
| N06 | one case | SwitchOnFormat | 5,414.1 ns (5,391.8 to 5,478.6, n=10) | 1,289.8 ns (1,287.5 to 1,303.1, n=10) | 0 B | **faster**: ahead in every round: B better by 76.2% (median of the rounds, +75.9% to +76.5%), ahead in 10 of 10 rounds, needs 5.0% | apply |
| N07 | NowPerId=False | TickArithmetic | 738.5 ns (737.8 to 739.4, n=10) | 421.0 ns (420.0 to 444.1, n=10) | 0 B | **faster**: ahead in every round: B better by 43.0% (median of the rounds, +39.9% to +43.1%), ahead in 10 of 10 rounds, needs 5.0% | apply |
| N07 | NowPerId=True | TickArithmetic | 2,482.6 ns (2,481.1 to 2,489.6, n=10) | 1,474.7 ns (1,470.2 to 1,490.5, n=10) | 0 B | **faster**: ahead in every round: B better by 40.7% (median of the rounds, +39.9% to +40.8%), ahead in 10 of 10 rounds, needs 5.0% | apply |
| N08 | one case | GenericStatic | 3,209.9 ns (3,202.4 to 3,329.4, n=10) | 1,479.2 ns (1,477.3 to 1,560.8, n=10) | 0 B | **faster**: ahead in every round: B better by 53.9% (median of the rounds, +51.3% to +55.6%), ahead in 10 of 10 rounds, needs 5.0% | apply |
| N09 | one case | ThreadSlot | 82.4 ns (78.5 to 88.9, n=10) | 78.2 ns (76.2 to 92.4, n=10) | 0 B | **no difference shown**: ahead in enough rounds (9 are needed), but the gain is below what is needed: B better by 3.6% (median of the rounds, -14.4% to +12.9%), ahead in 9 of 10 rounds, needs 5.0% | launch modes: owner decides |
| N11 | one case | Hoisted | 372.7 ns (372.2 to 372.9, n=10) | 207.4 ns (206.6 to 209.2, n=10) | 0 B | **faster**: ahead in every round: B better by 44.3% (median of the rounds, +43.9% to +44.6%), ahead in 10 of 10 rounds, needs 5.0% | apply |
| N12 | one case | SharedInstants | 9,443.6 ns (9,430.0 to 9,449.0, n=10) | 6,691.3 ns (6,683.7 to 6,694.0, n=10) | 0 B | **faster**: ahead in every round: B better by 29.1% (median of the rounds, +29.1% to +29.2%), ahead in 10 of 10 rounds, needs 5.0% | apply |
| N13 | one case | PendingFlag | 9,040.7 ns (8,986.3 to 9,062.2, n=10) | 190.8 ns (190.2 to 191.7, n=10) | 0 B | **faster**: ahead in every round: B better by 97.9% (median of the rounds, +97.9% to +97.9%), ahead in 10 of 10 rounds, needs 5.0% | apply |
| N14 | one case | WaiterIsThePublish | 65.9 µs (63.5 to 74.7, n=10) | 15.1 µs (14.9 to 18.8, n=10) | 272,456 B to 72 B | **faster**: ahead in every round: B better by 77.1% (median of the rounds, +70.4% to +79.3%), ahead in 10 of 10 rounds, needs 5.0% | apply |
| N15 | one case | Merged | 125.2 µs (121.4 to 128.4, n=10) | 69.4 µs (68.0 to 77.7, n=10) | 552,008 B to 279,624 B | **faster**: ahead in every round: B better by 44.5% (median of the rounds, +36.8% to +46.2%), ahead in 10 of 10 rounds, needs 5.0% | apply |
| N16 | one case | SlotList | 29.1 µs (29.1 to 29.2, n=10) | 25.4 µs (25.3 to 25.5, n=10) | 0 B | **faster**: ahead in every round: B better by 12.8% (median of the rounds, +12.6% to +12.9%), ahead in 10 of 10 rounds, needs 5.0% | apply |
| N17 | one case | CountThenCheck | 16.6 µs (16.6 to 16.6, n=10) | 7,160.9 ns (7,151.5 to 7,167.0, n=10) | 0 B | **faster**: ahead in every round: B better by 57.0% (median of the rounds, +56.9% to +57.0%), ahead in 10 of 10 rounds, needs 5.0% | apply |
| N18 | one case | SequenceRing | 4,245.3 ns (4,212.1 to 4,269.5, n=10) | 1,675.4 ns (1,533.8 to 1,776.1, n=10) | 0 B | **faster**: ahead in every round: B better by 60.5% (median of the rounds, +58.1% to +63.9%), ahead in 10 of 10 rounds, needs 5.0% | apply |
| N19 | one case | BoundOnly | 1,039.7 ns (944.2 to 1,060.7, n=10) | 13.2 ns (13.1 to 14.2, n=10) | 0 B | **faster**: ahead in every round: B better by 98.7% (median of the rounds, +98.5% to +98.7%), ahead in 10 of 10 rounds, needs 5.0% | apply |
| N20 | one case | CompareExchange | 51.2 ns (50.9 to 51.4, n=10) | 13.8 ns (13.8 to 13.9, n=10) | 128 B to 40 B | **faster**: ahead in every round: B better by 73.0% (median of the rounds, +72.9% to +73.1%), ahead in 10 of 10 rounds, needs 5.0% | apply |
| N21 | Count=1 | KeptUpperBound | 2,755.6 ns (2,745.2 to 2,759.5, n=10) | 2,875.5 ns (2,870.2 to 2,880.1, n=10) | 0 B | **no difference shown**: ahead in too few rounds (9 are needed): B worse by 4.4% (median of the rounds, -4.7% to -4.1%), ahead in 0 of 10 rounds, needs 5.0% | drop, or measure on a quieter host |
| N21 | Count=128 | KeptUpperBound | 2,678.1 ns (2,676.3 to 2,680.4, n=10) | 84.1 ns (84.0 to 84.3, n=10) | 0 B | **faster**: ahead in every round: B better by 96.9% (median of the rounds, +96.8% to +96.9%), ahead in 10 of 10 rounds, needs 5.0% | apply |
| N22 | one case | Selector | 7,198.3 ns (7,038.8 to 8,146.7, n=10) | 7,116.5 ns (6,827.2 to 8,099.4, n=10) | 0 B | **no difference shown**: ahead in too few rounds (9 are needed): B better by 2.0% (median of the rounds, -14.4% to +13.6%), ahead in 7 of 10 rounds, needs 5.0% | launch modes: owner decides |
| N23 | one case | NoToken | 37.0 ns (36.7 to 37.5, n=10) | 10.2 ns (10.2 to 10.2, n=10) | 192 B to 88 B | **faster**: ahead in every round: B better by 72.5% (median of the rounds, +72.2% to +72.7%), ahead in 10 of 10 rounds, needs 5.0% | apply |
| N23 | one case | WhenAny | 37.0 ns (36.7 to 37.5, n=10) | 145.5 ns (142.3 to 156.8, n=10) | 192 B to 400 B | **slower**: B is behind in every round: B worse by 291.9% (median of the rounds, -324.1% to -286.9%), ahead in 0 of 10 rounds, needs 5.0% | drop |
| N24 | Stream=Alternating | Alternate | 37.5 µs (36.9 to 38.2, n=10) | 11.2 µs (11.1 to 13.1, n=10) | 1,335,296 B to 0 B | **faster**: ahead in every round: B better by 70.3% (median of the rounds, +65.5% to +70.6%), ahead in 10 of 10 rounds, needs 5.0% | keep |
| N24 | Stream=Alternating | AlternateOff | 37.5 µs (36.9 to 38.2, n=10) | 37.6 µs (36.4 to 37.9, n=10) | 1,335,296 B | **no difference shown**: ahead in too few rounds (9 are needed): B better by 0.4% (median of the rounds, -1.5% to +3.8%), ahead in 6 of 10 rounds, needs 5.0% | keep unless the old code reads better |
| N24 | Stream=Burst | Alternate | 18.4 µs (17.3 to 18.6, n=10) | 17.0 µs (16.8 to 17.3, n=10) | 167,936 B to 110,048 B | **faster**: ahead in every round: B better by 6.6% (median of the rounds, +1.7% to +8.8%), ahead in 10 of 10 rounds, needs 5.0% | keep |
| N24 | Stream=Burst | AlternateOff | 18.4 µs (17.3 to 18.6, n=10) | 17.0 µs (16.9 to 17.4, n=10) | 167,936 B | **faster**: ahead in every round: B better by 6.5% (median of the rounds, +1.4% to +8.4%), ahead in 10 of 10 rounds, needs 5.0% | keep |
| N24 | Stream=Fixed | Alternate | 11.6 µs (11.4 to 11.7, n=10) | 10.5 µs (10.1 to 11.0, n=10) | 0 B | **faster**: ahead in every round: B better by 9.3% (median of the rounds, +6.0% to +11.4%), ahead in 10 of 10 rounds, needs 5.0% | keep |
| N24 | Stream=Fixed | AlternateOff | 11.6 µs (11.4 to 11.7, n=10) | 10.4 µs (10.3 to 10.9, n=10) | 0 B | **faster**: ahead in every round: B better by 9.4% (median of the rounds, +6.7% to +11.6%), ahead in 10 of 10 rounds, needs 5.0% | keep |
| N24 | Stream=Jitter | Alternate | 36.2 µs (35.3 to 37.0, n=10) | 35.7 µs (35.0 to 36.4, n=10) | 1,050,016 B to 1,044,888 B | **no difference shown**: ahead in too few rounds (9 are needed): B better by 1.5% (median of the rounds, -1.7% to +4.2%), ahead in 8 of 10 rounds, needs 5.0% | keep |
| N24 | Stream=Jitter | AlternateOff | 36.2 µs (35.3 to 37.0, n=10) | 34.9 µs (34.1 to 35.6, n=10) | 1,050,016 B | **no difference shown**: ahead in every round, but the gain is below what is needed: B better by 3.4% (median of the rounds, +0.1% to +6.7%), ahead in 10 of 10 rounds, needs 5.0% | keep unless the old code reads better |
| N24 | Stream=Rotating | Alternate | 36.1 µs (35.0 to 37.1, n=10) | 36.9 µs (36.3 to 37.3, n=10) | 1,246,696 B | **no difference shown**: ahead in too few rounds (9 are needed): B worse by 1.5% (median of the rounds, -4.9% to +1.3%), ahead in 2 of 10 rounds, needs 5.0% | keep unless the old code reads better |
| N24 | Stream=Rotating | AlternateOff | 36.1 µs (35.0 to 37.1, n=10) | 35.4 µs (34.8 to 35.9, n=10) | 1,246,696 B | **no difference shown**: ahead in enough rounds (9 are needed), but the gain is below what is needed: B better by 2.1% (median of the rounds, -2.4% to +6.1%), ahead in 9 of 10 rounds, needs 5.0% | keep unless the old code reads better |
| N24 | Stream=Skewed | Alternate | 17.4 µs (17.0 to 18.3, n=10) | 16.0 µs (15.9 to 16.4, n=10) | 253,096 B to 194,480 B | **faster**: ahead in every round: B better by 8.8% (median of the rounds, +5.5% to +12.5%), ahead in 10 of 10 rounds, needs 5.0% | keep |
| N24 | Stream=Skewed | AlternateOff | 17.4 µs (17.0 to 18.3, n=10) | 17.6 µs (17.1 to 19.1, n=10) | 253,096 B | **no difference shown**: ahead in too few rounds (9 are needed): B worse by 1.2% (median of the rounds, -8.8% to +4.1%), ahead in 4 of 10 rounds, needs 5.0% | launch modes: owner decides |
| N25 | Threads=1 | CountThenCheck | 28.0 µs (27.5 to 28.1, n=10) | 7,341.3 ns (7,329.6 to 7,354.2, n=10) | 0 B | **faster**: ahead in every round: B better by 73.8% (median of the rounds, +73.4% to +73.8%), ahead in 10 of 10 rounds, needs 5.0% | uncontended cost only |
| N25 | Threads=2 | CountThenCheck | 133.3 µs (121.9 to 153.9, n=10) | 23.4 µs (23.3 to 23.7, n=10) | 0 B | **faster**: ahead in every round: B better by 82.3% (median of the rounds, +80.7% to +84.7%), ahead in 10 of 10 rounds, needs 5.0% | apply |
| N25 | Threads=4 | CountThenCheck | 496.6 µs (466.2 to 561.6, n=10) | 46.3 µs (45.9 to 46.5, n=10) | 0 B | **faster**: ahead in every round: B better by 90.7% (median of the rounds, +90.0% to +91.8%), ahead in 10 of 10 rounds, needs 5.0% | apply |
| N25 | Threads=8 | CountThenCheck | 1,336.2 µs (1,266.7 to 1,425.9, n=10) | 120.8 µs (118.8 to 123.4, n=10) | 0 B | **faster**: ahead in every round: B better by 90.9% (median of the rounds, +90.5% to +91.6%), ahead in 10 of 10 rounds, needs 5.0% | apply |
| N26 | Tasks=1, Hold=Sync | Semaphore | 27.3 µs (27.1 to 27.6, n=10) | 17.6 µs (17.6 to 17.6, n=10) | 0 B | **faster**: ahead in every round: B better by 35.5% (median of the rounds, +35.3% to +36.2%), ahead in 10 of 10 rounds, needs 5.0% | informational: the owner's decision stands |
| N26 | Tasks=1, Hold=Yield | Semaphore | 407.4 µs (402.5 to 418.4, n=10) | 404.1 µs (392.2 to 410.6, n=10) | 200 B to 192 B | **no difference shown**: ahead in too few rounds (9 are needed): B better by 1.2% (median of the rounds, -1.3% to +4.8%), ahead in 7 of 10 rounds, needs 5.0% | informational: the owner's decision stands |
| N26 | Tasks=4, Hold=Sync | Semaphore | 27.7 µs (27.3 to 30.1, n=10) | 17.6 µs (17.6 to 17.6, n=10) | 72 B | **faster**: ahead in every round: B better by 36.6% (median of the rounds, +35.5% to +41.7%), ahead in 10 of 10 rounds, needs 5.0% | informational: the owner's decision stands |
| N26 | Tasks=4, Hold=Yield | Semaphore | 1,101.9 µs (1,040.0 to 1,137.6, n=10) | 1,164.3 µs (1,143.5 to 1,190.1, n=10) | 680 B to 385,153 B | **slower**: B is behind in every round: B worse by 5.6% (median of the rounds, -13.0% to -3.1%), ahead in 0 of 10 rounds, needs 5.0% | informational: the owner's decision stands |
| N26 | Tasks=8, Hold=Sync | Semaphore | 27.7 µs (27.3 to 27.8, n=10) | 17.6 µs (17.6 to 17.7, n=10) | 72 B | **faster**: ahead in every round: B better by 36.2% (median of the rounds, +35.4% to +36.4%), ahead in 10 of 10 rounds, needs 5.0% | informational: the owner's decision stands |
| N26 | Tasks=8, Hold=Yield | Semaphore | 1,119.0 µs (1,087.9 to 1,189.8, n=10) | 1,181.1 µs (1,154.5 to 1,227.5, n=10) | 1,224 B to 385,756 B | **no difference shown**: ahead in too few rounds (9 are needed): B worse by 4.4% (median of the rounds, -9.3% to -1.4%), ahead in 0 of 10 rounds, needs 5.0% | informational: the owner's decision stands |
| P01 | InFlight=1, Pending=False | AsyncPromise | 19.2 ns (19.0 to 29.3, n=10) | 21.6 ns (18.1 to 29.0, n=10) | 0 B | **no difference shown**: ahead in too few rounds (9 are needed): B worse by 12.3% (median of the rounds, -52.8% to +37.3%), ahead in 5 of 10 rounds, needs 5.0% | launch modes: owner decides |
| P01 | InFlight=1, Pending=False | DefaultValueTask | 19.2 ns (19.0 to 29.3, n=10) | 19.1 ns (18.4 to 22.1, n=10) | 0 B | **no difference shown**: ahead in too few rounds (9 are needed): B better by 1.3% (median of the rounds, -16.5% to +35.3%), ahead in 6 of 10 rounds, needs 5.0% | launch modes: owner decides |
| P01 | InFlight=1, Pending=False | PlainTask | 19.2 ns (19.0 to 29.3, n=10) | 15.9 ns (15.0 to 27.1, n=10) | 0 B | **no difference shown**: ahead in too few rounds (9 are needed): B better by 18.4% (median of the rounds, -39.8% to +46.6%), ahead in 8 of 10 rounds, needs 5.0% | launch modes: owner decides |
| P01 | InFlight=1, Pending=False | PromiseAsValueTask | 19.2 ns (19.0 to 29.3, n=10) | 17.6 ns (17.2 to 18.4, n=10) | 0 B | **faster**: ahead in every round: B better by 8.9% (median of the rounds, +3.5% to +37.2%), ahead in 10 of 10 rounds, needs 5.0% | launch modes: owner decides |
| P01 | InFlight=1, Pending=False | PromiseFlowingContext | 19.2 ns (19.0 to 29.3, n=10) | 18.9 ns (18.7 to 19.1, n=10) | 0 B | **no difference shown**: ahead in too few rounds (9 are needed): B better by 1.8% (median of the rounds, -0.3% to +35.6%), ahead in 8 of 10 rounds, needs 5.0% | launch modes: owner decides |
| P01 | InFlight=1, Pending=True | AsyncPromise | 44.4 ns (43.3 to 46.2, n=10) | 44.8 ns (44.5 to 49.2, n=10) | 0 B | **no difference shown**: ahead in too few rounds (9 are needed): B worse by 2.5% (median of the rounds, -10.1% to +3.5%), ahead in 3 of 10 rounds, needs 5.0% | launch modes: owner decides |
| P01 | InFlight=1, Pending=True | DefaultValueTask | 44.4 ns (43.3 to 46.2, n=10) | 51.0 ns (50.4 to 56.0, n=10) | 0 B to 152 B | **slower**: B is behind in every round: B worse by 14.8% (median of the rounds, -25.9% to -9.3%), ahead in 0 of 10 rounds, needs 5.0% | drop |
| P01 | InFlight=1, Pending=True | PlainTask | 44.4 ns (43.3 to 46.2, n=10) | 51.9 ns (50.6 to 58.6, n=10) | 0 B to 152 B | **slower**: B is behind in every round: B worse by 16.8% (median of the rounds, -35.3% to -12.2%), ahead in 0 of 10 rounds, needs 5.0% | drop |
| P01 | InFlight=1, Pending=True | PromiseAsValueTask | 44.4 ns (43.3 to 46.2, n=10) | 61.4 ns (59.9 to 70.3, n=10) | 0 B | **slower**: B is behind in every round: B worse by 36.9% (median of the rounds, -62.4% to -32.6%), ahead in 0 of 10 rounds, needs 5.0% | drop |
| P01 | InFlight=1, Pending=True | PromiseFlowingContext | 44.4 ns (43.3 to 46.2, n=10) | 51.0 ns (48.8 to 61.9, n=10) | 0 B | **slower**: B is behind in every round: B worse by 13.1% (median of the rounds, -42.1% to -10.5%), ahead in 0 of 10 rounds, needs 5.0% | drop |
| P01 | InFlight=16, Pending=False | AsyncPromise | 15.0 ns (13.9 to 22.6, n=10) | 13.5 ns (13.3 to 24.7, n=10) | 0 B | **no difference shown**: ahead in too few rounds (9 are needed): B better by 7.4% (median of the rounds, -66.7% to +40.5%), ahead in 8 of 10 rounds, needs 5.0% | launch modes: owner decides |
| P01 | InFlight=16, Pending=False | DefaultValueTask | 15.0 ns (13.9 to 22.6, n=10) | 14.1 ns (13.9 to 21.3, n=10) | 0 B | **no difference shown**: ahead in too few rounds (9 are needed): B better by 3.7% (median of the rounds, -40.4% to +38.5%), ahead in 7 of 10 rounds, needs 5.0% | launch modes: owner decides |
| P01 | InFlight=16, Pending=False | PlainTask | 15.0 ns (13.9 to 22.6, n=10) | 15.7 ns (15.0 to 16.8, n=10) | 0 B | **no difference shown**: ahead in too few rounds (9 are needed): B worse by 5.8% (median of the rounds, -12.6% to +32.9%), ahead in 4 of 10 rounds, needs 5.0% | launch modes: owner decides |
| P01 | InFlight=16, Pending=False | PromiseAsValueTask | 15.0 ns (13.9 to 22.6, n=10) | 13.5 ns (13.5 to 21.2, n=10) | 0 B | **no difference shown**: ahead in too few rounds (9 are needed): B better by 5.0% (median of the rounds, -43.4% to +40.4%), ahead in 8 of 10 rounds, needs 5.0% | launch modes: owner decides |
| P01 | InFlight=16, Pending=False | PromiseFlowingContext | 15.0 ns (13.9 to 22.6, n=10) | 13.7 ns (13.4 to 14.5, n=10) | 0 B | **faster**: ahead in enough rounds (9 are needed): B better by 6.7% (median of the rounds, -0.6% to +40.6%), ahead in 9 of 10 rounds, needs 5.0% | launch modes: owner decides |
| P01 | InFlight=16, Pending=True | AsyncPromise | 53.3 ns (51.4 to 57.8, n=10) | 47.1 ns (46.9 to 58.2, n=10) | 133 B to 0 B | **faster**: ahead in enough rounds (9 are needed): B better by 11.2% (median of the rounds, -11.5% to +18.6%), ahead in 9 of 10 rounds, needs 5.0% | launch modes: owner decides |
| P01 | InFlight=16, Pending=True | DefaultValueTask | 53.3 ns (51.4 to 57.8, n=10) | 52.4 ns (51.5 to 55.0, n=10) | 133 B to 152 B | **no difference shown**: ahead in enough rounds (9 are needed), but the gain is below what is needed: B better by 1.4% (median of the rounds, -7.0% to +8.5%), ahead in 9 of 10 rounds, needs 5.0% | launch modes: owner decides |
| P01 | InFlight=16, Pending=True | PlainTask | 53.3 ns (51.4 to 57.8, n=10) | 52.7 ns (51.5 to 57.2, n=10) | 133 B to 152 B | **no difference shown**: ahead in too few rounds (9 are needed): B worse by 0.3% (median of the rounds, -9.7% to +10.4%), ahead in 4 of 10 rounds, needs 5.0% | launch modes: owner decides |
| P01 | InFlight=16, Pending=True | PromiseAsValueTask | 53.3 ns (51.4 to 57.8, n=10) | 60.2 ns (59.3 to 72.3, n=10) | 133 B to 0 B | **slower**: B is behind in every round: B worse by 14.6% (median of the rounds, -38.5% to -3.9%), ahead in 0 of 10 rounds, needs 5.0% | launch modes: owner decides |
| P01 | InFlight=16, Pending=True | PromiseFlowingContext | 53.3 ns (51.4 to 57.8, n=10) | 48.9 ns (47.9 to 56.0, n=10) | 133 B to 0 B | **no difference shown**: ahead in too few rounds (9 are needed): B better by 8.4% (median of the rounds, -7.2% to +15.4%), ahead in 8 of 10 rounds, needs 5.0% | launch modes: owner decides |
| P01 | InFlight=64, Pending=False | AsyncPromise | 14.2 ns (14.1 to 25.0, n=10) | 13.7 ns (13.5 to 21.1, n=10) | 0 B | **no difference shown**: ahead in enough rounds (9 are needed), but the gain is below what is needed: B better by 3.8% (median of the rounds, -50.0% to +45.8%), ahead in 9 of 10 rounds, needs 5.0% | launch modes: owner decides |
| P01 | InFlight=64, Pending=False | DefaultValueTask | 14.2 ns (14.1 to 25.0, n=10) | 14.7 ns (14.0 to 15.7, n=10) | 0 B | **no difference shown**: ahead in too few rounds (9 are needed): B worse by 0.6% (median of the rounds, -11.2% to +43.1%), ahead in 4 of 10 rounds, needs 5.0% | launch modes: owner decides |
| P01 | InFlight=64, Pending=False | PlainTask | 14.2 ns (14.1 to 25.0, n=10) | 16.4 ns (15.2 to 23.7, n=10) | 0 B | **slower**: B is behind in enough rounds (9 are needed): B worse by 15.4% (median of the rounds, -54.0% to +38.8%), ahead in 1 of 10 rounds, needs 5.0% | launch modes: owner decides |
| P01 | InFlight=64, Pending=False | PromiseAsValueTask | 14.2 ns (14.1 to 25.0, n=10) | 13.7 ns (13.7 to 18.6, n=10) | 0 B | **no difference shown**: ahead in enough rounds (9 are needed), but the gain is below what is needed: B better by 3.1% (median of the rounds, -20.9% to +43.8%), ahead in 9 of 10 rounds, needs 5.0% | launch modes: owner decides |
| P01 | InFlight=64, Pending=False | PromiseFlowingContext | 14.2 ns (14.1 to 25.0, n=10) | 13.8 ns (13.8 to 25.7, n=10) | 0 B | **no difference shown**: ahead in too few rounds (9 are needed): B better by 2.2% (median of the rounds, -3.0% to +7.5%), ahead in 8 of 10 rounds, needs 5.0% | launch modes: owner decides |
| P01 | InFlight=64, Pending=True | AsyncPromise | 53.0 ns (52.5 to 61.1, n=10) | 47.0 ns (46.3 to 47.1, n=10) | 147 B to 0 B | **faster**: ahead in every round: B better by 11.9% (median of the rounds, +10.3% to +22.9%), ahead in 10 of 10 rounds, needs 5.0% | apply |
| P01 | InFlight=64, Pending=True | DefaultValueTask | 53.0 ns (52.5 to 61.1, n=10) | 52.2 ns (51.2 to 53.0, n=10) | 147 B to 152 B | **no difference shown**: ahead in enough rounds (9 are needed), but the gain is below what is needed: B better by 1.5% (median of the rounds, -0.5% to +13.3%), ahead in 9 of 10 rounds, needs 5.0% | launch modes: owner decides |
| P01 | InFlight=64, Pending=True | PlainTask | 53.0 ns (52.5 to 61.1, n=10) | 52.3 ns (50.5 to 60.6, n=10) | 147 B to 152 B | **no difference shown**: ahead in too few rounds (9 are needed): B better by 1.1% (median of the rounds, -13.9% to +17.4%), ahead in 6 of 10 rounds, needs 5.0% | launch modes: owner decides |
| P01 | InFlight=64, Pending=True | PromiseAsValueTask | 53.0 ns (52.5 to 61.1, n=10) | 60.7 ns (59.6 to 72.7, n=10) | 147 B to 0 B | **slower**: B is behind in enough rounds (9 are needed): B worse by 13.7% (median of the rounds, -38.2% to +2.4%), ahead in 1 of 10 rounds, needs 5.0% | launch modes: owner decides |
| P01 | InFlight=64, Pending=True | PromiseFlowingContext | 53.0 ns (52.5 to 61.1, n=10) | 48.7 ns (47.9 to 48.9, n=10) | 147 B to 0 B | **faster**: ahead in every round: B better by 8.5% (median of the rounds, +7.2% to +19.9%), ahead in 10 of 10 rounds, needs 5.0% | apply |
| P02 | one case | CancelationSourceToBcl | 36.8 ns (36.3 to 37.8, n=10) | 299.2 ns (294.1 to 303.0, n=10) | 0 B to 86 B | **slower**: B is behind in every round: B worse by 714.6% (median of the rounds, -730.4% to -687.1%), ahead in 0 of 10 rounds, needs 5.0% | drop |
| P02 | one case | ProtoTokenOnly | 36.8 ns (36.3 to 37.8, n=10) | 150.1 ns (149.7 to 153.5, n=10) | 0 B | **slower**: B is behind in every round: B worse by 308.2% (median of the rounds, -317.3% to -296.6%), ahead in 0 of 10 rounds, needs 5.0% | drop |
| P03 | LockPending=False | PromiseFlowingContext | 94.1 ns (90.4 to 103.7, n=10) | 110.4 ns (107.8 to 118.1, n=10) | 280 B to 0 B | **slower**: B is behind in every round: B worse by 17.5% (median of the rounds, -28.3% to -6.7%), ahead in 0 of 10 rounds, needs 5.0% | owner decides |
| P03 | LockPending=False | PromiseInnerLayer | 94.1 ns (90.4 to 103.7, n=10) | 99.1 ns (94.0 to 103.5, n=10) | 280 B to 210 B | **no difference shown**: ahead in too few rounds (9 are needed): B worse by 3.4% (median of the rounds, -11.0% to +4.9%), ahead in 2 of 10 rounds, needs 5.0% | launch modes: owner decides |
| P03 | LockPending=False | PromiseLayers | 94.1 ns (90.4 to 103.7, n=10) | 101.9 ns (100.0 to 114.2, n=10) | 280 B to 0 B | **slower**: B is behind in every round: B worse by 8.9% (median of the rounds, -13.6% to -0.8%), ahead in 0 of 10 rounds, needs 5.0% | launch modes: owner decides |
| P03 | LockPending=True | PromiseFlowingContext | 114.3 ns (112.2 to 119.4, n=10) | 129.5 ns (125.0 to 140.9, n=10) | 280 B to 0 B | **slower**: B is behind in every round: B worse by 12.5% (median of the rounds, -24.0% to -8.6%), ahead in 0 of 10 rounds, needs 5.0% | owner decides |
| P03 | LockPending=True | PromiseInnerLayer | 114.3 ns (112.2 to 119.4, n=10) | 110.6 ns (108.5 to 113.3, n=10) | 280 B to 210 B | **no difference shown**: ahead in too few rounds (9 are needed): B better by 4.4% (median of the rounds, -0.7% to +7.6%), ahead in 8 of 10 rounds, needs 5.0% | apply |
| P03 | LockPending=True | PromiseLayers | 114.3 ns (112.2 to 119.4, n=10) | 119.6 ns (115.3 to 133.6, n=10) | 280 B to 0 B | **no difference shown**: ahead in too few rounds (9 are needed): B worse by 4.9% (median of the rounds, -19.1% to +1.4%), ahead in 2 of 10 rounds, needs 5.0% | launch modes: owner decides |
| P04 | InFlight=1 | AsyncPromise | 303.7 ns (258.2 to 311.2, n=10) | 307.5 ns (287.3 to 313.3, n=10) | 0 B | **no difference shown**: ahead in too few rounds (9 are needed): B worse by 1.9% (median of the rounds, -21.3% to +6.4%), ahead in 2 of 10 rounds, needs 5.0% | drop, or measure on a quieter host |
| P04 | InFlight=1 | PlainTask | 303.7 ns (258.2 to 311.2, n=10) | 333.0 ns (271.1 to 363.4, n=10) | 0 B to 152 B | **no difference shown**: ahead in too few rounds (9 are needed): B worse by 8.7% (median of the rounds, -32.1% to +9.9%), ahead in 3 of 10 rounds, needs 5.0% | drop |
| P04 | InFlight=1 | PromiseAsValueTask | 303.7 ns (258.2 to 311.2, n=10) | 304.9 ns (296.4 to 333.4, n=10) | 0 B | **no difference shown**: ahead in too few rounds (9 are needed): B worse by 0.6% (median of the rounds, -18.3% to +3.5%), ahead in 3 of 10 rounds, needs 5.0% | drop, or measure on a quieter host |
| P04 | InFlight=1 | PromiseFlowingContext | 303.7 ns (258.2 to 311.2, n=10) | 318.6 ns (277.1 to 332.3, n=10) | 0 B | **no difference shown**: ahead in too few rounds (9 are needed): B worse by 6.5% (median of the rounds, -10.2% to +10.2%), ahead in 2 of 10 rounds, needs 5.0% | drop, or measure on a quieter host |
| P04 | InFlight=16 | AsyncPromise | 83.9 ns (74.7 to 85.7, n=10) | 80.1 ns (70.7 to 83.1, n=10) | 133 B to 0 B | **no difference shown**: ahead in enough rounds (9 are needed), but the gain is below what is needed: B better by 4.0% (median of the rounds, -11.3% to +15.5%), ahead in 9 of 10 rounds, needs 5.0% | apply |
| P04 | InFlight=16 | PlainTask | 83.9 ns (74.7 to 85.7, n=10) | 81.8 ns (73.2 to 83.2, n=10) | 133 B to 152 B | **no difference shown**: ahead in too few rounds (9 are needed): B better by 2.7% (median of the rounds, -9.7% to +12.5%), ahead in 8 of 10 rounds, needs 5.0% | launch modes: owner decides |
| P04 | InFlight=16 | PromiseAsValueTask | 83.9 ns (74.7 to 85.7, n=10) | 91.9 ns (89.3 to 99.3, n=10) | 133 B to 0 B | **slower**: B is behind in every round: B worse by 10.6% (median of the rounds, -22.5% to -4.3%), ahead in 0 of 10 rounds, needs 5.0% | launch modes: owner decides |
| P04 | InFlight=16 | PromiseFlowingContext | 83.9 ns (74.7 to 85.7, n=10) | 85.6 ns (82.7 to 86.5, n=10) | 133 B to 0 B | **no difference shown**: ahead in too few rounds (9 are needed): B worse by 1.5% (median of the rounds, -15.9% to +1.1%), ahead in 2 of 10 rounds, needs 5.0% | apply |
| P05 | Deliveries=1 | PromiseAsValueTask | 149.3 ns (141.8 to 151.0, n=10) | 171.5 ns (166.1 to 181.4, n=10) | 144 B | **slower**: B is behind in every round: B worse by 17.0% (median of the rounds, -21.1% to -11.1%), ahead in 0 of 10 rounds, needs 5.0% | drop |
| P05 | Deliveries=1 | PromiseFlowingContext | 149.3 ns (141.8 to 151.0, n=10) | 184.7 ns (179.9 to 196.1, n=10) | 144 B | **slower**: B is behind in every round: B worse by 25.3% (median of the rounds, -31.1% to -19.2%), ahead in 0 of 10 rounds, needs 5.0% | drop |
| P05 | Deliveries=16 | PromiseAsValueTask | 152.1 ns (150.1 to 155.1, n=10) | 165.7 ns (163.0 to 183.7, n=10) | 410 B to 144 B | **slower**: B is behind in every round: B worse by 9.4% (median of the rounds, -20.4% to -6.2%), ahead in 0 of 10 rounds, needs 5.0% | owner decides |
| P05 | Deliveries=16 | PromiseFlowingContext | 152.1 ns (150.1 to 155.1, n=10) | 178.9 ns (175.5 to 187.3, n=10) | 410 B to 144 B | **slower**: B is behind in every round: B worse by 18.3% (median of the rounds, -21.3% to -14.3%), ahead in 0 of 10 rounds, needs 5.0% | owner decides |
| P06 | Waiters=0 | ProtoPromiseAsyncLock | 26.7 ns (26.6 to 27.1, n=10) | 14.2 ns (14.1 to 14.2, n=10) | 1 B | **faster**: ahead in every round: B better by 47.1% (median of the rounds, +46.8% to +47.7%), ahead in 10 of 10 rounds, needs 5.0% | apply |
| P06 | Waiters=0 | Semaphore | 26.7 ns (26.6 to 27.1, n=10) | 17.8 ns (17.1 to 18.2, n=10) | 1 B | **faster**: ahead in every round: B better by 33.5% (median of the rounds, +32.0% to +36.5%), ahead in 10 of 10 rounds, needs 5.0% | apply |
| P06 | Waiters=15 | ProtoPromiseAsyncLock | 1,017.9 ns (1,010.2 to 1,027.9, n=10) | 503.5 ns (500.5 to 504.7, n=10) | 1 B | **faster**: ahead in every round: B better by 50.6% (median of the rounds, +50.2% to +51.0%), ahead in 10 of 10 rounds, needs 5.0% | apply |
| P06 | Waiters=15 | Semaphore | 1,017.9 ns (1,010.2 to 1,027.9, n=10) | 497.4 ns (493.7 to 501.0, n=10) | 1 B to 1,321 B | **faster**: ahead in every round: B better by 51.2% (median of the rounds, +50.6% to +51.6%), ahead in 10 of 10 rounds, needs 5.0% | owner decides |

## Launch modes

Arms whose round medians fall into speed modes of their processes. Investigate these only: more launches, the disassembly, or a job with `DOTNET_TieredPGO=0`.

| Item | Case | Arm | Round medians (ns) |
| --- | --- | --- | --- |
| I03 | one case | Control | 1: 55.9, 2: 56.2, 3: 55.8, 4: 57.2, 5: 67.9, 6: 56.2, 7: 55.6, 8: 56.6, 9: 56.4, 10: 55.8 |
| M07 | one case | Sequential | 1: 4,346.1, 2: 4,523.1, 3: 4,517.5, 4: 4,795.7, 5: 4,339.1, 6: 4,522.2, 7: 4,790.8, 8: 4,603.6, 9: 4,790.2, 10: 4,607.2 |
| M10 | one case | Control | 1: 10,572.6, 2: 9,775.2, 3: 9,755.0, 4: 9,760.1, 5: 14,417.5, 6: 9,982.0, 7: 10,578.1, 8: 9,765.3, 9: 10,595.7, 10: 10,587.1 |
| M10 | one case | FetchOnce | 1: 8,730.3, 2: 8,603.1, 3: 9,854.1, 4: 8,609.8, 5: 8,751.3, 6: 8,613.5, 7: 8,618.3, 8: 12,352.0, 9: 10,501.6, 10: 8,614.6 |
| M18 | one case | Control | 1: 439.2, 2: 375.1, 3: 375.8, 4: 375.0, 5: 374.9, 6: 441.2, 7: 374.8, 8: 375.0, 9: 441.0, 10: 374.9 |
| M19 | one case | Control | 1: 439.4, 2: 375.2, 3: 375.1, 4: 375.5, 5: 374.9, 6: 375.0, 7: 375.0, 8: 440.4, 9: 374.6, 10: 374.9 |
| M19 | one case | Forced | 1: 374.8, 2: 375.2, 3: 440.8, 4: 374.9, 5: 375.2, 6: 375.2, 7: 375.1, 8: 375.1, 9: 438.9, 10: 375.0 |
| M24 | one case | OutValues | 1: 1,123.7, 2: 1,124.7, 3: 1,124.7, 4: 1,124.8, 5: 1,124.0, 6: 1,123.7, 7: 1,127.4, 8: 1,128.4, 9: 1,279.2, 10: 1,128.9 |
| N09 | one case | Control | 1: 80.0, 2: 81.7, 3: 83.4, 4: 83.1, 5: 86.1, 6: 88.9, 7: 80.8, 8: 78.5, 9: 85.6, 10: 78.9 |
| N09 | one case | ThreadSlot | 1: 78.6, 2: 76.7, 3: 78.4, 4: 80.6, 5: 82.5, 6: 77.4, 7: 92.4, 8: 76.2, 9: 78.0, 10: 76.9 |
| N22 | one case | Control | 1: 7,057.7, 2: 7,105.6, 3: 7,617.3, 4: 7,484.0, 5: 8,146.7, 6: 7,038.8, 7: 7,416.5, 8: 7,080.9, 9: 7,291.0, 10: 7,042.1 |
| N24 | Stream=Skewed | Control | 1: 17,390.2, 2: 16,977.9, 3: 17,215.9, 4: 17,442.7, 5: 17,450.5, 6: 18,332.5, 7: 17,179.8, 8: 18,227.2, 9: 17,394.1, 10: 17,513.1 |
| P01 | InFlight=1, Pending=False | Control | 1: 22.7, 2: 25.5, 3: 19.0, 4: 19.5, 5: 19.0, 6: 29.3, 7: 19.1, 8: 19.0, 9: 19.0, 10: 19.4 |
| P01 | InFlight=1, Pending=False | AsyncPromise | 1: 18.1, 2: 18.4, 3: 18.4, 4: 25.1, 5: 18.4, 6: 18.4, 7: 27.2, 8: 29.0, 9: 28.0, 10: 24.7 |
| P01 | InFlight=1, Pending=False | DefaultValueTask | 1: 19.1, 2: 19.2, 3: 19.1, 4: 19.0, 5: 19.2, 6: 19.0, 7: 19.2, 8: 22.1, 9: 19.0, 10: 18.4 |
| P01 | InFlight=1, Pending=False | PlainTask | 1: 25.2, 2: 15.0, 3: 15.1, 4: 16.3, 5: 16.2, 6: 15.7, 7: 16.2, 8: 15.0, 9: 15.1, 10: 27.1 |
| P01 | InFlight=1, Pending=True | AsyncPromise | 1: 44.6, 2: 44.6, 3: 45.7, 4: 44.5, 5: 49.2, 6: 44.7, 7: 44.5, 8: 46.0, 9: 44.9, 10: 45.6 |
| P01 | InFlight=16, Pending=False | Control | 1: 22.6, 2: 20.1, 3: 14.1, 4: 13.9, 5: 14.8, 6: 14.3, 7: 15.1, 8: 17.4, 9: 14.1, 10: 15.4 |
| P01 | InFlight=16, Pending=False | AsyncPromise | 1: 13.5, 2: 13.5, 3: 13.7, 4: 13.5, 5: 24.7, 6: 17.0, 7: 13.7, 8: 13.3, 9: 13.3, 10: 13.5 |
| P01 | InFlight=16, Pending=False | DefaultValueTask | 1: 13.9, 2: 14.0, 3: 18.4, 4: 14.1, 5: 14.0, 6: 14.0, 7: 21.3, 8: 14.1, 9: 14.0, 10: 14.1 |
| P01 | InFlight=16, Pending=False | PlainTask | 1: 15.2, 2: 16.7, 3: 15.8, 4: 15.1, 5: 16.7, 6: 15.8, 7: 15.6, 8: 16.8, 9: 15.2, 10: 15.0 |
| P01 | InFlight=16, Pending=False | PromiseAsValueTask | 1: 13.5, 2: 13.5, 3: 13.5, 4: 13.5, 5: 21.2, 6: 13.5, 7: 13.8, 8: 20.9, 9: 13.5, 10: 13.5 |
| P01 | InFlight=16, Pending=False | PromiseFlowingContext | 1: 13.4, 2: 13.7, 3: 13.7, 4: 13.7, 5: 13.4, 6: 14.4, 7: 14.5, 8: 13.7, 9: 13.5, 10: 13.7 |
| P01 | InFlight=16, Pending=True | Control | 1: 52.8, 2: 57.8, 3: 53.2, 4: 53.5, 5: 53.3, 6: 52.5, 7: 51.4, 8: 52.2, 9: 53.4, 10: 54.6 |
| P01 | InFlight=16, Pending=True | AsyncPromise | 1: 47.1, 2: 47.0, 3: 47.1, 4: 47.2, 5: 46.9, 6: 47.0, 7: 47.1, 8: 58.2, 9: 47.1, 10: 50.0 |
| P01 | InFlight=16, Pending=True | PromiseAsValueTask | 1: 61.2, 2: 60.0, 3: 60.9, 4: 68.0, 5: 59.7, 6: 60.3, 7: 59.3, 8: 72.3, 9: 59.7, 10: 60.0 |
| P01 | InFlight=16, Pending=True | PromiseFlowingContext | 1: 47.9, 2: 48.9, 3: 48.8, 4: 48.5, 5: 49.3, 6: 48.8, 7: 52.7, 8: 56.0, 9: 48.8, 10: 49.2 |
| P01 | InFlight=64, Pending=False | Control | 1: 15.4, 2: 14.2, 3: 14.2, 4: 14.2, 5: 14.1, 6: 14.1, 7: 14.2, 8: 14.1, 9: 14.2, 10: 25.0 |
| P01 | InFlight=64, Pending=False | AsyncPromise | 1: 13.8, 2: 13.7, 3: 13.7, 4: 13.5, 5: 21.1, 6: 13.5, 7: 13.8, 8: 13.9, 9: 13.8, 10: 13.5 |
| P01 | InFlight=64, Pending=False | DefaultValueTask | 1: 15.6, 2: 15.2, 3: 15.6, 4: 14.2, 5: 14.1, 6: 15.7, 7: 15.6, 8: 14.0, 9: 14.2, 10: 14.2 |
| P01 | InFlight=64, Pending=False | PlainTask | 1: 23.7, 2: 15.9, 3: 17.0, 4: 17.0, 5: 15.3, 6: 15.2, 7: 17.2, 8: 15.3, 9: 17.1, 10: 15.3 |
| P01 | InFlight=64, Pending=False | PromiseAsValueTask | 1: 18.6, 2: 13.8, 3: 13.7, 4: 13.7, 5: 13.7, 6: 13.7, 7: 13.8, 8: 13.7, 9: 13.8, 10: 14.0 |
| P01 | InFlight=64, Pending=False | PromiseFlowingContext | 1: 14.3, 2: 13.9, 3: 13.9, 4: 13.8, 5: 13.8, 6: 13.8, 7: 14.4, 8: 13.8, 9: 13.8, 10: 25.7 |
| P01 | InFlight=64, Pending=True | Control | 1: 52.6, 2: 53.0, 3: 52.5, 4: 53.2, 5: 53.2, 6: 52.8, 7: 52.6, 8: 58.1, 9: 53.1, 10: 61.1 |
| P01 | InFlight=64, Pending=True | PlainTask | 1: 53.3, 2: 57.1, 3: 53.6, 4: 60.6, 5: 52.0, 6: 50.6, 7: 52.6, 8: 52.0, 9: 51.9, 10: 50.5 |
| P01 | InFlight=64, Pending=True | PromiseAsValueTask | 1: 72.7, 2: 59.6, 3: 60.9, 4: 59.8, 5: 60.0, 6: 72.6, 7: 60.5, 8: 65.3, 9: 60.9, 10: 59.7 |
| P03 | LockPending=False | Control | 1: 94.7, 2: 93.2, 3: 93.3, 4: 91.3, 5: 103.7, 6: 90.4, 7: 93.8, 8: 99.0, 9: 94.4, 10: 101.0 |
| P03 | LockPending=False | PromiseInnerLayer | 1: 96.6, 2: 94.0, 3: 103.5, 4: 95.6, 5: 98.8, 6: 100.2, 7: 102.3, 8: 100.5, 9: 99.5, 10: 96.1 |
| P03 | LockPending=False | PromiseLayers | 1: 103.1, 2: 101.5, 3: 100.0, 4: 103.6, 5: 114.2, 6: 100.4, 7: 101.5, 8: 102.0, 9: 105.3, 10: 101.8 |
| P03 | LockPending=True | PromiseLayers | 1: 133.6, 2: 120.2, 3: 117.4, 4: 123.5, 5: 115.3, 6: 118.9, 7: 130.6, 8: 130.7, 9: 117.5, 10: 117.0 |
| P04 | InFlight=16 | PlainTask | 1: 73.6, 2: 82.1, 3: 81.6, 4: 73.2, 5: 81.9, 6: 83.2, 7: 81.8, 8: 81.9, 9: 81.7, 10: 81.9 |
| P04 | InFlight=16 | PromiseAsValueTask | 1: 99.3, 2: 90.6, 3: 97.3, 4: 92.8, 5: 89.3, 6: 94.1, 7: 89.6, 8: 91.5, 9: 92.3, 10: 90.3 |

## Calibration (A/A)

`ControlAgain` runs the same code as `Control`, so every difference between them is the host's. Ratio is the A/A arm's time against Control's, per round.

| Item | Case | Per-round ratio | Median gain | Ahead | Result |
| --- | --- | --- | --- | --- | --- |
| M06 | one case | 0.995 to 1.003 | +0.4% | 9 of 10 | no difference shown |
| M09 | one case | 0.958 to 1.061 | +0.8% | 7 of 10 | no difference shown |
| M20 | one case | 0.990 to 1.038 | +0.4% | 7 of 10 | no difference shown |
| P01 | InFlight=1, Pending=False | 0.649 to 1.442 | +0.4% | 6 of 10 | no difference shown |
| P01 | InFlight=1, Pending=True | 0.959 to 1.245 | +0.7% | 5 of 10 | no difference shown |
| P01 | InFlight=16, Pending=False | 0.673 to 1.101 | +1.0% | 6 of 10 | no difference shown |
| P01 | InFlight=16, Pending=True | 0.956 to 1.329 | -0.7% | 3 of 10 | no difference shown |
| P01 | InFlight=64, Pending=False | 0.569 to 1.399 | -1.1% | 3 of 10 | no difference shown |
| P01 | InFlight=64, Pending=True | 0.862 to 1.131 | -0.5% | 4 of 10 | no difference shown |
| P02 | one case | 0.948 to 1.021 | -0.2% | 4 of 10 | no difference shown |
| P03 | LockPending=False | 0.875 to 1.037 | +2.6% | 7 of 10 | no difference shown |
| P03 | LockPending=True | 0.965 to 1.037 | -0.2% | 4 of 10 | no difference shown |
| P04 | InFlight=1 | 0.950 to 1.173 | -0.6% | 4 of 10 | no difference shown |
| P04 | InFlight=16 | 0.981 to 1.125 | +0.0% | 5 of 10 | no difference shown |
| P05 | Deliveries=1 | 0.936 to 1.003 | +3.4% | 9 of 10 | no difference shown |
| P05 | Deliveries=16 | 0.975 to 1.051 | -0.9% | 3 of 10 | no difference shown |
| P06 | Waiters=0 | 0.989 to 1.019 | +0.4% | 7 of 10 | no difference shown |
| P06 | Waiters=15 | 0.992 to 1.008 | -0.4% | 4 of 10 | no difference shown |

Suggested threshold for this host: 6.7%, the larger of the class's 5% and twice the worst A/A median gain (3.4%). Advice only: the verdicts above use the class's threshold.
