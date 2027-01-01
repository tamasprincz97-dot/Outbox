# Outbox Dispatch

## Overview
This directory is the runtime of the outbox. It reads stored messages in batches, sends them through the registered
publisher, saves the outcomes and commits. It also contains the dependency injection entry points of the core package.

The work is split into layers:

- `OutboxDispatcher` handles one batch: read, publish, save, dispose. It applies the retry policy and decides which
  failures are charged to a message.
- `OutboxPipeline` overlaps up to `OutboxOptions.ConcurrentBatches` batches. Its drain can read again after releasing
  rows or after making progress on a full batch.
- `OutboxBackgroundService` is the hosted worker of the fresh lane. It wakes on a signal, at startup and on a poll, then
  drains until nothing is left.
- `OutboxRetryService` is the hosted worker of the due lane. It dispatches messages whose retry time has come, one batch
  at a time.
- `OutboxWakeRelay` hands the notifier's wakes to a running drain when there is more than one lane, so that a batch that
  hangs does not delay messages committed meanwhile.

A batch keeps its database transaction, connection and row locks open while it publishes. Delivery is therefore at least
once: if the save fails after a publish, the batch rolls back and its messages are sent again. The settings are in
[../Options](../Options/EGM.md), the batch memory is in [../Storage](../Storage/EGM.md), and the publisher and store
contracts are in [Princz.Outbox.Abstractions](../../../Princz.Outbox.Abstractions/Outbox/EGM.md).

Public types are `OutboxServiceCollectionExtensions`, `OutboxDispatcher`, `OutboxPipeline`, `OutboxNotifier`,
`OutboxDispatchState` and `OutboxDispatchResult`. All other types are internal.

## Interface
- `AddOutboxDispatcher(this IServiceCollection)` registers `OutboxOptions` with its validator, the in-process notifier,
  the dispatcher, the dispatch state and the pipeline, all as singletons. The application registers `IOutboxStore` and
  `IOutboxPublisher` itself. [OutboxServiceCollectionExtensions.cs:AddOutboxDispatcher]
- `AddOutboxProcessorBackgroundService(this IServiceCollection)` registers the two hosted workers with the notifier,
  state, pipeline and validator that they need, and the internal `OutboxWorkerMarker`, which tells the PostgreSQL startup
  check that this host dispatches. It does not register `OutboxDispatcher`, so call `AddOutboxDispatcher`
  too. [OutboxServiceCollectionExtensions.cs:AddOutboxProcessorBackgroundService]
- `AddOutboxCleanupService(this IServiceCollection)` registers the hosted cleanup service, its marker, a
  `TimeProvider.System` fallback and the options validator. It needs a registered `IOutboxRetention`.
  [OutboxServiceCollectionExtensions.cs:AddOutboxCleanupService]
- `AddSystemTextJsonSerializer` registers the JSON serializer, with or without source-generated contexts.
  [OutboxServiceCollectionExtensions.cs:AddSystemTextJsonSerializer]
- `AddOutboxSerializers` registers a default serializer plus serializers for single message types.
  [OutboxServiceCollectionExtensions.cs:AddOutboxSerializers]
- `OutboxDispatcher.DispatchAsync(CancellationToken ct = default)` dispatches one batch of fresh rows, and an overload
  takes the `OutboxReadLane`. [OutboxDispatcher.cs:DispatchAsync]
- `OutboxPipeline.DispatchAsync(CancellationToken ct = default)` runs one wave of `ConcurrentBatches` fresh batches. It
  is for hosts that drive dispatch themselves. [OutboxPipeline.cs:DispatchAsync]
- `OutboxDispatchResult(Acquired, Acknowledged, Retried, Released, PublisherUnavailable)` says what one batch or one
  wave achieved. `Retried` is the store's count of saved failures, so it includes the dead-lettered and the deferred
  messages.
  [OutboxDispatchResult.cs:OutboxDispatchResult] [OutboxDispatcher.cs:Retried]
- `OutboxDispatchState` tells health checks and dashboards when the worker started, when the last fresh batch started,
  since when the broker is in an outage, when the oldest pending message was written, and which destinations are paused.
  [OutboxDispatchState.cs:OutboxDispatchState]
- `OutboxNotifier` is the default `IOutboxNotifier` and works inside one process. [OutboxNotifier.cs:OutboxNotifier]
- Internal: `OutboxPipeline.DrainAsync` runs one drain for the worker and returns an `OutboxDrainResult`.
  [OutboxPipeline.cs:DrainAsync]
- Internal: `OutboxPipeline.RunBatchAsync` dispatches one batch of a lane, and `OutboxPipeline.MayHaveMore` decides
  whether a lane reads again. The retry worker uses both. [OutboxPipeline.cs:RunBatchAsync]
  [OutboxPipeline.cs:MayHaveMore]
- Internal: `OutboxDispatcher.RetryAfter(int retryCount, TimeSpan[] intervals)` is the retry policy. Null means
  dead-letter. [OutboxDispatcher.cs:RetryAfter]
- Internal: `OutboxDispatcher.DeferralDelay(Guid id, long nowUnixMilliseconds)` is how long a deferred row waits: its age,
  at least one and at most fifteen minutes. [OutboxDispatcher.cs:DeferralDelay]
- Internal: `OutboxChainedRead` carries the batch that the last save of a lane claimed to the next dispatch of that
  lane. [OutboxChainedRead.cs:OutboxChainedRead]
- Internal: `OutboxPhaseDeadline` is the reusable time limit of one phase of a batch.
  [OutboxPhaseDeadline.cs:OutboxPhaseDeadline]

## Invariants
### Registration
- `OutboxDispatcher` must be a singleton. The two registration methods throw `InvalidOperationException` when the last
  unkeyed registration is not one. [OutboxServiceCollectionExtensions.cs:EnsureSingletonDispatcherIfRegistered]
- The pipeline checks this again on its first batch: it resolves the dispatcher from two scopes and throws when the
  instances differ. A failed resolve is not cached, so the next batch tries again. [OutboxPipeline.cs:PublicationOnly]
- A registered store and publisher must be singletons, because one dispatcher keeps them for the life of the process.
  This is documented and not checked here. [OutboxServiceCollectionExtensions.cs:IOutboxPublisher]
- Without an `IOutboxPublisher`, service provider validation at build time (the default in Development) fails startup.
  Without that validation the host can start, but the workers log the resolution error and retry without dispatching.
  [OutboxServiceCollectionExtensions.cs:AddOutboxDispatcher] [OutboxPipeline.cs:GetRequiredService]
- Only one unkeyed `IOutboxSerializer` may be registered. A second registration through these methods throws
  `InvalidOperationException`, because the outbox resolves one serializer and would silently ignore the other.
  [OutboxServiceCollectionExtensions.cs:AddSerializer]

### One batch
- The phases run in order: read, publish, save, dispose. The first three use cancellation tokens with deadlines of
  `BatchReadTimeout`, `PublishBatchTimeout` and 30 seconds respectively. A store or publisher that ignores cancellation
  can exceed its deadline. A read or save canceled by its deadline surfaces as `TimeoutException`. The dispatcher
  sets no deadline for disposal, which rolls back an unsaved batch.
  [OutboxDispatcher.cs:SaveTimeout] [OutboxDispatcher.cs:DisposeAsync]
- A host stop leaves a running save 5 more seconds, because an outcome that is not recorded makes the message be sent
  again. [OutboxDispatcher.cs:OutcomeGracePeriod]
- For individual publishes, the dispatcher waits for all started calls before disposing the batch, even on error.
  A batch publisher must itself finish all access to unretained payloads before `PublishBatchAsync` returns or
  throws. [OutboxDispatcher.cs:PublishInWindowAsync] [OutboxDispatcher.cs:PublishBatchAsync]
- If `PublishBatchAsync` throws `OperationCanceledException` at the deadline or host stop, the dispatcher classifies
  reported outcomes and treats unwritten entries as `NotSent`. Any other exception fails the dispatch.
  No outcomes are saved and no retries charged, so already sent messages can be sent again.
  [OutboxDispatcher.cs:PublishBatchAsync]
- At most `PublishParallelism` publishes of a batch are unfinished at once. The batch publisher path is used only when
  `BatchPublish` is on, the publisher implements `IOutboxBatchPublisher`, the batch has more than one message and
  `PublishParallelism` is not 1. [OutboxDispatcher.cs:_batchPublisher]
- A finished publish is taken out of the window only after its own callback has run, never because it reads as
  completed. Reading a pooled `ValueTask` earlier throws on the completing thread and ends the process.
  [OutboxDispatcher.cs:Reap]
- A result exists only after the save committed, so its counts are durable. `Released` leaves out rows of an
  unregistered type that were released, which another read would bring straight back; deferred rows are in `Retried`.
  [OutboxDispatchResult.cs:Released]
- `DispatchAsync` throws `OperationCanceledException` when its token is canceled by the time the save has finished, even
  though the outcomes are committed. [OutboxDispatcher.cs:ThrowIfCancellationRequested]
- Await every `ValueTask` that `DispatchAsync` returns exactly once, because the state machines are pooled.
  [OutboxDispatcher.cs:PoolingAsyncValueTaskMethodBuilder]
- Start a phase deadline, make the calls of the phase, and stop the deadline after they have returned. The next phase
  can get the same token, so nothing may keep a token longer than its call. A source is used again only when `TryReset`
  returned true and the source is not canceled: the limit can pass during that call. [OutboxPhaseDeadline.cs:TryReset]

### Retries and outages
- N retry intervals allow N attempts. While attempts remain, the message waits the interval at index `retryCount`;
  otherwise it is dead-lettered, so the last interval is never waited. [OutboxDispatcher.cs:RetryAfter]
- A `Rejected` result dead-letters at once. For `Failed`, a publisher's `RetryAfter` hint of zero or more replaces the
  delay but does not add an attempt. [OutboxDispatcher.cs:Rejected]
- `Unavailable` spends a retry in a batch in which another message was published, and in the due lane unless this
  dispatcher's fresh lane is in an outage. In a fresh batch that published nothing it is treated as an outage, and the
  `Unavailable` messages are released without a charge. `Failed` messages are charged in every batch.
  [OutboxDispatcher.cs:brokerReachable]
- The fresh lane is in an outage from a fresh batch that released a message as `Unavailable` (without
  `DestinationMissing`) or `Outage` until a batch of either lane that started to publish after the last such fresh batch
  has published, a fresh batch charged through `ChargeUnavailableAfter`, or `PublishBatchTimeout` + 30 seconds without
  another such fresh batch. A batch that started earlier does not end it: its success can be older than the outage. A
  fresh batch with only unknown types, missing destinations, held-back sends or failures leaves the mark as it is.
  [OutboxDispatcher.cs:FreshLaneInOutage]
- Limits of that exemption. The mark belongs to one dispatcher, so one process: an instance whose fresh lane reads
  nothing, also because another instance holds the fresh rows, charges its due rows during an outage, and with several
  instances and few fresh rows a publisher that reports an outage only through timeouts is protected only in part. A due
  batch that ends before the first fresh batch of the outage is charged, and so is one that ends after the first publish
  of the recovery, or after a batch that started after the marking fresh batch but published a message just before the
  broker went down. A fresh lane that stalls on its own unavailable rows on a working broker also keeps the due lane
  from charging rows that fail the same way, so they stay first in the due lane and hold back the rows behind them, for
  as long as no batch that started after the stalled one publishes; `ChargeUnavailableAfter` ends this for both lanes.
  [OutboxDispatcher.cs:brokerReachable]
- A batch that released a message as an outage logs one warning with the reason, the message id and the type id when
  the reason differs from the one logged last; a batch that published clears it, so the next outage logs again. A
  dead-lettered message logs one error with its id, type id, attempts and error after its batch's save succeeded, beside
  the error line of a `Rejected` or `Failed` result. [OutboxDispatcher.cs:ReportOutage] [OutboxDispatcher.cs:LogDeadLetters]
- With `ChargeUnavailableAfter` set, the `Unavailable` messages of fresh batches are charged once such batches have
  published nothing for that long. A successful fresh publish or an `Outage` result resets the clock.
  [OutboxDispatcher.cs:FreshOutageExpired]
- `Outage` never spends a retry. Messages that were never sent, that were cut short by a host stop, or whose type is
  unknown are released (or, for an unknown type, deferred as below) without a charge too. [OutboxDispatcher.cs:Classify]
- `Unavailable` with `DestinationMissing` (state `NoDestination`) is charged by the rules of `Unavailable` in the fresh
  lane, `ChargeUnavailableAfter` included. In the due lane, `NoDestination` is charged when the row's `RetryCount` is
  above zero, also while the fresh lane is in an outage. `Unavailable` is charged there under the same condition, but
  only outside an outage of the fresh lane; during one the row is released. A row with `RetryCount` 0 there was only
  ever deferred, and is deferred again where one with a count would be charged.
  [OutboxDispatcher.cs:NoDestination]
- Rows of an unknown type and uncharged `NoDestination` rows are deferred when they are at least half of `BatchSize` in a
  fresh read of `BatchSize` rows and either a `NoDestination` row is among them or a row of an unknown type that a full
  read of this dispatcher released before (`_releasedUnknownUpTo`, compared by id, so a late commit below it counts
  too). In the due lane they are always deferred. Otherwise they are released. A deferral saves `OutboxRetry(Id,
  RetryCount - 1, error, DeferralDelay)`, so the stored count does not change; the error is the publisher's text, or
  `Type id N has no registered type or route in this process.`. Deferred rows are counted in `outbox.messages_deferred`,
  not in `outbox.messages_retried`. [OutboxDispatcher.cs:deferFresh]
- After the save, each failure is counted once, with the tag `outbox.type_id` of its row: dead-lettered (no delay),
  deferred (saved with the row's count minus one) or retried. The retried rows are counted this way only when the
  store's `Retried` equals the number of failures it was given, as with the built-in stores; otherwise the dispatcher
  adds that count minus the dead letters and deferrals, clamped at zero, without the tag. The boxed tag is cached per
  type id, shared with `outbox.unknown_type`, and nothing is counted when no listener is enabled on the three counters.
  [OutboxDispatcher.cs:CountFailures] [OutboxDispatcher.cs:TypeTag]
- An uncharged `NoDestination` row in the fresh lane reports the batch as `PublisherUnavailable`, deferred or not; in the
  due lane it does not. Unknown types never do. A `NoDestination` result does not stop the serial pass of interrupted
  messages. [OutboxDispatcher.cs:publisherUnavailable]
- The worker's outage pause grows only over drains that made no progress: a drain that acknowledged, charged or
  deferred a row before its outage starts the pause again at one second. [OutboxBackgroundService.cs:Record]
- A row whose `OutboxContentEncoding` has no name is never handed to a publisher. Its result is `UnknownType`, so it spends no
  retry. A batch that holds one is published row by row, also with `BatchPublish`. [OutboxDispatcher.cs:KnowsEveryEncoding]
  [Princz.Outbox.Test/TestCases/OutboxDispatcherDetailTests.cs:UnknownEncoding_IsNeverHandedToAPublisher_AndSpendsNoRetry]
- A row whose metadata has a higher version is treated in the same way. A row whose metadata is invalid is a dead letter at
  once, without its retries; the rest of the batch goes on. A row without metadata costs one length check.
  [OutboxDispatcher.cs:CanSend]
- A row that names a queue is treated like one of a newer version unless the publisher declares `SendsToQueues` and
  `OutboxQueues` knows the name. [OutboxDispatcher.cs:CanSend]
  A process with registered queue names and an unsupported publisher logs a warning on host start, and the dispatcher logs
  each of the first 256 unsupported queue names once. [OutboxIsolationService.cs:StartAsync] [OutboxDispatcher.cs:QueueNotSent]
  [Princz.Outbox.Test/TestCases/OutboxQueueTests.cs:RowThatCannotReachItsQueue_Waits_AndIsPublishedNowhere]
  [Princz.Outbox.Test/TestCases/OutboxDispatcherDetailTests.cs:MetadataOfANewerVersion_SpendsNoRetry_AndInvalidMetadata_IsADeadLetterAtOnce]
- An `Interrupted` message is republished alone in the same batch. If it is interrupted again, the failure is charged to
  it. When a lone republish finds the broker unavailable or the publish limit passes, the remaining interrupted messages
  are not republished and are released without a charge. [OutboxDispatcher.cs:PublishAloneAsync]
- The outage pause is 1, 2, 4 and then 5 seconds, and the pause after worker errors is 2, 4 and then 5 seconds.
  Both lanes use the same delays. Only a batch without an error ends an outage count.
  [OutboxBackgroundService.cs:GetPublisherOutageDelay] [OutboxBackgroundService.cs:GetErrorDelay]
- `OutboxDispatchState.OutageSince` ends with a drain that acknowledges a message, or with a drain that reads nothing
  once no drain has found the broker unavailable for `PublishBatchTimeout` plus 30 seconds. During an outage, a drain
  that read rows and acknowledged none restarts that period, also when its messages failed for other reasons. A drain
  that had an error or met an outage itself never ends it. [OutboxBackgroundService.cs:TrackStateOutage]

### Drains and lanes
- A lane reads again when its batch released rows, or when the batch was full and at least one message was acknowledged,
  retried or deferred. Without the progress condition, a full batch of rows released without an attempt (unknown types
  at their first full read) would be read in a tight loop.
  [OutboxPipeline.cs:MayHaveMore]
- With more than one lane, a lane of the worker's drain also reads once more after a partial batch when a wake is
  waiting. While no older batch runs, a drain serves at most 32 wakes this way and then hands back to the worker.
  [OutboxPipeline.cs:TakeWaitingWake] [OutboxPipeline.cs:FreeWakes]
- After an outage, an error, a host stop or the row limit no lane starts another read. Batches that already run still
  save their outcomes, and a real failure outranks a cancellation. [OutboxPipeline.cs:MayReadLocked]
- A drain ends after about one billion rows and hands back to the worker, because its totals are 32-bit integers.
  [OutboxPipeline.cs:DrainRowLimit]
- With `ClaimWithSave`, a full batch that made progress and met no outage claims the next batch in its save. Only the
  fresh lanes of a drain do this; the retry worker and `DispatchAsync` do not. The lane owns the claimed batch and
  disposes it if it never dispatches it, which releases the rows. [OutboxChainedRead.cs:Next]
  [OutboxPipeline.cs:ClaimWithSave]
- With one lane, the first batch of a drain is saved without a claim, so the second batch is read separately and its
  save is the first that can claim. [OutboxPipeline.cs:RunWaveAsync]
- In a multi-lane worker drain with a wake relay, a full read can start free lanes before publishing its batch.
  After a full batch without progress, suppress this fan-out until a batch acknowledges or retries a message.
  Otherwise rows released without an attempt can trigger a read loop. Check the flag and request lanes under the same lock. Reset
  the flag for each new drain, since another process may have taken those rows. [OutboxPipeline.cs:_fullWithoutProgress]
- A wake during a drain waits up to 50 milliseconds for a running lane before a free slot serves it.
  [OutboxPipeline.cs:WakeGrace]
- `IOutboxWakeSink.OnWake` runs under the relay's lock. It takes only the drain's lock and must not block or call the
  relay; the reverse lock order would deadlock. [OutboxWakeRelay.cs:OnWake]
- The channel of `OutboxNotifier` holds one wake and allows one reader. The pending flag is cleared after the read and
  before the caller reads the store, so no signal is lost. [OutboxNotifier.cs:_pending]
- The worker wakes once at startup and on every `PollInterval`, so a lost signal delays a message by at most one poll
  while the worker is idle. [OutboxBackgroundService.cs:PollAsync]
- A poll that finds the worker idle marks the next fresh read, whose messages count as found by the poll
  (see [Telemetry](../../Telemetry/EGM.md)). A draining worker is not marked. [OutboxBackgroundService.cs:WakeByPoll]
- The poll's wake comes before the backlog refresh, so a hung database does not delay it. A refresh that found a pending
  message older than 10 s wakes the worker once more, because the query may have moved the store's fresh claim bound below a row the
  previous bound hid (see [Storage](../../../Princz.Outbox.Persistence.Npgsql/Outbox/Storage/EGM.md)). A younger
  message cannot have been hidden, so it gets no extra wake. The refresh never throws. [OutboxBackgroundService.cs:RefreshOldestPendingAgeAsync]
- A failure of the notifier's wait leaves `ExecuteAsync` as an exception and ends the fresh worker. It is not retried
  like a dispatch error. [OutboxBackgroundService.cs:WaitAsync] [OutboxWakeRelay.cs:_ended]
- The retry lane runs one batch at a time, so it holds at most one dispatch connection in addition to the fresh lanes.
  [OutboxRetryService.cs:ExecuteAsync]
- Dispose the pipeline only after the worker has stopped, as the host does. [OutboxPipeline.cs:Dispose]

## Side Effects
- Database access goes only through `IOutboxStore` and its batches. Each running batch holds one connection, one
  transaction and the locks of its rows. This directory contains no SQL. [OutboxDispatcher.cs:ReadBatchAsync]
- Broker access goes only through the registered `IOutboxPublisher`. [OutboxDispatcher.cs:StartPublish]
- The destination of a row is the queue that it names, or else that of its type, so one type can have several. A row that
  cannot be sent gets none. [OutboxIsolation.cs:Of] [Princz.Outbox.Test/TestCases/OutboxIsolationTests.cs:HangingQueue_PausesItsOwnRows_AndNoOtherRowsOfTheType]
- `OutboxIsolationService` starts before the two workers. It does nothing unless `OutboxOptions.DestinationTimeout` is positive;
  then it fails the start when the publisher, the store or `BatchPublish` cannot support it, and then runs one early claim at a
  time (probe, release, sweep). No pause can begin before it runs. [OutboxIsolationService.cs:StartAsync]
- A row of a paused destination is put off with the error `Paused: <destination>` and an unchanged retry count, and is counted in
  `OutboxDispatchResult.PutOff`, not as deferred. An empty probe walk captures the destination's put-off version at page one and
  checks pending or newer saves atomically with ending the pause, while a put-off save that commits after a pause ends triggers
  an immediate release so rows are not stranded until the 60 s sweep. [OutboxDispatcher.cs:PutOff]
  [OutboxIsolation.cs:TryEndPauseIfEmpty]
- A pause logs a warning when it starts and every 5 minutes, and an Information line when it ends. With each sweep the loop
  counts the marked rows for a gauge, for at most 5 seconds; a failed count is swallowed and takes the value away.
  [OutboxIsolation.cs:CountPausedAsync]
- Besides it, two hosted services run for the life of the host. The fresh worker also runs a poll loop, and a wake relay loop when
  `ConcurrentBatches` is above 1. [OutboxServiceCollectionExtensions.cs:AddHostedService]
  [OutboxBackgroundService.cs:ExecuteAsync]
- The fresh worker queries the backlog at most every 5 seconds (a poll tick up to half a second early counts), with a 5
  second limit, for the gauges, for `OutboxDispatchState` and, in the PostgreSQL store, for the fresh claim's lower id
  bound. A failed query is swallowed and marks the dead-letter count as unavailable.
  [OutboxBackgroundService.cs:RefreshOldestPendingAgeAsync]
- The dispatcher writes the dispatch counters and histograms that [../../Telemetry](../../Telemetry/EGM.md) defines. It
  counts published messages before the save, so a failed save counts them again when they are resent.
  [OutboxDispatcher.cs:MessagesPublished]
- With a listener on the activity source, each batch that is not empty creates one `outbox.dispatch` span that links the
  stored traceparents, one link per row with a valid traceparent. A row whose traceparent equals its neighbour's reuses
  the parsed context. Each wake creates an `outbox.worker.wake` span. [OutboxDispatcher.cs:StartBatchActivity]
  [OutboxDispatchTracing.cs:RecordWorkerWake]
- The fresh worker logs its start, stop and drains. Both workers log errors, outages and recovery. A thrown batch
  publisher error reaches the worker as a dispatch error, not as individual publish failures.
  [OutboxBackgroundService.cs:OutboxLogger] [OutboxRetryService.cs:OutboxLogger]
- The dispatcher logs individual publish exceptions except for cancellation at the deadline or host stop. It logs
  `Failed` and `Rejected` reports and each unknown type id once per process. It does not log each `Unavailable` or
  `Outage` result, only one warning per outage reason and one error per dead-lettered message.
  [OutboxDispatcher.cs:Threw] [OutboxDispatcher.cs:LogPublishReported] [OutboxDispatcher.cs:ReportOutage]
  [OutboxDispatcher.cs:LogDeadLetters]
- Shared arrays come from `ArrayPool`. Arrays that hold error text are cleared before they go back.
  [OutboxDispatcher.cs:ArrayPool]
- Type ids already logged as unknown stay in a static dictionary for the life of the process, each with its boxed tag
  and its error text, so a warm batch of them allocates nothing.
  [OutboxDispatcher.cs:s_unknownTypes]
- With more than one lane, the pipeline keeps one idle drain with a timer until it is disposed.
  [OutboxPipeline.cs:CreateGraceTimer]

## Verification
- Run: `dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release` from the repository root. The test project
  needs Docker, because it uses Testcontainers.
- Run:
  `dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release --filter "FullyQualifiedName~OutboxDispatcherContractTests|FullyQualifiedName~OutboxDispatcherDetailTests|FullyQualifiedName~OutboxDispatcherWindowTests|FullyQualifiedName~OutboxDispatcherDeadlineTests|FullyQualifiedName~OutboxDispatcherBatchPublisherTests|FullyQualifiedName~OutboxDrainAndMetricsTests|FullyQualifiedName~OutboxWorkerRegressionTests|FullyQualifiedName~OutboxPhaseDeadlineTests|FullyQualifiedName~OutboxDispatchStateTests|FullyQualifiedName~OutboxNotifierTests|FullyQualifiedName~OutboxChainedReadTests|FullyQualifiedName~OutboxRegistrationCompatibilityTests|FullyQualifiedName~OutboxOldestPendingAgeTests"`
  from the repository root, for the tests that cover this directory.
