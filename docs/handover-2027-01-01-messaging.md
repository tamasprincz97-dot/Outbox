# Handover of the messaging library, 2027-01-01

For the next engineer on `Princz.Messaging`. It says what is finished, what is half done, what to do next and how to prove it. Section 2 is
the work that waits. Read it together with:

- [the design](design/2026-12-30-messaging-library.md), sections 4, 5 and 7
- [the performance guide](performance/messaging-performance-guide-2026-12-31.md), sections 2, 4, 6, 9 and 10
- [the design of `Faulted<T>`](design/2027-01-01-faulted-messages.md); its section 7 has the owner's two decisions
- `EGM.md` at the root, and the one in each folder that you change

The implementation plan v2 and its backlog are not in the repository. Ask the owner for them; the names below do not depend on them.

**Goals, in this order:** no lost message, each effect once, a clean stop, documented contracts. Then the convenience of MassTransit, speed and
few allocations.

## 1. Where everything is

| Branch | Head | State |
|---|---|---|
| `main` | `0d754986` | Everything up to [PR 125](https://github.com/tamasprincz97-dot/Outbox/pull/125): handlers, receiver, transactions, EF Core, `HandlerTest`, traces, compression, scheduled messages |
| `feat/messaging-send-and-faulted` | `583bd7d` | **[PR 126](https://github.com/tamasprincz97-dot/Outbox/pull/126) open.** Combined branch on `0d754986` (`Send` + `Faulted<T>` + review fixes + combined/missing tests + `RecoveryHost.RunAsync` stdout race fix). Release build 0 warnings / 0 errors; 390/390 SingleTable (PG 17.11, RMQ 4.4), 117/117 RabbitMQ 4.3, 336/336 Split chunk A, and 2/2 Split `ProcessKilledInAHandler_AnotherHostFinishes` passed. See [reviewer guide](review-guide-2027-01-01-send-and-faulted.md) |
| `wip/messaging-send` | `34b9c2ce` | Cherry-picked into `feat/messaging-send-and-faulted`. Delete once the combined PR merges |
| `wip/messaging-faulted` | `80acb606` | Cherry-picked into `feat/messaging-send-and-faulted`. Delete once the combined PR merges |
| `wip/messaging-handover` | this page | Documents only (includes [reviewer guide](review-guide-2027-01-01-send-and-faulted.md)). Delete once the combined PR merges |

`feat/messaging-send-and-faulted` was created from `origin/main` (`0d754986`) by cherry-picking the three commits of `wip/messaging-send` and the three commits of `wip/messaging-faulted` (skipping the pre-squash PR 125 commits). Conflicts in `OutboxEventId.cs`, `NpgsqlOutboxWriter.Schedule.cs`, `MessagingHostTests.cs`, `Npgsql/EGM.md`, and `docs/design/2026-12-30-messaging-library.md` are resolved; no `WithMessageId` remains.

Nothing of the messaging library is published (`IsPackable=false`). Names, queue arguments and public types can still change for free. After
the first package they cannot.

## 2. What to do next, in this order

### 2.1 PR 125 (merged)

It is in `main` as `0d754986`, with all seven jobs green. Two tests were seen to fail without a fault in the product:

| Test | What is known |
|---|---|
| `ArrayWriter_CommitOnAnotherConnection_AllocatesNoMoreThanOnTheSame` | Also unstable on `main`. Correct how it measures; do not raise the limit |
| `MessagingRecoveryTests.EachMessageTwice_OnTwoHosts_HasItsEffectsOnce` | **Fixed in PR 125**: the first host emptied the queues before the second one was up. Both `wip` feature branches still have the old test |

What the review corrected, so that it is not taken back by accident: the service asks for the next due time after a move that ended at its limit; its pause
doubles from 20 to 320 ms while the outbox is full; the count before a move starts at the bound of the claims; a handler that catches an error of
`ScheduleAsync` from a missing table or right gets its message back uncounted. Left out on purpose: a poll setting of its own, a wake-up after
`ScheduleAsync`, a metric for a schedule service that keeps failing (today only the log shows it).

### 2.2 Review `wip/messaging-send` and join it

**What it adds**

```csharp
services.AddMessaging(m => m.SendsTo("billing.charge-card"));   // or OutboxQueues.Add(...) without AddMessaging
context.Send(new ChargeCard(order), "billing.charge-card");      // MessageContext and TransactionContext
new OutboxPublishOptions { Queue = "billing.charge-card" }       // every other publishing path, also ScheduleAsync
```

| Decision | Reason |
|---|---|
| The queue is the property `queue` of the metadata, version 3, and only for such rows | A dispatcher that knows version 2 leaves the row waiting. Other rows keep their bytes |
| Only names given at the start | A wrong name would leave a message without a receiver |
| The list is static for the process, as the type ids are | One check for all write paths and the dispatcher. Two hosts in one process share it |
| Default exchange, always mandatory | A missing queue is an existing case, the missing destination |
| `IOutboxPublisher.SendsToQueues` is false by default | Kafka, NATS and the others would send to the subscribers. The row waits without a retry and counts in `outbox.unknown_type` |
| `IOutboxIsolatingPublisher.GetDestination(string)` (OUT-2) | One hanging queue no longer pauses all queues of its type |

**Join it.** Only two files conflict, both about the metadata of a scheduled message. `OutboxMetadata.WithMessageId` is gone; use `ownId` instead.

- `Princz.Outbox/Utils/OutboxEventId.cs`: keep both parameters, and both changes of the body:

```csharp
internal static string? MetadataOf<T>(T message, IOutboxSerializer serializer, OutboxPublishOptions? options = null,
    bool unlistedQueues = false, Guid? ownId = null) where T : notnull
{
    if (options?.Queue is { } queue) OutboxQueues.EnsureAllowed(queue, unlistedQueues);
    if (options?.MessageId is { } id) EnsureOutsideId(message, id);
    var messageId = options?.MessageId ?? ownId;
    var consumed = OutboxConsumedMessage.For(serializer);
    return consumed is null && options?.Headers is null && options?.Queue is null
        ? messageId is { } only ? OutboxMetadata.Format(only) : null
        : OutboxMetadata.Format(messageId, consumed?.ConversationId, consumed?.InitiatorId,
            OutboxHeaders.Collect(options?.Headers, consumed?.Headers), options?.Queue);
}
```

- `NpgsqlOutboxWriter.Schedule.cs`: `OutboxEventId.MetadataOf(message, typeSerializer, options, RegistersNamedMessages, id)`.
- Then search for `WithMessageId`. Nothing may be left of it.

This text was worked out from the two versions and has not been compiled.

**What to look at in the review**

- Every write path passes the option on: the one-line call, the batch, the EF Core interceptor, the unit of work, the recorded batch, the schedule.
- A repeated call with another queue is another message (`OutboxMetadata.Difference`).
- The public names. `OutboxQueues` and `SendsToQueues` cannot be renamed after a release.
- The upgrade note: version 0.2.0 does not read metadata and would send such a row to the **subscribers**. Dispatchers go first, with the names.

**Reported by its author as not checked:** the complete Split run after the last correction; two queues of which one hangs, with a real broker (only an
imitated and a scripted one); Kafka, NATS, AMQP 1.0, MassTransit and Wolverine one by one. Passed: 528 broker and wire tests in each layout, and the
rest of the suite in the default layout.

### 2.3 Finish `wip/messaging-faulted` and join it

**State:** finished by its author, **not reviewed**. Head `80acb606`: `98def4d6` (code and tests), `4dea62d2` (documents), `80acb606`
(keeps `System.TimeoutException` as the `error.type` of the span).

**Reported runs** (RabbitMQ 4.4, PostgreSQL 17.11): default 563 of 564, Split 378 of 379. The one failure was the same tracing test, which `80acb606`
fixes; after it only the tracing and fault-reason tests ran again, 36 of 36 in each layout. The large runs were not repeated, and the full suite, RabbitMQ 4.3,
PostgreSQL 18 and Npgsql 11 were not run.

**What it does.** The specification is [the design](design/2027-01-01-faulted-messages.md), sections 2 (A+), 3, 4 and 7:

- The queue gets `x-delivery-limit = DeliveryLimit + 1`. Six attempts stay. At count = `DeliveryLimit` the library ends the message itself: it stores
  the fault through the outbox, then rejects without requeue. This limit applies with and without `PublishFaults()`.
- The extra delivery exists only after a crash at the last attempt. It runs no handler. With a marker it acknowledges; otherwise it stores a fault
  with the reason `ConnectionLost` and rejects.
- `messaging.PublishFaults()` turns the events on, for each service. There is no fault of a fault. `Faulted<T>` needs `AllowNoSubscribers`.
- New row id; the derived id goes out as the message id. The hash uses the queue name, not the consumer number.

**Files:** `Princz.Messaging/Faulted.cs`, `GroupProcessor.Faults.cs`, `GroupProcessor.cs`, `Delivery.cs`, `HandlerEndpoints.cs`, `HandlerRoute.cs`,
`MessagingBuilder.cs`, `MessagingNames.cs`; `RabbitMqReceiver`, `RabbitMqSession`, `RabbitMqQueue` and the options; `OutboxWireFormats.cs`; tests in
`GroupProcessorTests.Faults.cs`, `RabbitMqReceiverTests.Faults.cs` and `MessagingHostTests.Faults.cs`.

**Departures from the design. Review these first**

1. No extra delivery once `x-death` exists: a `local` shovel carries the count along, so a replayed message would never reach its handler. The cost:
   a process that dies at the last attempt of a replay can leave a dead letter without a new fault.
2. The round in the id is the sum of the counts plus the latest time in `x-death`. Times are whole seconds, so two rounds in one second can share an id.
3. A handler that ended its transaction, and whose fault cannot be stored, becomes a dead letter without a fault, logged and counted in
   `inbox.faults_not_stored`. A requeue would acknowledge it through its marker and hide the loss.
4. An unreadable message whose fault cannot be stored now goes back uncounted.

**To do**

1. Write the missing tests (row numbers of section 5 of the design): a killed process (2), connection lost at the last and at the extra delivery (5), repeated stops
   at the last attempt and an outage of 60 s (6), a partitioned outbox (12), one message with faults in two queues (13), an old and a new dispatcher (15).
   Only partly covered: one effect at the subscriber for two copies (3), a fault that fails while it is built (7), a handler left behind after its
   time with faults on (8). Also untested: compressed bodies in a fault, and source-generated JSON.
2. Repeat the large runs, also with RabbitMQ 4.3.
3. Allocations with faults on were measured once by hand: 1,874-1,909 B alone, 787-819 B in groups of 16. The committed gate runs with faults off.
4. Decide before the release: a `FaultReason` added later cannot be read by older subscribers.
5. `HandlerTestResult.Name` is null for a `Faulted<T>`. It was left because `wip/messaging-send` edits that file; fix it after the join.
6. Each fault is its own commit. The comment in `GroupProcessor.Faults.cs` that says so should start with `shortcut:`.
7. RabbitMQ 4.4.2 keeps a foreign `x-delivery-count` until something counts. Such a message that first goes back uncounted `DeliveryLimit` or more times
   ends after one failure, and `Attempts` can be too high.
8. Known: a connection lost at the last **and** at the extra delivery loses the fault. Queues from an earlier build must be deleted, or the host does not start.

### 2.4 One pull request for both

After PR 125 is merged, take a new branch from `main` and cherry-pick the commits of both branches; the commits of PR 125 inside them are then in `main`
already. Then: Release build of the solution, [the regression script](handover-2027-01-01-messaging-tests.sh), Npgsql 11, allocation gates, pull request.
Both features change `MessagingBuilder`, the host tests and the documents, so expect small conflicts there.

Test the two together, which nobody has done: a fault of a message that came by `Send`, and a handler of `Faulted<T>` that calls `Send`.

## 3. After that

| Step | What | Where it is described | What goes wrong easily |
|---|---|---|---|
| M2, filters | `m.Use(...)`, composed once at the start | Guide MSG-10 | A handler without a filter must cost nothing: compare the allocation gate before and after |
| M2, order by key | Messages with one key run one after another | Guide MSG-3 | The recorded batch is one transaction: a group may hold a key only once. Order after a failure and over instances is open (RMQ-9) |
| M2, group handlers | One handler call for many messages | Guide MSG-10 | One bad message must not count for its neighbours |
| M2, harness in memory | A second transport for tests | Design, section 7 | It must keep the settlement rules, or tests pass and the broker fails |
| M2, guide from MassTransit | Both directions, under load | Design, "Moving a service" | Tell readers to call `PublishFaults()` |
| M3, recurring messages | The last open part of M3 | Design, section 6, "Schedule", and "Open points" | The id of one occurrence must be the same on two hosts |
| M4, sagas | One table for each saga type | Guide PG-5 | Lock order with the markers |
| M5, request and reply | | Design, section 6 | Late and doubled replies |
| Packages and preview | `IsPackable`, `Directory.Build.targets`, `ci/pack-release.sh` | Design, section 7 | RMQ-3 and RMQ-9 first: queue arguments are final |

Filters, the harness in memory and recurring messages do not depend on each other, so they can run side by side. Order by key and group
handlers both change `GroupProcessor`: one person for both.

Another engineer already has GC-2, MEA-1, MEA-9, the separator tests (B3) and the first test of GC-3. MEA-3 needs two hosts. The time figures
(C1 to C6) need a quiet Linux host.

## 4. Questions for the owner

1. May the library raise `Maximum Pool Size` when the connection string names none? Today it only warns.
2. Prepared statements are on by default for a connection string. Is that accepted before the gain in time is measured on a quiet host?
3. Should a service without a trace listener pass the trace on? It costs about 136 B for each event (calculated). Today it does not.
4. Recurring messages: cron texts, with a new dependency (Cronos), or only intervals?
5. Before the first package: the leaders of the queues (RMQ-3), order over several instances (RMQ-9), one hanging queue (OUT-3).
6. The gate for `IHandleInTransaction<T>` says "3 round trips and those of the handler". Measured are 3 with the one statement of the handler in them. Tighten it?

## 5. Rules

1. The failing test first, seen to fail for the intended reason. One commit for each item.
2. **Commit messages, pull requests and documents name no tool, no assistant and no co-author, and have no "generated with" line.** They say what changed, why,
   and which checks really ran.
3. The smallest complete change: first ask whether it is needed, then what the code base, the standard library or a present dependency already has.
4. A rule for a decision is written before the run and applied word for word. A missed part means "not adopted".
5. Bytes, pages, round trips and counts are results on any host. Times and rates from a cloud machine or CI are only leads.
6. Questions to the owner: the operation, the assumptions, every option with its costs and numbers, the recommendation last.
7. Tests create, truncate and drop. Use only databases and brokers that the tests start.
8. The repository is public: no personal data, no secrets.

## 6. Build and test

```bash
docker-up
```

```bash
dotnet build Princz.Outbox.sln -c Release -nodeReuse:false
```

```bash
dotnet test Princz.Outbox.Test -c Release --no-build --blame-hang-timeout 3m --blame-hang-dump-type none --filter "FullyQualifiedName~ScheduledMessages"
```

```bash
bash docs/handover-2027-01-01-messaging-tests.sh
```

- `docker-up` exists only on the prepared cloud machine. Elsewhere start Docker in the usual way.
- Filter with `FullyQualifiedName~`. `Name~` matches nothing in this project, and the run still looks fine.
- Second layout: `OUTBOX_TEST_LAYOUT=Split OUTBOX_TEST_SCHEMA=orders`. PostgreSQL 18: `OUTBOX_TEST_POSTGRES_IMAGE=postgres:18-alpine`. The oldest
  broker: `OUTBOX_TEST_RABBITMQ_IMAGE=rabbitmq:4.3-alpine`.
- Npgsql 11: `bash ci/test-npgsql-11.sh "<filter>"`. It rebuilds the output folder, so run nothing beside it.
- Never build while tests run from the same output. Use a second worktree, outside the repository folder.
- Look for `" error "` in the output of a build. Hundreds of warnings can hide the one line that counts.
- Many source files have CRLF and a BOM. Keep both.

Gates that must stay: 2,400 B for a message alone and 1,300 B in groups of 16 (`WarmReceiver_StaysInsideItsAllocationGate`), and the counted round
trips (`WarmGroup_…`): 1 for a new group, 2 when all was done before, 3 when a part was or a statement fails.

## 7. Facts that cost time to find

**RabbitMQ**

- From 4.3 `basic.reject` with requeue counts an attempt and `basic.nack` does not. A lost connection counts for every message without an answer.
- Limit 5 means six attempts: the broker makes the dead letter when the raised count is **greater** than the limit. The last attempt shows a count of 5.
- The arguments of an existing queue cannot change. The start fails on a difference.
- An exchange without a queue makes a mandatory publish fail. An event that may have no subscriber needs `AllowNoSubscribers`.

**PostgreSQL and the outbox**

- A row id carries its time, and claims skip ids that are too old. A row that waited elsewhere needs a new row id; its own id goes into the metadata.
- Inbox markers are removed by the time of processing, never by the time in the id. A message with an old id is safe.
- After an error the transaction is aborted. A handler that catches the error gets `25P02` from the next statement or the commit.
- With many completed rows a read from the start of the fresh index walks all of their dead entries: 610 pages against 4 with the bound, for 50,000 rows.

**Tests**

- A worker takes what is there. A test that needs a group of a certain size must hold the workers back until all messages have arrived.
- A handler that waits must be released at the end of the test, or the disposal of the host hangs the run.
- To show that a safeguard works, take it out and see the test fail. Two tests here passed without theirs until that was done.
- Record the waits of a service with a `TimeProvider` that overrides `CreateTimer`. That is exact and needs no clock.

## 8. When a piece is done

- New tests failed before and pass in both layouts.
- Suite, Npgsql 11 and gates have passed, here or in CI. Say which.
- Design, guide, `docs/monitoring.md`, release notes and the `EGM.md` of each changed folder tell the new state.
- The pull request says what was not checked.
