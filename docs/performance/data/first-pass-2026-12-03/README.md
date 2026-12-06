# First-pass benchmark data

These are local Windows measurements against disposable Docker services. Use the [summary](../../first-pass-summary-2026-12-03.md) for workload boundaries and the [benchmark plan](../../benchmark-plan-message-sizes-2026-12-03.md) for reproduction and follow-up.

| File | Contents |
| --- | --- |
| [Standalone runs](standalone-runs.json) | Samples and settings for the producer, publisher and database-to-RabbitMQ anchors and the four fresh-process RabbitMQ Promise comparisons. Includes the PostgreSQL TOAST footprint observations. |
| [End-to-end reports](end-to-end-reports.json) | The two 1,000-message runs and four endpoint correctness checks. Reports retain aggregate timings. |
| [Codec ladder](codec-ladder.json) | Reflection and generated JSON at seven exact byte sizes, with one fresh-process sample per cell. |
| [Lock handoffs](lock-p06.csv) | Interleaved P06 timings and allocations with zero and 15 waiters. |
| [Send lock](lock-n26.csv) | Interleaved N26 timings and allocations with sync, yielding and try-acquire cases. |
