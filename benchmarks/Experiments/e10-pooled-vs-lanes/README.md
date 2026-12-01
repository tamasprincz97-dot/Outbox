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
dotnet run -c Release --project benchmarks/Experiments/e10-pooled-vs-lanes -- --self-test   # checks the sweep's "helps from" rule (pass, fail, insufficient)
```

Requirements:

- Docker.
- The disposable PostgreSQL behind `OUTBOX_COMPARISON_CONNECTION`. The harness uses the database `outbox_e10_lanes` there, creates and migrates it if missing, and TRUNCATEs its outbox tables.
- Phase P5 runs `docker restart` on `--pg-container`. Pass `--no-restart` if other work shares that server.

RabbitMQ is a private Testcontainers `rabbitmq:4-alpine`.

## Database latency (`--db-delay-ms`, `--delays`)

Question: from which database round trip on does Lanes help? On localhost it does not (2026-11-09). Lanes saves work per
batch (no pool rent and reset, statements prepared once), and that saving is worth more the longer a round trip takes.

- Both options need an explicit `--pg-container` naming a PostgreSQL container of its own; the harness refuses to start
  without one, and refuses the shared `outbox-comparisons-pg`.
- `--db-delay-ms <d>` (default 0) adds `d` ms one way. It runs `tc qdisc replace dev eth0 root netem delay <2d>ms` from a
  throwaway sidecar (`outbox-e10-netem`, alpine with `iproute2-tc`, built from `netem.Dockerfile` piped on stdin with an
  empty build context when the image is missing) that shares
  the network namespace of `--pg-container` and has `NET_ADMIN`. netem delays only what leaves the server's interface, so
  the replies carry `2d` and every request-reply round trip grows by `2d`, as with `benchmarks/Outbox.Gates/delay_proxy.py`.
  The delay is applied before every child and again after the P5 restart (a restart gives the container a fresh network
  namespace without the qdisc), and removed at the end. It delays every client of that server: dispatch, producers and the
  observer. RabbitMQ stays on localhost.
- The delay is verified before each delay's run: SELECT 1 p50 (200 prepared round trips) before and after setting it. The
  run aborts when, with `d > 0`, the increase is outside `2d / 1.5` to `1.5 x 2d` ms, or, with `d = 0`, above 0.5 ms (a qdisc
  left behind). A failing `tc qdisc del` other than "no qdisc set" prints a WARNING.
- Every run measures what it got: `select1_p50_ms` in P1 (and in P5 after the restart) is the p50 of 200 prepared `SELECT 1`
  on one unpooled connection; `environment.json` has `select1RoundTripP50Ms` and `dbDelay`.
- `--delays 0,0.5,1,2,5` is a sweep: the delays in the outer loop, arms shuffled per repetition inside as before. Each
  delay writes the usual files to `<output>/delay-<d>ms/` (with its own verdict), and `<output>/summary.md` gets one row per
  delay and ConcurrentBatches: SELECT 1 p50, P1 msg/s and read p50 per arm (median [min-max]), the lanes/pooled ratio of
  msg/s and of read p50 per repetition (`-` where either run is missing, timed out or has no finite value), clauses 1a and
  1b, and one line per ConcurrentBatches value, so a user can pick by their own latency and batch count:
  - "Lanes helps from <d> ms one way on": 1a and 1b pass at that delay and at every larger one in the sweep;
  - "undecided: insufficient data at <d>": walking down from the largest delay, a row with a missing, timed-out or
    overlapping result came before the first failure, so the start could lie at it;
  - "no delay in the sweep met the rule".

  The fault clauses are in each delay's `results.md`, not in that line.

### The owner's sweep

A PostgreSQL container of its own (the delay reaches every client of the server), with `benchmarks/postgresql.conf` and the
init script mounted as `benchmarks/compose.yml` does, so the 0 ms row is comparable with the other harnesses. Run from the
repository root in a POSIX shell. In Git Bash on Windows, prefix the `docker run` with `MSYS_NO_PATHCONV=1` and use
`$(pwd -W)` for `$PWD`; in PowerShell, use `${PWD}` and backticks for the line continuations, and set `$env:OUTBOX_COMPARISON_CONNECTION = "..."` on its own line before `dotnet run` (the inline `NAME=value command` form is POSIX only):

```
docker run -d --name outbox-e10-pg -p 127.0.0.1:55442:5432 -e POSTGRES_PASSWORD=outbox_compare -e POSTGRES_DB=outbox_compare \
  -v "$PWD/benchmarks/postgresql.conf:/etc/postgresql/postgresql.conf:ro" \
  -v "$PWD/benchmarks/postgres-init.sql:/docker-entrypoint-initdb.d/10-extensions.sql:ro" \
  --memory 2560m --memory-swap 2560m \
  postgres:17.11-alpine -c config_file=/etc/postgresql/postgresql.conf -c checkpoint_timeout=30min
OUTBOX_COMPARISON_CONNECTION="Host=127.0.0.1;Port=55442;Database=outbox_compare;Username=postgres;Password=outbox_compare" \
  dotnet run -c Release --project benchmarks/Experiments/e10-pooled-vs-lanes -- --reps 5 --delays 0,0.5,1,2,5 --pg-container outbox-e10-pg
docker rm -f outbox-e10-pg
```

5 ms one way (10 ms round trip) stands for a cross-region database. Wall time: the 2026-11-09 run took about 27 min at
5 repetitions of the four arms (about 80 s per child, mostly the fixed trickle, idle and fault phases). A slower round trip
lengthens the drain and every burst: in the smoke runs below a child took about 22 s at 0 and 1 ms and about 30 s at 5 ms.
Estimate about 27 min per delay up to 2 ms and 30 to 35 min at 5 ms, so about 2.5 h for the sweep. Not measured at full size.

Smoke on Docker Desktop (WSL2), 2026-11-22, `--smoke --arms pooled:1,lanes:1` against the container above: delay check
+2.09 ms for the expected +2 ms (`--delays 0,1`, 1 min 34 s for both delays) and +10.2 ms for the expected +10 ms
(`--db-delay-ms 5`, 1 min 4 s); SELECT 1 p50 held after the P5 restart (2.4 ms and 10.5 ms); `tc qdisc show` was back to
`noqueue` at the end. Those runs are probe checks, not measurements. netem adds no jitter of its own; the VM's virtual
network does. netem's own limits: constant delay, no loss, no bandwidth cap.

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
`statements.csv`, `relations.csv`, `results.md`, and `raw/<run>.json`. A sweep writes these per delay under `delay-<d>ms/` and
adds `summary.md`.
