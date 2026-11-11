# E10: pooled vs lane dispatch connections, end to end

Question: should the default `OutboxDispatchConnections` change from `Pooled` to `Lanes`?

- `Pooled` (`NpgsqlPooledOutboxStore`) rents a pooled connection per batch.
- `Lanes` (`NpgsqlLaneOutboxStore`) holds `ConcurrentBatches + 1` open connections with statements prepared once.

Microbenchmarks claimed Lanes reads 24-30% faster (withdrawn: the arms ran unequal invocation counts). This experiment checks end to end, through the real
`OutboxBackgroundService` and `RabbitMqOutboxPublisher` with confirms, and under connection faults.

## Decision rule (fixed before the data)

Switch the default to Lanes only if both of these hold:

1. Warm drain msg/s is not worse (the ranges overlap or Lanes is higher), and read-batch p50 is lower with min-max ranges that do not overlap.
2. After each fault, the Lanes arm loses no messages, charges no more retries than Pooled (sum of `retry_count`), and recovers within 2x Pooled's recovery time.

Otherwise keep Pooled and document Lanes as opt-in. `results.md` applies the rule mechanically. Each clause gets PASS, FAIL or insufficient.

## Run

```
dotnet run -c Release --project benchmarks/Experiments/e10-pooled-vs-lanes
  [-- --reps 5 --arms pooled:1,lanes:1,pooled:4,lanes:4 --messages 20000 --payload 512 --trickle-rate 100
      --trickle-seconds 20 --idle-seconds 45 --burst 1000 --no-restart --pg-container outbox-comparisons-pg --output <dir>]
dotnet run -c Release --project benchmarks/Experiments/e10-pooled-vs-lanes -- --smoke   # reps 1, 2000 msgs, 5 s trickle, 5 s idle, burst 200
```

Requirements:

- Docker.
- The disposable PostgreSQL behind `OUTBOX_COMPARISON_CONNECTION`. The harness uses the database `outbox_e10_lanes` there, creates and migrates it if missing, and TRUNCATEs its outbox tables.
- Phase P5 runs `docker restart` on `--pg-container`. Pass `--no-restart` if other work shares that server.

RabbitMQ is a private Testcontainers `rabbitmq:4-alpine`.

## Phases (every child process, in order)

| phase | what | key metrics |
|---|---|---|
| P1 warm drain | 20,000 x 512 B seeded, host started, first 2,000 receipts discarded (smoke: messages/10) | msg/s, read p50/p99/max, save p50/p99, CPU ms/msg |
| P2 trickle | open loop at 100 msg/s for 20 s, latency from the intended send time | e2e p50/p99/max, commit-to-receive, read p50/p99 |
| P3 idle + burst | 45 s with no messages (longer than Keepalive 30 s), then 1,000 in one commit | first read after idle, commit to all received |
| P4 backend kill | `pg_terminate_backend` of every dispatch session (unique Application Name per child), then a burst | killed, store exceptions, warnings, recovery, duplicates, retry_sum, pending |
| P5 server restart | `docker restart`, wait for a fresh connection, then a burst (the producer retries, bounded and logged) | as P4 |

Each phase ends when all of its messages have arrived, or after 60 s. The harness then waits for pending = 0.

Only ids the child itself produced count as received: `lost` = sent ids never received, `foreign` = ids of the phase's type it
never sent (2a fails on either). A burst complete only after the 60 s window keeps its real `recovery_s` (`recovery_censored = 1`);
one that never completes counts as +inf. An advisory lock on the database (re-taken before every child) and a check for other
`e10-dispatch-*` sessions keep a second run off the same server. The orchestrator exits 1 if any child failed.

## Output

`environment.json`, `runs.csv` (one row per child and phase), `timeseries.csv` (dispatch sessions in pg_stat_activity, 1 Hz),
`statements.csv`, `relations.csv`, `results.md`, and `raw/<run>.json`.
