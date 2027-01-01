# Unreleased

Changes after 0.2.0.

## Upgrading from 0.2.0

Update all `Princz.Outbox.*` packages together; they require each other in exactly the same version. **The database needs a
new column before the first new process starts** ([Upgrading the database](#upgrading-the-database)). After that, old and new
instances can run side by side. No public type or member was removed. The points below can still stop a start or a delivery, or change a number that somebody
watches. Each one has its details under [Changes since 0.2.0](#changes-since-020).

### Upgrading the database

The outbox table (`outbox_messages`, or `outbox_message_records` under Split) gets a nullable column `metadata` of type
`text`. The new version reads and writes it in every statement; 0.2.0 does not know it and works with it present. So the
order is: first the schema, then the dispatchers, then the producers.

A dispatcher without the column does not start and names it. A host with only `AddOutboxWriter()` has no such check: its first
event fails with 42703 and its transaction rolls back.

- **Migrations of the library:** run the new one, `OutboxMetadataColumn` or `OutboxSplitMetadataColumn`.
- **Scripts:** run `outbox.sql` or `outbox-split.sql` again, with `psql -v ON_ERROR_STOP=1`.
- **Your own `DbContext`:** the next migration contains a generated `AddColumn` for `metadata`. Replace it with

  ```csharp
  migrationBuilder.Sql(OutboxSchema.MetadataColumnSql(OutboxStorageLayout.SingleTable)); // or Split
  ```

  and leave its `Down` empty. EF Core's `AddColumn` waits for its lock without a limit, and every insert and claim waits
  behind it: one open transaction held them up for 11.6 s in a test. It also misses a partition that is detached and not
  yet dropped. If your outbox tables are in another schema, pass its name as the second argument.
- **A database made with `EnsureCreated`:** run `db.Database.ExecuteSqlRaw(OutboxSchema.MetadataColumnSql(layout))` once.

The statement waits at most 5 s for its locks, all partitions together. After that it fails with 55P03, changes nothing, and
you run it again. It also fails without a change (55000) while the detach of a partition is not finished; the cleanup of a
running dispatcher finishes it, or you do with `ALTER TABLE ... DETACH PARTITION ... FINALIZE`. It reaches detached
partitions too. Use a `DbContext` without `EnableRetryOnFailure()` for it, which would repeat the wait several times.

**Two migrations, not one.** If your context derives from `OutboxDbContext` or calls `AddOutboxConventions()`, the same
generated migration also holds `CreateIndex` for your own foreign keys, which the library no longer removes, and sometimes
`DropIndex`. Create a second, empty migration and move these calls there by hand. In one migration the outbox stays
locked while the indexes are built. For large tables write `HasIndex(...).IsCreatedConcurrently()` in the model. For a
one-to-one relation look for double rows first
([Indexes on your own foreign keys](../guide.md#indexes-on-your-own-foreign-keys)).

**Before you use outside message ids or headers** (`OutboxPublishOptions.MessageId` or `Headers`, or
`SystemTextJsonOutboxSerializer.CreateMassTransit()` in a MassTransit consumer), every process that dispatches must run the new
version: 0.2.0 sends such a row with its event id, without the headers and without an error. An application that produces and
dispatches in one process therefore needs two deployments: the new version everywhere, then the code that uses them. The same holds for
`OutboxPublishOptions.Queue`: 0.2.0 sends such a row to the subscribers of its type. Every dispatcher also needs the name in `OutboxQueues.Add`.

**The way back.** The column stays; 0.2.0 ignores it. Without outside ids and headers, deploy the old version. With them:

1. Stop the producers that set them, and wait until their open transactions have ended.
2. Wait until no row with metadata is left to send. Rows that wait for a retry count, dead letters do not:

   ```sql
   SELECT count(*) FROM outbox.outbox_messages
   WHERE metadata IS NOT NULL AND processed_on_utc IS NULL AND failed_permanently_on_utc IS NULL;
   ```

   Under Split use `outbox.outbox_message_records r JOIN outbox.outbox_message_state s USING (id)`.
3. Deploy the old dispatchers. They send a row with metadata without its outside id, its queue and its headers, and without an error, so do not replay a
   dead letter that has metadata, and do not send such an event again, while they run.

### Code and configuration

**Code: work that was lost without an error now fails.** Look at these places before you deploy:

- **A handler that catches an SQL error and returns.** Its delivery now fails with `InvalidOperationException`, or with
  `DbUpdateException` when an EF Core session still has rows or events to save. The inner exception is
  `PostgresException` 25P02. It fails on every delivery, and an effect outside the database, such as a mail, repeats each
  time. A MassTransit endpoint without retries moves the message to its `_error` queue, and a Kafka partition stands
  still. In a group (`ProcessBatchAsync`, `InboxBatchConsumer<T>`) one such handler fails the whole group. Use
  `ON CONFLICT DO NOTHING`, a condition in the statement, or a savepoint
  ([An SQL error in an inbox handler](../guide.md#an-sql-error-in-an-inbox-handler)).
- **A unit of work that ignores an SQL error.** `CommitAsync` throws the same exception, now also without an event.
- **An EF Core callback that ignores an SQL error after the save**, for example in `SavedChanges`. The inbox session and the unit
  of work now throw.
- **An EF Core interceptor that answers a save** (`SuppressWithResult`) **or adds rows after it.** The inbox session and
  the unit of work throw when the save left something unsaved.
- **`AddPendingMessage(dbContext, ...)` on a context without the outbox interceptor** throws. Attach it with
  `options.UseOutbox(serviceProvider)`. The first call on a context runs its `OnConfiguring`, so set a tenant or a
  connection before it.
- **`AddPendingMessage(message)` without a context** gives the compiler warning `OUTBOX001`, which is an error where
  warnings are errors.
- **Events added to a shared context before the inbox claim** are dropped when the session ends without a commit. Add them
  in the handler.

- **`ReplayAsync` of a dead letter whose message is older than `ReplayWindow`** (30 days by default) throws
  `OutboxReplayTooOldException`. Set a longer window only when every consumer keeps its inbox rows for longer than that.

**Start.** A host that runs the worker no longer starts while an outbox table is missing, unless it cannot reach the database. Create the schema before the
host starts, not in a hosted service. Where another application creates it, let the container restart. With partitioned
tables, a `DetachTimeout` above 4,294,967 s, which made every cleanup fail, now fails the start, and so does one of zero
or less.

**Wolverine.** Stay below WolverineFx 7.0. A project that references `WolverineFx.RabbitMQ` or `WolverineFx.Kafka` 7.x
fails to restore with NU1107. Do not follow NuGet's hint to add `WolverineFx` 7.x directly: the publisher is not tested with it.

- A mapper of your own that only sets `Persistent = true` is no longer needed. It does no harm.
- Do not look up an outbox endpoint before the host starts, and set mappers in `UseWolverine()`. Otherwise the start
  fails.
- Remove outgoing rules that delay an outbox message. Such a send now fails, and the row ends as a dead letter.
- Remove sending failure rules for outbox endpoints. The host logs a warning that names them.
- All messages on these endpoints are now persistent. On a classic queue each send waits for the disk.

**Your own store, serializer or publisher.**

- A store may write `OutboxRetry.NextRetryCount` instead of `RetryCount + 1`. Both are correct. `RetryCount` can be -1: the row
  is then put off without a charge, so do not refuse a negative value.
- A serializer must store only encodings that `OutboxContentEncoding` names. Rows with another number are no longer sent.
- A batch publisher does not get a batch that contains such a row; its messages come one by one.

**NATS.** A publisher whose wire format type name, constant header or `ContentType` has a letter that the connection's
`NatsOpts.HeaderEncoding` (ASCII by default) cannot hold no longer starts. Use an ASCII name (`TypeName`).

**Connections.** The check in front of a `COMMIT` is a prepared statement. An Npgsql inbox with a lock-wait limit, and an
Npgsql unit of work that commits without an event, therefore no longer work with `Multiplexing=true` in the connection string, or behind
PgBouncer in transaction mode with `max_prepared_statements` at 0. The dispatcher, the Npgsql writers and an inbox without
that limit already needed prepared statements.

**MassTransit: a publish now always ends with the dispatcher's timeout.** When the broker stopped while MassTransit declared the
topology of a type at its first publish, the publish could wait for ever. It now counts as unavailable and the event is sent again.

**RabbitMQ: an event that no queue takes now fails.** A message that reaches its exchange but no queue is `Failed`: charged,
retried, and a dead letter after the last retry, about 12.5 minutes with the default `RetryIntervals`. Before, the direct
RabbitMQ publishers paused, put such rows off or charged them depending on the rest of the batch, and
`MassTransitOutboxPublisher` counted them as published and lost them. If you publish event types that nobody reads yet, call
`MessageTypeHelper.AllowNoSubscribers<T>()` for each of them at startup in every process that dispatches, before you deploy.

- `MassTransitOutboxPublisher` on RabbitMQ sets `Mandatory` on every publish. It needs publisher confirms, which MassTransit
  turns on by default. Other MassTransit transports do not change.
- A RabbitMQ publisher whose destination is a queue (an empty `Exchange`, or `SendToQueue` in a wire format) refuses to start
  while a type it sends there has `AllowNoSubscribers()`.
- The Wolverine bus publisher reports a missing exchange (reply code 404) as a missing destination instead of `Unavailable`
  or `Failed`.

**Npgsql 11.** The packages still need Npgsql 10.0.3 or later and now also run with Npgsql 11.0.0, where
`UseOutboxDispatchSettings` of 0.2.0 threw `MissingMethodException`. Npgsql 11 has no multiplexing and refuses the keywords
`Multiplexing`, also with the value false, and `Write Coalescing Buffer Threshold Bytes` in a connection string: remove
them. It also brings `Microsoft.Extensions.Logging.Abstractions` and
`Microsoft.Extensions.DependencyInjection.Abstractions` 11.0.0. Keep the EF Core provider
`Npgsql.EntityFrameworkCore.PostgreSQL` at 10: version 11.0.0 needs .NET 11 and EF Core 11.
But the providers 10.0.3 and 10.0.4 use the removed setting themselves when they create or delete a database. With
Npgsql 11, `MigrateAsync` and `EnsureCreatedAsync` on a missing database and `EnsureDeletedAsync` therefore throw
`MissingMethodException`. Create the database first, or stay on Npgsql 10; migrations on an existing database work.
WolverineFx.Postgresql 6.59.1, Wolverine's own message storage, does not run with Npgsql 11 either.
With Npgsql 11 a `TransactionScope` that the application completes after an SQL error it ignored throws
`TransactionAbortedException` when it ends; with Npgsql 10 it ended without an error. PostgreSQL stores nothing in either
case. The pool metrics of the dispatcher carry the name `outbox-dispatcher` with Npgsql 11 and no longer the connection
string; set `NpgsqlDataSourceBuilder.Name` to tell several apart.

**Timing and storage.**

- A message whose transaction commits more than 10 s after its id was made can go out up to about 5 s later than before.
- After a database error the worker tries again after at most 5 s, not 30 s.
- Inbox markers stay for 32 days if you did not set `InboxRetentionDuration`: about 7% more rows. A
  `FailedRetentionDuration` above 32 days needs a longer inbox retention, or the start fails, as above 30 days before.

**Monitoring and logs.**

- `outbox.messages_retried`, `outbox.messages_failed_permanently` and `outbox.messages_deferred` carry the tag
  `outbox.type_id`. Sum over it in dashboards and alerts. A series appears only with its first failure, so alert on the
  gauge `outbox.dead_letters` for the first dead letter.
- `outbox.unknown_type` also counts rows with an unknown payload encoding or a newer metadata version.
- `outbox.unmatched_returns` is new: messages that RabbitMQ returned and that fit no message in flight. Expected 0.
- `outbox.commit_duration`, `outbox.wake_connected` and `outbox.messages_found_by_poll` are new.
- Npgsql's traces and command metrics count one more command for each inbox delivery on the Npgsql repository.
- While the database is away, each worker lane logs an error about every 5 s instead of every 30 s.
- A new error at the start names an outbox that this host writes but does not dispatch. New warnings name Wolverine
  failure rules, unknown payload encodings, and partitions that the cleanup skips.

**Advice that has changed.** The README and the guide of 0.2.0 were wrong about MemoryPack contracts, the retry of a stock
change, Kafka offsets, dropping late events and the retention of inbox markers. They also left out foreign key indexes,
Kafka groups, NATS PubAcks, failed saves in an outer transaction and the Wolverine listener. The entry "Corrected
documentation" below says what to check.

**Deliveries that were lost before.** Several defects of 0.2.0 lost events that the outbox shows as published. The upgrade
does not bring them back. You can look for them while the rows still exist: published rows for 7 days, and only with the completion
`MarkProcessed`.

Use the two queries to find candidates. They prove nothing in either direction.

1. In the producer's database, list the published events of one type. With Split, take `r.type_id` from
   `outbox.outbox_message_records r JOIN outbox.outbox_message_state s USING (id)`:

   ```sql
   SELECT id FROM outbox.outbox_messages WHERE type_id = 1 AND processed_on_utc IS NOT NULL ORDER BY id;
   ```

2. In the consumer's database, list the markers of the consumer that handles this type:

   ```sql
   SELECT message_id FROM outbox.inbox_messages WHERE consumer_id = 12345 ORDER BY message_id;
   ```

   `InboxConsumerId.Of(typeof(OrderPlacedConsumer))` gives the number, unless the class overrides `ConsumerId`.
3. Investigate each event without a marker before you send anything.
   - Did this consumer exist, with this consumer id and this binding, when the event was sent?
   - Does the message still wait in a delayed, pending or error queue?
   - Was the marker deleted by retention, or lost when the database was restored?
   - Is the work there without the marker? Compare the business records and the outgoing events by a business key such as the
     order number.
4. Look at the operations that have a marker too, if an EF Core interceptor could have answered the final save. Such a delivery
   stored its marker and lost its work, and the queries do not show it. The same event sent again would be skipped.
5. When a delivery is confirmed as missing, [send the event again](../guide.md#sending-published-events-again) with its
   original message id, after you have checked that this is safe for every recipient. A consumer with an inbox skips an event only
   while its marker exists; a consumer without one handles it twice.
6. When the marker exists but the work is missing, repair that one operation with a statement that can run twice without harm, and
   keep a record of it. Do not empty the inbox: every old message could then run again.

Example: the event "payment captured" has a marker, but the invoice still shows as open. Ask the payment provider for the
payment by its reference. If the money was captured, set the invoice to paid from that reference. Do not capture again.

Three losses leave nothing to compare: rows that were deleted at once or by retention, a unit of work that lost its rows
without an event, and an event that was rolled back together with its producer. So an empty result does not prove that every
delivery arrived. The 32 days for inbox markers make a later replay safer, but they do not prove that one is safe.

## Changes since 0.2.0

- Added: `OutboxOptions.DestinationTimeout` pauses a destination (a queue, a topic, a stream) that hangs while the broker still
  answers. Its messages wait without spending a retry, the other destinations go on, and the waiting messages are sent as soon as
  the destination answers again. `OutboxOptions.DestinationForType` gives types that share a queue one name. **So far RabbitMQ
  over AMQP 0.9.1 supports it**, with `AddRabbitMqOutboxPublisher` or the new `RabbitMqIsolatingOutboxPublisher`, which opens a
  second connection for the destinations that hang. The default, null, is off everywhere, and with any other publisher of the
  library a positive value makes the start of the host fail. A publisher of your own can implement `IOutboxIsolatingPublisher`,
  and a store of your own `IOutboxEarlyClaimStore`; the Npgsql and EF Core stores already do. With it on, a dispatcher needs one
  more database connection: pass `isolatesDestinations: true` to `UseOutboxDispatchSettings`. With it off, the SQL texts are as
  before. There is no schema change. New: the status `OutboxPublishStatus.NoAnswer` and `OutboxDispatchResult.PutOff`. Design:
  [isolation of a destination that hangs](../design/2026-12-29-step-6-isolation.md). Tests: `OutboxIsolationTests`,
  `OutboxDestinationPauseTests`, `RabbitMqIsolatingPublisherTests`, and `RabbitMqIsolationClusterTests` on three RabbitMQ nodes.
- Added, for the same setting: the gauges `outbox.destinations_paused` (alert above 300 seconds) and `outbox.messages_paused`, the
  counters `outbox.messages_put_off` and `outbox.early_claims`, log lines at the start and the end of a pause and every 5 minutes
  in between, and `OutboxDispatchState.PausedDestinations`. The health check `outbox-broker` is `Degraded`, with the names, when a
  pause lasts longer than `OutboxHealthCheckOptions.DegradedPause` (5 minutes). Without the setting none of them reports anything.
  [What an operator sees and does](../monitoring.md#a-destination-that-hangs).
- Added: `NpgsqlOutage.IsDatabaseAway(exception)` tells a consumer's retry policy that PostgreSQL is away: a lost connection, or a
  server that stops or starts. The guide's consumers use it in place of their own `DatabaseAway` method, which did the same.
- Fixed: a connection that was lost while a large commit or a dispatcher's save was being sent could make a later, healthy one fail
  with `ArgumentOutOfRangeException`. The writers and the dispatcher keep their commands in a pool, and Npgsql 10.0.3 used the sizes
  that it had measured for the lost one. Nothing was stored by the failed commit, so its caller saw the error. Every use now measures
  the lists again, without an allocation. Tests: `NpgsqlPooledListParameterTests`.
- Added: one setting for the schema of all library tables, so that several services can share a database. Without EF Core it is
  `AddOutboxSchema("orders")`; with EF Core it is `UseOutboxSchema("orders")` in the options of an `OutboxDbContext`, or the
  second argument of `AddOutboxEntities`. The store, the writers, the inbox, the cleanup, the partition maintenance and both
  wake-ups follow it. `OutboxSchema.CreateSql(layout, schema)` returns the packed script for another schema. The default stays
  `outbox`, and with it every SQL text, the scripts, the NOTIFY channel, the publication, the lock number and the migration
  history table are as before. The setting moves no tables
  ([Several services in one database](../guide.md#several-services-in-one-database)). Tests: `OutboxSchemaTests`,
  `OutboxSchemaNameTests`.
- Changed: a host with an Npgsql store, and a host with only an inbox, log the tables that they use with their schema once at the
  start.
- Changed: `AddOutboxListenNotify` and `AddOutboxWalWatcher` have `null` as the default of their name argument. It means the name
  that belongs to the schema, which for `outbox` is the one of before.
- Changed: several public methods and constructors have one more optional argument for the schema. Source code compiles as before,
  but an assembly that was compiled against 0.2.0 must be compiled again.
- Added documentation: [Switching a running service from MassTransit's outbox and inbox](../switch-from-masstransit.md), with the
  import of MassTransit's duplicate marks, the way back and a checklist for each phase. Tests: `SwitchFromMassTransitGuideTests`.
- Added: `RabbitMqMassTransitTopology.DeclareAsync(connection, types)` in `Princz.Outbox.Transport.RabbitMq`, an optional
  step that declares the exchanges and bindings MassTransit 8.5's own RabbitMQ publisher declares for the given types, and
  never deletes any. With it a MassTransit consumer of an interface or a base class receives what the direct publisher
  sends with a `Publish()` wire format. Run it in `connect` or as a command in the deployment
  ([MassTransit and Wolverine consumers](../guide.md#masstransit-and-wolverine-consumers)).
- Changed: a RabbitMQ message that reaches its exchange but no queue is `Failed` in every publisher (W7): in both direct
  publishers, on their own exchange and on one that a wire format names, and in `MassTransitOutboxPublisher`, which now
  sets `Mandatory` on RabbitMQ and reports MassTransit's `MessageReturnedException` as `Failed`. Before, the direct
  publishers reported it as `Unavailable` (with `DestinationMissing` under `RoutingKeyForType` or wire formats), so one such
  event alone was never charged and paused the dispatcher, a full batch of them was put off again and again, and only one
  beside a sent event was charged. `MassTransitOutboxPublisher` completed the row. Now all three end in the same way.
- Added: `MessageTypeHelper.AllowNoSubscribers<T>()` and `AllowNoSubscribers(Type)`. Such a type counts as published when no
  queue takes it: AMQP 0.9.1 sends it without the `mandatory` flag, AMQP 1.0 counts a released message on an open link as
  published, and MassTransit publishes it without `Mandatory`. Only for a named exchange: a missing exchange stays a failure,
  and a publisher that sends such a type to a queue refuses to start. On AMQP 1.0 a link whose exchange was deleted releases
  one message before it fails, so for a released message of such a type the publisher asks the broker once more, and the
  event waits when the exchange is gone. Kafka and NATS do not change
  ([Events that nobody reads yet](../guide.md#events-that-nobody-reads-yet)).
- Changed: `MassTransitOutboxPublisher` reports `Unavailable` while 128 earlier sends that passed their deadline are still
  with the bus. Before, their number had no limit during an outage.
- Changed: the Wolverine bus publisher reports a send that failed with reply code 404 (a missing exchange) as `Unavailable`
  with `DestinationMissing`, also when Wolverine reports the endpoint as disconnected after it. When RabbitMQ closes the
  whole connection over it, the sends fail without the code for a few seconds and stay `Unavailable`.
- Added: a message id from outside. `InsertAsync(message, options)`, `ExecuteAndInsertAsync(message, options)`,
  `Stage(message, options)` and `PublishInNewTransactionAsync(message, options)` take an `OutboxPublishOptions` with `EventId` and `MessageId`. Consumers see `MessageId` as the
  message id on every transport, and the outbox keeps its event id for order, retries, age and replay
  ([A message id from outside](../guide.md#a-message-id-from-outside)). It is stored in the new column `metadata`. Without it
  every wire format is byte for byte as before. Tests: `OutsideMessageIdTests`, `OutboxMetadataTests`,
  `OutboxMetadataSchemaTests`.
- Added: headers and a correlation id for each message, `OutboxPublishOptions.Headers` and `CorrelationId`. Every transport sends
  the headers or reports the message as `Failed` ([Message headers](../guide.md#message-headers)). They are stored in `metadata` with
  version 2. A publisher of your own reads them with `OutboxStoredMessage.ReadHeaders()`. Tests: `OutboxHeadersTests`,
  `MessageHeadersPathTests`.
- Added: a message for one queue, `OutboxPublishOptions.Queue`, in place of the subscribers of its type
  ([Send to one queue](../guide.md#send-to-one-queue)). `OutboxQueues.Add` names the allowed queues at the start. It is stored in `metadata`
  with version 3; rows without a queue keep their bytes. The RabbitMQ publishers over AMQP 0.9.1 send it. Any other publisher, and a process
  that does not know the name, leaves the row waiting. A publisher of your own declares `IOutboxPublisher.SendsToQueues` and reads
  `OutboxStoredMessage.ReadQueue()`; one with isolation can name the destination with `IOutboxIsolatingPublisher.GetDestination(string)`. All
  three have a default, so nothing breaks. With `DestinationTimeout`, a queue that hangs pauses only its own rows. Handlers of
  `Princz.Messaging` (not published yet) have `context.Send(message, queue)`, and its hosts `SendsTo(queues)`. Tests: `OutboxQueueTests`,
  `OutboxIsolationTests`, `MessageHeadersPathTests` and `MessagingHostTests`. **Deploy the dispatchers first.**
- Added: MassTransit 8.5's own content, off by default. `SystemTextJsonOutboxSerializer.CreateMassTransit()` stores its JSON style and
  correlation id, and `NativeContent(hostAddress, sourceName)` of the wire format sends the conversation id and the addresses. A
  message published in an `InboxFilter` or `InboxConsumer` then continues the conversation and takes over the
  headers ([MassTransit and Wolverine consumers](../guide.md#masstransit-and-wolverine-consumers)). A consumer that was built before
  and not rebuilt reads both producers ([recordings](../../interop/masstransit/README.md)). A type without the two settings is sent
  as before. Tests: `MassTransitContentTests`, `InboxConversationTests`.
- Added: the counter `outbox.copied_headers_dropped`.
- Added: scheduled messages. `outbox.For(...).ScheduleAsync(message, dueAt)` stores a message that goes out later,
  `CancelScheduledAsync(id)` takes it back and says whether that was in time, and `AddOutboxScheduleService()` sends what is due
  ([A message that goes out later](../guide.md#a-message-that-goes-out-later)). The table `scheduled_messages` comes with the migrations
  `OutboxScheduledMessages` and `OutboxSplitScheduledMessages` and with the scripts; an application with its own `DbContext` runs
  `OutboxSchema.ScheduledMessagesSql(schema)`. Only these calls need it. Handlers of `Princz.Messaging` (not published yet) have the same calls on
  their context. Tests: `ScheduledMessagesTests`, `ScheduledMessagesSchemaTests`, and `GroupProcessorTests` and `TransactionHandlerTests` for handlers.
- `Princz.Messaging` (not published yet): a handler that gives up on a message sends a `Faulted<T>` when its service calls `PublishFaults()`
  ([guide](../guide.md#a-message-that-its-handler-gives-up-on)). The library now ends a message itself at its last attempt, so the reason in
  `x-death` is `rejected` and no longer `delivery_limit`, and the queues have an `x-delivery-limit` that is one above `DeliveryLimit`. **A queue that
  an earlier build created must be deleted or renamed**, or the host does not start. Added: the counter `inbox.faults_not_stored`. Tests:
  `GroupProcessorTests`, `RabbitMqReceiverTests` and `MessagingHostTests`, each in its file `Faults`.
- `Princz.Messaging` (not published yet): `Use<TFilter>()` runs an `IHandlerFilter` around every handler of the host
  ([guide](../guide.md#code-around-every-handler)). A filter can leave a message out with `Skip(reason)`, which the new counter
  `inbox.messages_skipped` shows. Tests: `GroupProcessorTests` and `TransactionHandlerTests`, each in its file `Filters`, and `MessagingRegistrationTests`.
- Added: `OutboxSchema.MetadataColumnSql(layout, schema)`, the statement that adds the column within 5 s or changes nothing.
  The start of a dispatcher checks for the column.
- Added: `OutboxStoredMessage.Metadata` and `OutboxStoredMessage.WireId`. A publisher of your own sends `WireId` as the message
  id. A store of your own that reads the column sets `Metadata`.
- Added: a row with metadata of a higher version waits without spending a retry, as one of an unknown type does; a row with
  invalid metadata is a dead letter at once.
- Changed: the RabbitMQ publisher (AMQP 0.9.1) finds a returned message by its publish number and its id when it has an
  outside id, and by its row id otherwise. A return that fits no message in flight is counted in `outbox.unmatched_returns`
  and, with `AddRabbitMqOutboxPublisher`, logged. Before, it was ignored. Tests: `RabbitMqReturnMatchingTests`.
- Changed: `OutboxDbContext` and `AddOutboxConventions()` no longer remove EF Core's automatic foreign key indexes from the
  application's own tables. The outbox tables did not change. Tests: `BringYourOwnDbContextTests`.
- New package `Princz.Outbox.Inbox.Wolverine`: the inbox around Wolverine handlers, over EF Core and without a fixed transport.
  `opts.UseHandlerInbox<TContext>()` puts the claim into Wolverine's own transaction. The marker, the handler's changes and its
  staged events commit together or not at all, and a second copy is acknowledged without running the handler. The call also makes
  `AutoApplyTransactions()` and sets the order itself; in a wrong order every message failed. A message without a usable id goes to
  the dead letter queue, also where Wolverine makes up a new id at each delivery. The host does not start with a
  handler that cannot be protected, for example one that returns a message: Wolverine sends that itself after the commit, and a
  stop in between loses it. It needs WolverineFx 6.59.1 up to, not including, 7.0 and Wolverine's message store in PostgreSQL. No
  database change. See [Wolverine handlers](../guide.md#wolverine-handlers).
- Added: `outbox.For(db).Stage(message)` stages an event on an EF Core context as a tracked row, and the context's normal
  save stores it with the business changes
  ([Staging an event on an EF Core context](../guide.md#staging-an-event-on-an-ef-core-context)). `IOutbox` is the injected service; `AddOutboxWriter` and `AddNpgsqlOutboxServices` register it. The message can be any
  registered type, and its runtime type counts. `OutboxWriterOptions.AddType<T>` now accepts any type, not only
  `IOutboxEvent`; `AddPendingMessage` and the units of work are unchanged. The dispatcher is woken once a staged event is
  committed, also in a `TransactionScope`, an enlisted transaction, or a transaction that a second context joined. A save
  with staged events under `AutoTransactionBehavior.Never` without a transaction throws, also when another interceptor
  stages the event while the save runs. `session.GetDbContext<TContext>()`
  returns the context of an EF Core inbox session for a handler.
- Added: `outbox.For(connection, transaction).InsertAsync(message)` inserts an event of any registered type in an Npgsql
  transaction of your own, and `outbox.CommitAsync(connection, transaction)` commits it and wakes the dispatcher
  ([Inserting an event in an Npgsql transaction](../guide.md#inserting-an-event-in-an-npgsql-transaction)).
  `InsertManyAsync` inserts several messages of different types with one statement. `outbox.For(session)` does the same in
  the transaction of an Npgsql inbox session, which wakes the dispatcher after its commit. `outbox.NotifyCommitted()` wakes it
  after a commit that the library does not see. `outbox.CommitAsync` fails on a transaction that PostgreSQL has aborted, looks
  at the token only before the `COMMIT`, and refuses to run inside a `TransactionScope`. Without `AddOutboxStorageLayout` the
  handles write `SingleTable`, also in an application with only EF Core.
- Added: `outbox.For(batch).ExecuteAndInsertAsync(message)` runs the commands of your `NpgsqlBatch` and inserts the event
  after them in one round trip, and `ExecuteAndInsertManyAsync` does so for several messages. `outbox.For(session, batch)`
  does the same in an Npgsql inbox handler and sets the connection and the transaction of the session on the batch for the
  call. Nothing is committed. Every call runs the commands again, so a second call on one batch runs them twice.
- Added: `OutboxOptions.ReplayWindow`, how old a message may be, by the creation time in its id, for `ReplayAsync` to send it
  again. The default is `FailedRetentionDuration` (30 days). An older dead letter now fails with the new
  `OutboxReplayTooOldException` and stays stored; before, a dead letter of an old message that waited long before it failed could
  be sent when the consumers had already deleted their markers, and its effect ran twice. `ReplayAsync` still returns 0 for an id
  that is not a dead letter. `InboxRetentionDuration` must now be at least `ReplayWindow` instead of `FailedRetentionDuration`,
  which is the same until you set the window, and the cleanup service logs a warning at its start when the difference is less
  than 2 days. The SQL statements that send rows again, in the guide and in monitoring.md, have the same limit. A store that you
  build yourself has a window of 30 days: set `NpgsqlOutboxStore.ReplayWindow` for another one. Tests: `OutboxLayoutTests`,
  `OutboxOptionsValidatorTests`, `ResendPublishedEventsTests`.
- Added: `IOutboxStore.CountDeadLettersAsync(filter)` and `ReplayManyAsync(filter)` count and send again the dead letters of a type,
  of a failure time range or with a text in their error, without SQL. The count also says how many letters are older than
  `ReplayWindow`, how many attempts each one gets, and whether retries are still due. A run takes at most 1,000 rows, the oldest
  failure first, skips locked rows and sends them through the retry lane with one attempt spent. `FailedBefore` of the filter is
  required and stays the same for the whole job, so a message that fails again is not sent without end
  ([Sending many dead letters again](../guide.md#sending-many-dead-letters-again)). `ReplayAsync` is unchanged. Both are default interface
  members, so a custom store compiles as before; it throws `NotSupportedException` until it implements them. No database change.
  Tests: `OutboxLayoutTests`, `OutboxDispatchDataSourceTests`.
- Added: `IStandaloneOutbox.PublishInNewTransactionAsync(message)` stores one message without business data in a transaction
  of its own and wakes the dispatcher
  ([One message without business data](../guide.md#one-message-without-business-data)). Register it with
  `AddStandaloneOutbox(dataSource)` or `AddStandaloneOutbox<TContext>()`. With an event id a repeated call returns
  `AlreadyStored` after a comparison with the stored message, and fails when that is another message. A lost answer throws
  `OutboxCommitUnknownException` with the event id. It refuses to run inside a `TransactionScope`.
- Added: `IOutboxSerializer.TryDecompress`, which that comparison uses. It has a default that knows only uncompressed content,
  so a serializer of your own still compiles; override it when that serializer compresses.
- Added: `AddInboxServicesOnSharedContext<TContext>()` runs the EF Core inbox on the context of the scope, for any
  `IOutboxDbContext`, so that what injected repositories write and stage commits with the marker
  ([The inbox on the context of the scope](../guide.md#the-inbox-on-the-context-of-the-scope)). The new call
  refuses a transient context, and a context that already tracks entities or holds events before the claim.
  `AddInboxServices()` shares `OutboxDbContext` without these checks and is unchanged. `AddInboxServices<TContext>()` keeps a
  context of its own.
- Documentation: the guide has tested samples for a transaction under a retrying strategy, for
  [a scheduled job that can run twice](../guide.md#a-scheduled-job-that-can-run-twice), for
  [layered applications](../guide.md#layered-applications) and for
  [tests of code that publishes](../guide.md#testing-code-that-publishes). The EF Core handler sample now uses
  `session.GetDbContext` and `Stage`.
- Changed: a commit with an unknown outcome throws the new `OutboxCommitUnknownException` (package
  Princz.Outbox.Abstractions), with the original error as its `InnerException`. It is not transient. This holds for
  `outbox.CommitAsync` and for the commits of the Npgsql units of work (`AddNpgsqlOutboxServices`, every writer mode, with
  and without `CommitWithInsert`): a lost answer, a silent server, a connection ended by the server, and a cancellation that
  the server reports after the transaction has ended. Before, these arrived as a transient `NpgsqlException` or as a plain
  cancellation. **A retry loop that catches only `NpgsqlException` with `IsTransient` no longer sees a lost answer to the
  `COMMIT`**: name `OutboxCommitUnknownException` there, and repeat only when a unique business key or the event ids stop a
  second effect. A certain failure keeps its error: an error that PostgreSQL reports, also `40001` or a deferred `23505` at
  the `COMMIT`, and a cancellation while the transaction is still open. The EF Core unit of work and the inbox sessions keep
  their present errors.
- Changed: both retry loops of [Retrying with the Npgsql writer](../guide.md#retrying-with-the-npgsql-writer), the business
  key and the transaction status, now catch `OutboxCommitUnknownException` beside a transient `NpgsqlException` and repeat
  after it, or ask how the transaction ended. A loop copied from an earlier version of the guide lets a lost answer to the
  `COMMIT` through to its caller: add the exception to its filter. Both loops now also keep that exception until a later
  attempt or check has settled the outcome, and throw it again when a cancellation or another error comes first. Before,
  a token canceled while a loop waited or checked turned the unknown outcome into a plain cancellation, which says that
  nothing was stored.
- Changed: the Npgsql units of work send their separate `COMMIT` without the caller's token, and with a time limit of its
  own: the command timeout of the connection, or 30 s when that is 0. The token still cancels what comes before, also the
  preparation of the commit statements on a new physical connection, which has the same time limit and stores nothing
  when it fails. With `Command Timeout=0` a commit to a silent server waited without end. The commit also checks, in the same round trip, that
  PostgreSQL has not aborted the transaction. With `CommitWithInsert` the token still goes with the batch.
- Fixed: a metrics listener that throws no longer turns a stored event into an error. The EF Core interceptor kept such an
  event and could store it again with the next save.
- Added: `InboxConsumerId.Name(typeof(MyConsumer), "...")` gives an inbox consumer a fixed name at startup, so the class can be
  renamed or moved without running its processed messages again. With the present full type name the id and the stored markers
  stay as they are, and nothing changes for a consumer without a name. An `InboxConsumer<T>` without one logs the name to use once.
  Two consumers with the same id stop the start when both have a name ([Inbox](../guide.md#inbox-transactions)). Test:
  `InboxConsumerIdTests`.
- Added: `InboxFilter<T>`, `InboxConsumer<T>` and `InboxBatchConsumer<T>` accept ordinary messages: `T` must be a class,
  no longer an `IOutboxEvent`. Existing subclasses and registrations compile unchanged, and assemblies built against 0.2.0
  keep working. A message with `IOutboxEvent` keeps its `OutboxMessageId` as the key, so existing markers stay valid. Any
  other message is keyed on MassTransit's original message id (`MT-OriginalMessageId`, else the message id), so a
  scheduled redelivery, a delayed redelivery and a message moved back from the error queue run the effect once. A message
  without an id fails with the new `InboxMessageIdMissingException`, an `ArgumentException`; an endpoint with
  `UseScheduledRedelivery`, or `UseDelayedRedelivery` with `ReplaceMessageId`, must ignore it, or the redelivery's new id
  lets the effect run ([Ordinary messages](../guide.md#ordinary-messages)). `InboxProcessor.ProcessAsync` and
  `ProcessBatchAsync` have one more overload each that takes the sent time: the age then comes from it, never from the id.
  For raw JSON, MassTransit itself reads the sent time from the message id, so the age is known only for NewId ids. The new counter
  `inbox.message_age_unknown` counts new inbox messages without a known age, also ids without a time on the present calls.
  Tests: `InboxOrdinaryMessageTests`, `InboxMetricsTests`.
- Fixed: `UseOutboxDispatchSettings` threw `MissingMethodException` with Npgsql 11, which removed the `Multiplexing`
  setting. It now turns multiplexing off by name, only where Npgsql knows the setting. A CI job runs the tests with
  Npgsql 11 against the library built with Npgsql 10.0.3, without the tests that need WolverineFx.Postgresql 6.
- Fixed: with `AddOutboxListenNotify`, a save inside a `TransactionScope` could abort the business transaction. The loop that
  sends `NOTIFY` started with the first save, and its connection could join the caller's transaction; the commit then failed
  with `TransactionAbortedException` and stored nothing. The loops of `NOTIFY`, `LISTEN` and the WAL watcher now start
  without the caller's context. Under a `TransactionScope` or an enlisted transaction the wake signal now comes once, after
  the commit, and not at the save, where the worker found nothing yet and the event waited for the poll. The EF interceptor
  reads the System.Transactions transaction when a save that can store an event begins. After `scope.Complete()` it finds
  none, so an empty save there does not throw, and a save with an event there fails on EF's own connection inside EF's save,
  which keeps its events pending. A blocking wait on `SaveChangesAsync` in a `TransactionScope` without async flow no
  longer signals before the scope ends, and no longer records `outbox.commit_duration`. Two contexts that save at the same
  moment in one transaction give one signal, not two. Known limit: if an interceptor registered after the outbox one waits
  asynchronously in `SavingChangesAsync` in a scope without async flow, the rows do not join the scope, and the signal can
  come late or not at all; polling finds them. Use `TransactionScopeAsyncFlowOption.Enabled`.
  A nested `SaveChanges` on the same context that ends without writing (it fails and is caught, or another interceptor
  answers it) no longer takes the transaction and the commit clock of the save around it. That save now signals for its own
  transaction, at any depth: at once when it has none, at the end of its `TransactionScope` when it has one, and not at all
  after a rollback. `outbox.commit_duration` is recorded only when EF itself commits that save, and the value covers that
  save. This holds also for a nested save that throws before EF's own work begins, in a later interceptor's
  `SavingChanges`, which EF reports to no callback: the save that writes the rows reads its transaction again. Known
  limits: in a `TransactionScope` without async flow, a blocking wait on `SaveChangesAsync` around such a nested save can
  still signal before the scope ends and record `outbox.commit_duration`; and when a save outside any transaction writes
  the rows after such a nested save in a `Suppress` or completed scope, its `outbox.commit_duration` value starts with the
  nested save. A save that succeeded no longer fails with `ObjectDisposedException` when the System.Transactions
  transaction it was enlisted in, or whose scope it read, was disposed before the save ended. The interceptor then
  signals at once, outside any ambient transaction: the rows may be committed, and a needless wake costs one empty poll. Tests:
  `EFCoreRetryTests.Interceptor_NestedSaveThatEndsWithoutWriting_TheSaveAroundItSignalsForItsOwnTransaction`,
  `EFCoreRetryTests.Interceptor_EnlistedTransactionDisposedBeforeTheSaveEnds_SignalsAndTheSaveSucceeds`,
  `OutboxWriterPerformanceContractTests.CommitDuration_AfterANestedSaveThatEndsWithoutWriting_IsTheOuterSaves`.

- Fixed (AMQP 1.0): a message in flight on a link that another message's error made the publisher close was reported as released,
  as if no queue were bound for it, and charged an attempt; with its last attempt it became a dead letter. It is `Interrupted` now
  and sent alone. Test: `RabbitMqAmqp10OutboxPublisherTests.AMessageReleasedByTheCloseOfALinkAnotherMessageDropped_IsInterrupted`.
- Fixed (AMQP 1.0): a message whose link another message closed just before its send could be charged an attempt, and with its
  last attempt become a dead letter, or be reported as an outage, which ends the round. The client throws for such a send. It is
  `Interrupted` now, so the message is sent alone and not charged for the other one's error. Test:
  `RabbitMqAmqp10OutboxPublisherTests.ASend_ThatFindsItsLinkClosedByAnotherMessage_IsInterrupted`.
- Fixed: AMQP 1.0 with `RoutingKeyForType` or wire formats: a queue that does not answer, such as a quorum queue without a
  majority, no longer stops the other destinations. After 128 unanswered sends its link reports `Unavailable` instead of an
  outage, so the dispatcher goes on with the other types. With one target it stays an outage. Messages in flight when the
  publisher replaces its connection are an outage now, not a missing destination, so they are not charged an attempt.
  That also holds for a sender link whose open finished while the replacement ran: before, it was used without being
  marked, and a message that the closing connection released was a missing destination and was charged. Such a link is
  now left to the closing connection, which ends it, and opened again on the new connection, or the publish is an `Outage`
  while the old connection is still closing. An accepted message stays published. A replacement that cannot connect leaves
  the old connection retired, also when the client later recovers it by itself: nothing is opened on it, and the next open
  after one second replaces it again, so the publisher no longer stays in outage until a restart. A replaced connection that
  the client recovers is closed again. A publish that replaces the connection waits for the close of the old one until its
  deadline at most, and not at all while the client is recovering it. When that close outlives the deadline, the next
  replacement connects without waiting for it. Tests: `RabbitMqAmqp10SendGateTests`,
  `RabbitMqAmqp10OutboxPublisherTests.ABrokerThatStopsAnswering_ThenIsCut_IsPublishedToAgainSoonAfterTheCut`.
  A fresh batch with only rows of the hanging queue still counts as an outage and waits until `ChargeUnavailableAfter` ends
  it; because the result is plain `Unavailable`, the retry lane spends no attempts when no destination answers,
  as long as this process also reads fresh rows.

- Fixed (partitioned tables): when the scan of an expired partition took longer than the command timeout (30 s by default),
  the whole cleanup ended, every time: no partition was dropped and no row or inbox marker purged. The scan now has
  `DetachTimeout` as its limit (at least 2 minutes; a larger value set by the application is now kept). A scan that takes
  longer is a warning and skips only the drop of its own partition. A scan that the server ends first, for example by a
  `statement_timeout` of the role, is a warning too, with PostgreSQL's message; before, it was logged at Debug. After a
  timeout of the first scan the partition stays
  attached and the row purge deletes its expired rows; after a timeout of the second scan, just before the drop, it is
  already detached and keeps its rows until a later cleanup finishes that scan. A detached partition that lacks a column
  added to the table later (SQLSTATE 42804) is skipped the same way, with a warning, instead of stopping the cleanup,
  while it holds rows that retention keeps; its pending rows are not sent until the column is added to it. The warning
  names the table that lacks the column, on Split also when that is the records table, and quotes PostgreSQL's message,
  which names the column, also when `outbox` is on the connection's `search_path` (before, it then named both tables).
  Without such rows it is dropped. On PostgreSQL 18 such a partition with an unfinished detach also stops the detach of all others
  until then. When the server answers a cancel late and Npgsql closes the connection, the cleanup opens it again. No
  database change. The partition and schema tests now also run on PostgreSQL 18 in CI.

- Added (partitioned tables): `AddOutboxPartitioning(OutboxPartitioning? partitioning, bool runCleanupService)`, so
  `DetachTimeout` and `MaxPartitions` can be set through registration for the stores of both the Npgsql and the EF Core
  registration. Before, only a store built by hand could set them. Existing calls keep their meaning. `DetachTimeout` must
  be positive and at most 4,294,967 s (about 49.7 days), the longest command timeout Npgsql takes; a larger value made every
  cleanup fail with `ArgumentOutOfRangeException`. It is now refused when the store is built, when it is registered, and by
  the options validator for the value that registration derives. **Behaviour change:** such a configuration no longer
  starts. Tests: `OutboxPartitioningTests`.

- Fixed: NATS: a wire format type name, a constant header or `ContentType` with a letter that the connection's
  `NatsOpts.HeaderEncoding` cannot hold is refused when the publisher is created. The client sent `?` in its place, the row
  counted as published, and the consumer could not find the type. A serializer's content type is checked for each message,
  and such a message is `Failed`. A strict `HeaderEncoding` (`EncoderFallback.ExceptionFallback`) is handled the same way,
  instead of failing with `EncoderFallbackException`. **Behaviour change:** such a publisher no longer starts. Use an ASCII name (`TypeName`), or
  set `HeaderEncoding` to UTF-8 on every connection that sends or reads these messages.

- Fixed: on AMQP 0.9.1 one RabbitMQ quorum queue without a majority, reached through one exchange and routing key, no
  longer stops every other destination. Past 32
  unanswered messages for one queue on one channel RabbitMQ stops reading the whole connection; with the worker 1,008 of 1,500
  healthy messages went out, and with `ChargeUnavailableAfter` the rest were charged. `RabbitMqOutboxPublisher` now counts the
  unanswered messages for each exchange and routing key on each channel. Once one has passed its time limit, it refuses further
  ones there as plain `Unavailable` at 31 unanswered, or when the channel holds 16 such messages. A late answer brings the
  destination back. Measured on three RabbitMQ 4.4 nodes with used channels: 1,500 of 1,500 healthy messages, none charged,
  and all messages of the queue went out after its majority returned. With two of three nodes stopped, rows that had failed
  once kept their retry count for the whole outage. The cost of plain `Unavailable`: a fresh batch made only of rows of the
  queue that hangs is an outage too and waits until `ChargeUnavailableAfter` ends it. Not covered: more than 32 messages sent
  at once before any timed out, and a new channel, which the first message to such a queue holds for about 65 s. With
  `ChargeUnavailableAfter` shorter than those 65 s, every healthy row of a run on new channels spent 3 of its 5 attempts
  (retry_count 3 for all 1,500); set it well above 65 s or leave it unset. Also not covered: several routing keys or
  exchanges bound to one such queue are counted apart, so together they can pass 32 unanswered messages: 16 past their time
  limit on one key, a window of 16 on a second, then one more on a third. On three RabbitMQ 4.4 nodes, three keys with 16
  messages each stopped the connection about 3 s later; the healthy queue got 298 messages and then none until the majority
  was back (with one key, 41,313 in 30 s). Give the types of such a queue one routing key with `RoutingKeyForType` so they
  count as one destination; a wire format that names its own exchange per type cannot.

- Fixed: on AMQP 0.9.1 a message RabbitMQ never answered no longer makes the confirm tracking of its channel grow with the
  healthy traffic beside it for as long as the message stayed unanswered, and it never shrank. Such a message is now set
  aside once its deadline has passed, so the tracking grows at most by the sends made within one publish deadline
  (`PublishBatchTimeout`, 30 s by default) and then stops growing, however long the destination stays silent; it still never
  shrinks. One unanswered message beside 4,096 healthy sends within that deadline still grows it from 64 to 8,192 slots. A
  late answer still brings the destination back without settling another message. Tests: `RabbitMqConfirmRingTests`.

- Fixed: on AMQP 0.9.1 an unroutable retry whose first try was still unanswered past its deadline could be reported
  `Published`, and the event was lost: the return matched the first try by its row id. A return now marks only a try that
  is still waited for. Test: `RabbitMqConfirmRingTests.AReturn_OfARetry_BesideItsUnansweredFirstTry_ReachesTheRetry`.

- Fixed: on AMQP 0.9.1 a batch that met a stalled destination while the connection was down went on sending; it now stops
  at that outage like at any other. Test: `RabbitMqStalledDestinationTests.ABatch_StopsAtTheStalledDestination_WhenTheConnectionIsDown`.

- Fixed: an inbox delivery no longer reports success when its transaction was aborted. A handler that caught a failed SQL
  statement and returned lost its rows and the inbox marker: PostgreSQL answers `COMMIT` of an aborted transaction with a
  rollback, and neither Npgsql nor EF Core reports that. `InboxProcessor` returned normally, so the consumer acknowledged a
  message of which nothing was stored; in a group that held for every message of it. The Npgsql session now sends a check
  statement in front of the `COMMIT`, in the same round trip, plus one round trip on each new physical connection to prepare
  it. The EF Core session sets a savepoint before every commit, which an aborted transaction refuses. Npgsql sends it together
  with the `COMMIT`, so it costs no round trip. It also finds an error that an EF Core callback ignored after the save had
  written its rows.
  **Behaviour change:** a handler that ignores an SQL error on purpose, for example a duplicate key, now fails its delivery
  with `InvalidOperationException` (inner exception `PostgresException` 25P02) every time it does so, also when only the inbox
  marker was lost before. An EF session that still has rows or events to save fails with `DbUpdateException`, as before. A
  MassTransit endpoint without retries moves such a message to its `_error` queue. Use `ON CONFLICT DO NOTHING` or a savepoint.
  A failed `SaveChangesAsync` inside an EF handler is not affected, because EF Core sets a savepoint before it, unless the save
  was canceled while its statement ran or the context has `AutoSavepointsEnabled = false`.
  **Cost:** Npgsql's traces and command metrics count one more command per delivery on the Npgsql repository, and none on the
  EF Core one. When the check of the EF Core session fails, Npgsql closes that connection. A warm delivery on the Npgsql repository allocates 1,528 B instead of 1,304 B (Linux, .NET 10, Npgsql
  10.0.3). An inbox with a lock-wait limit now needs prepared statements, as one without the limit always did: it no longer
  works with `Multiplexing=true` in the connection string, or behind PgBouncer in transaction mode with
  `max_prepared_statements` at 0.
  Not covered: a claim in the application's own transaction (`TryClaimInboxAsync`, `ProcessInboxInTransactionAsync`),
  because the application commits it, and an EF Core transaction interceptor that causes and ignores an SQL error while EF Core is
  already committing. Tests: `InboxFailedAttemptTests`,
  `NpgsqlOutboxWriterInboxTests.HandlerThrowsOrCommitFails_StoresNothing_AndWakesNothing`. See docs/guide.md, "An SQL
  error in an inbox handler".

- Fixed: the events of a failed EF Core inbox attempt are no longer stored by the next save on the same context. A session
  that ended without a commit cleared the change tracker but kept the events added with
  `AddPendingMessage(dbContext, message)`. With `EnableRetryOnFailure` the retry then stored the events of both attempts, and
  with a context shared by several deliveries (`AddInboxServices()`) the next message stored the event of an abandoned one.
  The session now drops them with the rolled-back rows.
  **Behaviour change:** events that were added to a shared context before the claim are dropped too, as its tracked rows
  already were, also when a retry then succeeds. Add them in the handler. A failed save that is repeated on the same context
  still stores its events once, as before.
  Not covered: a handler that catches its own failed `SaveChangesAsync`, clears the change tracker and returns, and code
  without an inbox session that clears the tracker or rolls back and then saves again on the same context.
  Tests: `InboxFailedAttemptEventTests`, `InboxFailedAttemptTests`,
  `OutboxInterceptorLifecycleTests.DroppedAttempt_LeavesNoFailureHandlerOnTheContext`.

- Fixed: an event whose save was repeated after a rollback now wakes the dispatcher. With `acceptAllChangesOnSuccess: false`,
  the recipe of docs/guide.md, "Retrying with EF Core", the second attempt stored the event but its commit sent no signal,
  because `OutboxSaveChangesInterceptor` waited for the commit of the first transaction. The event was published at the next
  poll, up to `PollInterval` (5 s by default) later. Now a save that inserts the event rows of a rolled-back save again
  signals like a first save: at once, or at the commit of its own transaction. That also holds when only some of its events are
  saved again. A rolled-back save that is given up signals nothing, and the interceptor keeps no saved row in memory. When another
  interceptor answers a save with a number above 0 (`SuppressWithResult`), the save that later writes the event still signals; the
  answered one may signal too, which costs one empty poll.
  Not covered: when the answer to a commit is lost although PostgreSQL stored the event, the event still waits for the poll.
  Tests: `EFCoreRetryTests.Interceptor_AttemptsLostBeforeTheirCommit_WakesOnceWhenTheEventIsStored`,
  `EFCoreRetryTests.Interceptor_SaveRepeatedAfterARollback_WakesOnceWhenTheEventIsStored`,
  `EFCoreRetryTests.Interceptor_RolledBackSaveGivenUp_WakesNobody`,
  `EFCoreRetryTests.Interceptor_RepeatWithoutOneOfTheEvents_WakesForTheOthers`,
  `EFCoreRetryTests.Interceptor_RepeatThatAnotherInterceptorAnswered_TheSaveThatWritesTheEventWakes`,
  `EFCoreRetryTests.Interceptor_SavedRowThatIsNoLongerTracked_IsNotKeptByTheNextSave` and
  `EFCoreRetryTests.Interceptor_RolledBackSave_DoesNotWakeForTheNextLease`.

- Corrected documentation. Four pieces of advice in README.md and docs/guide.md could lose or change data. Check whether you
  followed them:
  - MemoryPack: an older version cannot read a row whose contract has an added member, and an existing contract must never be
    switched to `GenerateType.VersionTolerant`. With MemoryPack 1.21.4, 123 and 456 were then read as 29884416 and 0, without an
    error.
  - Npgsql retry with the transaction status (the stock example): do not call it again after an unknown outcome. When the event
    row is already deleted (`DeleteMessage`, `DeleteInline`, retention), the stock is taken twice.
  - Kafka consumers: set `EnableAutoOffsetStore = false` and store the offset after the inbox task completes. With the client's
    default, a crash can lose a message whose transaction never committed.
  - Dropping late events by a version is right only for events that carry the full state, not for changes such as "3 taken".

  Missing until now, and each of these can lose or change data:
  - A context that derives from `OutboxDbContext`, or calls `AddOutboxConventions()`, got no automatic index on any foreign
    key up to 0.2.0, also not on the application's own tables. For a one-to-one relation the database then accepted a second
    row for the same parent. The indexes are back: the next migration of such an application creates them, and a one-to-one
    relation needs a look for double rows first
    ([Indexes on your own foreign keys](../guide.md#indexes-on-your-own-foreign-keys)).
  - Kafka groups (`ProcessBatchAsync`): set `EnableAutoOffsetStore = false`, store the offsets after the commit, and `Seek`
    back after a failed group. With the client's defaults 16 of 32 messages were lost.
  - A NATS PubAck does not mean that a consumer will get the message. A stream with interest retention drops it when no
    consumer exists for its subject, and a stream with limits deletes unread messages. `max_age` does so also with
    `discard: new`.
  - Never commit an outer transaction after a failed or canceled EF Core save: without a savepoint a part of the save stays
    in it, for example the event without its change after a conflict.
  - A Wolverine listener needs a rule for a database that is away, or every message that arrives meanwhile goes to the dead
    letter queue, and `AutoPurgeOnStartup()` can delete waiting messages in a host that sends events. The README's rule
    looks two levels down for a failed EF Core save, which wraps the error in `DbUpdateException`.

  Also corrected: the README's quick start declares a queue, because without one the broker returned every message, the
  cleanup service may run in several hosts, `InboxRetentionDuration` needs a margin above `FailedRetentionDuration`, a
  service that only consumes needs a cleanup of its own, a resend count of zero does not prove that every row was queued,
  and the retry lane adds one batch to the publishes in flight. In docs/monitoring.md, the query for long transactions also
  shows an idle transaction that has only a transaction id; an idle transaction that has only read appears in that query
  and holds back VACUUM as long as it keeps a snapshot: in REPEATABLE READ and SERIALIZABLE always, and in READ COMMITTED
  through Npgsql and EF Core too, until the next statement. Also there: the statement that brings set-aside rows back sends them through
  the retry lane, and completions and retries are never HOT updates.

- Fixed: a unit of work (`IOutboxUnitOfWork`) without an event no longer reports success for an aborted transaction. After
  an ignored SQL error, `CommitAsync` of the Npgsql units (every writer mode) and of the EF Core unit stored nothing and
  reported success. It now throws `InvalidOperationException` (inner exception `PostgresException` 25P02), as it always
  failed with an event. **Cost:** none for a commit with an event. Without one, the Npgsql units send the check in the
  round trip of the `COMMIT`, plus one round trip on each new physical connection to prepare it; the EF Core unit
  pays none. Tests: `UnitOfWorkAbortedTransactionTests`.

- Fixed: an EF Core inbox session and an EF Core unit of work no longer commit when their own save left rows or events
  unsaved. An interceptor that answers the save itself (`SuppressWithResult`) made EF Core write nothing: the marker was
  stored without the work, or nothing was stored, and the delivery was acknowledged. The commit now throws
  `InvalidOperationException` ("The save before the commit left changes or events unsaved, so nothing is committed."). It
  also throws when an interceptor adds rows after the save; they were lost without a sign before. **Cost:** one
  look at the states of the tracked entities per delivery and commit, without a second search for changed properties. Not covered: an interceptor that answers the save and also clears the change tracker or accepts the changes. Tests:
  `InboxFailedAttemptTests`, `UnitOfWorkAbortedTransactionTests`.

- Fixed: five causes in `WolverineOutboxPublisher` that let an event count as published although no queue kept it, all in 0.2.0.
  A missing binding is another one, and stays as the guide describes it:
  - Wolverine 6.59.1 sends inline messages as non-persistent, so a restart of RabbitMQ deleted them from a classic queue
    (200 of 200 in a test). The publisher now makes every message on its endpoints persistent, also those that the
    application sends there itself. In a test with a restarted broker, a classic queue kept 20 of 20 messages for each of
    six ways to configure the endpoint, and none without this change.
  - A sending failure rule (`opts.SendingFailure` or `ConfigureSending`) hid a failed send. The publisher now reads the
    number of failed attempts and reports `Failed`, or `Unavailable` when the connection is down. The host logs a warning at the
    start for each endpoint with rules, and names them.
  - Wolverine ignores a `NotSupportedException` of an envelope mapper on an endpoint with telemetry. It now reaches the
    outbox as `InvalidOperationException`, and the send counts as failed.
  - A host that stopped during a send returned without sending, as if it had. The publisher now reports `Published` only for a
    message that reached Wolverine's RabbitMQ sender. Other rows stay pending, spend no retry and go out with the next host.
  - An outgoing rule that delays a message (`ScheduleDelayed`, `ScheduleAt`) made Wolverine keep it in a local queue and return.
    The publisher now refuses such a send before anything is handed over, and reports `Failed`.

  **Behaviour change:** the start fails when an outbox endpoint was looked up before the host started, or its mapper was
  replaced afterwards. When a rule of Wolverine sends the message again and succeeds, the outbox still counts the send as
  failed and sends the event once more; if that happens on every attempt, the row ends as a dead letter although the event
  arrived. Tests: `WolverineSendLossTests`. See docs/guide.md, "Publishing through a Wolverine bus".

- Changed: `Princz.Outbox.Transport.Wolverine` accepts WolverineFx from 6.59.1 up to, not including, 7.0. Before, any
  later version was accepted. The newest 6.x version of that day (6.68.4) restores. A project that also references
  `WolverineFx.RabbitMQ` or `WolverineFx.Kafka` 7.x now fails to restore with NU1107.

- Changed: `OutboxOptions.InboxRetentionDuration` defaults to 32 days, not 30. `ReplayAsync` can send a dead letter again
  for 30 days, and the inbox marker is older than the dead letter, so with equal values a replay on the last day could run a
  handler twice. The two days are a margin, not a guarantee. The defaults for published rows (7 days) and dead letters
  (30 days) stay. It costs about 7% more inbox rows. Test:
  `OutboxOptionsValidatorTests.DefaultInboxRetention_IsTwoDaysLongerThanTheReplayWindow`.

- Changed: the worker's pause after an error is 2, 4 and then 5 seconds. Before, it grew to 30 seconds, so dispatch could
  rest for half a minute after the database was back. The default `StallAfter` of the worker health check stays at 155 s. Test:
  `OutboxWorkerRegressionTests.Backoff_ErrorsAndOutagesCapAt5Seconds`.

- Added: a host that runs the worker refuses to start while an outbox table of its layout is missing. The error names the
  missing tables and the script, and names the other layout when the database has that one's tables. Before, a SingleTable
  host started and logged errors, and the Split error named a missing index. When the database cannot be reached, the
  host starts with a warning; the check then runs when the database answers, and logs a critical error instead of stopping the
  host. Tests: `OutboxPartitioningTests.SchemaCheck_NamesEachMissingTable_AndItsScript`,
  `SchemaCheck_OnTheOtherLayoutsDatabase_NamesTheLayoutToConfigure` and
  `SchemaCheck_OnAnUnreachableDatabase_RunsAgainWhenItAnswers`.

- Added: `outbox.sql` and `outbox-split.sql` are in the package `Princz.Outbox.Persistence.Npgsql`, in the folder `sql`.

- Changed: a row with a payload encoding that this version does not know is never handed to a publisher. Before, some
  publishers sent it without a content encoding, so a consumer could not read it. It is now released or deferred like a
  row of an unknown type, spends no retry, and is counted in `outbox.unknown_type`. The numbers of `OutboxContentEncoding`
  belong to the library: a custom serializer that stores another number is refused, also where its rows were published before. Test:
  `OutboxDispatcherDetailTests.UnknownEncoding_IsNeverHandedToAPublisher_AndSpendsNoRetry`.

- Obsolete: the two `OutboxSaveChangesInterceptor.AddPendingMessage` overloads without a context (warning `OUTBOX001`). An
  event passed to them is lost without an error when no context of the flow has the interceptor, or when an `async` method
  adds it and its caller saves. Use `AddPendingMessage(dbContext, message)`.

- Added: `OutboxRetry.NextRetryCount`, the value that a custom store writes to `retry_count`. It is `RetryCount` + 1 and
  never negative; `RetryCount` itself is -1 for the deferral of a row that was never charged. A store that writes
  `RetryCount` + 1 stays correct.

- Documented: an EF Core inbox handler that changes data and publishes an event, in docs/guide.md, "Change data and
  publish an event in an EF Core handler", and in the Shipping sample.

- Changed: the fresh claim starts at a lower id bound, so it stays cheap when its index holds many dead entries. A vacuum
  cleans the indexes only when the dead rows sit on at least 2% of the table's pages; with a large retained history it
  skips them, and every claim walked the dead entries of all completed messages again. Each backlog query
  (`GetBacklogAsync`, every 5 s in the background worker) that started at most 15 s after the previous one now sets the
  bound at or below the oldest pending fresh message it saw and at least 10 s before it started. The bound is used for
  15 s; a store without the background worker, a `PollInterval` above 15 s or a failing backlog query read everything as
  before. When a query finds a pending message below the previous bound, claims read everything for 10 minutes.
  `ReplayAsync` clears the bound. The bound cannot pass the oldest pending fresh message, so one that stays pending keeps
  the claim as expensive as before. The worker wakes once more after a refresh that found a pending message older than
  10 s, and a poll tick that comes up to half a second early now refreshes, so at the default `PollInterval` the backlog
  query runs every 5 s, not every 5 or 10 s. In a probe on PostgreSQL 17.11 (autovacuum off, 5,000,000 completed messages
  since the last index cleanup, 100 rows per claim), a claim read 19,163 index pages under SingleTable and 19,161 under
  Split without the bound, and 121 and 119 with a bound 30,000 ids back; the plan stayed on the fresh index. On
  partitioned tables the claim skips the partitions below the bound at run time. A query sets a bound only while the
  statistics say that at most half the rows are pending (the highest `null_frac` of `processed_on_utc` in any outbox table
  or partition of at least 1,000 rows, or none yet): statistics taken while nearly every row was pending (a backlog after
  an outage, a seeded table, or the current partition) made the planner run the bounded claim on the primary key, and a
  drain of 300,000 rows took 4 to 9 times as long. Until the next ANALYZE says otherwise the claim sends its old text, so it
  behaves as before. A partitioned parent's statistics do not count, and a partition the role may not read counts as all
  pending. With `DeleteMessage` nearly every live row is pending, so the bound stays off; the table stays small and the
  vacuum cleans its index. `DeleteInline` does the same for messages up to 2,000 stored bytes and keeps larger ones as
  `MarkProcessed` does. The backlog query reads `pg_stats` for this, about 7 ms with 200 partitions.
  **Behaviour change:** a message whose transaction commits more than 10 s after its id was made (a long transaction, a
  producer with a slow clock, or a replay in another process) is claimed after the next backlog query, up to about 5 s
  later than before at the default settings (up to one `PollInterval` when it is between 5 and 15 s), and not at once.
  `GetBacklogAsync` behaves as before.
  Tests: `OutboxFreshClaimBoundTests`, `OutboxLayoutSqlTests.ChainedClaim_SendsTheBoundedText_OnlyWhileThereIsABound_AndKeepsEachBatch`,
  `OutboxLayoutSqlTests.FreshReadFrom_IsFreshRead_WithTheLowerIdBoundInASubSelect`, `OutboxOldestPendingAgeTests.Refresh_WakesTheWorker_OnlyAfterFindingAMessageOlderThan10Seconds`,
  `OutboxOldestPendingAgeTests.Refresh_RunsOnAPollTickThatComesSlightlyEarly`,
  `SplitOutboxLayoutContractTests.Claims_LockRowsOverTheirLaneIndexScan_InsideTheCte`,
  `OutboxPartitioningTests.FreshClaimBound_FollowsEachLargePartitionsOwnStatistics` and
  `OutboxPartitioningTests.Plans_FreshIsAnOrderedAppend_DueIsAMergeAppend_SplitProbesOneRecordsPartition_AndCustomPlansLockOnlyTouchedPartitions`.

- Added: the gauge `outbox.wake_connected`, tagged `kind` = `listen_notify` or `wal`. It is 1 while the connection that
  hears commits is up and 0 while the worker only polls. The notifiers log one Information line for each reconnect.
- Added: the counter `outbox.messages_found_by_poll`, tagged `outbox.id_age`. It counts the messages of the first batch
  after a poll woke an idle worker. An old one is no proof of a lost signal; [monitoring](../monitoring.md) says how to
  read it.
- Added: a host with an Npgsql store logs one Information entry after its start, `Outbox settings: ...`, with the library
  version, worker, wake, poll interval, publisher, completion mode, layout, partitioning, cleanup and retention times. It builds no service and cannot stop the host.
- Added: the histogram `outbox.commit_duration` (seconds), one value per successful producer commit that saved at least
  one message. It shows the commit's part of a limit such as a p99 of 100 ms from request to commit: a p99 above the
  limit breaks it, a p99 below it does not prove the whole time is under it. A unit of work (every Npgsql writer mode,
  the business command overload and the EF Core unit of work) measures from the start of `CommitAsync` to the end of
  COMMIT; the EF Core interceptor from the start of its SavingChanges work to SavedChanges, and only for a save that EF
  committed itself. A save inside a transaction of the application (EF's, a `TransactionScope` or an enlisted one),
  events inserted with `NpgsqlOutboxWriter` (the application sends the COMMIT), a failed commit and a canceled one
  record nothing. Not included: the wait in the application's queue, business
  statements sent before `CommitAsync`, and the notifier. The wait for a pooled connection is not in a unit's value, but
  is in the interceptor's when EF opens the connection for the save. Its bucket limits run from 1 ms to 10 s with eight
  at or below 100 ms. The clock is read only while the histogram has a listener. The writers' allocation tests keep
  their numbers without a listener, and a new test finds no extra allocation per commit with one.
  Tests: `OutboxWriterPerformanceContractTests` (`CommitDuration_*`). See docs/monitoring.md, "The producer's commit
  time".
  **Behaviour change (metrics):** `outbox.messages_retried`, `outbox.messages_failed_permanently` and
  `outbox.messages_deferred` carry the tag `outbox.type_id`, as `outbox.unknown_type` does, so an alert names the
  failing event. This changes the identity of their series: one series per type id replaces the single one, so
  dashboards and alerts must sum over the tag (for example `sum(rate(...))` or `sum by (outbox_type_id)`). Summed, the
  raw totals are as before, but the series no longer exist at zero: a type id's series appears with its first failure,
  so `rate()` and `increase()` miss that first step, and panels or `absent()` alerts that expect a zero find no series.
  Alert on the gauge `outbox.dead_letters` for the first dead letter. A custom store whose save reports another number
  of failures than it was given still counts its retries without the tag.
  Tests: `OutboxDispatcherDetailTests.FailureCounters_AreTaggedWithEachRowsTypeId_AndSumToTheUntaggedCounts`.

- Added: `NpgsqlOutboxWriter.InsertAsync(session, events, ct)` for a handler on the Npgsql inbox repository. It inserts in
  the session's transaction, and the session wakes the dispatcher once, after its commit has succeeded; before, the events
  waited for the dispatcher's poll (5 s by default), because the handler returns before the commit and cannot call
  `NotifyCommitted()` at the right moment. A rollback or a failed commit wakes nothing, and an exception of the notifier
  is swallowed. The EF Core session and sessions of other repositories are refused with `ArgumentException`.
  `InsertAsync(batch, events, ct)` sends the commands of the caller's `NpgsqlBatch` and the insert in one round trip, and
  `InsertAsync(session, batch, events, ct)` does the same in an inbox session. The writer never commits; the caller reads
  each command's `RecordsAffected`. Measured with Npgsql's command activities, one business statement with events takes
  two round trips with the COMMIT instead of three on a transaction of the application, and three instead of four (claim,
  statement, insert, COMMIT) in an inbox handler. The existing overload keeps its round trips and allocations. All
  commands of a batch are prepared before the first one runs, so a command cannot use a table or a `search_path` that an
  earlier one creates or sets. The writer leaves the batch with its own commands, unprepared, and without the session's
  connection and transaction, so the batch or a command can be used again. Tests: `NpgsqlOutboxWriterInboxTests`,
  `NpgsqlOutboxWriterBatchTests`. See docs/guide.md, "Events in your own transaction".

- **Behaviour change (EF Core):** `OutboxSaveChangesInterceptor.AddPendingMessage(dbContext, ...)` throws
  `InvalidOperationException` when the context has no `OutboxSaveChangesInterceptor`. Before, the save committed the business
  row and the event was lost without an error. Attach the interceptor where the context is configured, with
  `options.UseOutbox(serviceProvider)` or `AddInterceptors`; one that only another interceptor calls does not count. The
  overloads without a context cannot check this and are obsolete now. The first call on a context now runs its
  `OnConfiguring`, so set a tenant or a connection before it. Unit tests that call the method need a context with a database provider and the interceptor. The
  check runs once per context; experiment e18 measured no extra allocation per save on a pooled context.
  Tests: `OutboxInterceptorPresenceTests`.
- Added: a host that runs the worker logs an error at startup when an `AddOutboxServices<T>()` context or the
  `AddNpgsqlOutboxServices` writer saves to a database or layout other than the one the host dispatches. Before, the events
  written there were never sent and nothing said so. When the addresses differ, the check asks both servers whether they are
  the same database; if one does not answer within 5 s, it logs a warning. The check never stops the host. Events already
  stranded are sent once a host dispatches that outbox. A context without an `IDbContextFactory<T>` is not checked. The check
  builds the `IOutboxUnitOfWorkProvider` at startup, not at its first use.
  Tests: `OutboxDispatchTargetCheckTests`. See docs/guide.md, "Durable processing".
- Documented: statements that set aside rows which cannot be sent (an unknown type id, a missing binding), and that bring
  them back. `OutboxLayoutContractTests` runs them in both layouts. See
  docs/monitoring.md, "Rows that cannot be sent".
- Corrected in docs/guide.md: for about 3,000 messages per second with one message per transaction, a RabbitMQ.Client
  consumer should start with 16 concurrent callbacks and a prefetch count of 32, not 8 and 16, because eight workers fell
  behind that rate on the test workstation (16 were measured only while draining a burst, the prefetch count not at all).
  A broker outage that the publisher reports as `Unavailable` can spend retries of messages that already wait for a retry;
  the entry about dispatch during a broker outage says when.
  With a heartbeat of 10 s on its connection the publisher notices a silent RabbitMQ broker sooner. docs/monitoring.md says
  that `outbox.publisher_outages` also rises for a missing binding, topic or stream while the broker is up.
- Documented, with tests: a RabbitMQ.Client consumer that processes deliveries in groups of up to 16 with
  `InboxProcessor.ProcessBatchAsync` and settles failures by rules: after a database outage it nacks the whole group, after
  another failure it processes the group's deliveries one at a time and rejects only the failing one, so the delivery limit
  counts only that message. `ConsumerOutageTests` covers a message that always times out, a PostgreSQL restart, the same id
  twice in one group, a connection closed between a commit and its acknowledgement, and a failure during shutdown. See the guide, "RabbitMQ.Client in groups". The section "Processing deliveries in groups" now states the steady-rate figures for one and for four dispatcher
  batches, that the measured groups sent one business insert per message, and a group size of up to 16.
- Documented: how many business transactions to run at the same time. The smallest number that the event rate needs is not
  enough: at 3,000 events/s and 5 events per transaction, 4 and 8 concurrent savers kept the p99 from request to commit
  under 100 ms in 1 of 5 runs each, and 16 savers in 4 of 5. In a later series with other settings 16 savers did it in
  only 2 of 20 runs. See the guide, "How many saves at once".
- Documented: the README's quick start and option table name `AddPooledDbContextFactory`, which saves about 42 KB of garbage
  per save for a context that takes only its options and keeps no state between uses.
- Added (Npgsql writer): `NpgsqlOutboxWriter`, for events in a transaction the application owns, for example one opened by
  Dapper repositories or by an inbox handler that claims with `NpgsqlInbox.TryClaimAsync`. `InsertAsync(connection,
  transaction, messages, ct)` serializes the events, of any types, and inserts them in that transaction with one statement, as the
  Array writer does; it never commits, rolls back or disposes anything of the caller. `NotifyCommitted()` wakes the
  dispatcher after the caller's commit. `AddNpgsqlOutboxServices` registers it as a singleton with the same options,
  layout, clock and notifier as the unit-of-work provider. `outbox.messages_enqueued` counts its messages at the insert,
  before the commit. `CommitWithInsert` does not apply. The transaction must be on the database the dispatcher reads; the
  writer cannot check this. Tests: `NpgsqlOutboxWriterTests`. See docs/guide.md, "Events in your own transaction".
- Added (Npgsql writer): `NpgsqlArrayOutboxUnitOfWork.CommitAsync(NpgsqlBatchCommand business, int expectedRows,
  CancellationToken ct)`. It sends one business statement and the outbox insert in one batch, checks the statement's row
  count, and only then sends `COMMIT`: two round trips instead of the default three. A different count throws
  `DBConcurrencyException` and commits nothing. The statement's text must be constant and its rows cannot be read; a
  `SELECT` counts as -1 rows. `CommitWithInsert` does not apply to it. Only the Array writer, the default, has it: cast
  the unit. In experiment e26 the median commit was faster in every round, by about 0.2 ms over loopback and 1.5 ms with
  1 ms added per round trip, and allocated about 2 KB more. Tests: `NpgsqlBusinessCommandCommitTests`. See
  docs/guide.md, "One business statement: send it with the insert".
- Documented (guide): "Sending published events again" gives a tested statement per layout that puts published rows back
  into the dispatch queue after an incident, with a dry run. It selects by the time in the id (the creation time), so it
  reads one range of the primary key and only the partitions in it; changes at most 1,000 rows per run, skipping rows
  that cleanup holds; and takes only rows published before the operator started, so repeated runs end. The rows go out
  through the retry lane, so new events are not held up behind them. The guide said before to clear `processed_on_utc`,
  which put the rows into the fresh lane ahead of every new event. It works only while the rows are kept
  (`MarkProcessed`, within `ProcessedRetentionDuration`). Tests: `ResendPublishedEventsTests`, which read the statements
  from the guide.
- Added (RabbitMQ): `services.AddRabbitMqOutboxPublisher(connect, configure)` registers the AMQP 0.9.1 publisher with a
  connection it opens itself, on its first publish, through `connect`, which may also declare the topology. The host
  starts while the broker is down. Until the publisher is connected, every message is an outage (`RabbitMQ is not
  connected: ...`), which spends no retry, shows in the `outbox-broker` health check and is logged once per reason; a
  failed attempt is repeated at most once a second, and once an attempt has outlived a publish deadline, later
  publishes are outages at once until it ends. The publisher owns and disposes the connection it receives; a `connect`
  that opened a connection and then threw must dispose it itself. After the first
  connection, the client's automatic recovery handles drops, as before; with recovery off, a closed connection stays
  closed. The options are checked at registration. Once connected, a publish allocates nothing more than through
  `RabbitMqOutboxPublisher`. `CreateAsync` is unchanged, for a connection the application owns. The README quick start
  uses the new call. Tests: `RabbitMqConnectOnFirstUseTests`, `RabbitMqConnectOnFirstUseHostTests`. See docs/guide.md,
  "Direct RabbitMQ publishing".
- Changed (dispatch during a broker outage): a retry-lane batch spends no attempt on `Unavailable` while the fresh lane
  of the same process is in an outage: a fresh batch released a message as `Unavailable` (not for a missing destination)
  or `Outage` within the last
  `PublishBatchTimeout` + 30 s, no batch that started to publish after that fresh batch has published, and no fresh batch
  has been charged through `ChargeUnavailableAfter` since. A batch that started earlier does not count, because its
  success can be older than the outage. Before, each retry-lane batch was charged, so during a long outage that the
  publisher reports as `Unavailable` (a Kafka or MassTransit broker that is down, and before this version a RabbitMQ
  memory or disk alarm) healthy messages were dead-lettered once the outage outlasted their remaining delays. Limits:
  the evidence belongs to one process, so an instance whose fresh lane reads nothing, also because another instance
  holds the fresh rows, charges its retries during an outage, and with several instances and few fresh rows a publisher
  that reports an outage only through timeouts is protected only in part; a retry-lane batch that ends before the
  outage's first fresh batch is still charged, and so is one that ends after the first publish of the recovery, or after
  a batch that started after the marking fresh batch but published a message just before the broker went down; and while
  the fresh lane stalls on its own unavailable rows on a working broker, retry-lane rows that fail the same way are not
  charged either and hold back the retry lane for as long as no batch that started after the stalled one publishes, which
  `ChargeUnavailableAfter` ends for both lanes. Tests: `OutboxDispatcherContractTests.DueLane_*`,
  `FreshBatchChargedThroughChargeUnavailableAfter_EndsTheFreshOutageForTheDueLane`,
  `FreshBatchWithoutBrokerEvidence_KeepsTheFreshOutageForTheDueLane`, `BatchThatStarted*`,
  `OlderSuccessAfterANewerOne_DoesNotKeepTheDueLaneFromCharging` and
  `FreshBatchWithASuccessAndAnOutage_KeepsTheDueLaneFromCharging`.
- Changed (pause after an outage): the worker and the retry lane pause 1, 2, 4 and then 5 seconds between outage
  batches, instead of 1, 2, 4, 8, 16 and then 30, so this pause delays dispatch by at most about 5 seconds after the broker is
  back. The client's reconnect, or a publish that still waits for `PublishBatchTimeout`, can add to that.
  The pause after a worker error ends at 5 seconds as well (see "Timing and storage" above). The warning
  "Broker unavailable; outbox dispatch is paused" starts as before but explains the charging rule in new words, so an
  alert that matches its second sentence must be updated. `outbox.publisher_outages` rises up to about six times as fast
  when publishes fail at once, and also counts retry-lane batches that an outage of the fresh lane spared.
- Changed (RabbitMQ): while the broker blocks publishing on the publisher's connection (`connection.blocked`, a memory or
  disk alarm), every publish that starts after the broker's notice returns `Outage` at once with the broker's reason,
  instead of holding its batch's transaction until `PublishBatchTimeout`. The broker sends the notice only after a
  publish arrives, so the batch in progress when the alarm starts still holds its transaction until
  `PublishBatchTimeout`; its messages in flight then count as `Outage` too and spend no attempt. The connection stays
  open, and publishing resumes with the broker's unblocked notice. A connection that was already blocked before the
  publisher was created is noticed only at the broker's next notice. A channel that cannot be replaced now names the
  error in its `Outage` text. Test:
  `RabbitMqOutboxPublisherTests.BlockedConnection_IsAnOutageAtOnce_AndPublishesAgainWhenUnblocked` and
  `RabbitMqPublisherFastPathTests.BlockedConnection_SendsInFlightEndAsAnOutage_AndShutdownAndDisposalLetGo`.
- Added (logs): one warning when dispatch stops at an outage, with the publisher's reason and the first message it
  released, logged again only when the reason changes or after a publish; and one error per dead-lettered message, with
  its id, type id, attempts and error, after its batch is saved. A `Rejected` or `Failed` result keeps its own error line
  as well, so a message dead-lettered by one now logs two lines. The warning carries the publisher's `Outage` or
  `Unavailable` text, which was not logged before, so a custom publisher must keep secrets and values that change per
  message or batch out of it. Tests: `OutboxDispatcherDetailTests`.
- Fixed (dispatcher): a time limit that passed at the very moment its phase ended could cancel the next phase of the same
  batch. After `PublishBatchTimeout` that phase is the save, so a published batch was rolled back and sent again; after
  `BatchReadTimeout` it is the publishing. No event was lost, and it needs the limit to pass within nanoseconds of the end of
  the phase. Test: `OutboxPhaseDeadlineTests`.
- Fixed (dispatcher): rows this process cannot send no longer stop the rows behind them for good. A full fresh read of
  rows of an unknown type id was released unchanged and read again, so it stopped the drain for every type until another
  version took them; with `RoutingKeyForType`, `TopicForType`, `SubjectForType` or wire formats, a full read of rows whose
  destination was missing did the same. When such rows fill at least half of a full fresh read, and always on the retry
  lane while they were never charged, they are now deferred: `next_retry_at` is set to their age, at least one and at
  most fifteen minutes ahead, `error` names the cause, and `retry_count` stays as it was. Rows of an unknown type are
  usually deferred when the same process reads them a second time, so that during a rolling deploy another version can
  take them first. Fewer of them in a fresh read are released. Rows of an unknown type are never charged; a missing
  destination is charged beside a published message, after `ChargeUnavailableAfter`, and on the retry lane once it was
  charged before, so it can be dead-lettered while the destination is still missing. A due row that was only ever
  deferred and meets a plain `Unavailable` is deferred again, not charged; during an outage of the fresh lane it is
  released. The worker's outage pause no longer grows over
  drains that published, charged or deferred rows. The RabbitMQ 0.9.1 return text names the exchange and routing key, so the
  warning that names an outage's reason is logged again when another destination is the first one missing,
  and the AMQP 1.0 publisher treats its own deleted target as a missing destination also when only wire formats are set.
  The stored text for an unknown type is `Type id N has no registered type or route in this process.`, because Wolverine
  reports a type without a route this way too. The log warning for unknown types changed in the same way, so an alert that
  matches its old text ("have no registered type in this process") no longer fires. New:
  `OutboxPublishResult.DestinationMissing` and `OutboxPublishResult.MissingDestination(error)`, set by the RabbitMQ (0.9.1
  and 1.0), Confluent Kafka, Dekaf and NATS publishers only when they have more than one destination; the counter
  `outbox.messages_deferred`, whose rows are not in `outbox.messages_retried`; and `OutboxDispatchResult.Retried`, which
  now includes deferred rows. A missing destination that was reported as plain `Unavailable` before is reported with
  `DestinationMissing` now, so it is still charged beside a published message. Limits: a deferred row waits up to fifteen
  minutes after its cause is gone and is not in `outbox.oldest_pending_age` meanwhile; each fresh batch that defers
  missing destinations still counts as an outage in `outbox.publisher_outages` and is followed by a one-second pause, but
  it does not spare the retry lane, so with several destinations an outage that the transport reports as a missing
  destination spends the retries of due rows; in a rolling deploy, a row of a new type that an old process reads a second
  time is late by at least a minute, and each time an old process takes it again when due by as long again as it has waited, at
  most fifteen minutes; Dekaf does not detect a missing topic behind a metadata timeout or a produce error without a
  code; the MassTransit and Wolverine publishers report no missing destination, and with no binding or subscriber their
  publish succeeds and the row is completed. No SQL, schema or option changed. Tests:
  `OutboxDispatcherContractTests`, `OutboxDispatcherDetailTests`, `OutboxDrainAndMetricsTests`,
  `OutboxStoreContractTests` and the publisher tests of each transport. See docs/monitoring.md, "Rows that cannot be
  sent".
- Breaking (custom stores): the dispatcher saves a deferral as an `OutboxRetry` whose `RetryCount` is the row's count
  minus one, -1 for a row never charged, so that the stored `count + 1` keeps the count. `IOutboxReadBatch.SaveAsync`
  and `SaveAndReadNextAsync` must accept -1; the Npgsql store now refuses only values below -1. A store that refuses -1
  throws from the save, the batch rolls back, and the messages it published are sent again with every read of the same
  rows. A store that increments its own column instead of storing the given count + 1 must change too: it would charge
  every deferral.

# 0.2.0

Changes since 0.1.1 (`v0.1.1`, `aadb59a`).

## Upgrading from 0.1.1

Update all `Princz.Outbox.*` packages together; they require each other in exactly the same version. No public type or
member of 0.1.1 was removed or changed. The points below can still stop a start, a deployment or a business operation, or
change a number that somebody watches. Each one has its details under [Changes](#changes).

The order does not matter, and old and new instances can run side by side: 0.2.0 works on a database that is not upgraded
yet, and 0.1.1 works on an upgraded one. Only the new type ids and the changed consumer ids below need care. Tested with
PostgreSQL 17 in both layouts, also with both versions writing and dispatching at the same time.

Before you deploy, check the code:

- **Events passed as a base type.** An enqueue whose declared type is a base class or an interface throws
  `ArgumentException`. 0.1.1 accepted it, and with the JSON serializer it stored only the base type's fields unless the
  type was `[JsonPolymorphic]`. Give each concrete type its own type id, register it in every worker before a producer
  writes it, and keep the base type's id registered while rows written under it remain. Then pass the concrete type
  (`AddPendingMessage(e.GetType(), e)` with EF Core).
  - Give the new types the per-type settings of the base type: `RoutingKeyForType`, `DeliveryDelayForType`, `TopicForType`
    or `SubjectForType`, their entries in `OutboxWireFormats`, and their serializer in `AddOutboxSerializers`. A type
    missing there goes to the default destination in the default format, without an error. With Wolverine, add them to
    `EndpointForType` unless `DefaultEndpoint` is set, or the worker does not start.
  - Update consumers before producers. The direct publishers send the new type id in `type`. The JSON of a type derived
    from a `[JsonPolymorphic]` base no longer contains the discriminator (`$type`), so a consumer that reads it as the base
    type gets only the base type's fields: it must read the concrete type.
- **One serializer, one inbox repository.** The library's serializer helpers (`AddSystemTextJsonSerializer`,
  `AddMessagePackOutboxSerializer` and the others) and its inbox helpers (`AddNpgsqlInboxServices`, `AddInboxServices`)
  throw when another unkeyed `IOutboxSerializer` or `IInboxRepository` is already registered. 0.1.1 ignored the later call
  without a word: remove that call, and the stored format stays the same. Repeating the same inbox call is allowed, and a
  registration of your own after a helper still replaces it.
- **Dispatcher lifetime.** An `OutboxDispatcher` that you registered as scoped or transient is refused. Registered before
  `AddOutboxDispatcher` or `AddOutboxProcessorBackgroundService` it throws there; registered after them, nothing is
  dispatched and each drain logs the error. Register it as a singleton.
- **Options.** `PollInterval`, `CleanupInterval` and `RetryPollInterval` below 1 ms, a retention above 36,500 days and a
  `ChargeUnavailableAfter` that is not positive fail the start. A process that runs only `AddOutboxCleanupService` with an
  `IOutboxRetention` of its own, without a store of the library, was not validated before and now gets the same checks as a
  worker, among them `InboxRetentionDuration` of at least `FailedRetentionDuration` (30 days by default).
- **`ChargeUnavailableAfter`, if you set it.** Once it has expired, every following fresh batch that publishes nothing and has
  `Unavailable` results but no `Outage` spends retries, not only the first. It ends when a message is published or the
  publisher reports an `Outage`. Keep the value well above the longest broker stall you want to ride out.
- **JSON options.** Finish configuring `JsonSerializerOptions` before you pass them to `AddSystemTextJsonSerializer`;
  later changes no longer apply.
- **Copies of events derived from `OutboxEvent`.** `e with { ... }` gets a new `OutboxMessageId`. Set the id in the same
  expression to keep it. This also applies to applications that are not compiled again. Records that implement
  `IOutboxEvent` themselves keep the id as before.
- **Failed saves with EF Core.** With the interceptor, a save around a swallowed nested failure now fails when an event
  would be left without its row. After a failed or canceled save with events, or one that an earlier interceptor answered,
  one outbox row without content stays tracked until the next save. With `EFCoreOutboxUnitOfWork`, a save that an
  interceptor starts inside `CommitAsync` and that fails on the database now fails the commit, even if the interceptor
  swallows the error.
- **Inbox consumers with an array of a generic type in their type arguments**, at any depth: `MyConsumer<List<X>[]>`,
  `MyConsumer<Dictionary<string, List<X>[]>>`, and also `int?[]` and arrays of tuples. Their consumer id changes, and a
  message redelivered across the upgrade is processed twice. All other ids are the same. To keep an old id:
  - Print `InboxConsumerId.Of(typeof(MyConsumer<List<X>[]>))` in the build and on the .NET runtime that run in production
    now, because these old ids contain assembly versions. The number must occur in
    `SELECT DISTINCT consumer_id FROM outbox.inbox_messages`.
  - Override `ConsumerId` for that closed type only:
    `protected override int ConsumerId => GetType() == typeof(MyConsumer<List<X>[]>) ? oldId : base.ConsumerId;`. One
    constant for the generic class would give all its closed types the same id, and they would skip each other's messages.
  - Where you call `InboxProcessor.ProcessAsync` yourself, pass the number there.
- **Obsolete members.** `OutboxDispatchConnections.Lanes` and `RabbitMqOutboxPublisherOptions.ZeroCopyBody` give compiler
  warning CS0618, an error where warnings are errors.

Upgrade the database while no long transaction is open. An idle transaction that wrote an outbox row counts too. This
query lists the open ones:

```sql
SELECT pid, application_name, state, now() - xact_start AS open_for, left(query, 80) AS query
FROM pg_stat_activity WHERE datname = current_database() AND xact_start IS NOT NULL ORDER BY xact_start;
```

The change waits at most 5 s for its lock, and writers and dispatchers wait behind it; then it fails and changes nothing,
and you run it again. In every case below that uses a `DbContext`, use one without `EnableRetryOnFailure()`, also when the
application migrates at start. With it, a blocked upgrade holds up writers for up to 5 s seven times and fails after about
92 s. Without it, EF Core reports the lock timeout as "likely due to a transient failure" and suggests
`EnableRetryOnFailure`: do not follow that, run the upgrade again.

- **Migrations of the library** (`OutboxDbContext`, or `OutboxSplitDbContext` under Split): run the new one,
  `OutboxPayloadCompression` or `OutboxSplitPayloadCompression`. A context only for this step:
  `new OutboxDbContext(new DbContextOptionsBuilder<OutboxDbContext>().UseNpgsql(connectionString).Options)`.
- **Scripts:** run `outbox.sql` or `outbox-split.sql` again. They are not in the packages; take them from
  `Princz.Outbox.Persistence.Npgsql` in the repository at the tag `v0.2.0`. Run `psql -v ON_ERROR_STOP=1 -f outbox.sql`:
  without that setting psql prints the lock timeout and still exits with 0. The scripts of 0.1.x start with a byte-order
  mark, and psql refuses their first statement unless its client encoding is UTF-8; those of 0.2.0 have none.
- **Your own `DbContext`:** add an empty migration whose `Up` calls
  `migrationBuilder.Sql(OutboxSchema.PayloadCompressionSql(layout))`.
- **A database made with `EnsureCreated`** has no migration history. Run
  `db.Database.ExecuteSqlRaw(OutboxSchema.PayloadCompressionSql(layout))` once.
- **Partitioned tables** (`OutboxPartitioning.EnableSql`): also run `OutboxPartitioning.FunctionsSql` once per database, as
  the owner of the functions, for example with
  `await dataSource.CreateCommand(OutboxPartitioning.FunctionsSql).ExecuteNonQueryAsync()`. No migration and no script does
  it.

To check the result, run this query (`outbox.outbox_message_records` under Split). It returns `l` for lz4. Until then
0.2.0 works with the old compression and logs nothing about it.

```sql
SELECT attcompression FROM pg_attribute WHERE attrelid = 'outbox.outbox_messages'::regclass AND attname = 'content';
```

Adjust the monitoring:

- `outbox.messages_retried` no longer counts dead letters: add `outbox.messages_failed_permanently` for all failures.
- `outbox.message_age_at_publish` has new bucket limits, from 0.005 to 1800 s, with OpenTelemetry .NET 1.10 or later and
  without a View of your own. Queries that name a former limit, such as `le="25"`, must change.
- `outbox.dead_letters` has no sample until a worker has a count, nor while the count cannot be read. 0.1.1 reported 0 at
  first and kept the last value.
- The warning for a broker outage has a new text. An alert that matches `paused and spends no retries` must match
  `Broker unavailable; outbox dispatch is paused`, which both versions log.
- A tracing listener receives a new span, `outbox.worker.wake`, for each worker wake. [Monitoring](../monitoring.md) shows
  how to drop it.

Check the dependencies: `RabbitMQ.Client` is 7.3.1 in the RabbitMQ package (was 7.3.0-beta.0) and in the Wolverine package
(was 7.2.2, through WolverineFx.RabbitMQ).

- With TLS, the client now refuses a broker certificate that does not carry the expected host name. Read its 7.3.0 and
  7.3.1 release notes if you configure the connection yourself or consume on it.
- `RabbitMQ.AMQP.Client` in the AMQP 1.0 package is 1.6.0 (was 1.4.1).
- A project that references an older version of either client itself fails to restore with NU1605: raise that version.
- A MassTransit host without `Princz.Outbox.Transport.RabbitMq` still gets 7.2.2 from MassTransit.RabbitMQ 8.5.12: add a
  direct reference to 7.3.1.

## Changes

- Added (EF Core): `UseCommitWithInsert()` on `DbContextOptionsBuilder`, off unless called. A `SaveChanges` that only inserts
  and runs without a transaction sends its batch without `BEGIN` and `COMMIT`: one round trip instead of two, still atomic
  because PostgreSQL runs the batch as one implicit transaction. p50 per commit with one business row and 1 to 5 events of
  150 B: 1.41-1.52 ms without, 1.15-1.24 ms with; with 1 ms added per round trip 3.91-4.01 ms and 2.42-2.50 ms; 8 KB events
  1.59 and 1.95 ms without, 1.31 and 1.65 ms with (shared WSL2 host, loopback, 6 alternating rounds, faster in all six).
  Updates, deletes, several batches, explicit, ambient and `Always` transactions and retrying strategies keep EF's
  transaction. An error raised after the batch ran (a row a trigger dropped, a command interceptor that throws) fails the
  save with its rows committed, and a lost connection leaves the outcome unknown; check what was stored before saving
  again on the same context. It relies on provider-internal Npgsql types. Tests: `EFCoreCommitWithInsertTests`. See README.md,
  "EF Core: UseCommitWithInsert".
- Changed (schema, databases created or upgraded with this version): the payload column (`outbox.outbox_messages.content`,
  or `outbox.outbox_message_records.content` under Split) uses `lz4` TOAST compression instead of the server default,
  `pglz`. New databases get it through `OutboxSchema.PostCreateSql`, and existing ones through the new migrations
  `OutboxPayloadCompression` and `OutboxSplitPayloadCompression` or by running `outbox.sql` / `outbox-split.sql` again. It
  affects only rows written afterwards; stored rows keep their bytes, and rows below about 2 KB are not compressed at all.
  Measured with 8 KB JSON (E20): insert 84.6 µs per row with `pglz` and 32.0 µs with `lz4`, WAL 3,987 and 4,114 B per row,
  dispatcher read 17.2 and 11.7 µs per row. The stored size depends on the payload: over six shapes of synthetic JSON at 2
  to 16 KB, `lz4` took between 16% less and 23% more than `pglz` ([by shape](options.md#payload-column-compression)). The
  statement takes `ACCESS EXCLUSIVE` locks, on a partitioned table also on
  each partition while the parent stays locked, and waits behind open transactions at most 5 s in all, or the caller's
  shorter `lock_timeout` (for that statement only, restored afterwards); then the migration fails with 55P03, is not
  recorded, changes nothing, and the next deployment runs it again. The 5 s apply to one attempt: `EnableRetryOnFailure()`
  treats 55P03 as transient, so with its defaults a blocked upgrade tries 7 times and fails after about 92 s, stalling
  writers for up to 5 s each time; run this migration without a retrying strategy, or through the script. Reverting the
  migration also waits at most 5 s, and ignores a shorter `lock_timeout`. A second run takes no lock. Partitioned tables
  get it on the parent and every existing partition, and later partitions copy it. On a server built without lz4 the
  column keeps the default. An application with its own `DbContext` adds one migration that runs
  `OutboxSchema.PayloadCompressionSql(layout)`; a database made with `EnsureCreated`, which has no migration history, runs
  that SQL once. The migration changes no table shape, and 0.2.0 works before it has run. Benchmark results from databases
  created before and after this change differ in this setting. Tests: `OutboxPhysicalSchemaTests`; the scripts also ran
  once on `postgres:14-alpine` and `postgres:18-alpine`. The fallback for a server without lz4 is not tested.
- Changed (allocations): fewer bytes on three paths. All figures are allocated bytes from deterministic test programs; no
  timing is claimed. Tests: `PublisherBoxAllocationTests`, `NpgsqlBatchWriteBufferTests`,
  `OutboxDispatcherAllocationTests`.
  - The MassTransit and Wolverine publishers take the state of a suspended publish from the library's process-wide pool: up to
    245 B and 266 B less per message with 16 publishes in flight whose sends complete on another thread. Through the dispatcher
    with four completing threads, MassTransit saved about 120 to 170 B.
  - The dispatcher parses a traceparent that neighbouring rows share once: 115 B less per row with five rows per traceparent,
    nothing when all differ. Every row still gets its own link.
  - The Batch writer keeps its buffer after a unit of up to 2,048 messages, trimmed to 1,024 inserts, instead of building every
    insert again: 1,049 B less per message in units of 2,000, from the second commit on.
- Added (inbox metrics): two instruments on the `Princz.Outbox` meter. Tests: `InboxMetricsTests`.
  - `inbox.messages_processed` (counter) counts the new messages of each inbox attempt that started its handler, failed
    attempts included. Divided by the count of `inbox.handler_duration` it gives the mean group size.
  - `inbox.message_age_at_handler` (histogram, seconds) records, per new message, the time from the time in its id to just
    before its handler: an upper bound for the end-to-end time, apart from the offset between the two hosts' clocks.
  - Neither allocates per message, and the age reads no clock while nobody listens to it. `docs/monitoring.md` has a table of
    which metric shows which limit.
- Dependencies: `RabbitMQ.Client` 7.3.1 (was 7.3.0-beta.0, a prerelease) and `RabbitMQ.AMQP.Client` 1.6.0 (was 1.4.1),
  which brings AMQPNetLite.Core and AMQPNetLite.WebSockets 2.5.5 (were 2.5.4 and 2.5.2) and a new package, AMQPNetLite
  2.5.5. No library code changed, and all tests pass unchanged in both layouts, among them the ones that pin what the
  publishers rely on (`RabbitMqClientBodyOwnerTests`, `RabbitMqClientTracingTests`).
  - The new versions fix client defects that can reach a publisher: `AmqpPublisher.PublishAsync` could complete its result twice when a
    publish raced a link detach, and a body over 64 KiB was copied into one array of its full size (it still is not copied with
    `ZeroCopyBody`).
  - Read the client's 7.3.0 and 7.3.1 release notes before upgrading a host that owns the connection. Among the changes
    for consumers: their callbacks no longer see the trace span that was current when the channel was created.
- Security (Wolverine): `Princz.Outbox.Transport.Wolverine` references `RabbitMQ.Client` 7.3.1 directly.
  WolverineFx.RabbitMQ 6.59.1 alone brings 7.2.2, which has four published advisories and gets no more fixes: an
  `amqps://` URI accepts a certificate issued for any host (GHSA-7xr9-fg47-hh5x), a factory with TLS enabled connects
  without it to endpoints given directly (GHSA-5wrf-cc49-8x6j), deeply nested field tables, which any publisher can put in
  message headers, crash the process (GHSA-qhmm-xgrg-q669), and a hostile broker or an attacker on the path can make the
  client write past the end of a buffer (GHSA-qqh4-4hmj-6ph2). Behaviour changes: with TLS from an `amqps://` URI or from
  configuration, a broker certificate that does not carry `Ssl.ServerName` (the URI's host unless set) is refused;
  endpoints given directly use the factory's TLS; and the client renames the span attribute
  `messaging.rabbitmq.delivery_tag`. Read its 7.3.0 and 7.3.1 release notes. The library's tests already ran Wolverine with
  7.3.1. An application on MassTransit.RabbitMQ 8.5.12 also gets 7.2.2 from that package unless it
  references the client itself or uses `Princz.Outbox.Transport.RabbitMq`: add a direct reference to `RabbitMQ.Client`
  7.3.1 there.
- Changed (metrics, may need a dashboard change): `outbox.message_age_at_publish` now advises bucket limits from 0.005 to
  1800 s. OpenTelemetry's default limits put every age up to 5 s into one bucket, so a 100 ms target could not be read. The
  OpenTelemetry .NET SDK honours the advice from version 1.10. Queries and alerts that name a former limit, such as `le="25"`,
  must be changed, and ages above 1800 s share the last bucket. See `docs/monitoring.md`.
- Changed (EF Core unit of work): `EFCoreOutboxUnitOfWork.CommitAsync` turns off EF Core's automatic savepoint for its own
  save, as the EF inbox already does. The savepoint took two of the commit's round trips and protected nothing, because a
  failed save ends the unit and rolls its transaction back. Measured on one WSL host over loopback with one 512 B event: p50
  1,966 to 1,484 µs and 2.3 to 3.1 KB less allocated per unit. The context's own setting comes back after the save, also
  after a failed one, and still applies to saves that the caller makes. Behaviour change: a save that an interceptor starts
  inside the unit's own save has no savepoint either, so when it fails on the database, the unit's commit fails too, even if
  the interceptor swallows the error. See
  [the measurement](ef-2026-12-22.md#unit-of-work-commit). Tests: `OutboxWriterPerformanceContractTests`.
- Changed (retention): the inbox purge walks `processed_on_utc` in order, and each batch starts at the largest time the
  batch before it deleted. Before, every batch started from the beginning and walked over the index entries of the rows
  already deleted, until a vacuum removed them. One behaviour difference: an expired row that another session had locked, or
  that commits behind the position, now waits for the next cleanup pass, even if its lock is released during this pass.
  Defaults and the public API are the same. See [the measurement](inbox-purge-2026-12-23.md). Tests: `RetentionTests`.
- Fixed (AMQP 1.0): a row over the broker's `max_message_size` could stall the dispatcher, or get healthy rows charged, on
  a host with `MaxMessageBytes = null` or above the broker's limit. The broker ends the session over such a row, for every
  link of the connection, and each attempt needs a new connection, which the publisher replaced at most once per second.
  Five causes, each fixed:
  - When another send had closed the connection to replace it before the broker's answer arrived, the large row was an
    outage and was never sent alone, so the round released every row and the next round could repeat this. The answer
    `amqp:link:message-size-exceeded` is now the message's own also then: `Interrupted` when shared, `Rejected` alone.
  - A message alone that met an ended session needed a replacement within the second of the last one, was refused, and
    reported an outage, which ended every round the same way. A message sent alone now replaces an ended session at once,
    and does not take another send's recent failure of that kind as its answer.
  - With `RoutingKeyForType`, a message alone on another link was refused by the client with the error of the ended
    session and reported `Unavailable`, which the dispatcher charged when another row was published. It is now sent once
    more on a new link.
  - A message alone sent while a send that had passed its deadline was still with the client could be dead-lettered for
    that send's link error. Such a link error is now an outage for the message alone.
  - Shared sends that met the ended session within the second of the last replacement were an outage. The round released
    its rows and the dispatcher's pause doubled after each large row, up to 30 s. Such a send is now `Interrupted` and
    sent alone, which replaces the session at once.

  In a test of 1,000 rows with 10 over the limit, 549 and 648 rows were still in the outbox after 150 s without these
  fixes (one run per layout). With them, all rows were done in 1.4 to 1.5 s.

  Shared sends still replace the connection at most once per second, and a missing target, a broker that cannot be
  reached and a disposed publisher behave as before. A wire format's exchange closed to the user, whose link open the
  broker does not answer, looks like an ended session: its shared rows are now sent alone, and the round ends at the
  outage of the first of them, after one more open of about 10 s.
  Tests: `AnOversizedAnswer_ThatArrivesAfterTheConnectionWasReplaced_IsStillTheMessages`,
  `AMessageAlone_OnALinkWhoseSessionAnotherLinkEnded_IsSentOnANewLink`,
  `AMessageAlone_BesideAnAbandonedSend_IsNotChargedWithALinkError` (on the same link, another routing key's link and a
  wire format's link), `ASharedSend_ThatFindsTheSessionEnded_RightAfterAReplacement_IsInterrupted_AndPublishedAlone`,
  `MessagesAlone_RightAfterAReplacement_ReplaceTheEndedSessionAtOnce_AndTheOversizedOneIsRejected`,
  `Dispatch_WithTwoOversizedRowsAndNoLocalLimit_DeadLettersBoth_AndCompletesTheRest`,
  `SharedSendsThatEndTheSession_ReplaceTheConnectionAtMostOncePerRetryOpenAfter`,
  `AMessageAlone_ToAMissingTarget_ReplacesNoConnection`, an alone case of
  `AReplacementThatCannotConnect_IsAnOutage_AndIsTriedAgainAfterRetryOpenAfter` and rows of `Amqp10OutcomesTests`.
- Fixed (AMQP 1.0): a row whose id carries the first millisecond after year 9999 threw instead of going out without a
  creation time, because the limit was computed as a double and rounded up. Tests: `Amqp10MessagesTests`.
- Fixed (Split startup check): any constraint in the database named `FK_outbox_message_state_outbox_message_records_id`
  failed the startup. The check now looks for the foreign key from `outbox_message_state` to `outbox_message_records`.
  Tests: `OutboxPartitioningTests`.
- Fixed (NATS): a message that failed before its send counted as an outage while the connection was not open yet. When
  `SubjectForType` or the serializer's content type threw, or the subject was empty or had whitespace, the batch stopped
  without charging the row. If such rows filled the first window or claim, nothing opened the connection and the rows behind
  them were never sent. These errors are now `Failed` for their own message, also before the first connect, and an unusable subject is
  not cached. Behaviour change: `ToSubject` in a wire format throws `ArgumentException` for a subject with whitespace
  inside it, as the publisher's own `Subject` already did. Tests: `NatsOutboxPublisherPreparationTests`, `NatsDispatchTests`.
- Fixed (EF Core interceptor): an event enqueued while a save builds its outbox rows could be lost. Building a row
  runs application code: the serializer, the `CorrelationId` getter and `ChangeTracker` handlers. When that code added
  an entity and enqueued its event (`AddPendingMessage`, context-bound or ambient), the save wrote the entity and left
  the event for the context's next save, and disposing the context first lost it; an ambient event enqueued during an
  `async` save was lost in any case. Every save, nested or not, now takes such events into the same attempt in further
  rounds, checks their ids against the clock read for that round, and builds their rows, until no new ones appear. An
  ambient event taken so stays with that context, so a retry on the same context writes it after a failed save, also
  when the round that enqueued it failed. Only ambient events added after the newest one the save saw at its start are
  taken, so an older one that another context's save released meanwhile stays for that context. A bad one fails the
  save, so the entity is not written without its event. A save in which each of 64 rounds enqueues another event fails
  with `InvalidOperationException`; before, such a save wrote its first event and left the next one pending.
  `SaveChangesAsync` checks its cancellation token before each round and then leaves it to EF, so a save canceled
  while its last round is built is blocked like a failed one (see the next entry). Events enqueued later in the save,
  for example from a command interceptor or `SavedChanges`, are unchanged: a context-bound one waits for the context's
  next save, an ambient one for the next save in its flow, or is dropped during `SaveChangesAsync`. A save whose rows
  enqueue nothing does what it did. Tests: `EventAddedWhileRowsAreBuilt_IsWrittenWithItsEntity`,
  `EventsAddedWhileTheRowsOfAddedEventsAreBuilt_AreAllWritten`,
  `EventAddedWhileRowsAreBuilt_IsCheckedAgainstTheClockAfterItsEnqueue`,
  `InvalidMessageAddedWhileRowsAreBuilt_FailsTheSave`,
  `MessagesClaimedOrAddedWhileTheNestedSaveBuildsItsRows_AreWrittenOnce`,
  `EventEnqueuedEachTimeARowIsBuilt_FailsTheSaveAtTheRoundLimit`,
  `SaveCanceledBetweenRounds_ThenRetry_WritesEachEventOnce`,
  `AmbientEventAddedWhileRowsAreBuilt_SaveFails_TheRetryWritesIt`,
  `AmbientEventEnqueuedInARoundThatFails_TheRetryWritesIt`,
  `AmbientEventEnqueuedWhileRowsAreBuilt_LeavesAnOlderEventReleasedMeanwhileToItsContext`,
  `SaveCanceledWhileItsLastRoundIsBuilt_IsBlocked_AnotherContextWritesTheAmbientEvent`,
  `SaveWithoutEvents_WithACanceledToken_StillThrows`.
- Changed (EF Core interceptor), behaviour change: after any failed or canceled save that had events, nested or not, and
  after one that an earlier interceptor answered, one
  `OutboxMessageEntity` with `Content = null` stays tracked until the next save on the context, so
  `ChangeTracker.Entries()` shows it and `ChangeTracker.HasChanges()` is true. It exists for this case: when a nested save
  fails and the application swallows the error, the save around it now fails if any event of the context is left without
  an outbox row. This reverses the rule of `v0.1.0` and `v0.1.1` (R-4), under which a nested save whose message failed the
  id check or the serializer did not stop the outer save, and the outer save wrote its own rows without the nested event.
  The rule did not cover a nested save that failed in the database, was canceled or was answered by another interceptor,
  nor a `ChangeTracker` handler that threw, and a save around it without events of its own committed the nested code's
  entities without their events. Now a save that fails inside the interceptor or inside EF, with no save around it that
  can still write its events, blocks the context: its ambient events are released at once, and one outbox row without
  content stays tracked, or one is added. PostgreSQL refuses that row (SQLSTATE 23502), so a save around it is rolled
  back, and the interceptor throws `InvalidOperationException` whose inner exception is the failure that blocked the
  context. Other database errors keep EF's exception. The next save on the same context, or a new lease of a pooled
  context, ends the block; that save writes the context-bound events and the ambient events visible in its flow once. A
  nested save that fails while a save around it is still running and can write its events, as before, leaves the rows to
  that save; so does a nested `SaveChangesAsync` with a canceled token and no events of its own, which throws before it
  touches that save. A save that an earlier interceptor answers, and that brings events no open attempt covers, top-level
  or nested, now builds their rows like any other save: it fails on an event that cannot be built, and as nothing writes
  the rows it blocks the context, so the blocking row stays tracked and `ChangeTracker.HasChanges()` is true after it
  returns. Its answered count is no evidence of a write, also with `acceptAllChangesOnSuccess: false`. Before, the save
  around a nested one committed the nested entities without those events, and with `acceptAllChangesOnSuccess: false` a
  top-level one answered with a count as large as its rows consumed its events. A canceled nested save that brought events
  of its own, answered or not, now blocks the context too. Answered saves still running around a replaced attempt count as
  saves that may still write it, so their callbacks no longer block it. Limits: a nested save that fails before it reaches
  the outbox interceptor is not seen, and a `Tracking` handler that throws while the blocking row is added leaves the
  context blocked without it. Tests: `NestedSaveWithAnInvalidMessage_IsSwallowed_TheOuterSaveFails`,
  `NestedSaveWhoseRowCannotBeBuilt_IsSwallowed_TheOuterSaveFails`,
  `NestedSave_InvalidMessageAddedWhileItBuildsItsRows_IsSwallowed_TheOuterSaveFails`,
  `NestedSaveFailsAndIsSwallowed_TheOuterSaveWithoutAnEventFails_ThenARetryStoresOnce`,
  `NestedSaveWhoseTrackerHandlerThrows_IsSwallowed_TheOuterSaveFails`,
  `NestedSaveFailsAndIsSwallowed_InATransactionThatIsCommitted_NothingIsStored`,
  `SecondNestedSaveSucceedsAfterAFailedOne_EverythingIsStoredOnce`,
  `BlockedSave_ReleasesItsAmbientEvent_AnotherContextWritesIt`, `BlockedContext_OnPooledContext_NextLeaseIsClean`,
  `UnrelatedDatabaseErrorOnABlockedContext_KeepsEFsException`,
  `ApplicationAcceptsTheChangesOfABlockedSave_TheNextSaveWritesTheEvent`,
  `BlockedSaveAnsweredWithACountWithoutAcceptingChanges_KeepsTheEvent`,
  `SaveFailsTwice_AnotherContextWritesTheAmbientEvent`,
  `NestedSaveWhoseTrackingHandlerThrowsForEveryLaterRow_IsSwallowed_TheOuterSaveFails`,
  `NestedSaveAnsweredByAnEarlierInterceptor_TheOuterSaveFails_ThenARetryStoresOnce`,
  `NestedSaveWithACanceledToken_IsSwallowed_TheOuterSaveFailsOnlyForAnEventWithoutARow`,
  `SaveAnsweredByAnEarlierInterceptorWithACountWithoutAcceptingChanges_KeepsTheEvent`,
  `NestedFailureInsideAnAnsweredNestedSave_IsSwallowed_TheOuterSaveWritesEachEvent`.
- Fixed (EF Core interceptor): a save started from a `ChangeTracker.Tracked` handler while an outbox row was tracked (which
  rule 4 of the guide forbids) left the next save with the wrong row as its evidence. That save was then taken as failed
  after EF had committed it, and the following save inserted the same event again (23505). `v0.1.0` and `v0.1.1` have the
  bug. Tests: `SaveFromATrackedHandler_LaterSavesWriteEachEventOnce`.
- Fixed (EF Core interceptor): lost outbox messages after nested saves on one context. When a save's `SavingChanges`
  started a second save, whose `SavingChanges` started a third, and the inner two failed on the database and were
  swallowed, the outer save committed its business rows without its outbox rows. Context-bound messages stayed pending
  for that context's next save and were lost if it was disposed first; ambient ones went to the next save in the flow.
  One nested level was not affected when the outer save had a message of its own; without one, a swallowed nested failure
  could still leave an entity without its outbox row (fixed by the behaviour change above). `v0.1.0` and `v0.1.1` have the bug.
  The interceptor now counts the enclosing saves instead of keeping one flag. In exchange, when a save on the context threw
  in `SavingChanges` (EF calls nothing back for it) and the saves around or after it then fail too, ambient messages can
  stay claimed until that context's next save; before, another context could write them in some of these cases, for example
  when a nested failure escapes the middle save and the outer save then fails. See the limits in the
  [guide](../guide.md). Tests: `OutboxInterceptorLifecycleTests`.
- Documented the [December 15 WSL in-memory comparison](wsl-inmemory-results-2026-12-15.md), including the gap
  between two and four dispatcher batches at 6,000 events/s, producer admission results, and the Dekaf receipt gap. The
  rates are in-memory rates, not production rates. `ConcurrentBatches` stays at 1: the disk-backed gate has not run,
  because its Readiness check of 2026-12-09 ended NO-GO with 2 of 6 clean pairs.
- Fixed a partition cleanup race when two instances purge at once. If another instance drops the partition first,
  `outbox.partition_guard` now raises `42P01`, which cleanup already handles, instead of failing with SQL syntax
  error `42601`. **Existing partitioned databases need a function refresh.** Execute
  [`OutboxPartitioning.FunctionsSql`](../storage-layouts.md#sql-functions) from the updated package once per database.
- Added (API, MassTransit inbox): `InboxFilter<T>(IRegistrationContext context, int consumerId)`, an
  `IFilter<ConsumeContext<T>>` for one consumer's message pipe that runs `InboxProcessor.ProcessAsync` around the rest of
  the pipe, so a plain `IConsumer<T>` is deduplicated without deriving from `InboxConsumer<T>`. The consumer id is an
  argument because the message pipe runs before the consumer factory and does not know the consumer type. The filter
  creates or reuses the delivery's consume scope and resolves `IInboxRepository` from it; with `AddInboxServices()` a
  consumer that injects the scoped `OutboxDbContext` writes in the claim's transaction. EF only for business writes;
  Npgsql users keep `InboxConsumer<T>`. Configure `UseMessageRetry`, `UseDelayedRedelivery` and
  `UseScheduledRedelivery` on the receive endpoint:
  on the consumer they run inside the claim's transaction and commit a failed attempt's writes. See the
  [guide](../guide.md#a-masstransit-filter-instead-of-the-base-class). Tests: `InboxFilterTests`.
- Added (health checks): a fifteenth package, `Princz.Outbox.Diagnostics.HealthChecks`.
  `AddHealthChecks().AddOutboxChecks(o => ...)` adds three checks that query neither the database nor the broker:
  `outbox-backlog` (tag `outbox`) is `Degraded` when the oldest dispatchable message is older than `DegradedPendingAge`
  (5 min) and never `Unhealthy`; `outbox-broker` (tag `outbox`) is `Unhealthy` when the fresh lane's broker outage has
  lasted longer than `UnhealthyOutage` (2 min); `outbox-worker` (tags `outbox`, `live`) is `Unhealthy` when no fresh
  batch has started for longer than `StallAfter`. The broker check is not tagged `ready`: every instance shares the
  broker, so readiness would take them all out of service at once; map it by name to opt in. `StallAfter` defaults to
  `BatchReadTimeout + PublishBatchTimeout` + 30 s (save limit) + 30 s (longest outage or error pause) + `PollInterval` +
  30 s (margin for rollback, driver cancellation and the first publisher build), 155 s at the defaults. In a process that
  runs no worker all three report `Healthy`. The defaults are chosen, not measured. See the [guide](../guide.md#health-checks). Tests: `OutboxHealthCheckTests`,
  `PackageBoundaryTests.DiagnosticsHealthChecks_ReferencesOnlyTheRuntime`.
- Added (worker): `OutboxDispatchState`, a singleton registered by `AddOutboxDispatcher` and
  `AddOutboxProcessorBackgroundService`: `WorkerStartedAt`, `LastFreshBatchStartedAt` (empty and chained batches
  included; the retry lane does not count), `OutageSince` and `OldestPendingWrittenAt` (from the refresh that feeds
  `outbox.oldest_pending_age`, kept per host). `OutageSince` is stamped when the drain that met the outage ends. It ends
  with a drain that acknowledges a message, or with an empty read once no drain has found the broker unavailable for
  `PublishBatchTimeout` + 30 s, so an instance that reads nothing while another holds the rows keeps it. A read error
  never ends it, and during an outage a drain that read rows and acknowledged none keeps it alive, because a batch charged
  under `ChargeUnavailableAfter` reports no outage. The pipeline records each fresh batch's start before it resolves the
  dispatcher, so a dispatcher built by hand or one whose resolve fails still shows progress. Tests:
  `OutboxDispatchStateTests`.
- Changed (API): `OutboxPipeline`'s primary constructor gains a last optional parameter,
  `OutboxDispatchState? dispatchState = null`. The two earlier constructors are kept, so compiled callers still bind.
- Changed, not measured: each fresh batch reads the clock once and makes one volatile write when a dispatch state is
  registered (the default through DI).
- Added (packaging): every Princz.Outbox.* package sets `PackageProjectUrl` and `RepositoryUrl`
  (https://github.com/tamasprincz97-dot/Outbox, type git). No license is added: Compression.Zstd,
  Serialization.MemoryPack, Serialization.MessagePack and Diagnostics.HealthChecks keep declaring none, and the
  repository has no LICENSE file.
- Added (inbox, groups of deliveries): `InboxProcessor.ProcessBatchAsync` processes a group of deliveries in one
  transaction, with one statement for every dedup marker and one commit, instead of three round trips and one durable
  commit per message. `IInboxRepository.BeginBatchProcessingAsync` (both built-in repositories; other implementations
  throw `NotSupportedException` until they add it) returns an `IInboxBatchProcessingSession` whose `NewMessageIds` are the
  deliveries to process. `InboxBatchConsumer<T>` is the MassTransit wrapper (`IConsumer<Batch<T>>`), and
  `NpgsqlInbox.TryClaimManyAsync` claims a group on a transaction the caller owns. Await its value exactly once, as for
  `TryClaimAsync`: awaiting it twice, or reading it with a blocking call before it completes, throws. The group is atomic:
  a failing handler rolls back every marker of it. Measured end to end on one Windows workstation with local Docker
  services (2026-12-04, a burst of 8,000 messages of 8 KiB, medians of five rounds, durable commits, `ConcurrentBatches =
  4`; a screen): RabbitMQ went from 531 msg/s with one serial consumer to 3,970 with 16 concurrent consumers and to 7,554
  with 8 consumers processing groups of up to 16; Kafka (Confluent client) went from 413 with one serial consumer to 6,821
  with 8 consumers and groups. See the [guide](../guide.md#processing-deliveries-in-groups) and the
  [matrix](e2e-matrix-results-2026-12-04.md#result-4-brokers). (Corrected 2026-12-16: this entry gave earlier figures from
  two runs per row, about 3,300 and 5,750 for RabbitMQ.)
- Changed (publishers, allocation): the AMQP 1.0, Dekaf and NATS publishers reuse the object that holds a suspended
  publish from a pool all threads share (`SharedPoolValueTaskMethodBuilder`, internal, adapted from the .NET runtime's
  pooling builder; #35). The runtime's builder keeps one per thread and one per core, and a window of publishes that
  complete on other threads empties those: the [profile before the change](protopromise-step0-results-2026-12-07.md)
  found about one new object per message, 400 B (AMQP 1.0), 335 B (Dekaf) and 155 B (NATS). The pool keeps at most 256
  idle objects per publish method. Against the runtime's builder it saved 291, 236 and 127 B per message on .NET 10 at
  batch size 100 (server GC, 7 of 7 pairs, 2026-12-10 short run on WSL2), with no change in publisher CPU. Dekaf's
  closed-loop throughput was 3.6% lower, about the difference two runs of identical code showed (3.9%). At batch size 1 the
  saving is small (measured on .NET 11 only). No setting and no public API changes. `Princz.Outbox` now packs
  `THIRD-PARTY-NOTICES.md`. Verdicts per transport: [evidence](pr40-benchmark-evidence.md). Source of the savings: lines
  107-108 of the [short-run report](https://github.com/tamasprincz97-dot/Outbox/blob/109610d90095a30a3cac5ebe03eff7ad50d5297d/docs/performance/short-run-results-2026-12-11.md#L107-L108).
- Docs (.NET 11): the packages keep targeting `net10.0` only and are not compiled with runtime async. An application on
  the .NET 11 runtime can use them, at 11-17% more publisher CPU per message on NATS under workstation GC, and about 20% under
  server GC (one WSL2 night).
  See [the decision and its numbers](pr40-benchmark-evidence.md#net-11-and-runtime-async).
- Changed (EF Core inbox): skip the automatic savepoint around the session's terminal save. A failed save rolls back
  the inbox transaction on session disposal. The context's savepoint policy still applies to handler-initiated saves.
- Added (JSON): applications can supply generated `JsonSerializerContext` instances at startup for their own event classes
  and structs: `SystemTextJsonOutboxSerializer.CreateSourceGenerated(options, contexts)` and
  `AddSystemTextJsonSerializer(options, contexts)`. See the [serialization
  guide](../guide.md#source-generated-json-contracts).
- Changed (benchmark CI): the manual GitHub Actions allocation comparison replaces the Latchkey counters workflow.
  The report evaluates allocation regressions and keeps hosted-runner timings diagnostic.
- Changed (outbox telemetry): emit dead-letter counts only when available and compute oldest-pending age from
  the last observed message timestamp, including during a database refresh failure.
- Added (inbox): `DbContext.ProcessInboxInTransactionAsync` runs a handler in the caller's EF transaction and returns
  false for a duplicate. Acknowledge the delivery after the caller commits.
- Breaking (registration): `AddNpgsqlInboxServices` and `AddInboxServices` (both forms) throw `InvalidOperationException`
  when an unkeyed `IInboxRepository` is already registered with another provider, data source or lock-wait timeout, or by
  the application itself. Before, the first registration won silently. Repeating the same call is still allowed. To
  replace the built-in repository, register your own after the helper, or do not call the helper.
- Added (inbox): an opt-in PostgreSQL lock-wait timeout for claiming a marker: `AddNpgsqlInboxServices(dataSource,
  lockWaitTimeout)`, `AddInboxServices(lockWaitTimeout)`, `AddInboxServices<TContext>(lockWaitTimeout)` or the
  `lockWaitTimeout` argument of `ProcessInboxInTransactionAsync`. A timeout throws `InboxClaimTimeoutException`, and the
  delivery can be retried. The claim still takes one round trip, keeps a stricter `lock_timeout` and restores the previous
  value; the transaction-local setting `outbox.claim_previous_lock_timeout` holds that value during the claim. See [the
  measurement](inbox-lock-wait-2026-12-22.md). Tests: `InboxLockWaitTests`.
- Fixed (worker): a scoped or transient `OutboxDispatcher` is refused with `InvalidOperationException`.
  `AddOutboxDispatcher` and `AddOutboxProcessorBackgroundService` throw when it is registered before them. When it is
  registered after them, the host starts, each drain fails with this error in the log, and nothing is dispatched. Register
  the dispatcher as a singleton.
- Fixed (worker): a send that a host stop cut short spends no retry, also when the publisher reports `Unavailable` on the
  retry lane or beside a published message. Before, a restart could charge a retry there and dead-letter a message on its
  last attempt. Tests: `HostCancellation_UnavailableBesideAPublishedSibling_SpendsNoRetry`,
  `HostCancellation_UnavailableOnTheDueLane_SpendsNoRetry`.
- Changed (behaviour, worker): once `ChargeUnavailableAfter` has expired, every following fresh batch that publishes
  nothing and has an `Unavailable` result but no `Outage` is charged, until a message is published or the publisher reports an
  `Outage`. Before, the clock started again after each charged batch. In a stall longer than the limit more messages spend
  retries, so keep the value well above the longest stall to ride out. The default (null) is unchanged.
- Changed (tracing): with a listener on the `Princz.Outbox` ActivitySource, the worker emits a short span
  `outbox.worker.wake` for each wake, idle polls included (every `PollInterval`, 5 s by default). Drop it in a sampler or
  processor if you do not want it. The span `outbox.dispatch` gains the tag `outbox.claim.mode` (`read` or
  `save_and_read`) and four events for the claim and the publish. See [monitoring](../monitoring.md).
- Fixed (worker): a save of publish outcomes that passes its 30-second limit throws `TimeoutException` that names
  the limit, as a blocked read already did. It was an `OperationCanceledException`, which ranked below every other
  batch's failure. A save cut short by a host stop is still a cancellation.
- Fixed (worker): the dispatcher cuts a failed publish's error text to 2,048 characters, removes NUL characters and
  replaces unpaired surrogates with U+FFFD before the store saves it. Only the built-in PostgreSQL store did this, so a
  custom `IOutboxStore` could receive text its database rejects.
- Added (worker): opt-in `OutboxOptions.StrictContentLeases` guards the holds a zero-copy transport takes on a batch's
  payload memory. Disposing a hold twice releases it once, and a hold taken after its message's batch has ended throws
  `ObjectDisposedException`, also when the store already reuses the batch's buffers for a later batch. Both mistakes
  could let a send read memory the pool had handed to someone else. It costs one small object per batch and one per
  hold; off by default, where a hold allocates nothing as before.
- Fixed (schema scripts): `outbox.sql` and `outbox-split.sql` no longer start with a byte-order mark. psql skips it only when
  its client encoding is UTF-8. With another one, such as `WIN1252`, the first statement failed with a syntax error, and with
  `ON_ERROR_STOP` nothing was created. Tests: `OutboxSchemaScriptTests`.
- Fixed (cleanup): `AddOutboxCleanupService` registers options validation, as the store registrations already did. A process
  that ran only cleanup with an `IOutboxRetention` of its own accepted a zero or negative retention, which deletes rows the
  moment they finish; it now fails at startup. All `OutboxOptions`
  rules apply to such a process now. One that shortened `InboxRetentionDuration` below `FailedRetentionDuration` (30 days
  by default) ran before and fails now: lower both, or raise the inbox retention.
- Breaking (outbox writers): the declared message type must match the runtime type in all built-in units of work and the
  EF Core save interceptor. Passing a derived event through a base type or interface now throws `ArgumentException` before
  serialization or buffering. This also ends storing derived events under a registered base type. Without
  `[JsonPolymorphic]` the JSON serializer dropped the derived type's fields there without an error. Pass the event as its concrete type (`AddPendingMessage(e.GetType(), e)` in EF Core), register each
  concrete type with its own id in producers and workers, and keep the base type's id registered while old rows remain.
  Consumers see the new type id, and JSON without the discriminator of a `[JsonPolymorphic]` base; see
  [Upgrading from 0.1.1](#upgrading-from-011).
- Fixed (inbox): consumer IDs now use stable names for arrays of generic types, at any depth of the type
  arguments, `int?[]` and arrays of tuples included. The old IDs contained assembly versions, so they could change with any
  update of those assemblies. IDs for affected consumer types change on upgrade. If a deployment uses these types, existing
  inbox markers retain their old consumer IDs and will not deduplicate redeliveries under the new IDs.
- Fixed (inbox): once the handler has returned, the inbox commit is no longer canceled by the delivery token. A
  shutdown that canceled right after a successful handler rolled back its finished work and ran it again on redelivery.
- Changed (behaviour, events): a copy of an `OutboxEvent` made with `with` gets a new `OutboxMessageId`. It kept the
  original's id, so the inbox dropped the copy as a duplicate. Set the id in the same expression to keep it:
  `e with { OutboxMessageId = e.OutboxMessageId }`.
- Changed (behaviour, metrics): `outbox.messages_retried` no longer counts a failure that dead-letters its message
  (a `Rejected` result, or a failed last attempt); such a message is counted only in
  `outbox.messages_failed_permanently`. The counter counted it in both, although it is documented as messages
  scheduled for another attempt. A dashboard that used `outbox.messages_retried` as the count of all failed publishes
  shows lower values; add `outbox.messages_failed_permanently` to it. `OutboxSavedOutcomes.Retried` keeps its
  meaning, every failure saved, dead letters included. Test: `DeadLetteredFailure_IsCountedAsFailedPermanently_NotAsRetried`.
- Fixed (docs): the README, the XML docs of `OutboxOptions.PublishParallelism`, `ConcurrentBatches` and
  `PublishBatchTimeout`, the class doc of `MassTransitOutboxPublisher` and the worker's "Broker unavailable" warning said
  that a batch where nothing was published spends no retry. That holds only on the fresh lane: the retry lane, and any
  batch with a success, charges a retry for each `Unavailable` result, a publish timeout included. Free are only an
  `Outage` result, a send that a host stop cut short, and a fresh batch with no success, the last one only until
  `ChargeUnavailableAfter`, if set, has expired. This part of the behaviour is unchanged. The warning's text changed: an alert that
  matches `paused and spends no retries` must match `Broker unavailable; outbox dispatch is paused` instead.
- Fixed (registration): `AddOutboxSerializers` no longer throws when the only `IOutboxSerializer` already registered
  is a keyed one, which the outbox never resolves. Test: `AddOutboxSerializers_IgnoresAKeyedSerializer`.
- Changed (behaviour, JSON serializer): `new SystemTextJsonOutboxSerializer(options)` and
  `AddSystemTextJsonSerializer(options)` take a read-only copy of the options at construction. A change to the caller's
  instance afterwards no longer applies. It reached the serializer's array paths but not its buffer-writer path, which had
  copied the escaping and indentation settings at construction, so one message type could be written with two encoders.
  Options that are already read-only are used as they are. Options without a type resolver throw
  `InvalidOperationException` at construction when reflection-based JSON is disabled: set the resolver before you register
  the serializer. Test: `OptionsChangedAfterConstruction_ReachNeitherPath_AndBothPathsWriteTheSameBytes`.
- Fixed (wire formats): an exchange, prefix, subject or list of URNs that the Wolverine and MassTransit wire-format
  builders refuse leaves the builder unchanged, so code that catches the error can set another value. Tests:
  `OutboxWireFormatsTests`.
- Fixed (docs): the guide says that a type whose JSON serializer is replaced by another JSON serializer has its older
  rows read by the new one, which does not refuse a row written with other options.
- Breaking (registration): `AddSystemTextJsonSerializer` (both overloads), `AddRabbitMqOutboxSerializer`,
  `AddMessagePackOutboxSerializer`, `AddMemoryPackSerializer` and `AddZstdDictionaryOutboxSerializer` throw
  `InvalidOperationException` when another unkeyed `IOutboxSerializer` is already registered. They ignored the second
  registration, so the writers stored the first serializer's format without a word, while `AddOutboxSerializers` and
  `AddOutboxWriter` already threw. Each of these helpers builds a new serializer, so calling one twice, or two of them,
  now throws too; `AddMemoryPackSerializer` called again changes nothing. A keyed serializer blocks none of them.
  Register one serializer, or use `AddOutboxSerializers` to give a type a serializer of its own. Test:
  `SerializerRegistrations_ThrowWhenAnotherSerializerIsRegistered`.
- Deprecated: use `OutboxDispatchConnections.Pooled` in the store registration and dispatch data source settings. Leave
  `RabbitMqOutboxPublisherOptions.ZeroCopyBody` unset to use the default copy path. Both legacy settings remain supported
  through 0.2.0. Both are marked `[Obsolete]`: using them gives compiler warning CS0618, which fails a build that treats
  warnings as errors.
- Fixed (options validation): values that passed validation and then failed inside a worker are rejected at start.
  `PollInterval`, `CleanupInterval` and `RetryPollInterval` must be at least 1 ms (`PeriodicTimer` throws below that and
  stopped the hosted service). The three retention durations must be at most the new
  `OutboxOptions.MaxRetentionDuration`, 36,500 days (`TimeSpan.MaxValue` made every cleanup cycle throw, so nothing was
  purged and partitions were not maintained). `ChargeUnavailableAfter` must be positive when set (zero charged a retry to
  every unavailable fresh batch after the first).
- Docs (Npgsql writer retries, autovacuum): the guide's [Retrying with the Npgsql writer](../guide.md#retrying-with-the-npgsql-writer)
  gives a retry loop for `INpgsqlOutboxUnitOfWork`, with a unique business key or the transaction status. It also holds with
  `CommitWithInsert` when the first transaction commits after the caller lost its connection. Tests: `NpgsqlRetryTests`, both
  layouts, Array and Batch writers. `docs/monitoring.md` says that the table's vacuum thresholds act only once per
  `autovacuum_naptime` and how to shorten it; the effect is not measured.

# 0.1.1 (2026-12-03)

- Changed (behaviour, outbox completion): the default completion is `OutboxCompletion.MarkProcessed` again, the default
  before 0.1.0. The library targets 4-8 KB messages (a MassTransit envelope around a domain message), where marking
  completed a batch of 100 at 8 KB in 1.765 ms against 2.635 ms for deleting (quiet KVM, pr10), because a delete also
  removes the payload's TOAST chunks. Published rows now stay, with `processed_on_utc` set, until
  `ProcessedRetentionDuration` (7 days) and the cleanup service deletes them: register `AddOutboxCleanupService()`, or
  the table grows. `AddOutboxCompletion(OutboxCompletion.DeleteMessage)` keeps the 0.1.0 behaviour: about 1.7x faster at
  512 B and 38-47% less WAL below 64 KiB (E12), no history. `NpgsqlOutboxStore.Completion` defaults to `MarkProcessed`
  too. The enum's numbers are unchanged. The benchmark gates judge the `MarkProcessed` rows again.

- Changed (failure text, no change to any stored text): `OutboxErrorText.ForStorage` looks only at the first 2,048
  characters and removes NULs and repairs lone surrogate halves in one pass, instead of `Replace("\0", ...)` over the
  whole text first: a long text with a NUL costs one 4,120 B string instead of 10,144 B. A test pins it to the 0.1.0
  output and instance reuse over 40,000 random and every short text. Prefixed failure texts (RabbitMQ missing exchange,
  unroutable return, NATS no responders) are capped while they are built. A RabbitMQ interruption that is not
  republished alone carries only the exception's type name: the dispatcher never stores its text, so a channel close no
  longer formats one text per message in flight. An outage keeps its full text (once per batch; direct callers read it). A text whose exception's `Message` is null no longer throws.
- Changed (inbox): `InboxConsumer<T>` checks its repository and logger in its constructor, so a missing one fails when
  the consumer is built instead of on each message.
- Changed (inbox, N28, no change to any stored id): `InboxConsumer<T>.ConsumerId` answers the first consumer type of its
  message type from a static field instead of `InboxConsumerId.Of`'s dictionary. MassTransit builds a consumer per
  delivery, so this runs once per message: 1.4 ns against 3.9 to 4.3 ns (cloud VM lead, 2026-12-03, one run). Other
  consumer types of the same message fall back to the dictionary and allocate nothing. The first lookup of a consumer
  type hashes its stable name without building it: 0.54x to 0.69x of the time for a generic type, 112 B instead of
  1,336 B for a nested one (a test pins that both hashes agree).
- Changed (RabbitMQ 0.9.1, decision D1 of [ProtoPromise results of 2026-12-02](protopromise-results-2026-12-02.md)), not
  measured end to end: the lock a send takes on its channel (`RabbitMqConfirmedChannel`, its `TrySend` fast path and the
  publisher's send run) is `SemaphoreSlim(1, 1)` instead of DotNext's `AsyncExclusiveLock`. It was the transport's only
  DotNext use, so the package no longer depends on DotNext.Threading; the benchmark project references it directly for
  its DotNext arms (N25, N26, P06). Evidence is micro benchmarks only, on the Windows desktop unless
  named. Uncontended, `SemaphoreSlim` is faster: P06 (ten rounds, 2026-11-27 and 2026-12-02) 0.64 to 0.66 of the lock's
  time (0.69 on a Linux VM in three rounds, a host that cannot decide time), N26 (2026-11-27,
  [results](unmeasured-items-results-2026-11-27.md), section 4.4, ten rounds) 0.634x to 0.645x (`Hold=Sync`). These are
  the async acquire; the `TrySend` path (`Wait(0, CancellationToken.None)`) is not measured (N26 `Hold=Try`, below).
  Contended, it is not faster. In P06, where 15 sends queue before the first release, it takes 0.48 of the time (0.67 on
  the reserved-cores Linux VM), about 34 ns saved per send, and allocates about 83 B per acquire (P06's figures are per
  queue of 16 acquires: 1,061 to 512 ns and 1,321 B per queue). In N26 with an await inside the lock (`Hold=Yield`,
  cancelable token), it takes 1.056x at 4 tasks (slower shown, faster in 0 of 10 rounds) and 1.044x at 8 (no difference
  shown), and allocates about 376 B per acquire (385,153 B per 1,024 acquisitions against 680 B). Against about 92 µs
  per RabbitMQ publish with 16 in flight (E3, desktop) neither difference shows in throughput; the change is made for
  the dependency it removes. Behaviour kept: a queued sender leaves on its token with an `OperationCanceledException`,
  as before; the lock is still never disposed (a disposed `SemaphoreSlim` would not wake a queued sender). One
  difference: a release without a hold would throw `SemaphoreFullException` instead of `SynchronizationLockException`;
  every path pairs its release, and no code catches either. Still owed: N26 and the publishers lane row
  `RabbitMQ.Client-confirmed-raw-p16` on a quiet Linux host. N26 has a third arm for that run,
  `Own` (option C, `OwnSendLock` in the benchmark project only: one interlocked operation per uncontended acquire and
  release, pooled waiters, no allocation with waiters). If `SemaphoreSlim`'s bytes per contended acquire (about 376 B in
  N26 `Hold=Yield`) show up in the lane's bytes per message beyond the A/A spread, option C is the candidate.
- Behaviour change (Kafka, Confluent publisher): `KafkaOutboxPublisher` now sets `linger.ms=0` when the caller's
  `ProducerConfig` sets neither `linger.ms` nor its alias `queue.buffering.max.ms`. librdkafka's own default is 5 ms,
  which held every send for 5 ms. At batch 1 that capped the publisher at about 64 msg/s (options.md, Dekaf comparison,
  workstation, 2026-11-27). On the shared VM, linger 0 gave about 8.8k msg/s against 2.2k msg/s with 5 ms
  (a lead). To keep the old behaviour, set `LingerMs = 5`. The isolated
  retry publisher is built from the same settings and gets 0 ms too. Tests: `Linger_DefaultsToZero_WhenTheCallerSetNeitherName`
  and `Linger_KeepsTheCallersValue_UnderEitherName` in `KafkaOutboxPublisherTests`. It was changed before a measurement;
  the run against the new default is still missing.
- Fixed (interop): `OutboxWireFormats` now throws `ArgumentException` for a third registration of one type, whether
  MassTransit or Wolverine, after a MassTransit/Wolverine pair has merged. Before, the third registration was merged
  again with the frameworks' roles swapped. Test: `AThirdRegistration_AfterAMergedPair_Throws_AndKeepsThePair`.
- Breaking (interop start-up): `AddOutboxWireFormats`'s start-up check fails the start when a registered type has no id
  from `MessageTypeHelper.Add` in that process. Such a type could be neither written nor matched to its format. A host
  that registers its ids only after hosted services start (lazily, or from a later `IHostedService`) now fails to start.
  The check also logs a Warning (EventId 1) when a type's `SystemTextJsonOutboxSerializer` options hold a
  `JsonStringEnumConverter` (generic or not), because its MassTransit or Wolverine consumers must then read enums as
  strings; it does not see `[JsonConverter]` attributes or converters added through a `TypeInfoResolver`. Tests:
  `StartUpCheck_RefusesATypeWithoutATypeId` and `StartUpCheck_WarnsOnAStringEnumConverter_AndStillStarts` in
  `OutboxWireFormatsTests`.
- Fixed (RabbitMqAmqp10): `RabbitMqAmqp10OutboxPublisher.CreateAsync` now throws `PublisherException` for a missing
  exchange even when the broker's detach arrives after its attach. RabbitMQ refuses such a link with an attach that has
  no target and then a detach. RabbitMQ.AMQP.Client 1.4.1 completed the open on the attach, so on some networks (about
  3 in 10 on a Windows desktop with Docker Desktop, not measured here) the
  publisher was created and the first publish failed instead. `CreateAsync` now sends one management request on the
  same connection after the open (information on a queue named `princz-outbox-link-check`, usually answered "not
  found") and then reads the link's state through the client's private `_senderLink` field (a test pins the field). This
  adds one round trip at create. Reproduced on Linux by passing the broker's bytes on 16 at a time, one chunk per
  millisecond: 20 of 20 creates succeeded before the fix, 0 after. Test:
  `Create_ForAMissingExchange_Throws_WhenTheBrokersDetachArrivesAfterItsAttach`.

- Packaging (0.1.1):
  - Sibling dependencies are exact: each Princz.Outbox.* package now depends on the other Princz.Outbox.* packages at
    exactly its own version (`[0.1.1]`), not `>= 0.1.0`. The packages share internals, so a mixed-version install used
    to restore and then fail at run time (MissingMethodException). NuGet now refuses it at restore. Upgrade all
    Princz.Outbox.* packages together.
  - NuGet metadata: every package has a description, the author "Tamás Princz", a packed README (Zstd, MemoryPack and
    MessagePack use their own README; the others use the repository README), and a symbol package (.snupkg). In 0.1.0,
    Compression.Zstd, Serialization.MemoryPack and Serialization.MessagePack showed "Package Description" and the
    package id as author. Not done: a license for those three packages (the other eleven declare
    MIT), a LICENSE file, and `RepositoryUrl`.
  - Dependency: Microsoft.Extensions.ObjectPool goes from 11.0.0 to 10.0.0, the line the other Microsoft.Extensions
    packages use. No 11-only API was used. Affects Princz.Outbox, Persistence.Npgsql and Compression.Zstd.
  - `ci/pack-release.sh` fails the release pack when a packed Princz.Outbox.* dependency is not exactly the release
    version. `Princz.Outbox.Benchmark` is no longer packable.

- Tests: the Npgsql inbox warm-delivery allocation test runs again. It measures in a child process with tiered
  compilation off: median 1,288 B per delivery (begin, commit, dispose; shared Linux VM, Npgsql 10.0.3, .NET 10,
  2026-12-02; 416 B in 3 of 13 runs), bound 1,600 B. The "about 1,580 B" figure in the 0.1.0 notes was measured in the
  test host and was not guarded.
- Tests: `InboxProcessor` is now covered for `inbox.handler_duration` on success, throw and cancellation (none for a
  duplicate), and for cancellation during the handler (the exception propagates, the enlisted write and the marker roll
  back, the redelivery runs).

- Docs: `OutboxOptions.PublishParallelism` and `OutboxOptions.BatchPublish` now state that a broker stall gives up to
  `PublishParallelism` duplicates, or twice that when the batch had a confirmed publish and retries were charged. The
  batch path was measured once, before the option existed: run #6 of 2026-11-12 on `6e237ce` (GitHub-hosted, 2 vCPU,
  Intel Xeon 6975P-C) gave 32, 32, 32, 32 and 16 at parallelism 16 and 100 to 128 at 64. The comparison with the
  per-message path is owed.
- Docs: `OutboxSchema.ChurnFillFactorSql` now gives the 2026-11-12 quiet-KVM figures (2 vCPU EPYC 9645, Linux 6.12) and
  its scope: it helps only rows the save updates (MarkProcessed, DeleteInline's marked rows, retries), not
  DeleteMessage, and is untested on a partitioned parent.
- Docs: options.md's "Direct RabbitMQ binary default" describes the shipped format (plain MessagePack or an
  Lz4BlockArray extension, format and compression from `content_format` and `content_encoding`, the publisher's
  `Serializer` only for custom formats 1000 and above). The benchmark rule has a page of its own
  (`docs/performance/benchmark-rules.md`), in place of the earlier rules file deleted in `c685dd8`. Tracker and decision
  documents that existed only on branches are archived under `docs/archive/`, and `docs/2026-11-26-feature-gaps-and-interop.md`,
  which these notes cite, is on main.

- Samples: `Billing:CommitWithInsert` (default false) sets `OutboxOptions.CommitWithInsert` on the billing service's
  capture, for the sample-apps benchmark's CommitWithInsert arm. It works with `Billing:WriterMode` Array or Batch only:
  with Copy, Billing.Service stops at startup with an InvalidOperationException.
- Samples: `Samples:PooledDbContextFactory` (default false) registers Orders.Api's and Shipping.Consumer's contexts with
  `AddPooledDbContextFactory` instead of `AddDbContextFactory`.
- Samples: Orders.Worker's completion mode comes from `Worker:Completion`. If the key is absent, empty or `Default`, the
  worker uses the library default. The worker's appsettings.json keeps `MarkProcessed`, which smoke.sh and the
  sample-apps benchmark's `published` stage need. (Corrected 2026-12-16: this entry named `DeleteMessage`, the default of
  0.1.0. The default is `MarkProcessed` since 0.1.1, see the first entry of this section.)
- Samples: `samples/README.md` has a Switches table covering `SAMPLE_FAULT_INJECTION`, `SAMPLE_TELEMETRY_RAW` and the
  keys above.

- Benchmarks only: the ProtoPromise run guide and evaluation are in the repository
  (`docs/performance/protopromise-benchmarks-guide.md`, `protopromise-evaluation-2026-11-22.md`; until now only on the
  branch `protopromise-quiet-run`, while `ci/micro-measure.sh` and the micro README pointed at the guide). The guide has
  a short path for the Windows desktop: the interleaved pass in time-only mode, instruction counts through ETW, and the
  Ultra profiler (4.4.1) on the interleaved runner for the functions and code versions behind a difference.
  No library or benchmark code changed.
- Benchmarks only: the ProtoPromise desktop runs of 2026-12-02 (Ryzen 9 9900X, Windows 11) are in
  `docs/performance/data/protopromise/desktop-2026-12-02/`: run 1 the interleaved pass (time only, three launches), run
  2 BenchmarkDotNet with ETW instruction, cycle and branch-miss counts (three rounds), run 3 ten BenchmarkDotNet rounds,
  and the failed Ultra run 4. `benchmarks/protopromise-desktop.sh` runs them from one start.
  [protopromise-results-2026-12-02.md](protopromise-results-2026-12-02.md) gathers every P01 to P06 result across the
  Linux VMs and the desktop with decisions D1 to D9. Linux decides questions of time. Not in `protopromise-all-runs.csv`;
  the 2026-12-02 runs are only in the raw folder.
- Benchmarks only: ProtoPromise items `P02_PhaseDeadline` (3.1 to 8.9 times slower on every host) and
  `P05_InboxDelivery` (10 to 28% slower on the desktop, no gain at one delivery on Linux) are removed, by decisions D2 and
  D5 of the results page, with their `micro.py` entries and P05 from the desktop Ultra loop. The four ProtoPromise items
  left (P01, P03, P04, P06) are 72 cases per round.
- Benchmarks only, not measured: the publishers lane has the D4 pair `RabbitMQ.Client-confirmed-layers-p16` and
  `RabbitMQ.Client-confirmed-promise-p16`. Both send every message through a copy of the RabbitMQ publisher's slow path
  (publisher layer, then confirmed-channel layer with the library's `SemaphoreSlim` send lock) over the real
  `OutboxDispatcher`, the raw rows' connection, queue and consumer, 4 channels and 16 in flight. `-layers` writes the two
  layers as pooled async `ValueTask` (the control); `-promise` as async `Promise` with
  `Promise.Config.AsyncFlowExecutionContextEnabled` on, handed out through `AsValueTask()`. The shipped publisher's
  synchronous fast path is in neither row; `-raw-p16` stays the reference. ProtoPromise is now also referenced from
  `benchmarks/Outbox.Comparisons`, so decision D9's removal of ProtoPromise covers that project too. Smoke-run once on a
  shared VM. D4 is reopened pending the Linux run.
- Benchmarks only (docs), 2026-12-02: the ProtoPromise results page, its chart page and the desktop handover state P06's
  contended figures per acquire (a P06 operation with 15 waiters is a queue of 16 acquires: about 34 ns saved per send,
  not about 550 ns; about 83 B per acquire, not 1,321 B per send). D1 now quotes N26 `Hold=Yield`. The Linux
  uncontended 0.69 is labelled as a three-round vm3 figure. D3, D4, D6, D7 and D8 assume that
  production runs mostly on Linux (D4 reopened for a Linux end-to-end run). No code changed. The private chart page
  still shows the old figures until it is republished from the updated `.html`.
- Harnesses, not measured on a quiet host (smoke runs on a shared VM only prove they start):
  - Decision gates (`benchmarks/Outbox.Gates`): O3-complete and O3-endtoend now require the default completion mode,
    DeleteMessage: `Princz-delete` past `Wolverine` and `PrinczDispatcher-p16-delete` past `Wolverine-native-pass`, all
    four cells (512 B and 8 KiB, batch 1 and 100). The MarkProcessed rows (`Princz` complete, `PrinczDispatcher-p16`)
    stay in the report as supporting checks. O1 gains a supporting check: `Princz-deleteinline` against `Princz-delete`
    at 8 KiB. On the quiet KVM host's figures of 2026-11-12 (delete ahead of Wolverine in 7 of 10 rounds at 512 B x 100,
    the check needs 9) O3-complete is likely not met. (Corrected 2026-12-27: this describes
    the state before the default changed back. Since 0.1.1 the default is `MarkProcessed`, and the required checks judge
    the `MarkProcessed` rows, see the first entry of this section.)
  - Comparisons: new end-to-end row `PrinczDispatcher-p16-delete`, which carries every shipped default
    (PublishParallelism 16, four channels, message by message, DeleteMessage). The CI broker lane gains one row.
    (Corrected 2026-12-27: the shipped default is `MarkProcessed`.)
  - Comparisons: `OUTBOX_COMPARISON_STORAGE_PAYLOADS` sets the read/complete lanes' payload sizes (default 512,8192; 1 to
    4,194,304 bytes each), recorded in `environment.json`.
  - Comparisons: new inbox row `Princz-ef-repository` (the EF Core integration's inbox, `AddInboxServices<OutboxDbContext>`;
    like `Princz-repository`, one context for the whole run).
  - Comparisons: the publishers lane refuses a selection in which another RabbitMQ or MassTransit row would run after
    `RabbitMQ.Client-confirmed-promise-p16`, because ProtoPromise's flowing switch is process-wide and one-way.
  - Stall arm (`benchmarks/Outbox.Gates`, B9): `--stall batch`. One claimed batch hangs from its first publish until
    `--stall-ms` or its publish limit, while the other lanes publish. New flags: `--concurrent-batches` (default 4),
    `--publish-timeout` (seconds, default the library's 30 s) and `--completion mark|delete|inline` (default mark).
    Every mode's JSON now reports `publisherOutages`, `messagesRetried` and the worker's backoff time (`backoffMs`,
    `backoffs`). Batch mode also reports, per stall, the time to the first confirm of another batch and of a message
    scheduled after the stall started, and the age of messages scheduled during a stall. Batch mode's `stalledShare` is
    the hang (the shorter of `--stall-ms` and `--publish-timeout`) over the cycle of `--stall-ms` plus `--every`
    publishes at `--rate`.
  - E4 (`e4-delete-on-complete`) has arms `lib-mark`, `lib-delete` and `lib-inline` on the library's
    `NpgsqlPooledOutboxStore`, registered with `AddOutboxCompletion(MarkProcessed | DeleteMessage | DeleteInline)`. The
    prototype arms `update` and `delete` keep their meaning.
  - E5, E2 and E3 take `--completion mark|delete|inline` in place of the pinned `MarkProcessed`. The default stays
    `mark`, so earlier commands measure the same.
  - `N09_JsonWriterSlot` has two more arms, `ControlAlternating` (one writer pool per serializer instance, as before
    N09) and `ThreadSlotAlternating` (the shipped per-thread slot). Each operation serializes once with each of two
    serializer instances (default and Web options) on one thread, so every call switches instance. `micro.py` judges
    `ThreadSlotAlternating` against `ControlAlternating`: a class may now have a second control `Control<Suffix>`, and candidates named `…<Suffix>` are judged against it. One Dry invocation on a 4-core Xeon VM
    (vm3) allocated 272 B per operation for the slot arm against 0 B for the pool arm: a lead, not a result.
    `counters.py` does not know the second control yet.
  - `N26_RabbitMqSendLock` has a `Hold=Try` case for the `TrySend` fast path: `AsyncExclusiveLock.TryAcquire`,
    `SemaphoreSlim.Wait(0, CancellationToken.None)` and `OwnSendLock.TryAcquire`, each with its release, falling back to
    the async acquire only when the try fails (27 cases). The class header no longer names plan item K3.
  - New `N27_SignalDuringRelayedDrain` measures what `OutboxNotifier.SignalNewMessages` costs at
    1, 4 and 16 producer threads (1,024 signals each per operation). `Control` and `ControlAgain` use a notifier left
    pending, as it stayed for a whole drain before the wake relay. `Relayed` adds a running `OutboxWakeRelay` attached
    to a sink that takes each wake at once. `micro.py` lists it as informational and contended (`Threads`).
  - `micro.py`: items shipped in 0.1.0 are now "applied" (M11, M14, M15, M17, M23, N02 to N09, N11 to N21, N23, N25),
    so the report says keep or revert, not apply. M03, M12, M13 and M16 are "left out". N22 is "informational". The
    arms the library does not have (M15 `ValueRows`, M23 `IdPerRow`, N23 `WhenAny`) are judged as follow-ups. N26 stays
    informational, with the reason that D1 shipped `SemaphoreSlim`. The README and the report header point to `ITEMS`
    instead of the removed `micro-optimization-audit.md`.
  - CodecComparison: the arms measure what their names say (review row 23). Every `-lz4` arm compresses at every size
    (`lz4MinBytes: 0`). From 21d0b89 until this fix, `contractless-lz4-pooled` measured plain MessagePack, and the
    512-character `-lz4` cells were plain, so earlier numbers for those arms are not comparable. New arms:
    `rabbitmq-default` (the library default) and `rabbitmq-lz4` (`useLz4` with the 1024 threshold). Each run checks and
    records the encoding it wrote, and broker mode publishes and verifies the real `content_encoding`.

# 0.1.0 (2026-12-02)

First version on nuget.org. Versions restart at 0.1.0; none of the [1.2.0 previews](release-notes-previews.md) was
published there. Packages are published by the manual "Publish to nuget.org" workflow; the "Publish tested packages" workflow, its GitLab feed push
and the `OUTBOX_FEED_URL` and `OUTBOX_FEED_CREDENTIALS` secrets are removed.

- CI: GitHub Actions runs again, beside Latchkey (the `.latchkey/workflows/` files stay). Standard `ubuntu-24.04`
  runners only, since a GitHub Pro account has no larger runners:
  - `tests.yml` builds, runs the suite on both layouts and on the MassTransit floor, and packs all fourteen `.nupkg`
    (`ci/pack.sh`, preview version `…g<sha>.gh<run>.a<attempt>`, artifact `packages`, 7 days). `paths:` skips it on
    pull requests that touch no code; a new push cancels the pull request's older run.
  - `benchmarks-dry.yml` runs every benchmark once when the benchmarks, `Directory.Packages.props` or the workflow change.
  - `publish-nuget.yml` (by hand, on `main`, with a version) tests, packs with `ci/pack-release.sh`, pushes to nuget.org
    with trusted publishing (`NuGet/login`, no stored API key) and tags `v<version>`. It needs a nuget.org trusted
    publishing policy for `publish-nuget.yml` with the environment `release`, and the `release` secret `NUGET_USER`.
  - GitHub Actions is the CI for pull requests. The measurement workflows under `.latchkey/workflows/` (benchmarks,
    gates, micro, counters, samples) do not run while the Latchkey workspace cannot run jobs.
  - `InboxProcessingTests.NpgsqlRepository_WarmDelivery_StaysUnderItsAllocationBound` is skipped: on GitHub's runners,
    and when run alone, its 2 s warm-up did not always reach Npgsql's optimized code (1,864 B against the 1,800 B bound;
    under the bound in a full local run). The 1,580 B figure below stands as measured; nothing guards it until the test
    runs again in a full Release run. (2026-12-02: the test runs again, measured in a child process; see 0.1.1,
    Tests.)

- Changed (default) since 1.2.0-preview.1, recorded 2026-12-02 (it shipped in 0.1.0 without a note): in `21d0b89`
  (2026-11-09) `AddRabbitMqOutboxSerializer()` and `MessagePackOutboxSerializer.CreateRabbitMqDefault()` write plain
  MessagePack by default. Before (`66d16f7`, `a35dedb`) they wrote MessagePack/LZ4 (`useLz4 = true`). LZ4 is used only
  with `useLz4: true`, and then only for bodies of at least `lz4MinBytes` serialized bytes (default 1024). The 1024-byte
  threshold has not been measured. The earlier evidence is mixed: 8 KB high-entropy, plain 3,207
  against LZ4 2,438 msg/s (results-2026-11-04.md:72), and 5,113 against 4,553 msg/s with overlapping ranges
  (rabbitmq-codecs-streaming-2026-11-05.md:40-41, random base64); 8 KB repeated text, LZ4 5,309 against plain 4,003
  msg/s (results-2026-11-04.md:70). Rows written with LZ4 still decode: `content_encoding` selects the decoder.
- Changed (default): `OutboxCompletion.DeleteMessage` is the default completion. The dispatcher's save deletes each
  published message (both tables under Split) instead of setting `processed_on_utc`, in the same commit and with the same
  count check. This applies to `AddNpgsqlOutboxServices`, `AddOutboxServices<T>` and a store built by hand. The enum's
  numbers are unchanged (`MarkProcessed` 0, `DeleteMessage` 1, `DeleteInline` 2). To keep the old behaviour:
  `services.AddOutboxCompletion(OutboxCompletion.MarkProcessed);` (or `Completion = OutboxCompletion.MarkProcessed` on a
  store you build).

  Evidence: complete at 512 B x 100 on one quiet Linux host, median of 10 rounds: delete 1.067 ms, Wolverine 1.222 ms,
  MarkProcessed 1.823 ms (experiments-2026-11-12-pr10.md, A1; delete was ahead of Wolverine in 7 of 10 rounds, which that
  write-up calls level). E12 under SingleTable: 38% to 47% less WAL per message at 256 B to 4 KiB and the mixed profile,
  about 7% more at 64 KiB (experiments-2026-11-10-e12.md). On the Windows workstation run of 2026-11-27 (complete,
  512 B x 100, six runs) mark-processed reached 0.82 to 0.95 of Wolverine's throughput in 6 of 6 runs and delete 0.96 to
  1.13, ahead in 5 of 6: a lead on that host, not a verdict.

  Cost: no history of published messages (read published counts from the `outbox.messages_*` counters), and
  `OutboxOptions.ProcessedRetentionDuration` deletes nothing; with partitioning it still sets when a partition may be
  dropped. At 8 KB payloads the delete was 1.5x slower than MarkProcessed (2.635 against 1.765 ms, pr10), because it also
  removes the TOAST chunks. `DeleteInline` is meant to address that and has no numbers. Retries, dead letters, replay,
  retention of dead letters and inbox rows, and inbox deduplication are unchanged.

  Still missing: the quiet-host run of gate O1 in `benchmarks/Outbox.Gates/gates.py` and
  numbers for `DeleteInline`. Comparison rows, gates, experiments and `Princz.Outbox.Benchmark` classes that measured
  the old default under a name that implies it (`Princz`, `PrinczDispatcher-*` without `delete`,
  `QueryAndMarkProcessedOutboxBatchBenchmark`, the experiment arms) pin `MarkProcessed`, so their cells and
  base-against-head comparisons keep their meaning. `samples/Orders.Worker` pins it too (it shows processed history and
  retention); `samples/Billing.Service` takes the default. Tests: the registration tests check the default through both
  registrations, on a store built by hand, and with `AddOutboxCompletion(MarkProcessed)` and `DeleteInline`; new
  `RetentionTests.DefaultCompletion_LeavesNothingProcessed_AndRetentionStillPurgesDeadLetters`. Tests that run the
  default end to end (inbox end to end, bring-your-own context, two dispatchers, overlapping batches, the dispatch data
  source) assert the rows are gone; tests that read each row's outcome back (publisher dispatch, worker, chained reads,
  FIFO order, processed retention) ask for `MarkProcessed`.
- Changed (AMQP 1.0, N25), measured as a micro benchmark only, on a Windows workstation on 2026-11-27 ([results of
  2026-11-27](unmeasured-items-results-2026-11-27.md), section 4.4; times only, a lead on that host): the publisher no
  longer takes a DotNext `AsyncReaderWriterLock` around every send. A send counts itself in with an interlocked increment
  and reads a gate flag, as the AMQP 0.9.1 publisher does (`TryEnter`, `Leave`); only `PublishAloneAsync` closes the gate
  and waits for the sends in flight to end. The package no longer depends on DotNext.Threading. `N25_Amqp10SendGate`, gate alone and no send: 0.262 times the lock's time at
  1 thread, 0.177 at 2, 0.093 at 4 and 0.091 at 8, in 10 of 10 rounds, 0 B allocated in both arms. The end-to-end effect
  has not been measured: a send waits for a broker round trip, against tens of nanoseconds for the gate. The guarantees are
  kept: a message alone overlaps no other send and no other message alone, sends that arrive meanwhile wait for it and
  report `NotSent` at their deadline, disposal refuses new sends, waits for every send counted in and then closes the
  links, and sends held back at disposal report the disposed outage. One difference: messages alone and the sends held
  back behind them are no longer served in arrival order once it ends; whoever gets the gate first goes next. The send path
  allocates as before (a test with a send that completes at once, in a cloud container: 720 B per message before and
  after, on both paths; a message alone that has to wait allocates its wake-up signals). New tests without a broker: `RabbitMqAmqp10SendGateTests`.
- Docs: the guide's "Choosing how to publish to MassTransit consumers" compares `MassTransitOutboxPublisher` with the direct
  RabbitMQ publisher and its MassTransit envelope, with the publishers-lane numbers of 2026-11-27 (allocation per message 26x
  to 457x, throughput a lead), a decision table and two charts drawn by `charts/make_choice_charts.py`.
- Fixed (worker, review of E2 on 2026-12-02), before the first release:
  - With more than one lane, a drain never ended under commits that did not pause: a lane that came back partial took the
    waiting wake and read again, every time, so the worker recorded one drain for any amount of traffic (a probe: 1 drain
    for 300 rows with 2 and 4 lanes, 300 with one lane) and the drain's 32-bit totals grew without bound. Now a lane takes a
    waiting wake in place while an older batch still runs (a hung or slow one, so the drain cannot end anyway), otherwise at
    most 32 times per drain; then it ends, the drain with it, and the wake goes back to the worker.
  - A drain stops reading after 2^30 rows and hands back to the worker, with one lane too: a backlog that never empties
    kept one drain running on `main` as well (`OutboxPipeline.DrainRowLimit`, internal).
  - A wake that finds one already waiting no longer wakes the drain's coordinator.
  - The wake grace runs on the `TimeProvider` the pipeline now takes as an optional constructor argument (the registered
    one, else the system's). The two-argument constructor stays as an overload, so callers compiled against it still
    bind. `WakesCloseTogetherDuringAHang_ShareARead` drives that clock: with 20 ms delays it failed
    10 of 10 times once the gap was 31 ms, which is what a 20 ms delay becomes at Windows' 15.6 ms timer tick.
  - A notifier whose wait failed left the worker waiting on its poll until the host stopped, with any number of lanes;
    the poll and the relay now end with the worker, which then fails with the notifier's exception.
  - Smaller: the full-read check and its fan-out request share one lock; no lane starts a batch after a host stop; a grace
    wait below 1 ms is rounded up; `OutboxPipeline` is `IDisposable` and releases its idle drain's timer.
  - A full read while every slot was taken lost its fan-out. With two lanes and a batch size of two, a lane holding a
    partial batch, three rows committed with one wake, and the other lane's full batch hanging, the last row waited for
    the next wake, the poll or the hang. The request now waits for the first slot to free. It is dropped once a partial
    read that started after it comes back, since that read found nothing left (a batch the last save claimed does not
    count: it was read earlier).
  - Full batches of unknown types stop the fan-out only for the drain that read them. The flag used to outlive the
    drain, so after another process took those rows (a rolling deploy), the next drain's hung batch left free slots idle.
    Within a drain the bound on repeated reads of such rows is unchanged.
  - Tests: `AFullReadWhileEveryLaneIsBusy_FillsTheFirstSlotToFree` and
    `UnknownTypesInOneDrain_DoNotStopTheNextDrainsFanOut`. Both time out on the previous code.
    `ARowCommittedWhileOneLaneHangs_IsClaimedByAnIdleLane` still sees 3 reads, not 4. Not measured: a kept request
    still costs one read that comes back empty when the full batch took exactly the last rows and no partial read
    started after it (stall arm).

  Not measured for time: the stall arm has not been rerun on this change. Tests
  (`OutboxDrainAndMetricsTests`): `SteadyCommits_EndTheDrainRegularly`, `ABacklogBeyondTheRowLimit_IsDrainedInSeveralDrains`,
  `ANotifierFailure_EndsTheWorker`, `AnErrorWhileAnotherLaneHangs_StopsReads_AndTheWaitingWakeIsServedAfterwards`,
  `AfterAStop_NoLaneReadsAgain` (a guard: it passes on the previous code too).
- Changed (NATS publisher), measured: a stored message's PubAck is read by `NatsPubAckReader`, which answers with one shared
  instance; every other reply still goes through the client's serializer. Publisher alone against NATS 2.15.3 in Docker,
  1,000,000 messages: 1,894 to 1,717 B per message at 512 B, 2,131-2,169 to 1,982-1,988 B at 8 KiB. Of the 4.7 KB per
  message that the comparison rows of 2026-11-27 showed, about 2.4 to 2.7 KB and the payload copy are the harness's
  consumer; of the publisher's rest, about 1.3 KB is the client's `RequestAsync` machinery and 95 B the row id header
  string (AllocationSampled events with stacks, 18,471 samples). A reply reads as stored only when the client's serializer
  would accept it too: a `duplicate` that is not true or false, a `domain` that is not a string or null, or anything after
  the object sends it to that serializer, which rejects it (before, `"duplicate":"yes"` read as stored, so the row counted
  as published). Not measured again: the checks run only on fields a stored reply carries.
- Changed (ids, M18): `OutboxMessageIds.GetUnixMilliseconds` now carries `[SkipLocalsInit]`. `Unsafe.SkipInit` alone did not
  stop the prologue from zeroing the buffer (JIT output before: `vxorps` and a 32-byte `vmovdqu`; after: only the span's
  reference is cleared), so the micro runs before 2026-12-02 did not measure the library's code for M18. No time is
  claimed: the 2026-11-27 run put the benchmark's own SkipInit arm 0.3% ahead.
- Benchmarks (micro workflow), not measured on CI yet: the job runs on the `large` runner (8 vCPU) instead of `small`
  (2 vCPU), with 8 warm-up and 16 measured iterations of 200 ms instead of 6 and 12 of 250 ms (six rounds fit Latchkey's
  180-minute limit on a job, ten no longer do). This changes the default before the comparison that the methodology review's fix 11 asked
  for (the entry on `MICRO_WARMUP`, `MICRO_ITERATIONS` and `MICRO_ITERATION_TIME` below); that comparison is still pending. P04 and N25's `Threads=2` case need three or more cores. Beside the rounds, the archived Latchkey job (`ci/micro-interleaved.sh`, its own `large` runner) ran every micro class through the counter runner, every arm of a
  case in one process in shuffled blocks, so a process's speed mode, which the 2026-11-22 noise investigation found
  neither pinning, more launches nor `DOTNET_TieredPGO=0` removes, falls on every arm alike. The runner gained
  `--time-only` for hosts without a CPU PMU (every Latchkey runner) and handles every return type the micro classes use;
  `counters.py` gained a time verdict against the threshold and the A/A arm, and its tests (`test_counters.py`). A
  `counters.yml` workflow defined a PMU probe for the `xlarge` runner and was retired with the move to GitHub Actions. Run
  timing and PMU probes on a benchmark host of your own. Checked in a 4-vCPU cloud container: the time-only pass runs all 61 items; on P06 its A/A arm read 1.002 and 1.003 and
  `ProtoPromiseAsyncLock` 0.57 to 0.58, ahead in every block.
  Since then (not run on Latchkey yet): the pass opens the runner's counters once before using them and times alone when that fails (a visible PMU can still refuse `perf_event_open`); a failed case or launch now fails the job after the CSVs, logs and report are kept, and `counters.py report` exits 1 on CSVs with no row.
  `docs/performance/data/protopromise/build.py` labels an EPYC row faster or slower only when nine of ten rounds agree (P04 `InFlight=16` `AsyncPromise`, 8 of 10, is no longer "faster", as the source says), and writes `protopromise-runs.csv` beside its output, refusing an output of that name.
- Changed (worker, E2): a hung publish no longer holds back the rest of the outbox. With `ConcurrentBatches` above 1:
  - each lane holds a slot only until it ends, not until the whole drain ends;
  - a read that comes back full fills the free slots at once, before its batch publishes (before: after its save), except
    after full batches that made no progress (rows of types this process cannot publish), until a batch makes progress
    again, so such rows are not read in a loop;
  - wakes that arrive during a drain reach it through one relay loop that reads the notifier. The next lane that comes
    back partial reads once more for it; if none does within 50 ms, a free slot serves it. The grace keeps commits close
    together in one read, as when the worker waited for the whole drain. A drain still ends when no lane runs, and a wake
    it has not served goes back to the worker, so drains are counted and logged as before.

  Before, the worker read the notifier again only after the whole drain had ended, and a drain started its other lanes
  only after its first batch had saved, so one hung batch held back every other row for up to `PublishBatchTimeout`.
  Measured with `Outbox.Gates stall` (2 s stall, `ConcurrentBatches` 4, batch 100) in a 2-vCPU cloud container, against
  `88d7bf1`: `--stall first`, wake to the first other batch confirmed, median of 5: 2,012 ms before, 6.2 ms after.
  `--stall every --rate 2500 --every 10000`, batches without a stall, two runs each: p50 121 to 124 ms before, 10 ms after;
  p99 1,973 to 1,974 ms before, 64 ms after; fresh reads per second 205 to 210 before, 298 to 300 after. Capacity without a
  stall, three alternating pairs: ratios 0.95, 1.07 and 1.04, no consistent difference on that host (a version without the
  grace read 4.5 times as often and lost about 7%). The lane limit is unchanged: a hung batch keeps its slot.
  `ConcurrentBatches` 1, `OutboxPipeline.DrainAsync` without a relay and the public `OutboxPipeline.DispatchAsync` keep
  their behaviour. A warm wake stays within `OutboxWorkerAllocationTests`' budget: the relay and the drain wait on reused
  value-task sources and the grace on one reused timer. A busy wake with more than one lane makes fewer reads in that test
  (its lanes no longer each read an empty batch after the backlog is gone), so its expected count changes.
  `OutboxDrainAndMetricsTests.ARowCommittedWhileOneLaneHangs_IsNotClaimedUntilTheHangEnds` becomes `..._IsClaimedByAnIdleLane`;
  new: `AWakeDuringAHungFirstRead_StartsAnotherLane`, `AFullFirstBatchThatHangs_DoesNotHoldBackTheRestOfTheBacklog`,
  `FullBatchesOfUnknownTypes_AreNotReadInALoop`, `WakesCloseTogetherDuringAHang_ShareARead`,
  `AWakeWhileEveryLaneIsBusy_IsServedWhenALaneFrees`.

Changes for integrating the library into an existing service. Not measured: none of these is on a hot path.

- New (EF writers): `services.AddOutboxWriter(o => { o.Serializer = ...; o.AddType<T>(id); })` registers the serializer, the
  type ids (through `MessageTypeHelper`, at once: the same pair again is a no-op, a conflicting id throws at startup) and one
  `OutboxSaveChangesInterceptor` built from the registered `TimeProvider`, `OutboxOptions` id checks and `IOutboxNotifier`.
  `DbContextOptionsBuilder.UseOutbox(serviceProvider)` attaches it. An explicit serializer must agree with the DI registration,
  and writer-only hosts validate the ID options when resolving the interceptor. `samples/Orders.Api` uses both helpers.
- New (inbox): claim the dedup marker on a transaction the caller owns, for handlers that already run in a unit of work of
  their own: `DbContext.TryClaimInboxAsync(messageId, consumerId, ct)` (EF, on the context's current transaction; throws
  without one) and `NpgsqlInbox.TryClaimAsync(connection, transaction, messageId, consumerId, ct)`. A new marker commits with
  the business writes, while an existing marker returns false. A rollback releases a new claim. An empty ID or mismatched
  connection and transaction is rejected before SQL runs. The provider-specific APIs live in the persistence packages.
- Changed (packaging): `Princz.Outbox.Transport.MassTransit` depends on MassTransit `[8.3.6, 9.0.0)`. This floor uses the
  RabbitMQ.Client 7 API shared by the tests and allows a host on MassTransit 8.5.9 to keep its existing package versions.
  CI tests the floor separately from the default 8.5.12 lane.
- New (CI): The manually dispatched `packages` workflow uploads fourteen preview packages from the selected ref without
  feed credentials. `publish-packages` publishes from `main` after the tests pass on both layouts and the MassTransit floor
  passes. Set the secrets `OUTBOX_FEED_URL` to the GitLab project NuGet v3 index and `OUTBOX_FEED_CREDENTIALS` to
  `Username=...;Password=...` using credentials with permission to publish to that feed. Each CI build uses
  `<base>-preview.<commit count>.g<short sha>.r<hex run id>.a<attempt>`.
- Docs: README "Install" (feed, `nuget.config` with source mapping for the feed and nuget.org, NU1100 when only one source
  is mapped); guide: excluding `IOutboxEvent` and `IOutboxCorrelated` from MassTransit's publish topology (also in
  `samples/Billing.Service`), the interceptor under `EnableRetryOnFailure`, and "Claiming on your own transaction".
- Docs: links and comments that pointed at removed documents are reworded or unlinked; `.gitignore` ignores `graphify-out/`
  as a whole.

# Earlier previews

The notes on the unpublished previews 1.2.0-preview.1 and 1.2.0-preview.2 are in
[Release notes of the 1.2.0 previews](release-notes-previews.md).
