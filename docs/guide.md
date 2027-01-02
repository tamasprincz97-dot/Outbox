# Princz.Outbox user guide

The full reference: packages, guarantees, options, transports and their limits. Start with the [README](../README.md) for the overview.

## Packages

The library is sixteen packages, named by what they do and then by the technology. A host references the ones it uses. They are built and versioned together, so upgrade them together.

| Package | Holds | Brings |
|---|---|---|
| `Princz.Outbox.Abstractions` | The event interfaces and ids (`IOutboxEvent`, `OutboxEvent`, `OutboxMessageIds`) and the contracts a storage, publisher, serializer or inbox repository implements (`IOutboxStore`, `IOutboxPublisher`, `IOutboxSerializer`, `IOutboxUnitOfWorkProvider`, `IInboxRepository`) | the ULID package only |
| `Princz.Outbox` | The dispatcher, the hosted services, options, telemetry, the type registry, the System.Text.Json serializer and the transport-neutral inbox processor (`InboxProcessor`, `InboxConsumerId`) | no database and no broker client |
| `Princz.Outbox.Persistence.Npgsql` | `AddNpgsqlOutboxServices`, `AddNpgsqlInboxServices`, the Npgsql stores and writers, retention, partitioning, LISTEN/NOTIFY and the WAL watcher, `outbox.sql` and `outbox-split.sql` | Npgsql |
| `Princz.Outbox.Persistence.EFCore` | `AddOutboxServices<TContext>`, `AddInboxServices`, `OutboxDbContext`, the mappings and migrations, the SaveChanges interceptor. PostgreSQL only | EF Core, the Npgsql EF provider and `Princz.Outbox.Persistence.Npgsql` |
| `Princz.Outbox.Transport.RabbitMq` | `AddRabbitMqOutboxPublisher`, `RabbitMqOutboxPublisher` (AMQP 0.9.1) | RabbitMQ.Client |
| `Princz.Outbox.Transport.Wolverine` | `WolverineOutboxPublisher` | WolverineFx.RabbitMQ |
| `Princz.Outbox.Inbox.Wolverine` | `UseHandlerInbox<TContext>`: the inbox around Wolverine handlers ([Wolverine handlers](#wolverine-handlers)) | WolverineFx.EntityFrameworkCore and `Princz.Outbox.Persistence.EFCore`, no broker client |
| `Princz.Outbox.Transport.RabbitMqAmqp10` | `RabbitMqAmqp10OutboxPublisher` (AMQP 1.0) | RabbitMQ.AMQP.Client |
| `Princz.Outbox.Transport.MassTransit` | `AddMassTransitOutboxPublisher`, `MassTransitOutboxPublisher`, `InboxConsumer<T>` (a wrapper over `InboxProcessor`) | MassTransit 8 (`[8.3.6, 9.0)`; v9 needs a paid licence, and `OutboxWireFormats` reaches v9 consumers without this package) |
| `Princz.Outbox.Transport.Kafka` | `KafkaOutboxPublisher` | Confluent.Kafka (librdkafka, a native library) |
| `Princz.Outbox.Transport.KafkaDekaf` | `KafkaDekafOutboxPublisher`, the same records through a Kafka client written in C# | Dekaf |
| `Princz.Outbox.Transport.Nats` | `NatsOutboxPublisher` | NATS.Client.JetStream |
| `Princz.Outbox.Serialization.MemoryPack` | `AddMemoryPackSerializer` | MemoryPack |
| `Princz.Outbox.Serialization.MessagePack` | `AddRabbitMqOutboxSerializer`, `AddMessagePackOutboxSerializer` | MessagePack |
| `Princz.Outbox.Compression.Zstd` | `AddZstdDictionaryOutboxSerializer` | ZstdSharp |
| `Princz.Outbox.Diagnostics.HealthChecks` | `AddOutboxChecks`: backlog, broker and worker health checks ([Health checks](#health-checks)) | Microsoft.Extensions.Diagnostics.HealthChecks |

A namespace is its package's name. The two exceptions are `Princz.Outbox.Abstractions` and `Princz.Outbox`, which share the namespace `Princz.Outbox`, and the EF migrations, which are in `Princz.Outbox.Persistence.EFCore.Migrations`. A typical host imports `Princz.Outbox` plus one namespace per package it uses, for example `Princz.Outbox.Persistence.Npgsql` and `Princz.Outbox.Transport.RabbitMq`. An assembly that only declares events references `Princz.Outbox.Abstractions` alone.

Register a publisher yourself: the dispatcher has no default one. Call `AddMassTransitOutboxPublisher()` or `AddRabbitMqOutboxPublisher(connect, configure)`, or register a `RabbitMqOutboxPublisher` or your own `IOutboxPublisher` as a singleton. Without one, a host whose service provider is validated on build (`ValidateOnBuild`, the default in Development) fails at startup with an error that names `IOutboxPublisher`. Any other host starts, dispatches nothing, and its workers log that error and try again.

## Projects

- The sixteen package projects above, each in a folder named after its package
- `Princz.Outbox.Test` — integration tests (Testcontainers: PostgreSQL, RabbitMQ, Kafka, NATS)
- `Princz.Outbox.Benchmark` — BenchmarkDotNet benchmarks
- [`samples/`](../samples/README.md) — four apps covering the library end to end: an orders API (EF interceptor and unit of work, dead-letter replay), a dispatcher worker (RabbitMQ, LISTEN/NOTIFY), a billing service (Npgsql writers, Split layout, partitioning, codecs, WAL watcher, MassTransit publisher, Npgsql inbox) and a shipping consumer (EF inbox), with a compose file and an end-to-end smoke script; built by `samples/Samples.sln`

## Build

```bash
dotnet build Princz.Outbox.sln
dotnet test Princz.Outbox.sln
```

## Message ids

Every event carries one id from start to finish: `IOutboxEvent.OutboxMessageId` is the
outbox row id, the transport message id (AMQP `message_id`, and MassTransit's `MessageId`)
and the inbox deduplication key. Give each event a new id when you create it, for example
with `Guid.CreateVersion7()`, which also keeps the primary-key index in time order. Writers
and the inbox (`InboxProcessor`, and so `InboxConsumer`) reject `Guid.Empty`, because an unset id would make every later message
look like a duplicate of the first. Adding the same event twice fails the transaction on the
primary key. `OutboxMessageIds.New()` makes a ULID, which is time-ordered too and works equally well. Only the
injectable `IOutboxMessageIdGenerator`, its generator classes and the writer constructors that took one were removed.

### A message id from outside

A message without `IOutboxEvent` can carry a second id, one that somebody outside expects: the id of a request, or the
message id of the system that you replace. Pass it in the options of the publishing calls:

```csharp
await outbox.For(connection, transaction).InsertAsync(message, options: new() { MessageId = requestId }, ct);
outbox.For(db).Stage(message, options: new() { MessageId = requestId });
await standalone.PublishInNewTransactionAsync(message, options: new() { MessageId = requestId }, ct);
```

- **What it changes.** Consumers see the outside id as the message id, on every transport, and it is their inbox key.
  Everything inside the outbox keeps the event id: the row, the order, the retries, the age and replay. The call returns
  the event id.
- **What it does not change.** The times on the wire (`timestamp`, `creation-time`, `sentTime`) are the time of the row. A
  message without an outside id goes out byte for byte as before.
- **Any id but `Guid.Empty` is allowed,** also a random one. An `IOutboxEvent` has one id everywhere, so the call refuses a
  `MessageId` for it.
- **The library does not look for repeats.** Two messages with the same outside id are both sent, and a consumer with an
  inbox handles the first one only. That is the purpose when the id recognises a repeated request.
- **Give no outside id when nobody needs one.** Random ids are spread over the whole index of the inbox table, which costs
  the consumer more WAL than ids in time order. When you make the id yourself, use `Guid.CreateVersion7()`. Never replace an
  id that recognises repeats only to get a better order.
- **In a consumer without MassTransit** use the call that takes the sent time, because the outside id can hold no time or a
  wrong one ([Consumers on other transports](#consumers-on-other-transports)).
- **NATS** carries it in a header of its own, `message-id` (`NatsOutboxHeaders.OutsideMessageId`), and only when there is
  one. `Nats-Msg-Id` stays the event id, because JetStream drops a second message with the same one. A consumer takes
  `message-id` when it is there and `Nats-Msg-Id` otherwise. A consumer that reads only `Nats-Msg-Id` sees the event id, so
  change the consumers before the producers.
- **RabbitMQ (AMQP 0.9.1)** also gets the header `MT-Outbox-Seq`, a number of the sending channel. The publisher uses it to
  recognise a message that the broker returns. Consumers ignore it.

The id is stored in the column `metadata` of the row, as text, for example
`{"v":1,"messageId":"5f2f3c1e-8c0a-4f0e-9a53-0d6a3e1f7b11"}`; it is NULL for every other message. The names in it belong to
the library. Every dispatcher must run a version that knows the column before a producer uses outside ids
([Upgrading the database](performance/release-notes.md#upgrading-the-database)).
Services that share one database each need [a schema of their own](#several-services-in-one-database).

### Message headers

The same options carry headers for the consumer and a correlation id:

```csharp
await outbox.For(connection, transaction).InsertAsync(message, options: new()
{
    CorrelationId = orderId,
    Headers = new Dictionary<string, object> { ["tenant"] = "north", ["attempt"] = 1L },
}, ct);
```

- **Values** are `string`, `long`, `double`, `bool`, `Guid` or `DateTimeOffset`. The last two travel as text, and `bool` as the text
  `True` or `False` outside a MassTransit envelope. Any other type (an `int` too), null, NaN, infinity and text with U+0000 are
  refused at the call. So are more than 32 KiB of headers together: all properties of a RabbitMQ message must fit into one frame.
- **Names** have 1 to 255 bytes in UTF-8 and no control character. Names that differ only in case are one header, and the last
  value counts. The names of the library, the frameworks and the broker are refused, for example `MT-...`, `Nats-...`, `type`,
  `id`, `message-id` and `traceparent`.
- **What the outbox cannot send** is refused too: a request id, a response or fault address and an expiry. A signature over the
  whole MassTransit envelope is not supported, and the library cannot notice one, because the envelope is written only at the
  dispatch. Sign the body bytes instead.
- **Every transport sends the headers or reports the message as `Failed`.** NATS cannot carry a name with a space, a colon or a
  letter outside ASCII, nor a value with a line break or with a space at its start or end. It carries a value with letters outside
  ASCII only when the connection sets `HeaderEncoding` to UTF-8.
- **A repeated `PublishInNewTransactionAsync`** with the same `EventId` compares the headers too, in whatever order they were given.

Headers are stored in the column `metadata` with version 2. Every dispatcher must know that version before the first such message
([Upgrading the database](performance/release-notes.md#upgrading-the-database)).

### Send to one queue

A message normally goes to everyone who subscribes to its type. A command for one receiver names its queue instead:

```csharp
// At the start, in every process that writes or dispatches such a message:
OutboxQueues.Add("payment.take-payment");

await outbox.For(connection, transaction).InsertAsync(new TakePayment(orderId), options: new() { Queue = "payment.take-payment" }, ct);
```

- **Only names given to `OutboxQueues.Add`** can be used. Any other is refused at the call, before anything is stored, so a wrong name
  cannot leave a message without a receiver. A name has 1 to 255 bytes in UTF-8, no control character, and does not begin with `amq.`.
- **Only that queue gets it.** The message goes through the default exchange with the same body and headers as a published one, so a handler of
  that queue reads it as usual. No binding is needed, and the exchange of the type gets nothing.
- **A queue that does not exist** loses nothing, also for a type with `AllowNoSubscribers`: the message waits and is tried again. It is a
  missing destination, so it costs an attempt when other messages of its batch were published
  ([Rows that cannot be sent](monitoring.md#rows-that-cannot-be-sent)) and can become a dead letter when the queue never comes.
- **Transports:** the RabbitMQ publishers over AMQP 0.9.1. With any other publisher the row waits, costs no attempt and is counted in
  `outbox.unknown_type`. The host warns at startup if queue names are registered in the process but its publisher lacks this capability.
  Deferrals also warn once for each of the first 256 unsupported queue names. The row is never sent to the subscribers. A publisher of your own declares `SendsToQueues` and reads
  `OutboxStoredMessage.ReadQueue()`.
- **With `DestinationTimeout`** each queue is a destination of its own. `DestinationForType` is not asked for such a message.
- **Scheduled messages** and `PublishInNewTransactionAsync` take the option too. A repeated call that names another queue is another message and fails.
- **In a handler of `Princz.Messaging`** (not published yet) write `context.Send(message, "payment.take-payment")`, and name the queue in
  `AddMessaging` with `m.SendsTo("payment.take-payment")`.

The name is stored in the column `metadata` with version 3. **Deploy the dispatchers first:** they must know this version and the name.
A dispatcher that knows only version 2, or not the name, leaves the row waiting. Version 0.2.0 does not read the column and sends the message to the
subscribers ([Upgrading the database](performance/release-notes.md#upgrading-the-database)).

## Register message types

Every event type needs a stable integer id, stored in each row. Register each type once at startup, in every process
that produces or dispatches it, before the first write or dispatch:

```csharp
MessageTypeHelper.Add(1, typeof(ProductAdded));
MessageTypeHelper.Add(2, typeof(ProductRemoved));
```

The library never registers types itself: writing an unregistered type throws. Pass each event as its concrete type: since
0.2.0 an event passed as a base class or an interface throws `ArgumentException`. Never reuse or change an id while rows
of it may still exist. EF writers can register them with `AddOutboxWriter(o => o.AddType<ProductAdded>(1))` (see
[Durable processing](#durable-processing)), which calls `MessageTypeHelper.Add`. `outbox.For(db).Stage(message)` takes the
runtime type and any registered type ([Staging an event on an EF Core context](#staging-an-event-on-an-ef-core-context)).

## Guarantees, ordering, tracing and correlation

- **At-least-once, never exactly-once.** A message is published, then its outcome is saved; a crash or a lost reply in between publishes it again. Deduplicate in the consumer with the inbox (the message id is the key).
- **Failover to an asynchronous standby** can lose the last commits. A lost producer transaction takes the outbox row and its business writes with it, even if the message already reached the broker. A lost consumer transaction takes the inbox marker and the handler's database writes with it, even if the broker already acknowledged the delivery. To protect confirmed commits, use synchronous replication with `synchronous_commit=on` or `remote_apply` for the business transactions and promote a standby that has flushed those commits. If consumer writes were lost, reconcile the affected messages and resend them with their original IDs. `ReplayAsync` handles dead letters. With `MarkProcessed`, an operator can send retained published rows again with the statements in [Sending published events again](#sending-published-events-again). Messages other consumers already processed are delivered again. Lost producer rows require reconciliation with the source of the business data. [PostgreSQL synchronous replication](https://www.postgresql.org/docs/17/warm-standby.html#SYNCHRONOUS-REPLICATION).
- **No per-entity ordering.** Batches publish concurrently and retries go to a separate lane, so two events of one
  aggregate can arrive in either order. Put an aggregate version in the event. The consumer may discard a stale one only
  when each event carries the full state. An event that says what changed, such as a stock decrement, must be applied
  exactly once. Decrements may arrive in any order. Changes whose order matters, such as "set" and "add", need more, for
  example a sequence number and a wait for the missing one.
- **Producer clocks.** The id carries the enqueue time, so a producer whose clock runs ahead has its messages claimed later under a backlog, shifts the oldest-pending gauge and the age histogram, and (with partitioning) lands in a later range. Writers reject an id that is ahead of their own clock by more than `MaxIdClockSkew` (default 1 minute), which bounds the effects of ids that come from another machine; a machine whose own clock is wrong writes ids by that clock and passes the check, so only time synchronisation bounds its effects. A writer reads the clock once per unit of work and accepts later ids up to that reading plus the skew, so a clock stepped backwards during a unit still admits ids by the size of the step; with `MaxIdAge` set, every id reads the clock.
- **Run the dispatcher as its own deployment** when API replicas scale independently: call `AddOutboxProcessorBackgroundService()` only in the dispatcher's host, so scaling the API does not multiply claim queries and broker channels. A commit then cannot wake the dispatcher in-process, so it waits for its poll (`PollInterval`, default 5 s, sub-second allowed) unless you opt in to LISTEN/NOTIFY: call `AddOutboxListenNotify(listenDataSource)` in the dispatcher (one held LISTEN connection, reconnected with backoff while the poll carries on) and in the producers. After each commit the producers' writers signal the notifier, which sends `NOTIFY` on a pooled connection of `listenDataSource`, outside the producer's transaction: one NOTIFY covers every commit since the previous one. The EF writers, built by hand, take the notifier themselves: the `notifier` argument of `EFCoreOutboxUnitOfWorkProvider` and `OutboxSaveChangesInterceptor`. The interceptor signals right after a save that EF commits itself, or when a transaction started through the context commits. An enlisted `DbTransaction` committed outside EF gives no signal, so its messages wait for the poll. In a `TransactionScope`, or a System.Transactions transaction the context was enlisted in, the signal comes once, when that transaction has ended without a rollback, also when the answer of its commit was lost or when the save was awaited by a blocking wait in a scope without async flow (experiment E7: p50 2.5 s with the 5 s poll, 4.5 ms with NOTIFY). The notifier's loops start without the caller's context, so they never join the caller's `TransactionScope`.
- **LISTEN/NOTIFY has costs.** The NOTIFY is sent after the commit and not inside it, because PostgreSQL takes one cluster-wide lock at the commit of each notifying transaction, so producers that notify in their own transaction commit one at a time (experiment E13: 100 producers committing as fast as they can fell from 13,820 to 1,119 commits/s with NOTIFY in their transaction, and their median commit time rose from 6.5 ms to 79 ms; with the notifier's NOTIFY after the commit their rate could not be told apart from the rate with no wake-up path). What it costs instead: the dispatcher wakes about 0.7 ms after the commit returns, the notifier runs one short transaction per burst of commits (about one NOTIFY per 20 commits at 13,000 commits/s) on a pooled connection of `listenDataSource`, and a process that stops between its commit and its NOTIFY leaves those messages to the poll. A listening session that stays in a long transaction lets the notification queue grow until NOTIFY fails (logged; the poll delivers), and LISTEN does not work through PgBouncer in transaction mode (the poll still delivers). Skip it when `PollInterval` is fast enough.
- **WAL watcher (optional).** `AddOutboxWalWatcher(connectionString)` in the dispatcher wakes it from PostgreSQL's write-ahead log: one logical replication connection receives each commit that inserted outbox rows. The producers send nothing and need no change, so their commits take no notification lock (E13: 12,702 commits/s against 13,820 with no wake-up path, on one machine that also ran the load; the dispatcher wakes about 0.1 ms after the commit returns, against about 0.7 ms with NOTIFY). The watcher only signals: the dispatcher still claims rows with its usual query and keeps polling, so nothing is published from the log and a missed signal costs latency only. Its replication slot is temporary, so a stopped dispatcher never makes the server keep WAL. It needs `wal_level = logical` (a server restart), a role with `REPLICATION`, a direct connection (a transaction pooler cannot carry replication), and one replication slot and one WAL sender per dispatcher instance; the server decodes all of the database's WAL for each watcher, so its cost follows the total write volume. Creating the slot waits for the transactions open at that moment, so a long transaction delays the first connect (the poll carries on). The publication (`outbox_wal`, inserts only) is created on the first connect when the role owns the outbox table; otherwise create it beforehand on `outbox.outbox_messages` (`outbox.outbox_message_state` under Split). Remove the call to turn the watcher off; the publication stays behind, so drop it (`DROP PUBLICATION outbox_wal`) when you stop using the watcher. Point the connection string at the primary: the watcher is tested only there, and a standby can decode the log only from PostgreSQL 16. Details: [docs/performance/experiments-2026-11-10-e13.md](performance/experiments-2026-11-10-e13.md).
- **Tracing.** A message enqueued under a recorded `Activity` stores its W3C traceparent (55 bytes; NULL and free otherwise) and the RabbitMQ publisher forwards it as the `traceparent` header, so the consumer continues the producer's trace. `MassTransitOutboxPublisher` forwards it the way a MassTransit consumer reads it (`MT-Activity-Id`), also when the host listens to MassTransit's activity source. The dispatcher's `outbox.dispatch` span (ActivitySource `Princz.Outbox`) links them.
- **Client tracing.** If the host listens to the `RabbitMQ.Client.*` activity sources, the client injects its own publish span into the `traceparent` header and the producer's stored value is lost. Set a no-output propagator on the outbox's connection to keep it:
  `factory.TracingOptions = new ConnectionTracingOptions { Propagator = DistributedContextPropagator.CreateNoOutputPropagator() };`
  The client's spans are still recorded. The source `RabbitMQ.Client.Connection` (new in RabbitMQ.Client 7.3) emits one `connection attempt` span per reconnect, which shows a broker outage in a trace.
- **Correlation.** An event implementing `IOutboxCorrelated` stores its `CorrelationId`, sent as the AMQP `correlation-id` (and MassTransit's `CorrelationId`). Use it for a business key that must survive trace sampling; leave it null otherwise.
- **Storage layout.** `SingleTable` (default, one `outbox_messages` table) or `Split` (immutable `outbox_message_records` plus a narrow, mutable `outbox_message_state`, so completions and retries rewrite only the state row) is fixed when the database is created (`outbox.sql` or `outbox-split.sql`, or the `OutboxDbContext` / `OutboxSplitDbContext` migrations); there is no conversion, so a different layout means a new database. Select Split with `AddOutboxStorageLayout(OutboxStorageLayout.Split)` on the Npgsql path; the EF path reads it from the context. SingleTable stays the default: in experiment E12 Split wrote about 22% less WAL at a mixed payload profile, short of the 25% needed to switch, but 32-36% less at 1-4 KiB payloads, where Split is recommended ([results](performance/experiments-2026-11-10-e12.md)). Under Split, raw SQL against `outbox_messages` breaks and EF's `ExecuteDelete` is not supported on the split entity. Optional id-range partitioning (`OutboxPartitioning.EnableSql` on a new database, plus `AddOutboxPartitioning()`) lets retention drop whole partitions. See [docs/storage-layouts.md](storage-layouts.md).

### Sending published events again

After an incident an operator may have to send messages again that the outbox has already published: the broker lost
messages it had accepted, or a consumer's database lost its last commits. The statements below put such rows back into
the dispatch queue. They work only while the rows exist. Under `OutboxCompletion.MarkProcessed` (the default) a published
row stays until `ProcessedRetentionDuration` (7 days by default) has passed. Under `DeleteMessage` the row is deleted when
it is published, so there is nothing to send again. Under `DeleteInline` only rows with a stored payload larger than
about 2,000 bytes are kept. A message whose row is gone has to be rebuilt from the business data.

The statements choose messages by the time in their id, which is the time the producer created the event, not the time
it was published. `id >= outbox.id_upper_bound(from) AND id < outbox.id_upper_bound(to)` selects the events created from
`from` up to, but not including, `to`. It is a range of the primary key, so the statement reads only that range, and on
partitioned tables only the partitions in it. They take only published rows (`processed_on_utc` set) that are not
dead-lettered; dead letters have `ReplayAsync` and [`ReplayManyAsync`](#sending-many-dead-letters-again). The type filter is optional.

When the broker lost messages, the loss is bounded by the time they were published, not the time they were created: a
backlog sent after an outage, and retries, carry older ids. Set `from` at or before the creation time of the oldest
message published during the incident, which this returns (under Split read `outbox.outbox_message_state`):
`SELECT min(outbox.message_time(id)) FROM outbox.outbox_messages WHERE processed_on_utc >= '<incident start>' AND processed_on_utc < '<incident end>';`.
In that query use an incident end later than the real one by `PublishBatchTimeout` plus a minute, because
`processed_on_utc` is written when the batch is saved, after the publish. That query reads every retained row, so run
it once. The wider window also sends again messages that were published before the incident; consumers with an inbox
skip those whose marker they still have.

When a consumer lost its commits, the loss is bounded by the time it handled the messages, which the outbox does not
record. Set `from` to the start of the loss minus the longest time a message took from its creation to the end of its
handler around then (`inbox.message_age_at_handler` plus `inbox.handler_duration`; the highest bucket limit of the first
is 1,800 s; count hours if the outbox or the consumer had a backlog). In both cases set `to` some minutes after the end
of the incident, because the id carries the producer's clock, which may run ahead. Choose the window too wide rather
than too narrow: a consumer with an inbox skips what it still has, but a message outside the window stays lost, and the
dry run does not count it.

Set the values once in psql, before the first run:

```sql
\set from '2026-12-24 09:00:00+00'
\set to '2026-12-24 10:00:00+00'
\set types '{1,2}'
SELECT clock_timestamp() AS started \gset
```

`started` is the moment you begin. Begin no earlier than the end of the incident plus `PublishBatchTimeout` and a
minute, because a message published before `started` can still be saved after it and would then be left out. Each run
changes only rows whose `processed_on_utc` is before it. A row of an earlier run is either still waiting
(`processed_on_utc` is empty) or published again with a `processed_on_utc` later than `started`, so the next run does
not take it again. Without this condition the runs would keep finding the rows they have just sent and never end. Do not
set `started` again between runs.

Each run changes at most 1,000 rows, the lowest ids first, and commits on its own. Repeat it until psql reports
`UPDATE 0`: ending the statement with `\watch 1` instead of `;` runs it every second until you stop it with Ctrl+C.
Then run the dry run once more; it must return 0. It takes no locks, so it also counts a row that a run passed over
because cleanup or another session held it. While it is above 0, run the statement again. When the dry run returns 0,
no row is left to put back. Some rows may be sent already and others still wait: `retries_due` and `retries_waiting` in the
[monitoring](monitoring.md) queries count those that wait, together with other retries, and `dead_letters` those that
failed for good. Zero does not show that every row was put back, because a row that cleanup deleted before a run reached it
is not counted. So write down the number of the dry run before the first run and compare it with the sum of the `UPDATE`
counts. If the sum is lower, rebuild the missing messages from the business data. Stop the cleanup service first when the
window is almost as old as `ProcessedRetentionDuration`.
Every run starts again at `from` and passes over the rows already sent again, so runs get slower as the resend
advances; for a large resend, use several short windows one after another with the same `started`. The row lock
skips rows that cleanup holds at the same moment instead of waiting for it. A run sets `processed_on_utc`, `error`
and `retry_count` back and `next_retry_at` to the current time. The rows then go out through
the retry lane, one batch at a time beside the fresh lane, so events written after the resend are not held up behind
them. Without `next_retry_at` the rows would go back into the fresh lane with the lowest ids, and every new event would
wait until all of them were sent. To send every type, leave out the line with `:'types'` in both statements.
The line with `interval '30 days'` leaves out events that are older than that, because a consumer may have deleted their
markers and would run their effects again. Put your `ReplayWindow` there. Make it no longer than the shortest
`InboxRetentionDuration` of the consumers, less two days.

SingleTable layout:

```sql
-- Dry run: the number of rows the runs will change.
SELECT count(*) FROM outbox.outbox_messages
WHERE id >= outbox.id_upper_bound(:'from') AND id < outbox.id_upper_bound(:'to')
  AND id >= outbox.id_upper_bound(statement_timestamp() - interval '30 days')
  AND processed_on_utc IS NOT NULL AND processed_on_utc < :'started'
  AND type_id = ANY (:'types'::integer[])
  AND failed_permanently_on_utc IS NULL;

-- One run. Repeat until it reports UPDATE 0 and the dry run returns 0.
WITH picked AS MATERIALIZED (
    SELECT id FROM outbox.outbox_messages
    WHERE id >= outbox.id_upper_bound(:'from') AND id < outbox.id_upper_bound(:'to')
      AND id >= outbox.id_upper_bound(statement_timestamp() - interval '30 days')
      AND processed_on_utc IS NOT NULL AND processed_on_utc < :'started'
      AND failed_permanently_on_utc IS NULL
      AND type_id = ANY (:'types'::integer[])
    ORDER BY id LIMIT 1000
    FOR NO KEY UPDATE SKIP LOCKED)
UPDATE outbox.outbox_messages m
SET processed_on_utc = NULL, retry_count = 0, error = NULL, next_retry_at = clock_timestamp()
FROM picked
WHERE m.id = picked.id AND m.id >= outbox.id_upper_bound(:'from') AND m.id < outbox.id_upper_bound(:'to');
```

Split layout (the type is in `outbox.outbox_message_records`):

```sql
-- Dry run: the number of rows the runs will change.
SELECT count(*) FROM outbox.outbox_message_state s
WHERE s.id >= outbox.id_upper_bound(:'from') AND s.id < outbox.id_upper_bound(:'to')
  AND s.id >= outbox.id_upper_bound(statement_timestamp() - interval '30 days')
  AND s.processed_on_utc IS NOT NULL AND s.processed_on_utc < :'started'
  AND EXISTS (SELECT FROM outbox.outbox_message_records r WHERE r.id = s.id AND r.id >= outbox.id_upper_bound(:'from') AND r.id < outbox.id_upper_bound(:'to') AND r.type_id = ANY (:'types'::integer[]))
  AND s.failed_permanently_on_utc IS NULL;

-- One run. Repeat until it reports UPDATE 0 and the dry run returns 0.
WITH picked AS MATERIALIZED (
    SELECT s.id FROM outbox.outbox_message_state s
    WHERE s.id >= outbox.id_upper_bound(:'from') AND s.id < outbox.id_upper_bound(:'to')
      AND s.id >= outbox.id_upper_bound(statement_timestamp() - interval '30 days')
      AND s.processed_on_utc IS NOT NULL AND s.processed_on_utc < :'started'
      AND s.failed_permanently_on_utc IS NULL
      AND EXISTS (SELECT FROM outbox.outbox_message_records r WHERE r.id = s.id AND r.id >= outbox.id_upper_bound(:'from') AND r.id < outbox.id_upper_bound(:'to') AND r.type_id = ANY (:'types'::integer[]))
    ORDER BY s.id LIMIT 1000
    FOR NO KEY UPDATE SKIP LOCKED)
UPDATE outbox.outbox_message_state m
SET processed_on_utc = NULL, retry_count = 0, error = NULL, next_retry_at = clock_timestamp()
FROM picked
WHERE m.id = picked.id AND m.id >= outbox.id_upper_bound(:'from') AND m.id < outbox.id_upper_bound(:'to');
```

Before you start, know what it does:

- **Every consumer gets the messages again**, not only the one that lost them. A consumer with an inbox skips the messages
  whose marker it still has, which it keeps for `InboxRetentionDuration`. A consumer that lost its markers together with
  its data processes the messages again, which is the purpose. If a marker survived but its effect did not (the handler
  writes to another system, or the business tables were restored without `outbox.inbox_messages`), the consumer skips
  the message: delete that consumer's markers for the lost messages first. A consumer without an inbox processes every
  message twice. With the NATS publisher, JetStream drops a message sent again within the stream's `duplicate_window`
  (the row id is its `Nats-Msg-Id`), and the outbox still records it as published, so nothing is delivered: wait until
  that window has passed since the first publish, or shorten it first.
- **Run it while the broker is healthy.** A run gives each row all its attempts again. Until a `Failed` result spends the
  first of them, a resent row that meets a publish timeout, another `Unavailable` result or a missing destination spends
  none: it is put off by its age, at most fifteen minutes. During an outage of this process's fresh lane an `Unavailable`
  row is only released. After that first attempt it is an ordinary retry, and it is dead-lettered after `MaxAttempts` (the
  length of `RetryIntervals`).
- **Real retries wait.** The resent rows are due at once, so retries that fall due during the resend wait behind them in
  the retry lane. `outbox.oldest_pending_age` includes the due resent rows and reports the age of their creation time,
  which can be hours or days, so an alert on it can fire until they are sent. For the same reason
  `outbox.message_age_at_publish` and the consumers' `inbox.message_age_at_handler` record the resent messages with
  their old age, often above the highest bucket limit (1,800 s), so their high percentiles and latency alerts jump
  although new events are on time ([monitoring](monitoring.md)).
- **Commit each run on its own**, as psql does by default; one transaction around all runs would hold every row lock until
  its end, and none of these rows would be sent before it. With `synchronous_commit = on` (the default) a run that has
  returned is on disk; with `off`, a crash right after it can undo it. The dry run shows what is left.
- The statements were tested with PostgreSQL 17 in both layouts, on plain and partitioned tables.

### Sending many dead letters again

`IOutboxStore.ReplayAsync(id)` sends one dead letter again. For many, describe them with an `OutboxDeadLetterFilter`: the
time of the failure (`FailedFrom`, `FailedBefore`), the type id and a part of the error text. `GetDeadLettersAsync` lists the
oldest dead letters with these values. `CountDeadLettersAsync` is the dry run and `ReplayManyAsync` is one run, which takes at
most 1,000 rows, the oldest failure first:

```csharp
var letters = new OutboxDeadLetterFilter { FailedBefore = DateTime.UtcNow, TypeId = 42, ErrorContains = "timeout" };
var count = await store.CountDeadLettersAsync(letters, ct);
// Look at count.Replayable, count.TooOld and count.AttemptsLeft before you go on.
while (count.Replayable > 0)
{
    if (!count.RetriesDue) await store.ReplayManyAsync(letters, ct);
    await Task.Delay(TimeSpan.FromSeconds(1), ct);
    count = await store.CountDeadLettersAsync(letters, ct);
}
```

- **Set `FailedBefore` once, before the first run.** A message that fails again during the job has a later failure time, so the
  job does not take it again. With a new time in each run it would be sent without end. Write the value down: a stopped job goes
  on with the same filter. `ReplayManyAsync` refuses a time in the future. PostgreSQL writes the failure times, so when the clock of
  your process runs ahead of it, a message that fails again within that difference is taken again. If you do not trust the clocks,
  use an earlier time, or the result of `SELECT now()`.
- **Split a very large job by time.** Each dry run reads every letter of the filter, so with hundreds of thousands of them the loop
  above reads far more than it sends. Go through the failure times in parts, for example ten minutes each, with `FailedFrom` and
  `FailedBefore`. All parts end before the start of the job.
- **A run that returns 0 is not the end.** It passes over rows that cleanup or a second operator holds. The dry run takes no locks and
  counts them, so the job is done when it reports `Replayable` 0. That does not show that every letter was sent: cleanup may have deleted
  some. Compare the first `Replayable` with the sum of the runs.
- **Start the next run when `RetriesDue` is false.** The rows go out through the retry lane, one batch at a time beside new
  messages. Ordinary retries that fall due later wait behind them, so several runs in a row hold those up. `RetriesDue` looks at
  every retry, not only at the rows of the last run. So a service that always has retries due holds the job up for as long, and the
  value does not coordinate two operators: run one job at a time for each database.
- **A letter older than `ReplayWindow` stays a dead letter** and is counted in `TooOld`. The age is that of the message, as for
  `ReplayAsync`, and every run looks at it again, so a letter can become too old during the job.
- **A letter starts with one attempt spent** (`retry_count = 1`), unlike with `ReplayAsync`, so that a message whose destination is still
  missing becomes a dead letter again instead of being put off again and again. `AttemptsLeft` is `MaxAttempts` - 1, and
  at least 1, by the `RetryIntervals` of the process that calls it. If the dispatcher runs in another process, configure both
  alike. It is null for a store that you build yourself. Repair the cause first: while the broker hangs, these attempts can be
  used up.
- Each run commits on its own and waits for the disk, also when the data source turns `synchronous_commit` off.
- Consumers get these messages again: what [the previous section](#sending-published-events-again) says about inbox markers
  and message ages holds here too.

## Synchronization context

The library does not use `ConfigureAwait(false)`. It assumes it runs without a
`SynchronizationContext`, as ASP.NET Core, worker services and console hosts do. Don't block
synchronously (`.Result`, `.Wait()`) on its async APIs under a UI or legacy ASP.NET context.

## Durable processing

Register an `IDbContextFactory<TContext>` for a PostgreSQL context implementing
`IOutboxDbContext`, then call `AddOutboxServices<TContext>()`, configure the serializer
and publisher, and call `AddOutboxProcessorBackgroundService()`. Alternatively,
`AddNpgsqlOutboxServices(dataSource)` registers the direct Npgsql writer and store.
The caller owns a supplied data source. Apply the EF migrations before processing;
`Princz.Outbox.Persistence.Npgsql/outbox.sql` (SingleTable) and `Princz.Outbox.Persistence.Npgsql/outbox-split.sql` (Split) are the
idempotent deployment scripts; a test compares them with the migrations. The package `Princz.Outbox.Persistence.Npgsql`
has both in its folder `sql`: after a restore, look in `~/.nuget/packages/princz.outbox.persistence.npgsql/<version>/sql`.
A host that runs the worker refuses to start while a table of its layout is missing, and names the table and the script.
It also refuses while the `metadata` column is missing, and names the ways to add it. A host with only `AddOutboxWriter()`
has no such check: its first event fails with 42703 (`column "metadata" ... does not exist`), and its transaction rolls back.
When the database cannot be reached at the start, the host starts with a warning. The check then runs every 5 s until the
database answers, and a missing table is logged as a critical error; the host goes on, and its worker recovers once the
table exists.
PostgreSQL 14 or later is required, and the tests run against 17. Bring-your-own contexts call
`modelBuilder.AddOutboxEntities(layout)` (the entity no longer carries `[EntityTypeConfiguration]`), need the corresponding model migration in
their own migration assembly, and run `OutboxSchema.PostCreateSql(layout)` once after it. An existing one that upgrades
from 0.2.0 runs `OutboxSchema.MetadataColumnSql(layout)` in place of the generated `AddColumn`
([Upgrading the database](performance/release-notes.md#upgrading-the-database)).

One host dispatches one outbox: the first of these registrations decides which database and layout the worker reads. A
context registered with `AddOutboxServices<T>()` for another database or layout, or a writer from
`AddNpgsqlOutboxServices` on another database, still writes its events, but this host never sends them. A host that runs the
worker logs an error at startup that names both outboxes; dispatch the second one from a host of its own. The check does not
see a context without a registered `IDbContextFactory<T>` or with only `UseOutbox`, a store or unit-of-work provider that is
not one of the library's Npgsql types, a unit-of-work provider in a host that registers no `IOutboxSerializer`, or a host
that calls `OutboxDispatcher` itself instead of running the worker.

Upgrading from 0.1.x to 0.2.0, which uses `lz4` for the payload column: the library's migrations
(`20261224000000_OutboxPayloadCompression`, or `20261224000001_OutboxSplitPayloadCompression` under Split) and the
deployment scripts switch an existing database themselves. 0.2.0 also works before the migration ran, with the payload
on pglz, and `GetPendingMigrations()` lists the migration until then. A database made with `EnsureCreated` has no
migration history, so neither the migrations nor the scripts fit it: run `OutboxSchema.PayloadCompressionSql(layout)`
once. A bring-your-own context ran `PostCreateSql` before that statement was part of it, so add
one migration that calls `migrationBuilder.Sql(OutboxSchema.PayloadCompressionSql(layout))`. It affects only rows written
afterwards and keeps the default on a server without lz4. It waits behind open transactions at most 5 s in all for its
exclusive locks, the parent table and its partitions together (or the caller's `lock_timeout` when that is shorter), and
the parent stays locked meanwhile; then the migration fails, is not recorded, and the next deployment runs it again
([payload column compression](performance/options.md#payload-column-compression)). The 5 s apply to one attempt:
`EnableRetryOnFailure()` treats the timeout (55P03) as transient, so with its defaults a blocked upgrade tries 7 times
and fails only after about 92 s (measured), stalling writers for up to 5 s each time. Run this migration with a context
without a retrying execution strategy, or through the script. Run a script with `psql -v ON_ERROR_STOP=1`; without it psql
exits with 0 also when the lock timeout stopped the upgrade. A partitioned database also needs
`OutboxPartitioning.FunctionsSql` once ([SQL functions](storage-layouts.md#sql-functions)). Everything else that changes
for an application on 0.1.x is in [Upgrading from 0.1.1](performance/release-notes.md#upgrading-from-011).
With a retrying execution strategy such as `EnableRetryOnFailure()`, create the EF unit of work inside the strategy,
new in each attempt; see [Retrying with EF Core](#retrying-with-ef-core).
The unit tracks each message as an entity of its context. A `SaveChanges` of your own inside the unit therefore writes the
messages added so far, and a rollback to a savepoint set before it removes their rows again, although EF Core still
counts them as saved: add those messages again after such a rollback. `ChangeTracker.Clear()` drops messages not saved yet.

`services.AddOutboxWriter(o => { o.Serializer = ...; o.AddType<OrderPlaced>(1); })` registers the serializer, the type
ids (through `MessageTypeHelper`, at once, so a conflicting id throws at startup) and one
`OutboxSaveChangesInterceptor`, which takes the registered `TimeProvider`, `OutboxOptions` id checks and
`IOutboxNotifier`. Leave `Serializer` unset to reuse a registered serializer. A different explicit serializer is a
configuration error, and the interceptor validates the ID limits when first resolved. `options.UseOutbox(serviceProvider)`
on a `DbContextOptionsBuilder` attaches the interceptor. Give every factory of an outbox context the same call:
`AddPendingMessage(dbContext, ...)` throws `InvalidOperationException` on a context without the interceptor, because the
event would never be written. The first such call uses the context and runs its `OnConfiguring`, so set a tenant or a
connection before it. The overloads without a context cannot check for the interceptor. Their message waits for the next
context with the interceptor that is saved in the same async flow, and is lost without an error when there is none, so
prefer the overloads that take the context.
If another interceptor generates domain events, [register it before `UseOutbox`](#ef-core-save-rules).
`options.UseCommitWithInsert()`, off unless called, lets a save that only inserts and runs without a transaction take one
round trip instead of two; see [its limits](../README.md#ef-core-usecommitwithinsert).

The interceptor works under a retrying execution strategy too; see [Retrying with EF Core](#retrying-with-ef-core). For the
Npgsql writer, see [Retrying with the Npgsql writer](#retrying-with-the-npgsql-writer).

With the Npgsql writer, enlist business commands on `INpgsqlOutboxUnitOfWork.Connection` and `.Transaction`; that ties
the business code to Npgsql. The EF paths allocate one exact `byte[]` per message, so payloads near or above 85 KB (the
large object heap) belong on the Npgsql writers, which serialize into a pooled buffer.

Both normal registrations use `OutboxDispatcher`. Each batch is one PostgreSQL transaction:
`SELECT … FOR NO KEY UPDATE SKIP LOCKED` takes up to `BatchSize` rows, the batch
publishes them with bounded concurrency while holding that transaction, then saves the
confirmed successes and the failures and commits, in one round trip. With
`OutboxOptions.ClaimWithSave` (off by default), while a lane drains a backlog that round trip
also claims the lane's next batch, so every further batch costs one database round trip instead
of two. No claim is written:
other workers simply skip the locked rows, and rows left unfinished are readable again the
moment the transaction ends. A count check inside the transaction rolls the batch back if any
outcome fails to update its row, so a reported acknowledgement is always durable.

Retries run in their own lane. `AddOutboxProcessorBackgroundService` registers two hosted
services: the fresh drain claims only rows that are not waiting for a retry, in write order
(index `IX_outbox_messages_fresh`; `IX_outbox_message_state_fresh` under Split), and a retry worker
wakes every `RetryPollInterval` (default 1 s) and dispatches the retries whose time has come, earliest
first (`IX_outbox_messages_due` or `IX_outbox_message_state_due`), one batch at a time until a batch comes back short. Both use the
same dispatcher, retry accounting and outage backoff, so a backlog of waiting retries no
longer slows fresh dispatch and a retry burst no longer starves fresh rows (experiment E1:
200k waiting retries cut the single-stream claim to 3.2k msg/s; two lanes kept 20-30k; host,
repetitions and date of those figures were not recorded, so they are a lead). A
retry is sent up to `RetryPollInterval` after its delay. A replayed dead letter rejoins the
fresh lane.

`RetryIntervals` holds N delays and allows N publish attempts in all, the first one included.
After failed attempt k (k < N) the message waits the k-th delay; when attempt N fails it is
dead-lettered at once, so the last delay is never waited. The default
`[5 s, 30 s, 2 min, 10 min, 30 min]` means 5 attempts with waits of 5 s, 30 s, 2 min and 10 min
(`OutboxOptions.MaxAttempts` = 5); a single entry means one attempt and no retry. The
dispatcher alone applies this rule: it hands the store each failure's delay
(`OutboxRetry.RetryAfter`, null to dead-letter), and the store writes it as given. Custom stores implement `ReadBatchAsync(batchSize, OutboxReadLane, ct)`. The
`OutboxInitialSchema` migration creates the two partial indexes; under Split, `OutboxSplitInitialSchema` creates the due
index and `OutboxSplitPostCreate` the fresh one. Databases from 0.1.0 and 0.1.1 upgrade in place
([how](performance/release-notes.md#upgrading-from-011)); only databases from the previews before 0.1.0 must be recreated.

By default (`OutboxCompletion.MarkProcessed`, since 0.1.1) the batch's save sets
`processed_on_utc` on each published message, with a count check, in the same commit, and
cleanup deletes the row after `ProcessedRetentionDuration`. The library targets 4-8 KB messages
(a MassTransit envelope around a domain message), and at 8 KB payloads marking completed a batch
of 100 in 1.765 ms against 2.635 ms for deleting, which must also remove the payload's TOAST
chunks. `AddOutboxCompletion(OutboxCompletion.DeleteMessage)` (the 0.1.0 default) deletes each
published message instead: on a quiet host a complete of 100 messages of 512 B took 1.067 ms,
against 1.222 ms for Wolverine and 1.823 ms for `MarkProcessed`, and in experiment E12 it wrote
38% to 47% less WAL than marking below 64 KiB. Its cost is history: published messages leave no
row to audit or query, so read published counts from the `outbox.messages_*` counters.

`MarkProcessed` needs no call, because it is the default. This call only states it in the code:

```csharp
services.AddOutboxCompletion(OutboxCompletion.MarkProcessed);
```

`DeleteInline` deletes rows stored inline and marks larger ones. There is only one lead from a Windows host for it, no
measurement ([storage lane](performance/e2e-performance-research-2026-12-04.md#postgresql-and-ef-core-component-results)).
Retries, dead letters and replay are the same in every mode, dead letters still go after
`FailedRetentionDuration`, and inbox deduplication does not use outbox rows. The mode works with
`AddOutboxServices<T>` and `AddNpgsqlOutboxServices` in both connection modes; a store you build
yourself takes `Completion = ...`. See [Completion mode](performance/options.md#completion-mode)
for the measurements and their limits.

The `outbox.oldest_pending_age` gauge reports the age of the oldest message that could be
dispatched now: the oldest fresh one, or the retry due longest. Retries still waiting for their time do
not count, so a growing value means dispatch is stuck or behind, not that retries are waiting.

Because a batch holds a connection while it publishes, each phase has a limit:
`BatchReadTimeout` (connection wait and read), `PublishBatchTimeout`, and a fixed 30-second
save. Size the dispatch pool for `ConcurrentBatches` + 1 connections (the retry lane's), preferably with a separate
`dispatchDataSource`, and keep PostgreSQL's `idle_in_transaction_session_timeout` above
`PublishBatchTimeout` plus the 30-second save. A process crash or lost connection rolls the batch back; anything it had
already published is published again, so consumers must handle duplicates. Delivery is at least
once.

The read transaction stays open while the batch publishes, so it holds back PostgreSQL's xmin
horizon: vacuum cannot remove dead rows newer than the oldest open batch, in any table. With a
stalled broker, up to `ConcurrentBatches` + 1 transactions per instance (one for the retry lane) stay open for up to
`PublishBatchTimeout` plus the save each, and every instance adds its own. Alert on the
`outbox.transaction_duration` histogram (from connection open to return) when it nears that
limit, since a longer value means a batch is stuck past its deadlines.

There is no upgrade path from the lease-based dispatcher: let the old workers drain the outbox,
stop them, then drop the `outbox` schema and apply the current migrations. An old worker cannot
run against the new schema.

A publisher reports each message as an `OutboxPublishResult`, and throws only for bugs and
cancellation: `Published`; `Failed` (charged; an optional `RetryAfter` replaces the configured
delay but adds no attempt); `Rejected` (dead-lettered now); `Unavailable` (the broker could not
be reached); `Outage` (broker-wide, never charged); `Interrupted` (another message broke a
shared channel, so the dispatcher republishes this one through `PublishAloneAsync`); `NotSent`
(held back until the deadline); `UnknownType`. An unexpected exception counts as `Failed`. For
fresh messages a broker outage does not spend retries: when no message in a batch succeeds and the
failures are `PublishBatchTimeout` expiries or `Unavailable`, the rows return to the queue and the
worker retries with a growing pause of 1, 2, 4 and then 5 seconds, then resumes on its own. If a
batch had a success, `Unavailable` counts against its message too, while `Outage` never does. After a database error the
worker pauses for 2, 4 and then 5 seconds.

A row whose payload encoding this version does not know is never handed to a publisher. It is treated like a row of an
`UnknownType`: released or deferred, never charged, and counted in `outbox.unknown_type`. A newer version that knows the
encoding sends it. The encoding numbers belong to the library, so a serializer of your own must not store a number that
`OutboxContentEncoding` does not name. A row whose `metadata` names a higher format version than this process knows waits in
the same way, and so does a row for a [queue](#send-to-one-queue) that its publisher or this process cannot send to. A row whose `metadata` cannot be read at all is a dead letter at once: no version could send it.

On the retry lane a batch has no fresh message to prove the broker reachable, so its `Unavailable`
messages, publish timeouts included, are charged unless a fresh batch of this process met an outage
within the last `PublishBatchTimeout` + 30 s, no batch that started to publish after that fresh
batch has published, and no fresh batch has been charged through `ChargeUnavailableAfter` since, or
unless the row was only ever deferred (see below). A batch that started earlier does not count: its
success can be older than the outage. Retries are therefore reserved for messages that fail while
the broker is working, with four limits:

- The evidence belongs to one process: an instance whose fresh lane reads nothing, also because
  another instance holds the fresh rows, charges its retries during an outage. With several
  instances and few fresh rows, a publisher that reports an outage only through timeouts
  (MassTransit, Kafka) is therefore protected only in part.
- A retry-lane batch that ends before the first fresh batch of the outage is charged. So is one
  that ends after the first publish of the recovery, or after a batch that started after the
  marking fresh batch but published a message just before the broker went down.
- One case looks like a broker outage: as many messages hanging on their own as
  `PublishParallelism` allows (or a whole small batch of them) stall the fresh lane on those rows
  until they are removed. While the fresh lane meets them and no batch that started after the
  stalled one publishes, retry-lane rows that fail the same way are not charged either, so they
  stay first in the retry lane and hold back the rows behind them.
- A publisher with several destinations can report an outage as a missing destination, because the
  transport cannot always tell them apart. Such fresh batches do not count here, so the retry lane is
  charged.

Under the first limit, an outage that the publisher reports as `Unavailable` dead-letters a message
when it outlasts the message's remaining delays; on its last attempt one failed publish is enough.
Under the second, an outage costs a message about one attempt when it starts and one when it ends,
so it dead-letters only a message on its last attempts. The default `RetryIntervals` allow 5 attempts in all, spread over 12 minutes 35 seconds plus
the publish timeouts. To ride out longer outages, add intervals or lengthen the earlier ones (the
last one is never waited), and replay what was dead-lettered. The same happens when only one
destination is down while others work (a Kafka partition without a leader, a RabbitMQ quorum queue
without a majority): its messages share batches with published ones and are charged each time.
On a new RabbitMQ channel or AMQP 1.0 link, one message to a quorum queue without a majority also held back the
confirmations of healthy queues for more than a minute (RabbitMQ 4.4, three nodes). No event was lost, but the healthy
events waited.

On AMQP 0.9.1 RabbitMQ stops reading the whole connection after 32 unanswered messages for one
quorum queue on one channel. So once a message to a destination (an exchange and routing key) has passed its time limit,
`RabbitMqOutboxPublisher` refuses further ones to it on that channel while it has 31 unanswered, or
while the channel holds 16 such messages. A refused message is not sent. Other destinations go on, and
the destination comes back with the broker's late answer. The refusal is plain `Unavailable`, also with
`RoutingKeyForType` or wire formats, the same as on AMQP 1.0. So when no destination answers, for
example with two of three nodes down, the dispatcher sees an outage, and the retry lane spends no
attempts while the fresh lane of the same process meets it too (first limit above): in a run with
two of three nodes stopped for 90 s, 100 rows that had failed once kept
retry_count 1, and all 2,000 rows went out once the nodes were back. The cost: when the rows of the
queue that hangs fill a whole fresh batch, that batch publishes nothing and counts as an outage too. The
fresh lane then reads the same rows again and waits until `ChargeUnavailableAfter` ends the stall, or,
without that option, until the queue answers. Three cases remain. More than 32 messages sent at once to
such a queue before any has timed out still stop the connection; with the defaults a channel carries
about 8, with `BatchPublish` and two lanes up to 32. And on a new channel, after a restart or a closed
channel, the first message to such a queue holds every confirm of that channel for about 65 s until
the broker rejects it. Without `ChargeUnavailableAfter` that only delays the healthy messages (in a
run all 1,500 went out by 197 s, none charged). With `ChargeUnavailableAfter` shorter than the 65 s it
costs them attempts: with 5 s every one of the 1,500 healthy rows spent 3 of its 5 attempts (retry_count
3) before it was sent, and the rows of the queue that hung reached 3 as well. Set
`ChargeUnavailableAfter` well above 65 s, or leave it unset. And the counts belong to an exchange and routing key, not
to a queue, because the publisher does not know the bindings. Several keys bound to one queue that hangs can therefore
pass 32 unanswered messages together and stop the connection, healthy queues included (three keys with 16 messages each
did so within about 3 s on three RabbitMQ 4.4 nodes). Route the types of such a queue through one routing key with
`RoutingKeyForType`; a wire format that names its own exchange per type cannot be counted together.

Set `OutboxOptions.ChargeUnavailableAfter` to end the stall of the third limit: once fresh batches
have published nothing for that long, their `Unavailable` messages are charged as on the retry lane,
and the retry lane charges its own again. With `ConcurrentBatches` above 1, other fresh batches can
publish meanwhile and restart that clock, so with steady other traffic the fresh lane keeps meeting
those rows; the retry lane then charges its own, because newer batches publish. The clock runs until
a fresh batch publishes or meets an `Outage`: if a stall was charged and no fresh batch has
published since, the next outage is charged at once. A real stall reported only as `Unavailable`
that lasts longer than the limit spends retries; `Outage` never does. So leave it unset when an
outage of a Kafka or MassTransit broker may last longer than the limit you would set: it would
charge healthy messages.

The log says why dispatch stopped: one warning per outage reason, with the first message it
released, and again when the reason changes or after a publish. Each dead-lettered message gets an
error line with its id, type id, attempts and error, once its batch is saved.

A publisher with more than one destination (a topic, queue or subject per type, or wire formats) reports a destination
that does not exist or is closed to the client with `OutboxPublishResult.MissingDestination(error)`: `Unavailable` with
`DestinationMissing` set. A missing destination that a wire format itself names is different: it is `Failed`, so it is
charged and never deferred ([MassTransit and Wolverine consumers](#masstransit-and-wolverine-consumers)). On the fresh lane a row with `DestinationMissing` is charged by the same rules as `Unavailable`; on the retry lane, like a
plain `Unavailable`, only when the row was charged before, but also while the fresh lane is in an outage. When it is not charged the dispatcher treats the row like one
of an `UnknownType`: a row this process cannot send now. Such rows are deferred, that is put off for one to fifteen
minutes without spending a retry, when they fill at least half of a full fresh read (for unknown types usually when this
process reads them a second time), and always on the retry lane, so that they do not stay at the head of a lane and hold
back the rows behind them. Fewer of them in a fresh read are released unchanged. A missing destination on the fresh lane
that is not charged still pauses the worker as `Unavailable` does, because it can also mean the broker is not ready. A publisher with one destination should
not set `DestinationMissing`: without its destination nothing can be sent, so that is an outage. A deferral is stored as
a failure whose `OutboxRetry.RetryCount` is the row's count minus one (-1 for a row never charged), so the stored count
does not change; a custom `IOutboxStore` must accept -1. `OutboxRetry.NextRetryCount` is the value to store: `RetryCount` + 1, never
negative. See
[Rows that cannot be sent](monitoring.md#rows-that-cannot-be-sent).

`IOutboxStore` separates persistence from `IOutboxPublisher`. Register a custom store
or publisher before the normal registration helpers. Application-defined stores can
create an owned batch with `OutboxMessageBatch.CopyFrom(...)`. Payload memory remains
valid until batch disposal, after every publisher finishes. The `CancellationToken` of a
publisher or store call is valid until that call returns: the dispatcher reuses it for later
phases and batches, so do not keep it for work that outlives the call. Await pooled `ValueTask`
results exactly once. `GetDeadLettersAsync` and `ReplayAsync` support terminal failures;
replay preserves identity/content while resetting retry state. `CountDeadLettersAsync` and `ReplayManyAsync` do so for
[many dead letters](#sending-many-dead-letters-again); a custom store that does not implement them throws `NotSupportedException`.

Npgsql producer units of work signal the worker after successful commit. Periodic
polling recovers missed notifications and externally written rows. The EF interceptor signals after a save that EF
commits itself, when the context commits its explicit transaction through EF, or when the `TransactionScope` or enlisted
System.Transactions transaction it saved in ends without a rollback, also after a blocking wait on `SaveChangesAsync` in a
scope without async flow. If an interceptor registered after the outbox one waits asynchronously in `SavingChangesAsync` in
a scope without async flow, the rows do not join the scope, and the signal can come late or not at all; polling finds
them. Use `TransactionScopeAsyncFlowOption.Enabled`. A save that repeats a rolled-back one signals in the same way. When the answer to a commit by EF
is lost, no signal is sent, and polling finds the rows. A nested save inside a save that ends without writing, in its own
scope or none, does not change when the outer save's signal comes: it follows the outer save's own transaction, also when
the nested save threw before EF's own work began, in a later interceptor's `SavingChanges`. A nested save that succeeds
writes the waiting events itself, and the signal follows its transaction. When the transaction a save
joined is disposed before the save ends, the save still succeeds and signals at once.

### Indexes on your own foreign keys

EF Core gives every foreign key of the application's own tables an index, also in a context that derives from
`OutboxDbContext` or calls `AddOutboxConventions()`. Up to 0.2.0 the library removed these indexes from the whole model.
Joins and cascading deletes on such a key then read the whole table. For a one-to-one relation the missing index is the
unique one, so the database accepted a second row for the same parent, for example a second invoice for the same order. The
outbox and inbox tables have no foreign keys, and their indexes did not change.

An application that used one of these contexts gets `CreateIndex` for the missing indexes in its next migration, and
`DropIndex` where it wrote one with `HasIndex` under another name. Before you deploy it:

- **Put these indexes in a migration of their own**, after the one that adds the `metadata` column
  ([Upgrading the database](performance/release-notes.md#upgrading-the-database)). A migration is one transaction: with
  both in one, the outbox stays locked while the indexes are built.
- **Large tables:** a plain index build blocks the writers of that table while it runs. Write the index in the model with
  `HasIndex(...).IsCreatedConcurrently()`.
- **One-to-one relations:** a unique index cannot be built while double rows exist, so look for them first:

  ```sql
  SELECT order_id, count(*) FROM invoices WHERE order_id IS NOT NULL GROUP BY order_id HAVING count(*) > 1;
  ```

To keep a foreign key without an index, remove the convention yourself in `ConfigureConventions`:
`configurationBuilder.Conventions.Remove<ForeignKeyIndexConvention>()`.

### Retrying with EF Core

A retrying execution strategy such as `EnableRetryOnFailure()` rejects a transaction that was begun outside it: the
save throws `InvalidOperationException`. Run the whole transaction inside the strategy, so that a transient failure
repeats all of it. There are two ways:

- **The interceptor**, when the context writes events through `OutboxSaveChangesInterceptor`: one context and
  `ExecuteInTransactionAsync`. Save with `acceptAllChangesOnSuccess: false`, so that a retry inserts the same entities
  and outbox rows again, and call `AcceptAllChanges()` after success.
- **The unit of work**, when you write through `EFCoreOutboxUnitOfWork`: a new context, transaction and unit in each
  attempt, inside `ExecuteAsync`. `EFCoreOutboxUnitOfWorkProvider.CreateUnitOfWorkAsync` works the same way when it is
  called inside the strategy.

**Why a check is needed.** If the connection drops while `COMMIT` is in progress, the outcome is unknown, and the
strategy retries as if the transaction had rolled back. If it had committed, the retry fails with a duplicate key
(23505) on the event's id although everything was saved. If the dispatcher had already published and deleted the
event, the retry writes the business rows and the event a second time. `verifySucceeded` runs after such a failure; when
it returns true, the strategy does not retry.

**Which check.** Look for the event's own row when published rows are kept, as under `MarkProcessed` (the default)
until `ProcessedRetentionDuration`. Under `DeleteMessage` and `DeleteInline` the row can be gone because it was already
published, so read `pg_current_xact_id()` inside the transaction, which costs one more round trip, and ask
`pg_xact_status` in the check. PostgreSQL keeps the commit status only of recent transactions; for an older one
`pg_xact_status` returns NULL. NULL means unknown, not failed, so the check below throws instead of retrying.

The interceptor with the event row check:

```csharp
await using var db = await factory.CreateDbContextAsync(ct);
db.Orders.Add(new Order { Id = orderId, Customer = customer, Total = total });
OutboxSaveChangesInterceptor.AddPendingMessage(db, new OrderPlaced { OutboxMessageId = messageId, OrderId = orderId });

var strategy = db.Database.CreateExecutionStrategy();
await strategy.ExecuteInTransactionAsync(db,
    (context, ct) => context.SaveChangesAsync(acceptAllChangesOnSuccess: false, ct),
    (context, ct) => context.OutboxMessages.AsNoTracking().AnyAsync(m => m.Id == messageId, ct),
    ct);
db.ChangeTracker.AcceptAllChanges();
```

The unit of work with the transaction status check:

```csharp
await using var strategyContext = await factory.CreateDbContextAsync(ct);
string? transactionId = null;
var strategy = strategyContext.Database.CreateExecutionStrategy();
await strategy.ExecuteAsync(messageId,
    async (_, messageId, ct) =>
    {
        transactionId = null;
        var db = await factory.CreateDbContextAsync(ct);
        await using var unit = new EFCoreOutboxUnitOfWork<ShopDbContext>(db,
            await db.Database.BeginTransactionAsync(ct), serializer, timeProvider);
        db.Orders.Add(new Order { Id = orderId, Customer = customer, Total = total });
        unit.AddOutboxMessage(new OrderPlaced { OutboxMessageId = messageId, OrderId = orderId });
        transactionId = await db.Database
            .SqlQuery<string>($"SELECT pg_current_xact_id()::text AS \"Value\"").SingleAsync(ct);
        await unit.CommitAsync(ct);
        return true;
    },
    async (context, _, ct) => new ExecutionResult<bool>(await CommittedAsync(context, transactionId, ct), true),
    ct);

static async Task<bool> CommittedAsync(DbContext db, string? transactionId, CancellationToken ct)
{
    if (transactionId is null)
        return false; // The attempt failed before it read the id, so before its COMMIT.
    var status = await db.Database.SqlQuery<string?>($"SELECT pg_xact_status({transactionId}::xid8) AS \"Value\"")
        .SingleAsync(ct);
    return status switch
    {
        "committed" => true,
        "aborted" => false,
        _ => throw new InvalidOperationException($"The outcome of transaction {transactionId} is unknown ({status ?? "NULL"})."),
    };
}
```

Either check fits either recipe. Assign the business ids and the event's id before the strategy runs, so that every
attempt writes the same rows. The unit owns its context and transaction and disposes both. Inside
`ExecuteInTransactionAsync`, EF Core puts a savepoint around `SaveChangesAsync`, which costs two more round trips; a
failed save ends the attempt there, so set `db.Database.AutoSavepointsEnabled = false` after you create the context.
The unit of work turns them off for its own save.

### One business statement: send it with the insert

With `INpgsqlOutboxUnitOfWork` a producer that runs one business statement takes three round trips by default: `BEGIN`
with the statement, the insert, and `COMMIT`. `NpgsqlArrayOutboxUnitOfWork.CommitAsync(command, expectedRows, ct)` sends the
statement and the insert in one batch, checks the statement's row count, and only then sends `COMMIT`: two round trips.
With 1 and 5 events of 2 KB and one saver, the median commit was 0.18 and 0.20 ms faster over loopback (1.48 instead of
1.65 ms with one event) and 1.5 ms faster with 1 ms added per round trip. It allocates about 2 KB more per commit
([results](performance/npgsql-business-command-2026-12-25.md)).

```csharp
await using var unit = (NpgsqlArrayOutboxUnitOfWork)await provider.CreateUnitOfWorkAsync(ct);
unit.AddOutboxMessage(new OrderShipped { OutboxMessageId = messageId, OrderId = orderId });
var ship = new NpgsqlBatchCommand("UPDATE orders SET status = 'shipped', version = version + 1 WHERE id = $1 AND version = $2")
{
    Parameters =
    {
        new NpgsqlParameter<Guid> { TypedValue = orderId },
        new NpgsqlParameter<int> { TypedValue = version },
    },
};
// The version has moved on: DBConcurrencyException, and this call commits nothing.
await unit.CommitAsync(ship, expectedRows: 1, ct);
```

Limits:

- The cast works only with `OutboxWriterMode.Array`, the default.
- The command text must be constant, with the values in parameters, because each text stays prepared on its connection.
  The same command object may be passed to a later unit, for example in a retry loop.
- After a connection lost during `COMMIT`, a different count in the next attempt can also mean that the lost attempt was
  saved. Look for the event's own row in the database before you treat it as a conflict. That needs published rows to be kept
  (`MarkProcessed`, the default).
- Rows the statement returns cannot be read. A `SELECT`, or a `WITH` that ends in `SELECT`, counts as -1 rows. Run such
  statements on `unit.Connection` and `unit.Transaction` before the call; they stay in the transaction.
- When the count differs, `CommitAsync` throws `DBConcurrencyException` with both numbers and commits nothing; disposing
  the unit rolls the transaction back.
- `OutboxOptions.CommitWithInsert` does not apply: `COMMIT` is sent on its own, after the check. A connection lost during
  `COMMIT` still leaves the outcome unknown, as with `CommitAsync(ct)`.

Code whose transaction is opened elsewhere sends its statements with the insert through `NpgsqlOutboxWriter` and an
`NpgsqlBatch`, and checks the counts itself; see [Your statements in the insert's round trip](#your-statements-in-the-inserts-round-trip).

The retry recipes below keep the business command separate because they read its result: the inserted row count before
they add the event, or the transaction id from `RETURNING`.

### Retrying with the Npgsql writer

With `INpgsqlOutboxUnitOfWork` the retry loop is yours. Fix the business ids and the event's id before the first attempt,
run the business SQL on `unit.Connection` and `unit.Transaction`, and after a lost connection find out how the attempt
ended, on a new connection, before you repeat it. Wait between attempts, since a restart or a failover takes a while.
A lost answer to the unit's own `COMMIT` arrives as `OutboxCommitUnknownException`, which is not transient, so both loops
name it beside a transient `NpgsqlException`. Both may repeat after it: the first finds an order that was saved, and the
second asks how the transaction ended. A loop that names only a transient `NpgsqlException` lets it through to the caller.
Until a later attempt or check has settled it, both loops keep that exception: a cancellation or another error that comes
later throws it again, because a plain `OperationCanceledException` would say that nothing was stored.
After an exception from a recipe below the outcome can be unknown. Call the first one (the business key) again with the
same ids, never with new ones: it finds an order that was saved. Do not call the second one (the transaction status)
again after a `TimeoutException`, an unknown outcome or a cancellation. The transaction id is lost with the call, so a new
call cannot check the earlier attempt. The event's id stops a second decrement (23505) only while the event's row exists.
Under `DeleteMessage` and `DeleteInline` the row can be gone as soon as it is published, and the stock is then taken twice.
Find out first whether the earlier call was saved, or insert a row with a unique key for each adjustment in the same
transaction and use the first check. With `OutboxOptions.CommitWithInsert` the insert and `COMMIT` travel together, so the
server can still be waiting for a lock when the caller has lost the connection, and commit afterwards. A check made in that moment finds no row yet,
or `in progress` from `pg_xact_status`. Neither means "not saved".

**Which check.**

- **A unique business key** fits every completion mode, with or without `CommitWithInsert`, and costs no round trip:
  insert the order with `ON CONFLICT DO NOTHING` in the same transaction and skip the event when no row was inserted.
  While the first attempt still runs, the insert waits for it (up to the command timeout), then inserts nothing if it
  committed, or the row if it was rolled back. Prefer it with `CommitWithInsert`.
- **The transaction status**, when the business write has no such key, for example a stock decrement: read
  `pg_current_xact_id()` in the transaction and ask `pg_xact_status` after a failure. Ask again while it says
  `in progress`, for a bounded time. NULL means unknown, not failed. A `SELECT` of its own costs one more round trip,
  which cancels the gain of `CommitWithInsert`, so the recipe reads the id with `RETURNING` in the business statement.
- **The event's own row**, the first check of [Retrying with EF Core](#retrying-with-ef-core), is not enough with
  `CommitWithInsert`: a row that is missing now can still commit. Under `DeleteMessage` and `DeleteInline` it can also
  be gone because it was already published.

The business key:

```csharp
// Fixed before the first attempt, so that every attempt writes the same order and the same event.
var orderId = Guid.CreateVersion7();
var messageId = OutboxMessageIds.New();
await PlaceOrderAsync(provider, orderId, customer, messageId, ct);

static async Task PlaceOrderAsync(IOutboxUnitOfWorkProvider provider, Guid orderId, string customer,
    Guid messageId, CancellationToken ct)
{
    // using System.Runtime.ExceptionServices;
    OutboxCommitUnknownException? unknown = null;
    for (var attempt = 1; ; attempt++)
    {
        try
        {
            // A restart or a failover takes a while; the next attempt is the check.
            if (attempt > 1)
                await Task.Delay(TimeSpan.FromSeconds(attempt - 1), ct);
            await using var unit = (INpgsqlOutboxUnitOfWork)await provider.CreateUnitOfWorkAsync(ct);
            await using var insert = new NpgsqlCommand(
                "INSERT INTO orders (id, customer) VALUES ($1, $2) ON CONFLICT (id) DO NOTHING",
                unit.Connection, unit.Transaction);
            insert.Parameters.AddWithValue(orderId);
            insert.Parameters.AddWithValue(customer);
            // No row: an earlier attempt saved the order and its event. While that attempt still runs, the insert
            // waits for it.
            if (await insert.ExecuteNonQueryAsync(ct) == 0)
                return;
            unknown = null; // A row: no earlier attempt saved anything.
            unit.AddOutboxMessage(new OrderPlaced { OutboxMessageId = messageId, OrderId = orderId });
            await unit.CommitAsync(ct);
            return;
        }
        // A lost answer to the unit's own COMMIT arrives as OutboxCommitUnknownException, which is not transient.
        catch (OutboxCommitUnknownException e) when (attempt < 3) { unknown = e; }
        catch (NpgsqlException e) when (e.IsTransient && attempt < 3) { }
        // A later cancellation or error must not hide that an earlier attempt may have saved the order.
        catch (Exception e) when (unknown is not null && e is not OutboxCommitUnknownException)
        {
            ExceptionDispatchInfo.Throw(unknown); // keeps its stack trace
        }
    }
}
```

The transaction status:

```csharp
static async Task TakeFromStockAsync(NpgsqlDataSource dataSource, IOutboxUnitOfWorkProvider provider,
    string product, int quantity, Guid messageId, CancellationToken ct)
{
    // using System.Runtime.ExceptionServices;
    OutboxCommitUnknownException? unknown = null;
    try
    {
        for (var attempt = 1; ; attempt++)
        {
            string? transactionId = null;
            try
            {
                // A restart or a failover takes a while.
                if (attempt > 1)
                    await Task.Delay(TimeSpan.FromSeconds(attempt - 1), ct);
                await using var unit = (INpgsqlOutboxUnitOfWork)await provider.CreateUnitOfWorkAsync(ct);
                // RETURNING reads the transaction id in the business statement's round trip.
                await using var take = new NpgsqlCommand(
                    "UPDATE stock SET quantity = quantity - $2 WHERE product = $1 RETURNING pg_current_xact_id()::text",
                    unit.Connection, unit.Transaction);
                take.Parameters.AddWithValue(product);
                take.Parameters.AddWithValue(quantity);
                // No row: nothing was taken, so no event either.
                transactionId = (string?)await take.ExecuteScalarAsync(ct)
                    ?? throw new InvalidOperationException($"No stock row for {product}.");
                unit.AddOutboxMessage(new StockTaken { OutboxMessageId = messageId, Product = product, Quantity = quantity });
                await unit.CommitAsync(ct);
                return;
            }
            catch (Exception e) when (e is OutboxCommitUnknownException or NpgsqlException { IsTransient: true })
            {
                unknown = e as OutboxCommitUnknownException;
                // Asked after the last attempt too: its COMMIT may have reached the server.
                if (await CommittedAsync(dataSource, transactionId, ct))
                    return;
                unknown = null; // "aborted", or the attempt failed before its COMMIT: it stored nothing.
                if (attempt == 3)
                    throw;
            }
        }
    }
    // A cancellation or an error of the check must not hide that the attempt may have stored the event.
    catch (Exception e) when (unknown is not null && e != unknown)
    {
        ExceptionDispatchInfo.Throw(unknown); // keeps its stack trace
    }
}

static async Task<bool> CommittedAsync(NpgsqlDataSource dataSource, string? transactionId, CancellationToken ct)
{
    if (transactionId is null)
        return false; // The attempt failed before it read the id, so before its COMMIT was sent.
    for (var check = 0; check < 100; check++)
    {
        try
        {
            await using var status = dataSource.CreateCommand("SELECT pg_xact_status($1::xid8)");
            status.Parameters.AddWithValue(transactionId);
            switch (await status.ExecuteScalarAsync(ct) as string)
            {
                case "committed":
                    return true;
                case "aborted":
                    return false;
                case null:
                    throw new InvalidOperationException($"The outcome of transaction {transactionId} is unknown.");
            }
            // "in progress": with CommitWithInsert the server can still be running it, waiting for a lock.
        }
        catch (NpgsqlException e) when (e.IsTransient)
        {
            // The server cannot be reached yet: ask again.
        }
        await Task.Delay(100, ct);
    }
    throw new TimeoutException($"The outcome of transaction {transactionId} was still unknown after 10 s.");
}
```

`NpgsqlRetryTests` runs both recipes in both layouts, with `CommitWithInsert` and the Array and Batch writers. A proxy
cuts the first connection while its insert waits for a table lock; the first transaction then commits or is rolled
back. Every case ends with one order, or one stock decrement, and one event, also when the proxy then refuses new
connections for 500 ms. A product without a stock row throws and stores no event. Without the check, the second attempt
took the stock again, and only the event's reused id stopped it: the caller got a duplicate key error (23505) although
the first attempt had saved everything. When the token is canceled while a recipe retries or checks after that cut, the
caller gets `OutboxCommitUnknownException`, and the first attempt's order and event are stored.

### Events in your own transaction

The units of work open their own connection and transaction. When your transaction is opened elsewhere, for example by
repositories written with Dapper or by an inbox handler, insert the events in it with `NpgsqlOutboxWriter`.
`AddNpgsqlOutboxServices` registers it as a singleton with the same options, layout, clock and notifier as the
unit-of-work provider; a host without a container builds it with `new NpgsqlOutboxWriter(serializer, TimeProvider.System,
notifier, layout)`.

```csharp
// writer: the injected NpgsqlOutboxWriter
await using var connection = await dataSource.OpenConnectionAsync(ct);
await using var transaction = await connection.BeginTransactionAsync(ct);
await using (var ship = new NpgsqlCommand("UPDATE orders SET status = 'shipped' WHERE id = $1", connection, transaction))
{
    ship.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = orderId });
    await ship.ExecuteNonQueryAsync(ct);
}
await writer.InsertAsync(connection, transaction, [new OrderShipped { OutboxMessageId = messageId, OrderId = orderId }], ct);
await transaction.CommitAsync(ct); // the order and the event, or neither
writer.NotifyCommitted();
```

`InsertAsync` serializes every event, whatever its type, and inserts them all with one statement in the caller's
transaction, as the Array writer does: the same ids, type ids, payloads, trace parent and correlation. The rows are in
the transaction when it returns; nothing is kept for a later call. It never commits, rolls back, closes or disposes
anything of yours. An empty collection sends nothing. A null argument or element, an unregistered type, an empty or
out-of-range id, an ended transaction, a transaction that is not the active one of the connection, and a token that is
already canceled when the call starts throw before anything is sent, so the transaction stays usable. Pass the connection
too, and never a transaction after its disposal: Npgsql hands the same transaction object to the next caller that
begins a transaction on that physical connection. The check of the pair refuses it there. It cannot refuse it when the same
connection object has begun a new transaction, so keep neither longer than the operation. `NotifyCommitted()`
wakes the dispatcher; call it after your commit. Without it, polling finds the rows, and a call before the commit does
no harm. An exception of the notifier is swallowed.

Limits:

- The transaction must be on the database the dispatcher reads. The writer cannot check this.
- A failed insert, for example a duplicate id, aborts your transaction, as any failed statement does, and so does a
  cancellation or a command timeout while the insert runs. Roll it back, or back to a savepoint set before the call
  (`await transaction.SaveAsync("events", ct)` before it, and after the exception
  `await transaction.RollbackAsync("events", CancellationToken.None)`, because `ct` may be the token that was
  canceled). Do not commit it: Npgsql's `CommitAsync` on an aborted transaction
  rolls back without throwing, so your business rows are lost without an error.
- Retrying is your work: after a lost connection, find out how the attempt ended before you repeat it, with the same
  event ids, as in [Retrying with the Npgsql writer](#retrying-with-the-npgsql-writer).
- `OutboxOptions.CommitWithInsert` does not apply: you send the `COMMIT`, so the insert and the commit take two round
  trips. The first call on a physical connection also prepares the insert there, one more round trip, and so does the
  first call there whose events differ in serializer format, because that uses a second form of the insert.
- `outbox.messages_enqueued` counts the events at the insert, before your commit, so a rollback leaves them counted.
  `outbox.commit_duration` has no value for your commit.
- The collection is your allocation, and struct events are boxed in it. The payloads are serialized into a pooled buffer
  before the insert is sent.
- It writes with the Array statement, or a plain insert for one message, whatever `OutboxWriterMode` is registered.

#### Your statements in the insert's round trip

`InsertAsync(batch, events, ct)` sends the commands of your `NpgsqlBatch` and the insert in one round trip, in the batch's
transaction, with the insert last. With one business statement that is two round trips with the `COMMIT` instead of
three. The writer never commits: read each command's `RecordsAffected` after the call, then commit or roll back.

```csharp
// writer: the injected NpgsqlOutboxWriter
await using var connection = await dataSource.OpenConnectionAsync(ct);
await using var transaction = await connection.BeginTransactionAsync(ct);
var ship = new NpgsqlBatchCommand("UPDATE orders SET status = 'shipped', version = version + 1 WHERE id = $1 AND version = $2")
{
    Parameters = { new NpgsqlParameter<Guid> { TypedValue = orderId }, new NpgsqlParameter<int> { TypedValue = version } },
};
await using var batch = new NpgsqlBatch(connection, transaction) { BatchCommands = { ship } };
await writer.InsertAsync(batch, [new OrderShipped { OutboxMessageId = messageId, OrderId = orderId }], ct);
if (ship.RecordsAffected != 1)
{
    await transaction.RollbackAsync(ct); // the version has moved on: neither the update nor the event
    return;
}
await transaction.CommitAsync(ct);
writer.NotifyCommitted();
```

- The batch needs the open connection and its active transaction; the checks are those of the call with connection and
  transaction. Without events your commands still run; without commands and events nothing is sent.
- The writer prepares the batch. Keep the command texts constant, with the values in parameters, because each distinct
  text is prepared and stays on the connection; the first call on a physical connection, and the first there with a new
  text, costs one more round trip; with two or more commands, each new text costs its own. Rows the commands return are
  discarded.
- All commands are prepared before the first one runs, so a command cannot use a table or a `search_path` that an
  earlier command of the batch creates or sets. Send that command on the transaction before the call.
- A failed statement, yours or the insert's, aborts the transaction, as above: roll it back.
- After every outcome the batch holds only its own commands again, unprepared, so the batch or one of its commands can be
  used again, also with another connection, for example in a retry loop.

#### Inbox handlers on the Npgsql repository

`InboxProcessor` commits after the handler has returned, so a handler cannot call `NotifyCommitted()` at the right
moment. With `AddNpgsqlInboxServices`, pass the session instead: `InsertAsync(session, events, ct)`, or
`InsertAsync(session, batch, events, ct)`, which sets the session's connection and transaction on the batch for the call
and unsets them afterwards, so a handler can keep its batch for the next delivery. The session wakes the dispatcher
once, after its commit has succeeded, for one delivery or for a group; a rollback or a failed commit wakes nothing. The
claim, the batch and the commit take three round trips.

```csharp
// state: the injected NpgsqlOutboxWriter and the delivery
await InboxProcessor.ProcessAsync(inbox, state.Delivery.MessageId, InboxConsumerId.Of(typeof(ShipOrderHandler)),
    static async (state, session, ct) =>
    {
        var ship = new NpgsqlBatchCommand("UPDATE orders SET status = 'shipped' WHERE id = $1")
            { Parameters = { new NpgsqlParameter<Guid> { TypedValue = state.Delivery.OrderId } } };
        await using var batch = new NpgsqlBatch { BatchCommands = { ship } };
        await state.Writer.InsertAsync(session, batch,
            [new OrderShipped { OutboxMessageId = OutboxMessageIds.New(), OrderId = state.Delivery.OrderId }], ct);
        // Throwing rolls back the marker, the update and the event.
        if (ship.RecordsAffected != 1) throw new InvalidOperationException($"No order {state.Delivery.OrderId}.");
    }, state, logger, ct);
```

The EF Core session refuses these calls: add the events to its context. A session of your own refuses them too: use the
call with connection and transaction, and `NotifyCommitted()` after your commit.

### Staging an event on an EF Core context

`IOutbox` stages an event on the context that your code already has. Your normal `SaveChangesAsync` stores the order and
the event together, or neither. The call has no save and no commit of its own; the owner of an outer transaction commits
it.

```csharp
// using Princz.Outbox.Persistence.Npgsql; (IOutbox)  using Princz.Outbox.Persistence.EFCore; (For)
public sealed class PlaceOrder(ShopDbContext db, IOutbox outbox)
{
    public async Task HandleAsync(Order order, CancellationToken ct)
    {
        db.Orders.Add(order);
        outbox.For(db).Stage(new OrderPlaced(order.Id, order.Total));
        await db.SaveChangesAsync(ct);   // the order and the event, or neither
    }
}
```

`AddOutboxWriter` registers `IOutbox`, and so does `AddNpgsqlOutboxServices`; the order of the two does not matter. The
context needs `UseOutbox`, or `For(db)` throws. In an inbox handler, stage on the context of the session, never on an
injected one: `outbox.For(session.GetDbContext<ShopDbContext>()).Stage(message)`. The two are one object only with
[the inbox on the context of the scope](#the-inbox-on-the-context-of-the-scope).

- **Any registered type.** The message needs no interface of this library: `AddOutboxWriter(o => o.AddType<OrderPlaced>(1))`
  now accepts any type. The runtime type of the message counts, so a loop over `IDomainEvent` can call `Stage`. A type
  that is not registered, also a type derived from a registered one, throws. `AddPendingMessage` and the units of work still
  take only `IOutboxEvent` and the exact type.
- **Read at the call.** The content, the trace (`Activity.Current`) and the correlation id (`IOutboxCorrelated`) are read
  when you call `Stage`, so a later change of the object is not stored. Right after the call the event is a tracked
  `OutboxMessageEntity`, so a test of application code needs no database.
- **The event id.** `Stage` returns the id the event has if the transaction commits. A message with `IOutboxEvent` keeps its
  own id; another gets a new one, or the one you pass with `Stage(message, eventId)`. `Stage(message, options)` also takes
  [a message id from outside](#a-message-id-from-outside). An id that the context already holds,
  also through `AddPendingMessage(dbContext, message)`, is refused before anything is added, and the context stays usable.
  The other order is not refused: `AddPendingMessage` after `Stage` with the same id makes every save of the context fail.
- **The dispatcher is woken** once the save is committed: right after a save without a transaction, at the commit of a
  transaction begun through EF Core, and at the end of a `TransactionScope` or an enlisted transaction that was not
  aborted. After any other commit call `outbox.NotifyCommitted()`, or the event waits for the next poll.
- **A save that could commit in pieces is refused.** With `AutoTransactionBehavior.Never` and no explicit, enlisted or
  ambient transaction, a save that holds staged events throws before it writes anything, and so does a `Stage` call that
  another interceptor makes while such a save runs. `ExecuteUpdate`, `ExecuteDelete`
  and raw SQL commit by themselves outside a transaction, so together with an event they need an explicit one.
- **Work repeated after a failed save.** Clear the tracker and do everything again, loading included. Otherwise the event of
  the failed attempt is stored too, beside the new one.
- **One thread at a time.** Parallel `Stage` calls on one context are safe with each other, but not beside other work on the
  same context: an event can be lost. Do not keep the handle beyond the unit of work; after a pooled context went back,
  the handle throws.

#### A transaction of your own under a retrying strategy

Under `EnableRetryOnFailure()` a single `SaveChangesAsync` repeats by itself. A transaction of your own runs inside the
strategy, and there the first line matters:

```csharp
// orderId is made before this line, so every attempt uses the same key.
var strategy = db.Database.CreateExecutionStrategy();
await strategy.ExecuteAsync(async ct =>
{
    db.ChangeTracker.Clear();   // otherwise the event of a failed attempt is stored too, beside the new one
    // Create, load, change and stage everything after this line.
    await using var transaction = await db.Database.BeginTransactionAsync(ct);
    var order = new Order(orderId, total);
    db.Orders.Add(order);
    outbox.For(db).Stage(new OrderPlaced(order.Id, order.Total));
    await db.SaveChangesAsync(ct);
    await transaction.CommitAsync(ct);
}, ct);   // with the token here, a cancellation also ends the wait between two attempts
```

- **Create, load, change and stage everything inside the delegate.** `Clear()` runs in the first attempt too. A change to an
  entity that was loaded before it is not saved, but its event is. An event that was staged before it is lost. An object that
  was created outside and [collects its own events](#layered-applications) has given them away in the first attempt, and the
  second one stores it without them. None of these gives an error.
- **The order brings its own key.** When the answer to the `COMMIT` is lost and the first attempt was stored, the next attempt
  fails on that key, and nothing is stored twice. The caller then gets a `DbUpdateException` with `23505` for an order that
  **is** stored, together with its event. A single `SaveChangesAsync` that the strategy repeats can end in the same way. So ask
  the database whether the order is stored, with `AnyAsync` or on a new context, and never try again with a new key. `FindAsync`
  on this context is no check: it returns the order that is still tracked, stored or not. For work without such a key, use one of
  the checks in [Retrying with EF Core](#retrying-with-ef-core).
- **A cancellation, a timeout or a lost connection** of your own save or commit leaves the outcome unknown. EF Core has no
  exception of its own for that, and a cancellation while the strategy waits hides that an earlier attempt may be stored.

### Inserting an event in an Npgsql transaction

`IOutbox` also inserts events in an Npgsql transaction that your code opened, for Npgsql and Dapper code and for inbox
handlers on the Npgsql repository. The message can be any registered type, as with `Stage`.

```csharp
// outbox: the injected IOutbox
await using var connection = await dataSource.OpenConnectionAsync(ct);
await using var transaction = await connection.BeginTransactionAsync(ct);
// ... your own statements on this transaction ...
await outbox.For(connection, transaction).InsertAsync(new OrderPlaced(id, total), ct);
await outbox.CommitAsync(connection, transaction, ct);   // commits, then wakes the dispatcher
```

- **The handle.** `For(connection, transaction)` returns a struct and allocates nothing. Use it only for this transaction.
  `InsertAsync(message)` returns the id the event has if the transaction commits: the id of an `IOutboxEvent`, a new one, or
  the one you pass with `InsertAsync(message, eventId)`. `InsertAsync(message, options)` also takes
  [a message id from outside](#a-message-id-from-outside); the list calls do not. `InsertManyAsync([a, b])` inserts messages of any registered types
  with one statement and returns their ids in order; a list of structs or a query goes in as `[.. items]`. Each ordinary
  message gets a new id there, so a retry that depends on event ids uses `InsertAsync` with an id for each message, or a
  unique business key. The content, the trace and the correlation id are read at the call.
- **Mistakes are thrown by the call,** before there is a task, so they show also when the `await` is forgotten: a type that
  is not registered (a list passed as one message names `InsertManyAsync`), an empty or wrong event id, an ended
  transaction, a transaction of another connection, an empty handle. The transaction stays usable. A failed insert, and a
  cancellation while it runs, abort the transaction: roll it back.
- **`outbox.CommitAsync`** commits with one round trip and wakes the dispatcher after every successful commit, also without
  an event. [Its results](#what-outboxcommitasync-means) are below. The token cancels only what comes before the `COMMIT`: on
  a new physical connection the commit statements are prepared first, in a round trip of their own. Both round trips have the
  command timeout of the connection as their time limit, or 30 s when that is 0, and a failure of the preparation stored
  nothing. After a timeout Npgsql still tries to cancel, as configured. It refuses to run
  inside a `TransactionScope`: complete the scope, then call `outbox.NotifyCommitted()`. Do not use it on a transaction that
  EF Core uses, because EF Core does not see the commit, or on the transaction of an inbox session.
- **A commit that the library does not see** wakes nobody: an event from `InsertAsync` that EF Core or
  `transaction.CommitAsync` commits, or an event staged on a context whose transaction your code or a context without
  `UseOutbox` commits. Call
  `outbox.NotifyCommitted()` after it, or the event waits for the next poll.
- **Inbox handlers.** `await outbox.For(session).InsertAsync(message, ct)` inserts in the transaction of the session, for one
  delivery or a group. The inbox commits the event with its marker and wakes the dispatcher once after that commit; a failed
  delivery stores and wakes nothing. The EF Core session is refused with a message that names `GetDbContext`.
- **The table layout** comes from `AddOutboxStorageLayout`, also in an application that otherwise uses only EF Core. Without
  that registration the handle writes `SingleTable`, and on `Split` tables the insert fails with `42P01`.

Your own statements and the event can share one round trip. `outbox.For(batch)` runs the commands of an `NpgsqlBatch` and
inserts the event after them, in the batch's transaction:

```csharp
await using var batch = new NpgsqlBatch(connection, transaction);
var takeStock = new NpgsqlBatchCommand("UPDATE stock SET quantity = quantity - $1 WHERE product = $2 AND quantity >= $1")
{
    Parameters = { new() { Value = pieces }, new() { Value = product } },
};
batch.BatchCommands.Add(takeStock);
await outbox.For(batch).ExecuteAndInsertAsync(new StockTaken(product, pieces), ct);
if (takeStock.RecordsAffected == 0)
    return false;   // no commit: the event is rolled back with the transaction
await outbox.CommitAsync(connection, transaction, ct);
return true;
```

In an inbox handler on the Npgsql repository, create the batch without a connection. `outbox.For(session, batch)` sets the
connection and the transaction of the session for the call and unsets them afterwards, so one batch serves every delivery:

```csharp
await outbox.For(session, batch).ExecuteAndInsertAsync(new StockTaken(product, pieces), ct);
if (takeStock.RecordsAffected == 0)
    throw new InvalidOperationException("The stock changed.");   // returning would commit the event; throwing rolls it back
```

- **Every call runs the statements again.** Nothing stops a second call on the same batch, and its statements then run twice.
  For several events use `ExecuteAndInsertManyAsync([a, b])`, which also runs the statements with an empty list, or add the
  others with `outbox.For(connection, transaction).InsertAsync`. The batch may be used again in a new transaction.
- **The rest is as for `NpgsqlOutboxWriter.InsertAsync(batch, ...)`** in [Your statements in the insert's round
  trip](#your-statements-in-the-inserts-round-trip): the insert runs last, the statements are prepared, so keep their texts
  constant, and the batch holds only its own commands when the call ends. A message can be any registered type, the ids are
  as for `InsertAsync`, and the mistakes are thrown by the call before there is a task, among them a batch without a
  connection or a transaction for `For(batch)`, and a batch of another connection for `For(session, batch)`. A failed
  statement aborts the transaction: roll it back.
- **In a handler, returning means commit.** When a refusal is an expected result, run your statement first, look at its
  result, and then insert the event that fits.

#### What `outbox.CommitAsync` means

| Result | Meaning |
|---|---|
| Returns | Committed |
| `OperationCanceledException` | The token was canceled before the `COMMIT`. Nothing is committed. |
| `OutboxCommitUnknownException` | The answer was lost, the server stayed silent until the time limit, the connection was ended, or the `COMMIT` was canceled on the server after the transaction had ended. It may have committed. `EventIds` is empty here. |
| `InvalidOperationException` | PostgreSQL had aborted the transaction after an error that you caught, or it had ended. Nothing is committed. Npgsql's own commit rolls back there without an error. |
| Another error from PostgreSQL, also `40001` or a deferred `23505` at the `COMMIT` | Nothing is committed |

`OutboxCommitUnknownException` is not transient on purpose: a loop that repeats transient errors would repeat work that
may be stored. Repeat it only when a unique business key or the event ids stop a second effect. The original error is its
`InnerException`. The units of work of `AddNpgsqlOutboxServices` follow the same rules for their own commits (see the
release notes); the EF Core unit of work and the inbox sessions keep their errors.

### A message that goes out later

`ScheduleAsync` stores a message in your transaction together with its due time. `CancelScheduledAsync` takes it back and
says whether that was in time:

```csharp
// At the start, in at least one process of the service:
services.AddOutboxScheduleService();

// With the order: cancel it when it is not paid in time.
var timeout = await outbox.For(connection, transaction)
    .ScheduleAsync(new CancelUnpaidOrder(id), DateTimeOffset.UtcNow.AddMinutes(30), ct);
// ... store the returned id with the order, then commit ...

// With the payment, in its transaction:
if (!await outbox.For(connection, transaction).CancelScheduledAsync(timeout, ct))
{
    // Too late: the message is sent or on its way. Its consumer must check whether the order is paid.
}
```

- **When it is sent.** At the due time or soon after, and never before. The clock of the database decides. The service looks every
  `OutboxOptions.RetryPollInterval` (1 second) and at the time of the next message that it knows. A due time in the past sends the message
  as soon as possible, also after a week without a running process. Messages can arrive in another order than their due times.
- **The id** that the call returns cancels the message, and it is the message id on the wire unless the options set another one. The row
  in the outbox gets an id of its own at the move, so look for a scheduled message by the message id and not by the row id.
- **The answer of a cancel** counts when your transaction commits. `false` also means an unknown id. While the message is being moved, the call
  waits for the end of the move. In a transaction above `READ COMMITTED` it can then fail with `40001`: roll back and try again.
- **Many at once.** The service keeps at most about 500 scheduled messages waiting in the outbox, so that other messages do not wait behind
  all that are due. While the outbox stays fuller than that, 50 of them move about every second.
- **The message is serialized when you schedule it.** A dispatcher must still know its type and format when it is sent.
- **The table** `scheduled_messages` comes with the migrations of the library and with `outbox.sql` and `outbox-split.sql`. With your own
  `DbContext`, run `migrationBuilder.Sql(OutboxSchema.ScheduledMessagesSql())` in a migration. A process with
  `AddOutboxScheduleService` does not start without the table. In another one the first `ScheduleAsync` fails with `42P01`.
- **In a handler of `Princz.Messaging`** (not published yet) use the context: `context.Schedule(message, dueAt)` and
  `context.CancelScheduled(id)` in an `IHandle<T>`, where nothing says whether a cancel was in time, or `await context.ScheduleAsync(...)` and
  `await context.CancelScheduledAsync(id)` in an `IHandleInTransaction<T>`, which does.
- **The rest is as for `InsertAsync`**, also in an inbox handler with `outbox.For(session)`. Cleanup does not touch scheduled messages.

### Code around every handler

Only with `Princz.Messaging` (not published yet). A filter runs around each handler of the host, for example to set the tenant or a log scope, or
to leave a message out:

```csharp
builder.Services.AddMessaging(m => m.Use<TenantFilter>() /* … */);

public sealed class TenantFilter(TenantAccessor tenants, ILogger<TenantFilter> logger) : IHandlerFilter
{
    public async ValueTask InvokeAsync<T>(T message, FilterContext context, HandlerNext next, CancellationToken ct)
    {
        if (message is not ITenantMessage { Tenant: var tenant })
        {
            await next.InvokeAsync();
            return;
        }
        if (tenants.IsClosed(tenant))
        {
            context.Skip("the tenant is closed");
            return;
        }
        using var scope = logger.BeginScope("Tenant {Tenant}", tenant);
        tenants.Current = tenant;                                       // an AsyncLocal reaches the handler
        await next.InvokeAsync();
    }
}
```

- **Order.** The first `Use` is the outermost. A filter that is named twice runs once.
- **Call `next` once and await it, or call `Skip`.** Anything else fails the message, with the reason in the log.
- **`Skip` means done.** The handler does not run, the message is acknowledged, and a repeated delivery runs nothing. It is counted in
  `inbox.messages_skipped` and logged as `Information` with your reason, so put no secret in it. What the filter itself recorded is committed.
- **A filter cannot save a failed message.** It sees the exception of the handler and can measure or log it, but the first error decides, also when a
  filter catches or replaces it. Otherwise half of the work of a handler could be committed, or a message could use up its attempts while the database is away.
- **It writes with the handler.** `context.Recording` is what an `IHandle<T>` gets, and `context.Transaction` what an `IHandleInTransaction<T>` gets;
  the other one is null. Code after `next` still runs before the commit, so it is no place to tell others that the work is done.
- **It runs whenever the handler does**, so again at a retry, and also for a `Faulted<T>`. Its time counts within the time limit of the handler.
- **Lifetime.** As for a handler: one instance for all messages when its constructor asks only for singletons, otherwise one from the scope of the
  handler. With a filter that needs a scope, every handler of the host gets one, which costs memory for each group.
- `HandlerTest` runs the handler alone, without filters.

### A message that its handler gives up on

Only with `Princz.Messaging` (not published yet). When a handler has failed for the last time, its message goes to the dead-letter queue, and other
services do not hear of it. With `PublishFaults()` the service that fails also sends a `Faulted<T>`:

```csharp
builder.Services.AddMessaging(m => m.PublishFaults() /* … */);          // shipping, which fails

public sealed class CancelOrder : IHandle<Faulted<OrderPlaced>>         // ordering, or any other service
{
    public ValueTask HandleAsync(Faulted<OrderPlaced> fault, MessageContext context, CancellationToken ct)
    {
        if (fault is { Queue: "shipping.ship-order", Message: { } order })
            context.Execute($"UPDATE orders SET status = 'cancelled' WHERE id = {order.OrderId}");
        return ValueTask.CompletedTask;
    }
}
```

- **It means "this queue gave up now".** Each queue that gives up sends its own, and somebody can still send the message again from the dead-letter
  queue. If it fails again, another `Faulted<T>` follows. Use `FaultedMessageId` as the key where you must act once.
- **`Message` is null** when the body is no `T` (`Reason` is `Unreadable`). `ExceptionType` names the error; its text is never sent.
- **It can be sent twice with one message id**, which the inbox of the subscriber removes. It is missing, with a line in the log and a count in `inbox.faults_not_stored`,
  when the database refuses it, or when a message that was sent again from a dead-letter queue fails while no fault can be stored. It is missing without
  either when two connections or processes in a row end during the last attempts. `ConnectionLost` also stands for a handler that failed while no fault
  could be stored.
- **There is none** for a message that is too large, damaged, without an id or with an unknown name, and none when a handler of a `Faulted<T>` fails.
- **Cost:** nothing for a message that succeeds. A dead letter costs one commit and one row with the message and about 400 bytes, so a
  subscriber with `MaxMessageBytes` needs room for that. The name of `T` has at most 119 bytes.
- **Sending a dead letter again:** "Move messages" of the management interface gives it all attempts. A shovel with the protocol `local` gives it one.
- **A dispatcher in a process of its own** needs `AddMessage<Faulted<T>>()` for each of them.

### One message without business data

A message that belongs to no business data, for example a request to rebuild a search index, needs no transaction of
yours. `IStandaloneOutbox` stores it in a transaction of its own and wakes the dispatcher:

```csharp
// using Princz.Outbox;
// standalone: the injected IStandaloneOutbox
await standalone.PublishInNewTransactionAsync(new RefreshSearchIndex(shopId), ct);
```

Register it once, for the database that your host dispatches:

```csharp
services.AddStandaloneOutbox(dataSource);         // Npgsql; with Split tables call AddOutboxStorageLayout too

services.AddStandaloneOutbox<ShopDbContext>();    // EF Core; the table layout comes from the model
```

Use one of the two; a second registration throws. Each works alone, also in a job process without a dispatcher, and needs
only the serializer and the registered message types.

**When not to use it.**

- Not for a message about business data. It stays when the business transaction rolls back. Use
  `outbox.For(db).Stage(message)` or `outbox.For(connection, transaction).InsertAsync(message)`. The library cannot notice
  your open transaction. Only a visible `TransactionScope` is refused.
- Not in an inbox handler. Publish through the session, so that the message and the marker commit together.
- Not for [a job that can run twice](#a-scheduled-job-that-can-run-twice).

An ordinary message gets a new event id for each call, so calling again sends a second message. To repeat a call after a
lost answer, make the id once and pass it to every attempt:

```csharp
// using System.Data.Common; using System.Runtime.ExceptionServices;
var eventId = OutboxMessageIds.New();              // once, before the first attempt
OutboxCommitUnknownException? unknown = null;
for (var attempt = 1; ; attempt++)
{
    try
    {
        if (attempt > 1) await Task.Delay(TimeSpan.FromSeconds(attempt - 1 + Random.Shared.NextDouble()), ct);   // not all at once
        await standalone.PublishInNewTransactionAsync(message, eventId, ct);
        return;
    }
    catch (OutboxCommitUnknownException ex) when (attempt < 3) { unknown = ex; }
    catch (DbException ex) when (ex.IsTransient && attempt < 3) { }   // for example: the server is still restarting
    // A later cancellation or error must not hide that an earlier attempt may have stored the message.
    catch (Exception ex) when (unknown is not null && ex is not OutboxCommitUnknownException)
    {
        // ex is not part of what is thrown, so log it here.
        ExceptionDispatchInfo.Throw(unknown);   // keeps its stack trace
    }
}
```

What a call means. The receipt holds the `EventId` and the `Result`:

| Result | Meaning |
|---|---|
| `Stored` | This call stored the message. |
| `AlreadyStored` | An earlier call stored the same message under this id. The two were compared. |
| `OutboxCommitUnknownException` | The insert was sent and its answer was lost, timed out or was canceled. The message may be stored, or may still be. `EventIds` holds the id, also one that the library made: repeat the call with it. |
| `InvalidOperationException` through the task | Another message is stored under the id, or the same message serialized to other bytes; the error says whether the type, the format, the content or the outside message id differs. Or the two cannot be compared, or the row stays hidden. This call stored nothing. |
| `OperationCanceledException` | Canceled before the insert was sent. This call stored nothing. |
| Another error, for example a transient `NpgsqlException` | This call stored nothing. An earlier attempt with an unknown outcome stays unknown. |

- **The comparison** covers the type, the format, the content before compression and the
  [message id from outside](#a-message-id-from-outside), so a new compression setting between two attempts changes nothing.
  To repeat a call with such an id, pass the same `EventId` and `MessageId` in the options. The trace and the correlation id are not compared. A serializer of your own that
  compresses must override `IOutboxSerializer.TryDecompress`; without it such a repeat fails instead of guessing.
- **The same bytes at every attempt.** A message that you repeat with its id must serialize to the same bytes each time. A
  value that is computed while it is serialized (a time, a random number), a `HashSet` that was built again, and other
  options or another version of the serializer can change them, and the call then fails as for another message. Do not
  answer that error with a new id: that stores a second message, and both are sent.
- **How long an id protects.** Only while the first row exists. After the dispatcher or the cleanup deleted it, the same
  id is stored and sent again, and only the inbox of a consumer still drops the copy. With `DeleteMessage` or `DeleteInline`
  that is right after the message was sent.
- **Mistakes are thrown by the call,** before there is a task: a type that is not registered, an empty id, an id out of
  range, an id that differs from the one of an `IOutboxEvent`, and a call inside a `TransactionScope`.
- **Repeats.** The call repeats nothing by itself, except once after `40001`, which a stricter default isolation level
  gives. The execution strategy of EF Core is not used, so both registrations throw the same errors and the loop works
  with both.
- **The time limit** of each round trip is the command timeout of the connection, or 30 s when that is 0. Silence while the
  insert is still being prepared is a transient `NpgsqlException`, because nothing was sent.
- **Triggers** that drop rows on the outbox tables are not supported.
- **With EF Core** each call takes a context from a new scope, or from your `IDbContextFactory<TContext>` when the scope has
  none, and gives it back after every outcome. Values that a request sets on its context, such as a tenant, are missing
  there. Do not use it for a context that chooses its database or schema from such a value.
- **The database role** needs `INSERT` and `SELECT` on the outbox tables. Do not pass a dispatch data source with
  `synchronous_commit=off`: a crash of PostgreSQL could lose a message that was reported as stored.

### A scheduled job that can run twice

A nightly job can start on two servers, or again after a crash. Each run makes a new event id, so no inbox recognises the
second message. Give each planned run a row with a unique key in a table of your own, and store it with the event:

```csharp
public sealed class JobRun
{
    public required string Job { get; init; }
    public DateOnly Day { get; init; }   // the day that the run is planned for
}

// In OnModelCreating. The filter below compares this name. The default name of EF Core would be PK_JobRuns.
modelBuilder.Entity<JobRun>().HasKey(r => new { r.Job, r.Day }).HasName("pk_job_runs");
```

```csharp
db.JobRuns.Add(new JobRun { Job = "daily-report", Day = day });
outbox.For(db).Stage(new GenerateDailyReport(day));
try
{
    await db.SaveChangesAsync(ct);
}
catch (DbUpdateException ex) when (ex.InnerException is PostgresException
    { SqlState: PostgresErrorCodes.UniqueViolation, ConstraintName: "pk_job_runs" })
{
    // Already done. Without this line every later save on this context fails in the same way and looks "already done" too.
    db.ChangeTracker.Clear();
}
```

- **One run for each save, on a context that holds nothing else.** The failed save stores none of the pending work, and
  `Clear()` forgets all of it. A second run or another change in the same save would be lost without an error. So never run this
  code in an inbox handler on [the context of the scope](#the-inbox-on-the-context-of-the-scope): `Clear()` would drop the work
  of the handler, and its marker would still commit.
- **The same run twice on one context,** the first time stored, throws "already being tracked" from `Add`. Nothing is staged
  then. Use a new context for each call, or do not ask twice.
- **The run row and the event go into the same save.** A run row that commits alone loses the message for good after a crash,
  because the next run finds the row and stops.
- **The key comes from the planned time,** not from the clock when the job starts. Quartz.NET has `ScheduledFireTimeUtc`;
  elsewhere calculate it from the schedule. An extra run that a person starts on purpose needs a key of its own.
- **Let every other error leave the job,** and start the next run on a new context. After a lost answer to the `COMMIT` the run
  may be stored. The next run then finds the run row, or does the work when nothing was stored. A retrying strategy
  repeats such a save by itself. EF Core chooses the order of the inserts, so if the outbox row goes first, the error names the
  key of the outbox table, the filter does not match, and the job fails although the run is stored.
- **Keep the run rows** for as long as a run can be repeated. The retention of the outbox does not matter here.
- **With Npgsql,** insert the run row with `ON CONFLICT DO NOTHING` in your transaction, and insert the event only when a row
  was inserted.

A job process of its own needs no dispatcher, but a dispatcher must run somewhere for this database.

### Layered applications

An application layer that must not reference EF Core or this library owns a small interface. The infrastructure implements
it on the context that the repositories use:

```csharp
public interface IIntegrationEvents { void Add<T>(T message) where T : notnull; }         // application layer

public sealed class IntegrationEvents(ShopDbContext db, IOutbox outbox) : IIntegrationEvents   // infrastructure
{
    public void Add<T>(T message) where T : notnull => outbox.For(db).Stage(message);
}
```

```csharp
services.AddScoped<IIntegrationEvents, IntegrationEvents>();
```

`Add` saves nothing: the event is stored by the save that stores the business change, or not at all. Call it before a
repository that saves by itself. Both must get the same context object from the scope. In an inbox handler that needs
[the inbox on the context of the scope](#the-inbox-on-the-context-of-the-scope).

Or the entities collect their events, and an interceptor stages them in the save that stores the entities:

```csharp
public interface IHasDomainEvents { List<object> DomainEvents { get; } }   // not mapped: Ignore(o => o.DomainEvents)

public sealed class DomainEventsInterceptor(IOutbox outbox) : SaveChangesInterceptor
{
    public override InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result)
    {
        StageEvents(eventData.Context!);
        return result;
    }

    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
        InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        StageEvents(eventData.Context!);
        return ValueTask.FromResult(result);
    }

    private void StageEvents(DbContext db)
    {
        foreach (var entity in db.ChangeTracker.Entries<IHasDomainEvents>().Select(e => e.Entity).ToList())
        {
            while (entity.DomainEvents.Count > 0)
            {
                outbox.For(db).Stage(entity.DomainEvents[0]);
                entity.DomainEvents.RemoveAt(0);   // a tracked row now: a repeated save must not stage it again
            }
        }
    }
}
```

```csharp
services.AddDbContext<ShopDbContext>((sp, o) => o.UseNpgsql(connectionString)
    .AddInterceptors(new DomainEventsInterceptor(sp.GetRequiredService<IOutbox>()))
    .UseOutbox(sp));   // after the interceptor that stages
```

An event leaves the list only when it is a tracked row of the context. When `Stage` throws, that event and the ones after it are
still on the list, and the save stores nothing. When the save itself fails, the rows stay tracked beside their entity, so
repeating the same save stores each event once.

**Load or create the entities again for each attempt that starts over.** After the first save an entity holds no events any
more. When a retry clears the tracker and adds the same object again, or adds it to a new context, it is stored without its
event, and there is no error.

### Testing code that publishes

- **EF Core.** Use a real context with `UseOutbox`. Right after `Stage` the event is a tracked row with its type and content, so
  code that stages and leaves the save to its caller needs no database:

  ```csharp
  new IntegrationEvents(db, outbox).Add(new OrderPlaced(orderId, 10m));

  var row = Assert.Single(db.ChangeTracker.Entries<OutboxMessageEntity>()).Entity;
  Assert.Equal(MessageTypeHelper.GetIdFromType<OrderPlaced>(), row.TypeId);
  Assert.Equal(new OrderPlaced(orderId, 10m), serializer.Deserialize(row.Content, typeof(OrderPlaced), row.ContentFormat, row.ContentEncoding));
  ```

- **Npgsql or Dapper.** The code needs PostgreSQL for its own SQL anyway. Give it the real `IOutbox` and a transaction of the
  test, read the outbox table in the same transaction, then roll back:

  ```csharp
  await using var transaction = await connection.BeginTransactionAsync(ct);
  var eventId = await outbox.For(connection, transaction).InsertAsync(new StockTaken(product, 2), ct);   // the code under test

  await using var stored = new NpgsqlCommand($"SELECT type_id FROM {table} WHERE id = $1", connection, transaction);
  stored.Parameters.AddWithValue(eventId);
  Assert.Equal(MessageTypeHelper.GetIdFromType<StockTaken>(), await stored.ExecuteScalarAsync(ct));
  await transaction.RollbackAsync(ct);
  ```

  `table` is `outbox.outbox_messages`, or `outbox.outbox_message_records` with `Split`. Code that commits by itself needs a
  database that the test may empty.
- **Layered code.** Replace your own interface, `IIntegrationEvents` above.
- **`IStandaloneOutbox`** can be replaced by a fake, and `OutboxCommitUnknownException` has a public constructor, so a retry loop
  can be tested without a server.

Do not replace `IOutbox` by a fake. Its handles are concrete, and a fake hides the mistakes that matter: a type that is not
registered, a context without `UseOutbox`, or a wrong transaction. Register the message types in the test, as at the start of the
application.

### EF Core save rules

For a typical operation, make the business changes, call `AddPendingMessage(dbContext, message)` for each event, then
call `SaveChangesAsync` once. The outbox interceptor takes the pending events when its save callback runs, and again
after each round of building rows, so an event enqueued while the rows are built (by a serializer, a `CorrelationId`
getter or a `ChangeTracker` handler) is written by the same save. An ambient event enqueued then stays with that
context, as if it had been added with the context-bound overload, also when building the rows fails. An event enqueued
after that, for example by a later interceptor, waits for the next save, while EF can write the business changes now.

1. **Enqueue every event for this save before the outbox interceptor's `SavingChanges` or `SavingChangesAsync` runs.**
2. **Register the outbox interceptor after interceptors that generate domain events.** For example, use
   `options.AddInterceptors(domainEventInterceptor).UseOutbox(serviceProvider)`.
3. **Keep serializers and event property getters side-effect-free.** They must not change tracked entities or enqueue
   more events. This includes the `OutboxMessageId` and `CorrelationId` getters.
4. **Do not call `SaveChanges` or `SaveChangesAsync` recursively** from outbox serialization or change-tracking callbacks.
5. **Propagate nested save failures.** Do not catch a failure and let the enclosing save continue. Roll back any
   transaction you own before retrying the operation.
6. **Do not clear the change tracker and go on with the same context after a failed save.** `ChangeTracker.Clear()` drops the
   rows, but not the events added with `AddPendingMessage(dbContext, message)`, so the next save on that context stores them.
   Repeat the same save, or use a new context. Only an inbox session that ends without a commit drops them for you. An event
   from `Stage` is a tracked row and goes with the others, so there clearing is enough before you do everything again.
7. **Never commit an outer transaction after a failed or canceled save.** EF Core undoes a failed save only with a
   savepoint. There is none in a `TransactionScope`, in a transaction joined with `EnlistTransaction`, or with
   `AutoSavepointsEnabled = false`. A part of the save then stays in the transaction, and a commit stores it (run, both
   layouts):
   - After a `DbUpdateConcurrencyException` the event is stored without its change. Default settings and one batch are
     enough.
   - After an error between two batches the first batch is stored. An order with a database-generated key and one line
     already gives two batches.
   - After a cancellation between two batches this also happens with a savepoint, because EF Core uses the canceled token
     for the rollback to it.

   Let the error leave the transaction, so that it is rolled back. Then do everything again with a new context, in a new
   transaction (rule 6 says when the same context will do). In the same transaction neither works: repeating only the save
   failed with 23505, and doing everything again stored too much, for example one change and two events after a conflict.

These are application responsibilities. Violations need not throw, but the interceptor refuses a save that would
leave an event without its outbox row. When a save fails inside the interceptor or inside EF (a row that cannot be
built, a database error, a cancellation, a save that another interceptor answers) and no save around it can still
write its events, the context is blocked: one outbox row without content stays tracked, or one is added. If the
application swallows the failure and the save around it goes on, PostgreSQL refuses that row (SQLSTATE 23502), the
save is rolled back, and the interceptor throws `InvalidOperationException`. Its inner exception is the failure that
blocked the context, or EF's exception when there is none. This holds whether or not the outer save has events of its
own, and inside a transaction that the application commits, nothing of the blocked save is stored. With Npgsql 11 a
`TransactionScope` completed after such a failure throws `TransactionAbortedException` when it ends; Npgsql 10 ends it
without an error. Nothing is stored in either case. The next save on
the same context ends the block and writes its context-bound events and the ambient events visible in its own flow
once; a new lease of a pooled context ends the block too.

Building the rows runs at most 64 rounds. A save in which every round enqueues another event fails with
`InvalidOperationException` and blocks the context. `SaveChangesAsync` checks its cancellation token before each round.
A nested `SaveChangesAsync` with a canceled token and no events of its own throws before it touches the save around it,
which still writes its events.

A save that an interceptor registered before the outbox interceptor answers writes nothing. When it brings events that
no running save covers, top-level or nested, it still builds their rows, so it fails on an event that cannot be built.
Since nothing writes those rows, the context is then blocked as described above, and the blocking row stays tracked:
`ChangeTracker.HasChanges()` is true after the save returns. Its answered count is never read as a write.

**Failure and retry limits.** Register the outbox interceptor after any interceptor that can throw in `SavingChanges`.
EF provides no failure callback for a throw in `SavingChanges` or `DetectChanges`, so an open attempt can survive until
the next save on the same context. An interceptor that suppresses the save can run on either side of the outbox
interceptor, subject to the `acceptAllChangesOnSuccess: false` limits below.

- A context discarded after a throw before EF's `try`, without another save, keeps its ambient messages claimed, and no
  other context writes them; context-bound messages end with their context, as on any discard. The same holds after one
  more save on that context that fails inside EF's `try` (the failed retry keeps its claims for the next save), after
  a nested save that an earlier interceptor suppressed while a later one threw in its `SavingChanges`, and when a nested
  save throws in its `SavingChanges`, the save around it swallows that and then fails itself. The last case includes a
  failure of a save nested one level deeper that the middle save does not swallow. The context's next save ends the
  attempt and retries the messages; save again on the same context instead of retrying on a new one.
- Under [`UseCommitWithInsert()`](../README.md#ef-core-usecommitwithinsert) the rule that the next save on the same
  context writes the kept events once does not hold for an error raised after an insert-only batch ran (a lost
  connection, a row a trigger dropped, a command interceptor that throws): the rows can already be committed, so that
  save fails with a unique violation or writes the rows twice. Check what was stored before saving again.
- The two overloads without a context (`AddPendingMessage(message)` and the one with a `Type`) are obsolete (warning
  `OUTBOX001`), because they can lose an event without an error. Use `AddPendingMessage(dbContext, message)`. Until you
  have changed a call, make it from application code, not from inside an `async` interceptor or event handler: an `async`
  method restores the caller's `AsyncLocal` value when it returns, so the message is dropped. The same holds for any `async` method that adds an ambient message and saves, when that save fails and its caller
  saves again: the caller's save does not see the message and writes the entity without it. Use the context-bound
  overload there.
- A nested save that fails before it reaches the outbox interceptor, in an earlier interceptor's `SavingChanges`, is not
  seen: its events wait for the next save, and the save around it can commit the nested code's business changes.
- A `ChangeTracker.Tracking` handler that throws while the interceptor adds the blocking row leaves the context blocked
  without that row, so a save around it can commit without the events.
- With `SaveChanges(acceptAllChangesOnSuccess: false)`, a nested save re-inserts every entity EF left `Added`, outbox rows
  included, and fails with 23505: do not save again from `SavedChanges` in that mode.
- With `acceptAllChangesOnSuccess: false`, a suppressor registered after the outbox interceptor that returns a count
  at least as large as the outbox rows is read as a save, and an interceptor that throws from `SavedChanges` after the
  write releases the ambient messages although their rows were written.

## Inbox transactions

Use `AddInboxServices<TContext>()` for EF or `AddNpgsqlInboxServices(dataSource)` for
direct Npgsql. Deduplication lives entirely in the database transaction; there is no
Redis layer. With MassTransit, derive consumers from the `InboxConsumer<T>(IInboxRepository, ILogger)`
constructor; with another client, call `InboxProcessor.ProcessAsync` (below). The durable marker
stays uncommitted during processing.
Failure, disposal or connection loss rolls it back so redelivery can retry. A connection lost during `COMMIT` can leave it
committed; the redelivery then finds the marker and skips the handler.

Inbox rows are the deduplication record, so `InboxRetentionDuration` must cover every way a
message can arrive again. `ReplayAsync` resends a dead letter whose id is at most `ReplayWindow` old (by default
`FailedRetentionDuration`, 30 days). An older one fails with `OutboxReplayTooOldException` and stays stored. The age is that
of the message and not of its failure, because a replay cannot reset it. `ReplayManyAsync` has the same limit and leaves older
ones stored. If the consumer's inbox row was already
deleted, the replayed message is processed a second time. `InboxRetentionDuration` therefore defaults to 32 days, which
leaves 2 days of margin. Validation rejects a value below `ReplayWindow`, and the cleanup service logs a warning at its
start when the margin is less than 2 days. When
producer and consumer are different services, set the consumer's inbox retention yourself; validation only sees one
service's options. Equal values are the minimum that validation accepts, not a safe margin: the marker is written before
the message is dead-lettered, so cleanup deletes it first. Make the inbox retention longer than the producer's replay
window by the longest outage, retry and queue time you expect. The default is no guarantee either: a message that waits
longer than the margin, or a published row that you send again after 32 days, is processed a second time.

Registering the inbox does not delete old markers. Run `AddOutboxCleanupService()` in at least one host for each database.
Several replicas may run it at the same time: they skip each other's rows, and partition maintenance takes a lock. More
than one only repeats some queries. Give all of them the same retention settings, because each host computes its own
limits and the shortest one wins. It needs an `IOutboxRetention`, which `AddNpgsqlOutboxServices` and
`AddOutboxServices<TContext>` register. A service that only consumes registers one itself; without it the host does not
start: `services.AddSingleton<IOutboxRetention>(new NpgsqlPooledOutboxStore(dataSource));`. Set
`Layout = OutboxStorageLayout.Split` on that store if the database was created with `outbox-split.sql`, and `Schema` if the
service has [a schema of its own](#several-services-in-one-database). The cleanup also reads the outbox tables, so create the
whole schema, not only `outbox.inbox_messages`.

Override `ConsumeMessage(T message, IInboxProcessingSession session, CancellationToken ct)`
for atomic business writes. EF handlers use `session.DbContext` (an extension property in the namespace
`Princz.Outbox.Persistence.EFCore`; null for a session that is not an EF one); direct Npgsql handlers
enlist commands in `session.Transaction` on its connection. The consumer saves and
commits the marker and enlisted business writes together. Handlers must not commit or
dispose that transaction/context themselves, and must not
[swallow an SQL error](#an-sql-error-in-an-inbox-handler). Unrelated connections and external effects
require their own idempotency. `AddInboxServices()` (no type argument) shares the scope's
`OutboxDbContext` with the handler, and a failed attempt clears its change tracker; use
`AddInboxServices<TContext>()` for a dedicated context. An injected `TContext` is then another instance: what it saves commits
apart from the marker and can be written twice, so write only through `session.DbContext`. When injected services do the work,
[share the context of the scope](#the-inbox-on-the-context-of-the-scope). The dedicated context comes from `IDbContextFactory<TContext>`;
registering it with `AddPooledDbContextFactory<TContext>` is an opt-in that reuses context instances. It allocated 42 to 45 KB
less per message in every measured pair. [Pooled EF inbox context](performance/options.md#pooled-ef-inbox-context)
has the measurement, the conditions, and which handlers join the dedicated context's transaction.

The dedup key is the message's outbox id (uuid) plus the consumer's `ConsumerId`, a stable
32-bit hash of its full type name. Renaming or moving a consumer class changes the id, so
messages still inside the inbox retention window would be processed again; two consumers
of one message whose names collide would share markers. Give each consumer a fixed name at startup, before the bus
starts:

```csharp
InboxConsumerId.Name(typeof(ShipOrderConsumer), "Shop.Shipping.ShipOrderConsumer");
```

For a consumer that already has markers, use the full type name that it has today: the id then stays the same, and so do
the markers. For a closed generic class, `Type.FullName` is not that name, because it has the assembly versions of the type
arguments. `Name` refuses it, and the error says the name to use. An `InboxConsumer<T>` without a name logs that name once, at its first message (`InboxBatchConsumer<T>` has no
logger and does not). After that, rename or move the class and leave the name as it is. Every use of
`InboxConsumerId.Of(typeof(X))` returns the id of the name, in an `InboxFilter<T>` or with another client too. The start fails with
`InvalidOperationException` when two named consumers of one process have the same id, or when a name comes after the
consumer's first use. A collision with a consumer without a name is found when both have been used, and two consumers without names
are not compared. An override of `ConsumerId` with a fixed value still works, and the name does not change it.
`InboxConsumerId.Of(typeof(X))` is X's default `ConsumerId`, so a consumer
that moves between MassTransit and another client keeps its markers when it passes the old type's
id, or the value of its override.

With a retrying EF execution strategy such as `EnableRetryOnFailure()`, `InboxProcessor` (and so
`InboxConsumer`) runs the claim, handler and commit as one retriable unit. A transient failure can therefore
run the handler again within one delivery, with its database writes and its context-bound events rolled back first, so
external effects need the same idempotency that redelivery already requires. Use
`InboxProcessor` rather than `BeginProcessingAsync`; code that calls `BeginProcessingAsync`
directly must do so inside `ExecuteProcessingAsync`.

### Change data and publish an event in an EF Core handler

A consumer often answers with an event of its own. In this example the stock service reserves stock for an order and
answers with `StockReserved` or `StockRejected`. The inbox marker, the stock change and the answer commit in one
transaction. A crash loses none of them, and a redelivery neither reserves nor answers twice.

```csharp
// using Princz.Outbox; using Princz.Outbox.Persistence.EFCore; using Princz.Outbox.Persistence.Npgsql;
// using Princz.Outbox.Transport.MassTransit;
services.AddOutboxWriter(o => o.Serializer = new SystemTextJsonOutboxSerializer(new(JsonSerializerDefaults.Web)));
services.AddDbContextFactory<StockDbContext>((sp, options) => options.UseNpgsql(connectionString).UseOutbox(sp));
services.AddInboxServices<StockDbContext>();
// One host for each database also sends the answers: AddOutboxServices<StockDbContext>(), a publisher,
// AddOutboxProcessorBackgroundService() and AddOutboxCleanupService().

public sealed class OrderPlacedConsumer(IInboxRepository inbox, IOutbox outbox, ILogger<InboxConsumer<OrderPlaced>> logger)
    : InboxConsumer<OrderPlaced>(inbox, logger)
{
    protected override async Task ConsumeMessage(OrderPlaced message, IInboxProcessingSession session, CancellationToken ct)
    {
        var db = session.GetDbContext<StockDbContext>();
        // The statement decides. Two orders for the last piece wait for each other, and the second one changes no row.
        var changed = await db.Stock
            .Where(s => s.ProductId == message.ProductId && s.Quantity >= message.Quantity)
            .ExecuteUpdateAsync(set => set.SetProperty(s => s.Quantity, s => s.Quantity - message.Quantity), ct);

        if (changed == 1)
            outbox.For(db).Stage(new StockReserved(message.OrderId));
        else
            outbox.For(db).Stage(new StockRejected(message.OrderId));
    } // the consumer saves and commits; do not commit here
}
```

- **The received message implements `IOutboxEvent`.** `InboxConsumer<T>` and `InboxFilter<T>` read the message id from it. The
  answers need no interface.
- **Let one statement read and decide.** Another handler may change the same row at the same moment, on another endpoint. The
  inbox does not help there, because the two messages have different ids. A row that is read first and saved later can be
  decided on an old state. Use a condition in the statement, `UPDATE ... RETURNING`, or `SELECT ... FOR UPDATE`.
- **A refusal is a result, not an error.** Too little stock publishes `StockRejected` and returns. An exception would
  bring the message back again and again, and the order service would get no answer.
- **Use the context of the session for the rows and for the event.** An event on an injected context is not stored with this
  transaction.
- **An order with several lines** needs a savepoint before the first line, and a rollback to it before the refusal is
  added. Otherwise the lines that were already reserved commit together with the refusal. See the next section. Or lock and check
  all rows first, always in the same order.
- **The order service handles the answer with an inbox of its own.** It changes the order only while the order still
  waits. When it has already given the order up, it answers a late `StockReserved` with an event that releases the stock.
  It also needs its own check for orders that never get an answer, because the library has no timeouts.

`PaymentCapturedConsumer` in the [Shipping sample](../samples/Shipping.Consumer/OrderPlacedConsumer.cs) is a complete
example with its registration and dispatcher. For the Npgsql repository, see
[Inbox handlers on the Npgsql repository](#inbox-handlers-on-the-npgsql-repository).

### The inbox on the context of the scope

`AddInboxServices<TContext>()` gives the inbox a context of its own, so repositories and other services that inject
`TContext` work outside its transaction. `AddInboxServicesOnSharedContext<TContext>()` lets the inbox use the context of the
scope instead. It takes any `IOutboxDbContext` that is registered as scoped, as `AddDbContext` does:

```csharp
services.AddDbContext<ShopDbContext>((sp, o) => o.UseNpgsql(connectionString).UseOutbox(sp));
services.AddInboxServicesOnSharedContext<ShopDbContext>();
services.AddScoped<IIntegrationEvents, IntegrationEvents>();
services.AddScoped<IssueInvoice>();
```

```csharp
public sealed class IssueInvoice(ShopDbContext db, IIntegrationEvents events)
{
    public void Handle(string number)
    {
        db.Invoices.Add(new Invoice { Number = number });
        events.Add(new InvoiceIssued(number));
    } // no commit here: the inbox saves and commits
}
```

```csharp
await using var scope = provider.CreateAsyncScope();   // one for each delivery
var inbox = scope.ServiceProvider.GetRequiredService<IInboxRepository>();
var handler = scope.ServiceProvider.GetRequiredService<IssueInvoice>();
await InboxProcessor.ProcessAsync(inbox, messageId, InboxConsumerId.Of(typeof(IssueInvoice)),
    static (state, _, _) =>
    {
        state.handler.Handle(state.number);
        return ValueTask.CompletedTask;
    }, (handler, number), logger, ct);
// Acknowledge the delivery here.
```

The invoice, the event and the marker commit together, or none of them. A repeated delivery skips the handler.

- **One scope for each delivery, and a scoped context.** A context that is registered as transient is refused when the inbox is
  resolved, because the handler would write on another object.
- **Load, change and stage nothing on this context before the claim.** The delivery throws
  `InvalidOperationException` when the context already tracks an entity or holds an event: it can be out of date, and a failed
  attempt clears the whole change tracker. That includes a second message in the same scope, and middleware that loads something
  on this context first: give that a context of its own, or read with `AsNoTracking()`. MassTransit gives each
  delivery and each group a scope of its own.
- **With `EnableRetryOnFailure()` no injected service may keep an entity.** A retry runs the handler again in the same scope. A
  repository that keeps a loaded entity in a field gives the second attempt an object that the context no longer tracks: its
  change is lost, its event is sent, and there is no error. When you cannot rule that out, leave `EnableRetryOnFailure()` out and
  use a retry of the endpoint or a redelivery, which start each attempt in a new scope.
- **No service in the handler may call `ChangeTracker.Clear()`.** It drops what the others changed and staged, and the marker
  still commits.
- **`AddInboxServices()` without a type argument** also uses the scope's `OutboxDbContext`, but checks neither of the first two
  rules. A transient context, or an entity loaded before the claim and then retried, loses work there without an error. Use
  `AddInboxServicesOnSharedContext<OutboxDbContext>()` to get the checks.
- `session.GetDbContext<TContext>()` returns the same object, so handlers of both kinds can stand side by side.
- An unknown commit keeps EF Core's own error, as in every inbox session. Do not acknowledge then: the redelivery finds the marker
  and skips the handler, or does the work when nothing was stored.

### An SQL error in an inbox handler

PostgreSQL aborts the whole transaction when a statement fails. It then refuses every further statement (SQLSTATE 25P02)
and answers `COMMIT` with a rollback, not with an error. So a handler that catches the error and returns has lost its
work, marker included. The delivery therefore fails with an `InvalidOperationException`, or with EF Core's `DbUpdateException`
when an EF session still had rows or events to save. The inner exception is the `PostgresException` 25P02 in both cases. The
message is not acknowledged: the broker delivers it again, or MassTransit moves it to the `_error` queue when the endpoint has
no retries left. In a group (`ProcessBatchAsync`, `InboxBatchConsumer<T>`) the whole group fails.

- **Let the error leave the handler** when the work cannot continue. A redelivery then runs it again.
- **Avoid the error** when it is expected. `ON CONFLICT DO NOTHING` inserts a row that may exist already. A condition in the
  statement (`UPDATE ... WHERE quantity >= $1`) decides a refusal by the number of changed rows.
- **Set a savepoint** when the statement may fail and the handler goes on: `await session.Transaction.SaveAsync("step", ct)`
  before it, and `await session.Transaction.RollbackAsync("step", ct)` after the error. Do the same when the handler has
  already changed rows and then decides to refuse the message, because those changes would commit with the refusal. In an EF
  session the savepoint undoes only what was sent to the database. Tracked entities and events added with
  `AddPendingMessage(dbContext, message)` are still saved, so add them after the decision.
- **A failed `SaveChangesAsync`** that the handler called itself leaves the transaction usable when EF Core could roll back to
  the savepoint it sets before such a save. With `AutoSavepointsEnabled = false` it sets none, and the transaction is
  aborted, or it still holds a part of the save, for example the event without its change after a conflict. It also stays aborted when the save is canceled while its statement runs, because EF Core uses the same token for
  its rollback to the savepoint. In all these cases the events of the failed save stay with the context. Do not clear the
  change tracker and go on: the rows are then gone, but the session's save still stores the events added with
  `AddPendingMessage`. Let the error leave the handler.

**A save that leaves work behind.** An EF Core interceptor can answer a save itself
(`InterceptionResult<int>.SuppressWithResult`), and EF Core then writes nothing. When the session's own save leaves rows
or events unsaved in this way, or an interceptor adds rows after it, the delivery fails with an
`InvalidOperationException` that begins with "The save before the commit left changes or events unsaved", and nothing is stored. An EF Core unit of work
(`IOutboxUnitOfWork`) checks the same. One case is not seen: an interceptor that answers the save and also clears the
change tracker or accepts the changes. From outside it looks like an interceptor that wrote the rows itself. Do not use such an
interceptor on the context of an inbox session.

**A unit of work without an event** has the same check for an aborted transaction. After an ignored SQL error its
`CommitAsync` throws `InvalidOperationException` instead of reporting success for a rollback. With an event the insert itself fails.

When an EF session ends without a commit, the context loses its tracked entities and the events added with
`AddPendingMessage(dbContext, message)`, also those that were there before the claim. The next attempt or message on the
context starts empty. This covers sessions only. A claim in your own transaction
([below](#claiming-on-your-own-transaction)) has none: use a new context for each attempt there, and do not commit after a
swallowed error.

**Cost.** The Npgsql session sends a check in front of the `COMMIT`, in the same round trip. The first delivery on each
physical connection needs one more, to prepare it. Npgsql's traces and command metrics count one more command per delivery.
The EF session and the EF unit of work set a savepoint before every commit. Nothing rolls back to it: an aborted transaction
refuses it, and that is the check. It costs no round trip, because Npgsql sends it together with EF Core's `COMMIT`, and it is
not counted as a command. When it fails, Npgsql closes that connection. It also finds an SQL error that a `SaveChanges` override
or an interceptor swallowed after the rows were written. One case is left: a transaction interceptor that runs SQL of its own
while EF Core is already committing (`TransactionCommitting`) and ignores its error. Let such an error leave the interceptor. The connection string of an inbox must not set `Multiplexing=true`, because Npgsql cannot prepare
statements with it. Behind PgBouncer in transaction mode, `max_prepared_statements` must not be 0, the default before
PgBouncer 1.24.

### A database restart on a MassTransit endpoint

An endpoint without a retry policy moves a delivery to its `_error` queue on the first exception, so while PostgreSQL
restarts it moves healthy messages there as fast as their connections fail. Put this policy on the receive endpoint of
every consumer, `InboxConsumer<T>`, `InboxBatchConsumer<T>` and the filter below alike:

```csharp
cfg.ReceiveEndpoint("order-placed", e =>
{
    e.UseMessageRetry(r =>
    {
        r.Interval(30, TimeSpan.FromSeconds(2)); // 30 retries, with two seconds between attempts
        r.Handle<Exception>(NpgsqlOutage.IsDatabaseAway);
    });
    e.ConfigureConsumer<OrderPlacedConsumer>(context);
});
```

- **The retry filter**, `NpgsqlOutage.IsDatabaseAway` of `Princz.Outbox.Persistence.Npgsql`, covers connection socket
  or I/O errors and SQLSTATE 57P01 (admin shutdown), 57P02 (crash shutdown) and 57P03 (cannot connect now).
  Npgsql also classifies deadlocks (40P01), serialization failures (40001), `lock_not_available` (55P03), disk full
  (53100), too many connections (53300) and client timeouts as transient.
  Choose their retry and backoff policies separately from this database restart policy. None of them ends when the
  server is back: a deadlock or a serialization failure ends with the other transaction, so retry it at once, and the
  others last as long as their cause.
- **How long it covers.** The 30 waits add up to 60 seconds, plus the time of the attempts themselves. A longer interval
  or more retries cover a longer outage.
- **A timeout is not covered.** A server that does not answer at all (host lost, network cut, server frozen) fails with
  a connection or command timeout. The policy does not retry it, and the delivery goes to the `_error` queue on the
  first one, as deadlocks, a full disk and the other errors above do.
- **With EF `EnableRetryOnFailure()`** the execution strategy retries first, inside one attempt, and then throws
  `RetryLimitExceededException` with the last failure as `InnerException`. `IsDatabaseAway` looks inside it, so the endpoint
  retries after EF gives up. With the default `EnableRetryOnFailure()` one attempt takes about a minute while the server
  refuses connections, so the 31 attempts cover about half an hour. That is longer than RabbitMQ's default
  acknowledgement timeout of 30 minutes. Use fewer retries here, or a smaller `maxRetryCount` and `maxRetryDelay` in EF.
- **With `InboxFilter<T>`** a retried attempt publishes no fault. When the last attempt fails in the consumer,
  MassTransit publishes `Fault<T>`. When it fails in the filter, before the consumer runs or at the commit, as in an
  outage, MassTransit publishes `ReceiveFault` instead, so consume that too if you react to faults.
- **After the last attempt** MassTransit's default error pipeline moves the failed delivery to the `_error` queue and
  publishes the fault (`Fault<T>`, or `ReceiveFault` for a failure in `InboxFilter<T>`). Move those messages back once
  the database is up.
- **What a waiting delivery costs.** It keeps its prefetch slot and stays unacknowledged on the broker, so at most
  `PrefetchCount` deliveries wait per consumer. RabbitMQ's acknowledgement timeout defaults to 30 minutes. Up to
  RabbitMQ 4.2 it closes the channel, which returns all of its unacknowledged deliveries to the queue. From 4.3 it
  applies only to quorum queues: the messages return to the queue, and the broker cancels the consumer if the client
  announces `consumer_cancel_notify`, as RabbitMQ.Client 7 does, and otherwise closes the channel.
  [RabbitMQ acknowledgement timeout](https://www.rabbitmq.com/docs/consumers#acknowledgement-timeout).
- **The guarantee.** A retry can run the handler again. The inbox commits the marker and database writes together,
  so a retry after a successful commit skips the handler while the marker exists. External effects need their own idempotency.

Measured on RabbitMQ 4.4 with a quorum queue, 2,000 queued messages and PostgreSQL 17 stopped for 10 s after about a
quarter was processed: without the policy 1,457 healthy messages (single messages) and 1,264 (groups of 8) went to the
`_error` queue in one run each; with it none did in three runs each, every message was processed and no business row was
written twice. `ConsumerOutageTests` repeats this with 400 messages.

### A MassTransit filter instead of the base class

`InboxFilter<T>` (`Princz.Outbox.Transport.MassTransit`) gives a plain `IConsumer<T>` the same deduplication without
deriving from `InboxConsumer<T>`. It runs `InboxProcessor.ProcessAsync` around the rest of the consumer's pipe. Add it to
one consumer's message pipe and pass that consumer's id, because the message pipe runs before the consumer factory and
does not know the consumer type:

```csharp
services.AddDbContext<ShippingDbContext>(o => o.UseNpgsql(connectionString));
services.AddInboxServicesOnSharedContext<ShippingDbContext>(); // the repository and the consumer share the scope's context
services.AddMassTransit(x => x.AddConsumer<ShipOrderConsumer>((context, c) =>
    c.Message<OrderPlaced>(m => m.UseFilter(
        new InboxFilter<OrderPlaced>(context, InboxConsumerId.Of(typeof(ShipOrderConsumer)))))));
```

The filter gets the delivery's consume scope and resolves `IInboxRepository` from it, and the consumer factory reuses
that scope. With `AddInboxServicesOnSharedContext<TContext>()` the repository and a consumer that injects the scoped
`TContext` use one context, so the consumer's changes, including its own `SaveChangesAsync`, join the claim's transaction and
commit with the marker. `AddInboxServices<TContext>()` gives the repository a context of its
own, so the consumer's writes would commit apart from the marker. The filter is EF only for business writes: with the
Npgsql repository an `IConsumer<T>` cannot reach the session's transaction, so keep `InboxConsumer<T>` there. Two
consumers of one message each need their own filter and id. `Guid.Empty` fails the delivery before any database work,
as for `InboxConsumer<T>`. Two things differ from `InboxConsumer<T>`:

- A duplicate skips the consumer, and the filter reports the delivery consumed itself (consumer type
  `InboxFilter (duplicate)`), so MassTransit acknowledges it instead of moving it to the endpoint's `_skipped` queue.
- A retrying execution strategy (`EnableRetryOnFailure()`) runs the consumer again after a transient failure, and
  MassTransit's consumer step publishes a `Fault<T>` for every failed attempt, also when a later attempt succeeds. Use
  MassTransit's `UseMessageRetry` with the filter instead: it holds back the faults of the attempts it retries and
  publishes one only when the last attempt fails. For an outage, use [the policy above](#a-database-restart-on-a-masstransit-endpoint).

#### Ordinary messages

`InboxFilter<T>`, `InboxConsumer<T>` and `InboxBatchConsumer<T>` take any message class, not only one with
`IOutboxEvent`. The key's message half then is MassTransit's original message id: the header `MT-OriginalMessageId`, else
the message id (`GetOriginalMessageId()`). A message with `IOutboxEvent` keeps its `OutboxMessageId` as the key, so the
markers it already has stay valid.

- **Redeliveries are duplicates.** `UseScheduledRedelivery` sends each redelivery with a new message id and the first one
  in `MT-OriginalMessageId`. `UseDelayedRedelivery` (without `ReplaceMessageId`) and a message moved back from the error
  queue keep the id. Once the first delivery committed, all three are skipped, also when another consumer of the same
  endpoint failed and caused the redelivery (`InboxOrdinaryMessageTests`, RabbitMQ 4.4, both table layouts).
- **A message without an id fails.** With neither a message id nor the header, the delivery fails with
  `InboxMessageIdMissingException`, an `ArgumentException`, before any database work. In a batch, it fails the whole
  batch. Give such a producer a message id.
- **Redelivery must ignore that exception.** `UseScheduledRedelivery`, and `UseDelayedRedelivery` with `ReplaceMessageId`,
  send the redelivery with a new message id and, when there was no first id, without `MT-OriginalMessageId`. The inbox
  would take that new id as the key, and each delivery of the same bytes would run the effect. Add
  `r.Ignore<InboxMessageIdMissingException>()` to such a redelivery; the message then goes to the error queue. For the
  envelope, the inbox also refuses a scheduled redelivery (`MT-Redelivery-Count` and `MT-Scheduling-TokenId`) without
  `MT-OriginalMessageId`; raw JSON carries no such sign, so there only the `Ignore` protects the effect. `UseDelayedRedelivery`
  without `ReplaceMessageId` keeps the missing id and fails again. (`InboxOrdinaryMessageTests`.)
- **The key must stay the same for every delivery.** A producer that makes a new id for each attempt of one message lets
  every attempt through. Random ids are accepted, but a random id costs the inbox index more than a time-ordered one.
- **The age.** `inbox.message_age_at_handler` uses MassTransit's sent time for an ordinary message and counts a message
  without a sent time in `inbox.message_age_unknown`. For raw JSON, MassTransit reads the sent time from the message id, so
  the age is known only for NewId ids: other ids, UUIDv7 among them, normally count as unknown, and a few random ids record
  an age without meaning. A scheduled redelivery has the time it was sent again; a delayed redelivery of the envelope keeps
  the first sent time, so its age includes the redelivery delay.

**Configure retries and redelivery on the receive endpoint, never on the consumer.** On the endpoint the retry is outside the filter: a
failed attempt rolls back, and the next one claims the marker again in a new scope and transaction.

```csharp
x.AddConfigureEndpointsCallback((context, name, endpoint) => endpoint.UseMessageRetry(r => r.Immediate(3)));
// or endpointConfigurator.UseMessageRetry(...) in the consumer's ConsumerDefinition
```

MassTransit puts a retry from `c.UseMessageRetry(...)` (`consumerConfigurator` in a definition) inside the filter, whatever
the order of the calls, so all attempts share one claim, one transaction and one `DbContext`:

- `UseMessageRetry` on the consumer: what a failed attempt saved is not rolled back and commits with the attempt that
  succeeds, so the business rows are written twice under one marker, without a fault. After an SQL error outside
  `SaveChanges` the transaction is aborted, so the retries fail too (`25P02`) and the delivery faults with nothing
  committed.
- `UseDelayedRedelivery` or `UseScheduledRedelivery` on the consumer: it handles the exception inside the filter, so the failed attempt's writes
  commit with the marker, and the redelivery is skipped as a duplicate. The message is never processed completely.

The filter does not detect either placement. `InboxConsumer<T>` claims inside the consumer, so both placements are outside
its claim.

**Do not use the filter beside MassTransit's own `UseEntityFrameworkOutbox` on the same context.** Both open a transaction
on the context, so every delivery fails, because the connection is already in a transaction. Use one of the two.
[Switching from MassTransit's outbox](switch-from-masstransit.md) moves a running service from one to the other.

### Wolverine handlers

`Princz.Outbox.Inbox.Wolverine` puts the inbox around the message handlers of a Wolverine host. One call does it, and the
handlers stay as they are. It works over EF Core and needs no particular Wolverine transport:

```csharp
builder.Services.AddOutboxWriter(o => o.Serializer = new SystemTextJsonOutboxSerializer(new(JsonSerializerDefaults.Web)));
builder.Services.AddDbContext<ShippingDbContext>((sp, o) => o.UseNpgsql(connectionString).UseOutbox(sp)); // has the inbox table
builder.Host.UseWolverine(opts =>
{
    opts.PersistMessagesWithPostgresql(connectionString, "wolverine"); // WolverineFx.Postgresql; Wolverine's transaction needs it
    opts.UseEntityFrameworkCoreTransactions();                         // WolverineFx.EntityFrameworkCore, in its default Eager mode
    opts.UseHandlerInbox<ShippingDbContext>();
    opts.UseRuntimeCompilation();                                      // WolverineFx.RuntimeCompilation, unless the code is generated in advance
    opts.UseRabbitMq(new Uri(rabbitUri));
    opts.ListenToRabbitQueue("shipments");
});

public static class ShipOrderHandler
{
    public static void Handle(OrderPlaced message, ShippingDbContext db)
    {
        var shipment = new Shipment(message.OrderId);
        db.Add(shipment);
        OutboxSaveChangesInterceptor.AddPendingMessage(db, new OrderShipped { OrderId = message.OrderId });
    } // Wolverine saves and commits
}
```

Wolverine opens a transaction on the context, the inbox claims its marker in it, and then the handler runs. The marker, the
handler's changes and its staged events commit together or not at all. A second copy of the message is acknowledged and
runs nothing. `UseHandlerInbox` also calls `AutoApplyTransactions()`. The transaction and the claim come before all middleware
of the handler: that of the host's policies, of `[Middleware]` and other attributes, and of a `Configure(HandlerChain)` method.
So a duplicate runs none of it.

**The message id.** For an event of this library (`IOutboxEvent`) the key is the id in its body. For any other message it is
the id that the transport delivered. A message without a usable id fails before the handler runs and goes to the dead letter
queue. That includes a message for which Wolverine makes up a new id at each delivery, because a second copy would not be
recognised:

- On RabbitMQ and Azure Service Bus, a message whose message id is missing or not a GUID.
- On Kafka, a record without Wolverine's `id` header, so each record of a `ReceiveRawJson<T>()` listener. With `UseDurableInbox()`
  Wolverine derives a lasting id from the place of the record in the topic, and the inbox uses that one.
- On MQTT, a message without Wolverine's `id` property.
- With `InteropWithCloudEvents()`, an event whose `id` in the body is not a GUID. A GUID there is the key, whatever `message_id` says.

On Amazon SQS Wolverine derives a lasting id from the one of the broker, so nothing is refused. The listener finds a made-up id by
mapping such a message twice. It does that for a mapper of your own too, except for one that implements `ISqsEnvelopeMapper` or a
mapper of your own for Pulsar: those must not make up an id.

**The consumer number** is `InboxConsumerId.Of(handlerType)`, as for the other consumers. It changes when the class is renamed or
moved, and old messages would then run again. `InboxConsumerId.Name` keeps it, when you call it before the host starts. Or give
the old number for such a class. Null is for a handler that stays outside:

```csharp
opts.UseHandlerInbox<ShippingDbContext>(handler =>
    handler == typeof(ShipOrderHandler) ? 1234567                 // the number it had under its old name
    : handler == typeof(ShowStatusHandler) ? null                 // no inbox
    : InboxConsumerId.Of(handler));
```

**A handler must not return a message.** Wolverine publishes a returned (cascading) message itself, not through this outbox.
On an endpoint that is not durable it sends it only after the commit. In a test that stopped the handling right after the
commit, the returned message was lost: the next delivery found the marker and skipped the handler. So a handler that
returns a message, or `OutgoingMessages`, stops the start of the host, also when only its `Before` or `OnException` method
returns `OutgoingMessages`. Stage it as an outbox event, as above. The same
loss is possible for a message that a handler sends through an injected `IMessageBus` or `IMessageContext`, or through a returned
`ISideEffect` that publishes. The start cannot see that, so do not do it.

**The start of the host fails** with a message that names the handler and the way out for:

- two handler classes with one consumer number
- several handler classes that share one transaction. Set `MultipleHandlerBehavior.Separated`
- separated handlers of a message that is not an `IOutboxEvent`. Wolverine relays the message to a local queue for each handler
  and gives each copy a new id
- two handlers that get the same message from two broker queues, also when only one of them has the inbox, while
  `opts.Durability.MessageIdentity` is `IdOnly`, the default. Wolverine's own store then knows a message by its id alone and
  would refuse or drop the second one. Set `MessageIdentity.IdAndDestination`; it changes the primary key of Wolverine's inbox table
- a message of a global partitioning (`MessagePartitioning.GlobalPartitioned`) that is not an `IOutboxEvent`. Wolverine publishes it
  again with a new id when it arrives on a queue outside the partitioning
- a handler object added with `AddMessageHandler` or `AddStickyHandler(messageType, handler)`, which Wolverine calls without middleware
- domain events that Wolverine publishes (`PublishDomainEventsFromEntityFrameworkCore`). It sends them after the save and not through
  this outbox, so a stop after the commit loses them
- a saga, a batch handler (`T[]`, or the type of your own batcher), `[NonTransactional]`, or a handler that uses another `DbContext`.
  A context that only the factory of a registration resolves (`AddScoped(sp => ...)`) is not found
- Wolverine's Lightweight mode, a `DbContext` that Wolverine creates for each tenant, or no message store in the database. A context
  with `EnableRetryOnFailure()` is refused by Wolverine itself

**The handler must leave the transaction to Wolverine.** When it catches an SQL error and goes on, or rolls back, closes or
replaces the transaction, the delivery fails and Wolverine saves nothing more
([An SQL error in an inbox handler](#an-sql-error-in-an-inbox-handler)). Three things cannot be undone or found:

- A handler that commits keeps its effect and the marker. The delivery still fails, and a repeated one is skipped as a duplicate.
- What a handler writes itself after it ended the transaction is stored without a marker, and each repeated delivery stores it again.
- A `ROLLBACK` or `COMMIT` that the handler sends as SQL text goes past EF Core. The delivery fails, but when the handler also sends
  a `BEGIN`, nothing fails.

**Code that was generated in advance** (`TypeLoadMode.Static` or `Auto`, `dotnet run -- codegen write`, for which `Program` ends with `return await app.RunJasperFxCommands(args);`) must be generated again after you add the inbox, change a consumer number or change the context. The names of the generated classes contain both, so old code is not used. With `Static` the start fails and names the message and its handler. With `Auto` Wolverine generates the code while it runs, which needs `WolverineFx.RuntimeCompilation`; without that package the messages go to the error queue. Before you rename or remove the context, delete the old files with `dotnet run -- codegen delete`, because they no longer compile afterwards.

**Do not use `BufferedInMemory()` on the listener.** Wolverine then acknowledges a message before it runs the handler, and a
process that stops loses it. The inbox cannot help. `ProcessInline()`, the default on RabbitMQ, and `UseDurableInbox()` are safe.

**Without this inbox a Wolverine handler has no lasting protection against a second copy.** Wolverine's own durable inbox
remembers a handled message for 5 minutes by default. A copy can come later than that, after a broker outage or when somebody
sends events again.

The inbox counts `inbox.messages_processed` and `inbox.duplicates_detected` for these handlers, but not `inbox.handler_duration` and
`inbox.message_age_at_handler`. Wolverine has its own metric for the execution time.

### Claiming on your own transaction

`InboxProcessor` opens the transaction and hands the handler a session. A handler that already runs in a unit of work of
its own claims the marker on that transaction instead: `dbContext.TryClaimInboxAsync(messageId, consumerId, ct)`
(`Princz.Outbox.Persistence.EFCore`, on the context's current transaction) or
`NpgsqlInbox.TryClaimAsync(connection, transaction, messageId, consumerId, ct)` (`Princz.Outbox.Persistence.Npgsql`).
True means the message is new: write the business changes in the same transaction and commit, and the marker commits
with them. False means the marker already exists, including one inserted earlier in the current transaction. A rollback
releases a new claim so redelivery can claim it again. Under PostgreSQL's default Read Committed isolation, a concurrent
claim of the same key waits for the transaction that holds it. At higher isolation levels, handle serialization failures
by retrying the entire transaction. The EF overload requires an active Npgsql transaction tracked by the context, started
with `BeginTransaction` or enlisted with `UseTransaction` on the same connection. The Npgsql overload rejects a
transaction from a different connection. Both reject `Guid.Empty`. A handler on the Npgsql overload adds its events to
the same transaction with [`NpgsqlOutboxWriter`](#events-in-your-own-transaction), so the marker, the business rows and
the events commit or roll back together:
`await writer.InsertAsync(connection, transaction, [new ShipmentStarted { OutboxMessageId = OutboxMessageIds.New(), OrderId = orderId }], ct);`,
and calls `writer.NotifyCommitted()` after its commit. A business statement can go in the insert's round trip with
`InsertAsync(batch, events, ct)`.

You send the `COMMIT` here, so the library cannot check it. After an SQL error that you caught without rolling back to a
savepoint, do not commit: PostgreSQL rolls everything back, marker included, and neither Npgsql nor EF Core reports it.
After any failed attempt use a new context, because the old one keeps its events
([An SQL error in an inbox handler](#an-sql-error-in-an-inbox-handler)).

```csharp
await using var strategyContext = await factory.CreateDbContextAsync(ct);
var strategy = strategyContext.Database.CreateExecutionStrategy();
await strategy.ExecuteAsync(async ct =>
{
    await using var db = await factory.CreateDbContextAsync(ct);
    await using var transaction = await db.Database.BeginTransactionAsync(ct);
    await db.ProcessInboxInTransactionAsync(message.OutboxMessageId, InboxConsumerId.Of(typeof(ShipOrderHandler)),
        static (context, orderId, _) =>
        {
            context.Add(new Shipment(orderId));
            return ValueTask.CompletedTask;
        }, message.OrderId, ct: ct);
    await db.SaveChangesAsync(ct);
    await transaction.CommitAsync(ct);
}, ct);
// Acknowledge the delivery here, after the transaction commits.
```

`ProcessInboxInTransactionAsync` runs the handler only when it inserts a marker. Its result tells you whether
the handler ran. **Acknowledge only after the caller's transaction commits**, even when the helper returns false,
because the marker may have been inserted earlier in that same transaction. On any failure, roll back or dispose
the transaction, discard the failed context, and allow redelivery.

Under a retrying execution strategy, run the claim and the handler as one retried unit, as above: a retry rolls back the
marker with the business writes and claims again. If the first commit succeeded before its acknowledgment was lost,
the retried claim finds the committed marker and skips the handler. If the first transaction rolled back, the retry
claims the message and runs the handler. Keep the same message and consumer IDs across attempts. The retention rules
above apply.

### Processing deliveries in groups

One delivery per transaction costs three round trips and one durable commit per message. A consumer that receives
several deliveries at once can process them as a group instead: one statement claims every marker, the handler runs once
for the group, and one commit covers the markers and the business writes.

```csharp
// deliveries: what the consumer received in one go, for example up to 16 RabbitMQ deliveries or one Kafka poll.
Guid[] ids = [.. deliveries.Select(static delivery => delivery.MessageId)];
await InboxProcessor.ProcessBatchAsync(inbox, ids, InboxConsumerId.Of(typeof(ShipOrderHandler)),
    static async (deliveries, session, ct) =>
    {
        // Leave out committed duplicates and the second copy of a message that is in the group twice,
        // then write the rest with one statement.
        var remaining = new HashSet<Guid>(session.NewMessageIds);
        Delivery[] fresh = [.. deliveries.Where(delivery => remaining.Remove(delivery.MessageId))];
        var transaction = (NpgsqlTransaction)session.Transaction;
        await using var insert = new NpgsqlCommand(
            "INSERT INTO shipping.shipments (message_id, order_id) SELECT * FROM unnest($1, $2)",
            transaction.Connection, transaction)
        {
            Parameters =
            {
                new() { Value = fresh.Select(static delivery => delivery.MessageId).ToArray() },
                new() { Value = fresh.Select(static delivery => delivery.OrderId).ToArray() },
            }
        };
        await insert.ExecuteNonQueryAsync(ct);
    }, deliveries, ct);
// Acknowledge every delivery of the group here, after the commit. Kafka: see the note below.
```

On Kafka, set `EnableAutoOffsetStore = false` and leave `EnableAutoCommit` on. After the commit, call `StoreOffset` with the last
message of each partition. When the group fails, `Seek` each partition back to its first message of the group before you read on,
or a later group skips the failed one. After a rebalance `StoreOffset` can throw a `KafkaException`. Then go on: the new owner gets
the messages again, and the inbox skips them. With the client's defaults, 16 of 32 messages were lost when the process stopped
after a failed group, and 8 of 32 when the loop went on without `Seek` (Confluent.Kafka 2.16.0).

`session.NewMessageIds` holds the ids the group claimed. The handler does not run when none is new. The group is atomic:
when the handler or the commit throws, every marker and write rolls back, so acknowledge nothing and either let the
broker redeliver the group or process its deliveries one at a time with `ProcessAsync` to get past the failing one. On
a RabbitMQ quorum queue a rejected group counts towards the delivery limit of its healthy messages too, so process them
one at a time instead, as [RabbitMQ.Client in groups](#rabbitmqclient-in-groups) does.
Write the group's business rows with one statement, as above, or with tracked entities, which the session saves when it
commits. A handler on the Npgsql repository that also writes events sends that statement and the events in one round
trip with `NpgsqlOutboxWriter.InsertAsync(session, batch, events, ct)`, so the group still takes three; the session wakes
the dispatcher after its commit ([Inbox handlers on the Npgsql repository](#inbox-handlers-on-the-npgsql-repository)).
A handler that sends one statement per delivery needs 18 round trips for a group of 16 instead of 3. A handler that calls `SaveChangesAsync` itself adds a savepoint, which costs more round
trips. The [Shipping sample](../samples/Shipping.Consumer/OrderPlacedConsumer.cs) has the EF form.
Markers are claimed in id order, so overlapping groups wait for each other and do not deadlock. A group holds its
markers until it commits: keep it small enough to commit quickly, up to 16 deliveries. A limit above 4 has shown no
further gain at a steady 3,000 messages per second.

With MassTransit, derive from `InboxBatchConsumer<T>` (an `IConsumer<Batch<T>>`) and override `ConsumeMessages`; it
receives only the new messages. Set the batch options as well. In MassTransit 8.5.12 they default to 10 messages, a wait
of up to 1 s for a group that does not fill, and one group at a time:

```csharp
x.AddConsumer<ShipOrdersConsumer>(c => c.Options<BatchOptions>(o => o
    .SetMessageLimit(16)                          // default 10
    .SetTimeLimit(TimeSpan.FromMilliseconds(10))  // default 1 s
    .SetConcurrencyLimit(8)));                    // default 1: one group at a time
```

These values are a starting point, not measured with MassTransit. The endpoint needs a prefetch of at least size times
groups, here 128. MassTransit 8.5.12 raises the endpoint's `PrefetchCount` to that itself, so set it only to go higher.
Groups run at the same time, so messages lose their order. When `ConsumeMessages` throws, every message of the group
faults, not only the bad one: after the endpoint's retries, the whole group goes to the error queue.

On a transaction of your own, `NpgsqlInbox.TryClaimManyAsync(connection, transaction, ids,
consumerId, ct)` returns the new ids.

Use groups when one consumer service has to keep up with more than about 2,500 messages per second. The default stays
one delivery per transaction, because a group fails as a whole: one failing message holds back the other deliveries of
its group until it is processed alone.

The numbers behind that advice come from one Windows workstation with local Docker services and durable commits
(2026-12-04, medians of five rounds, a screen and not a Linux number). They count messages per second from the
producer's commit to the first entry into the consumer's business code, for 8 KiB JSON:

| Consumer setup | RabbitMQ | Kafka (Confluent) | NATS JetStream |
| --- | ---: | ---: | ---: |
| 1 consumer, one delivery per transaction | 531 | 413 | 430 |
| 8 concurrent consumers, one delivery per transaction | 2,671 | 1,974 | 2,179 |
| 16 concurrent consumers, one delivery per transaction | 3,970 | 2,913 | 3,403 |
| 8 concurrent consumers, groups of up to 16 | 7,554 | 6,821 | 4,773 |

The rows drain a burst with `ConcurrentBatches = 4`. At a steady 3,000 messages per second through RabbitMQ, 8
consumers without groups fell behind, and with groups of up to 16 they kept up. With one dispatcher batch, 2,781 per
second were reached with a p99 of 1.5 s without groups, and the p99 was 28 ms with groups. With four batches, 2,623 per
second were reached with a p99 of 3.5 s without groups, and 2,995 per second with a p99 of 44 ms with groups. The
measured groups sent one business insert per message, so these figures do not show the form above with one insert for
the group. [RabbitMQ.Client in groups](#rabbitmqclient-in-groups) has a consumer loop with failure rules.
Results: [the end-to-end matrix](performance/e2e-matrix-results-2026-12-04.md). Commands:
[the end-to-end benchmark](../benchmarks/Outbox.EndToEnd/README.md).

### Limiting inbox claim lock waits

Concurrent deliveries of the same key can each occupy a connection while they wait for the first transaction.
Opt in with `AddNpgsqlInboxServices(dataSource, lockWaitTimeout: TimeSpan.FromSeconds(2))` or
`AddInboxServices<TContext>(lockWaitTimeout: TimeSpan.FromSeconds(2))`. The caller-owned EF helper also accepts
`lockWaitTimeout` per invocation. The option only limits the marker's PostgreSQL lock wait, preserves a stricter
database setting and restores the original setting after a successful claim. The claim still takes one round trip.
When the option is omitted, the database's settings apply without additional statements.

A timed-out claim throws `InboxClaimTimeoutException` before the handler runs. The repository rolls back and
disposes its transaction. With a caller-owned transaction, roll it back yourself. Treat the delivery as failed
and allow the broker to redeliver it. For Kafka, do not advance the partition offset past the failed message.

### Consumers on other transports

`InboxProcessor.ProcessAsync(repository, messageId, consumerId, handler, state, logger, ct)` is the
flow of `InboxConsumer<T>` for any client (RabbitMQ.Client, Confluent.Kafka, NATS JetStream):

- **The id comes from the transport.** The publishers send the row id, or the outside id of a message that
  [has one](#a-message-id-from-outside), as `message-id` (AMQP 0.9.1) or `KafkaOutboxHeaders.MessageId`, in "D" text. On
  NATS take `NatsOutboxHeaders.OutsideMessageId` when it is there, else `NatsOutboxHeaders.MessageId`. With the AMQP 1.0
  publisher's `IdFormat = Uuid`, an AMQP 0.9.1 reader sees `urn:uuid:` before the id. Strip it
  before you parse the id: the handlers below do not, and would reject every such message.
  A missing or empty id is poison, and so is a body that does not decode: reject either without
  requeueing. `ProcessAsync` throws `ArgumentException` for `Guid.Empty` before any database work.
- **An id from another producer, or an outside id.** For an id that this library did not make, call the overload that takes the transport's
  sent time, `ProcessAsync(repository, messageId, sentTime, consumerId, handler, state, logger, ct)` (pass null when the
  message has none), or `ProcessBatchAsync(repository, messageIds, sentTimes, ...)`. The age then comes from the sent time
  and never from the id: a random id can look like a time. The other calls read the time from the id.
- **One scope per delivery.** The EF repository is scoped and the Npgsql one shared, so resolve
  `IInboxRepository` from a scope you create for the delivery.
- **The consumer id** is a fixed value or `InboxConsumerId.Of(typeof(YourConsumer))`, which `InboxConsumerId.Name` can fix
  to a name.
- **No closure.** Pass what the handler needs as `state` and make the handler a static lambda. The
  handler writes through `session.Transaction` (or `session.DbContext` for EF) and never commits.
- **Acknowledge after the task completes**, a duplicate included (the handler did not run and the
  task completes). On an exception, let the broker redeliver it: on RabbitMQ reject or nack it (the
  last two bullets say which), on NATS nak it. On Kafka set `EnableAutoOffsetStore = false` and call
  `consumer.StoreOffset(result)` after the task completes. With the default (`true`) the client marks a message as
  done when it hands it to you and commits that in the background every 5 s, so a crash can lose a message whose
  database transaction never committed. An offset covers everything before it in its partition: seek back to the failed
  message (`consumer.Seek(result.TopicPartitionOffset)`) before storing any later offset, because storing a later one
  skips it. If messages of one partition run in parallel, store only up to the first one that is not finished.
- **Concurrency.** RabbitMQ.Client runs one callback at a time per channel (`ConsumerDispatchConcurrency` defaults to
  1). In the [table above](#processing-deliveries-in-groups) (one Windows workstation, draining a burst) one consumer
  reached 531 messages/s, eight concurrent ones 2,671/s and sixteen 3,970/s (workers behind one callback, not this
  setting). At a steady 3,000 messages/s eight fell behind there. For that rate with one message per transaction start
  with `new ConnectionFactory { ConsumerDispatchConcurrency = 16 }` and
  `await channel.BasicQosAsync(prefetchSize: 0, prefetchCount: 32, global: false)`, and measure it on your own host:
  sixteen were measured only while draining a burst, and this prefetch count was not measured.
  [Groups](#processing-deliveries-in-groups) did hold a steady 3,000 messages/s. Each running callback holds a database
  connection, so keep the pool (`Maximum Pool Size`, 100 by default in Npgsql) above that number. Messages then lose
  their order, the handler must be thread-safe, and the callbacks share the channel for their acknowledgements. Acknowledge each delivery
  alone (`multiple: false`), because `multiple: true` also acknowledges deliveries that are still running. A channel
  created with `new CreateChannelOptions(...)` does not take the factory's value: pass `consumerDispatchConcurrency: 16`
  there. For groups, see [RabbitMQ.Client in groups](#rabbitmqclient-in-groups).
- **With EF `EnableRetryOnFailure()`**, a transient failure that outlasts the retries surfaces as
  `RetryLimitExceededException` with the last failure as `InnerException`; unwrap it if you sort
  failures by type.
- **Reject a failed message, so the delivery limit counts it.** Use a quorum queue with `x-delivery-limit` and
  `x-dead-letter-exchange` to route it to a dead-letter queue. From RabbitMQ 4.3 a `basic.nack` with
  requeue no longer counts towards a quorum queue's delivery limit, so a message that always fails and
  is nacked comes back for ever; `BasicRejectAsync(requeue: true)` still counts. Before 4.3 both count.
  From 4.0 a quorum queue has a limit of 20 when none is set, and without a dead-letter exchange a
  message over the limit is dropped. Until the limit, requeued messages come back ahead of the untried
  ones, so as many always-failing messages as the prefetch count stop the queue (with a prefetch of 16,
  the same 16 looped and 184 others were never tried). From 4.3 make a redelivery wait, so the untried
  messages go first, with `x-delayed-retry-type` and `x-delayed-retry-min` (and optionally
  `x-delayed-retry-max`, both in
  milliseconds): `failed` delays the returns that count (a reject), `returned` those that do not (a
  nack), `all` both. A counting failure increases the delay up to the configured maximum. Delayed
  retry and the delivery limit are quorum queue features; on a classic queue a message that always fails
  loops until it is removed. The arguments of an existing queue cannot be changed, but a policy can set the same:
  `delivery-limit`, `dead-letter-exchange`, `delayed-retry-type`, `delayed-retry-min` and `delayed-retry-max`. When a
  queue argument sets the value too, the lower one applies for the limit and the two delays, the policy's for
  `delayed-retry-type`, and the argument's for `dead-letter-exchange`. [RabbitMQ delayed retry and poison message handling](https://www.rabbitmq.com/docs/quorum-queues#delayed-retry).
- **Nack only while the database is away.** During a PostgreSQL restart every delivery fails; rejecting
  those would dead-letter healthy messages once they reach the limit. `NpgsqlOutage.IsDatabaseAway` accepts only
  a socket or IO failure of the connection and SQLSTATE 57P01, 57P02 or 57P03, and it walks down
  `InnerException`, which unwraps `RetryLimitExceededException`. Keep it that narrow: a timeout, a
  deadlock or a full disk is rejected, so a handler that always times out still reaches the dead-letter
  queue. The second before the nack keeps the message from coming straight back, and the delivery holds
  its prefetch slot meanwhile. Before 4.3 the nack counts as well, so there the limit times the delay
  must cover a restart. The handler can run again, and the inbox skips deliveries with a retained committed marker.
  Measured with the handler below on RabbitMQ 4.4 (quorum queue, `x-delivery-limit` 5, delayed retry
  `all`): a 10 s PostgreSQL stop dead-lettered none of 2,000 messages in three runs, each
  processed once in 2,088 deliveries, and a message that timed out on every delivery reached the
  dead-letter queue after exactly 6 deliveries, while the same message nacked was still circulating after
  50. `ConsumerOutageTests` repeats these.

```csharp
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using Princz.Outbox;
using Princz.Outbox.Persistence.Npgsql;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;

public sealed record OrderPlaced(Guid OutboxMessageId, long OrderId) : IOutboxEvent;

public sealed class OrderPlacedHandler(IChannel channel, IServiceScopeFactory scopes, ILogger<OrderPlacedHandler> logger)
{
    private static readonly int ConsumerId = InboxConsumerId.Of(typeof(OrderPlacedHandler));

    // Wire it with AsyncEventingBasicConsumer.ReceivedAsync and BasicConsumeAsync(queue, autoAck: false, ...).
    public async Task OnReceivedAsync(object sender, BasicDeliverEventArgs delivery)
    {
        if (!Guid.TryParse(delivery.BasicProperties.MessageId, out var messageId) || messageId == Guid.Empty)
        {
            await channel.BasicRejectAsync(delivery.DeliveryTag, requeue: false);
            return;
        }

        var order = Decode(delivery.Body.Span); // the body is valid only inside this callback
        if (order is null)
        {
            await channel.BasicRejectAsync(delivery.DeliveryTag, requeue: false);
            return;
        }

        await using var scope = scopes.CreateAsyncScope();
        try
        {
            await InboxProcessor.ProcessAsync(scope.ServiceProvider.GetRequiredService<IInboxRepository>(), messageId, ConsumerId,
                static async (order, session, ct) =>
                {
                    var transaction = (NpgsqlTransaction)session.Transaction;
                    await using var insert = new NpgsqlCommand("INSERT INTO billing.invoices (order_id) VALUES ($1)",
                        transaction.Connection, transaction) { Parameters = { new() { Value = order.OrderId } } };
                    await insert.ExecuteNonQueryAsync(ct);
                }, order, logger, delivery.CancellationToken);
        }
        catch (Exception exception) when (NpgsqlOutage.IsDatabaseAway(exception))
        {
            // Not the message's failure: from RabbitMQ 4.3 a nack does not count towards the delivery limit.
            logger.LogWarning(exception, "Message {MessageId} waits for the database", messageId);
            await Task.Delay(TimeSpan.FromSeconds(1));
            await channel.BasicNackAsync(delivery.DeliveryTag, multiple: false, requeue: true);
            return;
        }
        catch (Exception exception)
        {
            // A reject counts: the queue's delivery limit moves the message to the dead-letter exchange.
            logger.LogError(exception, "Message {MessageId} failed; the broker redelivers it", messageId);
            await channel.BasicRejectAsync(delivery.DeliveryTag, requeue: true);
            return;
        }

        await channel.BasicAckAsync(delivery.DeliveryTag, multiple: false);
    }

    internal static OrderPlaced? Decode(ReadOnlySpan<byte> body)
    {
        // Read with the options the producer stores with. The default options do not match the camelCase names of the Web
        // options and would return an order with id 0, without an error.
        try { return System.Text.Json.JsonSerializer.Deserialize<OrderPlaced>(body, System.Text.Json.JsonSerializerOptions.Web); }
        catch (System.Text.Json.JsonException) { return null; }
    }
}
```

### RabbitMQ.Client in groups

The class below processes RabbitMQ.Client deliveries in [groups](#processing-deliveries-in-groups). It reuses
`OrderPlaced` and the `Decode` method of the handler above, and needs that block's `using` lines
besides its own. The callback only checks and decodes a delivery and queues it. Eight workers each take what is queued,
up to 16, without waiting for more, and settle the group by these rules:

- After the commit, acknowledge each delivery alone.
- When the database is away, wait one second and nack the whole group with requeue, as the single handler does. Never
  go one by one here.
- When the group fails for another reason, process its deliveries one at a time through the same method. A single
  delivery that fails is rejected with requeue, so the queue's delivery limit counts it. When the database goes away
  meanwhile, the rest are nacked without a try.
- At shutdown settle nothing, whatever a group fails with then. The broker redelivers what is not acknowledged when the
  channel closes.
- When an acknowledgement fails because the connection was lost, log it and go on. The client recovers the connection,
  the redelivery finds the committed marker, and the worker keeps running.

```csharp
using System.Threading.Channels;

public sealed class OrderPlacedGroups(IChannel channel, IServiceScopeFactory scopes, ILogger<OrderPlacedGroups> logger)
{
    // The single handler's consumer id: a service that changes from OrderPlacedHandler to groups keeps its markers.
    private static readonly int ConsumerId = InboxConsumerId.Of(typeof(OrderPlacedHandler));

    private readonly record struct Delivery(ulong Tag, Guid MessageId, OrderPlaced Order);

    private readonly Channel<Delivery> _pending = Channel.CreateUnbounded<Delivery>(); // the prefetch count bounds it

    public async Task OnReceivedAsync(object sender, BasicDeliverEventArgs delivery)
    {
        var order = Guid.TryParse(delivery.BasicProperties.MessageId, out var messageId) && messageId != Guid.Empty
            ? OrderPlacedHandler.Decode(delivery.Body.Span) // the body is valid only inside this callback
            : null;
        if (order is null)
            await channel.BasicRejectAsync(delivery.DeliveryTag, requeue: false);
        else
            _pending.Writer.TryWrite(new Delivery(delivery.DeliveryTag, messageId, order));
    }

    public async Task RunWorkerAsync(CancellationToken ct)
    {
        var group = new List<Delivery>(16);
        try
        {
            while (await _pending.Reader.WaitToReadAsync(ct))
            {
                group.Clear();
                while (group.Count < 16 && _pending.Reader.TryRead(out var delivery)) group.Add(delivery);
                if (group.Count > 0) await SettleGroupAsync(group, ct);
            }
        }
        catch (Exception) when (ct.IsCancellationRequested) { } // the service stops; the broker redelivers what is unsettled
    }

    // False: the database is away, so stop trying.
    private async Task<bool> SettleGroupAsync(IReadOnlyList<Delivery> group, CancellationToken ct)
    {
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            await InboxProcessor.ProcessBatchAsync(scope.ServiceProvider.GetRequiredService<IInboxRepository>(),
                [.. group.Select(static delivery => delivery.MessageId)], ConsumerId,
                static async (group, session, ct) =>
                {
                    // Leave out committed duplicates and the second copy of an id in the group.
                    var remaining = new HashSet<Guid>(session.NewMessageIds);
                    long[] orderIds = [.. group.Where(d => remaining.Remove(d.MessageId)).Select(static d => d.Order.OrderId)];
                    var transaction = (NpgsqlTransaction)session.Transaction;
                    await using var insert = new NpgsqlCommand("INSERT INTO billing.invoices (order_id) SELECT unnest($1)",
                        transaction.Connection, transaction) { Parameters = { new() { Value = orderIds } } };
                    await insert.ExecuteNonQueryAsync(ct);
                }, group, ct);
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (NpgsqlOutage.IsDatabaseAway(exception))
        {
            logger.LogWarning(exception, "A group of {Count} waits for the database", group.Count);
            await Task.Delay(TimeSpan.FromSeconds(1), ct);
            await SettleAsync(group, static (channel, tag) => channel.BasicNackAsync(tag, multiple: false, requeue: true));
            return false;
        }
        catch (Exception exception) when (group.Count > 1)
        {
            logger.LogWarning(exception, "A group of {Count} failed; its deliveries go one at a time", group.Count);
            for (var index = 0; index < group.Count; index++)
            {
                if (!await SettleGroupAsync([group[index]], ct))
                {
                    await SettleAsync(group.Skip(index + 1),
                        static (channel, tag) => channel.BasicNackAsync(tag, multiple: false, requeue: true));
                    return false;
                }
            }
            return true;
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "Message {MessageId} failed; the broker redelivers it", group[0].MessageId);
            await SettleAsync(group, static (channel, tag) => channel.BasicRejectAsync(tag, requeue: true));
            return true;
        }

        await SettleAsync(group, static (channel, tag) => channel.BasicAckAsync(tag, multiple: false));
        return true;
    }

    private async Task SettleAsync(IEnumerable<Delivery> deliveries, Func<IChannel, ulong, ValueTask> settle)
    {
        foreach (var delivery in deliveries)
        {
            try { await settle(channel, delivery.Tag); }
            catch (Exception exception) { logger.LogWarning(exception, "Message {MessageId} stays unsettled", delivery.MessageId); }
        }
    }
}
```

Wire it to a quorum queue with a delivery limit and a dead-letter exchange, as in the
[bullets above](#consumers-on-other-transports). `ConsumerDispatchConcurrency` stays at its default of 1, because the
callback only decodes and queues:

```csharp
await channel.BasicQosAsync(prefetchSize: 0, prefetchCount: 128, global: false); // 8 workers times groups of 16
var groups = new OrderPlacedGroups(channel, scopes, logger);
var consumer = new AsyncEventingBasicConsumer(channel);
consumer.ReceivedAsync += groups.OnReceivedAsync;
await channel.BasicConsumeAsync(queue, autoAck: false, consumer);
Task[] workers = [.. Enumerable.Range(0, 8).Select(_ => groups.RunWorkerAsync(stopping))];
// At shutdown: cancel stopping, await the workers, then close the channel.
await Task.WhenAll(workers);
```

`ConsumerOutageTests` runs the same worker loop and settlement rules against RabbitMQ 4.4 (quorum queue,
`x-delivery-limit` 5, delayed retry `all`): a message that timed out on every delivery reached the dead-letter queue
after exactly 6 deliveries, while the 20 good messages, 15 of them in its group, were each delivered once; a 10 s
PostgreSQL stop dead-lettered nothing; the same id twice in one group made one row and both deliveries were
acknowledged; after the broker closed the connection between a commit and its acknowledgement, the redelivered messages
were skipped and the same workers went on after the client's automatic recovery; and a failure during shutdown, of the
database or of the handler, ended the worker without an exception, settled nothing and left its message in the queue.

Limits:

- Groups run at the same time, so messages lose their order.
- A failing message costs one failed group plus up to 16 single transactions on each of its deliveries. In a release in
  which many messages fail, groups lose their gain.
- The handler can run twice for a healthy message: once in the failed group and once alone. It may write only through
  the session, which rolls back with the group.
- Only a lost connection recovers by itself. When the broker closes the channel alone (a channel error, or up to 4.2 the
  acknowledgement timeout) or cancels the consumer (the acknowledgement timeout from 4.3, or a deleted queue), the
  connection stays open, no delivery arrives any more, and the eight workers wait without an error. Unless the service is
  stopping, handle `channel.ChannelShutdownAsync` while `connection.IsOpen` (the channel was closed alone) and
  `consumer.UnregisteredAsync` while `channel.IsOpen` (the consumer was cancelled): start again with a new channel,
  consumer, class and workers, or stop the process so that it is restarted. Keep both conditions, because the client
  raises both events for a lost connection too, which it recovers itself.
- A closed channel or a lost connection counts towards the delivery limit for every unacknowledged delivery, up to 128
  here. With a limit of 5, the sixth close in a row dead-lettered all 20 waiting messages on RabbitMQ 4.4. Set the limit
  above the number of restarts you expect in a row.
- A nack is free of the delivery limit only from RabbitMQ 4.3 on. Before that each return counts, a quorum queue from
  4.0 has a limit of 20 when none is set, and a message over the limit is dropped without a dead-letter exchange.
  Configure a dead-letter exchange; see the [bullets above](#consumers-on-other-transports).
- Set a command timeout shorter than Npgsql's default of 30 s. With a slow but reachable database, one group of 16 can
  hold a worker for about 8.5 minutes: 17 timeouts of 30 s, one for the group and one for each delivery.
- The workers acknowledge on one shared channel. RabbitMQ.Client 7.3.1 sends each acknowledgement as one frame, so they
  need no lock; check that again when you change the client.
- This recipe makes no claim of its own about speed. The figures in
  [Processing deliveries in groups](#processing-deliveries-in-groups) come from the benchmark harness, whose loop has
  the same shape without these failure rules, on a classic queue with a prefetch of 256. A quorum queue on one node was
  compared with four dispatcher batches only: against its classic control it drained the burst at 4,977 per second instead
  of 6,458, and the p99 at a steady 3,000 per second was 213 ms instead of 28 ms. These are medians of five rounds, and the
  ranges overlap ([Result 3](performance/e2e-matrix-results-2026-12-04.md#result-3-the-publishers-connection-and-the-queue-type)).
  The 44 ms for four batches above comes from other runs with the control's settings.

## Several services in one database

By default every table of the library is in the schema `outbox`. Two services that share one PostgreSQL database must not share
these tables:

- The dispatcher of one service would claim the events of the other.
- The inbox would skip events. A marker is a message id and a consumer number. If both services use the number 3 for different
  consumers, the first one that handles a published event stores the marker, and the second one takes the same event for a
  duplicate and skips it, without an error. **Two services must never share an inbox table.**
- Their type numbers would have to agree.

So give each service a schema of its own. One setting moves all tables of the library together: outbox, message types and inbox.

**Without EF Core,** call `AddOutboxSchema` in every process of the service. The order of the calls does not matter:

```csharp
services.AddNpgsqlOutboxServices(dataSource).AddNpgsqlInboxServices(dataSource);
services.AddOutboxSchema("orders");
```

The writer, the store, the cleanup, the inbox and the wake-up read the name from there.

**With EF Core the model holds the name,** and the registrations read it from the model. For `OutboxDbContext`,
`OutboxSplitDbContext` and a context derived from one of them, name it in the options, after `UseNpgsql`:

```csharp
services.AddDbContextFactory<OutboxSplitDbContext>((sp, o) =>
    o.UseNpgsql(connectionString).UseOutboxSchema("orders").UseOutbox(sp));
services.AddOutboxServices<OutboxSplitDbContext>();
```

A context of your own passes the name to `modelBuilder.AddOutboxEntities(layout, "orders")`. Both kinds need
`AddOutboxSchema("orders")` too in a host that writes events but registers neither `AddOutboxServices` nor
`AddNpgsqlOutboxServices`, because nothing else there tells the wake-up the name. Without it the first save fails with a message
that says so.

**Creating the tables.** For a new database, or beside the tables of another service:

- **`OutboxDbContext` and `OutboxSplitDbContext` themselves:** `Database.MigrateAsync()`. The migrations of the package run in the
  schema of the options, and each schema has its own table `__EFMigrationsHistory` in itself.
- **Your own context, derived or not:** add a migration after you set the name, as for every change of the model. For a new
  service the generated migration creates the tables. Run `OutboxSchema.PostCreateSql(layout, "orders")` once after it. If two
  services with contexts of their own share the database, also give each its own history table
  (`npgsql.MigrationsHistoryTable("__EFMigrationsHistory", "orders")`). The library does not change it.
- **No EF Core:** the scripts in the package are for `outbox`. For another schema take the text from
  `OutboxSchema.CreateSql(layout, "orders")`. It is the same script, it can run again, and it does the upgrades too. Write it to a
  file and give it to `psql -v ON_ERROR_STOP=1`, or run it from your deployment code:

  ```csharp
  await using var create = dataSource.CreateCommand(OutboxSchema.CreateSql(OutboxStorageLayout.Split, "orders"));
  await create.ExecuteNonQueryAsync();
  ```

- **Partitions:** `OutboxPartitioning.EnableSql(layout, interval, ahead, "orders")`, and `FunctionsSqlFor("orders")` where the
  [storage layouts](storage-layouts.md#sql-functions) name `FunctionsSql`.

**The name.** At most 59 lowercase ASCII letters, digits and underscores, not starting with a digit or `pg_`. Reserved words such
as `user` and `order`, a few more words that PostgreSQL treats specially, `public` and `information_schema` are refused. Every
call that takes the name checks it before it builds any SQL.

**What else changes with the name.** The NOTIFY channel is the schema name, the publication of the WAL watcher is
`<schema>_wal`, and the partition maintenance of each schema has a lock of its own. So a commit wakes only the dispatchers of its
own service, and one cleanup does not wait for another. With `outbox` all of them keep the names that they had. A channel or
publication that you pass yourself is used as it is.

**Parts that you build yourself** take the name as an argument: `NpgsqlPooledOutboxStore { Schema = "orders" }`,
`NpgsqlOutboxWriter`, `NpgsqlOutboxUnitOfWorkProvider`, `NpgsqlWalOutboxNotifier`, `NpgsqlInbox.TryClaimAsync` and
`AddNpgsqlInboxServices(dataSource, lockWaitTimeout, "orders")`. `NpgsqlOutboxNotifier` takes a channel. `db.TryClaimInboxAsync`
reads the name from the model of the context. A context that does not map the inbox table claims in `outbox.inbox_messages`, so
use `NpgsqlInbox.TryClaimAsync` with the name there.

**A service that only consumes** needs the name as well: `AddOutboxSchema("orders")` or the argument of `AddNpgsqlInboxServices`,
and with EF Core the options or the model.

**What is checked.** The host does not start when two of its registrations use different schemas, and names both. At the start it
logs the tables that it uses:

```text
Library tables of this service: orders.outbox_messages, orders.inbox_messages. Two services must never share an inbox table: ...
```

**What is not checked, or not done:**

- **A process cannot see that another process of the same service has another name.** If the API writes to `orders` and the
  dispatcher reads `outbox`, both start, and the events wait unseen in `orders`. Set the name in one place that all processes of
  the service share, and compare the log entries after a deployment.
- **The setting moves no tables and no rows.** A service that changes from `outbox` to `orders` starts with empty tables. Events
  that were not sent stay in the old ones, where nobody sends them, and the inbox no longer knows what it has processed, so a
  message that is delivered again is handled again. There is no built-in way to move a running service.
- An interceptor or an `EFCoreOutboxUnitOfWorkProvider` that you create with `new` is not compared with the rest of the host in
  every case.
- Services in one database still share its connections, WAL, vacuum workers, backups and restores.

## Retention at a high rate

Kept rows cost disk, and purging them costs WAL. Size both before a service runs at a high rate for days.

**Disk.** A table holds `rate × 86,400 × days × bytes per row`: the outbox for `ProcessedRetentionDuration` (default 7
days), the inbox for `InboxRetentionDuration` (default 32 days), once per consumer. Bytes per row, TOAST and indexes
included, from [E22](../benchmarks/Experiments/e22-row-life/run.sh) (exact sizes, PostgreSQL 17, SingleTable):

| Row | Bytes |
|---|---:|
| Outbox, 8 KB of JSON order lines | 4,293 |
| Outbox, 8 KB of random text | 8,715 |
| Inbox marker | 135 |

For example, 3,000 JSON messages per second are 259 million rows a day: 1.1 TB a day, and 7.8 TB after the default 7
days. The inbox of one consumer adds 35 GB a day, about 1.1 TB after 32 days.

**WAL.** In E22, the purge after a checkpoint logged full-page images of old data pages, which included their payload
bytes. The experiment counted 7,495 B (JSON) and 18,725 B (random text) per message with mark and purge, and 3,870 B
and 9,728 B with `DeleteMessage`. The counts come from SingleTable on PostgreSQL 17 with the experiment's checkpoint
and payload settings.

**Three ways out.**

| Way | Gain | Cost |
|---|---|---|
| Hours instead of days for `ProcessedRetentionDuration` | Less disk for retained rows | Less history. The purge can still log full-page images when rows outlive a checkpoint |
| `AddOutboxCompletion(OutboxCompletion.DeleteMessage)` | No processed rows, and about half the WAL per message in E22 | Resending published messages after [failover](#guarantees-ordering-tracing-and-correlation) requires another retained source. A slower save for rows stored out of line: 2.6 against 1.8 ms per 100 at 8 KB ([completion mode](../README.md#completion-mode), quiet Linux KVM) |
| [Partitions](storage-layouts.md) | An expired partition is dropped without WAL per row | Experimental and not measured. Only on a new, empty database, with no way back. Not for the inbox. A pending message or an unexpired dead letter keeps its partition, whose rows are then purged one by one |

**The inbox must outlive replays.** `ReplayAsync` can resend a dead letter until its message is `ReplayWindow` old
(by default `FailedRetentionDuration`, 30 days). If the consumer's marker is gone by then, the message is processed twice.
So keep the consumer's `InboxRetentionDuration` longer than the producer's `ReplayWindow`, by the longest
outage, retry and queue time ([inbox transactions](#inbox-transactions)). To shrink the inbox, shorten the producer's
setting first, then the consumer's, and keep that difference. With partitions, a dead letter also stays until its partition passes
`ProcessedRetentionDuration`. So keep `InboxRetentionDuration` also at least as long as `ProcessedRetentionDuration`
plus one `Interval` and one cleanup period.

## Faster dispatch commits

Each batch's outcome commit waits for the disk. For a higher dispatch rate,
give the dispatcher its own data source that does not wait:

```csharp
var dispatch = new NpgsqlDataSourceBuilder(connectionString).UseOutboxDispatchSettings(concurrentBatches: 4, OutboxDispatchConnections.Pooled);
dispatch.ConnectionStringBuilder.Options = "-c synchronous_commit=off";
await using var dispatchDataSource = dispatch.Build();

services.AddNpgsqlOutboxServices(dataSource, dispatchDataSource: dispatchDataSource);
services.Configure<OutboxOptions>(o => o.ConcurrentBatches = 4); // the same number as above; default 1
```

`UseOutboxDispatchSettings(concurrentBatches, connections)`, with `Pooled`, keeps one warm connection per lane
(`Minimum Pool Size` = `OutboxOptions.ConcurrentBatches` + 1 for the retry lane, maximum two
more for dead-letter reads, replays and the oldest-pending gauge), sets `No Reset On Close=true`, since the dispatcher leaves no session
state behind, `Enlist=false`, since dispatch never joins a `TransactionScope`, keeps
multiplexing off (the dispatcher prepares statements per connection; Npgsql 11 has no multiplexing and
refuses the keyword `Multiplexing` in a connection string, also with the value false), sends a keepalive every
30 s to the idle warm connections, and names the sessions `outbox-dispatcher` unless you set
an application name. Pass the
same value as `ConcurrentBatches` and the same `connections` mode as the registration, and use
it only on a data source the dispatcher owns.

Use the default `OutboxDispatchConnections.Pooled` for `AddNpgsqlOutboxServices` or
`AddOutboxServices<T>`. It rents one pooled connection per batch. If you use the obsolete
`OutboxDispatchConnections.Lanes` option, switch both the service registration and
`UseOutboxDispatchSettings` to `Pooled`. `Lanes` holds `ConcurrentBatches` + 1 connections, including one for
retries, with statements prepared once per connection. E10 measured comparable read time and throughput
at database round trips from 0.3 ms to 10.5 ms with `ConcurrentBatches` 1 and 4, on one workstation.
With `Lanes`, `UseOutboxDispatchSettings(..., OutboxDispatchConnections.Lanes)` sets
`Minimum Pool Size=0`, since the lanes already are the warm connections, and its keepalive
notices a dead idle lane early.

Saving keeps using `dataSource`, so saved messages stay as durable as your business
transaction. Leave `synchronous_commit` on there. A PostgreSQL crash or failover can forget the
last moments of outcome commits, so messages already published can be published again,
which at-least-once consumers must handle anyway. `ReplayAsync` still waits for the disk.
Passing this parameter when an `IOutboxStore` is already registered throws, because that
store would win. `Options` is a startup parameter that a
connection pooler may reject or drop. Behind one, use a separate database role for dispatch
and run `ALTER ROLE <dispatch role> SET synchronous_commit = off`.

## When one destination hangs

A queue can stop confirming while the broker is otherwise healthy, for example a quorum queue without a majority. Without isolation
its messages then hold every batch until `PublishBatchTimeout`, and healthy messages wait behind them.
`OutboxOptions.DestinationTimeout` pauses such a destination and lets the others go on.

**Who needs it.** A process that sends to several queues, most of all on a cluster where those queues do not all have their copies
on the same nodes. A quorum queue confirms only while most of its own copies are online, so one queue can stop alone when:

- it was declared while the cluster had one or two nodes. RabbitMQ does not add copies to it by itself unless that is configured;
- the cluster has five or more nodes with three copies for each queue, and the two nodes that are away held two copies of one queue;
- a fault of RabbitMQ leaves one queue without a leader, on three healthy nodes too. It is rare:
  [one report](https://github.com/rabbitmq/rabbitmq-server/discussions/14780) names 2 of 1,600 quorum queues after a rolling
  restart.

`rabbitmqctl list_queues name type members online` shows the copies. On three nodes with three copies of every queue, the loss of
one node stops no queue, and the loss of two stops all of them, which is an outage. With one destination there is nothing to
protect. A stopped consumer is no case for it either: its queue still confirms.

It is off by default. With a publisher that does not support it, a positive value makes the start of the host fail.

| Publisher | Supported |
|---|---|
| RabbitMQ (AMQP 0.9.1) from `AddRabbitMqOutboxPublisher`, or `RabbitMqIsolatingOutboxPublisher` | yes |
| `RabbitMqOutboxPublisher` that you made over your own connection | no: it cannot open the second connection that it would need |
| RabbitMQ (AMQP 1.0), NATS, Kafka | not yet |
| The bus publishers of MassTransit and Wolverine | no |
| Your own | when it implements `IOutboxIsolatingPublisher` |

```csharp
services.Configure<OutboxOptions>(o =>
{
    o.DestinationTimeout = TimeSpan.FromSeconds(1);
    // Types whose routes end in the same queue get one name, so that they are paused together.
    o.DestinationForType = typeId => typeId is 1 or 2 ? "orders" : null; // null: the publisher's own name
});
```

- **Switch it on only when every dispatcher has a version that knows it.** An older one sends the waiting messages when they are due
  and can spend their retries.
- **It needs one more database connection in each dispatcher.** With a data source of its own, say so:
  `UseOutboxDispatchSettings(concurrentBatches: 1, OutboxDispatchConnections.Pooled, isolatesDestinations: true)`.
- **It does not go together with `BatchPublish`**, which has one time limit for a whole batch. The start of the host fails.
- **Leave it off when normal confirmations take longer than half of `PublishBatchTimeout`.**
- **RabbitMQ: `connect` is called more than once.** The publisher opens a second connection when a destination hangs for the first
  time, and replaces a connection that stands still. Return a new connection each time. A destination is an exchange with its
  routing key, so give the keys of one queue one name with `DestinationForType`. A message that [names a queue](#send-to-one-queue) belongs
  to the destination `queue <name>`.
- **RabbitMQ: at most 31 messages without an answer on one channel.** More of them for one queue can stop the whole connection. The
  4 channels of the default carry 124 messages at a time; raise `ChannelCount` when `PublishParallelism` times the concurrent
  batches is higher.
- **Order:** after a pause new messages go out at once, beside the ones that waited.
- **Consumers need the inbox, as always.** Messages that were in flight when the destination stopped, and each probe, can arrive
  twice.

What an operator sees and does is in [Monitoring](monitoring.md#a-destination-that-hangs). Set an alert before you switch it on,
because the messages of a paused destination wait without a limit.

## Health checks

`Princz.Outbox.Diagnostics.HealthChecks` adds three checks that read `OutboxDispatchState`, the dispatcher's state in this
process. A probe queries neither the database nor the broker.

```csharp
builder.Services.AddHealthChecks().AddOutboxChecks(o => o.UnhealthyOutage = TimeSpan.FromMinutes(5));

app.MapHealthChecks("/health/live", new() { Predicate = r => r.Tags.Contains("live") });
// Optional: only if a broker outage should take this instance out of service (see below).
app.MapHealthChecks("/health/ready", new() { Predicate = r => r.Name == "outbox-broker" });
```

| Check | Tags | Reports |
|---|---|---|
| `outbox-backlog` | `outbox` | `Degraded` when the oldest dispatchable message is older than `DegradedPendingAge` (5 min). Never `Unhealthy` |
| `outbox-broker` | `outbox` | `Unhealthy` when the fresh lane's broker outage has lasted longer than `UnhealthyOutage` (2 min). `Degraded`, with the names, when a [destination that hangs](#when-one-destination-hangs) has been paused for longer than `DegradedPause` (5 min) |
| `outbox-worker` | `outbox`, `live` | `Unhealthy` when no fresh batch has started for longer than `StallAfter` (155 s at the default options); `Healthy` when this process runs no worker |

- A backlog never fails a probe, on purpose: every instance shares it, and taking instances out of service would slow
  the drain. ASP.NET Core answers 200 for `Degraded` unless `ResultStatusCodes` says otherwise. The age comes from the
  same refresh as the `outbox.oldest_pending_age` gauge (at most every 5 seconds, kept when a refresh fails), but per host.
- The broker check is not tagged `ready`. Every instance shares the broker, so a readiness check on it would take every
  instance out of service at once, while the outbox is what keeps producers working through an outage. Map it to
  readiness yourself, by name as above, only if that is what you want; otherwise alert on it. Healthy does not prove a
  connection. With `AddRabbitMqOutboxPublisher` nothing connects before the first message, and a wrong password then
  reads Healthy until that outage has lasted longer than `UnhealthyOutage`; look for the publisher's warning in the log
  instead.
- The worker check is for liveness: a restart is the fix for a dispatcher that stopped starting batches. Empty batches
  count, so an idle worker starts one every `PollInterval`. The default `StallAfter` is the sum of:
  - `BatchReadTimeout`, `PublishBatchTimeout` and 30 s (the save limit): the limits of one batch;
  - 5 s: the longest pause after a worker error or a broker outage, after which the next batch starts at once;
  - `PollInterval`: the wait for the next poll after a drain that ended idle;
  - 55 s of margin for what has no limit of its own: a batch's rollback and connection return, the database driver's
    cancellation grace, and building the publisher for the first batch.

  Set `StallAfter` when you change those options a lot. With `ConcurrentBatches` above 1, a slow batch holds only its
  lane, so the gap is shorter. Idle time counts from the later of the worker's start and its last fresh batch.
- The broker check covers the fresh lane only, and the outage is stamped when the drain that met it ends, so up to one
  batch late. It ends with a drain that acknowledges a message, or with a drain that reads nothing once no drain has found
  the broker unavailable for `PublishBatchTimeout` + 30 s: with several instances, another one may hold the rows in a
  slow failing publish while this one reads nothing. A read error never ends it. While it lasts, a drain that read rows
  and acknowledged none counts as the broker still being down, because a batch charged under `ChargeUnavailableAfter`
  reports no outage of its own. A retry lane that fails while the broker works is not an outage.
- In a process that runs no worker, for example one that only produces, all three checks report `Healthy`: only the worker records the
  outage, the oldest pending message and its own start.
- The defaults are chosen, not measured.

## Retired options

- The `singleDispatcher` parameter, the `useArrayInsert`/`useBinaryCopy` flags and `AddOutboxCleanupService<T>` were
  removed. Row locks already let several workers dispatch safely (use `ConcurrentBatches`); pick the writer with
  `OutboxWriterMode`.
- `OutboxWriterMode.PublishAfterCommit` and `OutboxWriterMode.Prepared` were removed. Publish-after-commit
  depended on persisted leases; use `OutboxWriterMode.Array` instead. `Prepared` already selected the
  per-message batch writer, now `OutboxWriterMode.Batch` (formerly `Compatibility`).
- `IOutboxDbService`, the legacy unprocessed-message readers and `NpgsqlOutboxUnitOfWorkV2` were removed.
  Write through an `IOutboxUnitOfWorkProvider`; the dispatcher reads through `IOutboxStore`.
- `IOutboxPublisher.PublishIsolatedAsync` was renamed `PublishAloneAsync`; it must hold back every other send of the
  publisher until it finishes (override it if you report `OutboxPublishStatus.Interrupted`).
- `IInboxRepository.TryAddAsync`/`RemoveAsync`,
  `OutboxConstants.OutboxMessageTypeName` and the name-based `MessageTypeHelper` methods and `MessageTypeHelper.GetTypeFromId` (use `TryGetTypeFromId`) were removed.
- `OutboxOptions.LeaseDuration`, `CommittedBatchCapacity` and `MaxCommittedBatchBytes` were removed.
- Custom `IOutboxStore` implementations now implement `ReadBatchAsync` and return an
  `IOutboxReadBatch` whose `SaveAsync` commits on the reading transaction.
  [the release notes](performance/release-notes.md).

## Event contracts and rolling deploys

During a rolling deploy the old and the new version run side by side, so each one reads rows
and messages the other wrote. Every event contract must stay readable in both directions:

- **No `required` members.** A payload written before the member existed does not carry it.
  System.Text.Json rejects such a payload, so the row fails to deserialize and spends its
  retries. Give a new member a default value instead.
- **JSON and MessagePack read added members both ways.** An older reader skips a member it does not know, and a newer one
  gets a default for a member that is missing. For a record parameter with a default value, System.Text.Json uses that value,
  but MessagePack gives 0 or null. A renamed member loses its value without an error, because both find it by
  name. With `[Key(n)]` numbers MessagePack finds it by number: give a new member a new number and never reuse one.
- **MemoryPack: use `[MemoryPackable(GenerateType.VersionTolerant)]` from the first row on,** with a `[MemoryPackOrder]`
  number on every member. Then members can be added and removed, and old and new versions read each other's rows. Never
  reuse a number or change the type of a member.
- **A default MemoryPack contract (`[MemoryPackable]`) is not readable both ways.** It writes members by position. A newer
  reader gets 0 or null for members missing at the end (also in `VersionTolerant` mode, and also when the member has an
  initializer), but an older reader throws on a row that has more members than it
  knows. So deploy the new contract to every dispatcher and consumer that decodes the event before any producer writes it.
  If one process does both, use a new event type instead. Never remove, reorder or change the type of a member: two
  members of the same type that change places are read into each other without an error. A struct without reference
  members cannot get a new member at all.
- **Never change the MemoryPack mode of an existing contract.** The default mode and `VersionTolerant` are two encodings, and
  the row does not say which one it holds. Reading one as the other throws or returns wrong values without an error: 123
  and 456, written in the default mode, were read as 29884416 and 0. Add a new event type with a new type id, deploy its
  readers first, and keep the old type until no row, queued message or dead letter of it is left.

A row whose type id this version does not know (the newer version registered it) cannot be
published by `MassTransitOutboxPublisher`. It is released or deferred without spending a retry, because
dead-lettering it during a rolling deploy would lose work another instance can publish (see
[Rows that cannot be sent](monitoring.md#rows-that-cannot-be-sent)).
Each such row is counted in `outbox.unknown_type`, tagged with `outbox.type_id`, and each
type id is logged once per process. The counter rising briefly during a deploy is expected;
alert when it keeps rising, because then no running version knows that type.

Deploy the dispatcher that knows a new type before the producers that write it: rows of a type that no dispatcher knows
yet slow the rows behind them, and a deferred one can wait up to fifteen minutes after the dispatcher is deployed.

## Direct RabbitMQ publishing

For new direct RabbitMQ setups, reference the optional
[MessagePack integration](../Princz.Outbox.Serialization.MessagePack/README.md) and call
`services.AddRabbitMqOutboxSerializer()`. It defaults to plain MessagePack
(pass `useLz4: true` for LZ4), supports public event classes without attributes, and can decode existing JSON
rows. Pass the resolved `IOutboxSerializer` as `RabbitMqOutboxPublisherOptions.Serializer`
so each stored row gets the matching content type. Explicit JSON and MemoryPack
registrations remain supported; register one serializer, since a second registration throws. MemoryPack
requires generated event contracts. Payload formats: MemoryPack, MessagePack (Standard or the .NET-only Native
resolver), and either of them with Zstandard level 3 and a trained dictionary through the optional
[Zstd integration](../Princz.Outbox.Compression.Zstd/README.md). See the [codec and incremental-reader measurements](performance/rabbitmq-codecs-streaming-2026-11-05.md), including the large-message allocation fix and compression tradeoffs.

Register the publisher with `services.AddRabbitMqOutboxPublisher(connect, configure)`. `connect` is a function of the
service provider and a token that opens the connection and returns it; `configure` sets
`RabbitMqOutboxPublisherOptions`. Nothing connects while the host starts. The first publish calls `connect` and then
opens the channels, and every publish that arrives meanwhile waits for that same attempt, each until its own deadline.
A publish whose deadline ends first is released as an outage, and the attempt goes on for the next batch. So the host
starts, and an application that also writes the outbox keeps writing, while the broker is down.

- **Ownership.** The publisher owns the connection that `connect` returns. The container disposes the publisher, which
  waits for an attempt in progress, disposes its channels and then the connection. Disposal cancels the token passed to
  `connect`; a connection that arrives after disposal has begun is disposed too. Do not use the connection elsewhere.
  Pass the token on to `CreateConnectionAsync` and the declarations: disposal waits for the attempt without a limit, so a
  `connect` that ignores the token holds up the end of the process for as long as it runs.
- **A `connect` that throws.** The publisher sees only a connection that `connect` returns. If `connect` opened one and
  then threw, for example because a declaration was refused (406 `PRECONDITION_FAILED` for an exchange that exists with
  another type, or 403 for a missing permission), it must dispose that connection itself before throwing, as the README
  quick start does in a `catch`. Otherwise every failed attempt leaves an open connection, which the client's heartbeat
  keeps alive, until the broker's connection limit refuses other applications too.
- **One attempt, without retries inside.** Make `connect` try once and let the publisher repeat it. The first batch
  waits for the attempt until its `PublishBatchTimeout`, inside its database transaction, holding its rows and its
  database connection. Once an attempt has outlived one such deadline, later publishes do not wait for it: they are
  answered at once as an outage until it ends, and that is logged once. Give the connection factory a connect timeout
  well below `PublishBatchTimeout` (both are 30 seconds by default), so that an unreachable address ends as a failed
  attempt with its own reason in the log. Give every step inside `connect` a time limit: an attempt that never ends is
  never replaced, and every publish stays an outage until the process restarts.
- **Topology.** Declare exchanges, queues and bindings in `connect`, on a channel of the new connection, before you
  return it; the publisher declares nothing. `connect` runs again only after a failed attempt, so the declarations must
  be repeatable (the same arguments each time), as RabbitMQ requires anyway. Without them, a missing exchange is an
  outage, as with `CreateAsync`.
- **Broker down or a wrong password.** Until the publisher is connected, every message of a batch is an `Outage`: it is
  released, spends no retry, and the dispatcher pauses as for any outage. The error text is
  `RabbitMQ is not connected: ` followed by the type and message of the exception `connect` threw. RabbitMQ.Client's
  messages name neither the password nor the connection string (a wrong password reads `BrokerUnreachableException:
  None of the specified endpoints were reachable`). A failed attempt answers for one second, so the messages of one
  batch do not each try. The publisher logs the text once at Warning level, and again only when the text or the type of
  the innermost exception changes, under the category `Princz.Outbox.Transport.RabbitMq.RabbitMqOutboxPublisher`. Keep
  secrets, and values that change with every attempt such as request ids or times, out of the messages of your own
  `connect`: each new text is logged again. With `AddOutboxChecks`, the `outbox-broker` health check
  reports the outage once it has lasted longer than `UnhealthyOutage`. A wrong password or an unknown host therefore
  shows in the log and in that check, no longer as a failed start. With an empty outbox nothing connects, so such a
  mistake stays unseen until the first message is dispatched: write a test message after a deployment, or keep
  `CreateAsync` where the start must prove the connection. A `connect` that throws, returns null, or returns a
  connection on which the channels cannot be opened counts the same; the connection of the last case is disposed.
- **After the first connection.** `connect` is never called again. A later drop is handled by the client's automatic
  recovery, as with `CreateAsync`, and messages are outages meanwhile. If you set `AutomaticRecoveryEnabled = false`,
  a closed connection stays closed until the process restarts. The client does not recover a connection that the broker
  closed with `ACCESS_REFUSED` either: it too stays closed until the process restarts, and the `outbox-broker` check
  reports the outage.
- **Cost.** Once connected, a publish costs one more null check and allocates nothing more than through
  `RabbitMqOutboxPublisher` itself.
- **Registration.** The options are checked when you call it, so a wrong value fails before the host is built. A
  `WireFormats` registry this transport cannot send fails when the publisher is first resolved. An `IOutboxPublisher`
  registered earlier wins, as with the other transports, and `AddOutboxWireFormats` finds the registry in the options.

Keep `RabbitMqOutboxPublisher.CreateAsync(connection, options)` when the application owns the connection: when it shares
the connection with other code, or must not start without the broker. Then register the result as `IOutboxPublisher`
before the normal outbox helpers. A singleton DI factory returning the created instance lets the container own its
asynchronous disposal; dispose the publisher before the connection. If the same process also consumes from
RabbitMQ, consider a connection of its own for the publisher: in one Windows screen the
burst rate rose from 6,458 to 7,757 messages per second, but the ranges overlap and a steady
3,000 per second showed no gain
([results](performance/e2e-matrix-results-2026-12-04.md#result-3-the-publishers-connection-and-the-queue-type)).

Give the publisher's connection a short heartbeat:
`new ConnectionFactory { RequestedHeartbeat = TimeSpan.FromSeconds(10) }`. When the broker or the network goes silent
without closing the connection, each attempt hangs until `PublishBatchTimeout`, keeps its transaction open and counts as
`Unavailable`. Once the client has closed the connection, an attempt fails at once as an `Outage`, which never spends a
retry. In one test with a paused broker the client closed the connection after 30 s with this setting. With the default of
60 s, ten earlier runs with a pause of 300 s show only that it closed between 211 and 241 s after the pause.

The adapter shares a fixed set of channels (default four) between concurrent
publishes, with persistent messages, mandatory routing, and broker confirmation
tracking. A publisher is called once per message by default. With `OutboxOptions.BatchPublish`
(off by default), a publisher that implements `IOutboxBatchPublisher` gets each batch of more than
one message in a single `PublishBatchAsync` call and reports one result per message.
`RabbitMqOutboxPublisher` has that batch path: it sends a batch on one channel, back to back, and
reads the confirmations together; a message that closes that channel then interrupts up to
`PublishParallelism` messages of its batch, which are sent again. `PublishParallelism` (default 16), not `ChannelCount`, sets how many
publishes each batch has in flight on either path; with `ConcurrentBatches` above one, the batches add up. 16 is about 2x faster than 4 (confirm p99 0.85 -> 1.21 ms on localhost), but a broker
stall charges a retry only to the messages still in flight in a fresh batch that had a confirmed publish,
so up to 16 messages per stalled batch rather than 4. See [the measurements](performance/experiments-2026-11-08.md#e3-publish-parallelism). Mandatory returns and nacks fail only
their own publish: a message that the broker returned because no queue took it is `Failed`, charged and a dead letter after
its last retry, in every batch and on both lanes, unless its type has `AllowNoSubscribers()`
([Events that nobody reads yet](#events-that-nobody-reads-yet)). A closed channel fails everything in flight on it (a batch shares one channel, so up to `PublishParallelism` of its messages): those messages
are republished one at a time, which can produce duplicates, and only a message that
closes a channel while alone spends a retry. A closed connection, or a missing or
forbidden exchange, counts as an outage and pauses dispatch until it is fixed, even if
earlier messages in the batch were confirmed, so alert on `PublisherOutages`. So does a connection that the
broker blocks during a memory or disk alarm: from the broker's `connection.blocked` notice until its unblocked
notice every publish that starts after the notice returns `Outage` at once, instead of holding its batch's
transaction until `PublishBatchTimeout`. The broker sends the notice only after a publish arrives, so the batch in
progress when the alarm starts still holds its transaction until `PublishBatchTimeout`; its messages in flight
then count as `Outage` too and spend no retry. A connection that was already blocked before the publisher was
created is noticed only at the broker's next notice. It sends stored bytes without deserializing and serializing again. The
application owns topology declarations/bindings and supplies a valid routing key.

#### Events that nobody reads yet

A RabbitMQ message that reaches its exchange but no queue is `Failed`: it is charged, retried, and a dead letter after the
last retry (about 12.5 minutes with the default `RetryIntervals`). This holds for both direct RabbitMQ publishers, on their own
exchange and on one that a wire format names, and for `MassTransitOutboxPublisher` on RabbitMQ, which sets `Mandatory` for
this. For an event type that may have no subscriber yet, say so once at startup, in every process that dispatches:

```csharp
MessageTypeHelper.AllowNoSubscribers<OrderArchived>();
```

Such a message then counts as published when no queue takes it. The exception covers only "the exchange exists and nothing is
bound": a missing exchange stays a failure. A destination that names a queue (an empty `Exchange`, or `SendToQueue` in a wire
format) is refused when the publisher is created, because RabbitMQ confirms a message to a queue that does not exist when the
`mandatory` flag is off. The rule sees only "no queue at all": when one of several subscribers is missing, nobody notices. On
AMQP 1.0 RabbitMQ gives the same answer for a deleted exchange, so the publisher asks the broker once more for each such message
that no queue took. Kafka, NATS, the other MassTransit transports and the Wolverine bus publisher do not change.
Broker-closed channels are recreated on the next attempt, so a repaired exchange or
binding can recover through the same publisher instance.

An explicit `ContentType` overrides serializer metadata for every row; leave it unset
for mixed JSON/MessagePack tables. Without it, each row's stored format sets the content type;
a custom format needs `Serializer` to map it, or is sent as `application/octet-stream`.
Every message carries `message-id`, `type` (the type id), `timestamp` (the id's time), and,
when stored, `correlation-id` and a `traceparent` header. `RoutingKeyForType` routes by type id,
resolved once per type; AMQP 0.9.1 limits a routing key to 255 UTF-8 bytes, and a longer one fails every publish of
that type, each charged to its message. By default this adapter sends the stored bytes as they are, which a default MassTransit endpoint
or Wolverine listener does not read; register the types they consume in `WireFormats`
([MassTransit and Wolverine consumers](#masstransit-and-wolverine-consumers)). `MassTransitOutboxPublisher`
(`AddMassTransitOutboxPublisher()`) is the other way to reach MassTransit consumers. It pays a deserialize, a MassTransit reserialize and one pipe allocation per
message, where `RabbitMqOutboxPublisher` sends the stored bytes as they are: in the publisher comparison (512 B, batch
100, consumer included) MassTransit measured 2,811 msg/s and 27.5 KB per message against 7,408 msg/s and 3.5 KB
(`benchmarks/Outbox.Comparisons/results/publishers-final`). `MassTransitOutboxPublisher` does not override
`PublishAloneAsync`, so a failure of the bus's shared channel is charged to every message in flight on it, not only
to the one that caused it.

A MassTransit bus that publishes events implementing `IOutboxEvent` (through `MassTransitOutboxPublisher` or its own
`Publish`) must exclude the library's interfaces from its publish topology:

```csharp
bus.UsingRabbitMq((context, cfg) =>
{
    cfg.Publish<IOutboxEvent>(p => p.Exclude = true);
    cfg.Publish<IOutboxCorrelated>(p => p.Exclude = true); // when events implement it
    // ...
});
```

MassTransit's publish topology is polymorphic: it declares an exchange for every interface a published type implements
and binds the type's exchange to it. Without the exclusion the first publish creates `Princz.Outbox:IOutboxEvent` and
binds every event's exchange to it, so all events of the host flow into one exchange that nothing should consume. The
`Billing.Service` sample shows the lines.

`RabbitMqOutboxPublisherOptions.ZeroCopyBody` is obsolete. Leave it unset to use the default copy path. An existing opt-in
lets RabbitMQ.Client 7.3 send each payload from the batch's own memory instead of copying it into a buffer of its own
first. The publisher still returns at the publish deadline. If the client is still writing a payload, the message's
`ContentLease` keeps its memory valid.
[Zero-copy publish body](performance/options.md#zero-copy-publish-body-rabbitmqclient-73) for what it needs and costs.

### Publishing through a Wolverine bus

The package works with WolverineFx 6.59.1 up to, not including, 7.0. Install `Princz.Outbox.Transport.Wolverine` and
register `AddWolverineOutboxPublisher` alongside the Wolverine host. The publisher uses the stored JSON, message ID, correlation ID and trace parent. Configure `EndpointForType[typeof(T)]`
with the name or URI of a configured RabbitMQ publishing endpoint, or set `DefaultEndpoint` for types without a mapping.

The host checks every route after Wolverine starts. Endpoints must run on the real RabbitMQ transport and send inline
(`SendInline()`).
`Durability.UseSyncRetryBlock` must be true. In `ConfigureChannelCreation()`, enable both
`PublisherConfirmationsEnabled` and `PublisherConfirmationTrackingEnabled`. Wolverine 6.59.1 enables confirms in
`ServerlessWithOutbox` and forces RabbitMQ endpoints to durable mode, so that mode fails the inline check.
The publisher holds sends until those checks pass. A failure on a sending endpoint that reports a disconnected or
reconnecting state returns `Unavailable`. A fresh batch with no confirmed sends pauses dispatch and spends no retry.

RabbitMQ can confirm an unroutable message when Wolverine sends without `mandatory`. Wolverine sets `mandatory`
for queue endpoints in `ServerlessWithOutbox`. Use the direct RabbitMQ publisher with a Wolverine wire format when you
need unroutable publishes reported as failures.

**The publisher makes every message on its endpoints persistent.** Wolverine 6.59.1 does that only for durable endpoints,
and the outbox needs inline ones. A classic queue drops a non-persistent message when the broker restarts, although RabbitMQ
confirmed it. The library therefore wraps the envelope mapper of each endpoint named in the options, also one that you set
with `UseInterop(...)` or `UseMassTransitInterop()`. This also covers messages that the application itself sends to such
an endpoint. A classic queue writes a persistent message to disk before it confirms, so those sends take longer. Set
mappers in `UseWolverine()`. The start fails with an error that names the endpoint when its mapper was replaced later, or when the
endpoint was looked up before the host started.

**Do not purge the queues at the start.** Leave out `AutoPurgeOnStartup()` in a host that sends outbox events. At its start it
can delete messages that wait in the queues, and the outbox already counts them as published (5 of 5 were gone in a run
without `AutoProvision()`).

**Do not schedule these messages.** An outgoing rule that delays a message (`ScheduleDelayed`, `ScheduleAt`) makes Wolverine keep
it in a local queue and return, without a confirmation of RabbitMQ. The publisher refuses such a send before anything is handed over and
reports it as failed, so the row is tried again and ends as a dead letter if the rule stays. Remove the rule, then replay the row.

**A host that stops.** Once Wolverine shuts down it no longer sends, and its call returns as if it had. The publisher reports only a
message that reached Wolverine's RabbitMQ sender as published. The other rows stay pending without a spent retry, and the next host sends them.

**Leave out sending failure rules (`opts.SendingFailure`, or `ConfigureSending` for one endpoint) that can match a send of
the outbox.** With such a rule Wolverine treats a failed send as handled and reports no error. The publisher looks at the
number of failed attempts instead, and reports the send as failed. So no event is lost, but two effects remain:

- When a later try of Wolverine delivers the message, the outbox still counts the send as failed and sends the event
  again. If that happens on every attempt, the row ends as a dead letter although the event arrived. The stored error says so. Check
  the consumer before you replay such a row.
- A rule for another error has the same effect, because every failed attempt of Wolverine counts.

At the start the host logs one warning for each endpoint with such rules, and names them. The outbox retries by itself, so
remove them.

An envelope mapper of your own may throw any exception; the send is then reported as failed. Without the library's wrapper
Wolverine ignores a `NotSupportedException` on an endpoint with telemetry, and sends nothing.

Wolverine reports a missing exchange as an error with reply code 404, which this publisher returns as a missing destination
(`Unavailable` with `OutboxPublishResult.DestinationMissing`). In some runs RabbitMQ closed Wolverine's whole connection over
it; the sends then fail without the code for about 5 seconds and stay plain `Unavailable`. Wolverine gives no sign of a missing
queue or binding: without `mandatory` it gets a confirm, so the row is completed and the message is gone. A registered type
without an endpoint and without a default route is `UnknownType` on this publisher, so its rows are released or deferred like
those of a type no version knows. `MassTransitOutboxPublisher` on RabbitMQ reports a message that no queue takes as `Failed`
([Events that nobody reads yet](#events-that-nobody-reads-yet)); on other MassTransit transports the publish succeeds.

### MassTransit and Wolverine consumers

`RabbitMqOutboxPublisherOptions.WireFormats` sends chosen message types in the shape a MassTransit 8 or Wolverine 6
consumer reads, to the destination it listens on, from the stored JSON and without deserializing it. The AMQP 0.9.1 and 1.0
and Kafka publishers read it, and the NATS publisher reads its Wolverine formats (see below). A type without an entry is sent as before.

```csharp
var formats = new OutboxWireFormats()
    .MassTransit<OrderPlaced>(m => m.SendToQueue("order-placed"))         // envelope to a consumer's queue
    .MassTransit<PaymentCaptured>(m => m.Publish())                       // envelope to the type exchange Ns:PaymentCaptured
    .MassTransit<StockReserved>(m => m.SendToQueue("stock").RawJson())    // raw JSON + MT-MessageType, for UseRawJsonDeserializer()
    .Wolverine<ShipmentRequested>(w => w.SendToQueue("shipments"))        // stored JSON, type = Wolverine's type name
    .Wolverine<InvoiceIssued>(w => w.Publish())                           // conventional exchange named after the type
    .Wolverine<OrderShipped>(w => w.MassTransitInterop().SendToQueue("shipping")) // envelope + type name, UseMassTransitInterop()
    .Wolverine<AuditEntry>(w => w.RawJson().SendToQueue("audit"));        // no type name, for DefaultIncomingMessage<T>()
services.AddOutboxWireFormats(formats);   // start-up check of each type's serializer, one log line per type
var publisher = await RabbitMqOutboxPublisher.CreateAsync(connection, new() { WireFormats = formats }); // same instance, or the start-up check fails
```

- **What is sent.** The MassTransit envelope (`application/vnd.masstransit+json`) holds `messageId` (the outside id, else the row id),
  `correlationId`, `conversationId`, `initiatorId` and `headers` when stored, `messageType` (the type's URN, then its base classes and interfaces, so interface
  consumers match), the stored JSON unchanged as `message`, and `sentTime` (the time in the row id, so every attempt sends
  the same bytes). MassTransit and Wolverine's MassTransit interop mode read `MT-Activity-Id`, and Wolverine native
  reads `parent-id`. Wolverine raw JSON carries the standard `traceparent` header only, so Wolverine does not populate
  the envelope's parent in that mode.
  `message-id` and `correlation-id` are the row's on every format. Names are computed for top-level, non-generic types
  without a naming attribute; any other type throws at registration and names the override (`Urns`, `EntityName`,
  `TypeName`). Queue names are never computed: pass the consumer's.
- **MassTransit's own content (optional).** An unchanged consumer can depend on what a MassTransit 8.5 producer sends besides the
  body: ids, addresses, headers and the JSON style. Two settings give it that, and both are needed:

  ```csharp
  // Where messages are stored
  services.AddOutboxSerializers(defaultSerializer, s => s.For<OrderPlaced>(SystemTextJsonOutboxSerializer.CreateMassTransit()));
  // Where they are sent, and in every host that declares the formats
  formats.MassTransit<OrderPlaced>(m => m.Publish().NativeContent(new Uri("rabbitmq://broker/orders"), "order-service"));
  ```

  `CreateMassTransit` writes camelCase, `decimal` as text at every depth and all members of an object behind an interface. It takes
  the correlation id by MassTransit's rule: the one in the options, `CorrelatedBy<Guid>`, else the first property of type `Guid` named
  `CorrelationId`, `EventId` or `CommandId`. Give a rule of your own with `CorrelateBy<T>(...)`. `NativeContent` adds the conversation id
  and the addresses, and to raw JSON the headers with the ids and `MT-Host-Info`, without which `context.Host` is null there. Other
  readers of the queue must accept `decimal` as text. The remaining differences are listed in
  [interop/masstransit](../interop/masstransit/README.md#with-masstransits-own-content).
- **Publishing inside a MassTransit consumer.** With `CreateMassTransit`, a message that is published while `InboxFilter` or
  `InboxConsumer` handles another one takes over its conversation id and its headers, and has its
  correlation id, else its request id, as the initiator id. In an `InboxBatchConsumer` it takes nothing over, because the messages
  of a batch can belong to different conversations and tenants: set the headers in the options. This ends with the delivery: work that the handler started and did not
  await takes nothing over afterwards. Names of the library, the framework and the transport are not copied, so a header of your
  own that is named `id` or `type` is not copied either. A header that cannot be stored is left out and counted in
  `outbox.copied_headers_dropped`, and the publish goes on. Wolverine handlers copy nothing.
- **The consumer's side.** A MassTransit consumer of an interface needs the concrete type's exchange bound to the
  interface exchange. Set `DeployPublishTopology = true` and register the concrete publish topology with
  `cfg.Publish<ConcreteMessage>(_ => { })` on the consuming bus. A MassTransit raw JSON format needs
  `UseRawJsonDeserializer()` on the endpoint, and MassTransit then decodes
  `SentTime` from the message id, which is wrong for outbox ids. `MassTransitInterop()` needs `UseMassTransitInterop()` on
  the Wolverine listener, and `RawJson()` needs `DefaultIncomingMessage<T>()`.
- **Declaring MassTransit's publish topology (optional).** `RabbitMqMassTransitTopology.DeclareAsync(connection, types)`
  declares what MassTransit 8.5's own publisher declares for each type: a durable fanout exchange named as MassTransit
  names it (nested and generic types included; a type nested in a generic type throws `ArgumentException`), and a binding from it straight to the exchange of each base class and
  interface that MassTransit counts as a message type. A consumer of an interface then receives the direct publisher's
  messages without changes on the consuming bus; without the binding the message does not reach it. A type marked
  `[ExcludeFromTopology]` gets no exchange, and the types around it still do. The step never deletes anything and can run
  again. Call it in `connect` before you return the connection, or from your own entry point as a command in the
  deployment, for installations where the producer's user may not create exchanges. When the broker refuses a
  declaration, for an exchange that exists with other settings or for a missing configure right, it throws
  `InvalidOperationException` with the broker's error, what it declared before (that stays), and the names of all its
  exchanges; repair the cause and run it again. A type with `[EntityName]` or `[MessageUrn]` throws, because its name is
  not computed. It was compared with MassTransit 8.5.12 on RabbitMQ 4.4; MassTransit 9 was not run.
- **The stored JSON.** The bytes reach the consumer unchanged, so they must be what it reads. Both frameworks read
  property names in any case and enums as numbers: a string enum converter in the outbox's `JsonSerializerOptions` makes
  every message fault in the consumer (MassTransit's `_error`, Wolverine's dead-letter queue) while the outbox reports
  `Published`. Every formatted type must be stored as JSON with no encoding: give it a JSON serializer with
  `AddOutboxSerializers(default, s => s.For<T>(new SystemTextJsonOutboxSerializer(options)))`. A row stored otherwise is
  `Rejected` (dead-lettered at once), and replaying it does not help. For a type that already has rows, deploy the JSON
  serializer to every host that writes the type first, wait until none of its rows in another format is left (pending,
  waiting for a retry, or dead-lettered and still to be replayed), then deploy the wire format to the dispatcher.
- **Every type id must be registered** in the dispatching host once `WireFormats` is set, also the types without a
  format: a row of a type id that `MessageTypeHelper` does not know is `UnknownType`, released or deferred without a
  retry, because the publisher cannot tell which format it needs. When such rows fill half of a full read and this
  process reads them a second time, they are deferred for one to fifteen minutes, so the rows behind them are still
  published; they are retried until a version that knows the type takes them, and never dead-lettered. Alert on the `outbox.unknown_type` counter.
- **A missing destination is the message's failure.** The publisher declares no topology (only the optional step above does). A format's queue that does not
  exist, a format's exchange that does not exist, and a format's exchange with nothing bound to it (including a
  `Publish()` before the first subscriber, where MassTransit's own publish succeeds silently) are `Failed`: charged,
  retried, and dead-lettered (replayable) when the retries run out. The publisher's own exchange keeps its rules above.
  A missing exchange closes the channel and names no message, so the messages in flight on that channel are sent again
  alone to find the one it belonged to; the exchange is then marked missing for
  `RabbitMqOutboxPublisherOptions.MissingExchangeRetryDelay` (5 s, the default first retry interval: set it to your first
  interval), during which its messages fail without a send. A consumer started after its producer therefore has a
  window of the retry budget: the default `RetryIntervals` give 5 attempts over 12 minutes 35 seconds. A format's
  `RetryMissingDestinationAfter(delay)` replaces the intervals for a missing destination, so the window is
  (attempts - 1) × delay, for example 40 minutes with 5 attempts and 10 minutes; a consumer later than that leaves dead
  letters to replay.

### Choosing how to publish to MassTransit consumers

There are two ways to reach MassTransit consumers. `MassTransitOutboxPublisher` deserializes each row with the outbox's
`IOutboxSerializer` (by the row's stored format and encoding) and hands the object to MassTransit's `Publish`, so the bus serializes it again with its
own serializer and its publish topology, filters and conventions apply. The direct publisher with a MassTransit wire format
(`RabbitMqOutboxPublisher`) never builds the object: it writes the envelope around the stored JSON, sends it to the queue or
exchange you name, declares nothing, and rejects rows not stored as plain JSON. Both send the row id, or the outside id, as the message id,
the stored correlation id, and the stored traceparent as `MT-Activity-Id`; with a listener on MassTransit's activity
source the bus replaces that header with its own send activity, which continues the stored trace. The consumer of the
direct path reads an envelope with only `messageId`, `correlationId`, `messageType`, `message` and `sentTime`, and a
body that is the stored JSON byte for byte.

| Your situation | Use |
|---|---|
| The send side needs MassTransit itself: its publish or send filters, its publish topology, a serializer other than JSON, or rows stored in a non-JSON format | `MassTransitOutboxPublisher` |
| The consumers are MassTransit consumers, and the send side needs none of the above | `RabbitMqOutboxPublisher` with `.MassTransit<T>(...)` wire formats |
| No MassTransit on either side | `RabbitMqOutboxPublisher` without wire formats (raw bytes) |

![Allocation per message, MassTransit bus publisher against the direct RabbitMQ publisher](performance/data/unmeasured-items-2026-11-27/charts/choice-allocation.svg)

*Allocation per message at one message per batch: 27,490, 88,493 and 432,674 B for the bus publisher at 512 B, 8 KiB
and 50 KiB, against 1,044 to 1,354 B for the direct publisher sending raw bytes (26x to 320x; 31x to 457x at batch 100).
Median of 12 samples, line from the lowest to the highest sample. Windows 11 workstation, 2026-11-27.*

![Throughput at 512 B, a lead](performance/data/unmeasured-items-2026-11-27/charts/choice-throughput.svg)

*Throughput at 512 B, a lead and not a result: the bus publisher reached 0.35x to 0.42x of the direct publisher's
messages per second at batch 1 and 0.34x to 0.38x at batch 100, in each of the 4 runs. Windows 11 workstation,
2026-11-27.*

Read these numbers with their limits. On that host allocation numbers are results and throughput numbers are leads.
Allocation is counted for the whole process, and the bus row's MassTransit consumer runs in the same process and builds
each message again (its type has a string `Data` property), so the bus row is an upper bound for the publisher alone.
The direct row is the raw path read by a plain RabbitMQ consumer: the lane has no row for the direct path with the
MassTransit envelope and a MassTransit consumer. A micro benchmark (I01) puts writing the envelope at about 16 ns more per
message than copying the raw bytes at 256 B, and 18 ns more at 4 KiB, with no extra allocation. The runs and the host
are described in [the results of 2026-11-27, section 4.3](performance/unmeasured-items-results-2026-11-27.md#43-r3-the-publishers-lane-focused-rows-u5-to-u8);
these two rows come from its R2 runs ([section 4.2](performance/unmeasured-items-results-2026-11-27.md#42-r2-head-against-the-base-before-the-audit-u2-u3-u8-u12)),
and `charts/make_choice_charts.py` beside the charts redraws them from `lanes-samples.csv`.

### Wire formats on Kafka and NATS

The Confluent and Dekaf Kafka publishers accept `WireFormats` for MassTransit rider and Wolverine consumers. A format topic
takes priority over `TopicForType` and the default topic on batch, single and isolated sends. The body is the stored JSON.
Confluent disables automatic topic creation when a registry is supplied, unless the caller has explicitly configured it.
An explicit unknown-topic error is `Failed` for a format topic. Before Confluent knows a topic is missing, sends can time
out as `Unavailable`. Dekaf treats a missing topic and a metadata timeout for an unseen format topic while every broker
is down as `Failed`.

With `NatsOutboxPublisherOptions.WireFormats`, a Wolverine format can set a subject and sends Wolverine's
`message-type`, `id` and `parent-id` headers with the stored JSON. A format subject with no responders returns
`Failed` while the connection is open. A wildcard stream that captures a mistyped subject still acknowledges it as
`Published`. The type name goes into a header, so it must fit the connection's header encoding
([Direct Kafka and NATS JetStream publishing](#direct-kafka-and-nats-jetstream-publishing)).

When a registry is supplied, an unregistered type id returns `UnknownType` and a formatted row stored with a non-JSON codec
or encoding returns `Rejected`. A missing format destination uses `RetryMissingDestinationAfter` if supplied.

### Publishing over AMQP 1.0

`RabbitMqAmqp10OutboxPublisher` (package `Princz.Outbox.Transport.RabbitMqAmqp10`, measured for allocation only) is a second
direct publisher, on the official `RabbitMQ.AMQP.Client`. Start with `RabbitMqOutboxPublisher`. Choose this one when you
need one of the four things it gives.

**How to create it.** Build `RabbitMQ.AMQP.Client.ConnectionSettings` at host startup, pass them to
`RabbitMqAmqp10OutboxPublisher.CreateAsync` with `RabbitMqAmqp10OutboxPublisherOptions`, and register the result as
`IOutboxPublisher`. The publisher opens its own connection from the settings, replaces it when it can no longer open a link on
it, and closes it at dispose; the host cannot share that connection with its consumers. Recovery, queue locality (`Affinity`)
and OAuth2 token refresh are settings of the connection. `Exchange` and `RoutingKey` name the target; with an empty exchange the
routing key is a queue name. `CreateAsync` opens the link of `RoutingKey`, so a missing exchange fails at startup, and the
connection is closed again. The client's settings builder defaults to SASL ANONYMOUS; set `SaslMechanism.Plain` for a user with
a password.

**What it gives.**

- The broker's reason on every refusal. An unroutable message is released (`Failed`, as a `basic.return` is on 0.9.1; `Published` for a type with
  `AllowNoSubscribers()`). A full
  queue (overflow `reject-publish`) refuses with its name, stored as the row's error: `Queue 'orders' is full (maxlen).`
  `QueueFullRetryDelay` gives such a row its own retry delay.
- One sender link per routing key (`RoutingKeyForType`), so a target that grants no credit does not hold back the others.
- `RabbitMqAmqp10OutboxPublisherOptions.WireFormats` supports the [MassTransit and Wolverine formats](#masstransit-and-wolverine-consumers).
  A configured destination takes priority and gets a separate sender link by address. Formatted rows use text GUIDs even
  with `IdFormat = Uuid`. With a registry, unregistered type ids return `UnknownType`, and a missing format destination or
  binding returns `Failed`, with `RetryMissingDestinationAfter` when set. A broker outage leaves those rows uncharged.
- Delayed delivery: `DeliveryDelayForType` holds a message type back for a time counted from the publish. It needs a quorum queue
  on RabbitMQ 4.4 or later; a classic queue ignores the delay and delivers at once.
- `subject` (the type id) and application properties, which a stream consumer can filter on the server (RabbitMQ 4.1 and 4.2).

**What a reader sees.** An AMQP 0.9.1 reader sees what `RabbitMqOutboxPublisher` sends, so a consumer does not care which
publisher sent a message. A message with a delivery delay also carries the header `x-opt-delivery-time`.

| Stored row | AMQP 1.0 | Seen over AMQP 0.9.1 |
|---|---|---|
| outside id, else the id | `message-id`: "D" text, or a UUID with `IdFormat = Uuid` | `message_id` (with `Uuid`: `urn:uuid:` and the id) |
| type id | `subject` and the annotation `x-basic-type` | `type` |
| time in the id | `creation-time`, milliseconds; absent for an id that carries no valid date | `timestamp`, seconds |
| format | `content-type` | `content_type` |
| encoding | `content-encoding`, absent for none | `content_encoding` |
| correlation id | `correlation-id`, in the id's format; absent when null | `correlation_id` |
| traceparent | application property `traceparent`; no section when the row has none | header `traceparent` |
| content | one `data` section | body |
| (always) | `header.durable = true` | persistent |

**What it costs, and its limits.**

- It allocates per message: the client builds and encodes a message object for each send. The publisher alone allocated
  3,249 to 3,316 B per message at 512 B (2026-12-02), against about 350 B over AMQP 0.9.1. It has no batch path.
- It needs RabbitMQ 4.0 or later, 4.3 for the queue name and reason, 4.4 for delays.
- **A message over the broker's size limit costs two connections.** RabbitMQ 4.4 answers it by ending the AMQP session, which
  `RabbitMQ.AMQP.Client` 1.6.0 shares between all links of a connection and does not replace. The publisher then replaces the
  connection, at most once a second, but at once for a message sent alone; the messages in flight with the large one, and
  the ones that meet the ended session before the replacement, are interrupted and sent again alone, and the large one, sent
  alone, is dead-lettered and ends the new session too. The session ends for every link of the connection: with
  `RoutingKeyForType`, a message alone on another link is sent once more on a new link and is not charged. A message alone
  sent while a send that passed its deadline is still with the client reports a link error as an outage, because the error
  may be that send's.
  `MaxMessageBytes` dead-letters a larger row without sending it, which saves both replacements, counting the MassTransit
  envelope when used. Its default, 16 MiB less 64 KiB, fits a broker with the default `max_message_size`. Set it a little
  below your broker's limit when that differs.
- When the connection goes down, the publisher closes its links and publishes are an outage. The client recovers the connection,
  and the next send on each link opens a new one.
- A target that is deleted under the publisher (the exchange, or the queue of an empty exchange) is an outage while it is
  missing; a deleted exchange releases one message first (`Failed`). The publisher drops the dead link and opens a new one
  when the target exists again, so nothing is charged and no restart is needed. With `RoutingKeyForType`, a missing target of one
  type is a missing destination instead: its rows are charged while other types publish, otherwise deferred once they fill half
  of a full read, and do not block them.
- A link that cannot be opened is tried again after one second, not for every waiting message.
- A send that passes its deadline stays with the client, which has no way to withdraw it, and may still be delivered later. The
  publisher hands a link no further send once 128 of its sends are like that. Publishes there are then an outage until the
  broker answers when the link's target is the publisher's only one. With `RoutingKeyForType` or wire formats they are
  `Unavailable`, as on AMQP 0.9.1, so batches that also hold rows of other destinations go on: in a run on three nodes all
  1,500 healthy messages went out, where before the worker stopped after 684. A fresh batch with only rows of the hanging
  queue still publishes nothing and counts as an outage, so the fresh lane waits on those rows until
  `ChargeUnavailableAfter` ends the stall, or until the queue answers. Because the result is plain `Unavailable`, the retry
  lane spends no attempts when no destination answers, while the fresh lane of the same process meets the outage too
  (the first limit in [durable processing](#durable-processing)). The sends already with the client at that moment stay
  there, so a
  broker alarm holds up to 127 messages plus the sends in flight when the limit is reached, per link, and can deliver as
  many duplicates when it ends.
- A link open that the broker never answered leaves a publisher object registered in the connection until the publisher
  replaces that connection. The client's public surface offers no way to remove it.

## Direct Kafka and NATS JetStream publishing

Register the selected publisher as a singleton `IOutboxPublisher` before adding the outbox services. Both send stored bytes. Consumers need the matching decoder and can deduplicate deliveries on the message id with `InboxProcessor` (see [Consumers on other transports](#consumers-on-other-transports)). See `KafkaOutboxHeaders` and `NatsOutboxHeaders` for the wire metadata.

```csharp
using Confluent.Kafka;
using Microsoft.Extensions.DependencyInjection;
using Princz.Outbox;
using Princz.Outbox.Transport.Kafka;

services.AddSingleton<IOutboxPublisher>(_ => new KafkaOutboxPublisher(
    new ProducerConfig { BootstrapServers = "localhost:9092", MessageTimeoutMs = 5000 },
    new KafkaOutboxPublisherOptions { Topic = "outbox-events" }));
```

Kafka owns its producer and defaults to `acks=all` and idempotence. `ReuseAlternatePayloadArray` (on by default) keeps one more payload array of at most 16 KiB per publishing thread, so payloads whose lengths alternate or come back in runs allocate nothing; turn it off when payloads have one fixed length, vary in length every time, or are all larger than 16 KiB. Use a provisioned topic that accepts null keys, or set `KeyByCorrelationId` to key each row by its correlation id. Messages carry the send timestamp and can arrive in a different order across partitions. `message.timeout.ms` defaults to 20 seconds; keep it below `OutboxOptions.PublishBatchTimeout`. A missing or unauthorized topic charges only its own rows when other topics publish. With `TopicForType` or wire formats, such a topic is a missing destination: when nothing else in the batch is published, its rows are not charged and, once they fill half of a full read, deferred, so they do not stop the other topics. Set `OnError` to surface producer diagnostics. The callback runs on the Kafka polling thread and must return without calling the publisher. An interruption caused by a shared Kafka record batch is retried by the dispatcher through a one-record batch before any row is charged.

```csharp
using Microsoft.Extensions.DependencyInjection;
using NATS.Client.Core;
using Princz.Outbox;
using Princz.Outbox.Transport.Nats;

services.AddSingleton<IOutboxPublisher>(sp => new NatsOutboxPublisher(
    sp.GetRequiredService<INatsConnection>(),
    new NatsOutboxPublisherOptions { Subject = "outbox.events" }));
```

Register the host-owned `INatsConnection` and provision a JetStream stream that captures the subject. A PubAck says that the stream took the message, not that a consumer will get it, and the row then counts as published. A stream with interest retention drops a message at once when no consumer exists for its subject, also when consumers for other subjects exist, so create the durable consumers first. A stream with limits deletes the oldest messages when a limit is reached, also unread ones (with `max_msgs` 1, 3 messages were confirmed and 1 was left). Set `max_age` above your longest consumer outage: it deletes unread messages also with `discard: new`. Set the size limits above it too, or use `discard: new`: the stream then refuses a message at the limit, and the publisher reports `Unavailable`. The row is tried again, but can become a dead letter when the stream stays full beside other traffic. With `SubjectForType` or wire formats, a subject that no stream captures (no responders) is a missing destination: charged beside a published message, otherwise not charged and deferred once such rows fill half of a full read. With one subject it pauses dispatch as an outage would. The publisher waits for a PubAck and sends the row id as `Nats-Msg-Id`, which enables stream deduplication within its configured window; an outside id goes into the header `message-id`. Dispose the publisher before closing the connection. [Transport options](performance/options.md#kafka-and-nats-jetstream-publishers)

NATS writes header values with the connection's `NatsOpts.HeaderEncoding`, which is ASCII by default, and would send a
letter it cannot hold as '?'. So the publisher throws when it is created if `ContentType`, or a format's type name or constant
header, has such a letter, and a serializer's content type with such a letter makes that message `Failed`. A strict
encoding that throws instead of writing '?' is treated the same way. Use ASCII names (`TypeName`), or set
the same `HeaderEncoding` (for example UTF-8) on the publisher's connection and on every consumer's.

### Publishing to Kafka over Dekaf

`Princz.Outbox.Transport.KafkaDekaf` holds a second Kafka publisher, on [Dekaf](https://github.com/thomhurst/Dekaf) 1.29.0, a Kafka client written in C#. It is opt-in and new: the Confluent publisher above stays the default choice, and nothing about it changed. Choose this one when a native library is unwelcome, and measure it for your load first ([what is measured and what is not](performance/options.md#kafka-over-dekaf)).

```csharp
using Dekaf;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Princz.Outbox;
using Princz.Outbox.Transport.KafkaDekaf;

services.AddSingleton<IOutboxPublisher>(sp => new KafkaDekafOutboxPublisher(
    builder => builder.WithBootstrapServers("localhost:9092").WithLoggerFactory(sp.GetRequiredService<ILoggerFactory>()),
    new KafkaDekafOutboxPublisherOptions { Topic = "outbox-events" }));
```

- **The same records.** Topic, null key or `KeyByCorrelationId`, the stored bytes as the value, the send time as the timestamp, and the headers of `KafkaDekafOutboxHeaders`, which are the names and values of `KafkaOutboxHeaders`. A consumer cannot tell the two publishers apart, with one exception below. With `KeyByCorrelationId` a key also lands on the partition the Confluent publisher puts it on: the publisher then asks Dekaf for librdkafka's placement (CRC32) in place of Dekaf's own (Murmur2, as the Java client). Set another partitioner in the delegate if your other producers are Java clients.
- **Configuration.** The delegate configures Dekaf's `ProducerBuilder`: servers, TLS and SASL, compression, linger, a logger factory. It runs once per producer the publisher builds (two at most), so it must not depend on running once. The publisher sets a delivery timeout of 20 seconds, a maximum block of 10 seconds, a buffer of 64 MiB and no topic auto-creation before your delegate, and `acks=all` with idempotence after it. Keep the delivery timeout below `OutboxOptions.PublishBatchTimeout`. Dekaf has no error event; its errors go to the logger factory.
- **Start.** The constructor connects to nothing. The first publish starts the producer; until a broker answers, every publish is an outage, which spends no retry.
- **Outcomes.** A record over a size limit is dead-lettered alone; the client splits the batch it was in. A batch the broker rejects for another reason interrupts its records, and the dispatcher retries each alone on a second producer that sends one record at a time. A missing topic, a delivery timeout and replica or leader trouble are `Unavailable`, charged as that status describes. Authentication and cluster authorization failures are outages.
- **A topic the broker says is missing or closed to this client** (unknown topic or partition, invalid topic, topic authorization failed) is a missing destination when `TopicForType` or wire formats are set, as on the Confluent publisher. A metadata timeout and a produce error without an error code are not: they look the same as brokers that are all down, so such rows are released and, while nothing in their batches is published, keep pausing the worker until `ChargeUnavailableAfter`, when set, charges them.
- **A missing topic** is reported after the maximum block, because the client keeps asking for its metadata that long. The publisher remembers it: for a second every publish to that topic gets the same result at once, then one publish asks again.

Limits to know before choosing it:

- Dekaf is tested against Kafka 4.0 to 4.4 only, and so is this publisher (4.4.0).
- A message over `MaxMessageBytes` (1 MiB less 16 KiB by default) is dead-lettered without being sent. Dekaf 1.29.0's builder cannot raise the client's request size of 1 MiB, so a topic that allows more does not help; use the Confluent publisher for larger messages.
- When the host listens to the `Dekaf` activity source, a message published singly carries two `traceparent` headers: the stored one first, then one for Dekaf's own send span. A batch-published message carries only the stored one. A consumer that continues the stored trace should read the first header, or the host should not listen to that source.
- In the batch path and the isolated retry, a send that waits for topic metadata or for room in the client's buffer cannot be canceled, because the client may still read the message: it can pass its deadline by up to the maximum block.
- With `OutboxOptions.BatchPublish` and more than one dispatch lane, a batch waits for the sends of the other lanes: the client's flush, which the batch path needs, first waits for everything the producer holds, on every partition. A slow partition then holds back batches for the others. Not measured yet; leave `BatchPublish` off for this publisher where that matters, since single publishes do not flush.
- A `transactional.id` is not supported, and the publisher cannot see one in the configuration.

## Performance choices and evidence

`AddNpgsqlOutboxServices(dataSource, writerMode)` selects the Npgsql producer, all on the business
transaction: `OutboxWriterMode.Array` (the default: one typed UNNEST insert per unit, pooled value
lists and command), `Batch` (one INSERT per message in one `NpgsqlBatch`, one SQL text with every
value a parameter; the batch, its commands and their typed parameters are pooled per provider,
so a warm commit allocates no parameter object per message) or `Copy` (binary COPY). Select by
workload measurements.

Each producer transaction pays one durable commit, so at a high event rate the producers can be the limit. If a business
operation raises several events, save them in its one transaction. In a single-round Windows screen with four producer
workers at 3,000 offered events per second, transactions of 5 or 10 events kept up, while transactions of 1 or 3 events
dropped offers ([results](performance/e2e-local-results-and-decisions-2026-12-04.md#first-local-screen-with-1-3-5-and-10-events-per-transaction)).
In five longer rounds at that rate, 5 events per transaction held only once. Measure your own commit rate before you size
the producers.

### How many saves at once

This matters where your code decides how many business transactions run at the same time: an importer, a worker, or a
consumer that writes events. In a web API the requests decide it. One saver runs one transaction at a time, so the
smallest number that can keep up is

`events per second ÷ events per transaction × seconds per transaction`

At 3,000 events/s, 5 events and 4.9 ms per transaction that is 2.94. Do not stop at the next whole number: 4 savers are
then busy 74% of the time, and while slow commits hold them up, new work waits. Five runs of one minute each at that rate
(8 KB JSON through RabbitMQ, one WSL2 host, 2026-12-07):

| Concurrent savers | p99 from request to commit, median run | Runs with that p99 up to 100 ms and no request dropped | Of those, runs with p99 from commit to handler under 100 ms |
| ---: | ---: | ---: | ---: |
| 4 | 671 ms | 1 of 5 | 1 |
| 8 | 643 ms | 1 of 5 | 1 |
| 16 | 40 ms | 4 of 5 | 3 |

So start with about five times the calculated number, then measure both times on your own disk. Why 8 did not help is not
known, and a higher number is not free:

- The savers share the disk, so each transaction gets slower. With 16 the load of each saver halved instead of falling to
  a quarter.
- The load moves to the consumers. In two of the runs with 16 savers the p99 from commit to handler rose to 401 and 824 ms.
  [Process deliveries in groups](#processing-deliveries-in-groups) to give them room.
- Each saver holds a connection. Keep the pool (`Maximum Pool Size`, 100 by default in Npgsql) above the number of savers
  plus everything else that uses the data source.
- Savers that update the same row wait for each other, so more of them do not help there.

More savers are not always enough. In 20 runs of 2026-12-25 at the same rate, all with 16 savers, only 2 kept the p99 from
request to commit under 100 ms without dropped requests. Those runs had other consumer settings, server GC and slower disk
syncs, and no arm with fewer savers. Their data is not published yet.

More savers do not replace events per transaction: with one event each, 16 savers missed the target in 5 of 5 runs. These
runs used workstation GC and a version before 0.2.0 ([results](performance/quiet-session-wsl-2026-12-07.md#5-producer-five-rounds-at-3000)).

## Payload formats

Payloads can be stored as JSON, MessagePack or MemoryPack. MessagePack can also use LZ4, and any of them Zstd with a trained
dictionary. The table compares five of these with JSON. Sizes are means of 2,000 messages per set relative to System.Text.Json
(Mix: 60% small, 30% medium, 10% large events), from `benchmarks/Outbox.PayloadCodecs/results/sizes.md`; encode and
decode times were not measured:

| Format | Small | Mix |
|---|---:|---:|
| MemoryPack | 46% | 72% |
| MessagePack | 50% | 60% |
| MemoryPack + Zstd level 3, trained dictionary | 26% | 20% |
| MessagePack native resolvers + Zstd3 dictionary | 26% | 18% |
| MessagePack standard resolver + Zstd3 dictionary | 28% | 20% |

The trained dictionary is what makes compression pay off on small messages (without one, Zstd does not shrink them), and
with it no message in the sets crossed PostgreSQL's 2 KB TOAST threshold. Every reader of a compressed row needs the
dictionary it was written with. Select MessagePack's resolver with `MessagePackOutboxResolver` and the dictionary
formats with the [Zstd integration](../Princz.Outbox.Compression.Zstd/README.md). See [the size results](performance/experiments-2026-11-10-e12.md#payload-sizes).

Each row stores its own format, so one host can write different types in different formats. Register the serializers
together, in place of any other serializer registration:

```csharp
services.AddOutboxSerializers(MessagePackOutboxSerializer.CreateRabbitMqDefault(),
    s => s.For<OrderShipped>(new SystemTextJsonOutboxSerializer(jsonOptions)));
```

Every writer then stores `OrderShipped` as JSON and every other type as MessagePack, and a reader picks the serializer
by each row's stored format, so rows written before the switch still read. The call throws if a serializer is already
registered, because the outbox resolves only one. A writer you build yourself (the EF unit-of-work provider, the
interceptor) must be given this registered instance.

The stored format picks the reader only when the formats differ. A type whose JSON serializer replaces another JSON
serializer (a JSON default, or a JSON serializer it had of its own) has its older JSON rows read by the new one, and a
JSON reader does not refuse a row written with other options: a property it cannot match is left at its default, and
the message is published with that value. Before such a change, make sure the new options read the older rows, for
example with `PropertyNameCaseInsensitive = true` when the property naming changes, or let the pending rows drain first.
This matters where the dispatcher deserializes a row (`MassTransitOutboxPublisher`); the publishers that send the stored
bytes as they are do not read them.


Payloads currently use `ArrayPool<byte>` without clearing on return. Reusable managed
owners can fit fixed worker slots; variable-length async batches need explicit memory
ownership. Stack memory cannot back an outstanding async publish. No unmanaged
allocator is introduced into the production payload path. See the
[buffer experiments](../benchmarks/Outbox.Buffers/README.md).

### Source-generated JSON contracts

Generate metadata for your event classes and structs in the application that owns them. Pass the contexts at startup,
in lookup order. Outbox copies the supplied JSON options and uses the contexts before any existing resolver.

```csharp
var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
services.AddSystemTextJsonSerializer(json, OrdersJsonContext.Default, CustomEventsJsonContext.Default);

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(OrderPlaced))]
[JsonSerializable(typeof(StockAdjusted))]
internal partial class CustomEventsJsonContext : JsonSerializerContext;
```

Use the default source generation mode so the contexts include metadata for reads. The supplied options still determine
the wire settings, such as naming and casing. Types absent from the contexts go to the supplied options' resolver, or
to the standard reflection resolver if the application enables reflection and supplied no explicit resolver.

For MessagePack, supply the generated JSON serializer as the legacy reader of existing JSON rows.

```csharp
var legacyJson = SystemTextJsonOutboxSerializer.CreateSourceGenerated(json,
    OrdersJsonContext.Default, CustomEventsJsonContext.Default);
services.AddRabbitMqOutboxSerializer(legacySerializer: legacyJson);
```
