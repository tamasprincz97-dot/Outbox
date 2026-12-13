# Measuring the worker notifier

The channel baseline and the pooled event both coalesce signals. A pending signal survives a pre-canceled wait.
Once the previous wait completes, a new signal must wake the next wait even if the worker has yet to read the result.
The contract tests cover those boundaries. The event schedules completion on the thread pool, which may affect latency.

The [earlier smoke tests](https://github.com/tamasprincz97-dot/Outbox/blob/109610d90095a30a3cac5ebe03eff7ad50d5297d/docs/performance/pr-40-egm-review-and-resolution-2026-12-13.md)
reported 96 B per suspended channel wake and 0 B for the pooled event in N30. They establish an allocation lead.
The [short run](https://github.com/tamasprincz97-dot/Outbox/blob/109610d90095a30a3cac5ebe03eff7ad50d5297d/docs/performance/short-run-results-2026-12-11.md)
skipped the notifier comparisons. P09 alone cannot justify replacing other pools.

On a [quiet Linux host](../../benchmarks/Outbox.Micro/dedicated-host.md), record the exact revision and verify server GC in the output.

~~~bash
OUTBOX_MICRO_ROUNDS=10 dotnet run -c Release --project Princz.Outbox.Benchmark -- \
  --filter '*.P08_*' '*.N30_*' '*.N27_*' '*.P09_*' --envVars DOTNET_gcServer:1 \
  --launchCount 1 --warmupCount 8 --iterationCount 16 --iterationTime 200 \
  --noOverheadEvaluation --artifacts artifacts/wakes
~~~

Compare pending wakes and suspended wakes separately. N30 guarantees suspension, while P08 allows a signal before
the await. Check the repeated channel control in the same case. DotNext is an external reference.
Run N27 separately on the channel baseline and compare relay costs at matching thread counts.
The 16-thread case requires at least 17 cores. Treat oversubscribed cases as diagnostics.

Follow with equal-rate AMQP 1.0 runs using the same [end-to-end harness](../../benchmarks/Outbox.EndToEnd/README.md)
and identical batch, worker and durability settings. Check CPU per message, allocation, backlog, delivery counts,
business commit and settlement p99. Keep the channel if the benefit fails to repeat or capacity falls.
