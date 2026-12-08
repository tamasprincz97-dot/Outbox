# Outbox E2E workstation results, December 4, 2026

Start with [the 8,000-message overnight summary](overnight-full-8000/summary.csv). The interrupted Full profile completed **118 of 405 cases** on the Windows workstation, with PostgreSQL and the brokers in Docker containers. Those 118 passes cover rounds 1–3 of the 30-case broker screen and 28 cases from round 4. A resumed run later completed the remaining broker screen, tuned broker, inbox storage, and outbox layout and writer cases; those reports are not in this folder, and their aggregates and conclusions are in [the results of 2026-12-04](../../e2e-matrix-results-2026-12-04.md). The overnight smoke profile completed all six correctness cases.

| Dataset | Passed / planned | Workload |
| --- | ---: | --- |
| [Overnight Full](overnight-full-8000/summary.csv) | 118 / 405 | 8,000 measured messages, 500 warmup, burst |
| [Overnight Smoke](overnight-smoke/summary.csv) | 6 / 6 | Correctness and recovery probes |
| [Desktop Smoke](desktop-smoke/summary.csv) | 6 / 6 | Independent smoke run |
| [Short Full](short-full/summary.csv) | 81 / 81 | 256 measured messages, 32 warmup, burst |
| [Short RabbitMQ](short-rabbit/summary.csv) | 24 / 24 | 1,200 measured messages, burst and paced |
| [Short Kafka](short-kafka/summary.csv) | 15 / 15 | 500 measured messages, burst and paced |
| [Short Smoke](short-smoke/summary.csv) | 6 / 6 | Correctness and recovery probes |

## Analyze the results

- Filter the CSV to rows with `status=passed`. Compare matched arms using `firstHandlerPerSecond` and `firstHandlerP99Ms`. The latter measures producer-observed commit completion to first business handler entry. The rate covers the commit-to-entry cohort in burst runs and the scheduled offer window in paced runs.
- Join each CSV to its `cases.json` and `reports.jsonl` using `raw`. The cases preserve exact options, round, offered rate, and timings. Each JSON Lines record holds that case's complete aggregate harness report, including phase latencies, actual inbox group sizes, admission counts, backlog, and settlement. Per-message traces remain on the workstation.
- Use [index.json](index.json) for source and binary hashes, environment and container images, and the original run IDs. The short verification runs and overnight run record different binary hashes and cohort sizes. Analyze them as separate cohorts.
- Treat the overnight passes as a partial Windows screen. Use rounds 1–3 for complete 30-case broker comparisons, and use round 4 for matched arms that both completed. Review the [runner's measurement and settlement boundaries](../../../../benchmarks/Outbox.EndToEnd/README.md#interpret-the-results) before comparing broker rates.
