# Outbox Batch Memory and Wire Text

## Overview
This directory contains storage helpers that do not depend on a database. They fall into three groups:

- `OutboxMessageBatch` owns the messages of one batch and keeps all their payloads in one pooled buffer, called the
  slab. `OutboxPayloadHold` counts who still reads that slab, so that a zero-copy transport can finish a send after the
  batch has ended.
- `OutboxErrorText` shortens and repairs the error text of a failed publish so that PostgreSQL can store it.
- `OutboxWireText` produces the type name, content type and content encoding that every transport puts on the wire, so
  that the transports agree.

`OutboxMessageBatch` and its `Enumerator` are public. All other types are internal and are used by the dispatcher, the
PostgreSQL store and the transport packages. The contracts behind the batch are in
[Princz.Outbox.Abstractions/Outbox/Storage](../../../Princz.Outbox.Abstractions/Outbox/Storage/EGM.md).

## Interface
- `OutboxMessageBatch.CopyFrom(ReadOnlySpan<OutboxStoredMessage> messages)` creates an owned copy, for stores that an
  application writes itself. The caller can reuse its memory afterwards. [OutboxMessageBatch.cs:CopyFrom]
- `OutboxMessageBatch` is an `IReadOnlyList<OutboxStoredMessage>`. Enumerating it through its own type allocates
  nothing. [OutboxMessageBatch.cs:Enumerator]
- `OutboxMessageBatch.Dispose()` gives the arrays back to the shared pool. [OutboxMessageBatch.cs:Dispose]
- The batch is the `IOutboxContentLease` of its messages, except with strict leases, where each batch gets a lease
  object of its own. `Retain()` keeps the slab valid after the batch ends. The batch implements it explicitly, so call
  it through `OutboxStoredMessage.ContentLease`. [OutboxMessageBatch.cs:Retain]
- Internal: `Lease`, `ReservePayload`, `ReserveAfter` and `Add` let the PostgreSQL store fill a reused batch while
  it reads rows. The metadata bytes of a row, when it has any, follow its traceparent in the slab.
  [OutboxMessageBatch.cs:ReservePayload]
- Internal: `IOutboxBatchIds.CopyIdsTo(Span<Guid> destination)` copies all ids in one call, for the dispatcher.
  [OutboxMessageBatch.cs:IOutboxBatchIds]
- Internal: `OutboxPayloadHold` is the reference count over a slab. [OutboxPayloadHold.cs:OutboxPayloadHold]
- Internal: `OutboxErrorText.Describe(Exception error)` returns the exception type and message, `Cap(string text)` cuts
  a transport's own text, and `ForStorage(string error)` makes a text safe to store. [OutboxErrorText.cs:Describe]
  [OutboxErrorText.cs:ForStorage]
- Internal: `OutboxWireText` returns the type name, content type and content encoding as strings or as UTF-8 bytes.
  [OutboxWireText.cs:OutboxWireText]

## Invariants
- Between the end of a batch and its next `Lease`, the indexer, `GetId`, `CopyIdsTo` and `Retain` throw
  `ObjectDisposedException`. Reuse makes the same object live again: stale references can read the next batch,
  and a late default `Retain` can hold the wrong slab. A store that reuses batches must expose a separate owner
  per batch, as `NpgsqlOutboxReadBatch` does, not the reusable object itself.
  [OutboxMessageBatch.cs:_released] [OutboxMessageBatch.cs:Lease]
  [Princz.Outbox.Persistence.Npgsql/Outbox/Storage/NpgsqlOutboxReadBatch.cs:NpgsqlOutboxReadBatch]
- When a batch ends while a hold is outstanding, the slab moves to the hold and the batch continues with a new one. The
  batch may reuse its slab only when nobody else holds it. [OutboxMessageBatch.cs:EndPayload]
  [OutboxPayloadHold.cs:IsIdle]
- The slab of an ended batch returns to the pool when the last hold is disposed. The hold stores the slab before the
  batch gives up its own share, so whoever reaches zero finds it. [OutboxPayloadHold.cs:EndWith]
- A default hold has no guard: dispose it exactly once. A second dispose can return memory to the pool that another send
  still reads. [OutboxPayloadHold.cs:Dispose]
- With strict leases, each hold releases at most once. A late `Retain` through the original message's `ContentLease`
  throws even when the object already serves a later batch. [OutboxMessageBatch.cs:StrictLease]
- The order in the strict lease must stay as it is. The end of a batch marks the lease before it reads the hold count,
  and `Retain` checks the mark again after it has taken the hold. [OutboxMessageBatch.cs:TryRetain]
- `Add` raises `Count` only after the payload is in the slab, so a failed read never exposes part of a message. Reserve
  and fill the memory before you call `Add`. [OutboxMessageBatch.cs:Add]
- Descriptors store offsets and not references, so they stay valid when the slab grows. The traceparent follows its
  payload directly. [OutboxMessageBatch.cs:Descriptor]
- A reused batch returns a slab above 1 MiB and a descriptor array above 1024 entries after each batch, so one large
  batch does not stay in memory. [OutboxMessageBatch.cs:RetainedPayloadBytes]
  [OutboxMessageBatch.cs:RetainedDescriptors]
- `Dispose` on a reusable instance releases its arrays only after its pool has reset it. While the batch is live it does
  nothing. [OutboxMessageBatch.cs:Dropped]
- Stored error text has at most 2048 characters, because every retry rewrites the row and a longer text would be moved
  to TOAST storage. The full exception goes only to the log. [OutboxErrorText.cs:MaxLength]
- Stored error text has no NUL character, which PostgreSQL rejects, and no unpaired surrogate, which Npgsql rejects. A
  rejected text would lose the failure outcome, and the message would never reach its retry limit.
  [OutboxErrorText.cs:ForStorage]
- `Describe` and `Cap` only cut the text and can split a surrogate pair. Only `ForStorage` makes it safe.
  [OutboxErrorText.cs:Cap]
- The content type of a message is the publisher's fixed value, then the name of the stored format, then the
  serializer's name for a custom format, then `application/octet-stream`. [OutboxWireText.cs:ContentType]
- Keep `ContentTypeUtf8` and `ContentEncodingUtf8` in sync with `OutboxContentTypes.ContentType` and
  `OutboxContentTypes.ContentEncoding`. A missing format falls back to a text lookup. A missing encoding returns
  null, so both Kafka publishers would send the encoded payload without its `content-encoding` header.
  [OutboxWireText.cs:ContentTypeUtf8] [OutboxWireText.cs:ContentEncodingUtf8]
- The byte arrays that `OutboxWireText` returns are shared. Never write to them. [OutboxWireText.cs:s_textBytes]

## Side Effects
- Payload slabs and descriptor arrays come from the shared `ArrayPool`. Slabs are returned without being cleared.
  [OutboxMessageBatch.cs:GrowSlab] [OutboxMessageBatch.cs:ReturnSlab]
- A slab that outlived its batch is returned on the thread that disposes the last hold. [OutboxPayloadHold.cs:Dispose]
- `OutboxWireText` keeps static caches with one entry per type id and per distinct text. They are never cleared.
  [OutboxWireText.cs:s_typeNames] [OutboxWireText.cs:s_typeNameBytes] [OutboxWireText.cs:s_textBytes]

## Verification
- Run: `dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release` from the repository root. The test project
  needs Docker, because it uses Testcontainers.
- Run:
  `dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release --filter "FullyQualifiedName~OutboxMessageBatchTests|FullyQualifiedName~OutboxErrorTextEquivalenceTests|FullyQualifiedName~OutboxWireTextTests"`
  from the repository root, for the tests that cover this directory.
