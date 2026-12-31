# Review brief: M1a, the groundwork of the messaging library (2026-12-31, after the first review)

For a reviewer who has not seen the work. Review the code, not this brief: where the two differ, the code is right and the
difference is a finding.

- **Repository and branch:** `tamasprincz97-dot/Outbox`, `claude/messaging-library-design-da89a4`
- **The fixes, which are the main subject:** commit `8ba6b6f6`. Read it with `git show 8ba6b6f6`.
- **The first version, for context:** commit `07cc6338`. All of M1a together, without the documents:
  `git diff 5ad6579a 8ba6b6f6 -- ':!docs'`.
- **Not part of the review:** whether the library is needed. The owner has decided that. Its goals are the convenience of
  MassTransit, the highest performance and the fewest allocations.

## What M1a is

A consumer handles a group of up to 16 deliveries. Its handlers do not write to the database themselves. They *record* SQL
statements and events. Then one round trip commits three things together, or none of them:

1. a dedup marker for each message (table `inbox_messages`);
2. the recorded statements, in order;
3. the recorded events, as one insert into the outbox.

M1a contains only the parts of this that belong in the present packages. The runtime that calls them (receiving, retries, acks) is
M1b and does not exist yet. **So `NpgsqlRecordedBatch`, `Named` and `CountRecordedGroup` have no caller except their tests.** That is
intended and not a finding.

Background: the [design](2026-12-30-messaging-library.md), sections 4 (what may be recorded), 5 (failures) and 7 (what M1b must respect).

## What the first review found, and what was done

| Finding | Result | Where |
|---|---|---|
| After a value that Npgsql cannot send, the next group could commit fewer markers than messages, or fail | Fixed. Npgsql keeps the measured size of a parameter it did not send, so every use measures the lists again. | `NpgsqlPreparation.MeasureListsAgain` |
| **The same fault in released code:** after a connection lost during a large send, the pooled insert of the writers and the pooled save of the dispatcher failed | Found while fixing the one above, reproduced, fixed | `NpgsqlArrayWriteBuffer.Renew`, `NpgsqlOutboxSaveCommand.Bind` |
| A command that waited out a group on another connection ran a prepared statement of the old one | Fixed. Every send drops the statement names of all its commands. | `NpgsqlRecordedBatch.ExecuteAsync` |
| After a local error, a timeout or a cancellation the connection and the commands failed for ever | Fixed. The recording is emptied and the server ends that one connection. | `NpgsqlRecordedBatch.RetireAsync` |
| `COMMIT` and similar statements, an error barrier or an open transaction could commit a part of the group | Fixed. A list of allowed first words, a refused barrier, and a batch that opens and closes its connection itself. | `Execute`, `OpenAsync` |
| One command object used for two messages, a message kept twice, an empty id | Refused with `ArgumentException` | `Execute`, `Keep` |
| Two types with one `[Message]` name, or `[Message]` together with another wire format | Refused at registration | `OutboxWireFormats.Named`, `OutboxWireRegistration.Merge` |
| Names with control characters, half a surrogate pair or the prefix `amq.` | Refused | `MessageAttribute` |
| `IsDatabaseAway` looked only at the first error of several hosts | Fixed. What it cannot tell apart is documented. | `NpgsqlOutage` |
| A metrics listener that throws reached the caller after the commit | Fixed | `InboxProcessor.CountRecordedGroup` |
| `OwnerOf` blames the wrong message when the commit itself fails | Not confirmed: it returns -1, and a test keeps it so | `CommitThatFails_WithoutEvents_BlamesNoMessage` |
| The row count overflows above `int.MaxValue` after the commit | Not changed: the next delivery finds the markers | |
| Processes that register other ids for one contract | A rule in the design, and a test in M1b | Section 7 of the design |

## What to read, in this order

1. `Princz.Outbox.Persistence.Npgsql/Inbox/NpgsqlRecordedBatch.cs`, the core. Spend most of the time here.
2. `Princz.Outbox.Persistence.Npgsql/Utils/NpgsqlPreparation.cs`, `…/Pooling/NpgsqlArrayWriteBuffer.cs`,
   `…/Outbox/Storage/NpgsqlOutboxCommands.cs`. **The present writers and the dispatcher use these**, so a mistake here reaches
   applications that never touch the messaging library.
3. `Princz.Outbox/Interop/OutboxWireFormats.cs`, `Princz.Outbox.Abstractions/Outbox/Interface/MessageAttribute.cs`
4. `Princz.Outbox.Persistence.Npgsql/NpgsqlOutage.cs`, which is **public**, and `Princz.Outbox/Inbox/InboxProcessor.cs`
5. The tests: `NpgsqlRecordedBatchTests`, `NpgsqlPooledListParameterTests`, `InboxMetricsTests`, `RabbitMqWireFormatTests`

## What must hold

Try to break each of these. A counterexample (input, order of events, wrong result) is worth more than an opinion.

1. **All or nothing.** After `SendAsync` returns, markers, statements and events are all committed. After it throws, none is, except
   when the connection was lost and the outcome is unknown.
2. **No lost message.** `SendAsync` never returns normally when a statement or the commit failed.
3. **No doubled effect.** A message with a committed marker for the same consumer never commits its statements again, also with
   several hosts at once.
4. **The right message leaves.** `OwnerOf` names the message whose statement failed, and `RemoveAt` takes out exactly its statements
   and events. Every other message keeps its own type, format and content.
5. **A handler's own unique violation is never taken for a marker conflict.**
6. **No deadlock on markers** between two groups that hold the same messages in another order.
7. **No failure harms the next group:** not on the same connection, not on another one, with and without `Max Auto Prepare`.
8. **After a `PostgresException` the recording is complete and can be sent again. After any other error of the batch it is empty.** A
   connection that cannot be opened leaves it complete.
9. **The dispatcher wakes only after a commit with events.**
10. **The present writers and the dispatcher do what they did before,** except for the fixed fault: same SQL, same checks, same
    allocations.

## Questions where a second opinion helps most

1. **Which errors empty the recording.** The line is `PostgresException` or not. Is there a `PostgresException` after which Npgsql 10.0.3
   leaves a command or a statement half prepared, or another error where it was not necessary to run the handlers again?
2. **Ending the connection.** `RetireAsync` sends `SELECT pg_terminate_backend(pg_backend_pid())`, waits at most 5 s and ignores the result.
   `UnprepareAll` was rejected, because other pooled commands would keep names that no longer exist; `ClearPool` closes all
   connections. Can the connection still go back to the pool? What happens behind PgBouncer, or when the cancellation of the first
   command is still under way?
3. **The allowed first words.** Can a statement that begins with one of the six still end the implicit transaction? Is a useful one
   refused that M1b will need?
4. **`MeasureListsAgain`** relies on the setter of `NpgsqlParameter.Value`. It skips `int`, `short` and `Guid`, which are assigned for every
   use. Is there a pooled command with a list or a text that neither path renews?
5. **The dispatcher's save** measures again only when the connection object changed. Can one object serve a second physical connection
   with sizes that are out of date?
6. **`IsDatabaseAway`** answers yes when one of several hosts is away. Is that right for a consumer that then waits and does not count
   the attempt?
7. **Less code.** What can be deleted without weakening the ten points above?

## Known, and left on purpose

| Subject | Where it is handled |
|---|---|
| Nothing limits how long a batch waits for a marker in another open transaction | M1b: group timeout |
| Errors that name no recorded statement (`OwnerOf` returns -1) | M1b: send the messages one by one |
| Too many connections (53300), PgBouncer's 08P01 and timeouts are not "away" | M1b decides; section 5 of the design |
| No check that the connection string has `Include Failed Batched Command=true` | M1b, at the start |
| A function with effects outside a transaction (`set_config`, sequences, `dblink`) | Documented as outside the promise |
| A test for `MeasureListsAgain` on the marker list | None. Taking the line out fails no test, because after a local error the marker command is replaced anyway. It covers a server error that arrives while a long list is still being sent. |
| A caller's own command that fails locally in the writers' `ExecuteAndInsert…` calls can leave its connection half prepared | Older than M1a and not examined further |
| `ArmHost.IsDatabaseOutage` in `benchmarks/Outbox.FrameworkComparison` is still a copy | Part of measured comparison code |
| The guide's clean stop loses a delivery attempt | M0, which the owner moved after M1 |
| No measurement of the recorded batch itself | M1b gates. The numbers in the design come from the [prototype](../../benchmarks/Experiments/e27-messaging-prototype/README.md), not from this code. |

## How to check it

Needs the .NET 10 SDK and Docker. The tests start their own PostgreSQL and RabbitMQ containers.

```bash
dotnet build Princz.Outbox.sln -c Release
```

The tests of M1a, less than a minute after the build:

```bash
dotnet test Princz.Outbox.Test -c Release --no-build --filter "FullyQualifiedName~NpgsqlRecordedBatchTests|FullyQualifiedName~NpgsqlPooledListParameterTests|FullyQualifiedName~InboxMetricsTests|FullyQualifiedName~RabbitMqWireFormatTests"
```

The database part on the other table layout and in another schema:

```bash
OUTBOX_TEST_LAYOUT=Split OUTBOX_TEST_SCHEMA=orders dotnet test Princz.Outbox.Test -c Release --no-build --filter "FullyQualifiedName~NpgsqlRecordedBatchTests|FullyQualifiedName~NpgsqlPooledListParameterTests"
```

The present writers and the allocations, for point 10:

```bash
dotnet test Princz.Outbox.Test -c Release --no-build --filter "FullyQualifiedName~OutboxWriter|FullyQualifiedName~StandaloneOutbox|FullyQualifiedName~WriteBuffer|FullyQualifiedName~AllocationTests"
```

Never point a test or a benchmark at a database whose data matters: they create, truncate and drop.

**Checked by the author:**

- The whole test project on each of the two table layouts: 4,182 passed on each, none failed or skipped. One comment was wrapped after
  that run; the solution was then built again and the first and the third test command above passed (92 and 502 tests).
- The second test command, split layout in the schema `orders`: 47 passed.
- The solution, the samples and the benchmark projects build.
- The tests for the reuse of commands and for the statements that end a transaction failed on the first version.
- Twelve deliberate faults, each taking one fix out again. Ten were caught at once. One was caught after its test had been made
  stricter (`[Message]` before another wire format). One is not caught: the marker list in the table above.

## How to report

One entry for each finding, the most severe first:

- **Severity:** *Blocker* (a message can be lost or doubled, data can be wrong, or the present writers or the dispatcher changed), *Major*
  (wrong in a case that can happen, or a public name that will hurt later), *Minor* (clarity, less code).
- **Place:** file and line.
- **Problem and scenario:** the steps or input, what happens and what should happen.
- **Evidence:** a failing test, a source in PostgreSQL or Npgsql, or a reasoned order of events. Say which of these it is, and mark a
  guess as a guess.
- **Smallest fix.**

End with one verdict: *ready for M1b*, *ready after the listed fixes*, or *not ready*. Also list which of the ten points you checked and
how, and what you did not check. Do not change the code; the review is the result.
