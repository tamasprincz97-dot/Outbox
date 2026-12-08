# Stage 1 gates (2026-12-08)

Pre-registered values for the Stage 1 runs of
[protopromise-stage1-plan-2026-12-07.md](protopromise-stage1-plan-2026-12-07.md#3-gates). Written before any measured
run. These values are fixed once the first run starts: change them before it, never after.

## Builds

| Build | Branch | SHA | Worktree |
| --- | --- | --- | --- |
| Candidate | `perf/protopromise-stage1` | `b0388371fd02f1b4491582d8d2a7cf8d74d55158` | `Outbox-wt/protopromise-stage1` |
| Baseline | `perf/protopromise-stage1-baseline` | `94a05c878242816cb439c6a5d8537601d509708f` | `Outbox-wt/protopromise-stage1-baseline` |

The baseline is one commit on the candidate. It sets the `[AsyncMethodBuilder]` attribute of the three publishers
(`RabbitMqAmqp10OutboxPublisher`, `KafkaDekafOutboxPublisher`, `NatsOutboxPublisher`) back to
`PoolingAsyncValueTaskMethodBuilder<>`. Nothing else differs. Both worktrees sit side by side under `Outbox-wt`, outside
the repository folder.

Every run sets `OUTBOX_BENCHMARK_SOURCE_COMMIT` to the SHA of its build. For totals runs, record the SHA next to each
output directory too, because `Outbox.Comparisons` does not read the variable.

## Values

| Gate | Value |
| --- | --- |
| Rule 1 threshold | 50 B/message median saving in the totals' deciding cell (`PayloadBytes` 8192, `BatchSize` 100), above the noise, all five savings positive |
| p99 budget (`--p99-budget-ms`) | 100 ms |
| Starting rate | 3,000 messages/s |
| Rate step | 500 messages/s down |
| Rate floor | 1,500 messages/s |
| Attempts per step | 3 |
| Rule 2 | `rented` ≥ `report.admittedMessages`, `missed` ≤ 1% of `rented`, `dropped` 0, in every candidate time run |
| Screen regression | at least 2 of 5 candidate runs fail `sustainableScreen` where their paired baselines pass |
| NATS batch publishing in scope | **no** |

NATS batch publishing is out of scope: no `--batch-publish 1` comparison runs. If NATS is adopted, its batch path ships
on the new builder without a measurement. Record this in the NATS verdict.

All other rules are the plan's section 3, unchanged.
