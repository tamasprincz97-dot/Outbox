# Review brief: M1a, the groundwork of the messaging library (2026-12-31)

For a reviewer who has not seen the work. Review the code, not this brief: where the two differ, the code is right and the
difference is a finding.

- **Repository and branch:** `tamasprincz97-dot/Outbox`, `claude/messaging-library-design-da89a4`
- **Commit:** `07cc6338`. Read it with `git show 07cc6338`.
- **Not part of the review:** the design commit before it (`5ad6579a`), and whether the library is needed. The owner has decided
  that. Its goals are the convenience of MassTransit, the highest performance and the fewest allocations.

## What M1a is

A consumer handles a group of up to 16 deliveries. Its handlers do not write to the database themselves. They *record* SQL
statements and events. Then one round trip commits three things together, or none of them:

1. a dedup marker for each message (table `inbox_messages`);
2. the recorded statements, in order;
3. the recorded events, as one insert into the outbox.

M1a contains only the parts of this that belong in the present packages. The runtime that calls them (receiving, retries, acks) is
M1b and does not exist yet. **So `NpgsqlRecordedBatch`, `Named` and `CountRecordedGroup` have no caller except their tests.** That is
intended and not a finding.

Background: the [design](2026-12-30-messaging-library.md), sections 5 (failures), 7 (steps) and 8 (tests and gates).

## What to read, in this order

| File | What changed |
|---|---|
| `Princz.Outbox.Persistence.Npgsql/Inbox/NpgsqlRecordedBatch.cs` | New, internal. The core of M1a; spend most of the time here. |
| `Princz.Outbox.Persistence.Npgsql/Outbox/UnitOfWork/Npgsql/Pooling/NpgsqlArrayWriteBuffer.cs` | `BindRecorded` (a command that is kept and bound again), `RemoveRange`. `CreateBatchCommand` was taken out of `BindBatchCommand`, which the **present writer uses**. |
| `Princz.Outbox.Persistence.Npgsql/Outbox/UnitOfWork/Npgsql/NpgsqlOutboxWriter.cs` | `Append` was taken out of `SerializeOne`, which the **present writer uses**. The behaviour should be the same as before. |
| `Princz.Outbox.Persistence.Npgsql/NpgsqlOutage.cs` | New and **public**: `IsDatabaseAway`. It replaces the copies in the README, the guide and the samples. |
| `Princz.Outbox.Abstractions/Outbox/Interface/MessageAttribute.cs`, `Princz.Outbox/Interop/OutboxWireFormats.cs` (`Named`) | A message name gives the exchange, the AMQP type and, without a registered id, the type id. Internal until M1b. |
| `Princz.Outbox/Inbox/InboxProcessor.cs` (`CountRecordedGroup`) | The inbox metrics for a group that learns its duplicates only at the end. |
| `Princz.Outbox.Test/TestCases/NpgsqlRecordedBatchTests.cs`, `InboxMetricsTests.cs`, `RabbitMqWireFormatTests.cs` | The tests. |
| `README.md`, `docs/guide.md`, `samples/` | The copies of the outage check are gone. |

## What must hold

Try to break each of these. A counterexample (input, order of events, wrong result) is worth more than an opinion.

1. **All or nothing.** After `SendAsync` returns, markers, statements and events are all committed. After it throws, none is, except
   when the connection was lost and the outcome is unknown.
2. **No lost message.** `SendAsync` never returns normally when a statement or the commit failed. It uses `ExecuteNonQueryAsync` for
   that reason: disposing a reader swallowed a timeout, and a test covers it.
3. **No doubled effect.** A message with a committed marker for the same consumer never commits its statements again, also with
   several hosts at once.
4. **The right message leaves.** `OwnerOf` names the message whose statement failed, and `RemoveAt` takes out exactly its statements
   and events. Every other message keeps its own.
5. **A handler's own unique violation is never taken for a marker conflict.**
6. **No deadlock on markers** between two groups that hold the same messages in another order.
7. **Nothing leaks from one group to the next**, or from a handler that threw to the next message.
8. **The dispatcher wakes only after a commit with events.**
9. **The present writer does what it did before:** same SQL, same checks, same allocations.

## Questions where a second opinion helps most

1. **Reuse of commands.** One `NpgsqlBatch`, the marker command and up to two insert commands are kept for the life of a worker and move
   between connections. Is that safe in Npgsql 10 with `Max Auto Prepare`, after a failed statement, a cancellation, a timeout and a
   lost connection? The class asks its caller to dispose it after a lost connection. Is that enough, and is a timeout or a
   cancellation the same case?
2. **The implicit transaction.** What can a recorded statement do to it: `COMMIT`, `BEGIN`, `SET`, `CREATE INDEX CONCURRENTLY`,
   a procedure that commits? Should the batch refuse some of them, or is a sentence in the documentation enough?
3. **Payload memory.** `RemoveRange` leaves the payload bytes of removed events in the buffer until `Clear`. `BindRecorded` slices
   `WrittenMemory` again at every send. Can a slice point into an array that was returned or replaced?
4. **Type id from a name.** `Named` uses a 32-bit hash of the name as type id, unless the type has an id already. The id is stored in
   every outbox row. What happens when two processes register in a different order, when an application later adds a number of its
   own for the same type, or when the hash meets a hand-picked id?
5. **`IsDatabaseAway` is public**, so its name, place and meaning are hard to change later. Is anything missing that ends when the
   server is back, or included that does not?
6. **Metrics.** `CountRecordedGroup` takes the age of a message at the start of the handlers. Do its numbers mean the same as those of
   the present groups in `InboxProcessor`?
7. **Less code.** What can be deleted without weakening the nine points above?

## Known, and left on purpose

| Subject | Where it is handled |
|---|---|
| Nothing limits how long a batch waits for a marker in another open transaction | M1b: group timeout |
| Errors that name no recorded statement (`OwnerOf` returns -1) | M1b: send the messages one by one |
| Too many connections (53300) when a connection is opened must not charge each message | M1b; not in the design yet |
| No check that the connection string has `Include Failed Batched Command=true` | M1b, at the start; the design names the setting, not the check |
| `ArmHost.IsDatabaseOutage` in `benchmarks/Outbox.FrameworkComparison` is still a copy | Left alone, because it is part of measured comparison code |
| The guide's clean stop loses a delivery attempt | M0, which the owner moved after M1 |
| No measurement of the recorded batch itself | M1b gates. The numbers in the design come from the prototype, not from this code. |

## How to check it

Needs the .NET 10 SDK and Docker. The tests start their own PostgreSQL and RabbitMQ containers.

```bash
dotnet build Princz.Outbox.sln -c Release
```

The tests of M1a, less than a minute after the build:

```bash
dotnet test Princz.Outbox.Test -c Release --no-build --filter "FullyQualifiedName~NpgsqlRecordedBatchTests|FullyQualifiedName~InboxMetricsTests|FullyQualifiedName~RabbitMqWireFormatTests"
```

The same recorded batch on the other table layout and in another schema:

```bash
OUTBOX_TEST_LAYOUT=Split OUTBOX_TEST_SCHEMA=orders dotnet test Princz.Outbox.Test -c Release --no-build --filter "FullyQualifiedName~NpgsqlRecordedBatchTests"
```

The present writer and the allocations, for point 9:

```bash
dotnet test Princz.Outbox.Test -c Release --no-build --filter "FullyQualifiedName~OutboxWriter|FullyQualifiedName~StandaloneOutbox|FullyQualifiedName~WriteBuffer|FullyQualifiedName~OutboxDispatcherAllocationTests"
```

Never point a test or a benchmark at a database whose data matters: they create, truncate and drop.

**Checked by the author:**

- The whole test project on the default layout: 4,156 passed, none failed or skipped.
- The recorded batch tests on the split layout in the schema `orders`: 23 passed.
- The whole test project on the split layout: the first 1,946 tests passed and none failed; the rest had not finished when this
  brief was written.
- The solution, the samples and the benchmark projects build.
- Seven deliberate faults, each in a copy of the code, and each made at least one test fail: markers without an order, no `Forget`
  before sending, no index shift in `RemoveAt`, a wake-up without events, stale payload slices, every unique violation taken as a
  marker conflict, and a disposed reader in place of `ExecuteNonQueryAsync`. The last one passed at first; the timeout test was
  written because of it.

## How to report

One entry for each finding, the most severe first:

- **Severity:** *Blocker* (a message can be lost or doubled, data can be wrong, or the present writer changed), *Major* (wrong in a case
  that can happen, or a public name that will hurt later), *Minor* (clarity, less code).
- **Place:** file and line.
- **Problem and scenario:** the steps or input, what happens and what should happen.
- **Evidence:** a failing test, a source in PostgreSQL or Npgsql, or a reasoned order of events. Say which of these it is, and mark a
  guess as a guess.
- **Smallest fix.**

End with one verdict: *ready for M1b*, *ready after the listed fixes*, or *not ready*. Also list which of the nine points you checked and
how, and what you did not check. Do not change the code; the review is the result.
