# The messaging library

State on 2026-12-31: **decided by the owner: a full messaging library, as convenient as MassTransit, as fast and with as few
allocations
as possible.** Of the library itself M1a and, of M1b, group processing, the RabbitMQ receiver and the registration are built; nothing is published. Its hot path exists as a
[prototype](../../benchmarks/Experiments/e27-messaging-prototype/README.md)
with measurements. Written against `main` at `1bd2ade6`, which contains steps 5.7, 6 (RabbitMQ over AMQP 0.9.1) and 7 (tools).

This text replaces the four conditions of [section 10.4 of the design, version
2](2026-12-29-design-v2.md#104-a-full-messaging-library)
and [three earlier designs](../archive/README.md#messaging-library-earlier-designs). Everything else in version 2 stays in force.

**Marks:** **Run** was seen in the prototype ([section 9](#9-evidence-and-limits)). **Read** is in the code or the documentation of
RabbitMQ or Npgsql. **Calculated** and **proposed** mean what they say.

## 1. The idea in short

1. **A handler records, the runtime sends.** `context.Execute`, `Publish`, `Send` and `Schedule` only write into pooled memory.
When all handlers
   of a group have run, one batch goes to PostgreSQL: inbox markers, business rows and outgoing events. **One round trip, one
  commit.**
   Today's inbox needs three round trips.
2. **The safe path is the exception, not the rule.** A duplicate violates the marker's key and the whole batch fails as if it had
never been sent.
   Only then does the runtime look up which markers exist and send the rest again.
3. **Everything is resolved at the start.** For each delivery there is one lookup by name and one virtual call: no reflection, no
boxing, no closures.
4. **Convenience comes from conventions,** as in MassTransit: write a handler, register the assembly, and queues, bindings, dead
letters,
   retries and names exist.

Allocated for each message, 512 B of JSON, one insert and one event (run; the rest in [section 9](#9-evidence-and-limits)): **3,106 B alone
and 2,019 B in groups of up to 16**; MassTransit with this library's inbox takes 18,546 B alone. 760 B of it is RabbitMQ.Client and
1,034 B the decoded message, so with groups the runtime, PostgreSQL included, costs about **220 B**.

**What the figures cover:** handlers that write without reading.

## 2. How it looks

```csharp
[Message("orders.placed.v1")]                      // the name on the wire
public sealed record OrderPlaced(Guid OrderId, string Customer);

builder.Services.AddMessaging(m => m
    .UseNpgsql(dataSource)
    .UseEntityFramework<StockContext>()            // only for handlers that save with EF Core
    .UseRabbitMq("amqp://rabbit")
    .AddHandlers(typeof(Program).Assembly));       // queues, exchanges, bindings and dead letters follow

public sealed class ShipOrder : IHandle<OrderPlaced>
{
    public ValueTask HandleAsync(OrderPlaced message, MessageContext context, CancellationToken ct)
    {
        context.Execute($"INSERT INTO shipments (message_id, order_id) VALUES ({context.MessageId}, {message.OrderId})");
        context.Publish(new ShipmentRequested(message.OrderId));
        return ValueTask.CompletedTask;
    }
}
```

`Execute` takes an interpolated string, but every hole becomes a typed parameter, so it cannot be used for SQL injection. The
statement and its
parameters come from a pool; after the first call nothing is allocated for them.

**A handler that must read first** reads through a data source or `DbContext` from its constructor and then records its writes. Under
`READ COMMITTED` every statement takes its own snapshot also inside a transaction, so it sees the same data; only row locks are missing
(read, PostgreSQL documentation). `ExecuteOne` with the version in its `WHERE` prevents a lost update.

**A handler that locks rows** (`FOR UPDATE`), saves tracked EF Core entities or needs a stricter isolation level takes
`IHandleInTransaction<T>` and gets an open transaction whose marker is already claimed:

```csharp
public sealed class ReserveLocked : IHandleInTransaction<OrderPlaced>
{
    public async ValueTask HandleAsync(OrderPlaced message, TransactionContext context, CancellationToken ct)
    {
        var item = await context.Db<StockContext>().Items
            .FromSql($"SELECT * FROM items WHERE order_id = {message.OrderId} FOR UPDATE").SingleAsync(ct);
        item.Reserve();                            // saved and committed by the runtime
        context.Publish(new StockReserved(message.OrderId));
    }
}
```

| | `IHandle<T>` | `IHandleInTransaction<T>` |
|---|---|---|
| Round trips | 1 for the group, and the handler's own reads | 3 with one handler statement and zero, one or three events (measured in a warm transaction); additional handler statements can add round trips |
| Can read the database | Yes, without locks, through an injected data source or `DbContext` | Yes: `Connection`, `Transaction`, `Db<TContext>()` |
| Default group size | 16 | 1 |
| Cost of a duplicate | One `SELECT` and one more batch | None, it claims first |
| Cost of a bad message for its group | None if the handler throws; one more batch if its SQL fails | None: each message has its own transaction |

`IHandleInTransaction<T>` is built. What the runtime does for it:

- It opens the connection, begins the transaction (`[Handler(IsolationLevel = …)]`, `READ COMMITTED` by default), claims the marker, writes
  the events after the handler, and commits. The group size is always 1.
- A deadlock or a serialization failure runs the handler again in a new transaction and scope, up to three times, and never counts.
- An SQL error that the handler catches fails the message, because PostgreSQL has aborted the transaction. A savepoint avoids that.
- A handler that commits, rolls back or disposes the transaction makes its message a dead letter. Its marker may be stored without its events,
  so a repeated delivery would be acknowledged and hide the loss.
- PostgreSQL ends the transaction of a handler that was left behind, after the time limit and 5 s without a statement
  (`idle_in_transaction_session_timeout`, for this transaction only). Until then a repeated delivery goes back uncounted.

**EF Core** (built, `Princz.Messaging.EntityFrameworkCore`, not published yet). `UseEntityFramework<TContext>()` brings a context that the
application registered with `AddDbContextPool` or `AddDbContext` into that transaction:

- The runtime puts the context on the connection of the message, saves it when the handler returns, and commits it with the marker and the
  events. Afterwards the context gets its own connection string and command timeout back, so a pool can give it to anybody.
- A handler with scoped services gets the context in the transaction already, also inside a repository. Without the call, or from an
  `IDbContextFactory`, a context has a connection of its own and commits apart from the message.
- A save that fails, is caught or was answered by an interceptor without storing anything rejects the message. Nothing is saved for a
  handler that ended the transaction.
- A retrying execution strategy (`EnableRetryOnFailure`) is off inside the handler. It refuses a transaction that it did not begin, and
  the runtime repeats the whole message with a new context.
- Events of `outbox.For(db)` and `AddPendingMessage` are stored by the save, and the dispatcher is woken once after the commit. They continue
  the span of the message, but get neither its correlation id nor, when the sampler dropped the span, its trace. `context.Publish` has both.
- The runtime commits, not EF, so an interceptor for `TransactionCommitted` is not called. Enums, NodaTime and other mappings of a data
  source must be set on the one of the messaging library.
- The start fails for a context that is missing, not scoped (also a singleton), not on Npgsql, on another database, or with a model that EF refuses.

**A rule for a single update.** `context.ExecuteOne($"UPDATE …")` demands exactly one changed row. The answer comes after the commit,
so the check runs in PostgreSQL: for any other count it casts a fixed text to a number, and the error quotes that text (built). So the
runtime tells it from every error of the statement itself, such as a division by zero in the `UPDATE`, which counts at once.

**A test of a handler** needs no database and no broker (built, namespace `Princz.Messaging.Testing`):

```csharp
var result = await new HandlerTest().RunAsync(new ShipOrder(), new OrderPlaced(orderId, "O'Hara"));

Assert.Equal("INSERT INTO shipments (message_id, order_id) VALUES ($1, $2)", result.Statements[0].Sql);
Assert.Equal(orderId, result.Statements[0].Parameters[1].Value);
Assert.Equal(new ShipmentRequested(orderId), result.Events[0].Read<ShipmentRequested>());
```

- `RunAsync<ShipOrder, OrderPlaced>(services, message)` takes the handler from a new scope of a container, with its serializer and clock.
- An exception of the handler leaves `RunAsync` unchanged, and there is no result. What production refuses while the handler runs, such as a
  `COMMIT` or a value in quotes, is refused here with the same error.
- PostgreSQL never sees the statements. Whether they are right, how many rows `ExecuteOne` changes, and every `IHandleInTransaction<T>`
  need a test with a database.
- Events register themselves here. That the host knows an event of another assembly (`AddMessages`) is not tested.

## 3. MassTransit's conveniences, one by one

| MassTransit | Here | Step |
|---|---|---|
| `IConsumer<T>`, `AddConsumers`, `ConfigureEndpoints` | `IHandle<T>`, `AddHandlers`. One queue for each handler class, named `<service>.<handler>` in kebab case | M1 |
| Exchanges, queues and bindings by convention | The same: one fanout exchange for each message name. Created at the start or by a command (W16). | M1 |
| `ConsumeContext.Publish`, consumer outbox | `context.Publish`, always through the outbox, always atomic | M1 |
| `IPublishEndpoint`, bus outbox | `IOutbox`, which exists: `For(db).Stage`, `For(transaction)`, and the one-line call | exists |
| `UseMessageRetry`, `UseDelayedRedelivery` | Short retry in the process for deadlocks and serialization failures; delayed retry by the broker | M1 |
| `_error` and `_skipped` queues | One dead-letter queue for each queue. RabbitMQ's shovel moves messages back. | M1 |
| `Batch<T>` | Groups work without any change to the handler. `IHandleGroup<T>` for SQL over a whole group. | M1, M2 |
| Test harness | `HandlerTest`: call the handler, then look at the recorded statements and events. No container, no waiting (built, [section 2](#2-how-it-looks)). Later a harness in memory for whole flows. | M1, M2 |
| `ISendEndpoint` | `context.Send(message, "queue")` (built, [section 6](#6-the-larger-features)) | M2, built |
| `Fault<T>` | `IHandle<Faulted<T>>`, stored before a message becomes a dead letter, on request of the service that fails: `PublishFaults()` | M2, built |
| Filters | `m.Use<TFilter>()`, composed at the start; no cost when absent. A filter cannot turn a failed handler into a successful commit, and leaves a message out only with `Skip(reason)` | M2, built |
| `UsePartitioner` | `q.InOrderOf<OrderPlaced>(m => m.OrderId)`: messages with one key run one after another in a process; order across hosts and after failure needs a separate guarantee | M2 |
| Message scheduler, Quartz, Hangfire | `context.Schedule(message, dueAt)`, `context.CancelScheduled(id)`, and recurring messages, all in PostgreSQL | M3; all but recurring messages is built |
| Saga state machines | `Saga<TState>`: one method for each message, state as `jsonb` | M4 |
| `IRequestClient<T>` | `IRequestClient.RequestAsync<TReply>(request)`, `context.Respond` | M5 |
| OpenTelemetry, health checks | The present metrics, activities and health package, and a check for the receivers (built) | M1 |
| Kafka rider, other brokers | Kafka and NATS receivers on the same handlers | M7 |
| Published base types and interfaces | Exchange-to-exchange bindings for contracts that name a base contract | M7 |
| Routing slips | A saga does the same work | none |
| Mediator | A method call | none |
| Job consumers | Work of minutes needs a lease, not a delivery. Designed only when a real job exists. | open |
| SQL Server, Azure Service Bus, Amazon SQS | The speed rests on PostgreSQL's array inserts and pipelined batches | none |

## 4. The hot path

```mermaid
flowchart LR
    B{{RabbitMQ}} --> R[Receiver: copy body to pooled buffer]
    R --> W[Worker: take what waits, up to 16]
    W --> H[Decode and run each handler; it only records]
    H --> P[One batch: markers, statements, events]
    P -->|committed| A[Acknowledge]
    P -->|marker exists| C[Find the existing ones, send the rest]
    P -->|a statement failed| F[Take that message out, send the rest]
    C --> P
    F --> P
    P --> D[Wake the dispatcher]
```

**The batch,** in one implicit transaction, so without `BEGIN` and `COMMIT`:

```sql
INSERT INTO outbox.inbox_messages (message_id, consumer_id) SELECT id, $2 FROM unnest($1::uuid[]) AS u(id) ORDER BY id; -- no ON CONFLICT
INSERT INTO shipments …;                                                                                             -- what the handlers recorded
INSERT INTO outbox.outbox_messages … SELECT … FROM unnest(…);                                                        -- all events of the group
```

**Why it is as safe as claiming first.** PostgreSQL keeps all of it or nothing. A marker that was committed earlier fails the
batch. A marker in a
transaction that is still open makes the insert wait: then it fails if that one commits, or goes on if that one rolls back. Ids
are sorted,
so two groups cannot deadlock on markers. In the trial 6,300 deliveries of 3,000 messages reached two hosts through two queues at
the same time.
Result: 3,000 effects, 3,000 events, 3,000 markers (run).

**One loop for every failure** (run). The handlers run once and the batch is sent. If a statement failed, its message leaves the
recording; if a marker exists, one `SELECT` finds the existing ones and their messages leave it. The rest is sent again. The runtime
never claims first and does not look at the broker's redelivered mark. A handler that threw, a statement that failed and a duplicate
do not make their neighbours' handlers run again. A lost connection, a database outage or a problem with the inbox or outbox table
returns the group to the broker.

**When handlers do run again** (built). Three cases, and then each message has a recording of its own: an error that names no
statement, such as a constraint checked at the commit; an error after which Npgsql cannot use the recording again, such as a timeout
or a value that it cannot send; and a failed `ExecuteOne`, for its own handler. In the first two the handlers of the healthy neighbours
run again too, so their logs, metrics and calls to other systems can repeat within one delivery. A handler that calls other systems
must allow for that, or use groups of 1; also then a new delivery can repeat the call.

**`ExecuteOne` needs a new read.** When it finds no row, what the handler read is out of date, and sending the recording again cannot help.
That handler runs again, alone, with a fresh read. With 200 healthy messages that update one row by its version and a delivery limit
of 5, counting the conflict at once made 128 dead letters in groups of 16 and 21 alone; running the handler again up to three times
made none (run). For a row that many messages fight for, `IHandleInTransaction<T>` with a lock stays the better way.

**What may be recorded** (built). A statement begins with `INSERT`, `UPDATE`, `DELETE`, `MERGE`, `SELECT` or `WITH`; anything else, a
second statement in one command, an error barrier and one command object used twice are refused, because each of them could commit a part
of the group. The batch opens and closes the connection itself, so no other transaction can be open on it. A function that changes the
session (`set_config`), a sequence or another system is outside the promise, as in every transaction.

**Duplicates inside one group** are removed before the handlers run; the copy is acknowledged with the original (run).

**A marker that waits** for an open transaction of another host is ended by Npgsql's command timeout, 30 s by default (run). For a
shorter limit the batch sets `lock_timeout` as the inbox's lock-limited insert does. A timeout there nacks the group and does not count.

**Behind PgBouncer.** The recorded batch is one implicit transaction that ends with one `Sync`, so transaction pooling keeps it on one
server connection (read).

**Where memory is not spent:**

| Part | How |
|---|---|
| Delivery, body, group lists | Pooled. The body is copied once and decoded in the worker. |
| Dispatch | `Route<T>` for each handler, built at the start, with `JsonTypeInfo<T>` |
| SQL | `Execute` finds its statement by the text parts of the interpolated string and reuses the command and its `NpgsqlParameter<T>` |
| Events | Serialized into one buffer for each worker; the insert gets slices of it |
| Waiting | `ValueTask` with pooled state machines |
| Handler | One instance for the process when its constructor asks only for singletons; otherwise one scope for each group, and a new one when it runs again (built) |
| Acknowledgements | One for all tags of a group below the lowest tag that is still open, on the channel the delivery came from (built, see [section 5](#5-when-something-fails)) |
| A group of one message | Its marker and its one event go as plain values, because Npgsql allocates about 90 B for each array that it writes: about 0.5 KB less for each message (built) |
| Pooled statements | Parameter values that are or hold a reference are cleared when the group ends (built). The pools live in generation 2, and a value left there keeps the user's message alive beyond generation 0 and adds an old-to-young reference that each generation-0 collection must scan (read: Kokosa, rules 12 and 18; Stephens, `MarkOldGen`) |

**Tried and left out:** a connection that each worker keeps saved 180 B at groups of 1 and 50 B at 16 (run), and would hold
connections of an idle
service. Sending from memory after the commit stays retired
([options](../performance/options.md#publishing-committed-bytes-from-memory-removed)).

## 5. When something fails

| Case | Action | Counts towards the limit |
|---|---|---|
| Committed, or a duplicate | Acknowledge | no |
| A handler throws while recording | Forget what it recorded. The group goes on without it. Reject it with requeue. | yes |
| A statement fails | Npgsql names the failing command, the runtime knows its message. Take it out and send the rest again. | yes, that one only |
| Deadlock or serialization failure | Repeat the group, at most three times | no |
| A migration changed a table, and the server refuses the plan that a connection had prepared | As a deadlock (built) | no |
| A local error of the batch: a timeout, a cancellation, a value that Npgsql cannot send | The recording is empty and the connection has ended (built), because Npgsql 10.0.3 leaves its commands and statements half prepared. Run the handlers again, one message at a time. | Only a message that then fails alone |
| A handler throws, and its message was processed before | Look for its marker before the attempt is counted or the message becomes a dead letter. If there is one, acknowledge. | no |
| No connection can be opened, also with too many connections (53300) | As for a database that is away. The recording stays complete (built). | no |
| The database is away | Wait 1 s, return the group with a nack. Never one by one. | no |
| The answer of the commit was lost | As above. The next attempt finds the markers. | no |
| Content or message id cannot be read, also a compressed body that is corrupt or does not say its size | Dead letter (built) | at once |
| A compression or a dictionary that this instance does not know | As an unknown message name: a nack while the event is less than a day old, then counted (built). A newer publisher was deployed first. | as there |
| Unknown message name, and the event is less than a day old | Nack; the broker delays it, and an instance that knows the name gets it (built). Old instances see new messages during a deployment. One log line a minute for each name. The age comes from the AMQP timestamp, the time of the outbox row, and from the id only without one, because an id from outside says nothing about the age (FIX-1, built). | no |
| Unknown message name on an older event or one with a wrong timestamp, without a timestamp on an id that is not time-ordered, or no name at all | Reject with requeue; the broker delays it and dead-letters it at the limit (built). Not a dead letter at once: after a long backlog a healthy message can be a day old when it arrives. | yes |
| Clean stop | Cancel, wait for the last callback, finish the running groups, nack the last received tag with `multiple: true, requeue: true`, close. Closing alone counts, and a nack of tag 0 does nothing (run). | no |
| Lost connection or killed process | The broker delivers again. Tags of a channel that was replaced are never acknowledged on its successor. | yes |
| A failure at the last attempt | The library ends the message itself: with `PublishFaults()` it commits the `Faulted<T>` first, then it rejects without requeue (built). | the last one |
| Lost connection or killed process at the last attempt | One spare delivery follows, and no handler runs for it. With a marker it is acknowledged, otherwise it ends as above, with the reason `ConnectionLost` (built). A second loss at the spare delivery makes a dead letter without a fault. | yes |
| The fault cannot be stored | The database is away, or a right, table or partition is missing: the spare delivery waits uncounted until it can. A replayed message has no spare delivery and would run its handler again, so it is a dead letter at once. Refused for its content: a dead letter without a fault, a log line and `inbox.faults_not_stored` (built). | no |
| A marker waits longer than its limit | Nack the group; it comes again. A message whose handler threw is still rejected and counted (built). | no |
| The marker insert fails for another reason | It holds only ids, so the inbox table is the problem and no message. Wait 1 s, return the group (built). | no |
| The outbox insert fails for a reason that no event can cause: a missing right, table, column or partition, a lock, a read-only server | Every message that publishes meets it. Wait 1 s, return the group (built). | no |
| An error that names no recorded statement: the outbox insert refuses a value, a constraint checked at the commit, or an unknown server error | Run the handlers again, one message at a time, as after a local error (built). Only that way does each message get a recording of its own. | Only a message that then fails alone |
| A group takes longer than 1 min | Send nothing again, also not after its duplicates left, and try no further message alone, but always the first; return the rest (built). It ends no running step: a handler and the command timeout have their own limits. | What failed: yes. The rest: no |
| A value in braces where PostgreSQL reads no parameter: in a string (`'…'`, `E'…'`, `$tag$…$tag$`), a quoted name or a comment, or directly beside a name, a number or another value | The message fails with an explanation (built). PostgreSQL would take most such texts and store `$1`. | yes |
| A handler does not return | After 30 s, or the time set for it, its token is canceled and the message counts as failed (built). If it ignores that for 5 s more, it is left behind: another processor settles the group, what is committed stays, and the neighbours go back. At 8 such handlers the queue is no longer received from until one ends, so other instances get its messages. A consumer timeout of the broker must be longer than a whole group may take: from RabbitMQ 4.3 it returns the message without raising `delivery-count` (read). | yes, that one only |
| A message is larger than `MaxMessageBytes`, as it was sent or decompressed | A dead letter at once, neither copied nor decompressed nor deserialized (built). There is no limit by default |
| Large messages wait in memory | With `MaxBufferedBytes` the prefetch becomes so small that their arrays stay inside it, also after a lost connection and beside handlers that were left behind (built). There is no limit by default |
| `ExecuteOne` found no row or several | What the handler read is out of date. Run that handler again, alone, up to three times; then reject. | Only after the third try |

`NpgsqlOutage.IsDatabaseAway` answers only for a lost connection and a server that stops or starts. Behind PgBouncer a lost server comes
as 08P01, and a network that swallows packets as a timeout; both, and 53300, are decided by the runtime and not by that method.

With 1% of handlers throwing, 1% of statements failing and 5% repeated messages, 6,300 deliveries gave exactly the 5,880 expected
effects and 126 dead
letters, all of them bad messages or their repeats. 966 groups needed 1,436 batches, although 504 deliveries were bad ones (run).

**The receiver** (built, `Princz.Messaging.RabbitMq`, RabbitMQ.Client 7.3.1). One connection with one channel is a *session*, and a session is
the generation of its delivery tags. A delivery keeps its session, and is settled only through it. The recovery of RabbitMQ.Client is off,
because it keeps one channel object over several channels of the broker. A lost session is not repaired; the receiver opens another one with a growing,
partly random wait.

- **Order of the answers.** The session keeps its unsettled deliveries in the order of their tags and sends the answers of one group at a time:
  first rejects and nacks, then single acknowledgements above the lowest tag still open, then one with `multiple: true` for all below it.
  An acknowledgement for several tags that overtakes a reject, or covers a message that still runs, would lose that message.
- **A session that ends while a group runs** still takes that group's answers if its channel lives. When it does not, the answers are
  dropped, the broker delivers again and the markers show what was committed. A delivery that an ending session refused is not used again for
  another message: it is still in that session's list.
- **A stop whose time is over** cancels the handlers, waits 5 s more, and returns what is not settled, uncounted. A handler that ignores its
  token is left behind, and what it recorded is not sent.
- **Not in it yet:** one connection for several queues.

**Compressed messages** (built). A service compresses by its serializer: `AddZstdDictionaryOutboxSerializer(new SystemTextJsonOutboxSerializer(JsonSerializerOptions.Web), current, [previous])`,
or `AddOutboxSerializers` for single types. The row, the message on the broker and the events of a handler then have `content-encoding: x-zstd-dictionary`.
Nothing else changes, and a plain message is read as before.

- The receiver looks at the header of the frame first: the dictionary, and the decompressed size against `MaxMessageBytes` and the limit of the serializer.
  A frame without a size is refused. The worker decompresses into a pooled array right before the JSON is read, and gives it back before the handler begins.
- `MaxBufferedBytes` covers that array too: one for each worker, so the prefetch is smaller by the concurrency.
- **Order of a deployment:** first all receivers and dispatchers with the serializer and the dictionary, then the services that write with it. A
  dispatcher of an older version refuses a compressed row of a named message for good. Keep an old dictionary until no row, message or dead letter needs it.
- MassTransit and Wolverine formats still refuse compressed rows, because their consumers read the stored bytes as JSON.
- Allocated per message by the receiver without the decoded object, in groups of up to 16: 950 B at 512 B of JSON, 945 B at 4 KiB, 875 B at 8 KiB; alone 2,056 B at
  512 B. The gates of plain messages hold for them too. 512 B became 179 B, 4 KiB 892 B and 8 KiB 1,617 B on text of the test. Times were not measured.

**Tracing** (built, `MessagingInstrumentation`). One trace runs from the publisher over the handler to the events that the handler publishes.

- **The span.** `inbox.process`, of kind consumer, from the source `Princz.Messaging`: one for each group, from its first handler to the end of
  its commit and not to the answer to the broker. For a message alone its parent is the publisher. A larger group is the root of a trace of
  its own with a link to each publisher. It carries the queue, the handler, the outcome and, after a failure, the type of the error without its text.
- **The events.** An event goes into the trace of its own message, also when the span of the group has another trace or the sampler dropped
  it. Its parent is the current activity if that belongs to the trace of the message, and otherwise the publisher. A message without a
  valid trace gives its events the span of the group. The same holds for `IHandleInTransaction<T>`.
- **The correlation id** of a message goes on to its events, with or without a listener. An id of the event, and before it the one in
  `OutboxPublishOptions`, counts more.
- **The header.** `traceparent` is read as the runtime reads it: 55 bytes, otherwise it is ignored and the message is handled. What goes on is
  written anew as version 00. `tracestate` is neither read nor sent.
- **Sampling.** A message alone can follow the decision of its publisher. A group has no parent, so a sampler that follows parents decides
  anew for each group. An event tells the next service the decision for its own trace.
- **Without a listener** on the source the header is not used, and the trace ends at the service, as before. To pass it on would cost a
  string for each event.
- **Its cost** for each message with one event (run, a shared machine, without a broker): nothing measurable without a listener, also when the
  message has a trace. With one that samples, about 1,040 B more alone and 395 B in groups of 16; with one that drops, about 300 B and 280 B.
- **Not in it yet:** a span for each message of a group, a span for the answer to the broker, `tracestate`, and an option that
  sets the trace of one event.

**Needs from the outside:** Npgsql names the failing command only with `Include Failed Batched Command=true` (read, run). The
runtime sets it on its own
data source and refuses one without it at the start. The exception text did not hold the parameter value (run, with
Npgsql's default `Include Error Detail=false`); dead-letter reasons and logs must not carry it. RabbitMQ must be 4.3 or later, because before that a nack counts towards the delivery limit.
From 4.3 `basic.reject` with requeue counts and `basic.nack` with requeue does not (read, RabbitMQ 4.3 documentation): the runtime
rejects a bad message and nacks everything else. The receiver reads the broker's version and does not start on an older one (built).

**Rules for the queue** come from [the broker trials](../archive/2026-12-30-rabbitmq-inbox-host.md#34-the-queue): a quorum queue,
delivery limit 5 and one more for the spare delivery (`x-delivery-limit` 6, built),
delayed retry from 1 s to 30 s, dead letters `at-least-once` together with `reject-publish`, and **no** length limit, because a full
queue would cost healthy events their attempts. The dead-letter queue is a quorum queue without a delivery limit, because a tool that looks at a
dead letter and closes counts as a delivery, and the default limit of 20 would delete the message (built). A queue that exists with other arguments fails the start.

**`Faulted<T>`** (built). `messaging.PublishFaults()` in the service that fails, `IHandle<Faulted<T>>` in any service.

- **Contents:** the original id and JSON, the queue, a reason (`Failed`, `TimedOut`, `Unreadable`, `TransactionEnded`, `ConnectionLost`), the type of
  the exception and never its text, the attempts and the time. Its name is that of `T` with `.faulted`, so that of `T` has at most 119 bytes.
- **Its id** is the same when one round stores it twice, and another one for each queue and after each replay: the 48 time bits of the original, and 74
  bits of a hash over original id, queue name and round. The round is the sum of the counts and the latest time of this queue in `x-death`, because
  the broker keeps one entry for each reason. The time has whole seconds, so two rounds within one second can have one id. The outbox row has a fresh id.
- **The count** is the smaller one of `x-delivery-count` and `x-acquired-count`, and 0 for a first delivery. RabbitMQ 4.4.2 replaces the first header
  only once something counted, so a number that a message brought along stays until then (run).
- **After a replay there is no spare delivery:** the handler runs. A shovel with the protocol `local` takes the count of the broker along, and its message
  would otherwise never reach the handler; it gets one attempt. "Move messages" of the management interface uses `amqp091`, and its message gets all
  attempts (run). Its old number can end the rounds early, after one failure, when it goes back uncounted more often than the limit before that. A
  process that ends at the last attempt of a replay can leave a dead letter without a further fault.
- **No fault** for a message that is too large, damaged or without an id, for an unknown name, for a message that expires, and for a failed `Faulted<T>`.
  A handler that ended its transaction makes a dead letter at once also when its fault cannot be stored: its marker would hide a further delivery.

**A deployment with a new message name** (run). The new instance binds its exchange to the queue that the old ones still receive from, so
they get messages that they do not know. When those attempts counted, 1,000 messages with a delivery limit of 5 made 0 dead letters with one
old instance for three new ones, 16 and 17 with one for one, and 173 and 180 with three for one; returned uncounted, none. That is what chance
gives: a message was lost when all six deliveries reached an old instance, so 1,000 × 0.5⁶ = 16 and 1,000 × 0.75⁶ = 178 (calculated). A name
that nobody handles costs one delivery for each delay, at most one a second, until its message is a day old. An instance whose
queue has other arguments fails its start and changes nothing for the old one (built). So changed arguments need a new queue. Nothing removes
the binding of a name that no handler takes any more: remove it by hand, or its messages end as dead letters.

**What is promised:** each effect in PostgreSQL happens once while its marker is kept. Delivery stays at least once. A call to
another system from a handler
can repeat, also with groups of one.

## 6. The larger features

**Send to a queue** (built). The destination goes into the row's `metadata`, whose version rises to 3, so an older dispatcher leaves the
row waiting; a row without a queue keeps its bytes. Only queues that are
named at the start are allowed: `m.SendsTo("payment.take-payment")`, or `OutboxQueues.Add` without the messaging library. Such a message
goes through the default exchange and is always `mandatory`. The pause of step 6 uses the row's destination when it has
one. A publisher must declare that it can send to a queue (`IOutboxPublisher.SendsToQueues`); with any other, and in a process that does
not know the name, the row waits. A queue that does not exist is a missing destination. Deploy the dispatchers first.

**Schedule** (built; recurring messages are missing). A table of its own,
`scheduled_messages`, the same in both layouts. `ScheduleAsync` writes the row in the business transaction.
`AddOutboxScheduleService` asks each second, and earlier when the next message is due. When rows are due, one statement deletes
them and inserts them into the outbox, and the dispatcher is woken after the commit.

- **New row ids.** Claims, retention and partitions read the time from the id, so the move gives each row an id of that moment, made
  in .NET. The message id on the wire is stored in `metadata` when the message is scheduled, so it stays the one that the call returned.
- **Paced.** Claims take the lowest ids first, so a normal message waits behind everything that has moved. A move counts the waiting
  messages up to 500 and fills only the rest. Without room, 50 messages move each second. More follow after 20 ms while messages are due.
- **One mover at a time,** through an advisory lock with the schema in its key. `SKIP LOCKED` keeps two moves apart also without it.
- **In a handler.** `MessageContext.Schedule` and `CancelScheduled` are statements of the recording, so they cost no round trip and commit with
  the marker. A recorded cancel runs after the handler and cannot answer. `TransactionContext.ScheduleAsync` and `CancelScheduledAsync` run
  at once, one round trip each, and the cancel says whether it was in time. The message inherits trace and correlation id as an event does.
- **A missing table or grant** is no fault of a message: the delivery goes back uncounted, as when the outbox cannot be written.
  In a transactional handler, let such errors escape. If a handler recovers from a scheduling error by rolling back to a savepoint,
  a successful schedule or cancel clears the remembered error. A later aborted transaction after raw handler SQL alone cannot
  be attributed with certainty, because the context does not observe the handler's direct savepoint rollback.
- **Cancelling** deletes the row by its id and waits for a move that holds it, so its answer is true. A `SKIP LOCKED` there would say
  "too late" about a move that then rolls back.
- **The database clock** decides what is due, for every process alike.
- `next_retry_at` is not used: the dispatcher treats a due row without a failure as put off, and the age of a row comes from its id (read).

**Sagas.**

```csharp
public sealed class OrderSaga : Saga<OrderState>, IStartedBy<OrderPlaced>, IContinuedBy<PaymentTaken>
{
    public static Guid Key(OrderPlaced m) => m.OrderId;
    public static Guid Key(PaymentTaken m) => m.OrderId;
    public void Handle(OrderPlaced m, SagaContext<OrderState> c) { c.State.Total = m.Total; c.Send(new TakePayment(m.OrderId), "payment"); }
    public void Handle(PaymentTaken m, SagaContext<OrderState> c) { c.Publish(new OrderPaid(m.OrderId)); c.Complete(); }
}
```

- A group costs two batches: claim, create and lock the rows (`FOR UPDATE`, in the order of their keys), read the state; then
  write state and events and commit.
  Several messages for one saga in a group become one update.
- **Keep the state small.** Once the row passes about 2 KB, PostgreSQL moves the compressed `state` to TOAST, and each step then writes it
  whole again, also when the update of the row itself stays HOT (read). M4 measures it with states up to 8 KB ([PG-5](../performance/messaging-performance-guide-2026-12-31.md#pg-5-the-tables-of-sagas-m4)).
- A message whose saga does not exist is tried again, not dropped: the transaction that creates it may still be open. A type can
  opt out.
- A completed saga keeps its row as long as the inbox keeps markers, so a late message cannot create it again.

**Request and reply.** Over RabbitMQ's direct reply-to, sent after the commit and not stored. A lost reply is a timeout for the
caller. A repeated request whose
effect is already committed gets no second reply, so for work that lasts the page recommends an event.

**A receiver of its own.** RabbitMQ.Client allocates about 760 B for each delivery and acknowledgement: strings for exchange, key,
id and
type, property objects, a state machine for each acknowledgement. A small receiver that reads frames from the socket and compares
names as bytes allocated **6 to 7 B**
(run). Only receiving, acknowledging and rejecting move there. Topology, connections for publishing and everything rare stay with
RabbitMQ.Client. The prototype
has no heartbeat, TLS, reconnect or channel errors, and those are most of the work. So it is a step of its own behind the same
internal interface,
and the setting `RabbitMQ.Client` stays available.

**Missing in it:** heartbeats, TLS, SASL `EXTERNAL`, `connection.blocked`, a close from the broker, a consumer cancelled by the broker,
`update-secret` for OAuth 2 tokens, reconnect and its new channel. What it saves is short-lived; the effect on CPU is not measured.

**It pays only for small messages.** Of what the prototype allocates in groups of 16, the client is 38% at 512 B but 4% at 8 KiB (757 of
17,358 B), where decoding is 95% (calculated from [section 9](#9-evidence-and-limits)). The outbox is tuned for 4 to 8 KiB. So M6 waits until a quiet
host shows a gain in rate or p99 at that size, or the owner names small messages as a goal (proposed).

**Kafka and NATS (M7).** The batch stays the same. Only the settlement differs (proposed):

| | RabbitMQ | NATS JetStream | Kafka |
|---|---|---|---|
| Group | What waits, up to 16 | One pull fetch | One poll for one partition, in order |
| Success | Acknowledge after the commit | `Ack` after the commit | Commit the offset after the database commit |
| Bad message | Reject with requeue; the broker counts | `Nak` with a delay; the receiver reads the delivery number and writes the dead letter as for Kafka, then `Term`. The server has no dead-letter queue: at `MaxDeliver` it only stops | No return for one message. A **transaction of its own** writes the marker of the failed message and one outbox row for the retry or dead-letter topic; if the marker exists, no row. Not in the batch of the group, which that message has left. Then the offset moves on. A key that needs order blocks its partition instead. |
| Database away | Nack; the broker delays | Keep the group, send `InProgress`, fetch nothing: a `Nak` would use up `MaxDeliver` | Pause the partition and seek back |
| Long handlers | Consumer timeout of the broker | `AckWait` longer than a group, or `InProgress` | `max.poll.interval.ms` longer than a group |
| Duplicates | Marker | Marker; the stream's `Msg-Id` window covers only the sending side | Marker; offsets alone miss a second send of the outbox |

## 7. The way from today's code

Two new packages, `Princz.Messaging` (handlers, runtime, schedule, sagas, tests) and `Princz.Messaging.RabbitMq`. The core knows
no broker, because the harness
in memory is a second transport from the beginning. **The outbox packages stay usable alone and never refer to the new ones.**
Steps can be merged one by one; until M2 is
complete the packages are previews.

| Step | Content | Changes in the present code | Done when |
|---|---|---|---|
| **M1a**, built | The parts of the present packages, internal until M1b uses them | **Persistence.Npgsql:** `NpgsqlRecordedBatch` sends markers without `ON CONFLICT`, recorded statements and events in one round trip, and takes a failed or processed message out; the public `NpgsqlOutage.IsDatabaseAway` replaces the copies in the guide, the README and the samples. **Core:** `OutboxWireFormats.Named` takes the message name, the exchange and the type id from `[Message]`. **Inbox metrics:** `InboxProcessor.CountRecordedGroup`. | Their own tests; `OutboxDispatcherAllocationTests` unchanged |
| **M1b**, begun: group processing and `AddMessaging` (`Princz.Messaging`), the receiver and `UseRabbitMq` (`Princz.Messaging.RabbitMq`) are built, not published yet | Handlers, conventions, recorded batch, `IHandleInTransaction<T>`, failure rules, clean stop, reconnect, `HandlerTest`. `IHandleInTransaction<T>`, EF Core, `HandlerTest`, activities and compressed messages are built. Still missing: packages. | `InternalsVisibleTo` for the new packages, `[Message]` public, and `Directory.Build.targets` and `ci/pack-release.sh` also for `Princz.Messaging*` | The tests and gates of section 8 for M1 (M1a and M1b). |
| **M0**, later | Repair the guide's clean stop as in [section 5](#5-when-something-fails) | `docs/guide.md`, `ConsumerOutageTests.cs` | More clean stops than the delivery limit, and no dead letter |
| **M2**, begun: `Send`, `Faulted<T>` and filters are built | Send, `Faulted<T>`, filters, order by key, group handlers, harness in memory, MassTransit guide | `OutboxMetadata` version 3, `OutboxDispatcher`, the isolating publisher | Both directions of a move under load without a lost or doubled effect |
| **M3**, begun: scheduling, cancelling and the move are built, also for handlers | Schedule, recurring messages. Still missing: recurring messages. | One table in `outbox.sql` and a migration | 100,000 messages due in one second do not break the latency limits of normal traffic |
| **M4** | Sagas | One table for each saga type | No deadlock and no lost message with 1,000 sagas and with one hot one |
| **M5** | Request and reply | none | Timeout, reconnect, late and doubled reply |
| **M6** | Own receiver | none | The same tests as M1, broken frames, at most 50 B for each delivery, the allocation gate of section 8 |
| **M7** | Kafka and NATS receivers, base types | none | The failure tests of M1 for each broker |

**Order.** M1a and M1b first. M0 comes after them (decided on 2026-12-30); until then a consumer that follows the guide's groups loses
one delivery attempt of every unacknowledged message at each clean stop. M3 before M4, because sagas need timeouts. M6 follows M2. The measured session of the
outbox, step 8 and release 0.3.0 do not wait for this work, and it does not wait for them.

**What needs care in the present code:** the new packages use internals of the outbox packages. That is safe only because sibling
packages depend on each other's exact version
(`Directory.Build.targets`, which today knows only names that begin with `Princz.Outbox`). A recorded batch must read the schema of step 5.7, wake the dispatcher only after success and keep
the check that ids are time-ordered.

**What M1b must respect in M1a.** Each recorded statement is its own command object until the group ends, so the pool of statements
gives out a free object and not the one that waits in the group. A command that moved to another connection drops its prepared statement
and has its lists measured again; the batch does both. An acknowledgement carries the generation of its channel beside the delivery tag.
Nothing between the commit and the acknowledgement may throw because of a metric or a log.

**Names and numbers are permanent.** The type id is stored in every outbox row. All processes that write to or dispatch from one outbox
register the same contracts with the same ids, the dispatcher first when a contract is new. An id or a name that was used once is
never given to another message. A test registers them in two orders with a registry each and gets the same ids (built).

**The registration** (built). `AddMessaging` collects the calls and registers at its end, so their order does not matter.

- **Queue:** `<service>.<handler class>`, both in kebab case. The service is `ForService(…)` or else the application name of the host. A
  renamed class keeps its queue and its number with `[Handler(Queue = "…", ConsumerId = …)]`.
- **What fails the start:** no database or broker, a message without `[Message]`, two handlers with one number or one queue, a service that a
  handler needs and the host lacks, a data source that does not name failed commands, a refused password, a broker before 4.3, a queue with
  other arguments, a queue name that is too long, begins with `amq.` or is that of another handler's dead letters. A broker that is only away
  does not: the receivers connect later, as the publisher does.
- **Two steps (built):** every queue is connected and declared before the first is received from, so a refused queue is found before a handler
  runs. A start that still fails cancels the running handlers, waits up to 5 s for them, gives their messages back uncounted and throws the
  first error. While the broker is away the host runs and all its queues wait together. A broker that refuses later, by a login, a permission or
  other arguments, is one error in the log and an unhealthy check, and that is not tried again until the host is started again. A limit of
  connections is no refusal, because a deployment reaches it for a moment.
- **Pool (built):** that of a connection string ends with the host. One that the application passed, or registered itself, stays its own.
  The start warns when it has fewer connections than the handlers and the dispatcher can use at the same time.
- **Prepared statements (built):** a connection string gets `Max Auto Prepare=50` and `Auto Prepare Min Usages=2` unless it says otherwise. A warm
  group then sends no Parse message. Write `Max Auto Prepare=0` for a PgBouncer in transaction mode that cannot keep prepared statements. A
  data source that the application passed keeps its settings; the start writes one line when it prepares nothing.
- **Keys (built):** a registration of a handler with a key is for whoever asks with that key. The receivers use the one without, and add it
  when it is missing.
- **Scope:** a handler is one instance only when each constructor argument is registered as a singleton. A transient service counts as
  one that needs a scope, because it can hold a `DbContext`. The new scope for a second run matters for `ExecuteOne`: EF Core would answer
  the new read from the rows that it already tracks.
- **Included:** the dispatcher, the cleanup of outbox and inbox, and the exchanges of all messages that the host can send. An event
  without any queue is tried again and then a dead letter of the outbox, not dropped as in MassTransit; `AllowNoSubscribers` changes that.
- **Connections:** one for each handler and one for the dispatcher. Sharing one between queues is open.

### Performance work in each step

The [performance guide](../performance/messaging-performance-guide-2026-12-31.md) has the findings, the changes, the measurements and the
rule that decides each item. Built from this table are MSG-1, FIX-1 to FIX-6, GC-1 and GC-2.

| Step | Performance work | Decision of the owner |
|---|---|---|
| **M1b**, before the registration is merged | The age of an unknown name from the AMQP timestamp and not from the id (FIX-1); a failed start that ends (FIX-2); one database for handlers and dispatcher (FIX-3); ownership of the pool and the check of handlers (FIX-4). All built | |
| **M1b**, before the packages are published | Old messages leave memory at a reconnect (FIX-5, built). A handler that does not return is ended and counted (FIX-6, built). A scope ends when a handler throws (MSG-1, built). Short consumer tag (RMQ-1), a bound for the pool of statements (GC-2), tight allocation limits and counted round trips in CI (MEA-3, MEA-4), prepared statements by default (DB-1), wake one worker (RMQ-2), a bound for the bytes that a receiver holds (GC-1, built), the pool against the handlers (DB-2). With the open features: a pooled `DbContext` (DB-3), the last insert with the commit (DB-4), one activity for each group (MSG-5) | DB-1, DB-2, DB-3, MSG-5; the leaders of the queues (RMQ-3) and one bad queue (OUT-3) |
| **M2** | The destination from the row and not from the type (OUT-2, built); a key at most once in a group (MSG-3); filters (built) and group handlers without a cost when unused (MSG-10) | Order after a failure and over instances (RMQ-9); a change to the default queue argument must be decided before the first release |
| **M3** | A paced move of due rows, or 100,000 of them hold up normal traffic for seconds (OUT-1); the table and its ids (PG-4) | |
| **M4** | HOT updates, the state outside the row and one lock order (PG-5) | |
| **M6** | The own receiver in five stages (RMQ-4), only after a gain at 4 to 8 KiB is shown | Whether to carry an implementation of AMQP |
| **M7** | A failed Kafka message moves on together with its marker, which corrects the table in section 6 (KFK-1); one lane for each partition (KFK-2); NATS spends no delivery on an outage (NAT-1) | What happens to the key of a failed Kafka message |
| **The harness**, beside the steps | Server GC and a failing control in the comparison (MEA-1, MEA-9), then the arms of this library (MEA-2) | |

### Open points of the later steps

**M2 filters.** Compose once. A continuation may run at most once; a repeated invocation fails the message. A caught inner handler exception still fails the message and discards its recording. Define a deliberate suppression of the handler as a separate observable outcome before implementing it. A filter's work after the handler is still before the commit. Built: `Skip(reason)` is that outcome, committed with the marker and counted in `inbox.messages_skipped`; the first error is thrown again at each step, so no filter hides it. Not built: a filter for one handler, filters in `HandlerTest`.

**M2 ordering.** Count queued key-lane deliveries against prefetch and the receiver's byte limit. Bound waiting work, define the outcome when a hot key fills the prefetch, return carried messages at stop, and release lost-session bodies before reconnect. Evaluate extracting a key from an existing application header or a single deserialization; a new metadata version needs a dispatcher-first rollout. Local key ordering cannot guarantee order across replicas or after a failure.

**M2 group handlers.** Keep a reusable group view owned by its handler until it finishes, including a handler left behind by its timeout. Identify the originating message of an event so correlation and trace remain correct. If a failed group is retried one message at a time, external calls may repeat; the inbox covers durable database effects. Provide individual failure attribution where possible.

**M2 harness.** First simulate the broker around the actual processor and disposable PostgreSQL. Run shared settlement tests against this and the real RabbitMQ receiver. HandlerTest remains the fast recording-only test.

**M3 recurrence.** Start with fixed intervals. Choose misfire/catch-up semantics and durable unique occurrence identity. Define which version owns a registration during rolling deployment, and how a removed schedule is explicitly retired, before implementing the recurring generator.

**M5 request/reply.** Refuse awaiting a request in a handler whose outgoing messages are committed only after its return. The request would otherwise wait for itself. An explicitly nontransactional request has a separate side-effect contract.

| Step | To decide before it is built |
|---|---|
| M2 | `Faulted<T>` commits once for each dead letter. One insert for all faults of a group is possible when many at once matter |
| M3 | The id of one occurrence of a recurring message, so that two hosts create it once |
| M3, M4 | LZ4 for a new table is set as for the outbox's `content` (`OutboxSchema`): not at all on a server built without it, instead of a `CREATE TABLE` that fails there |
| M4 | One lock order for markers and saga rows; a purge must not remove the row of a completed saga before its last marker |
| M5 | A reply that is lost after the commit |
| M7 | NATS: whether `MaxDeliver` is without a limit. Kafka: the id of a retry has the layout of `Faulted<T>` above, with the attempt in the hash; the offset is committed explicitly at first (KFK-2) |

### Moving a service

**The rule: the same consumer number in the same inbox table.** Then the old and the new consumer can run at once, and the marker
lets one of them do the work. The number
is `InboxConsumerId.Of(handlerType)`, as for the guide's consumers and the Wolverine handler inbox, so a handler that moves from
there keeps its markers without a setting (proposed; the earlier text took the names of handler and message). A renamed class sets
its old number with `[Handler(ConsumerId = 101)]` or `InboxConsumerId.Name`. A start with two handlers under one number fails.

| From | Way |
|---|---|
| The guide's loop | Same queue. Start the new host, let it accept the old and the new message name, stop the loop. Then send the new name. |
| A MassTransit consumer | First [phases 2 and 3 of the switch guide](../switch-from-masstransit.md). Then bind a new queue beside the old one, start the new host with the same number, unbind the old queue, let it run empty. Back is the same in reverse. |
| A MassTransit producer that cannot change | A reader for its envelope, in M2 |

A trial moved 1,000 messages between two queues while they were being sent: 1,000 effects
([archive](../archive/2026-12-30-rabbitmq-inbox-host.md#6-moving-a-running-service-to-the-host)).
A MassTransit endpoint as one of the two sides was not tried.

## 8. Tests and gates

**Tests of M1,** each on the committed rows: the process is killed before the batch, during it and before the acknowledgement; the
commit succeeds and reports an error; PostgreSQL
stops for 10 s; the channel alone is closed; the consumer is cancelled; more clean stops than the delivery limit; an old and a new
instance with a message that only one knows; duplicates in
a group, between groups and between hosts; a handler that throws and a statement that fails; a marker held by a transaction that
does not end; an error that names no statement; recovery after a 60 s database outage, measured to the last business commit.

**Gates (proposed),** written before the runs and applied literally. Times count only from quiet Linux or the tuned WSL2, by
[section 9.1 of version 2](2026-12-29-design-v2.md#9-proof-measurements-and-comparison). Allocations count from any host.

| Gate | Limit |
|---|---|
| Allocated by the runtime for each message, without the decoded message, 512 B, one insert and one event | RabbitMQ.Client: 1,300 B in groups of 16, 2,400 B alone. Own receiver: 500 B and 1,600 B. An allocation test in CI. **Met with RabbitMQ.Client** (run, medians of three): Npgsql 10.0.3 849 B and 2,028 B, Npgsql 11.0.0 875 B and 1,988 B. One target serves both versions. Measured with a singleton handler and **without a listener** for activities; proposed: the gate stays defined that way, a listener's cost is reported beside it, and without one tracing may add at most 16 B. A scoped handler alone comes to about 2,364 B (calculated), so measure it before more is added. |
| Rate against the guide's loop with the same group size | Not lower than 95%, and with 1 ms more to the database higher at groups of 1 |
| Rate and CPU against MassTransit and Wolverine, tuned, one message at a time and at full load | C20 and C21, in the harness of step 7 with one more arm |
| Sparse and steady traffic, 10 and 500 per second, sent at a fixed rate and measured from sending to the business commit, so that a slow consumer cannot hide its worst waits | Both limits of 100 ms at p99 in every run |
| 1% bad messages | At least 80% of the healthy rate |
| 10 minutes of overload | Memory inside a limit set before; recovery measured to the last business commit |
| A service without the new packages | No change: `OutboxDispatcherAllocationTests` |
| Round trips for each message, counted as `Sync` messages of the client, not timed (the session reset of the pool can also answer separately) | `IHandle<T>`: 1 for each group. `IHandleInTransaction<T>`: exactly 3 for the warm path with one handler insert and zero, one or three events, including the handler insert. Additional handler statements can add round trips. Counts are results on any host. |
| GC at full load, Server GC with its default adaptation and Workstation GC, reported beside the bytes | Below 3 % of the time in GC pauses; bytes promoted from generation 0 do not grow over 10 minutes |

A missed rule proves no absence of a gain. A new attempt needs a new rule, written down before its run, and the owner decides
whether to make one.

## 9. Evidence and limits

**Run on 2026-12-30** with .NET 10, Npgsql 10.0.3, PostgreSQL 17, RabbitMQ 4.4, a quorum queue, durable commits and eight workers,
on WSL2. Medians of three rounds in rotating order;
the rows of the own receiver and the 8 KiB rows are two rounds.

| Arm | B/message, 512 B | B/message, 8 KiB | Messages/s | Messages/s, database 1 ms further away |
|---|---:|---:|---:|---:|
| Receive and acknowledge only, RabbitMQ.Client | 761 | 757 | | |
| The same and decode | 1,793 | 17,163 | | |
| MassTransit, groups of 1 | 18,546 | 49,324 | 2,350 | 1,457 |
| Guide's loop, groups of 1 | 10,472 | | 2,351 | 888 |
| Prototype, groups of 1 | 3,106 | | 2,450 | 2,148 |
| Guide's loop, groups of 16 | 3,239 | 18,807 | 13,912 | 10,941 |
| Prototype, groups of 16 | 2,019 | 17,358 | 15,567 | 13,673 |
| Receive and acknowledge only, own receiver | 7 | | | |
| Prototype with own receiver, groups of 1 | 2,344 | | | |
| Prototype with own receiver, groups of 16 | 1,252 | | | |

**How to read it:**

- **The rates are leads, not results.** Single rounds fell to less than half, for example 409 for the loop at 1 ms. The machine
  had no preflight file. The distance shows it too: with 8 workers, 1 ms more should add about 3 ms to a group of the loop, MassTransit alike, and
  1 ms to one of the prototype. At groups of 1 the rates give 5.6, 2.1 and 0.5 ms (calculated).
- With a database on the same machine the sync of the commit decides, so all arms with groups of 1 are equally fast. One round
  trip shows with distance.
- The MassTransit row uses this library's inbox and one message at a time. MassTransit's own inbox, outbox and batch consumers
  were not measured, nor was Wolverine.
- The prototype has no logs, metrics, activities, scopes or reconnect. The library will need more; the gates leave room for it.
- Not measured: EF Core. Not tried: sagas, schedule, requests, a killed process and a database outage on the new path. All
  figures above are for handlers that write without reading.
- The prototype in the repository still claims first after a duplicate and runs handlers again. The loop of section 4 and the rule for
  `ExecuteOne` ran in a changed copy that is not in the repository, in single short runs; the `ExecuteOne` runs were made twice for each
  group size. The copy took about 90 B more for each message in groups of 16. It was not tuned.

## 10. Choices made here

| Choice | Instead of | Reason |
|---|---|---|
| Explicit interfaces for handlers | One interface with a transaction that opens when needed | The start knows which path a queue takes, and a duplicate never has to interrupt a running handler |
| Groups of 16 by default for `IHandle<T>` | 1, as in the guide | A bad message no longer makes its neighbours repeat one by one. Set 1 for a handler that calls other systems. |
| `[Message("name")]` is required | The name of the class, as MassTransit does | Renaming a class would lose messages. A missing name fails at the start. |
| The type id in the outbox row is a hash of the message name, unless the type has an id already | A number for each type, as the outbox asks for | Nothing to number by hand, and every process computes the same id. Two names with one hash, and one name on two types, fail at the start. |
| Handlers are found by reflection at the start | A source generator | The cost for each message is the same. A generator can follow for native AOT. |
| Saga classes with plain methods | A state machine language | Less to learn, nothing to interpret at run time |
| `Princz.Messaging` | `Princz.Outbox.Inbox.RabbitMq` of the last draft | It is a messaging library now |
| Replay the recording after a failure | Run the handlers again | A failure that names its message, and a duplicate, make no other handler run again, and nothing is decoded twice. The three exceptions are in [section 4](#4-the-hot-path): an error that names no statement, a recording that Npgsql cannot use again, and a failed `ExecuteOne`. |
| An unknown name goes back uncounted for a day | Count each attempt; or never count | Counting loses healthy messages in every deployment with more old instances than new ones. Never counting keeps a mistyped name in the queue for ever. |
| `InboxConsumerId.Of(handlerType)` | The names of handler and message | A move from the guide's loop or the Wolverine handler inbox keeps its markers |
