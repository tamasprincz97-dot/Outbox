# Switching a running service from MassTransit's outbox and inbox

This guide moves a service from MassTransit's own Entity Framework outbox and inbox to this library. The producer keeps
running. Each consumer endpoint has one planned pause. You can go back at every step.

It covers MassTransit 8 with `AddEntityFrameworkOutbox`, PostgreSQL and RabbitMQ. The statements and samples below are run by
`SwitchFromMassTransitGuideTests` against MassTransit 8.5.12, PostgreSQL 17 and RabbitMQ 4.4, on both table layouts.

- [Before you start](#before-you-start)
- [Phase 1: prepare](#phase-1-prepare)
- [Phase 2: switch the producer, one event type at a time](#phase-2-switch-the-producer-one-event-type-at-a-time)
- [Phase 3: switch the consumers, one endpoint at a time](#phase-3-switch-the-consumers-one-endpoint-at-a-time)
- [Phase 4: remove MassTransit's tables](#phase-4-remove-masstransits-tables)
- [The way back](#the-way-back)
- [Retention values](#retention-values)
- [Size of the inbox table](#size-of-the-inbox-table)
- [What this guide does not cover](#what-this-guide-does-not-cover)

## Before you start

### How the switch works

- **The producer goes first.** One setting decides for each event type which outbox stores the event. A transaction writes an
  event into one of the two, never into both. The outbox that stored the event also sends it. So no row is ever copied, and no row
  is ever in two outboxes.
- **The consumers follow, one endpoint at a time.** You stop the endpoint, copy MassTransit's duplicate marks into this
  library's inbox, and start the endpoint with the new inbox.
- **A producer can switch alone.** Its consumers do not change. They can stay on MassTransit's inbox for as long as you want.

### What an unchanged consumer is protected against

Read this before you switch a producer. Both outboxes deliver at least once, so a consumer can get a message twice.

- **A consumer without an inbox has no protection against a second copy.** That is so before the switch and after it.
- **MassTransit's inbox remembers a message for 30 minutes** by default (`DuplicateDetectionWindow`). Wolverine's inbox keeps a
  handled message for 5 minutes by default.
- **A copy can arrive later than that.** After a lost confirmation this library sends the event again. During a
  broker outage it waits, so the second copy can come as late as the outage ends. A dead letter can be sent again by hand after
  days.

What helps: move the consumer to this library's inbox (phase 3), give the effect a unique key in the business data, or raise the
window in the old inbox. `o.DuplicateDetectionWindow = TimeSpan.FromDays(16);` in `AddEntityFrameworkOutbox` does that in
MassTransit. Its table then grows with the window.

### Check your case

| Case | What to do |
|---|---|
| Two services share a database | Give each service [a schema of its own](guide.md#several-services-in-one-database) before phase 1. Two services must never share an inbox table. The SQL in this guide is written for the default schema: put your schema in place of `outbox.` in every statement. |
| A handler sends to an address that it calculates, answers with `RespondAsync`, or schedules a message | Leave the endpoint on MassTransit's outbox. The destination here is fixed for each type ([Check every message that leaves the handler](#check-every-message-that-leaves-the-handler)). |
| A message type implements `IOutboxEvent` and its producer is still MassTransit | [Check the two ids first](#message-types-with-ioutboxevent). The endpoint may have to wait. |
| The consumer gets many messages | [Calculate the size of the inbox table](#size-of-the-inbox-table) before phase 3. |
| The consumer uses the MassTransit inbox with another database than PostgreSQL | The import below does not fit. Such an endpoint can stay as it is. |
| The consumer writes its data without EF Core | Use `InboxConsumer<T>` with the Npgsql inbox in place of the filter in phase 3 ([Inbox transactions](guide.md#inbox-transactions)). The import is the same. |

## Phase 1: prepare

Nothing changes for your messages in this phase.

1. Add this library's tables to the service's database, beside MassTransit's tables: the script `outbox.sql` or
   `outbox-split.sql`, or a migration of your own context ([Durable processing](guide.md#durable-processing)). These two scripts are
   for the schema `outbox`; [another schema](guide.md#several-services-in-one-database) has a script of its own.
2. Let the context implement `IOutboxDbContext`, and call `AddOutboxEntities` in it. Keep `AddTransactionalOutboxEntities()`.
3. Give every event type a number with `MessageTypeHelper.Add` ([Register message types](guide.md#register-message-types)).
4. Register the writer, the dispatcher and the publisher:

```csharp
var formats = new OutboxWireFormats()
    .MassTransit<OrderPlaced>(m => m.Publish().NativeContent(hostAddress, "order-service"))
    .MassTransit<OrderShipped>(m => m.Publish().NativeContent(hostAddress, "order-service"));

services.AddOutboxWriter(o => o.Serializer = SystemTextJsonOutboxSerializer.CreateMassTransit());
services.AddDbContextFactory<ShopDbContext>((sp, o) => o.UseNpgsql(connectionString).UseOutbox(sp));
services.AddOutboxServices<ShopDbContext>();
services.AddOutboxWireFormats(formats);
services.AddRabbitMqOutboxPublisher(
    async (_, ct) => await new ConnectionFactory { Uri = broker }.CreateConnectionAsync(ct),
    o => o.WireFormats = formats);
services.AddOutboxProcessorBackgroundService();
services.AddOutboxCleanupService();
```

**Every type that this library will send needs its line in `formats`,** also a type that only a consumer publishes (`OrderShipped`
here). A type without a line goes out in this library's own form to the publisher's default exchange, and an unchanged consumer does
not get it. For a type that the code sends to a queue, write `SendToQueue("queue")` in place of `Publish()`.

`broker` is the AMQP address with its user. `hostAddress` is `rabbitmq://host/virtual-host` without a user: it goes into every
message. `CreateMassTransit()` and `NativeContent(...)` together write what an unchanged MassTransit consumer reads today
([MassTransit and Wolverine consumers](guide.md#masstransit-and-wolverine-consumers)). `Publish()` sends to the exchange that
MassTransit named after the type. That exchange must exist. A running MassTransit producer has declared it; for a type that
MassTransit never sent, declare it with `RabbitMqMassTransitTopology.DeclareAsync`. When the send side needs MassTransit's own
filters, use `AddMassTransitOutboxPublisher()` ([Choosing how to
publish](guide.md#choosing-how-to-publish-to-masstransit-consumers)).

One difference to know: MassTransit drops an event that no queue takes, without an error. This library reports it as failed and
makes it a dead letter after its retries. Call `MessageTypeHelper.AllowNoSubscribers<T>()` for a type that may have no reader
([Events that nobody reads yet](guide.md#events-that-nobody-reads-yet)).

**Checklist**

- [ ] The tables exist in the database of the service.
- [ ] Every event type has a number in every process that writes or sends it, and a line in `formats` in every process that sends
  it.
- [ ] The service runs with both outboxes registered, and still sends everything through MassTransit.
- [ ] The dispatcher starts without an error, and [monitoring](monitoring.md) shows its metrics.
- [ ] In a test system, a consumer has read one event of each type from this library.
- [ ] You know the longest delayed redelivery that your endpoints use.

**Recommended:** raise `DuplicateDetectionWindow` in MassTransit now, for example to a few days. The import in phase 3 can take
only the marks that MassTransit still has. With the default of 30 minutes, a copy of an older message runs again, as it would
without the switch.

## Phase 2: switch the producer, one event type at a time

### The switch in the code

Put one setting in front of the publish call. It is read once, when the process starts:

```csharp
// The message types that this library sends, by full class name. All others go through MassTransit.
public sealed class SwitchedTypes(IEnumerable<string> names)
{
    private readonly HashSet<string> _names = new(names, StringComparer.Ordinal);

    public bool Contains<T>() => _names.Contains(typeof(T).FullName!);
}
```

```csharp
services.AddSingleton(new SwitchedTypes(configuration.GetSection("SwitchedTypes").Get<string[]>() ?? []));
```

```csharp
public sealed class PlaceOrder(ShopDbContext db, SwitchedTypes switched, IOutbox outbox, IPublishEndpoint masstransit)
{
    public async Task HandleAsync(Order order, CancellationToken ct)
    {
        var message = new OrderPlaced(order.Id, order.Total);
        db.Orders.Add(order);
        if (switched.Contains<OrderPlaced>())
            outbox.For(db).Stage(message);            // this library's outbox
        else
            await masstransit.Publish(message, ct);   // MassTransit's bus outbox
        await db.SaveChangesAsync(ct);                // the order and the event, or neither
    }
}
```

Change only the calls of the producer here. A publish call inside a consumer belongs to phase 3.

### Switch one type

1. Deploy the code with an empty setting. Everything still goes through MassTransit.
2. Add one type to `SwitchedTypes`, with its namespace (`Shop.Contracts.OrderPlaced`), and restart the instances one after another.
   There is no pause. While old and new instances run side by side, each event is stored by one of them, in one outbox.
3. Keep MassTransit's bus and its outbox delivery running. They still send what they stored.
4. Watch the type for a while, then switch the next one.

Two dispatchers now send events of one type, so events from before and after the switch can arrive in another order.

What still waits:

```sql
-- What still waits in MassTransit's outbox.
SELECT count(*) FROM "OutboxMessage";

-- What still waits in this library's outbox, SingleTable.
SELECT (SELECT count(*) FROM outbox.outbox_messages
        WHERE processed_on_utc IS NULL AND failed_permanently_on_utc IS NULL AND next_retry_at IS NULL)
     + (SELECT count(*) FROM outbox.outbox_messages
        WHERE processed_on_utc IS NULL AND failed_permanently_on_utc IS NULL AND next_retry_at IS NOT NULL);

-- What still waits in this library's outbox, Split.
SELECT (SELECT count(*) FROM outbox.outbox_message_state
        WHERE processed_on_utc IS NULL AND failed_permanently_on_utc IS NULL AND next_retry_at IS NULL)
     + (SELECT count(*) FROM outbox.outbox_message_state
        WHERE processed_on_utc IS NULL AND failed_permanently_on_utc IS NULL AND next_retry_at IS NOT NULL);
```

The two counts for this library fit its two indexes. One count without `next_retry_at` would read the whole table.

The table names are the ones that MassTransit's Entity Framework package creates. Change them when your context maps other names or
a schema.

**Checklist for each type**

- [ ] The type is in `SwitchedTypes` in every instance.
- [ ] New events of the type appear in this library's outbox and are sent.
- [ ] Both dispatchers run.
- [ ] The metric `outbox.dead_letters` does not grow.
- [ ] The consumers have no new messages in their error queues.

## Phase 3: switch the consumers, one endpoint at a time

### Message types with `IOutboxEvent`

MassTransit's inbox marks the **message id of the envelope**, and after a redelivery the original one. This library's inbox takes
the same id for an ordinary message. For a type that implements `IOutboxEvent` it takes the **id in the body**. The two are equal
when this library sent the message. They differ when MassTransit sent it and the producer did not set `MessageId`. An imported mark
then does not match, and a second copy runs again. MassTransit's table does not hold the id in the body, so equal counts after the
import do not show this.

**Check it** in the consumer that runs today, and let it run through normal traffic:

```csharp
if (context.GetOriginalMessageId() != context.Message.OutboxMessageId)
```

Log or count these messages. If there are any, do one of these two things:

- switch the producer of that type to this library first (phase 2), or
- let the native producer set the id:

```csharp
var paid = new OrderPaid(orderId);
await masstransit.Publish(paid, c => c.MessageId = paid.OutboxMessageId, ct);
await db.SaveChangesAsync(ct);
```

Then **wait**. Messages from before that change still have two ids, and a copy of one can wait in several places. Move the endpoint
only when all of this is true, in this order:

1. Every instance of every producer of the type runs the change.
2. After that, MassTransit's outbox of each producer was empty once (the first statement of phase 2).
3. After that, the queue of the endpoint was empty once, unacknowledged messages included.
4. After that, the longest delayed redelivery of the endpoint has passed, and the queue was empty once more.
5. The error queue of the endpoint is empty, and nobody keeps old messages elsewhere to send them again.

An outage of the broker makes each of these steps longer: a fixed time alone is not enough. A copy that somebody sends again by hand
after that wait is not covered.

### Change the consumer

Take MassTransit's outbox off the endpoint (`UseEntityFrameworkOutbox`) and put `InboxFilter<T>` on the consumer. Both on one
context do not work: each opens a transaction, and every delivery fails.

```csharp
x.AddConsumer<ShipOrderConsumer>((context, c) =>
{
    c.Message<OrderPlaced>(m => m.UseFilter(new InboxFilter<OrderPlaced>(context, ShipOnPlaced)));
    c.Message<OrderPaid>(m => m.UseFilter(new InboxFilter<OrderPaid>(context, ShipOnPaid)));
});
```

- `ShipOnPlaced` and `ShipOnPaid` are [the numbers of the next section](#the-numbers-of-a-consumer).
- Register `AddInboxServicesOnSharedContext<ShopDbContext>()` and attach `UseOutbox(sp)` to the context
  ([A MassTransit filter](guide.md#a-masstransit-filter-instead-of-the-base-class)).
- **Change every publish and send call in the handler.** A native `context.Publish` is no longer part of the transaction: when the
  process stops after the commit, the message is lost and the redelivery is skipped.

  ```csharp
  outbox.For(db).Stage(new OrderShipped(context.Message.OrderId));   // was: await context.Publish(...)
  ```

- Keep retries on the endpoint, never on the consumer.
- A handler that opens its own transaction must stop doing that.

### Check every message that leaves the handler

`Stage` names no destination. The line of the type in `formats` (phase 1) decides where the message goes, and it is the same for
every message of the type. So make a list of what each handler publishes and sends before you change it:

- A type that is published gets `Publish()`. A type that always goes to one queue gets `SendToQueue("queue")`.
- An address that the code calculates, `RespondAsync` and scheduled messages have no equal here. Leave such an endpoint on
  MassTransit's outbox.
- In a test system, let an unchanged consumer read one message of each type that the changed handler stored.

### The numbers of a consumer

MassTransit keeps its marks under a GUID, made from the consumer class, **the message type** and **the queue name**. This library
keeps them under an integer. **Give each GUID an integer of its own,** so that a mark means the same on both sides:

```csharp
// One number for each consumer class, message type and queue. Never change a number, and never use one twice.
public const int ShipOnPlaced = 101;
public const int ShipOnPaid = 102;
```

The usual number of a class, `InboxConsumerId.Of(typeof(ShipOrderConsumer))`, is the same for all its message types and queues.
With it, the mark of one type or queue can hide a message of another that never ran. That happens when one class reads the same
event from two queues, handles one message under two types, or gets two messages with the same id. If the class stands on two
queues, set the filters where each queue is configured, in `e.ConfigureConsumer<ShipOrderConsumer>(context, c => ...)`, with
different numbers.

Print the GUIDs in the same setup as the running service, before you rename or move the class:

```csharp
var placed = JobMetadataCache<NativeShipOrderConsumer, OrderPlaced>.GenerateJobTypeId(queue);
var paid = JobMetadataCache<NativeShipOrderConsumer, OrderPaid>.GenerateJobTypeId(queue);
```

`NativeShipOrderConsumer` stands for the class as MassTransit runs it today. In your service it is probably the same class as the
new one. `JobMetadataCache` is in the namespace `MassTransit.JobService`. Compare the GUIDs with
`SELECT DISTINCT "ConsumerId" FROM "InboxState";`. Write the pairs of GUID and number down: the way back needs the same ones.

### The pause

Do steps 2 to 5 for each GUID of the endpoint, all in one pause. Rehearse it once with a copy of the production tables.

**1. Stop the endpoint in every instance.** Let the running deliveries end.

**2. Set the values** in psql, connected to the consumer's database: one GUID and its number.

```sql
\set ON_ERROR_STOP on
\set native '0b0f6a0e-6d0c-4d0b-9f57-2f5c1b7d1a11'
\set consumer '101'
```

**3. Count.** Do this at once after the stop. MassTransit's cleanup goes on in every host that still runs, and deletes marks that
are older than its window. After a long pause nothing may be left to import.

```sql
-- The marks of this consumer, by state.
SELECT count(*) FILTER (WHERE "Consumed" IS NOT NULL AND "Delivered" IS NOT NULL) AS finished,
       count(*) FILTER (WHERE "Consumed" IS NOT NULL AND "Delivered" IS NULL) AS owes_messages,
       count(*) FILTER (WHERE "Consumed" IS NULL) AS not_consumed
FROM "InboxState" WHERE "ConsumerId" = :'native'::uuid;
```

- `finished`: these marks are imported.
- `owes_messages`: the handler ran, but messages that it published are not sent yet. **This must be 0 before you go on.** Only a
  new delivery of the same message to the old consumer sends them. Start the old endpoint again and wait. If the message is in the
  error queue, move it back to the endpoint while the old consumer runs. A row whose message is gone needs a decision by
  hand: its messages are in `"OutboxMessage"` under `"InboxMessageId"`.
- `not_consumed`: the handler never succeeded. These rows are not imported, and the new consumer runs the message when it arrives
  again.

**4. Import** only the finished marks:

```sql
-- Import the marks.
INSERT INTO outbox.inbox_messages (message_id, consumer_id, processed_on_utc)
SELECT "MessageId", :'consumer'::integer, "Delivered"
FROM "InboxState"
WHERE "ConsumerId" = :'native'::uuid AND "Consumed" IS NOT NULL AND "Delivered" IS NOT NULL
ON CONFLICT (message_id, consumer_id) DO UPDATE SET processed_on_utc = excluded.processed_on_utc
WHERE inbox_messages.processed_on_utc < excluded.processed_on_utc;
```

You can run it again. A second run adds only what is missing. The `DO UPDATE` matters when you switch for the second time: a mark
from the first time may still be here with an older time, and the cleanup would delete it too early. The mark gets the time of
`"Delivered"`, from which MassTransit also counts its window. `"Consumed"` can be much older when the messages of a handler waited,
and the new cleanup would delete such a mark too early.

**5. Compare** before you start anything:

```sql
-- Compare. Both numbers must be equal.
SELECT count(*) AS finished, count(i.message_id) AS imported
FROM "InboxState" s
LEFT JOIN outbox.inbox_messages i ON i.message_id = s."MessageId" AND i.consumer_id = :'consumer'::integer
    AND i.processed_on_utc >= s."Delivered"
WHERE s."ConsumerId" = :'native'::uuid AND s."Consumed" IS NOT NULL AND s."Delivered" IS NOT NULL;
```

**6. Start the endpoint** with the new consumer.

If the count of `finished` in step 3 is far below what the endpoint handles of this message type in 30 minutes, find out why before
you start. A wrong GUID gives 0 and equal numbers in step 5.

**Checklist for each endpoint**

- [ ] No message type of the endpoint has two different ids, or every point of the wait is true.
- [ ] Every publish and send call in the handlers goes through `IOutbox`, and every type has its line in `formats`.
- [ ] Every GUID of the endpoint has a number of its own.
- [ ] `UseEntityFrameworkOutbox` is gone from this endpoint. Retries are on the endpoint.
- [ ] A host sends this library's outbox, if the handlers publish.
- [ ] A host runs `AddOutboxCleanupService()` for this database, with [the retention values](#retention-values).
- [ ] Every instance of the endpoint is stopped.
- [ ] `finished` is a number that you expect, and `owes_messages` is 0.
- [ ] The two numbers of step 5 are equal, for every GUID of the endpoint.
- [ ] After the start: the queue gets shorter, and the error queue stays empty.

## Phase 4: remove MassTransit's tables

Keep the tables as long as you may want to go back. Remove them only when all of this is true:

- [ ] Every event type and every endpoint of the service is switched.
- [ ] MassTransit's outbox is empty (the first statement of phase 2), and has stayed empty for a day.
- [ ] No row of `"InboxState"` is consumed and not delivered.
- [ ] You have decided that you will not go back.

Then remove `AddEntityFrameworkOutbox`, `AddTransactionalOutboxEntities()` and the setting, and drop the three tables in a
migration. The MassTransit bus itself stays: your consumers still run on it.

## The way back

### A producer

Take the type out of `SwitchedTypes` and restart the instances one after another. New events go through MassTransit again. **Keep
this library's dispatcher running** until its outbox is empty (phase 2 has the statement). It still sends what it stored. Handle
its dead letters too: only this library can send them again.

### A consumer endpoint

The pause is the same, in the other direction. MassTransit's cleanup deletes marks that are older than its window, so write back
only the younger ones. After the way back a message is protected only for that window.

The rule for types with `IOutboxEvent` holds here too. If a producer sends such a type with two different ids, the marks do not
match, and you need the same change and the same wait first.

1. Stop the endpoint in every instance.
2. For each GUID, set the values as in phase 3, and MassTransit's `DuplicateDetectionWindow`:

```sql
\set window '30 minutes'
```

3. Write the marks back:

```sql
-- Write the marks back.
INSERT INTO "InboxState" ("MessageId", "ConsumerId", "LockId", "Received", "ReceiveCount", "Consumed", "Delivered")
SELECT i.message_id, :'native'::uuid, gen_random_uuid(), i.processed_on_utc, 1, i.processed_on_utc, i.processed_on_utc
FROM outbox.inbox_messages i
WHERE i.consumer_id = :'consumer'::integer AND i.processed_on_utc > statement_timestamp() - :'window'::interval
ON CONFLICT ("MessageId", "ConsumerId") DO UPDATE
SET "Consumed" = excluded."Consumed", "Delivered" = excluded."Delivered"
WHERE "InboxState"."Consumed" IS NULL OR "InboxState"."Delivered" < excluded."Delivered";
```

The `DO UPDATE` matters: MassTransit keeps a row for a message whose handler failed. If the new
consumer handled that message later, the row must say so, or the old consumer runs it again. It can also still have an old mark of
the message, which its cleanup would delete at once.

4. Compare:

```sql
-- Compare. The number must be 0.
SELECT count(*) AS missing
FROM outbox.inbox_messages i
WHERE i.consumer_id = :'consumer'::integer AND i.processed_on_utc > statement_timestamp() - :'window'::interval
  AND NOT EXISTS (SELECT FROM "InboxState" s
                  WHERE s."MessageId" = i.message_id AND s."ConsumerId" = :'native'::uuid
                    AND s."Consumed" IS NOT NULL AND s."Delivered" >= i.processed_on_utc);
```

If `missing` stays above 0, MassTransit has a row that is consumed and not delivered. The statement leaves it alone, because it
still owes messages. Go on as for `owes_messages` in phase 3.

5. Start the endpoint with the old consumer. Keep this library's dispatcher running until the events of the new consumer are sent.

**Checklist**

- [ ] The old version of the consumer is ready, with the same class name and queue name as before. Another name gives another GUID.
- [ ] Every instance is stopped before the marks are written back.
- [ ] `missing` is 0 for every GUID of the endpoint.
- [ ] This library's dispatcher still runs.
- [ ] When you switch forward again, you do all of phase 3 again, the import included.

## Retention values

An inbox marker must live longer than any way in which its message can arrive again. Set the values in every service. The first
three columns belong to the producer, the last one to **every service that consumes**.

| Set | Published events | Dead letters | `ReplayWindow` | Inbox markers |
|---|---|---|---|---|
| Defaults of the library | 7 days | 30 days | 30 days | 32 days |
| Less disk space | 1 day | 14 days | 14 days | 16 days |

```csharp
services.Configure<OutboxOptions>(o =>
{
    o.ProcessedRetentionDuration = TimeSpan.FromDays(1);
    o.FailedRetentionDuration = TimeSpan.FromDays(14);   // ReplayWindow follows it
    o.InboxRetentionDuration = TimeSpan.FromDays(16);    // in every service that consumes
});
```

- The 2 days between the last two columns cover an outage, the retries and a delayed redelivery of up to 24 hours. A consumer that
  can stand still for longer, for example over a long weekend, needs a longer retention.
- The start checks the values of one process only. When producer and consumer are different services, compare them yourself.
- Imported marks count from the time at which MassTransit had handled the message and sent what its handler published.

## Size of the inbox table

What counts is the number of messages, added up over all consumers with an inbox in one database. A message that three consumers
handle counts three times. The figures are calculated: about 135 bytes for each marker with its indexes, and about 190 bytes with
random ids and dead rows.

| Messages per day | Per second, on average | 16 days | 32 days |
|---|---|---|---|
| 1 million | 12 | 2 to 3 GB | 4 to 6 GB |
| 10 million | 116 | 22 to 30 GB | 43 to 60 GB |
| 100 million | 1,157 | 216 to 300 GB | 432 to 600 GB |
| 173 million | 2,000 | 370 to 530 GB | 750 to 1,050 GB |

A consumer whose effect is safe to repeat, for example because of a unique business key, needs no inbox.

## What this guide does not cover

- **Sagas and batch consumers behind MassTransit's outbox.** Their marks were not tested here. Leave these endpoints on MassTransit.
- **Handlers whose messages have no fixed destination:** a calculated address, `RespondAsync`, scheduled messages.
- **MassTransit's MongoDB outbox and other databases than PostgreSQL.**
