# Inbox Processing

## Overview
This directory is the consumer side of the library. `InboxProcessor` makes the handling of a delivered message
idempotent for any transport. It claims the dedup marker of the message, runs the handler inside the same database
transaction and commits both together. A message that was already processed is skipped and reported as success, so the
caller can acknowledge it.

`InboxConsumerId` computes the consumer half of the dedup key from a consumer type. `InboxRepositoryRegistration` lets
the persistence packages register one inbox repository and detect conflicting registrations.

`InboxProcessor` and `InboxConsumerId` are public. `InboxRepositoryRegistration` is internal. The repository and session
contracts are in
[Princz.Outbox.Abstractions/Inbox/Repository](../../Princz.Outbox.Abstractions/Inbox/Repository/EGM.md); the MassTransit
package wraps the processor in consumer base classes and a consume filter.

## Interface
- `InboxProcessor.ProcessAsync<TState>(repository, messageId, consumerId, handler, state, logger, ct)` processes one
  delivery. [InboxProcessor.cs:ProcessAsync]
- `InboxProcessor.ProcessBatchAsync<TState>(repository, messageIds, consumerId, handler, state, ct)` processes a group
  of deliveries with one claim, one handler run and one commit. It takes no logger.
  [InboxProcessor.cs:ProcessBatchAsync]
- `ProcessAsync<TState>(repository, messageId, sentTime, consumerId, handler, state, logger, ct)` and
  `ProcessBatchAsync<TState>(repository, messageIds, sentTimes, consumerId, handler, state, ct)` do the same for ids that
  this library did not make, such as MassTransit's message id. Only the age differs: it comes from the sent time, never
  from the id. `sentTimes` must be as long as `messageIds`, or `ArgumentException`. [InboxProcessor.cs:Start]
  [InboxProcessor.cs:StartBatch]
- `InboxConsumerId.Of(Type consumerType)` returns the default consumer id of a type. [InboxConsumerId.cs:Of]
- `InboxConsumerId.Name(Type consumerType, string name)` makes that id the hash of a fixed name, for this process. Call it at
  startup. It throws `InvalidOperationException` when the type is in use with another id, or another type has the same id.
  [InboxConsumerId.cs:Name] [InboxConsumerId.cs:Shared]
- Internal: `InboxConsumerId.Hash(Type)` computes the id cached by `Of(Type)`. Tests and benchmarks use
  `StableName(Type)` to build the equivalent name and `Of(string)` to hash a name directly.
  [InboxConsumerId.cs:Hash] [InboxConsumerId.cs:StableName]
- Internal: `InboxRepositoryRegistration.Add(services, provider, dataSource, lockWaitMilliseconds, descriptor)`
  registers the `IInboxRepository` for the Npgsql and EF Core packages. [InboxRepositoryRegistration.cs:Add]
- Internal: `OutboxConsumedMessage` is the message that `InboxConsumer<T>` or `InboxFilter<T>` handles now. A batch sets none. It flows with the async call, and only
  writers with a serializer of `CreateMassTransit` read it. It reads the delivery at the first such publish. The inbox
  class disposes it when the delivery ends, so work that a handler did not await takes nothing over. [OutboxConsumedMessage.cs:SetCurrent] [OutboxConsumedMessage.cs:Dispose]

## Invariants
- Acknowledge a delivery, or every delivery of a group, only after the returned task has completed successfully. After
  an exception, do not acknowledge it. On Kafka, seek back to the failed message before any later offset is stored, or
  the message is skipped. [InboxProcessor.cs:ProcessAsync]
- The handler runs only when the claim returned a session. A duplicate completes successfully without running the
  handler. [InboxProcessor.cs:BeginProcessingAsync]
- When the claim, the handler or the commit throws, the session is disposed first, which rolls back the marker and every
  write enlisted in it. The exception then reaches the caller. [InboxProcessor.cs:AttemptAsync]
- The cancellation token covers the claim and the handler. After the handler has returned, the commit is not cancelable,
  so finished work is not thrown away. [InboxProcessor.cs:CommitAsync]
- With a retrying repository, the handler can run more than once in one call, each time with a new session and the same
  state. External side effects need their own idempotency. [InboxProcessor.cs:ExecuteProcessingAsync]
- The processor owns the session. The handler must not commit, roll back or dispose the transaction or the EF context,
  and must not use the session after its own task has completed. [InboxProcessor.cs:IInboxProcessingSession]
- `Guid.Empty` as a message id throws `ArgumentException`, because deduplicating on it would drop every later message
  without an id. Argument checks throw before any database work. [InboxProcessor.cs:ThrowArgumentException]
- A group is atomic: any failure rolls back every marker and every write. To get past one failing message, process the
  deliveries one at a time. [InboxProcessor.cs:AttemptBatchAsync]
- The batch handler must process only the ids in `NewMessageIds`. The processor does not check this.
  [InboxProcessor.cs:NewMessageIds]
- An empty group completes without a call to the repository. [InboxProcessor.cs:CompletedTask]
- A group holds its markers and row locks until the commit, so keep groups small. The code sets no maximum.
  [InboxProcessor.cs:ProcessBatchAsync]
- A failed commit does not prove that nothing was committed. If it was, the redelivery finds the marker and is a
  duplicate. [InboxProcessor.cs:ProcessAsync]
- When a retrying EF Core repository runs out of retries, the caller sees `RetryLimitExceededException` with the last
  failure as its inner exception. A caller that sorts failures by type must unwrap it.
  [InboxProcessor.cs:RetryLimitExceededException]
- Await the returned `ValueTask` exactly once. [InboxProcessor.cs:PoolingAsyncValueTaskMethodBuilder]
- The consumer id is stored in every inbox row, so the hash and the stable name must never change between versions. It
  is a 32-bit FNV-1a hash over the UTF-16 code units, low byte first. [InboxConsumerId.cs:FnvOffsetBasis]
- `Hash(Type)` must hash exactly the characters that `StableName(Type)` returns. [InboxConsumerId.cs:StableName]
- Renaming or moving a consumer type changes its id, and messages that are still inside the inbox retention window are
  then processed again. `Name` with the old full name keeps the id. [InboxConsumerId.cs:Name]
- Two consumers of one message whose names hash to the same id share markers, so one skips what the other processed.
  Only a type with a `Name` is compared with the others in use. The odds are about n^2 / 2^33 for n consumers. [InboxConsumerId.cs:InboxConsumerId]
- Only one unkeyed `IInboxRepository` can be registered. Repeating the same registration does nothing; a different
  provider, data source or lock-wait timeout, or a repository registered by other means, throws
  `InvalidOperationException`. [InboxRepositoryRegistration.cs:InvalidOperationException]

## Side Effects
- Database work goes only through the `IInboxRepository` that the caller passes. Each attempt opens one transaction.
  [InboxProcessor.cs:BeginProcessingAsync]
- The counter `inbox.duplicates_detected` is increased for each duplicate. A group counts its duplicates right after the
  claim, so an attempt that is retried can count them again. [InboxProcessor.cs:InboxDuplicatesDetected]
- The histogram `inbox.handler_duration` records the handler and the commit of each attempt that claimed a marker, also
  when the attempt fails. A group records one value. [InboxProcessor.cs:InboxHandlerDuration]
- The counter `inbox.messages_processed` adds the new messages of the same attempts, also when nobody listens to the
  duration: 1 for a delivery, the count of new ids for a group. [InboxProcessor.cs:InboxMessagesProcessed]
- While something listens to `inbox.message_age_at_handler`, each new message records, just before the handler, the
  system clock minus the time in its id, in seconds and at least 0. A repeated id of a group records once. Ids before
  `OutboxMessageIds.MinTimestamp` or more than a minute ahead record nothing and count once in
  `inbox.message_age_unknown`. The sent-time overloads record the clock minus the sent time with the same limits, and
  count a missing sent time there too; they never read the time from the id. Without a listener on either instrument the
  clock is not read. A mixed group of the sent-time overload allocates one `HashSet<Guid>` to find the first position of
  each new id. [InboxProcessor.cs:RecordAge] [InboxProcessor.cs:RecordSentAgesAtHandler]
  An all-new group walks the input array. A mixed group walks the distinct claimed ids, using the built-in repositories'
  `HashSet<Guid>` enumerator without boxing. Other repositories may allocate an enumerator once per mixed attempt.
  [InboxProcessor.cs:RecordAgeAtHandler] [InboxProcessor.cs:RecordAgesAtHandler]
- `ProcessAsync` opens a log scope with the message id and logs a duplicate at Debug level. The batch method logs
  nothing. [InboxProcessor.cs:BeginMessageScope] [InboxProcessor.cs:LogInboxDuplicateMessage]
- `InboxConsumerId.Of` caches every consumer type in a static dictionary that is never cleared, so a type from a
  collectible assembly cannot be unloaded. [InboxConsumerId.cs:Ids]
- `InboxRepositoryRegistration.Add` adds the repository descriptor and a marker singleton to the service collection.
  [InboxRepositoryRegistration.cs:Add]

## Verification
- Run: `dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release` from the repository root. The test project
  needs Docker, because it uses Testcontainers.
- Run:
  `dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release --filter "FullyQualifiedName~InboxProcessingTests|FullyQualifiedName~InboxConsumerIdTests|FullyQualifiedName~InboxIdempotencyTests"`
  from the repository root, for the tests that cover this directory.
