# ProtoPromise Step 0 results: shipped-publisher box allocations on WSL2 (2026-12-07)

Step 0 of the [internal-copy plan](protopromise-vendoring-plan-2026-12-06.md#3-step-0-measure-the-shipped-paths-misses-no-new-library-code)
profiled the five shipped publishers with `dotnet-trace --profile gc-verbose`, following the
[guide's procedure](protopromise-benchmarks-guide.md#step-0-profile-the-shipped-publishers-on-wsl2).

## Verdict

**Proceed to Stage 1** for RabbitMQ AMQP 1.0, Dekaf and NATS JetStream. Each allocates a
`PoolingAsyncValueTaskMethodBuilder` state-machine box about once per message, 15 to 40 times the 10 B/message
minimum used for this run. No publisher box was detected for RabbitMQ 0.9.1 or Confluent Kafka; at the measured
configuration their box allocation is below the detection limit of about 1.6 B/message.

Stage 1 allowlist from this run:

| Publisher | Method | Sampled ticks | Box B/message |
| --- | --- | --- | --- |
| RabbitMQ AMQP 1.0 | `RabbitMqAmqp10OutboxPublisher.PublishCoreAsync` | 734 | 399.7 |
| Dekaf | `KafkaDekafOutboxPublisher.PublishAsync` | 629 | 335.2 |
| NATS JetStream | `NatsOutboxPublisher.SendAsync` | 291 | 154.8 |

## Setup

- Commit 33a3c27 on `docs/protopromise-vendoring-plan`, Ubuntu 24.04.5 on WSL2, 20 cores.
- .NET SDK 10.0.404, runtime 10.0.15, workstation GC.
- Services: the local `benchmarks/compose.yml` containers in Docker Desktop, reached from Ubuntu over localhost.
- Workload: 200,000 messages, 8,192 B JSON payload, warm-up 500, `--publish-parallelism 16 --batch-size 100
  --batch-publish 0 --offered-rate 0 --dispatch-trace-every 1000000`, one consumer, inbox batch 1, one concurrent
  dispatch batch.
- Timeouts: `--run-timeout-seconds 3600 --drain-timeout-seconds 1800`. The first attempt used the guide's command
  without a drain timeout. All five runs stopped with exit 134 after the 60-second default drain timeout, with
  17,000 to 23,500 messages handled. The guide now sets the drain timeout.
- Minimum useful saving: 10 B/message, the guide's example value. The owner did not set another value.

## Calibration

P01 (`counters --filter P01 --time-only --blocks 3 --block-ms 40`) showed the pending `Control` box as
``StateMachineBox`1[VoidTaskResult, Princz.Outbox.Benchmark.Micro.P01_PublishStateMachine+<PooledAt>d__26]``
with 109,341 sampled ticks. The other arms appeared as separate types (`<TaskAt>d__28`, `<DefaultAt>d__27`), so they
stay out of the control. No events were lost. The type name was enough to identify each method, so allocation
stacks were not resolved. The runtime names the pooling builder's box ``StateMachineBox`1`` and the `Task` and
non-pooling `ValueTask` box ``AsyncStateMachineBox`1``.

## Per-broker runs

Every run finished with exit 0. Admitted, business-committed, first-handler entries and handler attempts all equal
200,000, with no duplicates, no negative latencies, and no lost trace events.

| Broker | Handler msg/s | Producer msg/s | Window | Ticks in window (before / after) | 1 tick in B/message |
| --- | --- | --- | --- | --- | --- |
| rabbitmq | 277.9 | 2,875 | 719.8 s | 43,582 (490 / 447) | 0.546 |
| rabbitmq-amqp10 | 279.2 | 3,025 | 716.2 s | 63,302 (552 / 451) | 0.546 |
| kafka | 218.0 | 6,294 | 917.6 s | 36,374 (463 / 447) | 0.533 |
| kafka-dekaf | 217.9 | 4,892 | 917.7 s | 36,143 (514 / 447) | 0.533 |
| jetstream | 225.3 | 3,052 | 887.8 s | 70,846 (569 / 447) | 0.540 |

The window runs from `dispatchTrace.measurementStartedUtc` to that time plus the largest
`results[].acknowledgedAtMs`. It includes the long inbox drain; the dispatcher finished publishing early in the
window. The denominator is `report.firstBusinessHandlerEntries` (200,000, equal to 2,000 dispatch batches of 100).
Byte figures are the sum of `AllocationAmount64` over sampled ticks for each box type.

## `Princz.Outbox` boxes per message

| Broker | Publisher box | Other library boxes | Library total |
| --- | --- | --- | --- |
| rabbitmq | none | inbox `BeginProcessingAsync` 8.5, `TryInsertAsync` 4.2, four outbox methods at 0.5 each | 14.9 |
| rabbitmq-amqp10 | 399.7 | `BeginProcessingAsync` 6.4, `TryInsertAsync` 2.1, `PublishInWindowAsync` 1.6, three singles | 411.5 |
| kafka | none | `BeginProcessingAsync` 1.1, six singles at 0.5 each | 4.3 |
| kafka-dekaf | 335.2 | `TryInsertAsync` 1.6, three singles | 338.4 |
| jetstream | 154.8 | `InboxProcessor.AttemptAsync` 7.5, `TryInsertAsync` 6.4, `BeginProcessingAsync` 5.3, about 1 B each for `ReadBatchAsync`, `EndInBackgroundAsync`, `DispatchAsync`, three singles | 178.8 |

The inbox and outbox-store boxes are at 1 to 16 ticks, near the detection limit, and below the minimum on their own.

## Allocations outside the library

These are listed for scale; the Stage 1 builder does not change them.

- Npgsql dominates every cell, about 820 to 2,574 B/message in client-library boxes in total, plus 82 to 140 B/message
  in Npgsql local-function boxes.
- NATS client: `NatsConnection.RequestAsync` about 900, `NatsJSMsg.SendAckAsync` 195, `ReplyTask.GetResultAsync` about
  310 B/message.
- RabbitMQ.Client `InboundFrame.ReadFromPipeAsync` about 100 to 120 B/message.
- Harness: `WriteInboxBusinessAsync` 89 to 163 and `Workload.ProcessAsync` 71 to 119 B/message.
- In both Kafka cells `--dispatch-trace-every` wraps the publisher in the harness's `TracedKafkaPublisher.PublishAsync`,
  a non-pooled `async ValueTask` costing about 350 to 380 B/message. It is harness instrumentation; the Dekaf
  library box is still visible underneath it.

## Caveats

- One run per broker; byte figures are sampling estimates (one tick is about 106 to 109 kB).
- Profiled throughput (218 to 279 msg/s handled) is set by the WSL2-to-Docker Desktop round trip and the single inbox
  consumer, far below the 3,000 events/s target. Pool-miss rates under that load may differ; the Stage 1 shipped-path
  pairs must confirm the saving at the target operating point.
- The rollback, replay and redelivery probes report `False` in every report. This was not investigated.
- Raw traces and reports stay outside the repository, in the Ubuntu checkout under `artifacts/step0.yekThG`
  (valid runs) and `artifacts/step0.nz9BiE` (calibration and the failed first attempt).
