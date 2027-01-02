# Monitoring and troubleshooting

Everything here is optional. The library never calls an extension, and the queries in sections 1-3 work on every PostgreSQL provider without one.

## 0. What the library reports itself

- `outbox.oldest_pending_age` (seconds): age of the oldest message that could be dispatched now, meaning fresh rows plus retries already due. Rows still waiting for a retry delay do not count. The gauge computes age from the last observed row timestamp, so it can keep growing through a database refresh failure. A successful refresh of an empty backlog reports zero.
- `outbox.unknown_type` (counter): rows this process could not publish because it does not know their type id, the encoding of their payload, the version of their metadata, or the queue that they name (the log names each once). They are released or deferred without spending a retry and stay pending for a process (for example a newer version) that knows the type. See [Rows that cannot be sent](#rows-that-cannot-be-sent).
- `outbox.messages_deferred` (counter, tagged `outbox.type_id`): rows put off for one to fifteen minutes without spending a retry, because this process cannot send them now (an unknown type id, or a destination the transport reports missing). A retry-lane row without a spent attempt whose send was `Unavailable` (a publish timeout, say) is deferred and counted here too. Counted after the save. A steady rate means such rows are waiting; see [Rows that cannot be sent](#rows-that-cannot-be-sent).
- `outbox.dead_letters` (gauge): dead-lettered rows still stored, refreshed by the same query as the oldest-pending age (an index-only count over the dead-letter index). No sample is emitted before the worker has a count, after a failed refresh, or when the store does not count dead letters. Alert separately on absent samples if your deployment expects this count.
- `outbox.messages_enqueued` and `outbox.messages_published` (counters): inflow and outflow. A gap that keeps widening means dispatch is falling behind. The units of work count after their commit. `NpgsqlOutboxWriter` counts at its insert, before the caller commits, and the EF interceptor at `SaveChanges` inside an enclosing transaction, so with those two a rolled-back transaction leaves its messages counted. An event of `outbox.For(db).Stage` can also be counted once too often after a failed save that is given up with `AcceptAllChanges`, or a save that another interceptor answered.
- `outbox.messages_retried` (counter, tagged `outbox.type_id`): messages scheduled for another attempt after a failed publish. A failure that dead-letters its message is not counted here, only in `outbox.messages_failed_permanently` (counter, tagged `outbox.type_id`), and a deferred row only in `outbox.messages_deferred`. A steady rate means some messages keep failing; they end in `outbox.dead_letters` when their attempts run out. The tag is the row's type id, as on `outbox.unknown_type`, so each type id is its own series: sum over the tag for the total. A series appears with the first failure of its type id in a process and starts at that count; there is no series at zero before it, so a missing series means no such failure in this process yet. A custom store whose save reports another number of failures than the dispatcher gave it counts its retries in `outbox.messages_retried` without the tag.
- `outbox.commit_duration` (histogram, seconds): how long a producer's commit took, one value per successful commit that saved at least one message. Failed and canceled commits record nothing. See [The producer's commit time](#the-producers-commit-time) for what each writer measures and what the value leaves out.
- `outbox.publisher_outages` (counter): dispatch attempts that found the broker unavailable and spent no retry. While it rises the broker is unreachable, or fresh rows find their destination missing (see [Rows that cannot be sent](#rows-that-cannot-be-sent)), and dispatch waits up to 5 seconds between attempts.
- `outbox.destinations_paused` (gauge, seconds, tagged `outbox.destination`): for each destination that this process has paused
  because it hangs while the broker answers, the time since the pause began. No sample without a pause. **Alert above 300**: its
  messages wait and never become dead letters, so nothing else reports them. A restart starts the time again. See
  [A destination that hangs](#a-destination-that-hangs).
- `outbox.messages_paused` (gauge): messages that wait for a paused destination, whichever process put them off. Counted about
  once a minute, up to 10,001, so read that value as 10,001 or more. The count looks at the first 100,000 waiting rows of the
  retry lane, so behind a longer backlog of other retries it is too low. No sample without `DestinationTimeout`, before the first
  count or after a failed one. `outbox.oldest_pending_age` does not contain these messages until their time comes.
- `outbox.paths_replaced` (counter, tagged `outbox.path`: `channel` or `connection`): RabbitMQ channels and connections that gave no
  answer although the broker did, and were replaced so that healthy messages go on. A few when a destination begins to hang are
  normal. While it keeps rising, several destinations hang, or connections to the broker stand still.
- `outbox.messages_put_off` (counter, tagged `outbox.destination`): how often a message was put off for a pause, without spending
  a retry. In a long pause the same message counts again each time it is due. Counted after the save, and not in
  `outbox.messages_deferred` or `outbox.messages_retried`.
- `outbox.early_claims` (counter, tagged `outbox.result`): claims of waiting messages before their time, which are the probes of
  a paused destination, the batches after a pause and a search each minute for messages that another process put off.
  `confirmed`: at least one message was published. `failed`: none was, and an error was stored. `no_answer`: silence, and nothing
  was stored. `empty`: no message was found, which is normal for the search.
- `outbox.unmatched_returns` (counter, AMQP 0.9.1 publisher): messages that RabbitMQ returned as unroutable and that fit no message in flight, for example the late return of a try whose row was sent long ago. Expected 0. When such a return carries the publish number of a waiting message with an outside id, that message is not counted as published but sent again. With `AddRabbitMqOutboxPublisher` each one is also logged as a warning; a publisher made with `CreateAsync` only counts.
- `outbox.copied_headers_dropped` (counter): headers of a consumed MassTransit message that could not be copied to a message published while it was handled, because of their type, their name or their size. The message is sent without them. Only with `SystemTextJsonOutboxSerializer.CreateMassTransit()`. Expected 0.
- `outbox.wake_connected` (gauge, tagged `kind` = `listen_notify` or `wal`): 1 while the connection that hears commits is up, 0 while it is not and the worker finds messages only at its polls. With several such connections in one process it is 1 only when all of them are up. No sample means the process has none, as with the in-process notifier. Alert when it stays 0 for longer than a minute. The log has one Warning for each failure and one Information line for each reconnect.
- `outbox.messages_found_by_poll` (counter, tagged `outbox.id_age` = `under_1s`, `1s_to_10s` or `over_10s`): messages in the first batch after a poll woke an idle worker, so no signal had announced them yet. Under steady load a poll often comes just before a signal, which counts young messages, so ignore `under_1s`. An older message is no proof of a lost signal either: its transaction may have committed late, or it waited behind a backlog. A steady rate of `1s_to_10s` while `outbox.wake_connected` is 1 is worth a look: commits then reach the worker without a signal, for example from a writer without the notifier. Messages found at startup and the retry lane's are not counted.
- `outbox.publish_duration` (histogram, milliseconds): the time one batch spent publishing, including messages it had to publish again alone.
- `outbox.message_age_at_publish` (histogram, seconds): from enqueue (the time in the id) to the saved completion, per message. It includes the offset of the producer's clock ([Producer clocks](guide.md#guarantees-ordering-tracing-and-correlation)).
- `inbox.messages_processed` (counter): the new messages of each inbox attempt that started its handler, failed attempts included: one per delivery, the new ids of a group. Divided by the count of `inbox.handler_duration`, which records one value per such attempt, it gives the mean group size. Handlers under `UseHandlerInbox` (Wolverine) count here without a duration, so the quotient is too high for a process that has them. Duplicates are counted in `inbox.duplicates_detected` instead.
- `inbox.message_age_at_handler` (histogram, seconds): from the time in the message id to just before its handler starts, one value per new message, also in a group. It includes the producer's transaction and the time on the broker, so it is an upper bound for the end-to-end time, apart from the offset between the producer's and the consumer's clocks. Ids whose time is before 2020 or more than a minute ahead record nothing; an id up to a minute ahead records 0. Almost all random ids (UUIDv4) from other systems are skipped this way, but about 0.08% of them fall between 2020 and now and record a meaningless age of up to several years, which distorts the sum and the mean: read percentiles when consumers receive such ids. Recorded only while something listens to it.
- `inbox.message_age_unknown` (counter): new messages whose time is not known, one per message just before its handler starts. They record nothing in `inbox.message_age_at_handler`. Expected for ordinary messages without a sent time or with random ids; a rise for messages of this library points to a clock that is more than a minute ahead.
- `inbox.unknown_names_returned` and `inbox.unknown_names_counted` (counters, `Princz.Messaging` only): deliveries whose message name has no handler in that instance, or whose compression or dictionary it does not know; the log says which. Returned ones wait for an instance that knows it and are normal during a deployment; one message counts again at each return. Counted ones are older than `UnknownNameWait` or have no name, and become dead letters at the delivery limit. After a deployment both should stop.
- Span `inbox.process` (source `MessagingInstrumentation.ActivitySourceName`, `Princz.Messaging` only): one for each group of messages, with the publisher as its parent for a message alone and a link to each publisher for several. `inbox.outcome` is `acknowledged`, `duplicate`, `rejected`, `dead_lettered`, `returned` or `mixed`; for `mixed`, `inbox.outcome.<name>` has the numbers. Its status is an error when a message failed or the group went back because of a fault. `MessagingInstrumentation.MeterName` is the meter of the `inbox.*` metrics, `Princz.Outbox`.
- `inbox.messages_too_large` (counter, tagged `messaging.destination.name` = queue, `Princz.Messaging` only): messages above `MaxMessageBytes`, as they were sent or decompressed, or above the `maxDecompressedBytes` of the serializer (16 MiB by default), which became dead letters. Any value needs a look: the setting is too small or a producer sends too much. After a correction the messages can be sent again from the dead-letter queue.
- `inbox.messages_without_id` (counter, tagged `messaging.destination.name` = queue, `Princz.Messaging` only): messages whose `message_id` is missing or no GUID, which became dead letters. Expected 0: a publisher that is not the outbox sends to the queue. The log has one `Warning` a minute for them.
- `inbox.faults_not_stored` (counter, tagged `messaging.destination.name` = queue, `Princz.Messaging` with `PublishFaults()` only): dead letters whose `Faulted<T>` the database refused, so no subscriber is told. Expected 0. Each one is also an `Error` in the log with the message id. While the database is away or a right is missing the message waits instead, with a `Warning` at each return; one that was sent again from a dead-letter queue does not wait and counts here, because each wait would run its handler once more.
- `inbox.messages_skipped` (counter, tagged `messaging.destination.name` = queue, `Princz.Messaging` only): messages that a filter left out with `Skip`, so that their handler never runs. Each one is also an `Information` in the log with its reason. Compare it with what you expect: a filter with a mistake loses work here without an error.
- `inbox.handlers_left_behind` (up-down counter, tagged `messaging.destination.name` = queue, `Princz.Messaging` only): handlers that ignore their cancellation and still run. Alert above 0 for more than a few minutes. At 8 the queue is no longer received from and its health check is `Unhealthy`.
- Bucket limits of the two age histograms: both advise the limits 0.005, 0.01, 0.025, 0.05, 0.075, 0.1, 0.25, 0.5, 1, 2.5, 5, 10, 30, 60, 300 and 1800 seconds, so a 100 ms target can be read; OpenTelemetry's default limits (0, 5, 10, 25 and so on) would put every age up to 5 s into one bucket. The OpenTelemetry .NET SDK honours this advice from version 1.10; a view that sets its own bucket limits or another aggregation replaces it, a view that only renames the metric or limits its tags keeps these limits, and collectors that ignore advice keep their defaults. Existing charts of `outbox.message_age_at_publish` change with the new buckets, and each series gets about one more bucket. Queries and alerts that name a former limit, such as `le="25"`, must be changed, and ages above 1800 s now share the last bucket (the defaults went up to 10,000 s); for long outages use `outbox.oldest_pending_age`. The histograms in milliseconds keep the defaults.
- `outbox.messages_purged` (counter, tagged `kind` = processed, failed or inbox): what retention removed. Flat while the tables grow means cleanup has stalled.
- Processed counts come from these counters, not the tables: under `OutboxCompletion.DeleteMessage` (opt-in since 0.1.1) no processed row exists, and `outbox.messages_purged` with `kind` = processed stays at zero.
- Tracing: with a listener on the `Princz.Outbox` ActivitySource, each batch is one `outbox.dispatch` span linking the traceparents stored with its messages. Messages enqueued under a recorded Activity carry its traceparent to the broker (`traceparent` header).
- Tracing, new in 0.2.0: the `outbox.dispatch` span has the tag `outbox.claim.mode` (`read`, or `save_and_read` when the claim came with the previous batch's save under `ClaimWithSave`) and four events: `outbox.claim.started`, `outbox.claim.completed`, `outbox.publish.started` and `outbox.publisher.completed`. Each worker wake is also one short `outbox.worker.wake` span, idle polls included, so an idle worker records one every `PollInterval`. To drop these spans, give your sampler a rule that returns `Drop` for this name (OpenTelemetry), or return `ActivitySamplingResult.None` for it in your `ActivityListener`.
- `outbox.partition.headroom` (gauge, seconds; partitioned tables only, reported by processes that maintain partitions): time until inserts run past the newest partition. Alert when it falls below one partition Interval; inserts fail with 23514 when it reaches 0. The startup check and cleanup also log it (Critical / Error).
- Health checks: `Princz.Outbox.Diagnostics.HealthChecks` turns the oldest pending age, the fresh lane's broker outage and the time since the last fresh batch into `outbox-backlog`, `outbox-broker` and `outbox-worker` (liveness) checks, read from `OutboxDispatchState` without a query ([guide](guide.md#health-checks)).
- Health check of the receivers (`Princz.Messaging.RabbitMq` only, `services.AddHealthChecks().AddMessagingChecks()`): `messaging-receivers` (tag
  `messaging`) is `Healthy` while every queue is received from, `Degraded` while a lost connection is tried again, and `Unhealthy` before the
  first message can be received, after the stop, when the broker refused a queue, a login or its version, and while 8 handlers of a queue ignore that they were canceled after
  their time limit. Each of these handlers is one `Error` in the log with the message id; if they do not end, restart the host. A refusal is also one `Error` in the
  log, and the host does not try again: correct the cause and restart it. It asks neither the broker nor the database. It is not tagged
  `ready`, because all instances share the broker.
- The startup entry: once a host with an Npgsql store has started, it logs one Information line that begins with `Outbox settings:` and names the library version, whether the worker and the cleanup run, the wake (the notifier's type), the poll and cleanup intervals, the publisher, the completion mode, the layout, whether partitioning is configured, and the three retention times. The database holds no schema version, so the line names none. The entry builds no service: it names the registered type, `from a factory` for a factory that returns only the interface, and `not used` for the options of a host that runs neither the worker nor the cleanup. It never stops the host.
- The tables entry: the same host then logs one Information line that begins with `Library tables of this service:` and names its
  tables with their schema. A host with only an inbox logs it too. Compare it between the processes of one service: they must name
  the same schema, or events wait where nobody reads them. Two services must never name the same inbox table
  ([several services in one database](guide.md#several-services-in-one-database)). The queries on this page use the default schema
  `outbox`.
- Logs for broker outages, recoveries, failed drains and cleanup runs (with partitions created and dropped). An outage logs one warning per reason, with the publisher's text and the first message it released ("Outbox dispatch stopped at an outage: ..."), and again when the reason changes or after a publish. When the publish ended at `PublishBatchTimeout`, the reason is only the cancellation's type and message (for example `System.OperationCanceledException: The operation was canceled.`), which is always the case with MassTransit while its broker is down. A dead-lettered message logs one error with its id, type id, attempts and error, after its batch is saved. A failed publish logs the full exception; the row's `error` keeps only `"{type}: {message}"`, at most 2048 characters.

Which metric shows which limit:

| Limit | Metric | What it shows |
|---|---|---|
| Dispatch falls behind the writers | `outbox.messages_enqueued` against `outbox.messages_published`, `outbox.oldest_pending_age` | A widening gap, an age that keeps growing |
| Publish to the broker | `outbox.publish_duration`, `outbox.publisher_outages` | Slow batches, an unreachable broker or a missing destination |
| The producer's commit, a part of the 100 ms from request to commit | `outbox.commit_duration` | Time per commit with messages; see [The producer's commit time](#the-producers-commit-time) |
| The wake after a commit | `outbox.wake_connected`, `outbox.messages_found_by_poll` | 0 while only the poll finds work; what the poll found, by age |
| Producer to publish | `outbox.message_age_at_publish` | Time from the id to the saved completion |
| Small inbox groups (each costs a commit) | `inbox.messages_processed` / count of `inbox.handler_duration` | Mean group size; near 1 means a commit per message |
| Inbox handler and commit | `inbox.handler_duration` | Time per attempt, also for failed ones |
| Producer to consumer | `inbox.message_age_at_handler` | Upper bound of the end-to-end time, apart from the clock offset; rising while `outbox.message_age_at_publish` stays flat means the consumers fall behind |
| One destination hangs | `outbox.destinations_paused`, `outbox.messages_paused` | For how long, and how many messages wait |
| Messages that keep failing, by event | `outbox.messages_retried`, `outbox.messages_failed_permanently`, `outbox.messages_deferred` by `outbox.type_id` | Which type ids fail |

### The producer's commit time

`outbox.commit_duration` shows the commit's part of the time from request to commit. A p99 above 100 ms breaks a limit such as a p99 of 100 ms from request to commit; a p99 below it does not prove that the whole time is under the limit, because the value leaves out the waits listed below. Its bucket limits (0.001, 0.0025, 0.005, 0.01, 0.025, 0.05, 0.075, 0.1, 0.15, 0.25, 0.5, 1, 2.5, 5 and 10 seconds) reach OpenTelemetry as advice, with the same rules as the age histograms above. What one value covers depends on the writer. The histogram has no tag for the writer, so a process that uses both paths mixes them in one series:

- A unit of work (the Npgsql unit of work in every `OutboxWriterMode`, and the EF Core unit of work): from the start of `CommitAsync` to the end of COMMIT. The business command overload `CommitAsync(command, expectedRows)`, which only the Array writer's unit `NpgsqlArrayOutboxUnitOfWork` has, includes its command. Statements the application sent on the unit's connection before `CommitAsync` are not included, and neither is the wait for a pooled connection: the unit has its connection before `CommitAsync`. A unit counts only the messages added through it, so a commit of the EF Core unit whose messages all came from the interceptor on the same context records no value.
- The EF Core interceptor: from the start of its SavingChanges work to SavedChanges, which includes EF's own statements of the save. Only a save that EF committed itself records a value. A save inside a transaction of the application (`BeginTransaction`, `UseTransaction`, a `TransactionScope` or `EnlistTransaction`) records nothing, because its rows are not durable until that transaction commits, which the interceptor does not time. That holds also when a blocking wait on `SaveChangesAsync` ends the save on another thread, in a scope without async flow. A connection with `Enlist=false` does not join a `TransactionScope`, so its save records a value. When the context has no open connection, EF opens one inside the save, so the value includes the wait for a pooled connection. When a save made from inside another save writes the rows, the value starts with that inner save. When that inner save ends without writing (it fails and is caught, or it is answered by another interceptor) and the outer save writes the rows, the outer save's own start and transaction are back: the value covers the outer save, and a value is recorded only when the outer save itself runs outside a transaction. That holds also when the inner save threw before EF's own work began, in a later interceptor's `SavingChanges`, with one exception: when the outer save runs outside a transaction and the inner one threw that way in a `Suppress` or completed scope, the value starts with the inner save.
- `outbox.For(db).Stage` on an EF Core context: as the EF Core interceptor, one value for a save that EF committed itself. There is no value when the first event of the context is staged by another interceptor while the save already runs.
- `NpgsqlOutboxWriter`: nothing. The application sends the COMMIT, or the session of the Npgsql inbox repository does when a handler passed it, so measure it there.

Not included in any value: the wait in the application's own queue before the commit, business statements sent before `CommitAsync`, and the notifier, which runs after COMMIT. The clock is read only while something listens to the histogram. With the OpenTelemetry .NET Prometheus exporter the p99 over five minutes is:

```promql
histogram_quantile(0.99, sum by (le) (rate(outbox_commit_duration_seconds_bucket[5m])))
```

and the dead letters per type id are:

```promql
sum by (outbox_type_id) (rate(outbox_messages_failed_permanently_messages_total[5m]))
```

That exporter appends the unit to the counter's name; an exporter that does not writes `outbox_messages_failed_permanently_total`. Check the names yours writes. `rate()` and `increase()` need an earlier sample of a series, and a type id's series appears only with its first failure, so the first dead letters of each type id in each process do not show in this expression. Alert on the gauge `outbox.dead_letters` to see the first dead letter. The p99 is interpolated within its bucket, so near 100 ms it is an estimate between 0.075 and 0.15 s. Because 0.1 is a bucket limit, the share of commits under 100 ms is exact: the `le="0.1"` bucket divided by the count.

### Partitioned tables

With [id-range partitioning](storage-layouts.md#partitioning-by-id), statistics and sizes live on the partitions; the parent has none. Sum over the partition tree:

```sql
-- Partitions of one parent: bounds as times, attached or pending detach, size
SELECT t.part, outbox.message_time(t.lo) AS from_utc, outbox.message_time(t.hi) AS to_utc, t.attached, t.detach_pending,
       pg_size_pretty(pg_total_relation_size(t.part)) AS size
FROM outbox.partition_tables('outbox.outbox_messages') t ORDER BY t.lo;   -- Split: outbox.outbox_message_state

-- Total size and dead tuples over the tree
SELECT pg_size_pretty(sum(pg_total_relation_size(p.relid))) AS total, sum(s.n_dead_tup) AS dead
FROM pg_partition_tree('outbox.outbox_messages') p LEFT JOIN pg_stat_user_tables s ON s.relid = p.relid;

-- Headroom by hand: inserts fail with 23514 after this instant
SELECT max(outbox.message_time(t.hi)) FROM outbox.partition_tables('outbox.outbox_messages') t
WHERE t.attached AND NOT t.detach_pending;
```

A partition that stays `detach_pending` across cleanup cycles is waiting for a long transaction (`DETACH ... FINALIZE` waits for every older snapshot); see section 1. Each claim locks every partition and its indexes, so watch `LWLock:LockManager` waits in `pg_stat_activity` if the partition count grows.

### Split layout

Under `OutboxStorageLayout.Split` there is no `outbox.outbox_messages`. Status lives in `outbox.outbox_message_state` (the churn table: every completion, retry and dead-lettering writes only here) and content and type in `outbox.outbox_message_records` (written once). Every query below that names `outbox_messages` works on state when it reads only status columns (`processed_on_utc`, `next_retry_at`, `failed_permanently_on_utc`, `retry_count`, `error`); join records by `id` for `type_id` or content:

```sql
-- Pending work by lane (section 3), Split
SELECT count(*) FILTER (WHERE next_retry_at IS NULL) AS fresh, count(*) FILTER (WHERE next_retry_at <= now()) AS retries_due,
       count(*) FILTER (WHERE next_retry_at > now()) AS retries_waiting
FROM outbox.outbox_message_state WHERE processed_on_utc IS NULL AND failed_permanently_on_utc IS NULL;

-- Dead letters with their type, Split
SELECT s.id, r.type_id, outbox.message_time(s.id) AS enqueued_at, s.failed_permanently_on_utc, s.retry_count, s.error
FROM outbox.outbox_message_state s JOIN outbox.outbox_message_records r ON r.id = s.id
WHERE s.failed_permanently_on_utc IS NOT NULL ORDER BY s.failed_permanently_on_utc, s.id LIMIT 50;

-- Records without a state row: always 0. One appears only after a manual delete from state, and retention never removes it
SELECT count(*) FROM outbox.outbox_message_records r WHERE NOT EXISTS (SELECT 1 FROM outbox.outbox_message_state s WHERE s.id = r.id);
```

Autovacuum, bloat checks and `REINDEX` target the state table and its indexes (`IX_outbox_message_state_fresh`, `_due`, `_dead_letters`). The records table only grows by insert and shrinks by retention, so `n_tup_upd` stays 0 there; a non-zero value means something outside the library updates it. The Split claim plan is a LockRows over `IX_outbox_message_state_fresh` (or `_due`) inside the CTE, then a Nested Loop probing `PK_outbox_message_records` once per message (`LATERAL ... LIMIT 1`).

## 1. Long transactions holding back VACUUM

A dispatch batch keeps its transaction open while it publishes, for up to `PublishBatchTimeout` (30 s by default) when the broker stalls. While a transaction is open, VACUUM cannot remove rows that died after it started, in any table of the database.

```sql
SELECT pid, application_name, state,
       now() - xact_start AS xact_age,
       greatest(age(backend_xmin), age(backend_xid)) AS xmin_age,
       wait_event_type, wait_event, left(query, 80) AS query
FROM pg_stat_activity
WHERE backend_xmin IS NOT NULL OR backend_xid IS NOT NULL
ORDER BY xact_start;
```

`backend_xid` finds an idle transaction that has written or locked a row, such as an idle claim: it has a transaction id but
no `backend_xmin`, and it still holds back VACUUM. An idle transaction that has only read holds back VACUUM as long as it keeps
a snapshot, whatever its isolation level, and then it has a `backend_xmin` and this list shows it. REPEATABLE READ and
SERIALIZABLE keep the snapshot of the first statement. READ COMMITTED keeps one too through Npgsql and EF Core, until the
next statement, also after the reader was read to the end and disposed and with a prepared command. Only in psql,
which sends simple queries, does an idle READ COMMITTED read have no `backend_xmin` (checked with two sessions on PostgreSQL
17.11 and Npgsql 10.0.3). Any of them can still hold locks that block a migration. For
a statement that waits, `SELECT pg_blocking_pids(<pid>)` names the sessions in front of it.

`UseOutboxDispatchSettings` sets `Application Name=outbox-dispatcher` when none is set, so dispatch sessions are easy to find. Keep `idle_in_transaction_session_timeout` above `PublishBatchTimeout` (30 s) plus the 30 s save, or the server ends the transaction and its messages are published again.

## 2. Dead tuples and autovacuum

```sql
SELECT relname, n_live_tup, n_dead_tup, n_tup_upd, n_tup_hot_upd, n_tup_del,
       last_autovacuum, last_autoanalyze, autovacuum_count
FROM pg_stat_user_tables
WHERE schemaname = 'outbox';
```

The outbox table churns: every message is inserted, updated when published and later deleted by cleanup (`MarkProcessed`, the default), or deleted when published (`OutboxCompletion.DeleteMessage`). The schema already sets the churn table (`outbox_messages`, or `outbox_message_state` under Split) to `vacuum_truncate = off` and autovacuum by row count (scale factors 0, thresholds 1000, no cost delay; see [storage-layouts.md](storage-layouts.md#physical-schema-both-layouts)). If `n_dead_tup` still keeps climbing between autovacuum runs, tune it for this table only, for example:

```sql
ALTER TABLE outbox.outbox_messages SET (
  autovacuum_vacuum_threshold = 10000      -- example; pick it from your message rate
);
```

The shipped values are defaults, not measured recommendations (experiment E5 still needs a rerun). Autovacuum cannot help while a long transaction from section 1 pins the horizon.

The thresholds only take effect when the autovacuum launcher looks at the database, once every `autovacuum_naptime` (60 s by default; with several databases the launcher divides that interval between them, so each one is still visited once per interval). At 3,000 messages/s that is up to 180,000 completions between two vacuums.

A vacuum removes the dead entries that completed messages leave in the fresh lane's index only when the dead rows sit on at least 2% of the table's pages; below that it skips index cleanup (the vacuum log says "index scan bypassed"). With a retained history (`MarkProcessed` keeps published rows until retention) the table is large, so that is the usual case, and a shorter naptime does not make the claim cheaper.

The fresh claim therefore starts at a lower id bound. Each backlog refresh of the background worker (every 5 s) sets it at or below the oldest pending fresh message it saw and at least 10 s before the refresh, and claims skip the dead entries below it. A message that commits more than 10 s after its id was made is claimed after the next refresh. In a probe on PostgreSQL 17.11 with autovacuum off and 5,000,000 completed messages since the last index cleanup, a claim of 100 rows read 19,163 index pages without the bound and 121 with it.

The claim reads everything, as before, while:

- the statistics say that more than half the rows are pending (the highest `null_frac` of `processed_on_utc` in any outbox table or partition of at least 1,000 rows, after an outage, on a seeded table or in the current partition), until the next ANALYZE; dead letters and waiting retries count as pending too, so a partition that holds mostly those keeps the bound off until retention drops it;
- with `DeleteMessage`, nearly always, which is fine because the table stays small and the vacuum cleans its index; `DeleteInline` behaves the same for messages up to 2,000 stored bytes and like `MarkProcessed` for larger ones;
- the role cannot read a partition (rights on the partitioned parent only): grant it SELECT on the partitions, for example with `ALTER DEFAULT PRIVILEGES`, or let it own the tables as [partitioning requires](storage-layouts.md);
- the refreshes are more than 15 s apart (a `PollInterval` above 15 s), or fail;
- 10 minutes have not passed since a refresh found a message below the previous bound, so a producer that keeps a transaction open for more than 10 s every few minutes gets little from the bound.

The bound cannot pass the oldest pending fresh message either: a message that stays pending, such as one of an unknown type, keeps the claim as expensive as before. Watch `outbox.oldest_pending_age` and `outbox.unknown_type` for it.

On a small table, where completions quickly exceed 2% of the pages, a vacuum does clean the index and a shorter naptime helps. In a count on a small table on PostgreSQL 17, a claim that found nothing read 785 buffers after 180,000 completions without a vacuum under `MarkProcessed`, 1,250 under `DeleteMessage`, and 1 after a manual vacuum. On such a server with a high message rate, try 5 to 15 s:

```sql
ALTER SYSTEM SET autovacuum_naptime = '10s';
SELECT pg_reload_conf();
```

The setting is server-wide and takes a reload, not a restart; it cannot be set per database or per table. On a managed service, set it in the server's parameter settings. More frequent vacuums cost I/O. Neither the effect on claim latency nor the extra I/O has been measured.

After a large backlog the table keeps its size, because `vacuum_truncate` is off. PostgreSQL also skips cleaning the indexes when fewer than 2% of the table's pages hold dead rows, so run `VACUUM (INDEX_CLEANUP ON) outbox.outbox_messages;` (`outbox.outbox_message_state` under Split) once to clean them.

## 3. Pending work by lane

```sql
SELECT count(*) FILTER (WHERE next_retry_at IS NULL)                              AS fresh,
       count(*) FILTER (WHERE next_retry_at IS NOT NULL AND next_retry_at <= now()) AS retries_due,
       count(*) FILTER (WHERE next_retry_at > now())                               AS retries_waiting
FROM outbox.outbox_messages
WHERE processed_on_utc IS NULL AND failed_permanently_on_utc IS NULL;

SELECT count(*) AS dead_letters FROM outbox.outbox_messages WHERE failed_permanently_on_utc IS NOT NULL;
```

This counts rows, so run it ad hoc, not on a tight schedule against a large backlog. For a continuous signal use `outbox.oldest_pending_age`.

**Scheduled messages** have no metric of their own. Alert on the error that begins with `Moving the due scheduled messages to the outbox failed`, and check how
late the oldest one is. More than a few seconds means that no process runs `AddOutboxScheduleService`, that its moves fail, or that the outbox is full:

```sql
SELECT now() - min(due_at) AS late FROM outbox.scheduled_messages WHERE due_at <= now();
```

A scheduled message keeps the id of the moment it was scheduled, so `inbox.message_age_at_handler` includes the planned wait: a reminder for next week
records seven days although it is on time. `outbox.message_age_at_publish` counts from the move into the outbox.

Rows sent again after an incident with the statements in the guide's [Sending published events again](guide.md#sending-published-events-again) count as `retries_due`, or as `retries_waiting` after a failed attempt or while they are deferred, until they are published. While they are due, `outbox.oldest_pending_age` reports the age of their creation time, which can be hours or days, and retries that fall due wait behind them. `outbox.message_age_at_publish` and `inbox.message_age_at_handler` record the resent messages with that old age, often above the highest bucket limit (1800 s), so their high percentiles rise although new events are on time.

No table stores the enqueue time: every id is a ULID or UUIDv7 whose first 48 bits are that time, and the migrations create `outbox.message_time(id)` to read it (the same instant as `OutboxMessageIds.GetTimestamp` in C#). Both queries below walk one partial index; under the Split layout read `outbox.outbox_message_state` instead of `outbox.outbox_messages`.

```sql
-- Age of the oldest fresh message (the lowest id is the oldest).
SELECT now() - outbox.message_time(id) AS oldest_fresh_age
FROM outbox.outbox_messages
WHERE processed_on_utc IS NULL AND failed_permanently_on_utc IS NULL AND next_retry_at IS NULL
ORDER BY id LIMIT 1;

-- Dead letters with their enqueue time. From code: GetDeadLettersAsync lists them, CountDeadLettersAsync counts those of a type,
-- a failure time range or an error text.
SELECT id, outbox.message_time(id) AS enqueued_at, failed_permanently_on_utc, retry_count, error
FROM outbox.outbox_messages
WHERE failed_permanently_on_utc IS NOT NULL
ORDER BY failed_permanently_on_utc, id LIMIT 50;
```

### A destination that hangs

With `OutboxOptions.DestinationTimeout` on ([guide](guide.md#when-one-destination-hangs)), a queue, topic or stream that gives no
answer while the broker does is paused, and only its messages wait. What an operator sees:

- **The log.** One warning at the start (`Destination orders does not answer, the broker does. Its messages wait.`), one more every
  5 minutes, and one Information line when it answers again. A pause also ends when no message waits for the destination.
  With RabbitMQ also `A RabbitMQ channel gave no answer for 00:00:01, although the broker did, and was replaced.`, or the same for a
  connection.
- **The metric to alert on:** `outbox.destinations_paused` above 300 seconds.
- **The health check:** `outbox-broker` is `Degraded` after 5 minutes, with the names. It never becomes `Unhealthy` for a pause,
  because a restart of the application does not make a queue answer.
- **The rows.** They are in the retry lane with `error = 'Paused: <destination>'`, a `next_retry_at` 15 minutes ahead (1 hour once
  the event is older than 15 minutes), and an unchanged `retry_count`. This counts them by destination:

  ```sql
  SELECT error, count(*), min(next_retry_at) FROM outbox.outbox_messages -- Split: outbox.outbox_message_state
  WHERE processed_on_utc IS NULL AND failed_permanently_on_utc IS NULL AND starts_with(error, 'Paused: ')
  GROUP BY error;
  ```

What to do: repair the destination at the broker, for example a quorum queue that has lost its majority. There is nothing to do in
the outbox. The process tries one message after 5, 10, 20, 40 and then every 60 seconds, and sends the others as soon as it gets an
answer.

- **The messages wait for as long as the destination is silent.** They never become dead letters. That also holds for a type whose
  only message is a bad one that the destination never answers.
- **A dead letter that you replay during a pause is put off again** and then no longer counts as due. Look at
  `outbox.messages_paused` before you replay more.
- **A pause can last longer than the inbox keeps its rows** (`InboxRetentionDuration`). A message that was sent before the pause and
  never confirmed can then have its effect twice.
- **Waiting rows keep their partition from being dropped**, like every pending row.

### Rows that cannot be sent

Two kinds of row cannot be sent by a process even though the broker works: a row whose type id the process does not
know (`outbox.unknown_type`; the RabbitMQ, Kafka and NATS publishers report it only with `WireFormats`, and without it
send every type id; a row for a [queue](guide.md#send-to-one-queue) that the publisher or the process does not know counts here too), and a row whose destination the transport reports missing, such as a queue or exchange that does
not exist, a topic that does not exist or is closed to the client, or a subject no stream captures. The second kind is
reported only by publishers with more than one destination: RabbitMQ AMQP 1.0 with `RoutingKeyForType`, the Confluent and
Dekaf Kafka publishers with `TopicForType`, NATS with `SubjectForType`, each of them with `WireFormats`, the RabbitMQ publishers over AMQP 0.9.1 for a message that names a
queue, and the Wolverine bus publisher for a missing exchange (reply code 404). With one destination nothing behind such a row could be sent
either, so it counts as an outage. A published RabbitMQ message that reaches its exchange but no queue is neither: the broker
answered, so it is `Failed`, charged and a dead letter after its last retry, unless its type has
`MessageTypeHelper.AllowNoSubscribers` ([guide](guide.md#events-that-nobody-reads-yet)).

The rule, in one place:

- A row of an unknown type is never charged a retry, because during a rolling deploy another version may know the type.
- A missing destination in a fresh read is charged a retry when another message of its batch was published, or when
  `ChargeUnavailableAfter` has passed: the broker answers, so the row moves to the retry lane and is dead-lettered at the
  retry limit like any failing row, while the destination is still missing. Otherwise it is not charged, and the batch
  counts as an outage: `outbox.publisher_outages` rises, the worker logs that the broker is unavailable, the
  `outbox-broker` health check reports the outage, and the worker pauses before the next read. A fresh batch whose only
  uncharged results are missing destinations does not spare the retry lane, though: for that rule the fresh lane is in an
  outage only after an `Unavailable` that names no missing destination, or an `Outage`.
- On the retry lane, a missing destination or a plain `Unavailable` (a publish timeout, say) is charged only when the row's
  `retry_count` is above zero. A row with `retry_count = 0` there was only ever deferred, or was
  [sent again by hand](guide.md#sending-published-events-again), and is deferred again. A
  deferred row is charged for a `Failed` or `Rejected` result like any other. While the fresh lane of the process is in an
  outage, a plain `Unavailable` is neither charged nor deferred: the row is released and the lane pauses.

Rows that are not charged are released, and read again with a later batch, or deferred. They are deferred when they fill
at least half of a full read, and always on the retry lane. A full read is one that returns `BatchSize` rows, or fewer
because the payloads of more rows do not fit in one array of about 2 GiB. Rows of
unknown types and missing destinations count together towards the half. Rows of an unknown type are released first, so
that another version that knows the type can take them. A full read defers them when it brings back such a row (an id
at or below the newest one that a full read of this process released, which a late commit can also have), or when a missing
destination is among them. It then defers all its rows of unknown types, also those it sees for the first time.
Deferral sets `next_retry_at` to the row's age (now minus the time in its id), at least one and at most fifteen minutes
ahead; `error` names the cause, and `retry_count` does not change. The rows behind them are then published. When a
deferred row is due, it is tried again: a row of a type this process now knows, or whose destination now exists, is
published; otherwise it is deferred again.

Limits:

- A deferred row waits up to fifteen minutes after its cause is gone. Run the `UPDATE` below to send it at once.
- While deferred, a row is not in `outbox.oldest_pending_age`, which counts only rows that can be dispatched now. Watch
  `outbox.messages_deferred`, `outbox.unknown_type` and, for charged missing destinations, `outbox.dead_letters` instead.
- Rows of an unknown type are never dead-lettered while no running version knows the type. They stay until a version
  that knows it is deployed, or until you remove them.
- Fewer than half of a full read are released, not deferred, and come back with each batch: up to just under half of
  every fresh batch can be taken by such rows. The `outbox.unknown_type` counter then rises while
  `outbox.messages_deferred` does not rise (it has no series until a row is deferred), and the query below, which shows only deferred rows, finds nothing.
- Rows of an unknown type at the head of the fresh lane are usually deferred at their second full read. With
  `ConcurrentBatches` 1 (the default), when the first read published nothing else, the drain waits in between for the
  next commit signal or `PollInterval` (five seconds by default), so a long run of such rows clears one batch per wait.
  Rows more than 10 s old also get one wake right after the backlog refresh that follows each poll, so such a run clears
  up to two batches per `PollInterval`: 10,000 rows take about four minutes in a process that commits no events itself.
  Rows younger than that get no such wake. When it published something, it reads
  again at once, so another version has only a moment to take them. With more lanes, another lane can read the released
  rows again at once, so they can be deferred within the same drain, and another version then has only a moment to take
  them too.
- Each fresh batch that defers missing destinations ends the drain as an outage, and the worker pauses for a second
  before it reads on. At most `ConcurrentBatches` × `BatchSize` such rows are deferred per pause, so 10,000 of them at the
  head of the lane hold back the rows behind them for about 100 seconds with the defaults.
- In a rolling deploy, an old process that reads a row of a new type a second time, before the new version took it,
  defers it for at least a minute. When the row is due and an old process takes it again, it is deferred again, each time
  for as long as the row has waited so far, at most fifteen minutes. So while old processes run, such a row can be late by
  about as long again as it has already waited, and up to fifteen minutes after the last old process stopped.
- A missing destination is detected only where the transport says so. MassTransit and Wolverine report none: with no
  binding or subscriber, the publish succeeds or is confirmed and the row is completed, unless a Wolverine endpoint sets
  `mandatory`. On Dekaf, a metadata timeout and a produce error without an error code are not taken as a missing
  destination, because brokers that are down look the same; those rows follow the rules for `Unavailable`. With wire
  formats on RabbitMQ AMQP 0.9.1, a deleted exchange of the publisher's own is still an outage.
- Wolverine reports a registered type without an endpoint and without a default route as an unknown type, so such rows
  are deferred like those of a type no version knows; their `error` names both causes.

Rows that were never charged have `retry_count = 0` and a `next_retry_at`. Rows [sent again by
hand](guide.md#sending-published-events-again) have both too: an empty `error` means that no failed try has been recorded
since (a try during a broker outage records nothing), and a filled one names the cause the row was deferred for. Grouped
by cause and type:

```sql
-- SingleTable
SELECT type_id, error, count(*), min(next_retry_at) AS next_due
FROM outbox.outbox_messages
WHERE processed_on_utc IS NULL AND failed_permanently_on_utc IS NULL AND retry_count = 0 AND next_retry_at IS NOT NULL
GROUP BY type_id, error ORDER BY count(*) DESC;

-- Split
SELECT r.type_id, s.error, count(*), min(s.next_retry_at) AS next_due
FROM outbox.outbox_message_state s JOIN outbox.outbox_message_records r ON r.id = s.id
WHERE s.processed_on_utc IS NULL AND s.failed_permanently_on_utc IS NULL AND s.retry_count = 0 AND s.next_retry_at IS NOT NULL
GROUP BY r.type_id, s.error ORDER BY count(*) DESC;
```

Once the cause is fixed (the type is deployed, or the binding, topic or stream exists), make the rows of that cause due
now. Copy the `error` text from the query above. Where one text covers several types, as the AMQP 1.0 release text does,
add the type id (on Split through `id IN (SELECT id FROM outbox.outbox_message_records WHERE type_id = 42)`):

```sql
-- SingleTable
UPDATE outbox.outbox_messages SET next_retry_at = clock_timestamp()
WHERE processed_on_utc IS NULL AND failed_permanently_on_utc IS NULL AND next_retry_at > now()
  AND error = 'Type id 42 has no registered type or route in this process.';

-- Split
UPDATE outbox.outbox_message_state SET next_retry_at = clock_timestamp()
WHERE processed_on_utc IS NULL AND failed_permanently_on_utc IS NULL AND next_retry_at > now()
  AND error = 'Type id 42 has no registered type or route in this process.';
```

The retry worker reads due rows every `RetryPollInterval` (one second by default). The `UPDATE` waits for rows a dispatcher
holds at that moment; it changes only the due time, so it is safe while the workers run.

If the cause will last, for example because no version will know the type again, set the rows aside as dead letters, so that
they are no longer read every few minutes. Here for type id 42:

```sql
-- SingleTable
UPDATE outbox.outbox_messages
SET failed_permanently_on_utc = clock_timestamp(), next_retry_at = NULL, error = 'set aside by hand'
WHERE type_id = 42 AND processed_on_utc IS NULL AND failed_permanently_on_utc IS NULL;

-- Split
UPDATE outbox.outbox_message_state s
SET failed_permanently_on_utc = clock_timestamp(), next_retry_at = NULL, error = 'set aside by hand'
FROM outbox.outbox_message_records r
WHERE r.id = s.id AND r.type_id = 42 AND s.processed_on_utc IS NULL AND s.failed_permanently_on_utc IS NULL;
```

The statement waits for a batch that is being published. No index covers `type_id`, so it reads the whole table, retained
rows included, and takes a while on a large one. It also takes the deferred rows of that type and those that wait for a
retry. Rows written after it need another run. When the cause is gone, bring the rows back:

```sql
UPDATE outbox.outbox_messages   -- Split: outbox.outbox_message_state
SET failed_permanently_on_utc = NULL, error = NULL, retry_count = 0, next_retry_at = clock_timestamp()
WHERE failed_permanently_on_utc IS NOT NULL AND processed_on_utc IS NULL AND error = 'set aside by hand'
  AND id >= outbox.id_upper_bound(statement_timestamp() - interval '30 days');
```

For many rows, bring back about 1,000 at a time (choose them with `LIMIT 1000 FOR NO KEY UPDATE SKIP LOCKED`), because
ordinary retries wait behind all rows that came back before them.

From code, `ReplayManyAsync` with `ErrorContains = "set aside by hand"` does the same without SQL, at most 1,000 rows a run, and
`CountDeadLettersAsync` counts them first ([guide](guide.md#sending-many-dead-letters-again)). It starts with one attempt spent, so a row
whose destination is still missing becomes a dead letter again after its attempts, instead of being put off.

The error text keeps them apart from messages that failed by themselves. `ReplayAsync` brings back one id, but in front of
new messages. Bring them back before `FailedRetentionDuration` (30 days by default) ends, because cleanup deletes dead
letters after that. The last line leaves out rows that are older than your `ReplayWindow` (30 days by default), because a
consumer may have deleted their markers; they stay dead letters. They go out through the retry lane, beside new messages. Until you bring them back,
`outbox.dead_letters` counts them. If the destination is still missing, most of these rows are put off by up to 15 minutes
each time and do not become dead letters. So look at `outbox.messages_deferred` afterwards. `OutboxLayoutContractTests` runs
a copy of these statements in both layouts; change both together.

## 4. Per-statement cost with pg_stat_statements

Offered by RDS, Aurora, Azure Flexible Server, Cloud SQL and Neon, and enabled by default on Supabase. It needs `shared_preload_libraries`, and reading other users' query text needs `pg_read_all_stats`.

```sql
SELECT calls, round(mean_exec_time::numeric, 2) AS mean_ms, rows,
       shared_blks_dirtied, wal_records, wal_fpi, wal_bytes, left(query, 100) AS query
FROM pg_stat_statements
WHERE query ILIKE '%outbox.%'
ORDER BY total_exec_time DESC;
```

The claim, retry claim, completion, retry update and cleanup each appear as one entry, whatever the batch size. WAL written by VACUUM is not charged to any statement. On Neon the statistics reset when the compute suspends.

## 5. Bloat with pgstattuple

```sql
SELECT * FROM pgstattuple('outbox.outbox_messages');
SELECT * FROM pgstatindex('outbox."IX_outbox_messages_fresh"');
SELECT * FROM pgstatindex('outbox."IX_outbox_messages_due"');
```

Under Split, run the same on `outbox.outbox_message_state` and `IX_outbox_message_state_*`, and `pgstattuple` on the records table's TOAST relation (`SELECT reltoastrelid::regclass FROM pg_class WHERE oid = 'outbox.outbox_message_records'::regclass`) for payload bloat. Each call reads every page of the relation, so run it by hand, never on a schedule against a large bloated table.

## 6. Slow plans with auto_explain

Available on RDS, Aurora, Azure (through `shared_preload_libraries`) and Cloud SQL (`cloudsql.enable_auto_explain`). Not available on Neon. For the claim, check that the plan uses `IX_outbox_messages_fresh` or `IX_outbox_messages_due`. A plan that walks the table instead usually means stale statistics or heavy bloat. To read a JSON plan, use [pev2](https://github.com/dalibo/pev2) offline as one HTML file rather than pasting it into a public site.

## 7. Removing bloat after an incident

Only after the cause has gone (a stalled broker, a stuck transaction):

1. Confirm the bloat with pgstattuple (section 5).
2. If only indexes are bloated: `REINDEX INDEX CONCURRENTLY outbox."IX_outbox_messages_fresh";` and the same for the others.
3. If the table itself is bloated: [pg_repack](https://github.com/reorg/pg_repack) (RDS, Aurora, Azure, Cloud SQL, Supabase) or [pg_squeeze](https://github.com/cybertec-postgresql/pg_squeeze) (Cloud SQL, Azure). Both need about twice the table's disk space while they run.

Bloat comes back if the cause in section 1 is still there.

## 8. Things not to do on the outbox tables

- Do not add triggers, incrementally maintained views (pg_ivm) or other trigger-kept counters to `outbox_messages`. Every insert and update pays for them. With pg_ivm, measured insert throughput fell from 4,158 to 275 per second with 16 writers.
- Do not follow automatic index advisors (dexter, pg_qualstats) for these tables. They suggest full indexes on `processed_on_utc` or `next_retry_at`, columns that every completion or retry writes. Such indexes add write cost to every completion and retry, and the advisors cannot see the partial indexes the claims rely on.
- Do not shard `outbox_messages` with Citus. Keep it local, or co-located with the business tables it is written with. Citus allows `FOR UPDATE` only in single-shard queries.
