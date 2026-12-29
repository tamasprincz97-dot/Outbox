# EF Core Inbox

## Overview
The inbox skips a delivery when `outbox.inbox_messages` already holds a marker for that message and consumer. Store
the marker and the consumer's business changes in the same transaction. The EF Core entry points cover two situations.

When the application already has its own transaction, `EFCoreInbox` claims the marker on it and the application
commits. When the library should own the transaction, `AddInboxServices` registers an `IInboxRepository` that opens,
commits and rolls back for each delivery.

## Interface
- `TryClaimInboxAsync(context, messageId, consumerId, ct)` is a public extension on `DbContext`. It claims the marker
  on the current transaction and returns true for a new message, or false when a marker already exists.
  [EFCoreInbox.cs:TryClaimInboxAsync]
- `ProcessInboxInTransactionAsync(context, messageId, consumerId, handler, state, lockWaitTimeout, ct)` is a public
  extension that claims the marker and runs the handler only for a new message. It returns true when the handler ran.
  [EFCoreInbox.cs:ProcessInboxInTransactionAsync]
- `AddInboxServices(services, lockWaitTimeout)` is a public extension that registers a scoped `IInboxRepository` on
  the scope's `OutboxDbContext`. [EFCoreInboxServiceCollectionExtensions.cs:AddInboxServices]
- `AddInboxServices<TDbContext>(services, lockWaitTimeout)` is a public extension that registers a scoped
  `IInboxRepository` with its own context from `IDbContextFactory<TDbContext>`. Both forms also have an overload
  without the timeout. [EFCoreInboxServiceCollectionExtensions.cs:IDbContextFactory]
- `AddInboxServicesOnSharedContext<TContext>(services, lockWaitTimeout = null)` is a public extension that registers a
  scoped `IInboxRepository` on the scope's `TContext`, for any `IOutboxDbContext`. It refuses a
  transient context and, under a retrying strategy, a context that is in use. `AddInboxServices()` checks neither. [EFCoreInboxServiceCollectionExtensions.cs:AddInboxServicesOnSharedContext]
- `InboxMessageEntity` and `InboxMessageConfiguration` are public and sealed and map the marker table.
  [InboxMessageEntity.cs:InboxMessageConfiguration]
- Subdirectory: [Repository](./Repository/EGM.md) contains the public session type and the internal repository.
  [Princz.Outbox.Persistence.EFCore/Inbox/Repository/IEFCoreInboxProcessingSession.cs:IEFCoreInboxProcessingSession]

## Invariants
- `TryClaimInboxAsync` and `ProcessInboxInTransactionAsync` require a current transaction on the context and throw
  `InvalidOperationException` without one. The marker would otherwise commit at once, and a failed handler could not
  release it. [EFCoreInbox.cs:CurrentTransaction]
- For these two methods the caller owns `SaveChanges`, commit, rollback, disposal and execution-strategy retries.
  [EFCoreInbox.cs:ProcessInboxInTransactionAsync]
- Acknowledge the delivery only after a successful commit, whether the result was true or false. Nothing enforces
  this. [EFCoreInbox.cs:ProcessInboxInTransactionAsync]
- After an exception, roll back and allow redelivery, and use a fresh context for every retried unit. Nothing enforces
  this. [EFCoreInbox.cs:ProcessInboxInTransactionAsync]
- After a successful claim, write the business changes through the same context, so that they commit with the marker.
  [EFCoreInbox.cs:TryClaimInboxAsync]
- The context must use an Npgsql connection and transaction, otherwise these two methods throw
  `NotSupportedException`. [EFCoreInbox.cs:NotSupportedException]
- A message id must not be empty. These two methods throw `ArgumentException` for it, and a check constraint rejects
  it for every other writer. [InboxMessageEntity.cs:CK_inbox_messages_message_id_not_empty]
- The primary key is (`MessageId`, `ConsumerId`). The caller supplies both values, so a consumer id must stay stable
  across releases, or old messages count as new. [InboxMessageEntity.cs:HasKey]
- `ProcessedOnUtc` is set by the database clock, not by the application. [InboxMessageEntity.cs:HasDefaultValueSql]
- A lock-wait timeout must be between 1 ms and 2,147,483,647 ms, otherwise `ArgumentOutOfRangeException` is thrown.
  `AddInboxServices` checks it at registration. Null sets no limit.
  [EFCoreInboxServiceCollectionExtensions.cs:ValidateLockWaitTimeout]
- The lock-wait timeout applies only to the claim, not to the handler's SQL. [EFCoreInbox.cs:lockWaitTimeout]
- Only one inbox repository configuration can be registered. An identical repeat is ignored, and a different one
  throws `InvalidOperationException`. The forms therefore cannot be combined, nor can two contexts.
  [EFCoreInboxServiceCollectionExtensions.cs:InboxRepositoryRegistration]
- `AddInboxServicesOnSharedContext` and the non-generic `AddInboxServices` share the scope's context, so a failed attempt
  clears everything tracked in it and drops the events added to it. Use the generic `AddInboxServices` for a dedicated context.
  [EFCoreInboxServiceCollectionExtensions.cs:ownsContext]
- On a shared context use one scope for each delivery, and load, change and stage nothing before the claim. When a retrying
  strategy runs the handler again, a change to an entity loaded before the claim is not saved, but its event is.
  `AddInboxServicesOnSharedContext` therefore throws `InvalidOperationException` before the claim when the strategy retries and
  the context tracks entities or holds events. `AddInboxServices()` does not check this.
  [Repository/EFCore/EFCoreInboxRepository.cs:refuseUsedContextWhenRetrying]
- A retrying strategy runs the handler again in the same scope, so no injected service may keep an entity of an earlier
  attempt: its change is lost and its event is sent. Nothing enforces this. Otherwise use the endpoint's retry or a redelivery.
  [Princz.Outbox.Test/TestCases/PublishingGuideSampleTests.cs:ARepositoryThatKeepsAnEntity_LosesItsChangeUnderTheStrategy_NotWithARedelivery]
- No service in a handler on a shared context may call `ChangeTracker.Clear()`: it drops the work of the others, and the marker
  still commits. Nothing enforces this.
  [Princz.Outbox.Test/TestCases/PublishingGuideSampleTests.cs:TheJobSampleInAHandlerOnTheSharedContext_DropsTheWorkOfTheHandler]
- A shared context must be registered as scoped. With a transient one the inbox and the handler get different objects.
  `AddInboxServicesOnSharedContext` throws when the inbox is resolved; `AddInboxServices()` does not check this.
  [EFCoreInboxServiceCollectionExtensions.cs:ReferenceEquals]
- Use `AddDbContextFactory` or `AddPooledDbContextFactory` for the generic form. `AddDbContextPool` alone supplies no
  factory. When pooling, set tenant and other application state on every lease and close connections the handler
  opened. EF does not reset those fields or interceptor state. [EFCoreInboxServiceCollectionExtensions.cs:AddPooledDbContextFactory]
- With either factory, write through the session's context. A MassTransit consumer behind `InboxFilter<T>` that saves
  on a separately injected context commits independently of the marker. Use `AddInboxServicesOnSharedContext` for that
  consumer. [EFCoreInboxServiceCollectionExtensions.cs:InboxFilter]
- The non-generic form resolves exactly the service type `OutboxDbContext`. For a context that is registered under its own
  type use one of the generic forms.
  [EFCoreInboxServiceCollectionExtensions.cs:GetRequiredService]
- The application registers the context or the context factory itself. If it is missing, resolving `IInboxRepository`
  throws. [EFCoreInboxServiceCollectionExtensions.cs:GetRequiredService]

## Side Effects
- A claim inserts a row into `outbox.inbox_messages` on the caller's transaction, and waits while another transaction
  holds the same key. The SQL is in the Npgsql project. [EFCoreInbox.cs:TryClaimAsync]
- With a lock-wait timeout, the claim can lower `lock_timeout` for the transaction, and restores it when the insert
  statement completes, for a duplicate as well. Expiry surfaces as `InboxClaimTimeoutException`.
  [Princz.Outbox.Persistence.Npgsql/Inbox/Repository/Npgsql/NpgsqlLockLimitedInsert.cs:RestoreSql]
- `ProcessInboxInTransactionAsync` runs the caller's handler inside the open transaction. [EFCoreInbox.cs:handler]
- `AddInboxServices` adds the scoped repository and a singleton marker, `InboxRepositoryRegistration`, to the service
  collection. [EFCoreInboxServiceCollectionExtensions.cs:InboxRepositoryRegistration]
- With the generic form, each scope that resolves the repository gets one context from the factory. Scope disposal
  disposes the context, returning a pooled instance for reuse. [EFCoreInboxServiceCollectionExtensions.cs:CreateDbContext]

## Verification
- Run:
  `dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release --filter "FullyQualifiedName~InboxCallerTransactionTests|FullyQualifiedName~InboxProcessingTests|FullyQualifiedName~InboxIdempotencyTests|FullyQualifiedName~PublishingGuideSampleTests"`
- Full suite: `dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release`
- Run both from the repository root. They need Docker (Testcontainers).
