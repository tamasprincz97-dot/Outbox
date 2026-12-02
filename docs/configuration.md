# Configuration and operations

Start with the defaults and measure your message sizes, backlog, and broker acknowledgement time before tuning the dispatcher.

## Writer and dispatcher settings

| Setting | Default | What to decide |
| --- | --- | --- |
| Npgsql writer | `OutboxWriterMode.Array` | Bind typed PostgreSQL arrays and expand them into individual rows with `UNNEST`. Compare `Batch` and binary `Copy` with your own payload sizes and number of events per transaction. |
| Storage layout | `SingleTable` | Choose `Split` when you want immutable payload records separate from frequently updated retry state. Apply the schema for the selected layout. |
| Completion mode | `DeleteMessage` | Successful rows are deleted. Choose `AddOutboxCompletion(OutboxCompletion.MarkProcessed)` if you need published history until cleanup. |
| `BatchSize` | 100 | Limit how many rows a transaction claims at a time. |
| `PublishParallelism` | 16 | Cap in-flight publishes per batch. With overlapping batches, budget for all batches and the retry lane. |
| `ConcurrentBatches` | 1 | Increase when claim and broker waits leave capacity. Size the dispatch database pool for at least one connection per fresh lane plus one for retries. |
| `BatchPublish` | Off | Enable to use the publisher's batch API where supported. |
| `ClaimWithSave` | Off | Combine saving outcomes and claiming a subsequent batch on a draining lane. |
| `CommitWithInsert` | Off | Optionally commit a direct Npgsql insert in the same round trip. Check the [writer constraints](performance/options.md#committing-in-the-inserts-round-trip) before enabling it. |

The application decides how many events to stage per business transaction. `BatchSize` refers to how many already-committed rows the dispatcher may claim later. The [producer benchmarks](benchmarks.md#producer--business-transactions) explain the Array writer and compare one, three, and five events per commit.

For the source defaults and detailed prerequisites, see [OutboxOptions](../Princz.Outbox/Outbox/Options/OutboxOptions.cs) and [performance options](performance/options.md).

## Wake-up, retries, and retention

| Setting | Default | Behavior |
| --- | --- | --- |
| `PollInterval` | 5 seconds | Wakes the fresh dispatcher. Optional LISTEN/NOTIFY or WAL watching can wake it earlier. Polling still catches up after a missed signal. |
| `RetryPollInterval` | 1 second | Wakes the separate retry lane to read due messages. |
| `RetryIntervals` | 5 s, 30 s, 2 min, 10 min, 30 min | The number of entries sets the attempt budget, including the first attempt. A broker outage can back off without spending an attempt. |
| `BatchReadTimeout` and `PublishBatchTimeout` | 30 seconds each | Bound a claim and a batch publish. A slow broker can hold open a database transaction until publishing ends or times out. |
| `CleanupInterval` | 5 minutes | Controls cleanup frequency when the cleanup service is registered. |
| `ProcessedRetentionDuration` | 7 days | Applies to retained processed rows in `MarkProcessed` mode. |
| `FailedRetentionDuration` | 30 days | Controls how long dead letters remain available for inspection and replay. |
| `InboxRetentionDuration` | 30 days | Controls how long an inbox marker protects against replay, when inbox cleanup runs. |

## Before deploying

1. **Apply the schema.** Use the [EF migrations or Npgsql SQL](guide.md#durable-processing) for the selected layout before starting producers and workers. With partitioning, provision and monitor future partitions.
2. **Provision the broker topology.** Create the queues, exchanges or stream subjects the receiver needs. Confirm that each event routes to the expected receiver and that it can read the stored payload format.
3. **Choose a wake-up mode.** Use polling alone, add a PostgreSQL listener with `AddOutboxListenNotify`, or configure logical replication and a replication connection for `AddOutboxWalWatcher`. A PostgreSQL LISTEN session needs a direct or session-pooled connection.
4. **Budget connections.** Separate dispatch and business data sources if they compete for connections. Keep producer commits durable. Review the [tradeoff for asynchronous dispatch commits](guide.md#faster-dispatch-commits) before changing them.
5. **Schedule cleanup.** Register `AddOutboxCleanupService` in an outbox host, and configure inbox cleanup separately where you retain inbox markers. Set the inbox retention period to cover your replay and broker redelivery windows.
6. **Monitor and rehearse.** Watch oldest pending age, retries, dead-letter counts, and database transactions. Test broker outages and replay with your actual transport before increasing concurrency.

See [storage layouts and partitioning](storage-layouts.md) for physical schema and retention behavior, and [monitoring and troubleshooting](monitoring.md) for metrics and database queries.
