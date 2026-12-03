# Outbox to inbox benchmark

Run the two baseline scenarios against the disposable benchmark services from the repository root.

```powershell
docker compose -f benchmarks/compose.yml up -d pg rabbit kafka
dotnet run -c Release --project benchmarks/Outbox.EndToEnd -- --broker rabbitmq --bytes 8192 --publish-parallelism 16
dotnet run -c Release --project benchmarks/Outbox.EndToEnd -- --broker kafka --bytes 4096 --publish-parallelism 16
```

The RabbitMQ baseline uses source-generated JSON, publisher confirms and one durable queue. The Kafka baseline uses MessagePack, `acks=all`, idempotent publishing and one partition with replication factor one and the broker's default flush policy. Each run uses one serial inbox consumer. After the inbox and business write commit together, the RabbitMQ receiver records consumer acknowledgement submission and the Kafka receiver records the offset commit reply.

The defaults keep that serial baseline. To find what limits the path from the producer's commit to the consumer's business
code, change one stage at a time:

| Option | What it changes |
| --- | --- |
| `--consumers N` | Inbox transactions that run at once. RabbitMQ: N workers on one channel. Kafka: up to N transactions per polled group, one offset commit for the group, so processing order inside a partition is not kept. |
| `--inbox-batch N` | Deliveries per inbox transaction, through `InboxProcessor.ProcessBatchAsync`. The business insert still runs once per message. |
| `--prefetch N` | RabbitMQ prefetch. Default: 100, or twice `consumers x inbox-batch` when that is more. |
| `--producers N` | Producer units of work that commit at once (closed loop). With `--producer-batch 1..5` this is the realistic producer. |
| `--concurrent-batches N`, `--batch-size N`, `--batch-publish 0\|1`, `--claim-with-save 0\|1` | The dispatcher options of the same names. |
| `--channels N`, `--separate-connection 0\|1` | RabbitMQ publisher channels, and a connection for the publisher apart from the consumer's. |

```powershell
dotnet run -c Release --project benchmarks/Outbox.EndToEnd -- --broker rabbitmq --messages 20000 --warmup 500 --producers 4 --concurrent-batches 4 --consumers 8 --inbox-batch 16
```

`sweep.sh` starts the services, builds the runner and runs the serial and the tuned arms of both brokers in interleaved
rounds. After each run it prints PostgreSQL's WAL counters and its most expensive statements. Start it on an idle
machine; it refuses to start while a test host runs.

```powershell
bash benchmarks/Outbox.EndToEnd/sweep.sh 2
```

`--bytes` sets the exact encoded event length before broker headers or framing. Use `512`, `1024`, `2048`, `4096`, `8192`, `12288` and `16384` for a size sweep. The event body contains deterministic base64url text and a unique ULID. `--codec json|messagepack` lets the same broker run both codecs. Defaults are 100 warmup messages, 1,000 measured messages, producer batches of 100 and publish parallelism 16. Use `--help` for the full options and `--output out.json` for per-message results.

Insert-to-business-commit latency starts before opening the producer transaction for each batch and ends when `InboxProcessor` returns after committing. The runner reports p50, p95 and p99 latency and throughput to producer commit, business commit and the broker acknowledgement boundary. Duplicate counts cover measured deliveries through the last first-time acknowledgement. A run verifies every expected ID against the processed outbox row, inbox marker and business row in PostgreSQL. Warmup finishes and is verified before the timed cohort starts.

The runner creates and drops its own database and queue or Kafka topic and consumer group. The defaults use the ports and credentials in `benchmarks/compose.yml`. Override them with `OUTBOX_COMPARISON_CONNECTION`, `OUTBOX_COMPARISON_AMQP` or `OUTBOX_COMPARISON_KAFKA`. The PostgreSQL role needs database creation rights. Measurements require `fsync=on` and `synchronous_commit=on` on the benchmark connection. The producer and consumer share a PostgreSQL server, and the producer uses the in-process dispatcher wakeup. These settings describe the local benchmark workload.
