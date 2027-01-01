# Outbox Utilities

## Overview
This directory contains small helpers that the core project shares with the persistence and transport packages:

- `MessageTypeHelper` maps message type ids to .NET types. A row stores only the id, so producers, dispatchers and
  consumers must register the same pairs.
- `OutboxQueues` holds the names of the queues that a message may name. It is static, as the type ids are, because the same
  check serves every write path and the dispatcher.
- `OutboxEventId` reads and checks the id of an event at enqueue, and collects its traceparent and correlation id.
- `OutboxLogger` holds the log messages of the workers, the inbox, the cleanup and the PostgreSQL package.
- `IPooledResettable` is the contract of objects that a pool reuses, and `OutboxThrowHelper` throws an
  `AggregateException`.

Only `MessageTypeHelper` and `OutboxQueues` are public, and some of their members are internal. All other types are internal.

## Interface
- `MessageTypeHelper.Add(int id, Type type)` registers a pair. Registering the same pair again does nothing.
  [MessageTypeHelper.cs:Add]
- `MessageTypeHelper.GetIdFromType<T>()` and `GetIdFromType(Type type)` return the id of a type.
  [MessageTypeHelper.cs:GetIdFromType]
- `MessageTypeHelper.TryGetTypeFromId(int id, out Type? type)` returns false when this process has no type for the id.
  [MessageTypeHelper.cs:TryGetTypeFromId]
- `MessageTypeHelper.AllowNoSubscribers<T>()` and `AllowNoSubscribers(Type type)` let a RabbitMQ message of that type count
  as published when its exchange exists but no queue takes it. Without it such a message is `Failed` (W7).
  [MessageTypeHelper.cs:AllowNoSubscribers]
- Internal: `AllowsNoSubscribers(int typeId)` is read by the RabbitMQ and MassTransit publishers on every send and allocates
  nothing. `RefuseNoSubscribersToAQueue` throws when a RabbitMQ publisher would send such a type to a queue.
  `ForgetNoSubscribers` is for tests. [MessageTypeHelper.cs:AllowsNoSubscribers]
  [MessageTypeHelper.cs:RefuseNoSubscribersToAQueue]
- Internal: `MessageTypeHelper.EnsureExactType` checks that an event is passed as its runtime type. The writers call it
  before they store a message. [MessageTypeHelper.cs:EnsureExactType]
- `OutboxQueues.Add(params string[] queues)` allows names for the life of the process, or throws `ArgumentException` and adds none.
  [OutboxQueues.cs:Add]
- Internal: `OutboxQueues.EnsureAllowed` is the check of a publishing call. `TryGet` and `TryRead` find the one string of a name by
  the bytes of a row, without an allocation; they are false for a name that this process does not know.
  [OutboxQueues.cs:EnsureAllowed] [OutboxQueues.cs:TryGet] [OutboxQueues.cs:TryRead]
- Internal: `OutboxEventId.ForEnqueue` returns the id of an event after the checks for an empty id and for its time. One
  overload keeps an upper bound so that a unit of work does not read the clock for every event.
  [OutboxEventId.cs:ForEnqueue]
- Internal: `OutboxEventId.Of` returns the id after the check for an empty id only. [OutboxEventId.cs:Of]
- Internal: `OutboxEventId.CurrentTraceParent()` and `CorrelationOf(message, serializer, options)` return the other values that a
  writer stores with a row. Both can be null. The correlation id is the one of the options, else the message's
  `IOutboxCorrelated`, else MassTransit's rule for a serializer of `CreateMassTransit`. [OutboxEventId.cs:CurrentTraceParent]
  [OutboxEventId.cs:CorrelationOf]
- Internal: `OutboxEventId.MetadataOf(message, serializer, options)` returns the metadata text for an outside id, a queue, headers and what
  the message takes over from a consumed one; null without any. It refuses an empty id, any outside id for an
  `IOutboxEvent` and a queue that was not added. Every write path calls it. [OutboxEventId.cs:MetadataOf]
- Internal: `OutboxHeaders.Collect` checks the caller's headers and throws; `OutboxHeaders.Copy` filters those of a consumed message,
  never throws and counts what it drops. Together they may take 32 KiB. [OutboxHeaders.cs:Collect] [OutboxHeaders.cs:Copy]
  [OutboxHeaders.cs:MaxBytes]
- Internal: `IPooledResettable.TryReset()` readies a pooled object for its next user. [IPooledResettable.cs:TryReset]
- Internal: `OutboxLogger` has one source-generated method per log message and the scope `BeginMessageScope`.
  [OutboxLogger.cs:OutboxLogger]
- Internal: `OutboxThrowHelper.ThrowAggregate` is used by the two RabbitMQ publishers.
  [OutboxThrowHelper.cs:ThrowAggregate]

## Invariants
- One id means one type, and one type has one id. `Add` throws `InvalidOperationException` for a different pair, because
  a row stored as one type would be read back as another. [MessageTypeHelper.cs:Add]
- Register all types at startup on one thread. `Add` checks and then adds, which is not atomic. A registration cannot be
  removed. [MessageTypeHelper.cs:Add]
- No type is exempt from W7 unless its application calls `AllowNoSubscribers`; it cannot be undone outside tests. It
  covers only "the exchange exists and nothing is bound". [MessageTypeHelper.cs:AllowNoSubscribers]
- `GetIdFromType` throws `InvalidOperationException` for an unregistered type. The failure is not cached, so a later
  `Add` repairs it. [MessageTypeHelper.cs:ThrowNotRegistered]
- 0 is a valid type id. The cache marks a cached value with a separate bit, so do not use 0 as a sign for "not set".
  [MessageTypeHelper.cs:Packed]
- The declared type of an event must equal its runtime type exactly. A derived event passed as its base type throws
  `ArgumentException`. [MessageTypeHelper.cs:ThrowTypeMismatch]
- An event whose id is `Guid.Empty` throws `ArgumentException`, because every later message without an id would look
  like a duplicate of the first. [OutboxEventId.cs:Of]
- The `upperMs` variable of `ForEnqueue` starts at 0 and belongs to one unit of work. An id up to the bound skips the
  clock, so a clock that steps backwards during the unit still accepts ids up to the earlier bound. With a maximum age,
  every call reads the clock. [OutboxEventId.cs:upperMs]
- `CurrentTraceParent` returns a value only when the current `Activity` is recorded and uses the W3C format.
  [OutboxEventId.cs:Recorded]
- `CorrelationOf` must not box an event that is a value type. Its `AggressiveOptimization` attribute is there for that
  reason, so do not remove it. [OutboxEventId.cs:AggressiveOptimization]
- `TryReset` returns false when the object has grown too large to keep. The pool disposes an object that it drops, and
  the ones that it still holds when it is disposed itself. [IPooledResettable.cs:IPooledResettable]
- The compiler treats `ThrowAggregate` as a call that returns, so it does not help with definite assignment.
  [OutboxThrowHelper.cs:OutboxThrowHelper]

## Side Effects
- The type registry is static and mutable, and it is shared by every outbox in the process. So is the set of types with
  `AllowNoSubscribers`: a second RabbitMQ publisher that sends to a queue refuses to start while any type has it.
  [MessageTypeHelper.cs:_typeToIdCache] [MessageTypeHelper.cs:_noSubscribers]
- The log methods write to the logger that the caller passes. Two messages are at Critical level; both say that inserts
  into partitioned tables fail, or will fail, because partitions are missing.
  [OutboxLogger.cs:LogPartitionsNotMaintained] [OutboxLogger.cs:LogPartitionHeadroomCritical]
- One message is at Error level at startup: an outbox registration whose messages this host never dispatches.
  [OutboxLogger.cs:LogOutboxNotDispatched]

## Verification
- Run: `dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release` from the repository root. The test project
  needs Docker, because it uses Testcontainers.
- Run:
  `dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release --filter "FullyQualifiedName~MessageTypeHelperTests|FullyQualifiedName~OutboxEventIdTests"`
  from the repository root, for the tests that cover this directory.
