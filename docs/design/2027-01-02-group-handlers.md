# Group handlers: one call for up to N messages

Design, 2027-01-02. Nothing is built. Item B3 of the implementation plan and MSG-10 of the performance guide. Code read at `592fbe57`. MEASURED = run for this page. READ = seen in the code. REASONED = concluded, not run. Files without a folder are in `Princz.Messaging`. RT = round trip to PostgreSQL, N = messages in the group.

## 1. What it is good for, and what not

A plain `IHandle<T>` already commits its group in one round trip: N recorded statements travel in one batch. So an array statement does not save a round trip. Measured with bare Npgsql 10.0.3 and PostgreSQL 17.11, the same rows and markers, prepared, commands reused:

| For each message | N statements | One array statement | Kind |
|---|---:|---:|---|
| Allocated, groups of 16 | 66 B | 122 B | MEASURED |
| Allocated, groups of 200 | 5 B | 43 B | MEASURED |
| WAL, groups of 16 | 339 B | 339 B | MEASURED |
| Time, 16 / 200, without waiting for the disk | about 17 / 7 µs | about 16 / 5 µs | a lead only, shared machine |

**A plain insert gains nothing in round trips, WAL or memory.** The array costs memory: the user's arrays, and what Npgsql needs to write them. The real gains are elsewhere (REASONED from the code):

- **Reads.** Handlers run one after another (`GroupProcessor.cs:218-223`), so N handlers that read once wait N round trips. A group handler waits one.
- **Many messages for one row.** 16 messages that update one row by its version need 31 runs and 31 batches (recorded in MSG-3). A group handler adds them up and writes once.
- **One call to another system for many messages**, but only when that system takes `MessageId` as an idempotency key: each `Fail` and each duplicate repeats the call for all others. Also migration from MassTransit's `Batch<T>`.

## 2. What the user writes

```csharp
[Handler(GroupSize = 100, Concurrency = 2)]                     // optional; 16 and 8 as for every handler
public sealed class ShipOrders(NpgsqlDataSource db) : IHandleGroup<OrderPlaced>
{
    public async ValueTask HandleAsync(MessageGroup<OrderPlaced> group, MessageContext context, CancellationToken ct)
    {
        var weights = await ReadWeightsAsync(db, group.Select(one => one.Message.Sku).Distinct().ToArray(), ct);   // one read for all

        foreach (var one in group)
            if (!weights.ContainsKey(one.Message.Sku)) one.Fail(new UnknownSkuException());  // this one is bad, the others are not
            else one.Publish(new OrderShipped(one.Message.OrderId));                         // belongs to this message

        var ids = group.Select(one => one.MessageId).ToArray();
        var orders = group.Select(one => one.Message.OrderId).ToArray();
        context.Execute($"INSERT INTO shipments (message_id, order_id) SELECT * FROM unnest({ids}, {orders})");
    }
}
```

`AddHandlers` and `AddHandler<T>` find the class as they find the others. Queue, consumer number and settings stay those of the class, so a handler can change from `IHandle<T>` to `IHandleGroup<T>` and keep its queue and its markers.

**New public API, all of it:**

```csharp
public interface IHandleGroup<T> { ValueTask HandleAsync(MessageGroup<T> group, MessageContext context, CancellationToken ct); }
public sealed class MessageGroup<T> : IReadOnlyList<GroupMessage<T>>;         // Count, indexer, enumerator; constructor internal
public readonly struct GroupMessage<T>
{
    public T Message { get; }   public Guid MessageId { get; }
    public Guid Publish<TEvent>(TEvent message, OutboxPublishOptions? options = null);    // and Send, Schedule, as on MessageContext
    public void Fail(Exception reason);
}
// HandlerTest: RunAsync<T>(IHandleGroup<T> handler, IReadOnlyList<T> messages, ct), and HandlerTestResult.Failed (ids).
```

`context` is the `MessageContext` that exists, for `Execute`, `ExecuteOne` and events without one cause. Its `MessageId` throws in a group handler, because there are several. An interface of its own, and not `IHandle<MessageGroup<T>>`: the promises below differ from `IHandle<T>`, and `IHandleInTransaction<T>` set the pattern.

## 3. What it guarantees

| Question | Answer |
|---|---|
| What is committed together | The markers of all messages that the handler saw in its last run, its statements and its events. All or nothing. |
| A message that was done before | Never in the run that is committed. It can be in an earlier run, whose recording is dropped. |
| The same message twice in one group | Once in the view; the copy is settled with the original (as today, `GroupProcessor.cs:192-208`). |
| How often the handler runs | Once when all is well. Again without the messages that left. One by one after an error that names nobody. **Calls to other systems repeat.** |
| A dead letter because of a neighbour | Not through a shared run, with a delivery limit of 1 or more (the default is 5): it costs a neighbour at most one attempt, when the handler ignores its cancellation. A process that dies costs all that it held one, as today. |
| How full a group is | 1 to `GroupSize`. Often 1 when little happens. The handler must be right for 1. |
| Order in the view | As taken from the buffer. No promise. |
| The same business key twice in a group | Possible. The handler must add up or choose; see section 7. |
| An event from `one.Publish` | Has the correlation id and the trace of that message, as an event of `IHandle<T>`. |
| An event from `context.Publish` | No correlation id, and the span of the group as its parent, which links to every publisher (`GroupProcessor.Tracing.cs:32-34`). Also in a group of one, or the id would depend on the load. |
| After a run has ended | Its entries and its context throw, also when the next run has begun. The messages themselves are the handler's to keep. |
| Two threads at once | Not allowed, as for `IHandle<T>`: read in parallel, then record in a plain loop. The remarks of `GroupMessage<T>` say so, because its form invites `Parallel.ForEachAsync`. |

## 4. Duplicates: the handler runs before the markers are known

Today the markers go first in the batch and an existing one fails it (`NpgsqlRecordedBatch.cs:36-39`, `:188-191`). Then one `SELECT` finds them, those messages leave **with their own statements**, and the rest is sent again without a new run (`GroupProcessor.cs:341-348`).

An array statement belongs to all N messages and cannot be taken apart. Worse, the code as it is would **lose work without an error** (READ): `Keep` for each message of a group puts all commands on the first one (`NpgsqlRecordedBatch.cs:129-135`). If the first is a duplicate, `RemoveAt` takes the whole recording out with it (`:275-287`), and the markers of the other 15 are committed alone. So a group must never go through `RemoveAt` and be sent again.

| Approach | Healthy group | Group with a duplicate | Verdict |
|---|---|---|---|
| **A. Look first.** `SELECT` the markers, then run the handler. | 2 RT, 1 run | 2 RT, 1 run. A marker that comes in between still needs B. | Each healthy group pays double |
| **B. Run again.** Send; on a marker conflict find the stored ones, drop the recording, run the handler with the rest. | **1 RT, 1 run** | 3 RT (as today), 2 runs. All are duplicates: 2 RT, 1 run. | **Chosen** |
| **C. The handler filters.** `ON CONFLICT DO NOTHING`, and each statement joins the new markers. | 1 RT, 1 run | 1 RT, 1 run | Every user must write the join right, and a forgotten one doubles data. Events cannot be filtered: they are serialized before the answer. |

B is cheaper than A as long as fewer than half of the groups hold a duplicate (1 + 2p < 2 RT); with one read in the handler, fewer than a third. Duplicates come mostly after a lost connection, and those do not join a group at all (section 5). The price of B is that reads and calls to other systems of that run happen twice.

## 5. One bad message

| Approach | Cost with one bad in 16 | Verdict |
|---|---|---|
| Reject all 16 and count | 1 RT | Healthy messages become dead letters. No. |
| One by one | The statement fails: 18 RT, 17 runs. The handler throws: 16 RT, 17 runs. | **Chosen** for an error that names nobody. `TryAloneAsync` exists and does it (`GroupProcessor.cs:229-254`). |
| Halve the group until it is found | about 10 RT, 9 runs; with many bad ones up to 31 runs | New code for a rare case. Later, if groups of hundreds fail often. |
| The handler names it: `one.Fail(reason)` | **2 RT, 2 runs** | **Chosen** in addition. |

**`Fail` drops the whole recording**, whatever else the handler did, and runs it again without the named messages. That costs a run and no round trip, because nothing was sent. The cheaper reading, "commit the rest of this run", would trust the handler to have left the message out of every array. One mistake there commits an effect without its marker, and the next delivery doubles it. Each run removes at least one message, so this ends after at most N runs. An outage that a handler passes to `Fail` still returns the group uncounted.

**A message that has failed before runs alone.** If `Delivery.Counted > 0` (`Delivery.cs:45`, from the broker, `RabbitMqReceiver.cs:469-477`), the message does not join the shared run and goes to `TryAloneAsync`. One condition gives three things:

- A bad message disturbs one group once, not one at each of its six deliveries.
- The last attempt is always its own run, so `Faulted<T>` and the dead letter speak of the right message and the right error.
- A message that hangs or kills the process shares no run from its second delivery on.

The price: after a lost connection everything that was unacknowledged comes back counted, up to one prefetch (128 by default), and is handled one by one, once: 1 RT each, 2 RT for a duplicate. Those are also the likely duplicates.

A message that cannot be decoded is known before the handler runs, whatever its converter or constructor throws. Only that one fails; the others stay together, without a second run.

## 6. Through the existing code

**Registration.**
- `MessagingBuilder.HandledBy` (`:210-215`) also looks for `IHandleGroup<>`, so `MessagesOf`, faults and names work unchanged.
- `AddHandler` (`:181-208`) refuses a class with `IHandleGroup<T>` and another handler interface, or with two of them: "Make two classes of it". **So a queue of a group handler has one message type**, and mixed types never arise. Two classes have two queues, and each fills its own groups.
- `HandlerEndpoints.Create` (`:78-93`) refuses it together with filters (question 2).
- `HandlerEndpoints.Route` (`:103-121`) makes a `GroupRoute<T>`: one class, for a singleton and for a handler from the scope of the group.

**The view and its lifetime.** A route serves all workers, so the view cannot live there. It hangs on the `MessageContext` of the worker, is made for the first group and reused. Each entry holds the decoded message, a copy of the id, and the delivery. Each run has a number. The context and each entry keep it, and every call compares it, as `FilterContext` does with `_run`. "Is it open" alone is not enough: a call that the handler gave up on with `WaitAsync` could still publish or fail into the next run, or into another worker, because the delivery objects are shared. The view is emptied after each run, so a quiet handler keeps no messages; the view of a handler left behind stays as it is. Bodies play no part: every message is decoded before the handler begins (`HandlerRoute.cs:103-107`), so their arrays go back as today.

**One run.** `ProcessAsync` (`GroupProcessor.cs:129-137`) gets a third branch before `TryAloneAsync`:

```
TryAsGroupAsync: while at least 2 messages are open with Counted == 0, and the group is not over its time
    drop the recording and the scope of an earlier run; fill the view (an unreadable message fails here, alone)
    RecordAsync for the group: one HandlerWatch.Begin/End, one scope
    stop or outage            -> the group goes back, as today
    over its time             -> end; the names of this run are dropped, all stay open
    somebody was named        -> those have their Failure; again
    any other error           -> end; all stay open, one warning with the error
    returned                  -> Keep each id; SendAsync
        committed             -> all acknowledged; end
        duplicates were found -> they are acknowledged; again
        anything else         -> end; what is open stays open
then TryAloneAsync, unchanged: for what is open, each as a group of one
```

The time comes before the names: a handler that catches every error and calls `Fail` would otherwise name all messages after its token was canceled, and healthy ones would lose an attempt. The warning is needed because a shared run that always fails is otherwise invisible: each message then succeeds alone, at 18 round trips for each group.

With one message this branch does nothing, so a single message is decoded once.

- `RecordAsync` (`:257-306`) takes the group route in place of a delivery: another call, `Keep` in a loop, no `Failure` for an error that names nobody.
- `SendAsync` (`:328-411`) gets two branches for a shared recording, and both are needed against the loss in section 4: after `RemoveStoredAsync` it clears the recording and returns; and before `OwnerOf` (`:380`) it returns, because the owner would be the first message. The cases above that line stay: conflict, marker wait, missing right, outage.
- `GroupRoute.HandleAsync(delivery, …)` fills the view with one message and throws what was named. `TryAloneAsync` then needs no change, and `ExecuteOne` gets its three new reads there.
- `one.Publish` calls the method behind `MessageContext.Publish` (`:55-61`) with its own delivery. `context.Publish` has none, which today already means "no correlation id, the current span".

**Left behind.** The worker goes on with another processor (`RabbitMqReceiver.cs:594-624`), so the old view belongs to the old handler alone and is never filled again. Two things change:
- `SettleLeftBehindAsync` (`GroupProcessor.cs:164-187`) gives the timeout to every message of the shared run, not only to `Current`. Nobody knows which one hangs; returning them uncounted would repeat it for ever. Each runs alone the next time. The log text at `RabbitMqReceiver.cs:788` must say so.
- The receiver reuses the delivery objects of the neighbours at once (`:620-621`). After a shared run it must leave them to the collector, because the handler can still reach them through `one.Publish` or `one.Fail`. One condition.

**Cost when unused:** one type check for each group and one null field for each worker. 0 B, REASONED; the existing test decides.

## 7. Settled without new code

- **Timeout.** `TimeoutSeconds` is for one call, so for the whole group. A call that ends after its cancellation fails the shared run, and each message then runs alone with a limit of its own. After one minute the rest goes back uncounted (`GroupProcessor.cs:236-240`), but one message always gets on.
- **Waiting for a full group: no, as today.** A worker takes what is there (`RabbitMqReceiver.cs:659`). Under load groups fill while the commits run. A wait would delay every message of a quiet queue, against a goal of 100 ms, to save commits nobody is short of. For fuller groups use fewer workers: the sample has 2 × 100 in place of 8 × 16. No run of ours shows a need for a wait.
- **Spare delivery:** no handler runs for it, so it is never in the view (`GroupProcessor.cs:124-125`).
- **Metrics and the span** already count deliveries, not runs.
- **`IHandleInTransaction<T>` in a group form: not now.** It would claim N markers first and give the handler only new messages, but it costs the three round trips of that kind and holds row locks of N messages. It is the right next step when somebody needs `COPY` or locks for a whole group.
- **One message at a time per key** (designed separately). Whoever fills the group decides that a key is in it once; the group handler needs no code for it and may have `IHandleByKey<T, TKey>`. The two serve different wishes: with a key, 16 messages for one row are 16 groups of one, so **adding up needs no key option**.
- **Without a key the handler must expect the same row twice.** MEASURED on PostgreSQL 17.11: `UPDATE … FROM unnest` with one key twice applied only one of the two (90 in place of 70), without an error. `ON CONFLICT DO UPDATE` fails with 21000. `GROUP BY` in the statement gives 70. This belongs in the remarks of `IHandleGroup<T>`, with an example.
- **Two groups that change the same rows** can deadlock. The recording is then sent again up to three times, as today. Advice: write rows in the order of their key.

## 8. Failure cases

| Case | Group of N | Counts |
|---|---|---|
| Some were done before | 3 RT, 2 runs; they are acknowledged | no |
| `one.Fail` | Again without it; then one `SELECT` for its marker, and a reject | that one |
| The handler throws, or a statement fails, or a constraint at the commit | Each alone | who fails alone |
| A value that Npgsql cannot send, or a command timeout | The recording is empty; each alone | who fails alone |
| `ExecuteOne` finds no row | Each alone, with up to three new reads | after the last one |
| Deadlock, serialization failure, changed plan | The same recording is sent again, at most three times | no |
| Database away, answer of the commit lost, outbox or inbox table broken | The group goes back after 1 s. The markers know at the next delivery. | no |
| Over its time, and ends | Each alone | who is over its time alone |
| Over its time, and ignores it | Left behind; what has a marker is acknowledged, the others are rejected, each alone next time | all of the run, once |
| Process killed | All come back, each alone; who kills it again goes to its spare delivery as today | all, once |

## 9. Tests

In `GroupProcessorTests`, a new part file, in both layouts. **Bold** ones guard against loss and must be seen to fail on the obvious first version.

1. A healthy group: one run, one command, one array statement, all markers and events.
2. **The first message is a duplicate: the other rows are stored.** The same for one in the middle, and for all of them.
3. `Fail` for the first, the last, two, and all; **with the bad message left in the array: its row is not stored.** **`Fail` in a loop after the cancellation charges nobody.**
4. A throw, a failing statement, a constraint at the commit, a value that cannot be sent: only the bad one is rejected, the others are stored once, and one warning names the error.
5. **`Counted > 0` is never in a shared run**; at the last attempt the fault names the right message.
6. Unreadable body: a dead letter, and one run for the others.
7. Timeout that ends: each alone. Left behind: each counts once, the old view throws, **an entry kept from run 1 throws in run 2**, **a new message in the same receiver is not touched by the old handler**.
8. `one.Publish` has the correlation id and the trace of its message; `context.Publish` has none, also in a group of one.
9. Counted round trips: 1 healthy, 3 with duplicates, 2 with one named.
10. Registration: two interfaces or two messages in one class, and filters, stop the start with a text that says what to do.
11. `HandlerTest` with a group, and with `Fail`. One test through RabbitMQ: 1,000 messages, 1% bad, 5% repeated, exact effects and dead letters.

**Gates.** `WarmGroup_AllocatesLittleForEachMessage` is unchanged for 1 and 16 (0 B). A group handler with one array statement at 16: at most 600 B for each message in the same test, which is the limit of `IHandle<T>` (540 B) and 60 B for the arrays (56 B MEASURED with bare Npgsql). If it misses, the view and the loop allocate, and that is corrected; the limit stays.

**Size** (estimate): 200 to 250 lines in the library, 350 in tests. It changes `GroupProcessor`, so it comes after the ordering work and not beside it.

## 10. Left out

Filters around a group (question 2). Waiting for a full group. A group form of `IHandleInTransaction<T>`. Halving. Several message types in one group. A shared run for messages that failed before. "Exactly N rows" for an array statement: `ExecuteOne` means one row. Helpers that build or pool the arrays. Large groups: up to 1,000 is allowed, but several steps compare every id with every other (`FirstCopy`, `Find`, `Keep`), which is nothing at 16 and should be measured before the documents advise hundreds.

## 11. Decisions of the owner, 2027-01-02

Approved with `Fail`; built after the work on keys. Filters stop the start in the first version, and an event without a message has no correlation id.
The questions as they were asked:

**1. Is it built now?**
*Operation:* a service handles a message that writes a row, or reads something first. *Assumptions:* groups of 16, the figures of section 1, one bare Npgsql probe; no time was decided on a quiet host.
- *Build it after the ordering work, as the plan says.* For: N reads become one, one write for a hot row, and a place for users of `Batch<T>`. Against: three public types to keep for ever, and a second way through `GroupProcessor`.
- *Wait until a user needs it.* For: no code. Against: a migration from `Batch<T>` has no answer, and handlers that read stay slow in groups.
- *Build it without `Fail`.* For: one thing less to learn. Against: each bad message costs the group 16 to 18 round trips in place of 2, and adding it later is easy.

Recommendation: build it after the ordering work, and describe it for reads and hot rows. Do not promise faster inserts.

**2. What do filters do with a group handler?**
*Operation:* a host has `m.Use<TenantFilter>()`, and one of its handlers takes groups. *Assumptions:* a filter sees one message (`IHandlerFilter.cs:31`), and some of them protect data, such as the tenant.
- *Refuse the start.* For: nothing is skipped in silence, one check, and it can be allowed later without breaking anybody. Against: such a host needs a second host for its group handlers, also when its filter only writes logs.
- *Run once around the call, with the `MessageGroup<T>` as the message.* For: logs and measurements work. Against: `message is ITenantMessage` is false, so a filter that protects something does nothing, without an error.
- *Run for each message before the call.* For: each filter sees its message. Against: `next` cannot wrap a call that serves all of them, so it is another kind of filter.

Recommendation: refuse the start in the first version.

**3. May an event be published without naming its message?**
*Operation:* a group handler sends one summary for 16 messages, or forgets to say which message an event belongs to. *Assumptions:* other services use the correlation id to follow one order.
- *Allow it, without a correlation id.* For: a summary has no single cause, and it can set an id in `OutboxPublishOptions`. Against: a forgotten `one.` breaks the chain without an error; `HandlerTest` shows it.
- *Take that of the first message.* For: the chain never ends. Against: it is wrong for 15 of 16.
- *Refuse it.* For: nothing is forgotten. Against: a summary needs a false cause.

Recommendation: allow it without a correlation id. It can be made stricter only before the first release.

## 12. Not checked

No library code was written or run. The loss in section 4 is READ, not reproduced. The round trips of sections 4, 5 and 8 are counted from the code. The probe used bare Npgsql with the library's way of reusing commands, one table and three columns; its times are leads. That groups fill under load without a wait was not measured here. What MassTransit does with a bad message of a `Batch<T>` was not looked up; Wolverine's documentation has both of the chosen ways, naming the message and trying each alone.
