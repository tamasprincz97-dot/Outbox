# Outbox.SampleApps

Measures the four sample apps as deployed (`samples/`), each operation on its own and the whole flow, with the library's
own stage histograms next to them. It is a load generator: it talks to the apps over HTTP and reads their databases, and
references no library project.

```bash
benchmarks/Outbox.SampleApps/run.sh                       # 3 rounds, 20 s phases; about 15 minutes
benchmarks/Outbox.SampleApps/run.sh --rounds 5 --duration 30 --rates 20,50,100,200
NO_BUILD=true benchmarks/Outbox.SampleApps/run.sh --rounds 1 --duration 3 --rates 10   # a shakedown in about a minute
```

`run.sh` deletes and recreates the `outbox-sample-*` PostgreSQL and RabbitMQ containers (`samples/compose.yml`), starts
the apps from their Release builds with logging at `Warning`, runs the phases below, stops the apps with SIGTERM so
each writes its histograms, and writes `results/<stamp>/results.md`. The services are deleted at the end.

## Phases

Each round runs, in this order, and waits until every event of a phase has reached every consumer before the next one:

| Phase | What it sends | Loop |
|---|---|---|
| `place-open-<rate>` | `POST /orders` (EF interceptor, bound overload) | open, one phase per `--rates` entry |
| `place-closed-<n>` | `POST /orders` | closed, `--closed` workers |
| `bulk-<size>` | `POST /orders/bulk` with `--bulk-size` orders (ambient overload, one transaction) | open, `--bulk-rate` |
| `cancel` | `POST /orders/{id}/cancel` (explicit EF unit of work) on orders shipped earlier in the round | open, `--cancel-rate` |
| `capture` | `POST /payments/{id}/capture` (billing: Npgsql unit of work, Split layout, MassTransit publisher) | open, `--capture-rate` |
| `lifecycle` | place, wait until billing holds the payment, capture, wait until shipping marks it paid | open, `--lifecycle-rate` |

Before the rounds: a floor of 1,000 single-row autocommits and 1,000 persistent publishes with confirms (what the
hardware gives without the samples), and an unreported warmup of every operation.

## What it reports

- **Operations:** client latency per request; for open loop also from the moment the request was due.
- **Delivery stages per event,** from the databases and one clock: the event id's UUIDv7 time (enqueued), the orders
  outbox row's `processed_on_utc` (published), and each consumer's inbox marker time (received). The billing service's
  `PaymentCaptured` rows are deleted on completion (`DeleteMessage`), so that event has no `published` time; the capture
  response returns its id, which is the consumers' inbox key.
- **The whole flow per order** (`lifecycle`), with the two waits observed by a 5 ms database poll.
- **Inside the library:** `outbox.read_duration`, `publish_duration`, `save_duration`, `transaction_duration` (per batch),
  `message_age_at_publish`, `inbox.handler_duration` and `inbox.message_age_at_handler`, per app and phase. The apps
  record them when `SAMPLE_TELEMETRY_RAW` names a file (`samples/Shared/SampleTelemetry.cs`); otherwise they record
  nothing extra.
- **CPU:** cores used by each app and by the whole host, per phase.

Each percentile is computed per round; the table shows the median of the rounds and the range over rounds.

## Limits

- Everything runs on one machine: the apps, PostgreSQL, RabbitMQ and the generator compete for CPU. On a small VM the
  numbers say where time goes, not what a deployment would reach. Decide nothing from one host's run
  ([benchmark-rules.md](../../docs/performance/benchmark-rules.md); then the earlier benchmark rules file, deleted in `c685dd8`).
- The samples run with their own settings (`samples/compose.yml`: stock PostgreSQL 17 with `fsync` and
  `synchronous_commit` on; the worker's and billing's `OutboxOptions` as in their `Program.cs`).
- `run.sh` sets none of the apps' switches ([samples/README.md](../../samples/README.md), "Switches"); an arm sets them
  as environment variables before `run.sh`, which the apps inherit (for example `Billing__CommitWithInsert=true`).
  `Billing:CommitWithInsert` `true` works with `Billing:WriterMode` `Array` or `Batch` only: binary COPY cannot carry the
  COMMIT, so `Copy` with `true` stops Billing.Service at startup with an `InvalidOperationException`.
- `enqueued` has 1 ms resolution, and is when the event object was made, before the producer's commit. The commit
  itself is inside the client's request latency.
- There is no A/B control in this harness: it measures the samples, not a change. A change to the library is compared
  by running this twice, interleaved, on a quiet host, or in `Outbox.Comparisons`.
