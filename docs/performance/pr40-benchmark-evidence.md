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

### Correction to the short run's adoption count (2026-12-16)

The short-run report says the shared builder meets the "adopt" rule in 7 of 8 transport-session cells. Do not use that
count. Its analyzer did not require end-to-end data, and four of the counted cells have none. The archived runs (not in
the repository, see above) give these verdicts under the later analyzers (`--rule exact --clean s2c`):

| Session | Transport | Allocation saved per message | Analyzer at 6b230c4 | Analyzer at 109610d |
| --- | --- | ---: | --- | --- |
| Workstation GC | AMQP 1.0 | 271.4 B | Adopt | Inconclusive: too few nonzero Gen 0 differences |
| Server GC | AMQP 1.0 | 272.5 B | Adopt | Adopt |
| Server GC | NATS | 115.4 B | Adopt | Adopt |
| Server GC | Dekaf | 200.6 B | Do not adopt: Gen 0 count and GC pause | Do not adopt: Gen 0 count and GC pause |
| Roll-forward | Dekaf, NATS | 192.7 B, 97.0 B | Inconclusive: publisher runs only | Inconclusive: publisher runs only |
| Tier-on | Dekaf, NATS | 195.6 B, 101.1 B | Inconclusive: publisher runs only | Inconclusive: publisher runs only |

The current result is 2 adopt, 5 inconclusive and 1 do not adopt, at 109610d, the revision this page replays. The
earlier revision 6b230c4 (before the squash of PR #40) gave 3, 4 and 1, because it let a cell adopt although its Gen 0
guard was inconclusive. Every cell saves allocation in 7 of 7 pairs at batch size 100.

**AMQP 1.0.** The December 9 screen failures did not repeat. On December 10, at 3,000 messages/s, the shared builder failed
the end-to-end screen in 0 of 7 rounds in both sessions, as did the BCL builder. The first table still records
"Do not adopt" for December 9, because screen failures count even in disturbed runs. Neither session recorded the durable
screen, so a quiet-host rerun with that screen has to settle it. The publisher keeps the shared builder meanwhile.

**Dekaf.** The GC pause check has no minimum effect. It also failed in the null session, which compares identical builds.

## .NET 11 and runtime async

The packages stay on `net10.0`, the three publishers keep the shared builder, and the library is not compiled with
runtime async. The experiment is not on main: it is on the branch `perf/net11-runtime-async` ([109610d][study]).

| Question | Measured on WSL2 | Consequence |
| --- | --- | --- |
| Does runtime async replace the shared builder? | No. With runtime async on the publishers, AMQP 1.0, Dekaf and NATS allocate 535, 517 and 410 B more per message at batch size 100, in 7 of 7 pairs (December 9). | Keep the shared builder. |
| What does the .NET 11 runtime cost? | Under workstation GC the same .NET 10 build uses 11-17% more publisher CPU per message on NATS. Under server GC the .NET 11 build used about 20% more than the .NET 10 build (6 of 7 pairs). A 10 s warm-up does not remove it (December 10). The cause is not known. | Expect it when an application runs on .NET 11. |
| Does a `net11.0` target help? | Building for `net11.0` changed nothing measurable beyond the runtime's own effect (December 10). | Do not add the target. |

A later build with `runtime-async=on` must opt out every method that has `[AsyncMethodBuilder]`, with
`[RuntimeAsyncMethodGeneration(false)]`. Otherwise the compiler ignores the builder and the pools stop working.
A `net10.0` package keeps its pools on a newer runtime.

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
