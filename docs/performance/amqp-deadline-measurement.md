# Measuring the AMQP 1.0 deadline wait

N29 compares the pooled wait with the previous Task.WaitAsync and ContinueWith path. One operation represents one
pending send that settles before its deadline. The repeated control measures noise for that case. The direct await
omits the deadline and gives a lower bound. The publisher uses synchronous resumption when the send completes.

The [earlier smoke comparison](https://github.com/tamasprincz97-dot/Outbox/blob/109610d90095a30a3cac5ebe03eff7ad50d5297d/docs/performance/pr-40-independent-review-2026-12-12.md)
reported 201 B per send for the baseline and 97 B for the pooled wait.
The [short run](https://github.com/tamasprincz97-dot/Outbox/blob/109610d90095a30a3cac5ebe03eff7ad50d5297d/docs/performance/short-run-results-2026-12-11.md)
skipped N29. The allocation result alone cannot predict broker throughput or settlement latency.

On a [quiet Linux host](../../benchmarks/Outbox.Micro/dedicated-host.md), record the exact revision and verify server GC in the output.

~~~bash
OUTBOX_MICRO_ROUNDS=10 dotnet run -c Release --project Princz.Outbox.Benchmark -- \
  --filter '*.N29_*' --envVars DOTNET_gcServer:1 --launchCount 1 --warmupCount 8 \
  --iterationCount 16 --iterationTime 200 --noOverheadEvaluation --artifacts artifacts/deadlines
~~~

Exercise cancellation before and after settlement, late faults, rejection and link closure separately.
When a deadline wins, count the abandoned send once and observe its final outcome once. Verify the count returns
to zero. Compare equal-rate RabbitMQ runs using the same [end-to-end harness](../../benchmarks/Outbox.EndToEnd/README.md)
and identical batch, worker and durability settings. Check delivery counts, duplicates, CPU and allocation per message,
business commit and settlement p99, backlog and missed offers. Keep the BCL path if capacity falls, the benefit
fails to repeat or any correctness check fails.
