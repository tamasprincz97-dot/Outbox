# ProtoPromise vendoring plan follow-up

This record covers the follow-up to plan revision `1e8c53a`. The current [plan](protopromise-vendoring-plan-2026-12-06.md)
sets the acceptance rules. The [benchmark guide](protopromise-benchmarks-guide.md#step-0-profile-the-shipped-publishers-on-wsl2)
records how to run and report the measurements.

| Area | Change and reason |
| --- | --- |
| Step 0 decision | Record a minimum useful allocation saving in state-machine box bytes per completed message. P01's pending control checks that the profiler identifies the generated box type and its stack. Establish sensitivity at the chosen scale and separate a measured allocation target, a rate below the decision threshold, and an inconclusive trace. E15 used sampled allocation events. A zero-hit trace alone can miss a small or intermittent allocation rate. [E15 sampling](experiments-2026-11-11-e15.md#what-is-left-and-why) |
| Workload coverage | Profile RabbitMQ 0.9.1, RabbitMQ AMQP 1.0, Confluent Kafka, Dekaf, and NATS JetStream. State the defaults and workload in each result. A stop decision applies to the measured configurations. Methods outside that coverage need their own evidence before entering the allowlist. [End-to-end broker options](../../benchmarks/Outbox.EndToEnd/README.md#run-a-single-arm) |
| Context tests | Normal flow preserves the initiating activity and logger scope across suspension, including under `ConfigureAwait(false)`. A separate case suppresses flow around invocation, then checks a clean continuation for the absence of the initiating values. Run both cases for `ValueTask` and `ValueTask<T>`. [Correctness gate](protopromise-vendoring-plan-2026-12-06.md#5-stage-1-gates-fixed-before-measuring) |
| Stage 1 verdict | Take throughput and commit-to-first-handler p99 from paired `Outbox.EndToEnd` runs. Take managed bytes per message from paired shipped publisher rows using `AllocatedBytesPerOperation / BatchSize`. Each comparison has its own A/A and matched baseline/candidate builds. [End-to-end report](../../benchmarks/Outbox.EndToEnd/BenchmarkReport.cs#L163) · [Publisher allocation boundary](../../benchmarks/Outbox.Comparisons/PublisherComparison.cs#L245) |
| Stage 2 comparator | P03's `PromiseFlowingContext` converts the outer promise with `AsValueTask()`. `PromiseInnerLayer` covers the direct inner await. Use the actual public bridge for the shipped-path comparison that decides Stage 2. [P03 arms](../../Princz.Outbox.Benchmark/Benchmarks/Micro/ProtoPromiseBenchmarks.cs#L280) |
| Run order | Step 0 is the first WSL2 measurement after Ubuntu, SDK, and checkout setup. The P06 hardware-counter smoke check belongs to the later, optional instruction report. [Order of work](protopromise-vendoring-plan-2026-12-06.md#7-order-of-work) |

The guide's 10 B/message and 200,000-message calculation illustrates sample sizing. The owner chooses and records the
minimum useful saving and validates sensitivity before drawing a conclusion. The Step 0 result is pending the owner's
WSL2 run.
