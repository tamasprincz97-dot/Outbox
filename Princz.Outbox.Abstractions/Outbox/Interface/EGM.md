# Outbox Event Contracts

## Overview
This directory defines what an application event must look like to go through the outbox. Every event implements
`IOutboxEvent` and carries one id that identifies it everywhere: as the outbox row id, the transport message id and the
inbox dedup key. `OutboxEvent` is a base record that creates this id, and `IOutboxCorrelated` adds an optional business
correlation id.

All three types are public and are in the namespace `Princz.Outbox`. The event types only carry the id. The units of
work check it in `AddOutboxMessage`. The EF Core SaveChanges interceptor rejects an empty id when the message is added,
and checks the time range at `SaveChanges`.

## Interface
- `IOutboxEvent` has one member, `Guid OutboxMessageId { get; }`. [IOutboxEvent.cs:OutboxMessageId]
- `OutboxEvent` is an abstract record that implements `IOutboxEvent`. Its `OutboxMessageId` is set to
  `OutboxMessageIds.New()` when the event is created, and an object initializer can replace it.
  [OutboxEvent.cs:OutboxMessageId]
- `IOutboxCorrelated` has one member, `Guid? CorrelationId { get; }`. It does not inherit `IOutboxEvent`; an event
  implements both. [IOutboxCorrelated.cs:CorrelationId]

## Invariants
- The id must be new for every event and time-ordered: a ULID from `OutboxMessageIds.New()` or a UUIDv7 from
  `Guid.CreateVersion7()`. Nothing here checks that it is unique. [IOutboxEvent.cs:OutboxMessageId]
- Every writer rejects, with an `ArgumentException`, an empty id and an id whose time is before 2020-01-01 or later than
  now plus `OutboxOptions.MaxIdClockSkew`. A random version 4 GUID normally fails this check. When
  `OutboxOptions.MaxIdAge` is set, ids older than that are rejected too. [IOutboxEvent.cs:ArgumentException]
  [Princz.Outbox/Utils/OutboxEventId.cs:ForEnqueue]
- The first 48 bits of the id are the enqueue time, and the outbox stores no other enqueue time. Ordering, the
  oldest-pending gauge and monitoring all read it. [IOutboxEvent.cs:OutboxMessageId]
- Business or deterministic dedup keys belong in the consumer's inbox key and not in `OutboxMessageId`.
  [IOutboxEvent.cs:OutboxMessageId]
- A copy of an `OutboxEvent` made with a `with` expression gets a new id, so that the inbox does not drop it as a
  duplicate of the original. The copy constructor enforces this. To keep the id, write
  `e with { OutboxMessageId = e.OutboxMessageId }`. [OutboxEvent.cs:original]
- The copy constructor must assign the id itself, because the copy constructor of a record runs no member initializers.
  [OutboxEvent.cs:original]
- An event that does not implement `IOutboxCorrelated` stores NULL in the column `correlation_id` and publishes no
  correlation id. [IOutboxCorrelated.cs:correlation_id]
- Use the stored traceparent for tracing. `CorrelationId` is for a business key that must survive trace sampling.
  [IOutboxCorrelated.cs:IOutboxCorrelated]

## Side Effects
- Creating an `OutboxEvent`, or copying one with a `with` expression, reads the current time and generates an id through
  `OutboxMessageIds.New()`. [OutboxEvent.cs:New]

## Verification
- Run: `dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release` from the repository root. The test project
  needs Docker, because it uses Testcontainers.
- Run:
  `dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release --filter "FullyQualifiedName~MessageIdentityTests|FullyQualifiedName~OutboxMessageIdTimeTests"`
  from the repository root, for the tests that cover this directory.
