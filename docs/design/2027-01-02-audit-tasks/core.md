# Core messaging functions: comparison and designs

Marks: READ = seen in code or at a URL, MEASURED = a figure of the plan or a prototype record, REASONED = derived, not run.
Main = 7da34c95. Wolverine = main 832ded6e, 2027-01-01 (package version in the tree 7.4.3, docs describe 7.5; latest stable 7.4.4).
MassTransit = tag v8.5.5 source; v9 only from its public change log (source closed). Nothing here was built or run.

## 1. Feature table

| Feature | Users | Princz today | MassTransit 8/9 | Wolverine 7 | Plan | Verdict |
|---|---|---|---|---|---|---|
| Sagas | many | none | state machine, EF/Dapper/Mongo... repositories | `Saga` class, JSON table per type | Milestone D, no contract yet | CORE-1 |
| Pause when a dependency is away | many | only for PostgreSQL outages (`GroupProcessor.GoBack`, `PauseAsync` 1 s) | kill switch (100 messages, 10 %, 1 min), circuit breaker | `AndPauseProcessing`, `CircuitBreaker` | none | CORE-2 |
| Headers and correlation id in the handler | most | `MessageContext` has `MessageId` only | `ConsumeContext.Headers/CorrelationId/...` | `Envelope` argument | none | CORE-3 |
| Request/response | many | none (README: not for it) | `IRequestClient<T>` | `InvokeAsync<T>` | Milestone E | CORE-4 |
| Recurring messages | many | none; one-off schedule and cancel exist | Quartz/Hangfire, job consumers | `Schedules.ScheduleRecurring` (6.34+) | Milestone C | CORE-5 |
| Redelivery after minutes/hours | many | broker retry 1..30 s, limit 5, then dead letter | `UseDelayedRedelivery` (plugin, or queue-based from 9.x) | `ScheduleRetry` | none (§4.3 covers only the short level) | CORE-6 |
| Dead letters: look, count, replay | most in operations | outbox dead letters: yes (`IOutboxStore`); handler queues: shovel only | error queue; 9.2 dashboard (preview) | `IDeadLetters`, groups, replay history | none | CORE-7 |
| Expiry, priority | some | none | `TimeToLive`, priority | `DeliverWithin`, priority | older gap G5 | CORE-8 |
| Batch | some | recording handlers are grouped already; whole-group handler designed | `Batch<T>` | `BatchMessagesOf<T>` | B3, design 2027-01-02 | covered |
| Order per key | some | designed (`IHandleByKey`) | partitioner | partitioning, global partitions | B2, design 2027-01-02 | covered |
| Cancel a scheduled message | some | by id, one-off | token | id, group, type, window, saga | exists | enough; sagas keep the id |
| In-memory transport | tests | none | yes | local queues | B4 (real PostgreSQL, no broker) | covered |
| MassTransit envelope, reading | migration | writes it, cannot read it | own format | `UseMassTransitInterop` | §7 "in M2", B5 | covered; raise it |
| Versions of a message | some | two names on one class (`IHandle<V1>, IHandle<V2>`) | several types in an envelope | `IForwardsTo` | - | enough |
| Tenants | few | filter | filter, MultiBus | tenant id, tenant databases | - | CORE-3 gives the header; rest rejected |
| Claim check | few | none; Zstd exists | MessageData | `[Blob]` | - | rejected now |
| Several buses | few | second `AddMessaging` throws | MultiBus | named brokers | - | rejected |
| Rate limit | few | filter + `System.Threading.RateLimiting` | `UseRateLimit` (per process) | shared limit | - | guide page |
| Routing slips, job consumers, mediator | few | none | yes | partly | rejected in §3 | rejected |

## 2. Round trips per message (RT), sagas

Counted from source (READ for the calls, REASONED for the sum; BEGIN travels with the first command in Npgsql; savepoints not counted).

| | What is sent | RT for 1 | RT for 16 | Commits for 16 |
|---|---|---|---|---|
| MassTransit 8 saga, no outbox | SELECT FOR UPDATE, SaveChanges, COMMIT; +1 insert for a new saga | 3 to 4 | 48 to 64 | 16 |
| MassTransit 8 saga + EF consumer outbox, one event | 4 transactions: insert inbox (3); lock, update, load saga, save saga, SetConsumed, commit (6); lock, update, load outbox, SetDelivered, commit (5); lock, update, delete, commit (4) | 18 | 288 | 64 |
| Wolverine 7.4.4 durable inbox | load, save, COMMIT, mark handled (separate write; grouping of marks not checked); plus the inbox insert (can be batched) | up to 4 + inbox | up to 64 + inbox | up to 32 + inbox |
| Wolverine 7.5 (docs, not released) | load, save + mark in one batch, COMMIT | 3 + inbox | 48 + inbox | 16 + inbox |
| CORE-1 | claim + lock + read; write + events + COMMIT | 2 | 2 | 1 |

Sources: mt `EntityFrameworkOutboxContextFactory.cs`, `DbContextOutboxConsumeContext.cs`, `Middleware/OutboxMessagePipe.cs`; wolv `DatabaseSagaStorage.cs`, `DatabaseSagaSchema.cs`, `docs/guide/durability/sagas.md` ("Before 7.5 the mark was a separate write after the commit").

## 3. CORE-1 Sagas

### What the user writes

```csharp
public sealed class OrderState
{
    public decimal Total { get; set; }
    public bool Paid { get; set; }
    public Guid PaymentTimeout { get; set; }
}

public sealed class OrderSaga :
    IStartedBy<OrderPlaced, OrderState>,
    IContinuedBy<PaymentTaken, OrderState>,
    IContinuedBy<PaymentLate, OrderState>
{
    public static Guid KeyOf(OrderPlaced m) => m.OrderId;
    public static Guid KeyOf(PaymentTaken m) => m.OrderId;
    public static Guid KeyOf(PaymentLate m) => m.OrderId;

    public static void Handle(OrderPlaced m, OrderState s, SagaContext c)
    {
        s.Total = m.Total;
        c.Send(new TakePayment(m.OrderId, m.Total), "billing.take-payment");
        s.PaymentTimeout = c.Schedule(new PaymentLate(m.OrderId), c.Now.AddMinutes(30));
    }

    public static void Handle(PaymentTaken m, OrderState s, SagaContext c)
    {
        c.CancelScheduled(s.PaymentTimeout);
        c.Publish(new OrderPaid(m.OrderId));
        c.Complete();
    }

    public static void Handle(PaymentLate m, OrderState s, SagaContext c)
    {
        if (c.MessageId != s.PaymentTimeout) return;      // an older timeout that was already on its way
        c.Send(new CancelOrder(m.OrderId), "orders.cancel-order");   // compensation is an ordinary message
        c.Complete();
    }
}

services.AddMessaging(m => m.UseNpgsql().UseRabbitMq(...).AddHandlers(typeof(OrderSaga).Assembly));
modelBuilder.AddSaga<OrderSaga>();                       // the table, through the service's own migrations
```

`IContinuedBy<TMessage, TState> { static abstract Guid KeyOf(TMessage m); static abstract void Handle(TMessage m, TState s, SagaContext c); }`;
`IStartedBy` derives from it. Static and synchronous on purpose: no instance, no scope, no I/O while row locks are held, a test is one call.
A saga that must read or call something sends a command to an ordinary handler. One queue per saga: `<service>.order-saga`, as for handlers.

### Table

```sql
CREATE TABLE outbox.order_saga (
    id           uuid PRIMARY KEY,
    version      integer NOT NULL DEFAULT 1,
    state        jsonb COMPRESSION lz4,      -- NULL once completed
    completed_at timestamptz
) WITH (fillfactor = 90);
CREATE INDEX order_saga_completed ON outbox.order_saga (completed_at) WHERE completed_at IS NOT NULL;
```
Fillfactor is decided by the plan's measurement (100/90/80/70, highest with at least 90 % HOT at 1 KiB).

### One group, two round trips

```sql
-- RT 1
BEGIN;
INSERT INTO outbox.inbox_messages (message_id, consumer_id) SELECT unnest($1::uuid[]), $2   -- $1 sorted
  ON CONFLICT DO NOTHING RETURNING message_id;                                              -- not returned = duplicate
SELECT id, state, completed_at FROM outbox.order_saga WHERE id = ANY($3) ORDER BY id FOR NO KEY UPDATE;
-- handlers run here, in the order of arrival, several messages on one state object
-- RT 2
INSERT INTO outbox.order_saga (id, state) VALUES ($1, $2);                                  -- new sagas, sorted by id, one command each
UPDATE outbox.order_saga SET state=$2, version=version+1, completed_at=$3 WHERE id=$1;      -- one per changed saga
-- recorded schedule inserts, schedule cancels, outbox insert (existing NpgsqlRecordedBatch)
COMMIT;                                                                                      -- NpgsqlCheckedCommit
```

Lock order: markers sorted, then existing sagas sorted, then new sagas sorted. Inserts of new sagas happen only in RT 2, when nothing else is
waited for, and in one order, so there is no cycle (REASONED; the test below must prove it).
Why not insert empty rows in RT 1: an insert pass and a lock pass can meet another group in the opposite order, and each start would make a dead tuple.

### Rules and failures

| Case | Outcome |
|---|---|
| Duplicate message | marker not returned: acknowledge, state not touched |
| Starter, no row | new state, insert |
| Starter, row exists | continues with that state (two possible starters are allowed) |
| Two hosts start one saga at once | the second insert gets 23505 on the saga key: roll back, run the group again; existing repeat limit |
| Continuation, no row (out of order) | its marker must not stay: RT 2 deletes it (`DELETE ... WHERE message_id = ANY($1)`, same batch, no extra RT); the message is rejected, the attempt counts, broker delay 1..30 s; after the limit dead letter. `[MissingSaga(Acknowledge)]` opts out |
| Message for a completed saga | marker, acknowledge, counter `saga.late`. It never starts again while the row exists |
| A handler throws | roll back, run the group without that message; then it fails alone and counts. Handlers are pure, so a second run is harmless |
| Process dies before COMMIT | nothing stored, broker sends again |
| Process dies after COMMIT, before the ack | marker found, acknowledged, no second transition |
| COMMIT answer lost | existing path: look for the markers; do not run a compensation because of it |
| Timeout was moved into the outbox before the cancel | it arrives; `c.MessageId != s.PaymentTimeout` or completed: ignored |
| Hot saga, several hosts | the second group waits on the row, at most lock_timeout, then goes back uncounted. No optimistic conflict storm |
| State class changed in a deployment | JSON tolerant reading: new properties nullable; removed ones are lost at the next write. Document it |
| Clean-up | rows with completed_at older than the inbox retention plus margin, in the existing cleanup service |

Zero-row updates are impossible while the row lock is held; check the row count anyway (one line) and treat 0 as a conflict.

### MassTransit mapping for the guide

`Initially(When(X))` = `IStartedBy`; `During(S, When(X))` = `IContinuedBy` with a check of the state; `Schedule/Unschedule` = `c.Schedule/CancelScheduled`;
`SetCompletedWhenFinalized` = `c.Complete()`; `OnMissingInstance(Discard)` = `[MissingSaga(Acknowledge)]`; `CorrelateBy(expression)` = not supported, put the id into the message.

## 4. CORE-4 Request/response

### What the user writes

```csharp
// the side that answers: a read, or a command that can run twice
public sealed class GetPriceHandler(NpgsqlDataSource db) : IAnswer<GetPrice, Price>
{
    public async ValueTask<Price> AnswerAsync(GetPrice m, CancellationToken ct) => ...;
}
// the side that asks
services.AddMessaging(m => m.UseNpgsql().UseRabbitMq(r => r.Asks("pricing.get-price")));
var price = await requests.AskAsync<GetPrice, Price>(new(sku), "pricing.get-price", TimeSpan.FromSeconds(2), ct);
```
Errors: `RequestTimeoutException`, `NoResponderException` (basic.return of a mandatory publish, at once instead of a timeout),
`RequestFailedException` (type name and message of the handler's error), `TooManyRequestsException` (pending map full, default 1,024).

### Flow

1. The asking host opens one channel, declares one server-named exclusive classic queue and consumes it with auto-ack.
   Not direct reply-to: RabbitMQ advises against it for hundreds of replies per second to one requester, because it has no buffer and drops
   (https://www.rabbitmq.com/docs/direct-reply-to). The responder only uses `reply_to`, so a later change costs nothing.
2. `AskAsync` puts one `Pending<TReply> : TaskCompletionSource<TReply>` (asynchronous continuations) into a bounded map, publishes straight to
   the queue (default exchange, mandatory, message id = request id, `reply_to`, `expiration` = the timeout). No outbox, no transaction.
3. The request queue is a durable classic queue and the messages are transient: no Raft append and no fsync for a message that dies in seconds.
4. The responder runs the handler without marker and without transaction, publishes the reply to the default exchange, then acknowledges.
   An exception is a reply at once; no retry, no dead letter.
5. One timer sweeps the pending map (100 ms), so a request makes no timer and no linked token source. The caller's token is registered only if it can be cancelled.

### Failures

| Case | Outcome |
|---|---|
| Responder dies before the reply | redelivered to another one, answered twice at most; the second reply finds no entry and is dropped |
| Request expired in the queue | the broker drops it; a received one past its time is acknowledged without running |
| Reply lost, or the asking host reconnects | the pending requests of the old channel fail at once with `RequestTimeoutException(connection lost)` |
| Late reply | id not in the map: dropped, counter. Ids are never reused |
| A recorded handler asks and waits | allowed, because the request is not part of its transaction; documented: it holds the message |
| A command must run once and answer | not in version 1. Version 2: `context.Respond(reply)` stores the reply bytes next to the marker, so a repeat is answered from the row |

Per call: RT to PostgreSQL 0 from the library, broker 2 publishes and 2 deliveries, 0 broker fsyncs.
MassTransit 8 makes per request, READ in `ClientRequestHandle.cs`: 4 TaskCompletionSources, 1 CancellationTokenSource, 1 Timer, a Dictionary, a List,
a pipe configurator and 2 connected handlers (reply and fault), before the send pipeline. Wolverine 7, READ in `ReplyListener.cs`: TaskCompletionSource, a
CancellationTokenSource with a timer, 2 registrations, a listener and a map entry; one classic durable auto-delete reply queue per node (`RabbitMqTransport.cs`).

## 5. CORE-5 Recurring messages

```csharp
services.AddMessaging(m => m.UseNpgsql().UseRabbitMq()
    .AddRecurring("close-day", every: TimeSpan.FromHours(1), due => new CloseDay(due)));
```
```sql
CREATE TABLE outbox.recurring_messages (
    name text PRIMARY KEY, version integer NOT NULL, every interval NOT NULL,
    next_due timestamptz NOT NULL, paused boolean NOT NULL DEFAULT false);

-- at start; only a higher version changes the interval, so old and new hosts do not overwrite each other
INSERT INTO outbox.recurring_messages (name, version, every, next_due) VALUES ($1,$2,$3,$4)
ON CONFLICT (name) DO UPDATE SET version=excluded.version, every=excluded.every, next_due=excluded.next_due
WHERE recurring_messages.version < excluded.version;

-- in the mover's transaction, after pg_try_advisory_xact_lock, only for names and versions that this host knows
SELECT name, next_due, every FROM outbox.recurring_messages
WHERE next_due <= statement_timestamp() AND NOT paused AND name = ANY($1) FOR UPDATE;
-- then, in one batch: the outbox insert, and
UPDATE outbox.recurring_messages SET next_due=$2 WHERE name=$1;
```
Missed occurrences: one message for the newest missed instant, then the next future one (coalesce). Instants are counted from a fixed UTC origin.
Message id: hash of (name, due), built like `GroupProcessor.FaultId`, with the time bits of the due instant.
`NextDue` gets `least(..., (SELECT min(next_due) ...))`, so an idle host sends no further statement.

| Case | Outcome |
|---|---|
| Two hosts at the same moment | advisory lock; the second sees the new next_due |
| Crash before COMMIT | neither message nor next_due |
| Table restored from a backup | the same id again; the inbox drops it |
| Old host holds the lock during a deployment | it skips names whose version it does not know; the new host does them in the next poll |
| Schedule removed from the code | the row stays and nobody knows the name: counted and logged; `PauseAsync`/`RemoveAsync` retire it |

Per occurrence: 2 statements inside a transaction that runs anyway, and no extra table write. Wolverine: an inbox row, a tracking write and a dedup row per
occurrence on the scheduled path, 5 s poll (`docs/guide/messaging/recurring.md`).

## 6. CORE-6 Second retry level

```csharp
[Handler(RedeliverAfter = ["00:05:00", "01:00:00", "06:00:00"])]   // after the five fast attempts, then dead letter
```
At the last counted attempt, before `EndMessageAsync` makes a dead letter:
1. Publish the same body and properties to the handler's own queue, default exchange, persistent, mandatory, with publisher confirm; headers
   `x-opt-delivery-time` = now + delay (Int64, Unix ms) and `x-princz-round` = n + 1. Same message id.
2. After the confirm: acknowledge the old delivery. Without a confirm: reject as now (spare delivery).

RabbitMQ 4.4 holds the message in the quorum queue itself: no plugin, no queue argument, replicated before the confirm
(https://www.rabbitmq.com/docs/quorum-queues, "Delayed Messages"). On 4.3 the start is refused with that reason.

| Case | Outcome |
|---|---|
| Crash between confirm and ack | two copies with one id; both fail or one succeeds and the marker removes the other |
| The round header in `FaultId` | must be part of the hash, or a fault of a later round hides behind the first |
| Process-killing message (spare delivery) | no redelivery by default: it goes to the dead letters as now |
| Many delayed messages | they count towards the queue length limit; document |

Healthy path: 0 RT, 0 B. MassTransit needs the delayed-exchange plugin or (9.x) its own delay queues; Wolverine writes the envelope back to PostgreSQL and polls.

## 7. CORE-2 Pause

```csharp
m.PauseOn<HttpRequestException>(e => e.StatusCode is null or >= HttpStatusCode.InternalServerError);
```
A matching failure: whole group rolled back, messages returned uncounted (`Settlement.Return`), the queue pauses 1, 2, 4 ... 30 s; after a pause one worker
tries one group; success opens the queue. Shared by the workers of one queue in one process (one object, one volatile tick). State in the health check and a gauge.
Prefetched messages stay in memory, no cancel of the consumer. A pause longer than the consumer timeout of the queue must still return deliveries: cap 30 s.

## 8. CORE-3 Headers

```csharp
public void Handle(OrderPlaced m, MessageContext c)
{
    Guid? correlation = c.CorrelationId;
    string? tenant = c.Header("tenant");       // UTF-8 decoded at the call, null when missing
}
```
The receiver keeps the reference to `properties.Headers` that the client made already (it keeps the `traceparent` array of it today).
Also on `TransactionContext` and `FilterContext`. `AddMessaging(m => m.ForwardHeaders("tenant"))` copies named headers to recorded events.

## 9. CORE-7 Dead letters

```csharp
var dead = services.GetRequiredService<IHandlerDeadLetters>();
long waiting = await dead.CountAsync("shipping.ship-order");
await foreach (var d in dead.PeekAsync("shipping.ship-order", 50)) ...          // id, name, attempts, died at, body
int sent = await dead.ReplayAsync("shipping.ship-order", 100, d => d.Type == "order-placed");
```
Replay: read with manual ack, publish to the handler queue with confirm and with the `x-death` header kept (so `IsReplayed` and the fault round stay right), then ack.
Crash in between: a copy more, same id, marker removes it. Not matching: kept unacknowledged and returned when the channel closes.
The dead-letter queue has no delivery limit (`x-delivery-limit` -1), so looking never loses a message. Order is not kept; document.

## 10. CORE-8 Expiry and priority

```csharp
c.Publish(new PriceTick(...), new() { ExpiresAfter = TimeSpan.FromSeconds(30), Priority = 9 });
```
Metadata version 4 (`expiresAt`, `priority`): an older dispatcher would send such a row late or unranked, so it must leave it alone; dispatchers first.
Dispatcher: expired row is deleted and counted, never sent. AMQP: `expiration` = rest of the time in ms, `priority`. Receiver: a passed `x-princz-expires-at` is
acknowledged before the handler. Quorum queues from 4.3 have 32 strict priorities without an argument, default 4, and returned messages lose theirs
(https://www.rabbitmq.com/docs/quorum-queues). A dead-letter exchange receives messages that expire in a queue: the handler queue has one, so expired messages
would become dead letters. Therefore set AMQP `expiration` only on queues without one, or count `reason=expired` apart; decide with the probe in the task.
