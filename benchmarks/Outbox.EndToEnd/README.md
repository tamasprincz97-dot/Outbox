# Outbox to inbox benchmark

The producer writes a business row and an outbox event in one PostgreSQL transaction. The receiver deduplicates the delivery, enters the business handler, and commits its business row before settling the delivery. Each run reconciles the producer row, processed outbox row, inbox marker, and business effect by ID.

## Run locally

Use PowerShell 7.2 or newer and disposable benchmark services. The matrix runner starts the required Compose services on the repository's fixed loopback ports, builds once, records the source commit and worktree state, and writes the plan, per-arm raw JSON and logs, and a summary CSV. A failed arm makes the runner exit with a failure status.

```powershell
./benchmarks/Outbox.EndToEnd/run-matrix.ps1 -Profile Smoke
./benchmarks/Outbox.EndToEnd/run-matrix.ps1 -Profile Full -PlanOnly
./benchmarks/Outbox.EndToEnd/run-matrix.ps1 -Profile Rabbit -OfferedRate 1500,3000
./benchmarks/Outbox.EndToEnd/run-matrix.ps1 -Profile Kafka -OfferedRate 250,500
./benchmarks/Outbox.EndToEnd/run-matrix.ps1 -Profile Full -Stage Storage -Rounds 5
```

| Profile | What it exercises |
| --- | --- |
| `Smoke` | Five broker routes and four inbox modes, plus paced load, producer rollback, committed-message replay, and durable reconciliation. |
| `Rabbit` | Four controlled combinations of dispatcher batches (1 and 4) and inbox cap (1 and 16), then publisher one-channel, separate-connection, and quorum variants. |
| `Kafka` | Offset cadence with one worker and inbox cap 1, plus ordered partition-scaling variants. |
| `Full` | Four body sizes and worker anchors across brokers, an inbox provider grid, and the PostgreSQL layout and writer grid. `-Stage` limits the work. `-IncludeTuned` adds batch inbox candidates to the broker screen. |

Use a quiet dedicated Linux host and at least five interleaved pairs for timing decisions. Windows results provide a screen. Run without suites, other benchmarks, or overlapping workloads using the same Docker services. Use `-PlanOnly` to inspect arm settings and run order without starting a service. `-NoBuild` reuses a Release binary and records its hash. Timing and provenance files live under `bin/matrix` unless `-OutputRoot` is specified.

## Run a single arm

```powershell
docker compose -f benchmarks/compose.yml up -d --wait pg rabbit kafka nats
dotnet run -c Release --project benchmarks/Outbox.EndToEnd -- --broker rabbitmq --bytes 8192 --messages 20000 --warmup 500 --consumers 8 --inbox-batch 16 --concurrent-batches 4 --producer-batch 10 --offered-rate 3000 --output result.json
```

| Options | Comparison |
| --- | --- |
| `--broker rabbitmq\|rabbitmq-amqp10\|kafka\|kafka-dekaf\|jetstream` | RabbitMQ 0.9.1 and AMQP 1.0 share the RabbitMQ receiver. Confluent and Dekaf pair with the same Confluent Kafka receiver. JetStream uses a file stream, a durable pull consumer, and an explicit acknowledgement reply after inbox commit. |
| `--rabbit-queue classic\|quorum`, `--channels N`, `--separate-connection 0\|1`, `--prefetch N` | Queue and flow-control settings. Channel count and shared publisher connection apply to the 0.9.1 sender. One-node classic and quorum are screening configurations. |
| `--kafka-partitions N`, `--kafka-replicas N`, `--kafka-ordered 0\|1`, `--kafka-linger-ms N`, `--kafka-flush 0\|1` | Kafka producer and consumer settings. Ordered mode processes one partition's deliveries serially across inbox transactions. The harness directly assigns the isolated topic's partitions. |
| `--kafka-commit-every N`, `--kafka-commit-ms N` | With a positive count, persist a completed offset frontier by count or elapsed time. The default count of zero commits each successful polled group. |
| `--jetstream-replicas N` | Number of file-stream replicas. Use a cluster with enough JetStream servers for values above one. |
| `--inbox npgsql\|ef\|ef-pooled\|ef-raw` | Direct Npgsql raw SQL, a factory EF scope, a pooled EF scope, or a factory EF scope with the same raw business SQL as direct Npgsql. EF uses a separate scope per delivery group. |
| `--inbox-lock-timeout-ms N`, `--inbox-batch N`, `--consumers N` | Inbox claim timeout, transaction cap, and worker count. Kafka worker count also bounds poll-group width. |
| `--outbox-layout single\|split`, `--outbox-writer array\|batch\|copy` | Producer and dispatcher PostgreSQL controls. Every writer runs the same business insert in its unit of work. |
| `--codec json\|messagepack`, `--bytes N` | Exact encoded event length with fixed-seed payload text, measured before transport headers. Supported range is 512 B through 16 KiB. |
| `--offered-rate N`, `--producer-queue N`, `--producer-batch N`, `--producers N` | Positive offered rate schedules producer transactions independently of commit completion. The queue is bounded in transactions and drops a complete offered group when full. Rate zero is a closed-loop burst. |
| `--publish-parallelism N`, `--concurrent-batches N`, `--batch-size N`, `--batch-publish 0\|1`, `--claim-with-save 0\|1` | Dispatcher settings. |
| `--p99-budget-ms N`, `--drain-timeout-seconds N`, `--run-timeout-seconds N` | Optional paced screen budget and bounded run and settlement drain. |
| `--probe-producer-rollback 1`, `--probe-inbox-replay 1`, `--probe-broker-redelivery 1` | Deferred PostgreSQL commit failure rolls back both producer writes. Direct inbox probes cover a committed duplicate and a repeated fresh ID in one batch. The transport probe re-delivers completed work before its first settlement. Use probe runs for correctness. |

The runner requires PostgreSQL `fsync=on` and `synchronous_commit=on`. A direct single-arm run accepts `OUTBOX_COMPARISON_CONNECTION`, `OUTBOX_COMPARISON_AMQP`, `OUTBOX_COMPARISON_KAFKA`, and `OUTBOX_COMPARISON_NATS` for disposable infrastructure. It creates a unique database and queue, topic, or stream and removes those resources after the run. The matrix instead pins credentials and endpoints to its local Compose services.

## Interpret the results

- `producerCommitToFirstHandlerMs` starts when the producer observes commit completion and ends when the corresponding business handler first enters after the inbox claim. Negative deltas can occur if the handler observes the database commit before the producer receives its reply. The report counts them and retains them in the distribution.
- `handlerEntryToBusinessCommitMs` includes the handler, the inbox transaction commit, and any remaining members of the group. `insertToBusinessCommitMs` and the earlier producer, business, and settlement rates remain available for comparing historical results.
- For paced runs, `firstBusinessHandlerMessagesPerSecond` counts first entries inside the scheduled offer window divided by its duration. Closed-loop runs report the cohort rate from first producer commit to last handler entry. The raw JSON includes scheduled starts, observed commit, broker receive and decode, handler entry, business commit, and settlement per admitted message.
- `sustainableScreen` is evaluated when a positive paced p99 budget is supplied. It requires no queue drops, at least 98% of scheduled offers and admitted commits inside the offer window, at least 98% as many first entries as commits within that window, backlog growth at most 1% of the offered rate in both halves, and p99 inside budget in both commit cohorts. Backlog counts distinct outstanding committed IDs at each cutoff. The screen verdict appears separately from execution status in the CSV.
- Failed or timed-out arms retain a nonzero exit status. With `--output`, a separate `.incomplete.json` contains observed entry latency and pending producer, handler, business commit, and settlement counts when the workload had started.
- Controlled redelivery exercises broker-specific nack or offset rewind after a durable inbox commit. Restart, coordinator rebalance, and hardware or network failure need tests in the intended deployment topology. Single-node broker confirmations and settlements have different persistence boundaries, so compare recovery before choosing a broker.

The historical fixed-order `sweep.sh` remains available for burst checks and PostgreSQL WAL counters. The matrix is the reproducible runner for paired comparisons.

```bash
bash benchmarks/Outbox.EndToEnd/sweep.sh 2
```
