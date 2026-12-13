# What the runtime study tells us about Outbox on .NET 10

Keep .NET 10 as the baseline. Compare the notifier and AMQP deadline changes one at a time.
The [experiment at 109610d][study] contains the original data, build switches, matrix, analysis scripts and review history.
Use that revision for replay. The .NET 10 harness measures new runs at different boundaries.

## What was measured

The December 9 archive compares shared and BCL async builders on **.NET 11 with runtime async disabled**.
The [corrected analysis][corrections] verified 371 publisher and end-to-end records and 45 seeded orders.
These allocation savings are for the publisher at batch size 100. They cannot establish a benefit for the new notifier
or deadline wait. The original session did not record the durable screen.

| Transport | Estimated allocation saved per message | Corrected decision for that comparison | Limiting evidence |
| --- | ---: | --- | --- |
| AMQP 1.0 | 262.3 B | Do not adopt | The end-to-end screen failed 3 of 7 times with the shared builder and 0 of 7 with BCL. |
| Dekaf | 201.4 B | Inconclusive | Only 3 usable end-to-end pairs, below the minimum of 6. |
| NATS | 114.5 B | Inconclusive | Too few nonzero paired Gen 0 collection differences. |

The [December 10 short run][short] on WSL2 reported a 10–14 µs/message increase in NATS publisher CPU
when the same .NET 10 binary ran on .NET 11. The server-GC pool microbenchmark looked promising,
but the application showed too little contention to justify replacing the other pools.
The short run skipped P08, N27, N29 and the end-to-end notifier comparison.
The [manifest and reports][reports] record a modified checkout and a failed analysis step.
The raw tarball is referenced by checksum only. The tier-on retry still needs the original archive for verification.
Keep these results separate from the December 9 replay.

## How to decide on the two runtime changes

| Change | Baseline and measurements | Remaining checks |
| --- | --- | --- |
| Worker wake event | Compare the bounded channel with the wake event in P08 and N30. Run N27 on each revision to measure producer signals during a relayed drain. | Check pending and suspended wakes, cancellation, wake latency, allocations per wake and CPU under contention. |
| AMQP 1.0 deadline wait | Compare N29 with Task.WaitAsync plus late-send accounting. The direct await omits deadlines and only gives a lower bound. | Exercise acceptance, rejection, cancellation, link closure and late settlement with RabbitMQ. Check abandoned counts return to zero. |

Use the [measurement plan][plan] and [review][review] to interpret earlier smoke measurements.
For each candidate, run paired trials on quiet Linux with server GC. Keep the harness revision, broker,
commit settings, payload, offered rate, workers, concurrent batches and batch sizes identical.
Record the application revision and the full command for every run. Compare CPU and allocation per message,
business commit and settlement p99, backlog, missed offers, duplicates and delivery counts.
Require repeatable improvement without a capacity or correctness regression.

Compare only reports with the same measurement scope. The [end-to-end harness](../../benchmarks/Outbox.EndToEnd/README.md)
separates verification from load and drain. A run with asynchronous commit cannot substantiate durability.
Preserve incomplete reports so a partial drain can be distinguished from an unavailable broker.
The [publisher harness](../../benchmarks/Outbox.Comparisons/README.md) records CPU within dispatch and broader
sample counters to help identify compilation and GC activity.

## Replay the original archive

In a checkout of [109610d][study], run the following from the repository root.

~~~sh
python3 -B benchmarks/net11-runtime-async/verify_arms.py docs/performance/data/net11-runtime-async-2026-12-09
python3 -B benchmarks/net11-runtime-async/analyze.py docs/performance/data/net11-runtime-async-2026-12-09 --rule exact --clean s2c --no-write
~~~

[study]: https://github.com/tamasprincz97-dot/Outbox/tree/109610d90095a30a3cac5ebe03eff7ad50d5297d
[corrections]: https://github.com/tamasprincz97-dot/Outbox/blob/109610d90095a30a3cac5ebe03eff7ad50d5297d/docs/performance/pr-40-egm-review-and-resolution-2026-12-13.md
[short]: https://github.com/tamasprincz97-dot/Outbox/blob/109610d90095a30a3cac5ebe03eff7ad50d5297d/docs/performance/short-run-results-2026-12-11.md
[reports]: https://github.com/tamasprincz97-dot/Outbox/tree/109610d90095a30a3cac5ebe03eff7ad50d5297d/docs/performance/data/short-run-2026-12-10
[plan]: https://github.com/tamasprincz97-dot/Outbox/blob/109610d90095a30a3cac5ebe03eff7ad50d5297d/docs/performance/key-benchmarks-2026-12-10.md
[review]: https://github.com/tamasprincz97-dot/Outbox/blob/109610d90095a30a3cac5ebe03eff7ad50d5297d/docs/performance/pr-40-independent-review-2026-12-12.md
