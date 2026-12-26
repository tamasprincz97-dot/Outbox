# Unreleased

Changes after 0.2.0.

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
  overloads without a context cannot check this. The first call on a context now runs its `OnConfiguring`, so set a tenant or
  a connection before it. Unit tests that call the method need a context with a database provider and the interceptor. The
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
  under 100 ms in 1 of 5 runs each, and 16 savers in 4 of 5. See the guide, "How many saves at once".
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
  batches, instead of 1, 2, 4, 8, 16 and then 30, so dispatch resumes at most about 5 seconds after the broker is back.
  The pause after a worker error still grows to 30 seconds, and the health check limits are unchanged. The warning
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
  reports a type without a route this way too. New: `OutboxPublishResult.DestinationMissing` and
  `OutboxPublishResult.MissingDestination(error)`, set by the RabbitMQ (0.9.1 and 1.0), Confluent Kafka, Dekaf and NATS
  publishers only when they have more than one destination; the counter `outbox.messages_deferred`, whose rows are not in
  `outbox.messages_retried`; and `OutboxDispatchResult.Retried`, which now includes deferred rows. A missing destination
  that was reported as plain `Unavailable` before is reported with `DestinationMissing` now, so it is still charged
  beside a published message. Limits: a deferred row waits up to fifteen minutes after its cause is gone and is not in
  `outbox.oldest_pending_age` meanwhile; each fresh batch that defers missing destinations still counts as an outage in
  `outbox.publisher_outages` and is followed by a one-second pause, but it does not spare the retry lane, so with several
  destinations an outage that the transport reports as a missing destination spends the retries of due rows; in a rolling deploy, a row of a new type that an old process reads a second time is
  late by at least a minute, and each time an old process takes it again when due by as long again as it has waited, at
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
  30 s (margin for rollback, driver cancellation and the first publisher build), 155 s at the defaults; the owner
  kept this over a shorter limit (O1, decided 2026-12-08). In a process that runs no worker all three report `Healthy`.
  The defaults are chosen, not measured. See the [guide](../guide.md#health-checks). Tests: `OutboxHealthCheckTests`,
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
  repository has no LICENSE file (owner's decision, 2026-12-08).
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
  its DotNext arms (N25, N26, P06). This reverses owner decision K3 (keep the DotNext lock, 2026-11-27; owner go for D1
  on 2026-12-02); object here if K3 should stand. Evidence is micro benchmarks only, on the Windows desktop unless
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
  `RabbitMQ.Client-confirmed-raw-p16` on a quiet Linux host (measurement plan B15). N26 has a third arm for that run,
  `Own` (option C, `OwnSendLock` in the benchmark project only: one interlocked operation per uncontended acquire and
  release, pooled waiters, no allocation with waiters). If `SemaphoreSlim`'s bytes per contended acquire (about 376 B in
  N26 `Hold=Yield`) show up in the lane's bytes per message beyond the A/A spread, option C is the candidate.
- Behaviour change (Kafka, Confluent publisher): `KafkaOutboxPublisher` now sets `linger.ms=0` when the caller's
  `ProducerConfig` sets neither `linger.ms` nor its alias `queue.buffering.max.ms`. librdkafka's own default is 5 ms,
  which held every send for 5 ms. At batch 1 that capped the publisher at about 64 msg/s (options.md, Dekaf comparison,
  workstation, 2026-11-27). On the shared VM, linger 0 gave about 8.8k msg/s against 2.2k msg/s with 5 ms
  (session-handoff-2026-12-02.md:132; a lead, not a gate). To keep the old behaviour, set `LingerMs = 5`. The isolated
  retry publisher is built from the same settings and gets 0 ms too. Tests: `Linger_DefaultsToZero_WhenTheCallerSetNeitherName`
  and `Linger_KeepsTheCallersValue_UnderEitherName` in `KafkaOutboxPublisherTests`. Made before the measurement, which
  the owner may prefer to wait for (open-changes O2; the change is commit `53766ab` alone). The run against the new
  default is owed (measurement plan A9).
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
  3 in 10 on the owner's Windows desktop with Docker Desktop, from earlier investigation notes, not measured here) the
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
    package id as author. Not done, owner decisions: a license for those three packages (the other eleven declare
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
  per-message path is owed (measurement plan A3).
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
  Linux VMs and the desktop with decisions D1 to D9. The owner answered D6 the same day: production runs mostly on
  Linux, so Linux decides questions of time (`1315831`). Not in `protopromise-all-runs.csv`; the 2026-12-02 runs are only
  in the raw folder.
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
  shared VM. D4 is reopened pending the Linux run (measurement plan B16).
- Benchmarks only (docs), 2026-12-02: the ProtoPromise results page, its chart page and the desktop handover state P06's
  contended figures per acquire (a P06 operation with 15 waiters is a queue of 16 acquires: about 34 ns saved per send,
  not about 550 ns; about 83 B per acquire, not 1,321 B per send). D1 now quotes N26 `Hold=Yield`. The Linux
  uncontended 0.69 is labelled as a three-round vm3 figure. D3, D4, D6, D7 and D8 follow the owner's answer that
  production runs mostly on Linux (D4 reopened for a Linux end-to-end run). No code changed. The private chart page
  still shows the old figures until it is republished from the updated `.html`.
- Harnesses, not measured on a quiet host (smoke runs on a shared VM only prove they start):
  - Decision gates (`benchmarks/Outbox.Gates`): O3-complete and O3-endtoend now require the default completion mode,
    DeleteMessage: `Princz-delete` past `Wolverine` and `PrinczDispatcher-p16-delete` past `Wolverine-native-pass`, all
    four cells (512 B and 8 KiB, batch 1 and 100). The MarkProcessed rows (`Princz` complete, `PrinczDispatcher-p16`)
    stay in the report as supporting checks. O1 gains a supporting check: `Princz-deleteinline` against `Princz-delete`
    at 8 KiB. On the quiet KVM host's figures of 2026-11-12 (delete ahead of Wolverine in 7 of 10 rounds at 512 B x 100,
    the check needs 9) O3-complete is likely not met (measurement plan A1, step 6).
  - Comparisons: new end-to-end row `PrinczDispatcher-p16-delete`, which carries every shipped default
    (PublishParallelism 16, four channels, message by message, DeleteMessage). The CI broker lane gains one row.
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
    serializer instances (default and Web options) on one thread, so every call switches instance (measurement plan
    B14). `micro.py` judges `ThreadSlotAlternating` against `ControlAlternating`: a class may now have a second control
    `Control<Suffix>`, and candidates named `…<Suffix>` are judged against it. One Dry invocation on a 4-core Xeon VM
    (vm3) allocated 272 B per operation for the slot arm against 0 B for the pool arm: a lead, not a result.
    `counters.py` does not know the second control yet.
  - `N26_RabbitMqSendLock` has a `Hold=Try` case for the `TrySend` fast path: `AsyncExclusiveLock.TryAcquire`,
    `SemaphoreSlim.Wait(0, CancellationToken.None)` and `OwnSendLock.TryAcquire`, each with its release, falling back to
    the async acquire only when the try fails (27 cases). The class header no longer names plan item K3.
  - New `N27_SignalDuringRelayedDrain` (measurement plan B10) measures what `OutboxNotifier.SignalNewMessages` costs at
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

First version on nuget.org. Versions restart at 0.1.0; none of the 1.2.0 previews below was published there. Packages
are published by the manual "Publish to nuget.org" workflow; the "Publish tested packages" workflow, its GitLab feed push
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
  threshold has not been measured (measurement plan B20). The earlier evidence is mixed: 8 KB high-entropy, plain 3,207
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

  Still owed (measurement-plan-2026-12-02.md, A1): the quiet-host run of gate O1 in `benchmarks/Outbox.Gates/gates.py` and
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
    started after it (stall arm, measurement plan B9 and B10).

  Not measured for time: the stall arm has not been rerun on this change (see the measurement plan, B9 and B10). Tests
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
  `counters.yml` workflow defined a PMU probe for the `xlarge` runner and was retired with the move to GitHub Actions. Run timing and PMU probes on an owner benchmark host.
  Checked in a 4-vCPU cloud container: the time-only pass runs all 61 items; on P06 its A/A arm read 1.002 and 1.003 and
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

# 1.2.0-preview.2

Local preview only. This preview breaks the dispatch API.

- Measured (workstation, 2026-11-27): the runs R1 to R9 of the guide for the not-measured items on a Windows 11 workstation (Ryzen 9 9900X, Docker Desktop), written up with every number, its reliability and the decisions in [results of 2026-11-27](unmeasured-items-results-2026-11-27.md). Allocation figures from it are results; times and throughput are leads, because that host is not quiet (two runs of one build differ by 29% to 174% at the 90th percentile in the I/O lanes). The entries below that it measured say so. Still not measured: the Dekaf batch flush (E17 failed on broker timeouts), the phase deadline (the base of that run already had it), E5, the Kafka alternate array after a message over 16 KiB, every throughput on a quiet host, and the items with no harness (`ChargeUnavailableAfter`, the 1 MiB slab fix, the Wolverine publisher's closure, R-4 with EF's `retry_count`). No library change.
- Harnesses, after the run of 2026-11-27, not measured:
  - `benchmarks/Outbox.Comparisons/run-ci.sh` runs every lane even after one fails. It lists the failed lanes in `failed-lanes.txt` and exits 1 when any failed. Before, a slow NATS acknowledgement in the publishers lane also cost the endtoend and inbox lanes. `compare_results.py` now says whether a lane did not run (no `samples.json`) or did not finish (no `environment.json`). It compares the lanes that finished and leaves the failed one out, where before it compared nothing. Such a run still exits 2.
  - The Kafka endpoint of the comparison writes a failed topic deletion (`KafkaException`) to stderr instead of throwing it over the cell's own error.
  - The stall arm's `--stall every` refuses a `--rate` x stall seconds / `--every` above 0.5. A stall stops the whole worker's claims, not one lane (since the lane drain of 2026-12-02 this holds only for `ConcurrentBatches` 1). Its JSON field `StalledLanes` is now `StalledShare`. The README's command uses `--rate 2500 --every 10000`.
  - E17 creates each topic with `retention.bytes` of 1 GiB and `segment.bytes` of 256 MiB, and deletes a size's topics when that size ends.
  - The publishers lane reads its payload sizes from `OUTBOX_COMPARISON_PAYLOADS` (comma-separated bytes, 1 to 4,194,304; default 512, 8192, 51200) and records them in `environment.json`. This lets the `-zerocopy` rows run at 256 KiB and 1 MiB. The text of its measurement boundary now describes the time-based warm-up.
  - `micro.py` does not judge an arm whose case has a `ControlAgain` arm that, in some round, lies further from Control than the arm's median does. Such an arm reads "not judged: the A/A arm moves more than the candidate" and does not count toward its item. On the data of 2026-11-27 this turns P01 from faster to no difference shown, and changes no I, M or N item.
  - N24 has the stream `LargeBetween` (512, 32,768, 1,024 and 512 bytes, repeated). This is the first benchmark of the Kafka alternate array after a message over 16 KiB. A dry run on the workstation: `Alternate` allocates 8,597,504 B per 1,024 messages against Control's 8,800,256 B. The seeded streams draw the same lengths as before.
  - `benchmarks/remaining-runs.sh` runs what is still owed on the owner's Windows desktop, one block at a time:
    `prepare`, `smoke`, `micro`, `bdn`, `protopromise`, `aa`, `e16`, `zerocopy`, `e17` and `stall`. Each block checks
    that it runs in the shell it needs (pinned to the reserved CCD, or not), whether Docker is up or down, and that
    every container has its published port. It also appends its start and end to `timeline.txt`. The guide is
    remaining-runs-windows-guide.md (on the owner's desktop only; it is in no ref as of 2026-12-02). No block has run as a whole yet.
  - Smoke-checked on 2026-11-30, unpinned and untuned: the stall guard refused
    `--rate 5000 --every 10000` in 1 s, and `--rate 2500 --every 10000` finished without OVERLOADED. E17 with one size
    left no topic behind. The four 1 MiB publisher rows ran at 131 to 193 msg/s, which may be the limit of Docker
    Desktop's port forwarding, not of the client; section 7 of the guide probes it.
  - Not run: `run-ci.sh` against stopped containers. Its lane logic was checked with a stub in place of `dotnet`.

- Changed (packaging). `Princz.Outbox.Transport.MassTransit` depends on MassTransit `[8.5.12, 9.0.0)` instead of `>= 8.5.12`, so NuGet never brings in MassTransit 9, which needs a paid licence, through this package. A project that references MassTransit 9 itself still gets v9 (a direct reference wins), now with restore warning NU1608 instead of silently. The tests and samples use the same range. The message-format interop (`OutboxWireFormats`) references no MassTransit package and still reaches MassTransit 9 consumers. Why: `docs/2026-11-26-feature-gaps-and-interop.md`, section 7.
- New: `OutboxOptions.ChargeUnavailableAfter` (default null, today's behaviour). A fresh batch that publishes nothing and fails only with `Unavailable` is an outage and spends no retry, so as many individually hanging messages as `PublishParallelism` allows stalled the fresh lane on its head rows with no limit (the old `ponytail:` note in `OutboxDispatcher`). With the option set, once such batches have published nothing for that long, their `Unavailable` messages are charged as on the retry lane; a success or a publisher's `Outage` restarts the clock, and `Outage` is never charged. Cost: a real stall reported only as `Unavailable` that lasts longer spends retries. Test: `ChargeUnavailableAfter_EndsAFreshOutageOfHangingMessages_AndAnOutageRestartsItsClock`. Not measured.
- Fixed. Partition maintenance took any SQLSTATE `XX000` (PostgreSQL's generic internal error) for "another instance dropped the partition"; it now takes only its "could not open relation" form, and other internal errors surface. Not tested against a real concurrent drop.
- Fixed. The fresh worker awaits its poll loop at shutdown instead of discarding the task, and the backlog gauge query (`outbox.oldest_pending_age`, `outbox.dead_letters`) has a 5-second limit, so a hung database no longer delays the poll's next wake without end. No new test.
- Breaking (interop). Settings that were ignored without an error now throw when the type is registered: `WolverineWireFormat.TypeName` with `RawJson()` and no `Publish()`, and `RetryMissingDestinationAfter` on a format with no destination of its own. `AddOutboxWireFormats` fails the start when the registered publisher is a built-in RabbitMQ (0.9.1 or 1.0), Kafka (Confluent or Dekaf) or NATS publisher whose options' `WireFormats` is not the registered instance, so a host that forgets that second step no longer sends plain messages. Tests in `OutboxWireFormatsTests`: `SettingsThatWouldBeIgnored_Throw`, `StartUpCheck_RefusesABuiltInPublisherBuiltWithoutTheRegisteredFormats`, and `StartUpCheck_RefusesAZstdWrappedJsonSerializer` (the refusal existed and had no test).
- Fixed. A pooled batch that gave back a slab above 1 MiB forgot its size, so the next large batch grew its slab again from 128 bytes; it now starts at 1 MiB. Test: `Reset_GivesBackAnOversizedSlab_AndKeepsANormalOne`. Not measured.
- Fixed. `outbox.uuid_constant`, which reads partition bounds from PostgreSQL's internal node text, raises a named error when the text has a format it cannot read, instead of returning NULL; a NULL bound read as "no partition" and could stop maintenance from creating partitions ahead, so inserts would fail once ids passed the last one. Rerun `FunctionsSql` (or `EnableSql`) to install it. Test: `UuidConstant_OfAnExpressionItCannotRead_RaisesInsteadOfReturningNull`. Tested on PostgreSQL 17 only.
- Docs: `storage-layouts.md` no longer calls `outbox_message_types` the type registry; the library never reads or writes it, and it stays for compatibility.
- Fixed (R-4, pre-existing since `c0173a3`). A nested save inside the outer save's `SavingChanges` (an interceptor registered after the outbox interceptor that saves again) whose own message fails the id check or serialization, with its exception swallowed, no longer leaves the outer save without its outbox rows. Before it ends the outer save's unwritten attempt, the nested save checks every message it would take instead, the outer save's included, and a bad one fails it before anything is undone. The bad message stays pending for its context and fails the next save there too, as before. Cost: on that path only, each message is checked and serialized twice; normal saves do not change. Tests: `NestedSaveWithAnInvalidMessage_IsSwallowed_TheOuterSaveStillWritesItsOutboxRows` (bad id and refused serialization, with and without an ambient message) and `SyncNestedSaveWithAnInvalidMessage_IsSwallowed_TheOuterSaveStillWritesItsOutboxRows`. Not measured.
- Tests: `NpgsqlRepository_WarmDelivery_StaysUnderItsAllocationBound` warms up by time (at least 2 s, then until the median bytes of the last 20 deliveries stop falling, at most 5 s) instead of 10 deliveries, so Npgsql's paths are measured after tiered compilation optimized them; the bound stays 1,800 B. It failed intermittently at 1,880 to 2,064 B. `SteadyStateReadAndSave_AllocatesTheSameInBothLayouts` warms up by time too (2 to 5 s), compares 16 pairs instead of 8, and allows 5% instead of 3% (it failed at +66 B and -84 B on the same code; one extra object per message, 240 B per batch, is still caught). Both print their numbers.
- Harnesses, measured for noise on a workstation only: `benchmarks/Outbox.Comparisons` warms each cell up by time instead of 50 operations: at least 2 s, then until the operations of the last second are within 2% of the second before, at most 10 s, and prints each cap reached. A comparison run takes longer by 2 to 10 s per cell, and rows measured before this change are not comparable with rows after it. The comparison table empties its table every 50 warm-up writes. `benchmarks/Outbox.Gates/README.md` says how the stall arm's `--warmup` covers tiered compilation. The A/A pair of 2026-11-27 (same build twice, 289 cells): the median cell moves 2% to 4%, the 90th percentile 174% (producer), 66% (complete), 37% (publishers), 29% (read) and 4.3% (process), and the warm-up reached its 10 s cap 121 times, mostly on batch-100 cells of 8,192 B and more. The warm-up does not make that host usable for throughput; the A/A on the quiet host is still to run ([results of 2026-11-27](unmeasured-items-results-2026-11-27.md), section 4.1).
- Breaking (AMQP 1.0). `RabbitMqAmqp10OutboxPublisher` owns its connection (ADR-1, Option B). Measured on a workstation on 2026-11-27 against the commit before it (`df3522e`): 12 cells of `RabbitMQ.AMQP.Client-confirmed-raw-p16` and `-p64`, no difference shown, allocation within -1.3% to +3.0% ([results of 2026-11-27](unmeasured-items-results-2026-11-27.md), D3). `CreateAsync(ConnectionSettings, RabbitMqAmqp10OutboxPublisherOptions, CancellationToken)` replaces `CreateAsync(IConnection, ...)`, which is removed: the publisher opens the connection from the settings, closes it again when the first link cannot be opened, and closes it at dispose. A host can no longer share that connection with its consumers, and the client's `IMetricsReporter` is not set on it. Migration: pass the `ConnectionSettings` you built the connection from, and stop closing the connection after the publisher.
- Fixed (AMQP 1.0). A message over the broker's `max_message_size` with `MaxMessageBytes = null` made every later publish an outage until the host replaced the connection and the publisher. When a link open fails under an open connection and the error names neither a missing target nor a fault of that link (`resource-limit-exceeded`, `precondition-failed`, `invalid-field`, `not-allowed`, `not-implemented`, `resource-locked`), the publisher now closes the connection and opens a new one, at most once per second, and tries the open once more on it; the sends in flight on the old connection are classified against it, so they are an outage, never charged, also when the client reports them `Released` (that was `Unavailable` for any closed link, and could be charged). A sender that is not open under an open connection is dropped before a send, so the next send opens a new link. Tests also: `AFailedOpen_ReplacesTheConnection_OnlyWhenNoLinkFaultIsNamed`, `ASenderNotOpenUnderAnOpenConnection_IsReplacedByTheNextSend`, a `Released` case of `SendsInFlightWhenTheConnectionIsReplaced_AreNeverCharged` and a row of `Amqp10OutcomesTests`. A replacement that cannot connect is an outage and is tried again a second later. Closing the old connection also drops every entry that failed link opens left in the client (they grew by one per second per link while the session was dead). Tests: `ASessionTheBrokerEnded_IsReplaced_AndPublishingWorksAgain` (replaces the characterization test `AnOversizedMessage_WithNoLocalLimit_EndsTheSession_...`), `SendsInFlightWhenTheConnectionIsReplaced_AreNeverCharged`, `AReplacementThatCannotConnect_IsAnOutage_AndIsTriedAgainAfterRetryOpenAfter`, `Dispose_ClosesItsConnection_AlsoDuringAReplacement`, `Dispatch_WithOneOversizedRowAndNoLocalLimit_DeadLettersIt_AndCompletesTheRest`. Not measured.
- Changed (AMQP 1.0). The publisher alone recovers its links: when the connection leaves `Open` it closes every sender, so the client has nothing of the outbox's to reattach, and the next send on each link opens a new one. This removes the 30-second grace for a sender the client gave up reattaching (internal `SenderRecoveryGrace`). A send that ends after a fast recovery on a sender closed for the connection loss is an outage, not charged. Tests: `AfterAConnectionRecovery_TheClientReattachesNoSender_AndTheNextSendOpensOne` (replaces `ASenderTheClientGaveUpRecovering_IsReplaced_...`), `ASendInFlightWhenTheConnectionDrops_IsAnOutage_AlsoWhenItEndsAfterTheRecovery`. `Publish_WhileTheConnectionIsDown_IsAnOutage_AndWorksAgainAfterRecovery` now accepts `Interrupted` (a link error from the forced close can arrive before the client reports the connection down; not charged), and its old flake, `AmqpNotOpenException` thrown out of `PublishAsync` while the client reconnected, is fixed: a link open that throws at once is now a failed open. Not measured: one more AMQP connection per publisher, and an attach on the first send per link after each recovery.
- Docs: `RoutingKeyForType` names the AMQP 0.9.1 limit of 255 UTF-8 bytes (a longer key fails every publish of its type, charged to the message); the README says `MassTransitOutboxPublisher` does not override `PublishAloneAsync`, so a failure of the bus's shared channel is charged to every message in flight on it.

- Harnesses (review of `b94d611`), smoke-checked on 2026-11-27 (the arm ran and called a run OVERLOADED with 15,036 late messages; [results of 2026-11-27](unmeasured-items-results-2026-11-27.md), section 4.9): the stall arm's `--stall every` judges overload by lateness, not by a count: a run is overloaded (invalid, exit code 2) when a message scheduled in the window is confirmed after the window's end plus one stall plus `--slack-ms` (default 1000; `lateInWindow` in the JSON). The count of confirmations inside the window, which it replaces, moves by up to stall / duration (6.7% at the README's 2 s and 30 s) with the stall's phase at the window edges, so it could reject a build that kept up. `micro.py`: a contended item (N25) is judged by its judged cases above one thread only (a case not measured no longer counts as judged); its one-thread row always reads "uncontended cost only"; with no contended case judged, because the runner has too few cores, the summary shows `oversubscribed: not judged` instead of `not measured`, and the exit code follows the summary (2 for each item it shows as `not measured`). The oversubscription text says "cores minus one", the rule it applies. N25 needs at least three physical cores for its `Threads=2` case: the hosted `small` runner has one, so N25 is not judged there; the runner size is the owner's decision. Tests: `OutboxInterceptorLifecycleTests.SaveWithoutAcceptingChanges_InATransaction_ThenAcceptAll_WritesEachMessageOnce` and its sync twin, an ambient case of `NestedSaveFailsInSavingChangesAndIsSwallowed_TheOuterSaveStillWritesItsOutboxRows`, and the leak test asserts the attempt was stuck. README: a `TransactionScope` signals at save, before the scope commits.
- Fixed (review of `6aaa033`). A save attempt that stays open (a throw before EF's `try`) no longer keeps its discarded `DbContext` and the context's whole tracked graph alive: the evidence entry moved from the attempt, which a claimed ambient node in the flow's chain can outlive the context through, to the per-context state. Test: `StuckAttempt_OnADiscardedContext_DoesNotKeepTheContextAlive` (Release only). A save that fails or is canceled after EF wrote and committed its rows (an earlier interceptor that throws from `SavedChanges`) now signals the notifier like a save; before, the rows waited for the poll. Test: `EarlierInterceptorThrowsInSavedChanges_TheRetryDoesNotWriteTheMessageAgain`. Not measured.
- Harnesses (review of `6aaa033`), not measured: the stall arm's `--stall every` refuses settings that keep more than half of the lanes stalled (`--rate` x stall seconds / `--every` > `ConcurrentBatches` / 2; the README's command now passes `--every 10000`) and treats an overloaded run as invalid (the guard's reasoning predates the lane drain of 2026-12-02; its value is unchanged); `--stall first` runs one warm-up rep that is not counted, waits for the idle worker before `--idle-ms`, marks a rep invalid when the poll woke the worker before the signal, and reports idle only while the worker's wait is suspended. `micro.py` judges a contended case only with threads at most the runner's cores minus one (physical cores where BenchmarkDotNet records them, the smallest over the files), and a contended item with no judged case above one thread is not judged (the entry above); N25 gains a `Threads=2` case, judged only on a runner with at least three cores. E5 defaults to six processes. The smoke check of 2026-11-27 showed the `--stall every` guard too weak: the README's command (`--rate 5000 --every 10000`) passes it and ends OVERLOADED on a build with a capacity of 12,839 msg/s (4,310 msg/s confirmed, median age 4.0 s), because a stall stops the whole worker's claims until the drain ends, not one lane of four. The guard now compares `--rate` x stall seconds / `--every` with 0.5 (the top entry), and the README uses `--rate 2500` ([results of 2026-11-27](unmeasured-items-results-2026-11-27.md), D9).
- Fixed (review of `c0173a3`). `OutboxSaveChangesInterceptor` ends a save attempt as saved only on evidence that EF wrote its rows: the attempt's first outbox entity is `Unchanged` after the save (all of an attempt's rows are written or none are). With `SaveChanges(acceptAllChangesOnSuccess: false)` the rows stay `Added` after a real write, so only then the saved count from EF's `DbContext.SavedChanges` event decides. Success and failure now come from EF's `DbContext.SavedChanges` and `DbContext.SaveChangesFailed` events and cancellation from the interceptor's `SaveChangesCanceled`; the interceptor no longer overrides `SaveChangesFailed`. A save that an earlier interceptor answers (`SuppressWithResult`) while an attempt is open is counted, and its callback is not taken for the attempt's own. A save that adds messages after ending an unwritten attempt as failed keeps its rows tracked when it fails, because the save that owned the old attempt may still write. What this fixes:
  - A save answered by an interceptor keeps its messages whatever count it returns (it was consumed when the count was at least the number of outbox rows; also wrong at `8e043cd`). Test: `SaveAnsweredWithAPositiveCount_KeepsAmbientAndBoundMessages`.
  - A nested save that a suppressor answers no longer detaches the outer save's outbox rows; before, the outer save committed its business rows without them. Tests: `SuppressedNestedSave_DoesNotDetachTheOuterSavesOutboxRows` and its sync twin, `SuppressedNestedSave_FromSavedChangesOfAnEarlierInterceptor_LeavesTheOuterSaveSaved`.
  - A nested save that throws before EF's `try` and is swallowed no longer has its messages marked as saved by the outer save; they stay pending for the next save. Test: `SwallowedNestedFailure_KeepsItsMessagesForTheRetry`.
  - An interceptor that throws from `SavedChanges` after EF wrote the rows no longer makes the retry write the same ids again (23505 before). Test: `EarlierInterceptorThrowsInSavedChanges_TheRetryDoesNotWriteTheMessageAgain`.
  - A nested save inside the outer save's `SavingChanges` that fails inside EF's `try`, is swallowed, and is followed by a successful outer save no longer commits the business rows without their outbox rows. Cost: after a throw before EF's `try`, a retry that fails again keeps its ambient claims until the context's next save instead of releasing them at once (owner decision R-2). Test: `NestedSaveFailsInSavingChangesAndIsSwallowed_TheOuterSaveStillWritesItsOutboxRows`.
  - Limits that stay: a nested save after `SaveChanges(acceptAllChangesOnSuccess: false)` re-inserts every entity EF left `Added`, outbox rows included, and fails with 23505; a context discarded after a throw before EF's `try`, without another save, keeps its ambient messages claimed (owner decision R-3); with `acceptAllChangesOnSuccess: false`, a suppressor that returns a count at least as large as the outbox rows is read as a save; with `acceptAllChangesOnSuccess: false`, an interceptor that throws from `SavedChanges` after the write ends the attempt as failed (the rows stay `Added` and a failure carries no count), so another context in the flow writes the released ambient ids again and fails with 23505. The nested save whose own messages fail the id check or serialization, found by the final review, is fixed since (R-4, the entry at the top).
- Fixed. With `KafkaOutboxPublisherOptions.ReuseAlternatePayloadArray` on, a small alternate array now survives a message over 16 KiB: an outgoing array too large to keep as the alternate leaves the alternate as it is (it was dropped, so 512 B, 32 KiB, 1 KiB, 512 B allocated the last array again). Test: `KafkaMessageScratchTests.A_small_alternate_survives_a_large_array_when_on`. Not measured: `N24_KafkaPayloadReuse` measures the option (run of 2026-11-27, below), but none of its streams in that run held a message over 16 KiB. (Corrected 2026-12-02: this said no stream holds such a message; since `fd66521` the stream `LargeBetween` does, and one dry run on the workstation gave 8,597,504 B per 1,024 messages for `Alternate` against Control's 8,800,256 B, see the harness entry above. No round has measured it.)
- Harnesses (review of `c0173a3`), not measured:
  - Stall arm (`benchmarks/Outbox.Gates`): the wake is timed at the commit's notifier signal (a wrapper around the in-process notifier), not after `CommitAsync` returns; each `--stall first` repetition waits until the worker is idle (waiting on its notifier, no row pending); `--stall first` stalls the batch that holds the backlog's lowest id, the one claimed first; `--stall every` without `--rate` only measures capacity and prints a suggested rate, so a comparison passes one `--rate` to both builds.
  - E5: an arm enters the read-p99 comparison only when every run kept the rate (achieved within 5% of `--rate`, final backlog at most 2 s of production); otherwise its cells read `not comparable: rate not kept` with the numbers. `--claim after-last` prints the rows each claim returned (raw.csv `claim_rows`, `bounded_rows`); the counts differ by timing, so they are diagnostic.
  - `micro.py`: N26 has the new status `informational` (owner decision K3: keep the DotNext lock; superseded by D1, 2026-12-02) and never recommends apply; N25 reports the cases with more contending threads than the runner can run as `oversubscribed: not judged` (the rule is in the first entry above).
- Fixed. A `DbUpdateConcurrencyException` left `OutboxSaveChangesInterceptor`'s save attempt open, because EF reports it through `ThrowingConcurrencyException` and never calls the interceptor's `SaveChangesFailed`. The next save on that context threw "An outbox SaveChanges operation is already in progress", and the ambient messages it held stayed claimed, so no other context could save them. The interceptor now ends the attempt on EF's `DbContext.SaveChangesFailed` event, which EF raises for every save that fails inside its update `try`, the concurrency path included, after every interceptor had its say. A failed save releases the ambient messages and detaches the outbox entities at once; context-bound messages stay pending for that context's retry. An interceptor registered after the outbox one that suppresses the exception lets the save finish with the claims still held, so it writes the messages once. This replaces the first fix of `977238d`, which released the claims in `ThrowingConcurrencyException`: there, a second context saving in the same async flow before a later interceptor suppressed the exception competed for the same primary key (PostgreSQL 55P03 under a lock timeout, a wait without one), and a retry answered by an earlier interceptor consumed the pending messages without writing them. The interceptor no longer overrides `ThrowingConcurrencyException`. Tests: the `*Concurrency*` cases in `OutboxInterceptorLifecycleTests`, among them `ConcurrencyFailure_SuppressedAfterAnotherContextSavedInTheFlow_WritesTheMessageOnce` and `ConcurrencyFailure_DetachesTheOutboxEntitiesAtOnce`.
- Fixed. A save that an interceptor answers without writing (`InterceptionResult<int>.SuppressWithResult`) no longer marks the outbox messages as saved, whichever side of the outbox interceptor it is registered on. The count comparison this entry first described is replaced by the evidence rule in the first entry above. Tests: `SaveAnsweredByLaterInterceptor_KeepsAmbientAndBoundMessages`, `ConcurrencyFailure_ThenSaveAnsweredByEarlierInterceptor_KeepsAmbientAndBoundMessages`.
- Behaviour change (owner decision A-3): `OutboxSaveChangesInterceptor` no longer throws "An outbox SaveChanges operation is already in progress on this context." EF calls nothing back when a save throws before its `try`: an interceptor registered after the outbox interceptor that throws from `SavingChanges`, a `DetectChanges` that throws, or an application `SaveChangesFailed` handler subscribed before the outbox one that throws. That used to leave the attempt open, so every later save on the context threw and its ambient messages stayed claimed. Now the context's next save, also one with nothing to write, ends the open attempt: as saved when EF accepted all its outbox entities (`Unchanged`), otherwise as failed (ambient claims released, outbox entities detached, context-bound messages kept). The first case fixes a save nested inside another: an interceptor registered before the outbox one that calls `SaveChanges` again from its `SavedChanges` (audit interceptors do) no longer writes the outer save's messages twice (23505). Still lost: the ambient messages of a context discarded after such a throw without another save. The library no longer detects two saves running at once on one context; EF's concurrency detector still reports them. With `SaveChanges(acceptAllChangesOnSuccess: false)` a nested save re-inserts every entity the outer save left `Added`, outbox rows included, and fails with 23505; do not save again from `SavedChanges` in that mode. Tests: `LaterInterceptorThrowsInSavingChanges_ThenRetry_WritesTheMessageOnce` (no longer skipped) and its sync twin, `LaterInterceptorThrowsInSavingChanges_OnPooledContext_NextLeaseWritesOnce`, `DetectChangesThrows_ThenRetryOnSameContext_WritesTheMessageOnce`, `StaleAttempt_HealedByAnEmptySave_LetsAnotherContextWriteTheAmbientMessage`, `NestedSaveFromEarlierInterceptorsSavedChanges_WritesEachMessageOnce` and its sync twin.
- Fixed. The Wolverine publisher stamps each envelope's id and correlation id from values its own callback captures, not from a pooled holder. The holder went back to the pool when `SendRawMessageAsync` returned, so the envelope id, the consumer's dedup key, was right only because WolverineFx 6.59.1 calls the callback before its first await. The pool and `SendMetadata` are removed. Cost: one closure and one delegate per send (about 100 B by estimate), not measured. A callback that runs late still gets no stored traceparent, because the guard matches it by envelope id. Test: `WolverineSendMetadataTests`.
- New: `KafkaOutboxPublisherOptions.ReuseAlternatePayloadArray` (default `true`, the behaviour of `8c20985`; owner decision C-1). The Confluent publisher copies each payload into an array of exactly its length; each publishing thread keeps the last array (up to 1 MiB) and, with this on, also the one it replaced when that is 16 KiB or less, so lengths that alternate or return in runs reuse it. Cost: one more array of at most 16 KiB per publishing thread, held for the thread's life. The scratch is per thread and shared by every Confluent publisher on it, so each publisher passes its setting per call; with it off a publisher never uses the second array. Test: `KafkaMessageScratchTests`. Measure: `N24` arms `Alternate`, `AlternateOff` and `Control`. One in-process workstation run (a lead): alternating lengths 0.29x the control's time, Burst and Skewed 0.94x, Jitter and Rotating 1.04x; the option off matches the control.
- Removed (internal): `MessageTypeHelper.ClearCache` and the generation stamp that existed for it; only a test called it, and the registry is append-only (`Add` already refuses to rebind an id). `GetIdFromType<T>()` keeps its per-type static cache, marked by a set bit instead of a generation. `Princz.Outbox.Transport.RabbitMq` drops its unused `CommunityToolkit.Diagnostics` reference. Not measured.
- Harnesses, not measured:
  - E5 (`benchmarks/Experiments/e5-autovacuum`) now probes a copy of the shipped fresh claim (`OutboxLayoutSql` SingleTable `FreshRead`, `FOR NO KEY UPDATE SKIP LOCKED`, `LIMIT 100`) in every sample window and records shared blocks hit and read separately. It has three arms: `shipped` (the migrations' reloptions), `threshold` (both vacuum triggers, dead tuples and inserts, at `--threshold`) and `pgdefault`, which resets every reloption the migrations set, so it runs on PostgreSQL's defaults (cost delay 2 ms and `vacuum_truncate` on included). Each run records `pg_class.reloptions` and both autovacuum triggers in effect. The "at least 3 autovacuum runs" rule applies per arm; `--processes` defaults to 6 (was 4; review round 3: at least five runs per arm), because the forward and reversed run order balances only for an even count. `--pin-seconds N` holds an xid in a separate session from a third of the run; `--claim after-last` adds a probe bounded by the highest processed id (the completed-prefix floor, not the highest claimed id of workstream F). Smoke runs only: during a 10 s pin the unbounded probe rose from about 40 to 1,285 hit blocks and fell back after it, the bounded probe stayed at 42 to 73. A pgdefault verdict needs `--duration 900` at naptime 15 s and `--duration 1000` at 60 s. Not measured.
  - E10 (`benchmarks/Experiments/e10-pooled-vs-lanes`): `--db-delay-ms <one-way ms>` adds a constant network delay to the PostgreSQL server with `tc netem` from a sidecar container, so a round trip grows by twice the value; `--delays a,b,c` sweeps several values and writes `summary.md` with, per delay and `ConcurrentBatches`, SELECT 1 p50, msg/s and read p50 per arm, Lanes/Pooled ratios per repetition, and a line "Lanes helps from <d> ms one way on" from E10's rule (read p50 lower with ranges that do not overlap, drain not slower). Each delay is verified (SELECT 1 p50 before and after) and the run aborts when it did not take; a delay needs an explicit `--pg-container` other than the shared `outbox-comparisons-pg`. Owner decision K1: `Lanes` stays until this sweep shows where it helps. Sweep result (one workstation, 5 runs per arm, delays 0 to 5 ms one way, round trips 0.3 to 10.5 ms, `ConcurrentBatches` 1 and 4): none of the five sampled round trips met the E10 rule, and Pooled stays the default. It does not show equal throughput: at localhost with four concurrent batches Pooled's median was 40,310 msg/s against 38,157 for Lanes, ahead in all five paired runs. Nothing was lost in P4 and P5, which did not interrupt a publish in flight. Deleting `Lanes` waits for the owner.
  - `benchmarks/Outbox.Gates` has a single-lane stall arm (`Outbox.Gates.dll stall --stall every|first`, see its README): the real worker, pipeline and Npgsql store at `ConcurrentBatches` 4 with a stub publisher that stalls one publish. `every` reports `outbox.message_age_at_publish` p50, p99 and p99.9 of batches without a stall under an open-loop load, and flags an overloaded run (the first entry above); `first` reports the time from a wake to the first confirmed message of another batch. It is the measurement for E2 and E3. Not in `STEPS` or `CHECKS`.
  - `N24` measures the shipped `KafkaMessageScratch` against a keep-last-only control, adds the `Burst` and `Skewed` length streams, and an `AlternateOff` arm (the shipped scratch with the option off, which allocates as the control does). Dry run, allocations only: Burst 0.67x and Skewed 0.77x of the control. `N25` (new) compares the AMQP 1.0 publisher's DotNext read lock with the 0.9.1 count-then-check gate at 1, 2, 4 and 8 threads. `N26` (new, owner decision K3: keep the lock, measure it; K3 superseded by D1, 2026-12-02) compares the RabbitMQ 0.9.1 publisher's DotNext `AsyncExclusiveLock` with `SemaphoreSlim(1, 1)`, uncontended and contended. Not run.
  - `OutboxDrainAndMetricsTests.ARowCommittedWhileOneLaneHangs_IsNotClaimedUntilTheHangEnds` pins the end-of-drain barrier ([options.md](options.md#bounded-overlapping-dispatch-batches)).

- Breaking. `OutboxStoredMessage.TraceParent` is now `ReadOnlyMemory<byte>` containing UTF-8 with an empty value for an untraced row. Treat it like `Content` and copy it if it must outlive its owning batch. PostgreSQL keeps the existing text column and producer writes. Dispatch reads directly into its slab and links parsed contexts. The RabbitMQ transport sends AMQP long-string bytes and retains the client's existing tracing injection behavior.
- Breaking. `OutboxMessageBatch.GetEnumerator()` returns a struct enumerator. Recompile direct callers. Enumeration through the existing collection interfaces still works.
- Breaking. Inbox and outbox transaction commits and inbox claims return `ValueTask`. `IInboxRepository.ExecuteProcessingAsync<TState>` takes the attempt delegate and state separately and has no default body, so every custom repository implements it (without retries, `=> attempt(state, ct)`); the old non-generic overload no longer compiles silently. Custom repositories with retries must create a fresh attempt on each retry. Consume each returned value once. Use `.AsTask()` at Task-only boundaries.
- `OutboxCompletion.DeleteInline` is available in both PostgreSQL layouts. It deletes confirmed rows up to 2,000 stored payload bytes and marks larger rows for retention. `MarkProcessed` is the default. Measure the opt-in mode with `Princz-deleteinline` and `PrinczDispatcher-p16-deleteinline`.
- EF inserts omit the five dispatch-state columns and let their database defaults initialize newly added rows. Values assigned on insert are ignored. EF continues to write those columns on updates. No schema migration is required.
- `IOutboxSerializer` adds a default `Serialize(object, Type, IBufferWriter<byte>)` overload. Built-in serializers write directly to the destination where supported.
- PostgreSQL dispatch saves use positional batches. The claim-with-save result marker still distinguishes a committed save from a subsequent claim failure. Array inserts use positional parameters when saving separately from commit. Empty pooled reads finish their rollback in the background. Lane reads wait for their connection before returning.
- The dispatcher keeps the original publisher results in its window, reuses trace-link storage, and drops the core's DotNext dependency. The direct RabbitMQ publisher tracks ready sends until confirmation, cancellation or shutdown independently of when the caller reads the result.
- Changed (commit 8c20985 and its review), measured on a workstation on 2026-11-27 ([results of 2026-11-27](unmeasured-items-results-2026-11-27.md), D2): N23 and N24 in 10 rounds, and the Kafka rows of the publishers lane against `6c89de5`, which allocate 17,480 to 27,541 B less per batch of 100 at 512 B (-8% to -12%, sample ranges apart). The micro figures in the sub-entries are the earlier single in-process smoke runs; the allocation counts are exact and unchanged, the times are leads.
  - Wolverine publisher. The wait for a pending send stays `Task.WaitAsync` (N23: 104 B per send; the ValueTaskSupplement `WhenAny` design of 8c20985 allocated 312 B and took 3.8 times as long, so it and the package reference were removed; 10 rounds on 2026-11-27: 3.92 times and 400 B against 192 B for the awaited wait, 88 B and 0.275 times for the skipped one). A send that completes at once or an uncancelable token skips the wait. The envelope id and correlation id came from a pooled holder instead of a closure; withdrawn, see the Wolverine fix above. The stored traceparent reaches the metadata rule through a thread-static keyed by the envelope id instead of a header the rule removed: Wolverine 6.59.1 runs the rule before its first await; a version that ran it elsewhere would send no parent rather than another message's. No wire change.
  - Confluent Kafka publisher. Keeps a second payload array of 16 KiB or less (N24): two alternating lengths allocate nothing (1,335,296 B to 0 per 1,024 messages); fixed lengths are unchanged; three rotating lengths and JSON-like jitter of 900 to 1,100 bytes allocate as before. In 10 rounds on 2026-11-27: alternating 0.297 times the control's time, runs of one length 167,936 B to 110,048 B, a skewed mix 253,096 B to 194,480 B, and no stream slower or larger with the option on (the 4% cost for jitter and rotating lengths of the earlier smoke run did not show against the control: 0.985 and 1.015 times, no difference shown; corrected 2026-12-02: against the same stream with the option off, rotating lengths are 1.043 times, behind in 10 of 10 rounds, and jitter 1.019 times).
  - The stored error text repairs unpaired surrogates in place instead of a UTF-8 round trip; the result is the same. The MessagePack serializer returns its per-thread scratch when serializing throws. Start-up and configuration errors throw through CommunityToolkit's `ThrowHelper` (same exception types, parameter names and messages); `Princz.Outbox.Compression.Zstd` now references `CommunityToolkit.Diagnostics`.
  - Reverted from 8c20985 before release: pooling the EF interceptor's save attempt (unmeasured; it made every exit path keep a release-before-return invariant for about 250 B per `SaveChanges`) and the throw-helper edits inside the measured arms of `Benchmarks/Micro`.
- The comparison harness uses documented dispatch data sources, retains `Princz-plainsource` as a control, and measures publishing through the dispatcher. The allocation gate skips publishing samples collected under a different boundary. Quiet-host performance results are pending.

- Dependency: `Princz.Outbox.Transport.RabbitMq` references `RabbitMQ.Client` 7.3.0-beta.0 (was 7.2.2), a prerelease. A host that owns the connection inherits the client's changes: an `amqps://` URI now verifies the certificate's host name; a factory with TLS on no longer connects in cleartext to an endpoint without TLS; `CreateConnectionAsync` waits for `connection.open-ok` and each handshake step has a time limit (`HandshakeContinuationTimeout`, 10 s); the OpenTelemetry attribute `messaging.rabbitmq.delivery_tag` is now `messaging.rabbitmq.message.delivery_tag`, and message sizes are no longer on spans by default. `IChannel` has four more `BasicPublishAsync` overloads, so a class that implements it needs them. See the client's 7.3.0 release notes before upgrading a host. Decide before a release whether to wait for 7.3.0 GA; `RabbitMqClientBodyOwnerTests` and `RabbitMqClientTracingTests` pin the client behaviour this library relies on and are the tests to run again on the GA package.
- New, measured on a workstation with its gate not met (2026-11-27, [results of 2026-11-27](unmeasured-items-results-2026-11-27.md), D4): `RabbitMqOutboxPublisherOptions.ZeroCopyBody` (off by default) sends each payload from the batch's memory through RabbitMQ.Client 7.3's `bodyOwner` publish. The client then skips its own pooled copy of the body (one copy fewer; it still copies the body into its socket pipe). The publisher still returns at the publish deadline: a body the client has not written yet keeps the batch's payload slab alive through the new `IOutboxContentLease`, while the batch's transaction and connection end on time. Measure with `benchmarks/Experiments/e16-body-owner` (client level) and the `-zerocopy` rows of the publishers lane. See [options.md](options.md#zero-copy-publish-body-rabbitmqclient-73).
- New: `IOutboxContentLease` and `OutboxStoredMessage.ContentLease` (the ninth member, optional, null by default). `OutboxMessageBatch` is the lease of the messages it hands out, so the Npgsql stores and `OutboxMessageBatch.CopyFrom` provide it. A custom store that wants zero-copy publishing implements the lease; one that does not needs no change. Breaking only for code that deconstructs `OutboxStoredMessage` into eight variables. `IOutboxBatchPublisher.PublishBatchAsync` may now return while a send still reads a message's content, if it holds that content through the lease.
- Benchmarks only: P02 and P06 of the ProtoPromise items have a `ControlAgain` A/A arm (84 cases per round). `Princz.Outbox.Benchmark counters` (Linux, x86-64) runs a micro class's arms interleaved in one process and reads instructions, cycles and branch misses through `perf_event_open`; `benchmarks/Outbox.Micro/counters.py` reports it. P04's setup resets its completer state, so the counter runner can set it up per turn. `ci/micro-measure.sh` takes `MICRO_COUNTERS` (BenchmarkDotNet `--counters`, e.g. `InstructionRetired+TotalCycles`; Windows, administrator shell only); the counts land in the full JSON reports, and `micro.py` does not read them. No library change.
- Changed, measured on a workstation (2026-11-27, 10 rounds, [results of 2026-11-27](unmeasured-items-results-2026-11-27.md), D1: M01 0.664, M02 0.081, M04 0.933, M05 0.837 and M08 0.107 times their control, each ahead in 10 of 10 rounds; M06, M07 and M09 no difference shown; none slower): the micro-optimizations of the audit of 2026-11-16 (ids read from the batch's descriptors, the id's timestamp decoded through an inline buffer, a 24-byte dispatcher outcome slot, a 60-byte batch descriptor, insert holders kept as values, `Guid.CompareTo` in the purge, no zeroing of the ownership check's scratch space). They change no behaviour and no public member. Each has a control and a candidate in `Princz.Outbox.Benchmark/Benchmarks/Micro`, as do the audit's follow-ups, the changes it left out and twenty ideas found in its review (`N01` to `N21`). The Latchkey CI workflow `micro.yml` runs them in interleaved rounds on the commit-message marker `[benchmark-micro]` and reports per item whether the rounds showed a difference ([how](../../benchmarks/Outbox.Micro/README.md)).
- Changed, measured end to end on a workstation (2026-11-27, [results of 2026-11-27](unmeasured-items-results-2026-11-27.md), D1 and D5). Against `6c89de5`, the commit before these items, one batch of 100 through `OutboxDispatcher` with a publisher that completes at once takes 3,483 ns instead of 6,310 ns (0.556 times, 10 of 10 paired rounds; 0.956 times with a publisher that awaits, below the 5% threshold); the process lane's `Princz` row runs 1.52 times (512 B x 100) and 2.19 times (8,192 B x 100) as fast in four pairings with sample ranges apart; the producer's batch writer allocates 641 to 644 B less per unit of work (-27% to -28%) and `PrinczDispatcher-p4` at batch 1 allocates 810 to 932 B less (-20% to -26%). The base is about eleven days older than head, so this is the branch since then, not these items alone. The micro rounds repeated: 26 of the 30 arms of N02 to N25 ahead in 10 of 10 rounds; N09 0.964 times (launch modes, still a lead); N21 at one message per unit is 4.4% behind in 10 of 10 rounds, below the 5% threshold, so no difference shown (119 ns per operation of 128 messages, about 0.93 ns per message; corrected 2026-12-02: this said it costs about 120 ns for a unit of one message), and takes 0.031 times at 128 messages per unit. What follows is the entry as written: every item whose candidate the micro report of 2026-11-16 marked "apply" (10 rounds on a Ryzen 9 9900X workstation, class `shared`; 5 rounds on the CI VPS in `docs/handover-2026-11-16-micro-results.md`). The figures below are of the benchmark's candidate against its control, often a copy or a model of the library code, not of the library: the dispatcher session and the comparison lanes are the end-to-end check, and neither has run on this change. N09 was faster on the Zen 5 hosts only (CI and an older EPYC VPS showed no difference), so its entry is a lead. Not applied: M02 `DirectRead` (no faster than the applied arm), M12 and M16 (slower), M03 (applied, then reverted, see below), and the left-out items not listed under the next entry.
  - Dispatcher. M23 and N02: a batch's ids are copied in one call per batch (`OutboxMessageBatch.CopyIdsTo`, internal, also behind the Npgsql read batch through an internal interface) and the save's ownership check uses the same copy; a custom message list is still read row by row (6.9 µs to 0.89 µs per 1,024 rows). N03: only the outcome slots a batch used are cleared. N04: a successful publish is classified without fetching its row; classifying a success on a disposed batch no longer throws. N05: `CopyFrom` reserves its payload slab once from the total length; a total above `int.MaxValue` now throws `OverflowException` before copying instead of part-way. N11: the window reads the count once. N12: five clock readings per batch instead of eight; the read, publish, save and rollback duration histograms now meet end to end, so the gaps between phases (starting the batch span, classifying outcomes) are counted in a neighbouring phase, and on the chained-read path publish starts at the transaction start.
  - Producers. N07: `OutboxMessageIds.EnsureTimeOrdered` works on ticks; an absurd `maxClockSkew` or `maxAge` (such as `TimeSpan.MaxValue`) now widens the accepted range instead of throwing `ArgumentOutOfRangeException`. N08: `MessageTypeHelper.GetIdFromType<T>()` caches the id in a generic static field (with a generation that `ClearCache` raised; both were removed since, and the cache is append-only). N09 (lead): the JSON serializer keeps one writer per thread instead of a shared pool; a thread that alternates between serializer instances creates a writer at each switch. N13: `OutboxNotifier.SignalNewMessages` skips the channel's lock while a wake is pending; a producer preempted between the flag and the write delays one wake, bounded by the poll. N19: the batch writer's pooled buffer clears only the inserts the last unit bound. N21: each writer (Npgsql batch, copy and array, EF) reads the clock once per unit of work and accepts later ids up to that reading plus `MaxIdClockSkew`; a clock stepped backwards during a unit admits ids by up to the step (README, "Producer clocks"). With `MaxIdAge` set every id reads the clock.
  - EF Core. N20: the unit of work's commit and dispose share a compare-exchange gate instead of a semaphore; a second concurrent `CommitAsync` now throws `InvalidOperationException` at once instead of waiting for the first ([options.md](options.md)). M14: events bound to a context are value entries in its list, claimed by count at save; ambient events keep their nodes; order and retry semantics are unchanged.
  - Transports. N14: the Confluent Kafka publisher returns the delivery waiter's task on the first try (continuations still run on the thread pool); an unexpected exception before `Produce` now throws instead of faulting the task. N16: its in-flight set is a slot list and the running-produce count is decremented outside the lock, with a full fence on disposal. M11: the Dekaf waiter holds its header state inline. M17: Kafka's type-name bytes are formatted straight to UTF-8. N06: both Kafka publishers and AMQP 1.0 pick content-type and content-encoding bytes by a switch on the stored format, pinned to `OutboxContentTypes` by a test over every enum value. N15: the NATS and AMQP 1.0 publishers run one state machine per publish. N17: the RabbitMQ publisher counts sends with interlocked operations and takes its lock only to republish alone or after disposal. N18: its confirmed channel keeps unconfirmed sends in a ring by sequence number that grows on collision and never shrinks.
- Changed, measured again in the micro rounds of 2026-11-27 (M20 0.944, N01 in batch order 0.040 and shuffled 0.982, M21 0.711 times their control; M18 0.996, launch modes, no difference shown), not separately in the library: four more micro items, chosen from the runs of 2026-11-16 on four hosts (CI, a Ryzen 9 9900X workstation and two EPYC VPSs; `results/runs-comparison.md` is not kept in the repository).
  - Breaking (binary). M20: `OutboxRetry` is 40 bytes instead of 48. It keeps `RetryAfter` as ticks and a flag, with `[StructLayout(LayoutKind.Auto)]`. The constructor, the properties (`RetryAfter` is still a `TimeSpan?` with get and init), `Deconstruct`, value equality, `with` and `ToString` are unchanged in source; the field layout of this public struct changed, so recompile code built against an earlier version. Benchmark `M20_NullableDurationRetry` (Control is the old layout, Packed the library type): ahead on all four hosts by 4% to 8%, faster on one.
  - N01: a save's ownership check first walks the batch once, which proves the confirmed ids and the failures owned and single when each comes in batch order, as the dispatcher sends them. Any other order, a duplicate or a foreign id falls back to the sorted check as before, with the same exceptions. Benchmark arm `GuardedMergeWalk` (a copy of the library code) in `N01_OwnershipWithoutSort`, in order and shuffled; the unguarded walk was 96% faster in order on all four hosts and 4% to 12% slower shuffled.
  - M21: the `DeleteInline` save routes a confirmed id found at the next position in batch order at once, as before; on the first miss it copies the batch's ids once (stack up to 256 ids, pooled above) and searches them as a span. A foreign id still throws `InvalidOperationException`. Benchmark arm `CopyThenIndexOf` in `M21_IdSearch`; the span search over a contiguous array was 20% to 36% faster than the scalar loop on all four hosts, and the library adds the copy.
  - M18: `OutboxMessageIds.GetUnixMilliseconds` no longer zeroes its 16-byte buffer before `Guid.TryWriteBytes` fills it (corrected 2026-12-02: true only since `[SkipLocalsInit]` was added that day; see the entry at the top). Benchmark `M18_SkipInit`: mixed, 9% slower on CI and up to 8% faster elsewhere; a lead.
- Reverted: M03 (waiter arrays sized by the in-flight window), applied in the entry above. Runs on four hosts gained only on Zen 5 and were level or slower on two EPYC hosts. The Confluent Kafka and Dekaf batch publishers again clear their whole rented waiter array at the end of a batch, and the RabbitMQ batch publisher again keeps its confirm waiters in an array indexed by message. No public member or behaviour changes. `M03_WaiterArrayWindow` stays as the record of the measurement.
- Breaking (abstractions), not measured in the library (micro rounds of 2026-11-27: `Presized` 0.807 times the control and 129,128 B against 131,288 B; value rows without presizing 139,352 B): `OutboxDeadLetter` is a `readonly record struct` instead of a `sealed record` (M15), with the same members and JSON shape. Recompile: it is not binary compatible. Code that compares a row with null, uses `OutboxDeadLetter?` as a reference or relies on reference identity must change. `NpgsqlOutboxStore.GetDeadLettersAsync` presizes its list (at most 256 rows), without which the 40-byte values would allocate more than the references they replace when the list grows by doubling (methodology review F3). Benchmark `M15_DeadLetterRows`: 2,726 ns to 1,410 ns and 65,592 B to 41,016 B per 1,024 rows on the workstation, on a presized list.
- Docs: micro-methodology-review-2026-11-16.md, a review of how the micro benchmarks measure and judge, with 20 fixes in order; its section 4 says which are applied. `benchmarks/Outbox.Micro/windows-host.md` and `windows-host.ps1`: the micro run on a Windows workstation.
- Harness, not measured: the micro benchmarks' measurement and judging, after the methodology review. No verdict had been produced with these changes, so the results of 2026-11-16 were judged by the old rules. The run of 2026-11-27 is the first under the new rules: 2,530 processes, none failed; 146 candidate arms, 66 faster, 30 slower, 50 with no difference shown; a recomputation from the raw measurements agrees with `micro.py` in every arm. Two limits it showed: 46 arms are flagged for launch modes, and `micro.py` prints P01 as faster although the A/A arm of the same cases moves from 0.57 to 1.44 times ([results of 2026-11-27](unmeasured-items-results-2026-11-27.md), section 2.3 and D11).
  - Judging. When the ranges of the dispatcher session are apart, they are decided on the gap between them (`min(base)/max(head) - 1`), not on the median gain against a floor that counted the range width again. "Slower" needs as many rounds behind as "faster" needs ahead (`rounds_needed`), not every round. An arm whose round medians differ by more than the noise within a process is flagged "launch modes: owner decides" and kept out of the recommendation, when its per-round gains lie on both sides of the threshold so the modes can move the verdict. "Keep, record as measured" and "reconsider" need 10 rounds or more; the M10 and M24 decisions of the 5-round CI run are re-opened.
  - Calibration. M06, M09 and M20 carry an A/A arm, `ControlAgain`, a second copy of the control. The report lists these arms apart, and a host's class is checked against their per-round ratio spread instead of the control's absolute spread (`dedicated-host.md` and `windows-host.md`, step 7). The thresholds of the classes are still the asserted 5%, 3% and 1% until A/A runs derive them.
  - Dispatcher session. With `OUTBOX_GATES_ROUNDS` above 1 (`ci/micro-measure.sh` sets it to the micro round count) the base and head jobs run one launch per round, next to each other, the first job alternating by round, and the report judges them paired by round.
  - Recorded. `ci/micro-measure.sh` writes the inherited `DOTNET_` and `COMPlus_` variables to `results/micro/environment.txt`; the report prints them and the GC mode and runtime from BenchmarkDotNet's results.
  - Schedule. `MICRO_WARMUP`, `MICRO_ITERATIONS` and `MICRO_ITERATION_TIME` (defaults 6, 12 and 250 ms, as before) let the shorter schedule be compared with the current one; the default changes only after that comparison. The script runs without `flock` where none exists (Git Bash), so the Windows guide needs no stand-in.
  - Arms. M15's `Control` and `ValueRows` build on a list that grows as the store's did and read an error string per row; a third arm, `Presized`, is the library's current code (value rows on a list presized to `Math.Min(limit, 256)`), and the store's presized list is what the saving needs. N02, N03, N19, N20 and M14 run their body 64 times per invocation (`OperationsPerInvoke = 64`) and report per operation, so their figures are not comparable one to one with the run of 2026-11-16. M05 checks the growth in both arms. N07 adds a case with a clock reading per id, N09 gives both arms the library's writer options and parking, N12's control reads the clock eight times on the committed path, and N21 runs at 1 and 128 ids per unit.
  - CI. `micro.yml` allows 180 minutes, which fits 10 rounds (about 2h40m on the hosted runner, estimated from the first run, not measured); more than ten do not fit.
- New probe, run on a workstation on 2026-11-27 (10 interleaved rounds: the owner arm publishes 1.167 times as many messages per second at 1,048,576 B, ranges apart; 1.078 at 65,536 B, ranges overlap; no difference at 512 and 8,192 B; processor time per message not lower at any size, on a clock that steps in 15.6 ms; [results of 2026-11-27](unmeasured-items-results-2026-11-27.md), section 4.6): `benchmarks/Experiments/e16-body-owner` publishes the same bodies with and without `bodyOwner` (RabbitMQ.Client 7.3) and reports processor time, allocation and throughput per payload size. It decides whether `ZeroCopyBody` is worth having. The plan calls it E14; that number was taken.
- Documented, with a pinning test: when a host listens to the `RabbitMQ.Client.*` activity sources, the client replaces the stored `traceparent` header with its own publish span. A no-output propagator on the outbox's connection (`ConnectionFactory.TracingOptions`, new in 7.3) keeps the stored value. See the README, "Guarantees, ordering, tracing and correlation".

- New package, measured for allocation on a workstation (2026-11-27: about 3.8 KB plus the payload per message at batch 1, against 1.1 to 1.4 KB for the AMQP 0.9.1 publisher whatever the payload; throughput not separable from the 0.9.1 rows; [results of 2026-11-27](unmeasured-items-results-2026-11-27.md), section 4.3): `Princz.Outbox.Transport.RabbitMqAmqp10`, the twelfth package, with `RabbitMqAmqp10OutboxPublisher`: a direct RabbitMQ publisher over AMQP 1.0 on `RabbitMQ.AMQP.Client` 1.4.1 (plan). The host owns the connection. It reports the broker's outcome per message: an unroutable message is released (`Unavailable`), a full queue refuses with its name and reason (`Failed`, with `QueueFullRetryDelay` when set), a missing exchange is an `Outage`. It keeps one sender link per routing key, so a target without credit does not hold back the others. A link whose target was deleted, that the client refuses to send on, or that the client gave up recovering is replaced without a restart; a target of one type that is missing (`RoutingKeyForType`) is `Unavailable` for that type only; a failed link open is tried again after one second; and once 128 sends that passed their deadline are with the client on a link, publishes there are an `Outage` until the broker answers (the sends in flight at that moment can add to the 128: it is where the publisher stops handing over, not a cap). An AMQP 0.9.1 reader sees the same properties as from `RabbitMqOutboxPublisher`. Options: `Exchange`, `RoutingKey`, `RoutingKeyForType`, `ContentType`, `Serializer`, `IdFormat` (`RabbitMqAmqp10IdFormat.Text` or `Uuid`), `DeliveryDelayForType` (RabbitMQ 4.4 quorum queues; a classic queue ignores it), `QueueFullRetryDelay`, `MaxMessageBytes` (default `DefaultMaxMessageBytes`, 16 MiB less 64 KiB). It allocates per message and has no batch path. Measure with the `RabbitMQ.AMQP.Client-confirmed-raw-p16` and `-p64` rows of the publishers lane against `RabbitMQ.Client-confirmed-raw-p16` and `-p64`; `Amqp10MessageBenchmark` (`Princz.Outbox.Benchmark`) splits the allocation per message into this library's message build and the client's encode (one Dry run on the shared VM, a lead: about 1.2 KB for the build, and the payload plus about 1.4 KB for the encode).
- Known limit of that package, pinned by a test: RabbitMQ 4.4 answers a message over its `max_message_size` by ending the AMQP session, which `RabbitMQ.AMQP.Client` 1.4.1 shares between all links of a connection and does not replace. Afterwards every publish on that connection is an `Outage` until the host replaces the connection and the publisher. The plan expected only the link to close and a new link to work. That is why `MaxMessageBytes` has a default: a larger row is dead-lettered unsent. With the limit set to null or above the broker's, one such row blocks dispatch again after every reconnect.
- New package, measured for allocation on a workstation (2026-11-27: against the Confluent rows with linger 0 it allocates 263 to 278 B less per message at 512 B and batch 1, and 19 to 44 KB less per batch of 100; throughput not separable, with a median half of Confluent's at batch 100 and 8,192 B or more in one of two runs; [results of 2026-11-27](unmeasured-items-results-2026-11-27.md), section 4.3): `Princz.Outbox.Transport.KafkaDekaf`, the thirteenth package, with `KafkaDekafOutboxPublisher`: a Kafka publisher on Dekaf 1.29.0, a Kafka client written in C#, beside the Confluent one, which is unchanged (plan, evaluation). It sends the same records under the same header names (`KafkaDekafOutboxHeaders`), implements the batch path, and retries an interrupted record alone on a second producer, one record at a time. The constructor takes a delegate over Dekaf's `ProducerBuilder` and connects to nothing; the first publish starts the producer. Options: `Topic`, `TopicForType`, `ContentType`, `Serializer`, `KeyByCorrelationId`, `MaxMessageBytes` (1 MiB less 16 KiB: Dekaf cannot send a larger request). Known limits, each in the README: tested against Kafka 4.4.0 only; no message over 1 MiB; a second `traceparent` on singly published records when the host listens to the `Dekaf` activity source; a batch or isolated send can pass its deadline by the client's maximum block; no `transactional.id`. Ways to measure it: `Dekaf-confirmed-raw-*` (publishers lane), `PrinczDispatcher-kafkadekaf-*` (broker lane), the probe `benchmarks/Experiments/e17-kafka-clients` and `KafkaClientMessageBenchmark`.
- Found while building it, in Dekaf 1.29.0, and worked around: with a linger of 0 the client's delivery-handler send leaves a partial batch open while an earlier batch is in flight and sends it only on a periodic pass. Sixteen concurrent callers of the bare client then made 400 to 800 messages per second where its awaited send made 20,000 to 50,000 (shared VM). The publisher uses the awaited send for single publishes and flushes after each run of a batch.
- Fixed in that package (review of `74d5d20`): a `TopicForType` that throws now fails its own message (`Failed`, with the exception's text), as on the Confluent publisher. Before, the exception left `PublishAsync`. On the isolated producer it also kept that producer's turn, so every later `PublishAloneAsync` waited until its deadline and reported `NotSent` for as long as the publisher lived. In a batch it discarded the results of the records already handed over and never returned their waiters to the pool. A batch that ends in any exception now lets go of the records it handed over.
- Changed in that package: with `KeyByCorrelationId` the publisher asks Dekaf for librdkafka's default placement (`PartitionerType.ConsistentRandom`: CRC32 of the key), so a correlation id lands on the partition the Confluent publisher puts it on. Dekaf's own default is Murmur2, as the Java client's; on a six-partition topic it put 43 of 48 keys on another partition than the Confluent publisher did, in the test that now pins the placement. The configuration delegate can choose another partitioner. Without `KeyByCorrelationId` nothing changes: records without a key stay on Dekaf's default.
- Known limit of that package's batch path, not measured (E17 ran on 2026-11-27 and gave no sample: the broker did not answer within 20 s in both runs): the flush after each run of a batch is the producer's, not the batch's. Before it seals, Dekaf 1.29.0 waits until every record batch the producer holds has left it, on any partition and from any caller. With several dispatch lanes on one publisher (`OutboxOptions.BatchPublish` on) a batch therefore waits for the other lanes' sends, and a slow partition holds back batches for the others, while the batch's transaction holds its row locks. A window of awaited sends does not have this; it is what the dispatcher does with `BatchPublish` off. E17 measures both: `--paths batch,window --lanes 1,4`, with and without `--slow-neighbour`. Lead from the shared VM (512 B, four lanes, 16 in flight; 2 to 4 rounds, not a decision): 34,600 against 47,500 messages per second without the neighbour, and 11,200 against 21,800 with it, where the time of one batch was 34 ms against 17 ms at the median. If the owner's run agrees, `PublishBatchAsync` becomes that window.
- Harness (E17): topics are created and deleted by a second process, so with `--arm` one client is alone in the measuring process; before, a Confluent admin client with its native library and threads stayed alive in it, also for `--arm dekaf`. New: `--lanes`, the `window` path, `--slow-neighbour` (a second topic with `flush.messages=1` kept busy through the same publisher), `--traced`, the time of one batch or message at p50, p95 and p99, private bytes and GC committed bytes beside the working set, each at the end of a run and at its highest during it, and `memory.csv` with the process before a client exists, idle, drained and after disposal.
- Harness (comparison lanes): `Dekaf-confirmed-raw-fsync-batch-p16` is now `Dekaf-confirmed-raw-linger5-fsync-batch-p16` and lingers 5 ms, as its Confluent pair does; the two differed in linger. New broker row `PrinczDispatcher-kafka-linger0-p16`, the pair of `PrinczDispatcher-kafkadekaf-p16`, which had none.
- Harness: the publishers lane takes `OUTBOX_COMPARISON_PUBLISHERS`, a comma-separated list of row-name beginnings, so the Kafka rows of both clients run alone against Kafka only.
- Changed, not measured against the code before it (2026-11-27: `Amqp10MessageBenchmark` on head gives 920 B per built message with a text id and 792 B with a uuid, whatever the payload; the publishers rows against `df3522e` show no difference): the AMQP 1.0 publisher builds one header, one annotation set per type id and one content-type symbol per distinct text, and shares them between messages; a message with a delivery delay keeps annotations of its own. By the objects' layout that is about 300 B less per message; `Amqp10MessageBenchmark.Build` measures it. The review of `74d5d20` reports 328 B less per immediate message and 72 B less per delayed one against the parent commit (construction only, .NET 10.0.15 on Windows x64, 100,000 builds, two runs; its probe is not in the repository). The client only reads these sections when it encodes (AMQPNetLite 2.5.4), which the package remarks ask to check again on an update.
- Changed, not measured: after a zero-copy send kept a batch's slab (`ZeroCopyBody`), the reused batch rents its next slab at the size it handed over (at most 1 MiB), where it started from 128 bytes and copied the payloads again at each doubling. The `-zerocopy` rows of the publishers lane measure it. It saves rents and copies, not memory: after one large batch a lane rents up to 1 MiB for the next batch, however small, while the slab it handed over is still with the client. A burst followed by sparse traffic is the case to measure before calling it a gain. On 2026-11-27 the `-zerocopy` rows showed no difference against their controls up to 51,200 B (allocation within 4.3%, except `-zerocopy-batch-p16` 8,192 B x 1 at +224 B); the burst case is still not measured.
- Corrected: the documented limit of the AMQP 1.0 publisher's abandoned sends. 128 is where the publisher stops handing sends to a link, not a cap: sends already with the client can pass their deadline too, so a link can hold 127 plus the sends in flight at that moment. README, `options.md` and the class remarks say so, and a test pins it. The code did not change.
- Corrected: the per-type delegates (`RoutingKeyForType`, `DeliveryDelayForType`) are asked when a type id is first published and can be asked more than once when two publishes see it first together, so they must give the same answer for the same type id. The docs said "once per type id".
- Internal, no behaviour change: the type-name text and the content-type rule of the direct publishers live in one place in the core (`OutboxWireText`); the AMQP 1.0 publisher's two publish methods share one body.
- Harness: the sample-app benchmark's drain counts an order event whose publish outcome was not saved by the deadline as missing, so that run exits with 2 where it reported success with the sample left out. The comparison CI check (`ci/comparison-decide.sh`) now runs for a change in any transport package or in the Abstractions; a change confined to `Princz.Outbox.Transport.RabbitMqAmqp10` skipped it.

- Breaking (packages): the library is split into eleven packages, named by category and then technology (plan and decision record).
  - `Princz.Outbox.Abstractions` (new): `IOutboxEvent`, `OutboxEvent`, `IOutboxCorrelated`, `OutboxMessageIds`, and the interfaces of the store, read batch, retention, publisher, notifier, serializer, unit of work and inbox repository with their data types. It references the ULID package and nothing else.
  - `Princz.Outbox`: the dispatcher, the hosted services, options, telemetry, the type registry and the System.Text.Json serializer. It no longer references Npgsql, EF Core, MassTransit, RabbitMQ.Client or MemoryPack.
  - `Princz.Outbox.Persistence.Npgsql`: the Npgsql stores, writers, retention, partitioning, notifiers and inbox repository, with `outbox.sql` and `outbox-split.sql`.
  - `Princz.Outbox.Persistence.EFCore`: `OutboxDbContext`, the mappings, both migration sets, the interceptor, the EF unit of work and the EF inbox repository. It references the Npgsql persistence package.
  - `Princz.Outbox.Transport.RabbitMq`: `RabbitMqOutboxPublisher`. `Princz.Outbox.Transport.MassTransit`: `MassTransitOutboxPublisher` and `InboxConsumer<T>`.
  - `Princz.Outbox.Serialization.MemoryPack` (new, from the core), `Princz.Outbox.Serialization.MessagePack` (was `Princz.Outbox.MessagePack`) and `Princz.Outbox.Compression.Zstd` (was `Princz.Outbox.Zstd`). The MemoryPack and Zstd packages reference the Abstractions only. The `integrations/` folder is gone; every package is a folder at the repository root.
  - The packages other than Abstractions see each other's internals and must be upgraded together.
- Breaking (namespaces): a namespace is now its package's name, and every old namespace is gone. `Princz.Outbox.Abstractions` and `Princz.Outbox` share the namespace `Princz.Outbox`; the migrations are in `Princz.Outbox.Persistence.EFCore.Migrations` and `.Migrations.Split`. Replace the old `using` lines (`Princz.Outbox.Outbox.*`, `Princz.Outbox.Inbox*`, `Princz.Outbox.Serialization`, `Princz.Outbox.Telemetry`, `Princz.Outbox.Utils`, `Princz.Outbox.EFCore`) with `using Princz.Outbox;` and one line per package used. `Princz.Outbox.Serialization.Zstd` is now `Princz.Outbox.Compression.Zstd`. Inside a namespace under `Princz.Outbox.Persistence` or `Princz.Outbox.Transport`, write `global::Npgsql` or `global::MassTransit` where a name is qualified by the driver's namespace.
- Breaking (logging): log categories are full type names, so they changed with the namespaces, for example `Princz.Outbox.Outbox.BackgroundService.OutboxDispatcher` is now `Princz.Outbox.OutboxDispatcher`. Update category filters in logging configuration. The meter and activity source names (`Princz.Outbox`) are unchanged.
- Breaking (migrations): the two model snapshots name the entities by their new full names. The migration ids and the SQL they generate are unchanged, so an existing database needs nothing.
- CI: `Outbox.Gates` compiles one harness source against the base commit's library and the head's. It imports the old and the new namespaces, and `BaseCommitNamespaces.cs` declares the old ones as empty, so it builds against a base commit from either side of the rename. Delete that file and the old imports once the base has the new namespaces.
- Breaking: `AddOutboxDispatcher` (and so `AddOutboxServices<T>` and `AddNpgsqlOutboxServices`) no longer registers `MassTransitOutboxPublisher` when no publisher is registered. A MassTransit host calls the new `AddMassTransitOutboxPublisher()`; a publisher registered before it wins. Without any `IOutboxPublisher`, resolving `OutboxDispatcher` fails with an error that names `IOutboxPublisher`. That stops the host at startup only when the service provider is validated on build; otherwise the host starts, dispatches nothing, and the workers log the error and try again.
- Breaking: `IInboxProcessingSession.DbContext` is no longer an interface member, because the contracts do not reference EF Core. New in `Princz.Outbox.Persistence.EFCore`: `IEFCoreInboxProcessingSession : IInboxProcessingSession` with a non-null `DbContext`, and an extension property `DbContext` on `IInboxProcessingSession` that returns it, or null for any other session. A handler that reads `session.DbContext` compiles once it imports that namespace. An own `IInboxProcessingSession` implementation drops the member, or implements the EF interface.
- Breaking: registration methods moved with their packages. `AddNpgsqlOutboxServices`, `AddOutboxListenNotify`, `AddOutboxWalWatcher`, `AddOutboxCompletion`, `AddOutboxStorageLayout` and `AddOutboxPartitioning` are on `NpgsqlOutboxServiceCollectionExtensions`; `AddNpgsqlInboxServices` is on `NpgsqlInboxServiceCollectionExtensions`; `AddOutboxServices<T>` is on `EFCoreOutboxServiceCollectionExtensions`; both `AddInboxServices` overloads are on `EFCoreInboxServiceCollectionExtensions`; `AddMemoryPackSerializer` is on `MemoryPackOutboxServiceCollectionExtensions`. `InboxServiceCollectionExtensions` no longer exists.
- New: `OutboxMessageIds.GetUnixMilliseconds(id)` and `OutboxMessageIds.EnsureTimeOrdered(id, now, maxClockSkew, maxAge)` are public, so a storage or publisher outside the library can read an id's time and hold the time-ordered rule the built-in writers hold.
- New: `Princz.Outbox.Transport.Kafka` (not measured for acceptance) provides `KafkaOutboxPublisher`, `KafkaOutboxPublisherOptions` and `KafkaOutboxHeaders`. It publishes stored bytes with per-record delivery reports. The dispatcher retries records affected by a shared broker batch through `PublishAloneAsync`. `OnError` exposes producer diagnostics on the poll thread. Broker acknowledgements are required, and Kafka transaction configuration is unsupported. `message.timeout.ms` defaults to 20 seconds (librdkafka's own default is 5 minutes) unless the caller sets it or `delivery.timeout.ms`, so a stalled broker does not keep one queued copy for each time the dispatcher sends a row again. `KafkaOutboxPublisherOptions.KeyByCorrelationId` (off by default) sends a row's correlation id as the Kafka key; without it the key is null. A missing or unauthorized topic is `Unavailable`, not an outage: with `TopicForType`, the rows of one bad topic are charged and dead-lettered while the other topics keep publishing, and with every topic bad nothing is charged. A reported `InvalidMsg` or `InvalidMsgSize` on the shared producer is `Interrupted`, so one bad record does not dead-letter the records that shared its batch. A thread keeps its last payload array (up to 1 MiB) and the one before it when that one is 16 KiB or less, so a message whose length matches neither allocates its payload copy, because Confluent sends only whole arrays (N24).
- New: `Princz.Outbox.Transport.Nats` (not measured for acceptance) provides `NatsOutboxPublisher`, `NatsOutboxPublisherOptions` and `NatsOutboxHeaders`. It publishes stored bytes over a host-owned NATS connection, requires a JetStream PubAck and sends the row id as `Nats-Msg-Id` for deduplication within the stream's configured window. A store the stream refused (err_code 10077, a stream or per-subject limit with `DiscardNew`) and a duplicate id still being stored (10158) are `Unavailable`: charged only when another message of the batch was published, and neither stops the batch.
- Breaking (internal): `NpgsqlPooledOutboxStore` and `NpgsqlLaneOutboxStore` take a `Func<NpgsqlConnection>` (an unopened connection to clone) where their internal constructors took a `Func<DbContext>`; `EFCoreOutboxStores.ConnectionTemplate` builds it from a context factory. `OutboxLayoutSql.LayoutOf(IModel)` is now `OutboxModelLayout.Of(IModel)` in the EF package.
- Breaking (dependencies): the library references `MassTransit` instead of `MassTransit.RabbitMQ`; a host that calls `UsingRabbitMq` must reference `MassTransit.RabbitMQ` itself. `Ben.Demystifier` and the unused `Polly.Core` are no longer referenced, so neither arrives transitively.
- Breaking (logging): `InboxConsumer` no longer logs a failed handler at Error ("Unexpected error while consuming message", with a demystified exception) before rethrowing; the exception still propagates to MassTransit, which logs and faults the delivery. The handler duration is still recorded on success and failure. A skipped duplicate is logged at Debug instead of Warning (still counted in `inbox.duplicates_detected`).
- Breaking: the two `ServiceCollectionExtensions` classes are renamed `OutboxServiceCollectionExtensions` (`Princz.Outbox.Outbox.BackgroundService`) and `InboxServiceCollectionExtensions` (`Princz.Outbox.Inbox`). Extension-method calls compile unchanged; only static-method calls and reflection break.
- Breaking: `AddNpgsqlInboxServices(dataSource)` no longer registers `dataSource` as a singleton `NpgsqlDataSource`; register it yourself if other services resolve it.
- Breaking: `MessageTypeHelper.GetIdFromType` throws `InvalidOperationException` naming the type and `MessageTypeHelper.Add` instead of `KeyNotFoundException` for an unregistered type.
- Breaking: `OutboxConstants` is removed (unused). The `Princz.Outbox.SampleApplication` project (an unrelated web template) is deleted.
- Retention prepares each purge DELETE once per purge call; a stored error is re-encoded only when it holds a surrogate.

- Changed, not measured in the lanes (asked for by the owner on 2026-11-12): a batch no longer creates three time-limit sources. `OutboxDispatcher` takes the limit of each phase (read, publish, save) from a reused `OutboxPhaseDeadline` (internal): a source that did not fire is reset with `CancellationTokenSource.TryReset`, which succeeds only when its timer can no longer fire, and a source that fired is replaced, so its token stays canceled. The limits themselves are unchanged (`BatchReadTimeout`, `PublishBatchTimeout`, 30 seconds for the save, 5 seconds of grace for the save after a host stop). Behaviour change for a custom publisher or store: the `CancellationToken` of a call is valid until that call returns, and the next phase or batch may get the same token, so one kept for work that outlives the call can be canceled by a later limit (`IOutboxPublisher`, `IOutboxStore.ReadBatchAsync`); the built-in publishers and stores keep none. Verified by tests, not by a lane: a warm dispatch of 100 messages with an allocation-free store and publisher allocates nothing, where it allocated 432 B (464 B with a host token) (`OutboxDispatcherAllocationTests`, `OutboxDispatcherWindowTests`); `OutboxPhaseDeadlineTests` holds the race of a limit that passes while its phase stops. Not measured: the process lane's allocation and rate against the previous commit. To measure: `BatchTimeLimitBenchmark` (`Princz.Outbox.Benchmark`, fresh sources against the reused limit), and `Outbox.Comparisons --process` against a checkout of the commit before this change, as in `benchmarks/Outbox.Gates/README.md`. The run of 2026-11-27 does not cover this entry: its base `6c89de5` is newer than this change (`f7613c2`), so both sides had it. The base to use is `f7613c2~1`.
- Changed, measured (2026-11-27, `AmqpTypeNameBenchmark`, three launches: 32 B to 0 B per message for type id 9102, 0 B both for type id 1; the times are below 3 ns and not resolved): `RabbitMqOutboxPublisher` makes the AMQP `type` string once per type id (both the single and the batch path) instead of formatting the id for every message. This saves a string per message (32 B for a four-digit id) only for a type id of 300 or more, or a negative one: the runtime already keeps the strings of 0 to 299, so smaller ids never allocated. The publishers lane sends type id 1 and cannot show it; `AmqpTypeNameBenchmark` (`Princz.Outbox.Benchmark`) measures it for ids 1 and 9102.
- Changed, not measured: EF no longer reads `retry_count` back after it inserts an outbox row. The mapping had only `HasDefaultValue(0)`, and a default alone makes EF treat the column as store-generated: it left the column out of the `INSERT` and added `RETURNING retry_count`, one extra result row per event (not an extra round trip). The mapping now also says `ValueGeneratedNever()`, so the interceptor and `EFCoreOutboxUnitOfWork` send the 0 and read nothing back. The column keeps `DEFAULT 0` for the Npgsql writers and for raw SQL, so the schema is unchanged and there is no migration; both model snapshots lose the property's `.ValueGeneratedOnAdd()` line. A context of your own that maps the outbox (`AddOutboxEntities`) and has its own migrations needs nothing: EF reports no pending model changes against a snapshot that still has the line (`HasPendingModelChanges`, checked with the old snapshots of both layouts), and the next `dotnet ef migrations add` drops the line from your snapshot with nothing for it in `Up`. Verified by a test that failed before the change (`OutboxInterceptorLifecycleTests.AmbientMessage_Saved_InsertsTheOutboxRowWithoutReadingItBack`). Not measured on a quiet host. To measure: `EfInsertOutboxMessagesBenchmark` (`Princz.Outbox.Benchmark`; the old mapping is the control in the same build, and the benchmark refuses to run if the two mappings stop differing), and the place-order phases of `benchmarks/Outbox.SampleApps` against a checkout of the commit before this change.

  One run so far, a lead and not a measurement: CI's `benchmarks-dry` job at `fcb2f73`. The type's own attributes override the dry job, so it ran 3 warmups and 15 iterations of 100 saves. The runner was a shared 2-core host with workstation GC.
  - **Time:** the new mapping was faster at 5, 10 and 100 rows per save and slower at 1 row. Mean ms per save, old mapping against new: 1 row 1.77 / 2.15, 5 rows 3.44 / 2.96, 10 rows 4.15 / 3.55, 100 rows 13.79 / 9.07. Every pair overlaps within its error of ±30–50%, and BenchmarkDotNet called the old mapping's 5- and 10-row cells bimodal.
  - **Allocation:** the same within about 1% at every size (21.43 against 21.18 KB at 1 row, 1,498.82 against 1,514.94 KB at 100 rows). The change saves no allocation.
- Breaking (CI): CI moved from GitHub Actions to Latchkey CI. `.github/workflows/{tests,benchmarks,gates}.yml` are replaced by `.latchkey/workflows/` files of the same names, with their longer steps in `ci/`. What differs:
  - Labels are not readable, and `labeled` starts nothing. `benchmark-base-broken`, `benchmark-gates` and `benchmark-experiments` are now markers in a commit message of the pull request (`[benchmark-base-broken]` and so on), or the gates workflow is started by hand.
  - `paths:` filters are not supported, so each workflow has a `decide` job (`ci/*-decide.sh`) that diffs the change against its base and skips the other jobs (not billed) when it reaches none of the old paths.
  - Reports go to the job log instead of a step summary; artifacts are on the run page for 7 days instead of 90 days.
  - `concurrency` with `cancel-in-progress` is gone: a new push no longer cancels the running measurement.
  - Comparison and gate jobs start PostgreSQL and RabbitMQ with `docker run` (`ci/services.sh`, containers `outbox-postgres` and `outbox-rabbitmq`), because Latchkey service containers take no health check and no loopback-only port, and `reset-ci.sh` needs the containers by name. The base commit is checked out at `$HOME/outbox-base`, not `../base`.
  - The gates workflow runs on a Latchkey `small` runner (2 vCPU); the `BENCHMARK_RUNNER` and `BENCHMARK_HOST_CLASS` repository variables are gone, so a different runner or host class is an edit of `runs-on:` and `HOST_CLASS` in the file.
  - Not run on Latchkey yet: none of the three workflows has run there, so nothing here is verified on a runner.
- CI: the comparison workflow's allocation gate (`compare_results.py`) warns and does not fail when the base commit's two lowest samples of a cell are further apart than the limit. The 8 KB read cells failed three runs on unchanged read code: Npgsql allocates per payload read that waits for the socket, so their lowest sample moves between 7 KB and 30 KB on one commit. See `docs/performance/decision-gates-2026-11-12.md`.
- Measured on 2026-11-12 and decided by the owner. The entries below carry their item number (B1, C1, C2, E1, A1, A2). The numbers are in [experiments-2026-11-12-pr10.md](experiments-2026-11-12-pr10.md) (one quiet host, measured before the window fix) and [decision-gates-2026-11-12.md](decision-gates-2026-11-12.md) (five runs of the CI workflow "Decision gates" on a shared runner). What stayed unmeasured is in [not-measured-2026-11-12.md](not-measured-2026-11-12.md). The workflow's checks for these items are removed; it now only compares duplicates after a broker stall against the base commit (label `benchmark-experiments`):
  - Changed, kept (B1): the dispatcher no longer publishes through `Parallel.ForAsync`. It starts every publish on the dispatching thread and keeps at most `PublishParallelism` unfinished in a reused window. A publish that completes synchronously costs nothing more; any finished publish frees its place, so a slow message still holds back only itself. `PublishParallelism` keeps its meaning. A dispatch whose publishes all complete synchronously now completes synchronously itself. Measured: 688 B per batch against 1,168 B in every run; the process lane 1.18x at 512 B (6 of 10 rounds, ranges overlap) and 1.63x at 8 KB (10 of 10) on the quiet host, and a median 7% to 35% ahead of the previous build in CI, ahead in 8 to 10 of 10 rounds. When publishes complete later, speed is level and the BenchmarkDotNet session allocates 1.5x the previous build's (20 KB to 30 KB per batch of 100); two rounds with a real broker did not show that.
  - New, opt-in (C1): `OutboxOptions.BatchPublish` (default false) and `IOutboxBatchPublisher : IOutboxPublisher`, with `PublishBatchAsync(messages, results, maxInFlight, ct)`. With the option on, the dispatcher hands such a publisher every batch of more than one message in one call and reads one `OutboxPublishResult` per message; with it off, and for other publishers, nothing changes. `RabbitMqOutboxPublisher` implements it: a batch goes out on one channel, as many messages as the limit allows back to back under one hold of the send lock and one read of the sequence number, and the confirmations are read in sending order. Per-message results, mandatory returns, nacks and `PublishAloneAsync` isolation are unchanged. With the option on, a batch's in-flight messages share one channel, so a message that closes it interrupts up to `PublishParallelism` messages of its batch (per message: those that shared one of the four channels). The batch then continues on a replacement channel. Measured: its gate (parallelism 16 reaching the per-message rate at 64) was not met, 0.79x on the quiet host and 18% to 26% behind in CI. It allocates 10% less per batch at parallelism 16 and 28% less at 64, and is about 1.1x its per-message twin at 64 and level at 16. Duplicates after a broker stall on this path (corrected 2026-12-02; this said "not measured"): measured once before the option existed, run #6 of 2026-11-12 (GitHub-hosted, 2 vCPU), up to twice `PublishParallelism` (32 at 16, 100 to 128 at 64); the comparison with the per-message path is owed (plan A3). Rows: `PrinczDispatcher-p16-batch` and `-p64-batch` against `PrinczDispatcher-p16` and `-p64`, and `RabbitMQ.Client-confirmed-raw-batch-p16` against `-p16` and `-p64`.
  - New, opt-in (C2): `OutboxOptions.ClaimWithSave` (default false), `IOutboxReadBatch.SaveAndReadNextAsync(confirmed, failures, batchSize, ct)` and `OutboxSavedAndNext`. With the option on, while a lane drains, a full batch's save also claims the lane's next batch in the same round trip (outcomes, `COMMIT`, `BEGIN`, a marker row, the claim), so each further batch costs one database round trip instead of two. If the claim fails after the commit, the save is still reported as committed and the lane reads as usual. The interface default saves and claims nothing, so custom stores are unaffected. A claimed batch that is not dispatched (an outage, an error or a stop came first) is rolled back. `outbox.read_duration` is recorded only for batches that were read on their own. Measured: its gate (10% at a round trip of 0.5 ms or more) was not met, 1.09x with one lane and 1.03x with four at 0.66 ms on the quiet host, level on localhost, 1% to 5% in CI at 0.76 ms. Not measured: a round trip of 1 ms or more, where it should pay. Arms: `Outbox.Tuning --stage chain`.
  - Changed, kept (E1): `NpgsqlInboxRepository.BeginProcessingAsync` returns null for a duplicate as soon as the insert reports the conflict. The rollback of its empty transaction and the return of its connection finish in the background, so the connection is busy as long as before. The EF repository is unchanged. Measured: 1.10 ms against 1.77 ms with 0.5 ms added to the database's replies (ranges apart, 6 of 6 rounds), no gain on localhost, and 33% to 42% ahead of `Wolverine-store` in CI. About 350 B per duplicate.
  - New, opt-in (A2): `OutboxSchema.ChurnFillFactorSql(layout, fillFactor)` returns the `ALTER TABLE ... SET (fillfactor = n)` statement for the table dispatch updates. Nothing runs it by default; see [storage-layouts.md](../storage-layouts.md). Measured: the gate to ship is not met (6% less WAL at most with 30-second checkpoints); with checkpoints five minutes apart fillfactor 70 wrote 19.5% less WAL for a heap 1.23x as large (one run), so it stays an option for rows near 1 KiB.
  - Kept (A1), harness only: the comparison rows `Princz-delete` and `Princz-split`. Delete on complete is level with Wolverine (1.11x, 7 of 10 rounds) and 1.54x ahead of Erickson at 512 B x 100; at 8 KB it is 1.5x slower than marking processed.
  - New (D1): `Outbox.Tuning --read-split` splits a one-message read into an empty round trip, the claim as the server times it, a pool rent, client work and the rollback of an unsaved batch. It is a probe for a quiet host, not a benchmark stage. Measured: 0.084 ms per read with the dispatch settings, so nothing in the library to change.
  - Benchmarks: the end-to-end rows `PrinczDispatcher-p4`, `-p16` and `-p64` run the defaults again (one publish call per message), and the batch path has its own rows, `-p16-batch` and `-p64-batch`. Between `1f3f6fd` and this change the plain rows ran the batch path and the per-message rows were named `-permessage`; the two write-ups of 2026-11-12 use those names. `Outbox.Tuning --stage chain` and E3 (`--batch-publish`) select the paths through the options, and the harness wrappers `PerMessagePublisher` and `UnchainedStore` are gone.
- New: an optional WAL watcher, `AddOutboxWalWatcher(connectionString)` (`NpgsqlWalOutboxNotifier`). It wakes a dispatcher in another process from PostgreSQL's write-ahead log through a logical replication connection with a temporary slot, so producers send no NOTIFY. It only signals; rows are still claimed from the table. Needs `wal_level = logical` and a role with `REPLICATION`. Experiment E13 ([experiments-2026-11-10-e13.md](experiments-2026-11-10-e13.md)) measured NOTIFY inside the producer transaction at 0.08x and the watcher at 0.92x of the commit rate with no wake-up path, at 100 concurrent producers. That result moved the library's NOTIFY out of the producer transaction (see the notifier entry below): sent after the commit it showed no producer cost the test machine could resolve, and it wakes the dispatcher about 0.7 ms after the commit returns.
- New: a storage seam and an optional `Split` layout ([docs/storage-layouts.md](../storage-layouts.md)). `OutboxStorageLayout { SingleTable, Split }` is chosen when the database is created: `outbox-split.sql` or the `OutboxSplitDbContext` migrations create `outbox_message_records` (immutable, written once) and `outbox_message_state` (mutable); `AddOutboxStorageLayout(layout)` selects it on the Npgsql path (`NpgsqlOutboxStore.Layout` on a store built by hand), and the EF path reads it from the context's model. There is no conversion between layouts. Whether Split becomes the default, and for which payload sizes it is recommended, is decided by E12 (`benchmarks/Experiments/e12-split-layout`): SingleTable stays the default; Split is recommended at 1-4 KiB payloads ([E12 core results](experiments-2026-11-10-e12.md)).
- Breaking: `OutboxMessageEntity` no longer carries `[EntityTypeConfiguration]`; a bring-your-own context that relied on discovering it through a `DbSet` must call `modelBuilder.AddOutboxEntities(layout)` (deriving from `OutboxDbContext` / `OutboxSplitDbContext` does it). The mapping now comes from `OutboxDbContext.OnModelCreating`, so a derived context that overrides `OnModelCreating` must call `base.OnModelCreating`; if it does not, the outbox store throws at startup, because the model no longer maps `outbox.outbox_messages` or `outbox.outbox_message_records`. `OutboxDbContext.StorageLayout` is virtual.
- Breaking: `OutboxCleanupService` is no longer generic and purges through the registered `IOutboxRetention` (new; the built-in stores implement it, and `PurgeAsync` returns `OutboxPurged`). A custom `IOutboxStore` must also register an `IOutboxRetention`, or cleanup fails at resolve. `AddOutboxCleanupService()` is non-generic; `AddOutboxCleanupService<T>()` forwards to it.
- Breaking (internal): the SQL constants that lived on `NpgsqlOutboxStore`, `NpgsqlOutboxCommands`, `NpgsqlArrayWriteBuffer` and `OutboxCleanupService` moved to `OutboxLayoutSql` (one instance per layout). Code reading them through `InternalsVisibleTo` or reflection must follow.
- E12 harness (`benchmarks/Experiments/e12-split-layout`) and new `PgDiagnostics` probes (pg_walinspect per record type, pgstattuple of heaps and TOAST, pgstatindex, pg_stat_io / pg_stat_slru / pg_buffercache snapshots, 5 ms pg_stat_activity sampling). `NpgsqlOutboxStore.GenericPlans` is an internal switch for its `-gen` arm only.
- Breaking (REVISION 6, physical schema; recreate the schema): no foreign keys in the outbox tables (the `type_id` FK and, under Split, EF's `state.id -> records.id` link are gone; `OutboxMessageEntity.Type` is removed), no foreign-key-convention indexes anywhere in the model (`AddOutboxConventions`, which the shipped contexts call, removes EF's `ForeignKeyIndexConvention` model-wide, so the entities of a derived or bring-your-own context lose their automatic FK indexes too; add `HasIndex` explicitly where a foreign key needs one, and expect `DropIndex` operations in your next migration), and no processed indexes (`IX_outbox_messages_processed`, `IX_outbox_message_state_processed`). Retention walks the primary key by id range below the new `outbox.id_upper_bound(cutoff)` (which replaces `outbox.time_bound`), keyset-paged: PurgeProcessed/PurgeFailed take `$4`, the resume-after id, and return the deleted ids. The Split fresh index is `(id)` on state. Primary keys use btree `fillfactor = 100`; the churn table has `vacuum_truncate = off` and row-count autovacuum settings, records `vacuum_truncate = off` (partitions get them too). What EF cannot express is `OutboxSchema.PostCreateSql(layout)`, run by a new hand-written last migration in each set (`OutboxPostCreate`, `OutboxSplitPostCreate`, replacing the `message_time` ones); run it yourself after `EnsureCreated`. Both squashed migrations and `.sql` scripts are regenerated.
- Breaking: `OutboxCompletion { MarkProcessed, DeleteMessage }` replaces delete on complete. `AddOutboxDeleteOnComplete()` is now `AddOutboxCompletion(OutboxCompletion.DeleteMessage)`, and `NpgsqlOutboxStore.DeleteOnComplete` is `Completion`. A third mode, `DeleteState` (Split only), was removed before release: E12 measured 10.6% less WAL than MarkProcessed against a required 15%.

- New (REVISION 4): optional id-range partitioning for both layouts ([docs/storage-layouts.md](../storage-layouts.md)). Run `OutboxPartitioning.EnableSql(layout, interval, ahead)` once on a new, empty database and call `AddOutboxPartitioning(interval, ahead)` in every process; retention then drops whole partitions instead of deleting rows. Partitioned tables have no foreign keys. New: `NpgsqlOutboxStore.Partitioning`, `TimeProvider` and `Logger`; `OutboxOptions.MaxIdAge` (writers reject ids older than now - MaxIdAge; `AddOutboxPartitioning` sets 1 day when null; every writer and the EF interceptor take an optional `maxIdAge`); the `outbox.partition.headroom` gauge; a startup schema check (`OutboxSchemaCheck`, registered by both store registrations) that fails startup on a schema the store cannot serve and logs Critical for unmaintained partitions. `OutboxPurged` gains `PartitionsCreated` and `PartitionsDropped` (defaulted, source compatible). `OutboxCleanupService` now also runs once at start.
- Changed SQL (both modes): Retry adds `AND m.id = ANY(@retry_ids::uuid[])`, the Split DeleteComplete's records delete adds `AND r.id = ANY(@completed::uuid[])`, and PurgeProcessed/PurgeFailed take `$3`, an exclusive upper id bound (all ones on plain tables). The Split claims read the record through `CROSS JOIN LATERAL (... LIMIT 1)`, which keeps a nested loop on the records PK at large batch sizes (a plain join hash-joined every records partition at limit 1000).
- Breaking (REVISION 5, no existing databases): every legacy-compatibility path is gone. `OutboxContentFormat.Unknown` is removed (formats start at `Json = 1`), `content_format` and `content_encoding` are `NOT NULL` with no default, and nothing sniffs bytes any more: `IOutboxSerializer.GetContentType(format)` lost its data argument, `RabbitMqOutboxPublisher` no longer labels unmarked rows from their bytes (an unmapped format is `application/octet-stream`), and `MessagePackOutboxSerializer` no longer reads `PBOXMPK`-prefixed bodies (`PrefixedContentType` is removed). `OutboxStoredMessage`, `OutboxMessageBatch.Add` and `OutboxMessageEntity` require the format and encoding. `OutboxLayoutSwitch` is removed: choose the layout when the database is created; changing it means a new database.
- New columns (immutable, so on `outbox_messages` or, under Split, `outbox_message_records`): `traceparent text NULL CHECK (octet_length = 55)` and `correlation_id uuid NULL`; NULL costs no bytes. Every writer stores the W3C traceparent of `Activity.Current` when it is recorded (the EF interceptor captures it when the message is added), and the `CorrelationId` of events implementing the new `IOutboxCorrelated`. Claims return both after the content columns; `OutboxStoredMessage` gains `TraceParent` and `CorrelationId`. The batch insert binds them only for rows that have them, so an untraced row costs no parameter.
- `RabbitMqOutboxPublisher` sends a `traceparent` header (traced rows only), the AMQP `correlation-id` (correlated rows only) and the AMQP `timestamp` (the id's time, in seconds) on every message. `MassTransitOutboxPublisher` sets MassTransit's `CorrelationId` from a stored correlation id. New `RabbitMqOutboxPublisherOptions.RoutingKeyForType`: a routing key per type id, resolved once per type and cached.
- The stored `error` is `"{exception type}: {message}"`, at most 2048 characters (`OutboxErrorText.MaxLength`, which also caps every stored error); the full exception, stack included, goes only to the log.
- Metrics: `outbox.messages_enqueued` (counter, after commit; the EF interceptor counts at SaveChanges), `outbox.messages_purged` (counter, tagged `kind` = processed, failed or inbox), `outbox.message_age_at_publish` (histogram, seconds from the id's time to the saved completion) and `outbox.dead_letters` (gauge, refreshed with the oldest-pending query, which now also counts the dead-letter index; `IOutboxStore.GetBacklogAsync` is new, and custom stores must implement it). With a listener on the `Princz.Outbox` ActivitySource, each dispatched batch is one `outbox.dispatch` span that links every stored traceparent; without one nothing is created. `OutboxDispatcher` takes an optional `TimeProvider`.
- Breaking: `OutboxProcessorBatchSize` must be 1 to 1000 (`OutboxOptions.MaxBatchSize`). `MaxIdClockSkew` defaults to 1 minute.
- Both squashed migrations and `.sql` scripts are regenerated again (and the `message_time` migrations renumbered after them); recreate the schema.
- Breaking (ids and schema): every outbox message id must be time-ordered, a ULID (`OutboxMessageIds.New()`, what `OutboxEvent` sets) or a UUIDv7 (`Guid.CreateVersion7()`). Every writer (Npgsql batch, array, COPY, EF unit of work, EF interceptor at save) throws `ArgumentException` naming the id when its 48-bit time lies before 2020-01-01 or after now + `OutboxOptions.MaxIdClockSkew` (new, default 1 min); a random v4 id fails. `occurred_on_utc` is dropped from both layouts: the fresh index is `(id)` in both layouts (on state under Split, created by `OutboxSchema.PostCreateSql`; see REVISION 6), the due index `(next_retry_at, id)`, fresh claims `ORDER BY id`, due claims `ORDER BY next_retry_at, id`, and the oldest-pending gauge reads the time of the first id of each lane index. `OutboxMessageIds.GetTimestamp(id)` and `OutboxMessageIds.New(DateTimeOffset)` are new; the migrations add `outbox.message_time(id)`. `OutboxMessageEntity.OccurredOnUtc` and `OutboxContentMetadata.TimeStamp` are removed. Both squashed migrations and `.sql` scripts are regenerated; recreate the schema.
- New retry lane. `AddOutboxProcessorBackgroundService` also registers `OutboxRetryService`, which every `OutboxOptions.RetryPollInterval` (new, default 1 s, must be positive) dispatches the retries already due, one batch at a time until a batch comes back short, with the same dispatcher, retry accounting and outage backoff as the fresh drain. The fresh drain claims only rows not waiting for a retry. Measured in E1 (`benchmarks/Experiments/e1-retry-index`, arm `separate`): with 200k waiting retries, 3.2k → 20-30k msg/s and read p99 62 → ~1.7 ms, and neither stream starves the other. A retry is now sent up to `RetryPollInterval` after its delay; a zero retry interval no longer retries within the same drain. In the retry lane only an outage independent of the message (`OutboxPublishStatus.Outage`, e.g. a closed connection) spends no retry: a due row that fails as unavailable (a mandatory return, a publish timeout) is charged even when nothing in its batch was confirmed, so it reaches its dead-letter limit instead of blocking the lane.
- Breaking: `IOutboxStore.ReadBatchAsync(batchSize, lane, ct)` takes an `OutboxReadLane` (`Fresh` default, `Due`); custom stores must honour it. `OutboxDispatcher.DispatchAsync` gains an overload taking a lane; the old one reads `Fresh`, as does `OutboxPipeline.DispatchAsync`. Claims use `FOR NO KEY UPDATE SKIP LOCKED` (the UPDATE outcomes never change the key; with delete on complete the save's DELETE upgrades the lock to `FOR UPDATE`, which conflicts only with foreign keys into `outbox_messages`) and the due claim bounds its scan with `statement_timestamp()`.
- Breaking (schema): the migrations are squashed into one `20261109204411_OutboxInitialSchema`, and `outbox.sql` is regenerated from it. There is no upgrade path: drop the `outbox` schema and its `__EFMigrationsHistory` rows, then migrate (or run `outbox.sql`) again. The schema has `IX_outbox_messages_fresh` `(occurred_on_utc, id) WHERE … AND next_retry_at IS NULL` and `IX_outbox_messages_due` `(next_retry_at, occurred_on_utc, id) WHERE … AND next_retry_at IS NOT NULL` instead of `IX_outbox_messages_pending`. Columns are ordered 8-byte, then 4-byte, then variable-length ("column tetris"): `id`, the four timestamps, `type_id`, `retry_count`, `error`, `content`; the inbox puts `processed_on_utc` before its two text columns. Measured with `pg_column_size`, this saves 0-6 B per row before PostgreSQL's 8-byte row alignment, which usually absorbs it.
- New opt-in delete on complete: `AddOutboxDeleteOnComplete()` (or `NpgsqlOutboxStore.DeleteOnComplete = true` on a store built by hand) deletes each published row in the batch's save instead of setting `processed_on_utc`, with the same in-transaction count check. Measured in E4: 35-47% less WAL at 512 B payloads, half the dead tuples, cleanup 225 → 28 ms; at 8 KiB the drain looked ~12% slower, within noise (3 runs, 45 s). The cost is the processed history: published messages leave no row for audit or queries, and `ProcessedRetentionDuration` has no effect. Retries, dead letters, replay and inbox deduplication are unchanged. Works with both registrations and both connection modes; the default stays UPDATE.
- `outbox.oldest_pending_age` (and `GetOldestPendingAsync`) now means the oldest message dispatchable now: the oldest fresh row, or the retry due longest (its `occurred_on_utc`), from two index probes. Retries still waiting no longer raise it.
- Connections: the retry lane holds one dispatch connection while it runs a batch. `UseOutboxDispatchSettings` now sets `Minimum Pool Size` = `concurrentBatches` + 1 (Pooled) and `Maximum Pool Size` = `concurrentBatches` + 3; `NpgsqlLaneOutboxStore` keeps `ConcurrentBatches` + 1 idle lanes when registered through the helpers. `OutboxPipeline.MayHaveMore` no longer treats retried rows as more fresh work.

- Breaking: `NpgsqlOutboxStore` is now the abstract base of two stores. `NpgsqlPooledOutboxStore` is the old store (a pooled connection per batch). `NpgsqlLaneOutboxStore` keeps one open connection per lane with its own commands prepared once; E10 measured no end-to-end read difference on localhost. Choose with `OutboxDispatchConnections` on `AddNpgsqlOutboxServices` or `AddOutboxServices<T>` (default `Pooled`).
- `NpgsqlOutboxStore` pools batch buffers: descriptors, one payload slab per batch (instead of one rented array per message), and the outcome statements with their parameter lists. A disposed read batch exposes no messages. `OutboxMessageBatch.CopyFrom` also copies into one slab. `RabbitMqOutboxPublisher` rewrites a per-waiter message-id string in place unless an activity listener watches `RabbitMQ.Client.Publisher`. Measured: ~346 → ~235 B per message on the real stack.
- `OutboxDispatcher` is a singleton and the pipeline no longer creates a DI scope per batch. The default `MassTransitOutboxPublisher` publishes through the singleton `IBus`. A custom `IOutboxStore` or `IOutboxPublisher` must be registered as a singleton. `AddScopedMassTransitOutboxPublisher()` and its scope per batch were removed before release: the path had no test.
- Breaking: `OutboxPublishStatus.Failed` is the zero value, so `default(OutboxPublishResult)` is a charged failure and no longer `Published`. A publisher returns `OutboxPublishResult.Published` explicitly.
- The EF registration's `IOutboxStore` is a singleton that takes a new context from the singleton `IDbContextFactory` for every batch, so one store serves concurrent batches and its read command is reused. The read batch now holds its connection lease by value instead of through a release callback.
- `RabbitMqOutboxPublisher` correlates publisher confirms itself instead of using the client's per-message tracking: reusable waiters keyed by sequence number, one multiple-ack settling many sends, and reused `BasicProperties`. Nacks report `Failed`; a mandatory return reports `Unavailable`, so a batch where nothing was confirmed counts as an outage instead of spending retries. Measured: ~1 436 → ~346 B per message on the real stack.
- `PublishParallelism` defaults to 16 instead of 4. Measured in E3 (`docs/performance/experiments-2026-11-08.md`): 2.0x the messages per second of 4, confirm p99 0.85 -> 1.21 ms on localhost, but a broker stall now duplicates up to 16 in-flight messages per batch instead of 4. Set 4 to keep the old behaviour.
- `PublishParallelism` now limits each batch on its own. With `ConcurrentBatches` above one, up to `ConcurrentBatches * PublishParallelism` publishes can be in flight, and an interrupted message's isolated retry holds back every other send of `RabbitMqOutboxPublisher`, from all batches, until it finishes. The shared cross-batch gate (`OutboxPublishConcurrency`) is removed; under contention it allocated about 170 B per message.
- Dispatch owns rows with PostgreSQL row locks instead of persisted claims. Each batch reads with `SELECT … FOR UPDATE SKIP LOCKED`, publishes while its transaction stays open, then saves outcomes and commits in one round trip. No claim token, lease, renewal or release write remains in the runtime.
- `IOutboxStore` is now `ReadBatchAsync` plus dead-letter listing and replay. `IOutboxReadBatch.SaveAsync` validates that every outcome belongs to the batch once, checks each update's row count inside the transaction, and returns counts only after `COMMIT` succeeds. Disposal without a save rolls back. `OutboxLeasedMessage` is renamed `OutboxStoredMessage`.
- `OutboxDispatcher.DispatchAsync` and `OutboxPipeline.DispatchAsync` no longer take an instance id. `OutboxDispatchResult.LostClaims` is removed. A failed save now throws instead of reporting lost claims.
- New `OutboxOptions.BatchReadTimeout` bounds the connection wait and read; the save has a fixed 30-second limit. Removed: `LeaseDuration`, `CommittedBatchCapacity`, `MaxCommittedBatchBytes`.
- Retired: `singleDispatcher` and `OutboxWriterMode.PublishAfterCommit` throw at registration. `NpgsqlSingleDispatcherOutboxStore`, `OutboxCommittedBatchQueue` and the internal lease repositories are deleted.
- Metrics: `outbox.read_duration`, `outbox.save_duration`, `outbox.rollback_duration`, `outbox.transaction_duration` and `outbox.messages_acquired` replace the claim, completion, queue-age and lost-claim instruments.
- The dispatch store no longer pins connections. Each batch takes an ordinary connection from the pool and gives it back when the batch ends; the read and save command objects and the message buffers are pooled per store and bound to whichever connection the batch got. A command is prepared on that connection only if it is not already prepared there, which after warm-up is a lookup. The outcome save and its COMMIT are one multi-statement command with named parameters instead of an `NpgsqlBatch`, because Npgsql 10.0.3 cannot move a prepared `NpgsqlBatchCommand` to another connection (it executes the old statement name and fails with 26000). `NpgsqlCommandPool` (the old public type) stays removed.
- The Array writer's insert is now prepared, and its insert-with-COMMIT is one multi-statement command instead of a pooled `NpgsqlBatch`.
- `OutboxDispatchResult.Published` is removed; `Acknowledged` carries the same count, because a result exists only after the save committed.
- `ConcurrentBatches` is 1 to 16 (`OutboxOptions.MaxConcurrentBatches`). The worker always drains through the pipeline, without the 64-batch cap, and backs off worker errors (2 s, 4 s … 30 s) and broker outages (1, 2, 4 … 30 s) with plain delays on the registered clock instead of Polly pipelines. The isolated republish of an interrupted message is a direct call. The per-drain log line is Debug, and the "Starting iteration" and "operation cancelled" lines are gone.
- Breaking: `IOutboxPublisher.PublishIsolatedAsync` is renamed `PublishAloneAsync`, and it must hold back every other send of the publisher, from any batch, until it finishes. The default calls `PublishAsync`; override it if the publisher returns `Interrupted`. A wrapper publisher must forward it.
- New `OutboxPublishStatus.NotSent`: a publisher returns it for a message it held back until the deadline and never sent. The dispatcher releases that row without a retry and without counting an outage.
- Breaking: `UseOutboxDispatchSettings(concurrentBatches, connections)` takes the dispatch connection mode; with `Lanes` it sets `Minimum Pool Size=0`, since the lanes already are the warm connections.
- New `OutboxPublishStatus.UnknownType` and the `outbox.unknown_type` counter (tagged `outbox.type_id`): a row whose type id this process does not know is released without a retry, logged once per type, and left out of `OutboxDispatchResult.Released`. `MessageTypeHelper.GetTypeFromId` is removed; use `TryGetTypeFromId`.
- The array writer reuses one insert batch per pooled buffer instead of cloning its parameters into a new batch on every commit with `CommitWithInsert`.
- The library now references `Npgsql.EntityFrameworkCore.PostgreSQL` directly instead of through `EFCore.BulkExtensions.PostgreSql`, which only the removed `OutboxProcessorConfig` used. `IAddOutboxMessage` is removed. The legacy readers (`OutboxDbMethods`, `GetUnprocessedMessagesService`) use the dispatch read's eligibility, order and index, and gain a `RetryCount`; `OutboxDbMethods` has an overload that reads on a caller's connection and transaction.
- The library is compiled with `[module: SkipLocalsInit]` (unsafe code enabled), and `ConfigureAwait(false)` is no longer used: a caller that blocks on these APIs under a `SynchronizationContext` can deadlock.
- Build (analyzers): `Directory.Build.props` (new) runs the IDE style rules in the build, and [.editorconfig](../../.editorconfig) states the style the build reports (braces only on multi-line statements, primary constructors, file-scoped namespaces, sealed classes, the performance rules of every analyzer as warnings, named constants for magic numbers and repeated strings) and gives the reason for each rule that is off. `Directory.Packages.props` references every analyzer once: the existing ones are updated, and Nullable.Extended.Analyzer, SharpSource, StyleCop.Analyzers, Tetractic.CodeAnalysis.ExceptionAnalyzers and ZeroAlloc.Analyzers are new. The per-project analyzer version overrides in `Princz.Outbox`, the test project and the benchmark project are removed. Tests, benchmarks and the sample apps keep the style rules and the .NET analyzers at their default level. Three versions are pinned on purpose, as recorded with the 2026-11-11 local work and not rechecked since: ZeroAlloc.Analyzers 1.5.0 and Microsoft.EntityFrameworkCore.Analyzers 10.0.8, because newer builds need a newer compiler than SDK 10.0.302 has (CS9057), and StyleCop.Analyzers 1.2.0-beta.556, because 1.1.118 fails on current syntax (AD0001). The solution builds with no warning: the source follows the rules (braces, file-scoped namespaces, primary constructors, named constants, static lambdas), and where a rule is wrong at a site a `#pragma` pair states why.
- Measured, no change ([E14](experiments-2026-11-11-e14.md)): `STORAGE EXTERNAL` and lz4 on the payload column. Neither is a better default; `EXTERNAL` is worth setting only for compressible payloads of 2 to 4 kB where WAL volume matters. Measured on 2026-11-11 before the package split; the harness (`benchmarks/Experiments/e14-payload-storage`) builds against the current packages and was not rerun.
- Allocations, record only ([E15](experiments-2026-11-11-e15.md)): bytes per pipeline stage at `45bf50f`, with the owner of what is left. The library removed the same allocations separately (the allocation entries of this preview), so the write-up is not a description of the current code. The harness (`benchmarks/Experiments/e15-pipeline-allocations`) builds against the current packages; its numbers are not re-measured on them.
- Compared ([comparison](comparison-2026-11-11.md)): `benchmarks/Outbox.Comparisons` has a `CAP` row in the producer lane (DotNetCore.CAP 10.0.2, its storage call in the caller's transaction; CAP is not started). The numbers in the write-up are from 2026-11-11, before the package split; the row is not measured on the current code.
- Breaking (small): a LISTEN channel or WAL publication name that ends in a line feed is rejected. The old pattern accepted it, and such an instance listened on a different channel from the others and fell back to polling. `NpgsqlOutboxNotifier` is no longer `partial`, and it keeps one notification delegate instead of one per reconnect.
- Dependencies (not measured): ByteAether.Ulid 1.4.2, CommunityToolkit.Diagnostics and .HighPerformance 8.4.2, DotNext 6.12.1 (a major version), MassTransit 8.5.12, Npgsql.EntityFrameworkCore.PostgreSQL 10.0.3 and Microsoft.Extensions.ObjectPool 11.0.0. For tests and harnesses: Testcontainers 4.16.0 (its builders now take the image in the constructor), Microsoft.NET.Test.Sdk 18.11.1 and xunit.runner.visualstudio 4.0.1; `Outbox.Comparisons` pins MassTransit 8.5.12 and Npgsql.EntityFrameworkCore.PostgreSQL 10.0.3 to match. Every earlier measurement was taken on the previous versions.
- The Kafka and NATS publishers copy the stored traceparent as the UTF-8 bytes the store now hands out, without a string in between for Kafka.
- Breaking (small, from the analyzer cleanup): the constructor of the abstract `InboxConsumer<T>` is public instead of protected (a primary constructor; derived consumers compile unchanged). `Princz.Outbox.Compression.Zstd`, `Princz.Outbox.Serialization.MemoryPack` and `Princz.Outbox.Serialization.MessagePack` now ship an XML documentation file. `OutboxPurged` and `OutboxSavedOutcomes` carry `[StructLayout(LayoutKind.Auto)]`, and `IOutboxBatchPublisher.PublishBatchAsync` documents its exception. `TraceParentUtf8` checks hex digits with a cached `SearchValues<byte>` (not measured).
- The CommandPool adapter cannot hand a transaction from read to save, so it is unsupported for dispatch and builds only against the frozen lease-contract library (`benchmarks/LeasedBaseline.props`), as do the dispatch and streaming comparison benchmarks.

Deployment: stop all lease-based workers before starting this version; mixed versions do not coordinate. The squashed schema has no `locked_by` or `leased_until` column, so an old worker cannot run against it; recreate the schema as described above. The `OutboxMessageEntity.LockedBy` and `LeasedUntil` properties are removed. Each active batch holds one connection while publishing, so size the dispatch pool for `ConcurrentBatches` and keep `idle_in_transaction_session_timeout` above `PublishBatchTimeout`.

- New: `Princz.Outbox.Transport.Wolverine` sends stored JSON through explicitly configured Wolverine RabbitMQ endpoints.
  `AddWolverineOutboxPublisher` validates the RabbitMQ sender, inline sending, synchronous retry, publisher confirmations and registered types when the host
  starts. Wolverine 6.59.1 forces durable RabbitMQ endpoints in `ServerlessWithOutbox`, so the inline check refuses that mode.
  `EndpointForType` overrides `DefaultEndpoint`. Sends before validation return `Outage`. A send failure returns
  `Unavailable` when the sending endpoint reports a disconnected or reconnecting state. The publisher copies the body once so a canceled wait can safely release the outbox batch. A missing queue
  can still be confirmed and dropped when Wolverine sends without `mandatory`. Performance is not measured.
- New, measured in the micro rounds of 2026-11-27 (I04 to I06: the formatted header setup takes 1.31, 1.29 and 1.45
  times the plain one, behind in 10 of 10 rounds): Kafka (Confluent and Dekaf) and NATS publishers support `WireFormats`. A format
  topic or subject overrides publisher routing. Registered format rows need unencoded JSON. Unknown type ids with the
  registry enabled return `UnknownType`. Known missing format destinations return `Failed` with the configured format retry delay.
  - Confluent defaults `allow.auto.create.topics` to false when a registry is supplied. Explicit configuration wins. Initial
    sends to a missing topic can time out as `Unavailable` before the client reports that it is unknown.
  - Dekaf treats missing metadata for an unseen topic as missing even when all brokers are down. Cached missing-topic
    results retain the failure classification and retry delay of each formatted row.
  - NATS keeps a closed connection as an outage. No responders with an open connection is `Failed` for a format subject,
    and a wildcard stream that captures a typo can acknowledge it as `Published`.
- New, measured in the micro rounds of 2026-11-27 (I03: 1.24 times the plain message, with launch modes in the
  control, so a lead): `RabbitMqAmqp10OutboxPublisherOptions.WireFormats` supports MassTransit and Wolverine
  consumers. Formatted rows override `IdFormat` with text GUIDs and use a separate sender link per format address.
  Missing format destinations and bindings return `Failed`; connection outages take precedence. An unknown type id
  returns `UnknownType` when a registry is set. `MaxMessageBytes` includes the full envelope body when one is used.
- New, not measured: per-type serializers, step 1 of the MassTransit and Wolverine interop design.
  `OutboxSerializers` is a
  default serializer plus a serializer per message type (`OutboxSerializersBuilder.For<T>`), registered with
  `services.AddOutboxSerializers(default, s => s.For<T>(serializer))`, which throws when an `IOutboxSerializer` is already
  registered (serializer registrations are first-wins, so it would be ignored). It implements the new
  `IOutboxSerializerSelector`; `OutboxSerializerSelection.For(serializer, type)` returns the selector's choice, or the
  serializer itself when it is not a selector. Every writer (Npgsql Batch, Copy and Array, the EF unit of work and the
  interceptor) asks it per message and stores each row's own format, so one commit can hold rows of several formats. No
  migration: `content_format` was already per row. Reads (`Deserialize`, `DeserializeMemory`) pick the serializer by the
  row's stored format, so rows written before a type got its own serializer still read. The plain `Serialize` methods of
  `OutboxSerializers` throw `InvalidOperationException` for a type with its own serializer, so a writer that does not ask
  the selector cannot store that type under the default's format. A custom `IOutboxSerializer` needs no change.
  - Without per-type serializers every writer sends the same SQL and parameters as before. The Array writer sends a new
    statement shape, with a `smallint[]` of formats in place of the scalar format, only for a commit whose rows differ
    in format.
  - Breaking: the public `OutboxContentMetadata` constructor takes the row's `format` after `encoding`, and the struct
    has a `Format` field.
  - Not measured: each write now calls `For(Type)` (a type test without a selector, a frozen-dictionary lookup with one),
    and the Array writer keeps a format per row and scans them once per commit. Micro item `N22_PerTypeSerializerWrite`
    measures what a selector costs the Array writer; neither of its arms is the code before this change, so the
    write-path allocation gates and the producer comparison lanes are the check against it. On 2026-11-27 N22 read
    0.980 times (launch modes, no difference shown), and no producer cell is labelled as allocating more than at `6c89de5`.
- New: wire formats for MassTransit and Wolverine consumers, step 2 of the same design
  (sections 2 to 4). `OutboxWireFormats` registers per message type how it goes on the wire:
  `.MassTransit<T>(m => ...)` (`MassTransitWireFormat`: `SendToQueue`, `Publish`, `ToExchange`, `ToTopic`, `RawJson`,
  `Urns`, `EntityName`, `RetryMissingDestinationAfter`) and `.Wolverine<T>(w => ...)` (`WolverineWireFormat`:
  `SendToQueue`, `Publish(prefix)`, `ToExchange`, `ToTopic`, `ToSubject`, `RawJson`, `MassTransitInterop`, `TypeName`,
  `RetryMissingDestinationAfter`). `services.AddOutboxWireFormats(formats)` registers it with a start-up check that fails
  the host when a registered type's serializer is not `SystemTextJsonOutboxSerializer`, and logs each type's format at
  Information level. The publishers read the registry from step 3 on; until then it changes nothing on the wire.
  - Names are computed for plain types only (top-level, not generic, with a namespace, no naming attribute):
    MassTransit's URN `urn:message:Ns:Name` and its list with valid base classes and interfaces, its entity name
    `Ns:Name`, Wolverine's type name (the full name). Any other type throws at registration and names the override. Tests
    compare each rule with MassTransit 8.5.12 and Wolverine 6.59.1.
  - A type may have one registration per framework. The two merge into one message when body, content type and
    destination agree, and the second throws otherwise. The registry freezes at the first read by a publisher.
- New, not measured: the AMQP 0.9.1 publisher reads wire formats, step 3 of the same design (sections 5 and 6).
  `RabbitMqOutboxPublisherOptions.WireFormats` (default null) sends each registered type in its format: its exchange and
  routing key, `type`, content type and extra headers (`MT-MessageType`, `MT-Activity-Id`, `parent-id`), and for the
  MassTransit envelope a body built per message in a buffer the confirm waiter keeps and reuses. A format's destination, type
  name and content type win over `Exchange`, `RoutingKey`, `RoutingKeyForType` and `ContentType` for that type.
  `CreateAsync` throws when a registered type has no RabbitMQ destination (`Validate`). See the README,
  [MassTransit and Wolverine consumers](../guide.md#masstransit-and-wolverine-consumers).
  - New option: `MissingExchangeRetryDelay` (5 s, must be positive), how long a format's exchange that the broker
    reported missing fails its messages without a send.
  - Behaviour changes, only with `WireFormats` set: a row of a type id that `MessageTypeHelper` does not know is
    `UnknownType` (released, no retry, counted), so the dispatching host must register every type id it dispatches,
    also those without a format; a formatted row not stored as JSON with no encoding, or not a JSON object for the
    envelope, is `Rejected`; a format's missing queue, missing exchange or exchange with nothing bound is `Failed` (with
    the format's `RetryMissingDestinationAfter` as the retry delay when set), not `Unavailable` or `Outage`. A `404` that
    closes a channel while a format's message is in flight on it interrupts every message on it (each is republished
    alone), where it was an outage; alone, the 404 is the message's own (`Failed` and the exchange marked for a format's
    exchange, an outage for the publisher's own); with no format message in flight it is still an outage, except a send
    that the client refuses because a 404 has just closed its channel, which is interrupted (republished alone) whenever
    `WireFormats` is set. Without `WireFormats` the publisher sends as before; the default path checks one field, and the
    batch path stops sending on a channel as soon as a settled result shows it closed.
  - The envelope never takes the `ZeroCopyBody` path: the client copies it. Each confirm waiter keeps a grow-only buffer
    for it, so a warm envelope publish allocates no buffer, and a Wolverine-native publish adds headers to the reused
    properties; `RabbitMqPublisherFastPathTests` bounds both at the plain path's bound. Not measured: micro items `I01_MassTransitEnvelopeWrite` and `I02_FormattedPublishSetup` measure the
    envelope writer and the per-message setup of a formatted send against a plain one. Measured on 2026-11-27 (10
    rounds): the envelope write takes 3.02 times the plain copy at 256 B (24.5 against 8.1 µs per batch) and 1.74
    times at 4,096 B; the Wolverine-native setup 1.17 times. No allocation difference.
  - Tests: `RabbitMqWireFormatTests` (wire level) and `RabbitMqWireFormatEndToEndTests` (a MassTransit 8.5.12 bus, by
    queue, by the type exchange and as raw JSON). An interface-only MassTransit consumer also needs the concrete
    publish topology registered on the consuming bus. Wolverine listener tests use the test-only
    `WolverineFx.RuntimeCompilation` 6.59.1 package and cover queue, conventional exchange, raw JSON,
    MassTransit interop and the merged registration.
- Fixes after the review of steps 0 to 3 of the same design (2026-11-19). Not measured.
  - Behaviour change on the AMQP 0.9.1 publisher with `WireFormats`: once the mark on a missing format exchange has
    expired (`MissingExchangeRetryDelay`), every message of that exchange is sent again, as the design says. Step 3 let
    one message through as a probe and failed the others of the batch without a send, also when the exchange existed by
    then, so a late consumer could find most of a burst charged or dead-lettered; and a message republished alone was
    refused by the probe it had just claimed. While the exchange is still missing, each interval now costs up to one
    channel close per channel in place of one.
  - `OutboxSerializers` reads a row with another registered serializer of the same format when the type's own refuses
    it (`InvalidDataException`). Before, a type moved from compressed JSON to plain JSON could not read its older rows
    in a publisher that deserializes (`MassTransitOutboxPublisher`), though the notes above said such rows still read.
  - Behaviour change: `MassTransitWireFormat.EntityName` without `Publish()` throws `ArgumentException` at
    registration. Before, the name was dropped without an error and the message went to another destination.
  - The MassTransit envelope writes the last date there is as `sentTime` for a row id whose time is past it (an id that
    is not time ordered). Before, the envelope writer threw for such a row, on every attempt.
  - Internal: `OutboxWireCache<TWire>` in the core holds what every publisher owes a row before it sends it (validate
    the registry for the transport, never store an unknown type id, apply the row check), and
    `RabbitMqOutboxPublisher` uses it. The publishers of step 4 use the same class, so the rules exist once.
  - `benchmarks/Outbox.Micro/micro.py` reads the `I` items (`I01`, `I02`); before, it reported them as missing and its
    own unit test failed.
- `MassTransitOutboxPublisher`, step 5 of the same design (section 7). Both points apply to every user of this publisher.
  - Behaviour change: a MassTransit consumer continues the trace stored with the row. The publish sets the
    `MT-Activity-Id` header from the stored traceparent, and it runs inside an activity whose parent is that trace. The
    second part is for a host that listens to MassTransit's activity source: there MassTransit replaces the header with
    its own send span, which takes its trace from the current activity. Before, the consumer started a trace of its own
    (no listener) or continued the trace of the dispatch batch (listener). A malformed traceparent is left out.
    - Limit: the activity has no source, so no exporter records it. With a listener, MassTransit's send span names a
      parent span that the backend does not have; the trace id is right.
    - Cost per row with a traceparent: about 464 B more (328 B for the activity, 136 B for the header text; counted
      with `GC.GetAllocatedBytesForCurrentThread` on a workstation, not a benchmark). A row without one pays nothing
      more. Throughput not measured.
  - No change for a broker outage, against what the design expected. MassTransit 8.5.12 throws no exception there: with
    a broker stopped during a publish, and with a bus that never connected, the publish waits until its token ends it.
    The dispatcher counts that as an outage and spends no retry, as before. So the publisher catches nothing.
    `MassTransitOutboxPublisherTests` pins both cases, and that a failure which is no outage (a message MassTransit
    cannot serialize) still throws and is charged.
- Tests: `Princz.Outbox.Test` references WolverineFx.RabbitMQ 6.59.1 (step 0 of the same design), and
  `WolverineGuardFactsTests` pins what a Wolverine send does on a stopped broker. WolverineFx brings the NewId package,
  whose `MassTransit.NewId` type `MassTransit.Abstractions` also contains, so `Princz.Outbox.Benchmark` aliases that
  package's assembly (CS0433 otherwise).

## Interface changes

- Breaking (retry policy): the dispatcher alone decides each failure's delay and dead-letter. `OutboxRetry` gains `TimeSpan? RetryAfter` (null dead-letters the row; a negative delay is rejected) and `IOutboxReadBatch.SaveAsync(confirmed, failures, ct)` no longer takes `TimeSpan[] retryIntervals`; the retry SQL binds the given delays and drops `@max_retries` (`next_retry_at = clock_timestamp() + delay`, dead-letter when the delay is NULL). A custom store or batch must apply `RetryAfter` as given; a caller of `SaveAsync` must compute it (the rule: N intervals allow N attempts; failure k < N waits interval k, failure N dead-letters). The semantics are unchanged and now documented precisely: the last interval is never waited, so the default allows 5 attempts with 4 waits. `OutboxOptions.MaxRetries` is renamed `MaxAttempts` (still `RetryIntervals.Length`).
- Breaking (publishers): `IOutboxPublisher.PublishAsync` and `PublishAloneAsync` return `ValueTask<OutboxPublishResult>` (`OutboxPublishStatus`: `Published`, `Failed`, `Rejected`, `Unavailable`, `Outage`, `Interrupted`, `NotSent`, `UnknownType`; optional `Error` and a `RetryAfter` hint that replaces the configured delay but adds no attempt). `Rejected` dead-letters at once. A publisher throws only for bugs and cancellation; an unexpected exception still counts as `Failed`. `OutboxPublisherUnavailableException` (`Unavailable`, or `Outage` for `IndependentOfMessage`), `OutboxPublishInterruptedException`, `OutboxPublishNotSentException` and `OutboxUnknownMessageTypeException` are removed. `RabbitMqOutboxPublisher` reports nacks as `Failed`. `PublishAloneAsync` stays.
- Breaking (notifier): `IOutboxNotifier` gains `ValueTask WaitAsync(CancellationToken)`, and the worker waits on the registered `IOutboxNotifier` instead of the concrete `OutboxNotifier`. New opt-in `NpgsqlOutboxNotifier` / `AddOutboxListenNotify(listenDataSource, channel = "outbox")`: LISTEN on one dedicated connection (reconnected with backoff, signalling on failure and reconnect, the poll as fallback); call it in the producers too: after a commit their writers signal the notifier, which sends `NOTIFY` on its own pooled connection, outside the producer's transaction, one for all commits since its previous one (E13 measured NOTIFY inside the producer transaction; see below). `IOutboxNotifier` also gains `Wake()` with a default implementation: the worker's own wake-ups (startup, poll, error retry), which a notifier whose signal leaves the process keeps local.
- Breaking (options): `OutboxProcessorFrequencySeconds` (int) is replaced by `TimeSpan PollInterval` (default 5 s; sub-second allowed); `OutboxProcessorMaxParalleism` is renamed `PublishParallelism` and `OutboxProcessorBatchSize` `BatchSize` (configuration keys change). New `CleanupInterval` (default 5 min, the former effective period) replaces the hidden `max(frequency × 60 s, 60 s)`, also in the partition headroom rule. Validator messages use the new names.
- Breaking (writers): `OutboxWriterMode.Compatibility` is renamed `Batch`, and `Array` is the default everywhere (`AddNpgsqlOutboxServices`, `NpgsqlOutboxUnitOfWorkProvider`). The Batch writer uses one SQL text with format, encoding, correlation id and traceparent as parameters (`OutboxLayoutSql.Insert` takes 7 parameters; `InsertFor` is removed) and pools its `NpgsqlBatch`, commands and typed parameters per provider; it prepares the batch on every commit (after the first commit on a connection a lookup), building fresh batch commands around the pooled parameters.
- Breaking (registration): every `Add*` registration returns `IServiceCollection`. `AddNpgsqlOutboxServices` has one overload `(dataSource, writerMode = Array, dispatchDataSource, connections)`: the `useArrayInsert`, `useBinaryCopy` and `singleDispatcher` parameters are removed, as is `AddOutboxCleanupService<T>`. The provider constructor drops `useArrayInsert`/`useBinaryCopy` and gains `notifyChannel`. `MessageTypeHelper.ClearCache` is internal (removed in 1.2.0-preview.2).
- Breaking: `IOutboxUnitOfWorkProvider.CreateUnitOfWork()` is `CreateUnitOfWorkAsync(CancellationToken ct = default)`, and the token reaches the connection open and BEGIN.
- Breaking (store): `IOutboxStore.GetOldestPendingAsync` is removed; `GetBacklogAsync` has no default and must be implemented. The dead-letter gauge counts at most 10001 rows (`LIMIT` in a subquery), so it saturates there.
- Breaking (schema check): under Split, startup fails when `IX_outbox_message_state_fresh` is missing or `FK_outbox_message_state_outbox_message_records_id` exists (a schema created without `OutboxSchema.PostCreateSql`).
- Breaking: `OutboxMessageEntity.NextRetryAt` is `DateTime?` (UTC), like the other timestamps; the migrations' snapshots are updated (the column is unchanged).
- Breaking (serialization): `SystemTextJsonOutboxSerializer`'s buffer path builds its writer options from the `JsonSerializerOptions` (encoder, indentation, max depth) with a writer pool per instance, so it writes the same bytes as the array path.

## Inbox

- Breaking (schema): `inbox_messages` keys on `message_id uuid` (CHECK not the empty uuid) and `consumer_id integer` instead of two text columns; `processed_on_utc` defaults to `clock_timestamp()` and the inserts no longer send it. The initial migrations and `outbox.sql` / `outbox-split.sql` are regenerated in place; recreate the database.
- Breaking: `IInboxRepository.BeginProcessingAsync(Guid messageId, int consumerId, ct)` replaces the string overload and has no default body. `InboxMessageEntity` has `Guid MessageId` and `int ConsumerId` (no `ConsumerType`).
- Breaking: `InboxConsumer<T>.ConsumeMessage(T, IInboxProcessingSession, CancellationToken)` is abstract; the one-argument overload is removed.
- New `InboxConsumer<T>.ConsumerId` (virtual): a stable FNV-1a hash of the consumer's full type name. Renaming or moving the class changes it; override it to keep the id across a rename or to resolve a hash collision between two consumers of one message.
- Both inbox repositories run one pooled, prepared insert with typed uuid/integer parameters.
- New: `InboxProcessor.ProcessAsync<TState>(repository, messageId, consumerId, handler, state, logger, ct)` in `Princz.Outbox`, the inbox flow of `InboxConsumer<T>` for any transport (review item 3.11.1). Claim, handler and commit run as one attempt inside `IInboxRepository.ExecuteProcessingAsync`, so EF `EnableRetryOnFailure` retries them together. A duplicate skips the handler and completes; acknowledge after the task completes, a duplicate included, and await it once (on Kafka, seek back to a failed message before storing a later offset). With EF `EnableRetryOnFailure`, a transient failure that outlasts the retries surfaces as `RetryLimitExceededException`, as it did through `InboxConsumer<T>`. It records the same metrics, the same Debug entry and the same `OutboxMessageId` scope as before, under the caller's logger. `Guid.Empty` and null arguments throw synchronously, before any database work. README, "Consumers on other transports".
- New: `InboxConsumerId` and its `Of(Type)` are public. `Of(Type)` is the default `InboxConsumer<T>.ConsumerId`, so a consumer on another transport that passes `InboxConsumerId.Of(typeof(X))`, or X's fixed override, shares X's markers. The hash and its pinned values are unchanged.
- Changed: `InboxConsumer<T>` is a wrapper over `InboxProcessor`; its public and protected members are unchanged. It uses only the public `InboxProcessor`; the core still grants its internals to `Princz.Outbox.Transport.MassTransit` for `MassTransitOutboxPublisher`. The handler-duration histogram skips its clock reads when nothing listens, as `InboxConsumer<T>` did.
- Breaking (small): an unset `OutboxMessageId` through `InboxConsumer<T>` still fails the delivery with `ArgumentException` before any database work, but its `ParamName` is `messageId` (was `message`) and its message no longer names the event type.
- Changed (logging): the `OutboxMessageId` scope opens per processing attempt instead of around all attempts. With a retrying EF strategy, EF's own retry warning between attempts is outside it. A `ConsumeMessage` that returns a null `Task` now fails with `ArgumentNullException` instead of `NullReferenceException`.
- Measured on a workstation (2026-11-27, inbox lane, 5 samples of 40 deliveries: `Princz-consumer-inmemory` 26,750 B per first delivery and 26,610 B per duplicate, `Princz-repository` 2,260 and 2,150 B, MassTransit's own inbox consumer 328,912 and 141,264 B; against `6c89de5` the two Princz rows differ by -3 to +280 B with overlapping ranges; [results of 2026-11-27](unmeasured-items-results-2026-11-27.md), section 4.8). The entry as written, not measured then: a MassTransit delivery keeps the same number of allocations (the `Consume` task and one pooled attempt), with different sizes; a direct caller pays one pooled attempt over the repository's own cost. Measure with the inbox lane's `Princz-consumer-inmemory` row (first and duplicate) in `benchmarks/Outbox.Comparisons`.

## Payload formats

- New `OutboxContentFormat.MessagePackNative = 5` (`application/x-msgpack-native`) and `MessagePackOutboxResolver { Standard, Native }` on `MessagePackOutboxSerializer`, `CreateRabbitMqDefault` and both registration helpers. Native output is .NET-only and little-endian-only. Every MessagePack serializer reads both formats.
- New `OutboxContentEncoding.ZstdDictionary = 2` (`content-encoding: x-zstd-dictionary`) and the optional `Princz.Outbox.Compression.Zstd` project (`ZstdDictionaryOutboxSerializer`, `ZstdOutboxDictionaries.Train`, `AddZstdDictionaryOutboxSerializer`): zstd level 3 with a trained dictionary over MemoryPack or either MessagePack resolver; the frame's dictionary id selects the dictionary on read, an unregistered id throws `InvalidDataException`.
- New `OutboxContentTypes.TryGetFormat(contentType)` and `TryGetEncoding(contentEncoding)` for direct RabbitMQ consumers.
- Breaking (only for exhaustive switches): the two enums gain members. No schema change.

## Review stage: benchmarks and docs (2026-11-10)

- Breaking (CI): the comparison report (`compare_results.py`) no longer shows "vs others" or "on base" ratios, since the libraries' rows do not give the same guarantees; it adds a `read+complete` rate. A failing allocation gate re-measures both commits and takes each side's lower reading (`--baseline-recheck`). A base commit that cannot be measured now fails the job unless the PR has the `benchmark-base-broken` label.
- Breaking (benchmarks): `SerailizeOutboxMessageBenchmark`, `InsertOutboxMessageBatch`, `StringPoolBenchmark` and the stale `Princz.Outbox.Benchmark/Results/*.md` are deleted. `GuidBenchmark.Shipped` measures `OutboxMessageIds.New()`. The database benchmarks throw unless `fsync` and `synchronous_commit` are on. `Princz.Outbox.Benchmark` exits 1 when a benchmark fails, and CI runs every benchmark once (`--job Dry`).
- Withdrawn claims: Lanes "reads 24-30% faster" (E10 measured no end-to-end read difference on localhost), "COMMIT costs 0.3-0.7 ms over ROLLBACK", "about the same confirm p99" for parallelism 16 (0.85 -> 1.21 ms). Several 2026-11-04/08 benchmark conclusions are marked inconclusive.

## Review stage: review fixes (2026-11-10)

- Breaking: `OutboxWriterMode` puts `Array` first (`Array = 0`, `Batch = 1`, `Copy = 2`), so `default(OutboxWriterMode)` is the documented default.
- Breaking (inbox): a generic consumer's default `ConsumerId` hashes its type arguments by namespace and name, without assembly versions; ids of non-generic consumers are unchanged.
- New: `OutboxSaveChangesInterceptor` takes an optional `IOutboxNotifier` and signals it once a save that added messages is committed (right after EF's own commit, or when a transaction started through the context commits).
- The Batch writer prepares its batch again (see Interface changes).
- Logging: a `Failed`, `Rejected` or alone-`Interrupted` publish result is logged at Error with the message id and status, as a thrown publish failure was before.

# 1.2.0-preview.1

Local preview only; no package is published by this change.

- Explicit `OutboxWriterMode` selection exposes the existing prepared, array and COPY producers. Existing registration flags/defaults and original constructor/method signatures remain available.
- `INpgsqlOutboxUnitOfWork` exposes the unit's active connection and transaction so factory-created producers can share business writes. Commit/disposal still belong to the unit.
- Opt-in publish-after-commit reuses owned bytes after the durable business commit. Bounded local capacity falls back to polling; process loss recovers through persisted lease expiry. Shutdown does not flush this cache.
- Opt-in overlapping batches use independent scopes and leases, with bounded total publishing and exclusive poison-message isolation. Single-dispatcher mode requires one batch.
- Optional versioned MessagePack/LZ4 project reads explicitly configured legacy formats. Direct RabbitMQ consumers need the new decoder before enabling writes; MassTransit continues sending its normal envelope.
- Experimental synchronous pooled payload reads remain disabled by default. Failure scratch buffers are rented only when required. Claim, completion and committed-queue age histograms are added.
- Optional CommandPool integration pins upstream `56d4cfd` and permits an explicit version override for comparison. It remains separate from business-transaction producers and the default solution.
- PR regression CI builds the solution and runs database, Redis and RabbitMQ tests with disposable containers. Test fixtures pin PostgreSQL 17/Redis 7 alpine images and run collections sequentially to bound test resource use.

No schema migration or change to the delivery guarantee is included. Duplicate delivery and reordering remain possible. Defaults for batch size, publish concurrency, polling, serialization and writer mode are unchanged. Prototype options should be tested against production latency, broker topology and crash recovery before rollout.
