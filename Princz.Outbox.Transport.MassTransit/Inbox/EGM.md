# MassTransit inbox

## Overview
The outbox delivers at least once, so a MassTransit consumer can receive the same message again. These adapters pass
each delivery to `InboxProcessor` in the core package. It claims a marker for the message and consumer and commits it
with the business writes made through the same transaction. While the committed marker exists, a repeat delivery
completes without running the consumer.

There are three ways to use it. `InboxConsumer<T>` is a base class for one message per transaction.
`InboxBatchConsumer<T>` is a base class for a whole MassTransit batch in one transaction. `InboxFilter<T>` adds the same
behaviour to a consumer that does not derive from a base class, and its business writes commit with the marker only when
the consumer uses the same `OutboxDbContext` as the EF Core repository. This directory contains only the MassTransit
adapters; the transaction rules belong to the core package. All types are in the namespace
`Princz.Outbox.Transport.MassTransit`.

## Interface
- `InboxConsumer<T>` is a public abstract class that implements `IConsumer<T>`. Its constructor takes an
  `IInboxRepository` and an `ILogger<InboxConsumer<T>>`. [InboxConsumer.cs:InboxConsumer]
- A subclass implements
  `protected abstract Task ConsumeMessage(T message, IInboxProcessingSession session, CancellationToken ct)`, its
  business handler. [InboxConsumer.cs:ConsumeMessage]
- `InboxBatchConsumer<T>` is a public abstract class that implements `IConsumer<Batch<T>>`. Its constructor takes an
  `IInboxRepository` and no logger. [InboxBatchConsumer.cs:InboxBatchConsumer]
- A subclass implements
  `protected abstract Task ConsumeMessages(IReadOnlyList<T> messages, IInboxBatchProcessingSession session, CancellationToken ct)`,
  which receives only the new messages of the batch. [InboxBatchConsumer.cs:ConsumeMessages]
- Both base classes have `protected virtual int ConsumerId`, the consumer's half of the deduplication key. It defaults
  to `InboxConsumerId.Of(GetType())` and can be overridden with a fixed value. [InboxConsumer.cs:ConsumerId]
- `InboxFilter<T>(IRegistrationContext context, int consumerId)` is a public sealed class that implements
  `IFilter<ConsumeContext<T>>`. It runs the rest of the pipe, which contains the consumer, as the handler.
  [InboxFilter.cs:InboxFilter]
- On all three types `T` must be a class. Subclasses and registrations written for the former `IOutboxEvent` constraint
  compile unchanged, and removing a constraint keeps assemblies built against the earlier version
  working. [InboxFilter.cs:InboxFilter]
- Internal: `InboxMessage<T>.IsOutboxEvent`, a constant per message type, chooses the key; `InboxMessage.Key` and
  `InboxMessage.SentTime` read an ordinary message's key and sent time. [InboxMessage.cs:Key]
- Internal: `InboxMessage.Flow` lets the messages that the handler publishes find the consumed one, for their conversation id,
  initiator id and headers. Each type holds it until the delivery ends. [InboxMessage.cs:Flow]
- `InboxMessageIdMissingException`, derived from `ArgumentException`, is what an ordinary message without a lasting id
  fails with, so that a redelivery can ignore it. [InboxMessageIdMissingException.cs:InboxMessageIdMissingException]

## Invariants
All three types:

- The deduplication key is the pair of the message's id and the consumer id. For a message with `IOutboxEvent` the id is
  its `OutboxMessageId`, as before, so existing markers stay valid. For any other message it is MassTransit's original
  message id: the header `MT-OriginalMessageId`, else the message id. A scheduled redelivery gets a new message id and
  carries the first one in that header; a delayed redelivery and a message moved back from the error queue keep their
  id. Each of them is a duplicate once the first delivery committed. [InboxMessage.cs:Key]
- The age of an ordinary message comes from MassTransit's sent time. For raw JSON MassTransit reads that time from the
  message id, so only a NewId gives a real age. A scheduled redelivery's sent time is the time it was sent again; a
  delayed redelivery of the envelope keeps the first one. [InboxMessage.cs:SentTime]
- The handler runs while the marker is uncommitted. Database writes made through the session commit together with the
  marker. The processor owns the commit, so a handler must not commit, roll back or dispose the session.
  [Princz.Outbox/Inbox/InboxProcessor.cs:CommitAsync]
- A message whose `OutboxMessageId` is `Guid.Empty` fails the delivery with `ArgumentException` before any database work.
  An ordinary message with neither a message id nor the header, or an envelope that is a scheduled redelivery
  (`MT-Redelivery-Count`, `MT-Scheduling-TokenId`) without `MT-OriginalMessageId`, fails with
  `InboxMessageIdMissingException`, an `ArgumentException`. A redelivery that makes a new message id must ignore that
  exception, because raw JSON shows no sign of a redelivery and its new id would be taken as the key. In a batch, one
  such message fails the whole batch, and MassTransit moves all its messages to the error queue unless a retry takes them.
  [InboxMessage.cs:Key] [Princz.Outbox/Inbox/InboxProcessor.cs:ThrowArgumentException]
- A duplicate completes normally without running the handler, so MassTransit acknowledges it. [InboxConsumer.cs:Consume]
- Two consumers of the same message need different consumer ids. With equal ids, one skips what the other has processed.
  This is documented, not enforced. [InboxFilter.cs:consumerId]
- A repository that retries (EF Core with `EnableRetryOnFailure()`) can run the handler more than once for one delivery,
  so effects outside the database need their own protection against repetition.
  [Princz.Outbox/Inbox/InboxProcessor.cs:EnableRetryOnFailure]
- A null constructor argument throws `ArgumentNullException` when the object is created, not on the first message.
  [InboxConsumer.cs:ArgumentNullException]

Base classes:

- The default consumer id is a 32-bit hash of the full type name. Renaming or moving the class changes the id, and
  messages still inside the inbox retention window are then processed again if they are redelivered. Override
  `ConsumerId` with the old value to prevent this. [InboxConsumer.cs:ConsumerId]
- Two names can have the same hash, with odds of about n^2 / 2^33 for n consumers. Override `ConsumerId` in one of them
  to resolve it. [InboxConsumer.cs:collision]
- `InboxConsumer<T>` reads `ConsumerId` once per consumer instance. `InboxBatchConsumer<T>` reads it on every batch.
  [InboxConsumer.cs:_consumerId]
- The static field `_first` is set once and never replaced. A second consumer type for the same message uses the
  dictionary in `InboxConsumerId`. [InboxConsumer.cs:_first]

Batches:

- A batch is atomic. If `ConsumeMessages` throws, every marker and write of the batch rolls back. A message that always
  fails therefore fails its whole batch every time, unless `ConsumeMessages` handles it or the endpoint's retry and
  error queue take the batch. [InboxBatchConsumer.cs:ConsumeMessages]
- `ConsumeMessages` receives each new message once, in delivery order. Messages that were already processed, and repeats
  within the batch, are left out. The first delivery supplies the payload for a repeated id. Each mixed attempt filters
  into a list sized to the claim count using a private copy of the claimed ids. [InboxBatchConsumer.cs:remaining]
- `InboxBatchConsumer<T>` needs a repository that can claim groups. Both built-in repositories can. The default
  implementation in `IInboxRepository` throws `NotSupportedException`.
  [Princz.Outbox.Abstractions/Inbox/Repository/IInboxRepository.cs:NotSupportedException]
- The endpoint's prefetch count must be at least the batch size. This is documented, not enforced.
  [InboxBatchConsumer.cs:prefetch]

`InboxFilter<T>`:

- Add the filter to the message pipe of one consumer, so that the consumer id belongs to that consumer. The pipe runs
  before the consumer is created and does not know its type. This is documented, not enforced.
  [InboxFilter.cs:UseFilter]
- Configure `UseMessageRetry`, `UseDelayedRedelivery` and `UseScheduledRedelivery` on the receive endpoint, never on the
  consumer. This is documented, not enforced. [InboxFilter.cs:UseMessageRetry]
- A retry on the consumer runs inside the filter's transaction, so the writes of a failed attempt commit with the
  attempt that succeeds. A redelivery on the consumer commits the failed attempt with its marker, and the redelivered
  message is then skipped as a duplicate. [InboxFilter.cs:UseScheduledRedelivery]
- With the filter, business writes commit with the marker only when the EF Core repository is registered with the
  `AddInboxServicesOnSharedContext<TContext>()` and the consumer injects the scope's `TContext`. The non-generic
  `AddInboxServices()` does this for `OutboxDbContext`, or a derived context registered as that same instance. [InboxFilter.cs:Npgsql]
- `AddInboxServices<TDbContext>()` gives the repository its own context. The consumer's saves then commit apart from the
  marker and survive a failed delivery, and changes that it only tracks are never written. The Npgsql repository gives a
  plain consumer no access to the transaction. In both cases use `InboxConsumer<T>` and its session.
  [Princz.Outbox.Persistence.EFCore/Inbox/EFCoreInboxServiceCollectionExtensions.cs:CreateDbContext]
- The filter must call `NotifyConsumed` when the consumer did not run. Otherwise MassTransit moves the duplicate to the
  endpoint's `_skipped` queue. [InboxFilter.cs:NotifyConsumed]
- With `EnableRetryOnFailure()` every failed attempt publishes a `Fault<T>`, also when a later attempt succeeds. Prefer
  `UseMessageRetry` with this filter. [InboxFilter.cs:EnableRetryOnFailure]
- The repository and the logger must come from the delivery's consume scope. The consumer is created in the same scope,
  which is how it shares the `DbContext` when the repository uses the scope's context. [InboxFilter.cs:GetScope]

## Side Effects
- Each new delivery inserts a marker row and commits it with the handler's writes, through `InboxProcessor` and the
  repository. No SQL is issued in this directory. [InboxConsumer.cs:ProcessAsync]
- A batch claims all its markers with one statement and commits once. [InboxBatchConsumer.cs:ProcessBatchAsync]
- The completion or failure of the returned task decides MassTransit's acknowledgement, retry and error handling.
  Nothing is acknowledged directly. [InboxFilter.cs:Send]
- For a duplicate, the filter reports the delivery to MassTransit as consumed, with the consumer type
  `InboxFilter (duplicate)`. [InboxFilter.cs:NotifyConsumed]
- The filter creates a consume scope for each delivery, or reuses the one on the context, and disposes its handle when
  `Send` ends. [InboxFilter.cs:ConsumeScopeProvider]
- `InboxProcessor` counts duplicates and processed messages, and records the handler duration and the message age.
  [Princz.Outbox/Inbox/InboxProcessor.cs:InboxHandlerDuration] [Princz.Outbox/Inbox/InboxProcessor.cs:InboxMessagesProcessed]
- `InboxProcessor` writes a Debug entry per duplicate to the logger that `InboxConsumer<T>` and `InboxFilter<T>` pass.
  The batch path takes no logger and writes no entry. [Princz.Outbox/Inbox/InboxProcessor.cs:LogInboxDuplicateMessage]
- The default consumer ids are cached in static state for the lifetime of the process, which keeps the consumer types
  loaded. [Princz.Outbox/Inbox/InboxConsumerId.cs:Ids]

## Verification
- Run: `dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release` from the repository root. It needs Docker
  (Testcontainers).
- Narrowed run:
  `dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release --filter "FullyQualifiedName~InboxFilterTests|FullyQualifiedName~InboxConsumerIdTests|FullyQualifiedName~InboxIdempotencyTests|FullyQualifiedName~InboxProcessingTests|FullyQualifiedName~InboxEndToEndTests"`
