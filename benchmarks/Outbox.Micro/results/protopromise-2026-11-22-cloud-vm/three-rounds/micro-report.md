# Micro-optimization benchmarks

Items: `docs/performance/micro-optimization-audit.md`. Host class `shared`: a difference below 5% is not trusted here. Rounds: 3.

Runtime: .NET 10.0.15 (10.0.15, 10.0.1526.53008). GC: Concurrent Workstation. CPU: Intel Xeon Processor 2.10GHz. DOTNET_ and COMPlus_ variables of the run: `DOTNET_CLI_TELEMETRY_OPTOUT=1`, `DOTNET_NOLOGO=1`.

One operation is one batch (see each benchmark's summary), so read the change, not the absolute time. **faster**: ahead in every round (nine of ten) by at least the threshold. **slower**: behind in every round (nine of ten) by at least it. **no difference shown**: neither, on this host. **not measured**: an arm or its control has fewer than 5 rounds.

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
| N24 | Kafka: keep a second payload array for alternating lengths | new | none ran | **not measured** |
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
| P01 | InFlight=1, Pending=False | AsyncPromise | 35.9 ns (34.6 to 41.7, n=3) | 35.5 ns (34.8 to 38.9, n=3) | 0 B | **not measured**: 3 rounds measured both arms, 5 are needed | measure again |
| P01 | InFlight=1, Pending=False | DefaultValueTask | 35.9 ns (34.6 to 41.7, n=3) | 43.3 ns (38.3 to 50.1, n=3) | 0 B | **not measured**: 3 rounds measured both arms, 5 are needed | measure again |
| P01 | InFlight=1, Pending=False | PlainTask | 35.9 ns (34.6 to 41.7, n=3) | 34.2 ns (29.6 to 42.9, n=3) | 0 B | **not measured**: 3 rounds measured both arms, 5 are needed | measure again |
| P01 | InFlight=1, Pending=False | PromiseAsValueTask | 35.9 ns (34.6 to 41.7, n=3) | 34.8 ns (34.2 to 38.4, n=3) | 0 B | **not measured**: 3 rounds measured both arms, 5 are needed | measure again |
| P01 | InFlight=1, Pending=False | PromiseFlowingContext | 35.9 ns (34.6 to 41.7, n=3) | 38.0 ns (35.8 to 40.6, n=3) | 0 B | **not measured**: 3 rounds measured both arms, 5 are needed | measure again |
| P01 | InFlight=1, Pending=True | AsyncPromise | 91.1 ns (87.5 to 113.0, n=3) | 96.4 ns (84.0 to 114.7, n=3) | 0 B | **not measured**: 3 rounds measured both arms, 5 are needed | measure again |
| P01 | InFlight=1, Pending=True | DefaultValueTask | 91.1 ns (87.5 to 113.0, n=3) | 128.2 ns (127.4 to 137.2, n=3) | 0 B to 152 B | **not measured**: 3 rounds measured both arms, 5 are needed | measure again |
| P01 | InFlight=1, Pending=True | PlainTask | 91.1 ns (87.5 to 113.0, n=3) | 132.9 ns (115.4 to 159.1, n=3) | 0 B to 152 B | **not measured**: 3 rounds measured both arms, 5 are needed | measure again |
| P01 | InFlight=1, Pending=True | PromiseAsValueTask | 91.1 ns (87.5 to 113.0, n=3) | 118.8 ns (114.2 to 134.8, n=3) | 0 B | **not measured**: 3 rounds measured both arms, 5 are needed | measure again |
| P01 | InFlight=1, Pending=True | PromiseFlowingContext | 91.1 ns (87.5 to 113.0, n=3) | 106.3 ns (103.4 to 124.0, n=3) | 0 B | **not measured**: 3 rounds measured both arms, 5 are needed | measure again |
| P01 | InFlight=16, Pending=False | AsyncPromise | 33.6 ns (30.7 to 38.3, n=3) | 32.0 ns (27.5 to 33.1, n=3) | 0 B | **not measured**: 3 rounds measured both arms, 5 are needed | measure again |
| P01 | InFlight=16, Pending=False | DefaultValueTask | 33.6 ns (30.7 to 38.3, n=3) | 37.5 ns (33.0 to 38.4, n=3) | 0 B | **not measured**: 3 rounds measured both arms, 5 are needed | measure again |
| P01 | InFlight=16, Pending=False | PlainTask | 33.6 ns (30.7 to 38.3, n=3) | 35.0 ns (33.5 to 41.0, n=3) | 0 B | **not measured**: 3 rounds measured both arms, 5 are needed | measure again |
| P01 | InFlight=16, Pending=False | PromiseAsValueTask | 33.6 ns (30.7 to 38.3, n=3) | 27.3 ns (27.0 to 30.1, n=3) | 0 B | **not measured**: 3 rounds measured both arms, 5 are needed | measure again |
| P01 | InFlight=16, Pending=False | PromiseFlowingContext | 33.6 ns (30.7 to 38.3, n=3) | 32.3 ns (30.0 to 41.0, n=3) | 0 B | **not measured**: 3 rounds measured both arms, 5 are needed | measure again |
| P01 | InFlight=16, Pending=True | AsyncPromise | 130.5 ns (122.6 to 162.0, n=3) | 101.3 ns (93.8 to 102.3, n=3) | 133 B to 0 B | **not measured**: 3 rounds measured both arms, 5 are needed | measure again |
| P01 | InFlight=16, Pending=True | DefaultValueTask | 130.5 ns (122.6 to 162.0, n=3) | 151.9 ns (148.6 to 164.3, n=3) | 133 B to 152 B | **not measured**: 3 rounds measured both arms, 5 are needed | measure again |
| P01 | InFlight=16, Pending=True | PlainTask | 130.5 ns (122.6 to 162.0, n=3) | 129.2 ns (128.4 to 162.2, n=3) | 133 B to 152 B | **not measured**: 3 rounds measured both arms, 5 are needed | measure again |
| P01 | InFlight=16, Pending=True | PromiseAsValueTask | 130.5 ns (122.6 to 162.0, n=3) | 123.5 ns (115.9 to 162.1, n=3) | 133 B to 0 B | **not measured**: 3 rounds measured both arms, 5 are needed | measure again |
| P01 | InFlight=16, Pending=True | PromiseFlowingContext | 130.5 ns (122.6 to 162.0, n=3) | 125.7 ns (94.7 to 138.1, n=3) | 133 B to 0 B | **not measured**: 3 rounds measured both arms, 5 are needed | measure again |
| P01 | InFlight=64, Pending=False | AsyncPromise | 36.1 ns (30.6 to 36.7, n=3) | 31.6 ns (29.5 to 33.1, n=3) | 0 B | **not measured**: 3 rounds measured both arms, 5 are needed | measure again |
| P01 | InFlight=64, Pending=False | DefaultValueTask | 36.1 ns (30.6 to 36.7, n=3) | 36.9 ns (31.4 to 37.5, n=3) | 0 B | **not measured**: 3 rounds measured both arms, 5 are needed | measure again |
| P01 | InFlight=64, Pending=False | PlainTask | 36.1 ns (30.6 to 36.7, n=3) | 37.3 ns (31.6 to 43.4, n=3) | 0 B | **not measured**: 3 rounds measured both arms, 5 are needed | measure again |
| P01 | InFlight=64, Pending=False | PromiseAsValueTask | 36.1 ns (30.6 to 36.7, n=3) | 32.8 ns (30.3 to 45.8, n=3) | 0 B | **not measured**: 3 rounds measured both arms, 5 are needed | measure again |
| P01 | InFlight=64, Pending=False | PromiseFlowingContext | 36.1 ns (30.6 to 36.7, n=3) | 34.9 ns (31.0 to 39.8, n=3) | 0 B | **not measured**: 3 rounds measured both arms, 5 are needed | measure again |
| P01 | InFlight=64, Pending=True | AsyncPromise | 127.2 ns (122.9 to 154.4, n=3) | 107.8 ns (96.5 to 110.1, n=3) | 147 B to 0 B | **not measured**: 3 rounds measured both arms, 5 are needed | measure again |
| P01 | InFlight=64, Pending=True | DefaultValueTask | 127.2 ns (122.9 to 154.4, n=3) | 133.1 ns (128.7 to 136.8, n=3) | 147 B to 152 B | **not measured**: 3 rounds measured both arms, 5 are needed | measure again |
| P01 | InFlight=64, Pending=True | PlainTask | 127.2 ns (122.9 to 154.4, n=3) | 130.2 ns (126.4 to 150.8, n=3) | 147 B to 152 B | **not measured**: 3 rounds measured both arms, 5 are needed | measure again |
| P01 | InFlight=64, Pending=True | PromiseAsValueTask | 127.2 ns (122.9 to 154.4, n=3) | 149.2 ns (114.8 to 158.2, n=3) | 147 B to 0 B | **not measured**: 3 rounds measured both arms, 5 are needed | measure again |
| P01 | InFlight=64, Pending=True | PromiseFlowingContext | 127.2 ns (122.9 to 154.4, n=3) | 110.4 ns (89.0 to 127.7, n=3) | 147 B to 0 B | **not measured**: 3 rounds measured both arms, 5 are needed | measure again |
| P02 | one case | CancelationSourceToBcl | 91.5 ns (77.4 to 92.1, n=3) | 565.9 ns (546.2 to 579.7, n=3) | 0 B to 86 B | **not measured**: 3 rounds measured both arms, 5 are needed | measure again |
| P02 | one case | ProtoTokenOnly | 91.5 ns (77.4 to 92.1, n=3) | 303.2 ns (299.1 to 308.6, n=3) | 0 B | **not measured**: 3 rounds measured both arms, 5 are needed | measure again |
| P03 | LockPending=False | PromiseFlowingContext | 269.8 ns (246.6 to 291.6, n=3) | 212.8 ns (198.7 to 276.9, n=3) | 280 B to 0 B | **not measured**: 3 rounds measured both arms, 5 are needed | measure again |
| P03 | LockPending=False | PromiseInnerLayer | 269.8 ns (246.6 to 291.6, n=3) | 276.0 ns (266.7 to 310.3, n=3) | 280 B to 210 B | **not measured**: 3 rounds measured both arms, 5 are needed | measure again |
| P03 | LockPending=False | PromiseLayers | 269.8 ns (246.6 to 291.6, n=3) | 243.8 ns (202.5 to 251.7, n=3) | 280 B to 0 B | **not measured**: 3 rounds measured both arms, 5 are needed | measure again |
| P03 | LockPending=True | PromiseFlowingContext | 325.8 ns (321.2 to 404.6, n=3) | 359.3 ns (330.2 to 501.8, n=3) | 280 B to 0 B | **not measured**: 3 rounds measured both arms, 5 are needed | measure again |
| P03 | LockPending=True | PromiseInnerLayer | 325.8 ns (321.2 to 404.6, n=3) | 319.5 ns (297.4 to 329.0, n=3) | 280 B to 210 B | **not measured**: 3 rounds measured both arms, 5 are needed | measure again |
| P03 | LockPending=True | PromiseLayers | 325.8 ns (321.2 to 404.6, n=3) | 254.8 ns (232.4 to 280.4, n=3) | 280 B to 0 B | **not measured**: 3 rounds measured both arms, 5 are needed | measure again |
| P04 | InFlight=1 | AsyncPromise | 1,376.3 ns (1,373.2 to 1,398.4, n=3) | 1,199.6 ns (1,123.2 to 1,449.3, n=3) | 0 B | **not measured**: 3 rounds measured both arms, 5 are needed | measure again |
| P04 | InFlight=1 | PlainTask | 1,376.3 ns (1,373.2 to 1,398.4, n=3) | 1,420.1 ns (1,355.3 to 1,644.9, n=3) | 0 B to 152 B | **not measured**: 3 rounds measured both arms, 5 are needed | measure again |
| P04 | InFlight=1 | PromiseAsValueTask | 1,376.3 ns (1,373.2 to 1,398.4, n=3) | 1,652.8 ns (1,568.8 to 1,671.8, n=3) | 0 B | **not measured**: 3 rounds measured both arms, 5 are needed | measure again |
| P04 | InFlight=1 | PromiseFlowingContext | 1,376.3 ns (1,373.2 to 1,398.4, n=3) | 1,725.6 ns (1,686.8 to 1,835.0, n=3) | 0 B | **not measured**: 3 rounds measured both arms, 5 are needed | measure again |
| P04 | InFlight=16 | AsyncPromise | 442.0 ns (404.1 to 448.0, n=3) | 358.2 ns (329.1 to 361.4, n=3) | 133 B to 0 B | **not measured**: 3 rounds measured both arms, 5 are needed | measure again |
| P04 | InFlight=16 | PlainTask | 442.0 ns (404.1 to 448.0, n=3) | 390.9 ns (384.9 to 400.1, n=3) | 133 B to 152 B | **not measured**: 3 rounds measured both arms, 5 are needed | measure again |
| P04 | InFlight=16 | PromiseAsValueTask | 442.0 ns (404.1 to 448.0, n=3) | 447.8 ns (444.8 to 610.3, n=3) | 133 B to 0 B | **not measured**: 3 rounds measured both arms, 5 are needed | measure again |
| P04 | InFlight=16 | PromiseFlowingContext | 442.0 ns (404.1 to 448.0, n=3) | 388.3 ns (368.0 to 434.5, n=3) | 133 B to 0 B | **not measured**: 3 rounds measured both arms, 5 are needed | measure again |
| P05 | Deliveries=1 | PromiseAsValueTask | 473.7 ns (461.8 to 610.2, n=3) | 457.6 ns (391.6 to 541.2, n=3) | 144 B | **not measured**: 3 rounds measured both arms, 5 are needed | measure again |
| P05 | Deliveries=1 | PromiseFlowingContext | 473.7 ns (461.8 to 610.2, n=3) | 415.8 ns (382.6 to 589.8, n=3) | 144 B | **not measured**: 3 rounds measured both arms, 5 are needed | measure again |
| P05 | Deliveries=16 | PromiseAsValueTask | 425.6 ns (389.2 to 436.6, n=3) | 424.9 ns (385.4 to 518.5, n=3) | 410 B to 144 B | **not measured**: 3 rounds measured both arms, 5 are needed | measure again |
| P05 | Deliveries=16 | PromiseFlowingContext | 425.6 ns (389.2 to 436.6, n=3) | 543.1 ns (468.5 to 556.2, n=3) | 410 B to 144 B | **not measured**: 3 rounds measured both arms, 5 are needed | measure again |
| P06 | Waiters=0 | ProtoPromiseAsyncLock | 61.9 ns (58.2 to 66.9, n=3) | 39.3 ns (34.9 to 40.0, n=3) | 1 B | **not measured**: 3 rounds measured both arms, 5 are needed | measure again |
| P06 | Waiters=0 | Semaphore | 61.9 ns (58.2 to 66.9, n=3) | 44.0 ns (42.8 to 45.7, n=3) | 1 B | **not measured**: 3 rounds measured both arms, 5 are needed | measure again |
| P06 | Waiters=15 | ProtoPromiseAsyncLock | 2,513.6 ns (2,107.1 to 3,588.4, n=3) | 1,269.7 ns (1,173.6 to 1,284.5, n=3) | 1 B | **not measured**: 3 rounds measured both arms, 5 are needed | measure again |
| P06 | Waiters=15 | Semaphore | 2,513.6 ns (2,107.1 to 3,588.4, n=3) | 1,494.9 ns (1,468.3 to 1,572.8, n=3) | 1 B to 1,321 B | **not measured**: 3 rounds measured both arms, 5 are needed | measure again |

## Calibration (A/A)

`ControlAgain` runs the same code as `Control`, so every difference between them is the host's. Ratio is the A/A arm's time against Control's, per round.

| Item | Case | Per-round ratio | Median gain | Ahead | Result |
| --- | --- | --- | --- | --- | --- |
| P01 | InFlight=1, Pending=False | 0.975 to 1.064 | -0.4% | 1 of 3 | not measured |
| P01 | InFlight=1, Pending=True | 0.785 to 1.298 | -8.0% | 1 of 3 | not measured |
| P01 | InFlight=16, Pending=False | 0.900 to 1.005 | +5.9% | 2 of 3 | not measured |
| P01 | InFlight=16, Pending=True | 0.790 to 1.178 | -12.9% | 1 of 3 | not measured |
| P01 | InFlight=64, Pending=False | 0.772 to 1.041 | +5.4% | 2 of 3 | not measured |
| P01 | InFlight=64, Pending=True | 0.882 to 1.451 | -14.7% | 1 of 3 | not measured |
| P03 | LockPending=False | 0.978 to 1.308 | -30.8% | 1 of 3 | not measured |
| P03 | LockPending=True | 0.693 to 1.321 | +4.3% | 2 of 3 | not measured |
| P04 | InFlight=1 | 1.025 to 1.090 | -5.7% | 0 of 3 | not measured |
| P04 | InFlight=16 | 0.632 to 1.230 | -5.0% | 1 of 3 | not measured |
| P05 | Deliveries=1 | 0.912 to 1.119 | +5.1% | 2 of 3 | not measured |
| P05 | Deliveries=16 | 0.869 to 0.974 | +8.7% | 3 of 3 | not measured |

Suggested threshold for this host: 61.6%, the larger of the class's 5% and twice the worst A/A median gain (30.8%). Advice only: the verdicts above use the class's threshold.
