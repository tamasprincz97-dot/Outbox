# Micro-optimization benchmarks

Items: `docs/performance/micro-optimization-audit.md`. Host class `shared`: a difference below 5% is not trusted here. Rounds: 3.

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
| P01 | ProtoPromise: the per-message publish method as async Promise, Task and ValueTask | new | AsyncPromise, DefaultValueTask, PlainTask, PromiseAsValueTask, PromiseFlowingContext | **not measured** |
| P02 | ProtoPromise: a phase deadline from CancelationSource instead of the reused source | new | CancelationSourceToBcl, ProtoTokenOnly | **not measured** |
| P03 | ProtoPromise: the RabbitMQ publisher's two async layers per message as promises | new | PromiseFlowingContext, PromiseInnerLayer, PromiseLayers | **not measured** |
| P04 | ProtoPromise: the per-message publish method with confirms on another thread | new | AsyncPromise, PlainTask, PromiseAsValueTask, PromiseFlowingContext | **not measured** |
| P05 | ProtoPromise: the inbox repository's begin and commit as promises behind ValueTask | new | PromiseAsValueTask, PromiseFlowingContext | **not measured** |
| P06 | ProtoPromise: AsyncLock instead of DotNext's AsyncExclusiveLock for the send lock | new | ProtoPromiseAsyncLock, Semaphore | **not measured** |

## Every arm

| Item | Case | Arm | Control | Candidate | Allocated | Result | Recommendation |
| --- | --- | --- | --- | --- | --- | --- | --- |
| P01 | InFlight=1, Pending=False | AsyncPromise | 26.3 ns (26.0 to 27.1, n=3) | 27.2 ns (25.9 to 27.5, n=3) | 0 B | **not measured**: 3 rounds measured both arms, 5 are needed | measure again |
| P01 | InFlight=1, Pending=False | DefaultValueTask | 26.3 ns (26.0 to 27.1, n=3) | 27.9 ns (27.9 to 28.0, n=3) | 0 B | **not measured**: 3 rounds measured both arms, 5 are needed | measure again |
| P01 | InFlight=1, Pending=False | PlainTask | 26.3 ns (26.0 to 27.1, n=3) | 22.7 ns (22.7 to 22.7, n=3) | 0 B | **not measured**: 3 rounds measured both arms, 5 are needed | measure again |
| P01 | InFlight=1, Pending=False | PromiseAsValueTask | 26.3 ns (26.0 to 27.1, n=3) | 27.1 ns (27.0 to 27.2, n=3) | 0 B | **not measured**: 3 rounds measured both arms, 5 are needed | measure again |
| P01 | InFlight=1, Pending=False | PromiseFlowingContext | 26.3 ns (26.0 to 27.1, n=3) | 27.5 ns (27.4 to 27.6, n=3) | 0 B | **not measured**: 3 rounds measured both arms, 5 are needed | measure again |
| P01 | InFlight=1, Pending=True | AsyncPromise | 67.7 ns (67.6 to 67.8, n=3) | 66.7 ns (65.8 to 68.2, n=3) | 0 B | **not measured**: 3 rounds measured both arms, 5 are needed | measure again |
| P01 | InFlight=1, Pending=True | DefaultValueTask | 67.7 ns (67.6 to 67.8, n=3) | 82.7 ns (77.7 to 84.6, n=3) | 0 B to 152 B | **not measured**: 3 rounds measured both arms, 5 are needed | measure again |
| P01 | InFlight=1, Pending=True | PlainTask | 67.7 ns (67.6 to 67.8, n=3) | 79.6 ns (77.5 to 80.2, n=3) | 0 B to 152 B | **not measured**: 3 rounds measured both arms, 5 are needed | measure again |
| P01 | InFlight=1, Pending=True | PromiseAsValueTask | 67.7 ns (67.6 to 67.8, n=3) | 94.3 ns (88.9 to 95.0, n=3) | 0 B | **not measured**: 3 rounds measured both arms, 5 are needed | measure again |
| P01 | InFlight=1, Pending=True | PromiseFlowingContext | 67.7 ns (67.6 to 67.8, n=3) | 73.5 ns (72.8 to 73.5, n=3) | 0 B | **not measured**: 3 rounds measured both arms, 5 are needed | measure again |
| P01 | InFlight=16, Pending=False | AsyncPromise | 21.0 ns (20.9 to 21.0, n=3) | 20.4 ns (19.8 to 25.3, n=3) | 0 B | **not measured**: 3 rounds measured both arms, 5 are needed | launch modes: owner decides |
| P01 | InFlight=16, Pending=False | DefaultValueTask | 21.0 ns (20.9 to 21.0, n=3) | 20.9 ns (20.8 to 20.9, n=3) | 0 B | **not measured**: 3 rounds measured both arms, 5 are needed | measure again |
| P01 | InFlight=16, Pending=False | PlainTask | 21.0 ns (20.9 to 21.0, n=3) | 29.9 ns (23.6 to 39.0, n=3) | 0 B | **not measured**: 3 rounds measured both arms, 5 are needed | measure again |
| P01 | InFlight=16, Pending=False | PromiseAsValueTask | 21.0 ns (20.9 to 21.0, n=3) | 20.2 ns (20.1 to 36.2, n=3) | 0 B | **not measured**: 3 rounds measured both arms, 5 are needed | launch modes: owner decides |
| P01 | InFlight=16, Pending=False | PromiseFlowingContext | 21.0 ns (20.9 to 21.0, n=3) | 21.2 ns (20.1 to 36.3, n=3) | 0 B | **not measured**: 3 rounds measured both arms, 5 are needed | launch modes: owner decides |
| P01 | InFlight=16, Pending=True | AsyncPromise | 81.4 ns (80.5 to 86.6, n=3) | 69.6 ns (69.4 to 69.7, n=3) | 133 B to 0 B | **not measured**: 3 rounds measured both arms, 5 are needed | measure again |
| P01 | InFlight=16, Pending=True | DefaultValueTask | 81.4 ns (80.5 to 86.6, n=3) | 81.0 ns (80.7 to 82.8, n=3) | 133 B to 152 B | **not measured**: 3 rounds measured both arms, 5 are needed | measure again |
| P01 | InFlight=16, Pending=True | PlainTask | 81.4 ns (80.5 to 86.6, n=3) | 80.4 ns (77.8 to 80.5, n=3) | 133 B to 152 B | **not measured**: 3 rounds measured both arms, 5 are needed | measure again |
| P01 | InFlight=16, Pending=True | PromiseAsValueTask | 81.4 ns (80.5 to 86.6, n=3) | 89.7 ns (89.5 to 96.8, n=3) | 133 B to 0 B | **not measured**: 3 rounds measured both arms, 5 are needed | measure again |
| P01 | InFlight=16, Pending=True | PromiseFlowingContext | 81.4 ns (80.5 to 86.6, n=3) | 72.9 ns (72.7 to 73.6, n=3) | 133 B to 0 B | **not measured**: 3 rounds measured both arms, 5 are needed | measure again |
| P01 | InFlight=64, Pending=False | AsyncPromise | 23.1 ns (23.0 to 23.1, n=3) | 20.6 ns (20.4 to 20.6, n=3) | 0 B | **not measured**: 3 rounds measured both arms, 5 are needed | measure again |
| P01 | InFlight=64, Pending=False | DefaultValueTask | 23.1 ns (23.0 to 23.1, n=3) | 21.7 ns (21.5 to 23.0, n=3) | 0 B | **not measured**: 3 rounds measured both arms, 5 are needed | launch modes: owner decides |
| P01 | InFlight=64, Pending=False | PlainTask | 23.1 ns (23.0 to 23.1, n=3) | 23.7 ns (23.7 to 24.0, n=3) | 0 B | **not measured**: 3 rounds measured both arms, 5 are needed | measure again |
| P01 | InFlight=64, Pending=False | PromiseAsValueTask | 23.1 ns (23.0 to 23.1, n=3) | 20.5 ns (20.5 to 20.5, n=3) | 0 B | **not measured**: 3 rounds measured both arms, 5 are needed | measure again |
| P01 | InFlight=64, Pending=False | PromiseFlowingContext | 23.1 ns (23.0 to 23.1, n=3) | 20.7 ns (20.2 to 26.0, n=3) | 0 B | **not measured**: 3 rounds measured both arms, 5 are needed | measure again |
| P01 | InFlight=64, Pending=True | AsyncPromise | 85.9 ns (82.1 to 92.0, n=3) | 69.9 ns (69.8 to 70.0, n=3) | 147 B to 0 B | **not measured**: 3 rounds measured both arms, 5 are needed | measure again |
| P01 | InFlight=64, Pending=True | DefaultValueTask | 85.9 ns (82.1 to 92.0, n=3) | 85.8 ns (80.0 to 87.3, n=3) | 147 B to 152 B | **not measured**: 3 rounds measured both arms, 5 are needed | launch modes: owner decides |
| P01 | InFlight=64, Pending=True | PlainTask | 85.9 ns (82.1 to 92.0, n=3) | 81.4 ns (78.0 to 92.3, n=3) | 147 B to 152 B | **not measured**: 3 rounds measured both arms, 5 are needed | launch modes: owner decides |
| P01 | InFlight=64, Pending=True | PromiseAsValueTask | 85.9 ns (82.1 to 92.0, n=3) | 89.4 ns (88.8 to 89.5, n=3) | 147 B to 0 B | **not measured**: 3 rounds measured both arms, 5 are needed | launch modes: owner decides |
| P01 | InFlight=64, Pending=True | PromiseFlowingContext | 85.9 ns (82.1 to 92.0, n=3) | 72.8 ns (71.6 to 82.0, n=3) | 147 B to 0 B | **not measured**: 3 rounds measured both arms, 5 are needed | launch modes: owner decides |
| P02 | one case | CancelationSourceToBcl | 55.3 ns (53.9 to 56.0, n=3) | 410.7 ns (409.7 to 413.1, n=3) | 0 B to 86 B | **not measured**: 3 rounds measured both arms, 5 are needed | measure again |
| P02 | one case | ProtoTokenOnly | 55.3 ns (53.9 to 56.0, n=3) | 222.5 ns (222.1 to 222.6, n=3) | 0 B | **not measured**: 3 rounds measured both arms, 5 are needed | measure again |
| P03 | LockPending=False | PromiseFlowingContext | 151.7 ns (142.6 to 152.1, n=3) | 165.7 ns (159.1 to 174.0, n=3) | 280 B to 0 B | **not measured**: 3 rounds measured both arms, 5 are needed | launch modes: owner decides |
| P03 | LockPending=False | PromiseInnerLayer | 151.7 ns (142.6 to 152.1, n=3) | 148.3 ns (144.6 to 149.5, n=3) | 280 B to 210 B | **not measured**: 3 rounds measured both arms, 5 are needed | measure again |
| P03 | LockPending=False | PromiseLayers | 151.7 ns (142.6 to 152.1, n=3) | 149.6 ns (148.4 to 150.2, n=3) | 280 B to 0 B | **not measured**: 3 rounds measured both arms, 5 are needed | measure again |
| P03 | LockPending=True | PromiseFlowingContext | 178.2 ns (176.0 to 203.0, n=3) | 197.0 ns (193.7 to 204.5, n=3) | 280 B to 0 B | **not measured**: 3 rounds measured both arms, 5 are needed | measure again |
| P03 | LockPending=True | PromiseInnerLayer | 178.2 ns (176.0 to 203.0, n=3) | 170.4 ns (170.4 to 184.1, n=3) | 280 B to 210 B | **not measured**: 3 rounds measured both arms, 5 are needed | launch modes: owner decides |
| P03 | LockPending=True | PromiseLayers | 178.2 ns (176.0 to 203.0, n=3) | 175.5 ns (174.3 to 176.3, n=3) | 280 B to 0 B | **not measured**: 3 rounds measured both arms, 5 are needed | measure again |
| P04 | InFlight=1 | AsyncPromise | 599.6 ns (596.7 to 606.4, n=3) | 548.3 ns (544.9 to 562.5, n=3) | 0 B | **not measured**: 3 rounds measured both arms, 5 are needed | measure again |
| P04 | InFlight=1 | PlainTask | 599.6 ns (596.7 to 606.4, n=3) | 612.1 ns (574.5 to 681.6, n=3) | 0 B to 152 B | **not measured**: 3 rounds measured both arms, 5 are needed | measure again |
| P04 | InFlight=1 | PromiseAsValueTask | 599.6 ns (596.7 to 606.4, n=3) | 639.7 ns (627.7 to 658.9, n=3) | 0 B | **not measured**: 3 rounds measured both arms, 5 are needed | measure again |
| P04 | InFlight=1 | PromiseFlowingContext | 599.6 ns (596.7 to 606.4, n=3) | 649.1 ns (644.8 to 654.2, n=3) | 0 B | **not measured**: 3 rounds measured both arms, 5 are needed | measure again |
| P04 | InFlight=16 | AsyncPromise | 160.9 ns (158.7 to 165.8, n=3) | 153.7 ns (152.5 to 161.0, n=3) | 133 B to 0 B | **not measured**: 3 rounds measured both arms, 5 are needed | measure again |
| P04 | InFlight=16 | PlainTask | 160.9 ns (158.7 to 165.8, n=3) | 157.3 ns (155.8 to 158.2, n=3) | 133 B to 152 B | **not measured**: 3 rounds measured both arms, 5 are needed | measure again |
| P04 | InFlight=16 | PromiseAsValueTask | 160.9 ns (158.7 to 165.8, n=3) | 168.2 ns (166.8 to 168.4, n=3) | 133 B to 0 B | **not measured**: 3 rounds measured both arms, 5 are needed | measure again |
| P04 | InFlight=16 | PromiseFlowingContext | 160.9 ns (158.7 to 165.8, n=3) | 159.7 ns (158.0 to 162.8, n=3) | 133 B to 0 B | **not measured**: 3 rounds measured both arms, 5 are needed | measure again |
| P05 | Deliveries=1 | PromiseAsValueTask | 227.7 ns (222.2 to 231.5, n=3) | 254.3 ns (252.9 to 266.4, n=3) | 144 B | **not measured**: 3 rounds measured both arms, 5 are needed | measure again |
| P05 | Deliveries=1 | PromiseFlowingContext | 227.7 ns (222.2 to 231.5, n=3) | 273.0 ns (271.9 to 278.3, n=3) | 144 B | **not measured**: 3 rounds measured both arms, 5 are needed | measure again |
| P05 | Deliveries=16 | PromiseAsValueTask | 236.5 ns (236.5 to 240.2, n=3) | 253.5 ns (252.2 to 264.7, n=3) | 410 B to 144 B | **not measured**: 3 rounds measured both arms, 5 are needed | measure again |
| P05 | Deliveries=16 | PromiseFlowingContext | 236.5 ns (236.5 to 240.2, n=3) | 270.1 ns (269.5 to 275.5, n=3) | 410 B to 144 B | **not measured**: 3 rounds measured both arms, 5 are needed | measure again |
| P06 | Waiters=0 | ProtoPromiseAsyncLock | 39.3 ns (39.1 to 39.4, n=3) | 20.5 ns (20.4 to 20.6, n=3) | 1 B | **not measured**: 3 rounds measured both arms, 5 are needed | measure again |
| P06 | Waiters=0 | Semaphore | 39.3 ns (39.1 to 39.4, n=3) | 25.8 ns (25.3 to 26.1, n=3) | 1 B | **not measured**: 3 rounds measured both arms, 5 are needed | measure again |
| P06 | Waiters=15 | ProtoPromiseAsyncLock | 1,499.9 ns (1,494.2 to 1,508.7, n=3) | 741.8 ns (741.1 to 742.3, n=3) | 1 B | **not measured**: 3 rounds measured both arms, 5 are needed | measure again |
| P06 | Waiters=15 | Semaphore | 1,499.9 ns (1,494.2 to 1,508.7, n=3) | 740.5 ns (739.7 to 918.3, n=3) | 1 B to 1,321 B | **not measured**: 3 rounds measured both arms, 5 are needed | measure again |

## Launch modes

Arms whose round medians fall into speed modes of their processes. Investigate these only: more launches, the disassembly, or a job with `DOTNET_TieredPGO=0`.

| Item | Case | Arm | Round medians (ns) |
| --- | --- | --- | --- |
| P01 | InFlight=16, Pending=False | AsyncPromise | 1: 25.3, 2: 19.8, 3: 20.4 |
| P01 | InFlight=16, Pending=False | PromiseAsValueTask | 1: 36.2, 2: 20.2, 3: 20.1 |
| P01 | InFlight=16, Pending=False | PromiseFlowingContext | 1: 21.2, 2: 20.1, 3: 36.3 |
| P01 | InFlight=64, Pending=False | DefaultValueTask | 1: 21.7, 2: 21.5, 3: 23.0 |
| P01 | InFlight=64, Pending=True | Control | 1: 92.0, 2: 82.1, 3: 85.9 |
| P01 | InFlight=64, Pending=True | PlainTask | 1: 81.4, 2: 92.3, 3: 78.0 |
| P01 | InFlight=64, Pending=True | PromiseFlowingContext | 1: 72.8, 2: 71.6, 3: 82.0 |
| P03 | LockPending=False | PromiseFlowingContext | 1: 165.7, 2: 174.0, 3: 159.1 |
| P03 | LockPending=True | PromiseInnerLayer | 1: 170.4, 2: 184.1, 3: 170.4 |

## Calibration (A/A)

`ControlAgain` runs the same code as `Control`, so every difference between them is the host's. Ratio is the A/A arm's time against Control's, per round.

| Item | Case | Per-round ratio | Median gain | Ahead | Result |
| --- | --- | --- | --- | --- | --- |
| P01 | InFlight=1, Pending=False | 1.046 to 1.060 | -5.5% | 0 of 3 | not measured |
| P01 | InFlight=1, Pending=True | 0.990 to 1.001 | +0.0% | 2 of 3 | not measured |
| P01 | InFlight=16, Pending=False | 1.010 to 1.067 | -5.8% | 0 of 3 | not measured |
| P01 | InFlight=16, Pending=True | 0.928 to 1.027 | +0.2% | 2 of 3 | not measured |
| P01 | InFlight=64, Pending=False | 0.912 to 1.431 | +8.8% | 2 of 3 | not measured |
| P01 | InFlight=64, Pending=True | 0.894 to 0.997 | +1.4% | 3 of 3 | not measured |
| P02 | one case | 0.979 to 0.999 | +1.3% | 3 of 3 | not measured |
| P03 | LockPending=False | 0.994 to 1.064 | -6.0% | 1 of 3 | not measured |
| P03 | LockPending=True | 0.868 to 0.998 | +0.7% | 3 of 3 | not measured |
| P04 | InFlight=1 | 0.973 to 1.003 | +0.1% | 2 of 3 | not measured |
| P04 | InFlight=16 | 0.959 to 0.991 | +2.9% | 3 of 3 | not measured |
| P05 | Deliveries=1 | 0.971 to 1.090 | +2.7% | 2 of 3 | not measured |
| P05 | Deliveries=16 | 0.971 to 1.027 | -0.7% | 1 of 3 | not measured |
| P06 | Waiters=0 | 0.927 to 0.994 | +1.4% | 3 of 3 | not measured |
| P06 | Waiters=15 | 0.994 to 1.018 | +0.4% | 2 of 3 | not measured |

Suggested threshold for this host: 17.6%, the larger of the class's 5% and twice the worst A/A median gain (8.8%). Advice only: the verdicts above use the class's threshold.
