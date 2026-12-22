# Outbox Message Ids

## Overview
This directory contains one public static class, `OutboxMessageIds`, in the namespace `Princz.Outbox`. It creates, reads
and checks the time-ordered ids of outbox events.

Both accepted kinds of id, a ULID and a UUIDv7, carry the Unix time in milliseconds in their first 48 bits. Ids
therefore sort by creation time, and new rows land at the end of the primary-key index. The outbox uses this embedded
time as the enqueue time of a message.

## Interface
- `New()` returns a new ULID as a `Guid` for the current time. [OutboxMessageIds.cs:New]
- `New(DateTimeOffset timestamp)` returns a ULID that carries the given time with millisecond precision, for seeding and
  tests. It does not check the time against the accepted range. [OutboxMessageIds.cs:New]
- `GetTimestamp(Guid id)` returns the embedded time as a `DateTimeOffset`. [OutboxMessageIds.cs:GetTimestamp]
- `GetUnixMilliseconds(Guid id)` returns the embedded time in milliseconds. [OutboxMessageIds.cs:GetUnixMilliseconds]
- `EnsureTimeOrdered(Guid id, DateTimeOffset now, TimeSpan maxClockSkew, TimeSpan? maxAge = null)` throws when the
  embedded time is outside the accepted range. [OutboxMessageIds.cs:EnsureTimeOrdered]
- `MinTimestamp` is 2020-01-01 UTC, the oldest id time that any writer accepts. [OutboxMessageIds.cs:MinTimestamp]

## Invariants
- `EnsureTimeOrdered` accepts times from the later of `MinTimestamp` and `now - maxAge` up to `now + maxClockSkew`, both
  ends included, and throws `ArgumentException` for any other time. [OutboxMessageIds.cs:EnsureTimeOrdered]
- Every writer applies this range check before it stores a message. Without `MaxIdAge`, a unit of work reuses the upper
  bound of its last clock reading, also after the clock steps back, and calls the method only for an id outside the
  known range. A storage implementation outside this repository must apply the check too.
  [OutboxMessageIds.cs:EnsureTimeOrdered] [Princz.Outbox/Utils/OutboxEventId.cs:upperMs]
- The check looks only at the time and not at the version bits. A random version 4 GUID fails with a probability above
  99 percent, but not always. [OutboxMessageIds.cs:EnsureTimeOrdered]
- Ids created in the same millisecond are not ordered among themselves. Order holds only across milliseconds.
  [OutboxMessageIds.cs:NonMonotonic]
- The SQL function `outbox.message_time(id)` must read the same time as `GetTimestamp`. Change the two together.
  [OutboxMessageIds.cs:message_time]
- `GetTimestamp` throws `ArgumentOutOfRangeException` when the bits encode a time after the year 9999.
  `GetUnixMilliseconds` never throws, so its caller must handle such a value.
  [OutboxMessageIds.cs:ArgumentOutOfRangeException]
- A very large `maxClockSkew` is saturated, so it widens the range instead of overflowing.
  [OutboxMessageIds.cs:upperTicks]
- The parameter name of the thrown `ArgumentException` is `message` and not `id`, because every public writer takes the
  event as its `message` argument and callers read that name. [OutboxMessageIds.cs:Throw]
- `GetUnixMilliseconds` does not clear its 16-byte stack buffer first. This is safe only because `TryWriteBytes` fills
  all 16 bytes before they are read. [OutboxMessageIds.cs:SkipLocalsInit]

## Side Effects
- `New()` reads the system clock and takes no `TimeProvider`. `EnsureTimeOrdered` reads no clock and uses the `now` that
  it is given. [OutboxMessageIds.cs:New]
- The id generation options, with a pseudo-random source, are one static instance for the whole process.
  [OutboxMessageIds.cs:Options]

## Verification
- Run: `dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release` from the repository root. The test project
  needs Docker, because it uses Testcontainers.
- Run:
  `dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release --filter "FullyQualifiedName~OutboxMessageIdsTests|FullyQualifiedName~OutboxMessageIdTimeTests"`
  from the repository root, for the tests that cover this directory.
