> **Archived on 2026-12-30.** The review of the two drafts, which recommended a small host only. The owner decided for the full library.
> [The messaging library](../design/2026-12-30-messaging-library.md) replaces it. The text below is unchanged except for its links.

# A small RabbitMQ inbox host, and the way to it from today's code

State on 2026-12-30: **proposed. Nothing is decided or built.** Written against `main` at `fa4e466`, which contains step 5.7.
[The design, version 2](../design/2026-12-29-design-v2.md) counts where the two differ. This text replaces the two drafts of the same day;
[section 9](#9-what-changed-against-the-two-drafts) says what changed and why.

**Marks:** **Run** means seen in a trial for this document ([section 10](#10-evidence-and-limits)). **Read** means read in the code or
in the RabbitMQ documentation. **Calculated** and **proposed** mean what they say.

## 1. Recommendation

1. **Do not start a full messaging library.** The four conditions of A21 are not met.
2. **After condition 1, build one small package,** `Princz.Outbox.Inbox.RabbitMq`: a host that receives from a RabbitMQ queue and runs
   handlers inside the inbox. It is the step in between that Q30 describes.
3. **It needs no change to the present packages.** The group claim, the marker, the stable type name on the wire and the outgoing events
   exist today. A trial host of 64 lines on the unchanged packages lost and doubled nothing (run).
4. **One repair does not wait:** the group consumer in the guide spends part of the delivery limit at every clean stop. See
   [step 1](#5-the-way-from-todays-code).
5. **Everything else has a trigger, not a date** ([section 8](#8-what-stays-out-and-what-would-bring-it-in)).

The business case: a shipping service receives `OrderPlaced`. It must create one shipment, remember the message and store its own
event, all or nothing. The library does that part today. The service still writes about 150 lines for prefetch, workers, settlement,
clean stop and failures, and each mistake there loses or repeats work. The host owns those lines.

## 2. When it may start

| Condition (A21) | State |
|---|---|
| 1. Proven: Q22 on the Npgsql path with the soak, the outage run without a loss or a second effect, memory figures published | Open. Steps 6 and 7 are being built. The outage runs are **not** in the measured session (G2) and need a session of their own. |
| 2. Used: two applications in production for three months, one from outside | Open. It cannot begin before the first release (W22). |
| 3. Asked for: three users with a need that the adapters cannot meet | Open |
| 4. Affordable: a second maintainer or a fixed weekly budget, and no open correctness defect | Open |

Q30 allows the small host after condition 1. Version 2 of the design lists the four conditions and does not repeat that, so the owner
has to confirm it ([D1](#d1-when-may-the-host-be-built)).

## 3. The host

### 3.1 One group, step by step

```mermaid
flowchart LR
    B{{RabbitMQ quorum queue}} --> C[Callback: check, decode, buffer]
    C --> W[Worker: take up to MaxGroupSize, never wait]
    W --> P["InboxProcessor.ProcessBatchAsync (today's code)"]
    P --> H[Handlers, one after another]
    H --> DB[(PostgreSQL: markers, business rows, outgoing events, one commit)]
    P -->|after the commit| S[Acknowledge each delivery alone]
    S --> B
    DB --> D[Dispatcher] --> X{{RabbitMQ}}
```

1. **The callback** checks the message id, finds the handler by the AMQP `type`, decodes the JSON and puts the message in a buffer. The
   body is not valid after the callback returns. The prefetch count bounds the buffer.
2. **A worker** takes what is waiting, up to `MaxGroupSize`. A sparse queue gets groups of one without any delay.
3. **It splits what it took:** a delivery that failed before runs alone, and the others form one group for each handler, because
   `ProcessBatchAsync` takes one consumer number.
4. **`ProcessBatchAsync`** claims the markers, runs the handler for each new message, commits once and wakes the dispatcher.
5. **After it returns,** each delivery is acknowledged alone, duplicates too.

**Why a failed delivery runs alone.** With 1% of messages that always fail, a limit of 5 and groups of 16, about 61% of the groups would
hold a bad message when its repeats join groups, and 15% when they run alone (calculated: `1 - 0.943^16` and `1 - 0.99^16`). The sign is
the header `x-delivery-count`. `redelivered` is the wrong sign: it is also set after a nack during a database outage, and the whole
backlog would then run one by one.

**Why one transaction for each handler.** Claiming several consumer numbers in one statement would need a new method on
`IInboxRepository` and in both repositories. It pays only when one busy queue carries many types. Build it when a measurement
shows that queue.

### 3.2 The API

```csharp
builder.Services.AddNpgsqlInboxServices(dataSource);
builder.Services.AddRabbitMqInboxHost(connect, host => host.Queue("shipping", q =>
{
    q.MaxGroupSize = 1;   // the default; up to 16 for handlers that only write to the database
    q.Workers = 8;
    q.Handle<OrderPlaced, ShipOrder>("orders.placed.v1", consumerId: 101);
}));

public sealed class ShipOrder(IOutbox outbox) : IMessageHandler<OrderPlaced>
{
    public async ValueTask HandleAsync(OrderPlaced message, MessageContext context, CancellationToken ct)
    {
        await using var batch = new NpgsqlBatch
        {
            BatchCommands = { new("INSERT INTO shipments (order_id) VALUES ($1)") { Parameters = { new() { Value = message.OrderId } } } },
        };
        await outbox.For(context.Session, batch).ExecuteAndInsertAsync(new ShipmentRequested(message.OrderId), ct); // one round trip
    }
}
```

- **It uses the registered `IInboxRepository`,** so a service with EF Core keeps `AddInboxServices<TContext>()` and `session.DbContext`.
  Only the Npgsql inbox was tried (section 10).
- **One interface,** for one message. `MessageContext` holds the inbox session, the message id and the headers. The session belongs
  to the host: a handler never commits.
- **The consumer number is required** and is the same integer that the inbox stores today. A service that moves passes the number it
  has, for example `InboxConsumerId.Of(typeof(OldHandler))`. The start refuses two handlers with one number, because one of them would
  hide messages of the other.
- **Three settings:** `MaxGroupSize`, `Workers`, and `Prefetch` with the default `Workers × max(2, MaxGroupSize)`. The time for a clean
  stop is the shutdown timeout of the .NET host.
- **JSON only,** without an encoding. That is also the limit of the named wire formats (read, `OutboxWireFormats.RejectReason`).
- **No interface for a whole group yet.** The measured groups sent one insert for each message and still reached 7,554 against 2,671
  messages/s (Windows workstation, burst, classic queue: a lead, not a result). A service that needs one statement for the
  group has the [recipe of the guide](../guide.md#rabbitmqclient-in-groups). Adding the interface later breaks nothing.

### 3.3 What happens to a delivery

| Case | Action | Counts towards the limit |
|---|---|---|
| Committed, or a duplicate | Acknowledge | no |
| No usable message id, or content that cannot be read | Reject without requeue: dead letter | at once |
| Type not known here | Nack with requeue. Reject without requeue after 10 minutes of tries ([D3](#d3-what-happens-to-a-type-that-this-instance-does-not-know)) | no |
| The database is away | Wait 1 s, nack the whole group. Never one by one. | no |
| A group of two or more fails for another reason | Run each delivery alone, with a new scope | no |
| One delivery alone fails | Reject with requeue | yes |
| Clean stop | Cancel the consumer, **finish the buffer,** close. At the deadline nack the rest. | no |
| Lost connection, closed channel, killed process | The broker returns everything that was not acknowledged | yes, each time |

**A commit whose answer was lost needs no case of its own.** The deliveries come back or run alone with the same ids. If the commit
happened, the markers are there and the work is skipped. If it is still running, the claim waits for it. In the trial 25 groups
reported a failure after a commit that had succeeded, and no effect ran twice (run). Effects outside the database, such as an e-mail, can
repeat in every one of these cases, with groups of one too.

**The clean stop** has one trap: `BasicCancelAsync` returned before a single one of 30 waiting callbacks had run (run). So the buffer is
closed in the consumer's `UnregisteredAsync`, which came after the last callback, and only when the host is stopping, because the
client raises the same event for a lost connection.

**One object for each channel.** Channel, consumer, buffer and workers live and end together. When the broker closes the channel alone or
cancels the consumer, the host drops the object and starts a new one. After a lost connection the client recovers by itself: old
delivery tags did nothing on the recovered channel (run). So no generation numbers are needed.

### 3.4 The queue

| Setting | Value | Why |
|---|---|---|
| Broker | RabbitMQ 4.3 or later, checked at the start | Before 4.3 a nack counts towards the limit, and delayed retry does not exist (read) |
| Type | quorum | Delivery limit and delayed retry exist only there |
| `x-delivery-limit` | 5 | As in the guide |
| `x-delayed-retry-type`, `-min`, `-max` | `all`, 1 s, 30 s | Untried messages go first. After a nack the delay stays at the minimum; after a reject it grows by one minimum each time (run). |
| `x-dead-letter-strategy` with `x-overflow` | `at-least-once` with `reject-publish` | **Both or neither.** With the default overflow the broker falls back to at-most-once and only logs it: 3 of 3 dead letters were gone when their exchange was missing. With both, all 3 waited (run). |
| `x-max-length` | **not set** | See below |

**A length limit turns against the outbox.** A full queue with `reject-publish` makes the broker refuse the publish. The outbox counts
that as the message's own failure, so a healthy event spends its attempts and becomes a dead letter (read,
`RabbitMqOutboxPublisher.TryClassify`). With a fanout it is worse: 34 of 40 publishes were refused because one of two queues was
full, and the other queue had received all 40 (run). Every retry is then a second copy for the healthy subscriber. Watch the queue
depth and the free disk instead. This also corrects the advice of the first draft, and the RabbitMQ documentation recommends a limit
for at-least-once dead lettering, so the guide must explain the choice.

**Who creates the queue.** A helper, run at the start or as a deployment command, as `RabbitMqMassTransitTopology.DeclareAsync` does
(W16). It adds and never deletes. It cannot check a policy: AMQP 0.9.1 does not show the effective settings of a queue. The page about
the host must say which settings to verify with `rabbitmqctl`.

### 3.5 The name on the wire

Without a wire format the publisher sends its local type number as the AMQP `type`. Two services can use one number for different
types. **The stable name exists already:**

```csharp
new OutboxWireFormats().Wolverine<OrderPlaced>(w => w.TypeName("orders.placed.v1"))
```

It sends the stored JSON with that `type`, and without a destination it keeps the exchange and the routing key of the publisher (run).
The name is chosen when a row is **sent**, so rows that wait in the outbox need no change. Only messages that are already in a queue
carry the old number. A clearer name for the method, such as `Named<T>("orders.placed.v1")`, would be a convenience and can wait.

## 4. What the host does not promise

- **Delivery stays at least once.** Only effects in the inbox transaction happen once, and only while the marker is kept.
- **No order.** Groups run side by side.
- **Groups do not cut the cost by 16.** They fill only under load. At a steady 3,000 events/s on WSL2, with a cap of
  4, a group held about 2.1 messages, and three rounds showed no gain from a higher cap.
- **No speed claim** before the gates of section 7 pass.

## 5. The way from today's code

Each step is useful if the next one never comes. No step changes a table, a public signature or a default.

| Step | Change | Files | When | Done when |
|---|---|---|---|---|
| **1. Repair the guide's clean stop** | Cancel the consumer, let the workers finish the buffer, then close. Warn about `x-max-length` with `reject-publish`. | `docs/guide.md`, `ConsumerOutageTests.cs` | **Now.** Repairs never wait (B9). | A test stops the group consumer more often than the delivery limit allows, and no message is dead |
| **2. Finish the plan** | Steps 6 and 7, the measured session, the outage runs, the first release | none for the host | As planned | Condition 1 has a published verdict |
| **3. One database check** | "Is the database away?" becomes public in `Princz.Outbox.Persistence.Npgsql`. It stands as copies in the README and the guide today. | one new method, the two texts | Before the first release, so that the texts can use it | The outage tests use it |
| **4. The host, not packed** | New project `Princz.Outbox.Inbox.RabbitMq` with `IsPackable=false`: one queue, several handlers, section 3.3 | the new project, its tests | After condition 1 and D1 | The failure tests of section 7 pass |
| **5. Measure it** | An arm in `benchmarks/Outbox.EndToEnd` beside the loop of the guide | benchmark only | After step 4 | The gates of section 7 have a verdict. **If one fails, stop: keep the guide's recipe and publish the result.** |
| **6. Rehearse the move** | Move `OrderPlaced` in `samples/Shipping.Consumer` by 6.2 and 6.3, and back. It is a MassTransit endpoint that reads raw JSON and writes with EF Core, so it also proves the host with that inbox. | the sample | After step 5 | Forward and back without a lost or doubled effect |
| **7. Preview package** | Pack it as a preview, with a page in the guide. The README keeps "you want a service bus" under *When not to use it*. | packaging, docs | After step 6 | 12 months later: conditions 2 and 3 are reviewed (Q30) |

**About step 1.** The guide says today: "At shutdown settle nothing". Closing a channel counts as a failure for each delivery in the
buffer, up to 128. In the trial four ordinary stops with a limit of 3 made dead letters of all 20 healthy messages. The same four stops
with a nack made none (run). The guide names this limit and advises a higher delivery limit. For a clean stop it is avoidable, and
finishing the buffer needs less code than returning it.

## 6. Moving a running service to the host

**The rule that makes every move safe: the same consumer number in the same inbox table.** Two consumers can then run at once, on one
queue or on two, and the marker lets only one of them do the work. In a trial 1,000 messages were sent without a pause while a
service moved from a classic queue to a quorum queue. Both queues got a copy for a while. There were 1,000 effects, and 97 second
copies were skipped (run).

### 6.1 From a loop of your own (the guide's recipe)

1. Set the queue as in section 3.4. The arguments of an existing quorum queue cannot change, but a policy can set most of them. A classic
   queue needs the move of 6.3.
2. Start the host with **the consumer number of the loop.** Let it accept the old and the new type name:
   `q.Handle<OrderPlaced, ShipOrder>("orders.placed.v1", consumerId: 101, alsoAccept: "1")`. The number is safe there, because it is
   read for this queue only.
3. Stop the loop. Old and new instances may run together.
4. Then add the name to the wire format in every dispatcher.
5. Remove `alsoAccept` when all of these are true: every dispatcher has the new format, and the queue and its dead-letter queue have
   been empty once after that.

**The order matters: readers first.** A dispatcher that is rolled back sends the number again, and step 5 is what makes that harmless.

### 6.2 From a MassTransit consumer

First finish [phases 2 and 3 of the switch guide](../switch-from-masstransit.md): this library sends the event, and the endpoint uses this
library's inbox with a number for each consumer, type and queue. After that the MassTransit endpoint and the host can share markers.

1. Turn on `UseRawJsonDeserializer()` on **every** MassTransit endpoint that reads the type.
2. Register the type for both readers, with the same exchange. One message then serves both. A test proves it
   with the default type name (`MergedRegistration_IsHandledByAMassTransitRawEndpointAndAWolverineListener`), and `TypeName` changes
   only the value of that name (read, `OutboxWireRegistration.Merge`):
   ```csharp
   formats.MassTransit<OrderPlaced>(m => m.RawJson().ToExchange(exchange))
          .Wolverine<OrderPlaced>(w => w.ToExchange(exchange).TypeName("orders.placed.v1"));
   ```
3. Wait until the endpoint's queue holds no message in the old form.
4. Move the queue as in 6.3, with the number that the endpoint's inbox filter uses.

So the host needs no reader for MassTransit's envelope. **Not tested:** an endpoint whose queue holds both forms at the same
moment. Test that before the guide recommends step 2. Endpoints that send to a calculated address, answer requests or schedule messages
stay on MassTransit, as the switch guide says.

### 6.3 To a new queue

1. Create the new queue and bind it like the old one. From now on both get each message.
2. Start the host on the new queue, with the same consumer number.
3. Unbind the old queue. Let the old consumer finish it, the unacknowledged messages included.
4. Stop the old consumer. Keep its empty queue until you no longer want to go back.

**Going back** is the same procedure in the other direction: bind the old queue, start the old consumer, unbind the new one, finish it.
Never unbind a queue before the other one is bound, because messages sent in between reach nobody.

**Limits:** both consumers must write to the same database, and the overlap must be shorter than the time for which markers are kept.
Dead letters of the old queue must be sent again or judged before that time ends.

## 7. Tests and gates

**Failure tests, before any measurement.** Each checks the committed rows, not the log.

| Test | Must hold |
|---|---|
| Stop cleanly more often than the delivery limit, under load | No dead letter, each effect once |
| Kill the process after the claim, after the handler, and between commit and acknowledgement | None, none, and exactly one effect from that attempt; one of each at the end |
| The commit succeeds and reports an error | Each effect once |
| PostgreSQL stops for 10 s; also in the middle of the one-by-one run | No dead letter |
| 1% of messages always fail, with groups of 16 | Exactly those are dead letters |
| An old and a new instance on one queue, and a type that only the new one knows | All handled, no dead letter |
| The channel alone is closed; the consumer is cancelled | The host receives again without a restart of the process |
| The dead-letter exchange is missing for a while | Every dead letter arrives later |
| A move forward and back by 6.3 under load | Each effect once |

**Gates (proposed).** They use the harness, the controls and the reasons to void a pair of
[section 9 of the design](../design/2026-12-29-design-v2.md#9-proof-measurements-and-comparison): quiet Linux or the tuned WSL2 with its kept
`preflight.txt`, ten pairs that take turns, and rules written before the first run. For a limit
on a mean, `mean + 1.833 × s / √10` must stay inside it, as in C8.

| Gate | Against | Limit |
|---|---|---|
| Cost of the host | The guide's loop with the same SQL, prefetch, workers and group size, at sizes 1 and 16 | At most 5% lower rate and at most 1,000 more allocated bytes for each effect |
| Sparse and steady traffic | The two cells of step 4 (10 and 500 per second) | Both limits of 100 ms at p99 hold in every run |
| Bad messages | The same load without them, 1% always fail, groups of 16 | At least 80% of the healthy rate |
| Overload | 10 minutes above the highest steady rate, then normal load | Memory stays inside a limit set before the run. Recovery is measured to the **last business commit,** not to an empty queue. |

A gate for "switched off costs nothing" is not needed: the host is a package of its own and the present ones do not change.
The comparison with other frameworks belongs to step 7.

## 8. What stays out, and what would bring it in

| Left out | What exists instead | What would bring it in |
|---|---|---|
| Send one message to a queue chosen in the call | `SendToQueue` for each type | Conditions 1 to 4 and a real case. The row then needs a destination in `metadata` **version 3,** so that an older dispatcher leaves it waiting. Step 6 must pause by that destination. |
| Scheduled messages | A table of the application and a job that publishes when it is due | A real application (Q29). Then a table of its own, never `next_retry_at`: the dispatcher treats a due row without a failure as put off, and its age counts from its id. |
| Sagas | Plain code and a status column in the inbox transaction | Conditions 1 to 4. Two rules are certain already: lock saga rows in the order of their keys, and treat a missing row as "try again", because the message that creates it may not have committed yet. |
| Reading MassTransit's envelope | One raw JSON message for both readers (6.2) | A producer that cannot move to this library |
| A test package | Call the handler with a real PostgreSQL. `IOutbox` is not made to be faked. | Users who ask for it |
| Several consumer numbers in one claim, an interface for a whole group | One transaction for each handler; the guide's recipe | A measured queue that needs it |
| Hosts for Kafka and NATS | The recipes in the guide | Users who ask. No shared base is built before that: Kafka stores one position for a partition, RabbitMQ settles each message. |
| Request and response | HTTP or gRPC | Nothing planned |
| Middleware, dashboard, routing slips, an in-process mediator | Decorators in the container, metrics and logs | Nothing planned |

Nothing here must be prepared in the host. The type name, the consumer number and the version in `metadata` are the only parts that later
work would build on, and all three exist.

## 9. What changed against the two drafts

| Point in the drafts | Finding | Now |
|---|---|---|
| Both: a new form for stable type names on the wire | `TypeName` does it today (run) | No work in the publisher |
| Second: claim several consumer numbers in one statement, as a prerequisite | Not needed for a correct host (run) | One transaction for each handler |
| Second: buffer `context.Publish` and `context.Batch`, with a new write path in the outbox | `outbox.For(session, batch)` sends the statements and the event in one round trip already | Dropped. No change to the writer. |
| First: "unknown commit outcome" as a critical case with its own path and tracking | The markers settle it (run) | No case of its own |
| First: generation numbers for channels | The client drops old tags after a recovery (run). Otherwise the whole object is replaced. | Dropped |
| First: a queue with a length limit | It costs healthy events their attempts and doubles messages for other subscribers (read, run) | No limit |
| First: check the effective policy at the start | AMQP 0.9.1 does not show it | Broker version is checked, the rest is documented |
| Second: nack the buffer at a clean stop | Correct, but finishing it is simpler and returns nothing | Finish it, nack only at the deadline |
| Second: run a delivery alone when `x-delivery-count > 0` | Confirmed: the header is absent after a nack and present after a reject or a lost channel (run) | Kept |
| Second: nack an unknown type up to a number of tries | Confirmed: the delay stays at the minimum and `x-acquired-count` rises by one (run) | Kept, without a setting |
| Both: a package `Princz.Messaging.*` | The name promises a bus. `Princz.Outbox.Inbox.Wolverine` is the pattern (W17). | `Princz.Outbox.Inbox.RabbitMq` |
| Both: test harness and envelope reader as a second stage | Neither is needed to move a service | Left out until somebody asks |
| Both: a gate for the cost of switched-off features | No present package changes | Dropped |
| Both: step 5.7 is open | Merged on 2026-12-30 | Base is `fa4e466` |

## 10. Evidence and limits

**Run on 2026-12-30** with RabbitMQ 4.4.1 and PostgreSQL 17.11 in new containers, RabbitMQ.Client 7.3.1 and the unchanged packages of
`fa4e466`:

- **The trial host:** 2,205 messages (2,000 of one type with 1% that always fail, 200 of a second type, 5 repeated), groups of up to 16,
  eight workers. Six clean stops with a delivery limit of 5, then an old and a new instance together, of which only the new one knew
  the second type. Result: 2,180 effects, all different, and 20 dead letters, exactly the bad ones. The queue was empty.
- **The move between queues:** 1,000 messages, 1,000 effects, 1,097 settled deliveries, 400 messages under the old number and 600 under
  the new name.
- **The broker rules** of sections 3.3 to 3.5 and of step 1, one small trial for each.

**Limits.** Each trial ran once, on one broker node and one machine. They show behaviour and say nothing about speed. The trial host has no
logs, metrics, options or replacement of a closed channel, so the real one is several times longer. The EF Core inbox, a MassTransit
endpoint and a killed process were not tried. A database outage was not tried again, because `ConsumerOutageTests` covers the same
rules. The scripts are not in the repository; the tests of section 7 repeat each case.

**Read:** `InboxProcessor`, `NpgsqlInboxInsert`, `InboxConsumerId`, `OutboxWireFormats`, `RabbitMqOutboxPublisher`, `OutboxDispatcher`,
`OutboxMetadata` and `ConsumerOutageTests` at `fa4e466`, and [quorum queues](https://www.rabbitmq.com/docs/quorum-queues) in the RabbitMQ
documentation (4.3 and 4.4).

## 11. Questions for the owner

### D1. When may the host be built?

**The operation.** A service receives an event and stores its work. Today each team writes the receiving loop itself.

**Assumptions.** C22 says there is no need of the owner's own. Step 7 is measured before the first release in any case, so waiting for
it costs no time.

| Option | For | Against |
|---|---|---|
| Only when all four conditions hold (the text of design v2) | No new support duty without users | Condition 2 needs a release and three months of production, so the loop stays with each team for long |
| After condition 1 (Q30) | The smallest useful step, after the proof | One more package to support before anybody asked for it |
| After condition 1, with the result of step 7 known | As before, and the result shows whether speed is a reason to use it. If C20 is missed, the owner is asked again. | A good host could wait for a comparison that is not about it |

**Recommendation:** the third option, because it costs no time and avoids a package whose main reason has just been disproved.

### D2. Which package?

**The operation.** A team adds the host to a consuming service.

**Assumptions.** RabbitMQ is the only broker with a host. The publisher package is stable while the host is a preview.

| Option | For | Against |
|---|---|---|
| No package, only the guide's recipe (today) | Nothing to support | Each team repeats the loop and its mistakes |
| Inside `Princz.Outbox.Transport.RabbitMq` | No new package | A break in the preview would break the publisher's version |
| `Princz.Messaging.RabbitMq` | Room for a bus | Promises a bus that the conditions do not allow |
| `Princz.Outbox.Inbox.RabbitMq` | Says what it is, follows W17, has a version of its own | One more package |

**Recommendation:** `Princz.Outbox.Inbox.RabbitMq`, because the name keeps the promise small.

### D3. What happens to a type that this instance does not know?

**The operation.** A new version of a service subscribes to one more event. During the deployment old and new instances read the same
queue, and the old ones receive the new event too.

**Assumptions.** A deployment takes minutes. With a delivery limit of 5 and a delay that grows by 1 s, a rejected message is dead after about
15 s (calculated).

| Option | For | Against |
|---|---|---|
| Dead letter at once | A wrong binding is seen at once | Each such deployment makes dead letters of good events |
| Reject with requeue | No extra rule | Dead after about 15 s, too short for a deployment |
| Nack with requeue, dead letter after 10 minutes of tries (600 at 1 s) | Survives a deployment, and a wrong binding still ends as a dead letter | A wrong binding is seen 10 minutes later, except in the log and the metric |
| Forbid it: bind only after the last old instance is gone | No rule in the host | One forgotten step loses the protection, and nothing warns |

**Recommendation:** the third option, because subscribing to one more event is ordinary work and must not need an operator.

### D4. Which RabbitMQ versions?

**The operation.** PostgreSQL restarts, and every waiting message fails for a short time through no fault of its own.

**Assumptions.** From 4.3 a nack does not count towards the delivery limit. Before that it does.

| Option | For | Against |
|---|---|---|
| 4.3 and later | One set of rules, no delay code of our own | Users of 4.0 to 4.2 must upgrade or keep the recipe |
| 4.0 and later | More users | A database restart can make dead letters of healthy messages, or the host needs a delay queue of its own |

**Recommendation:** 4.3 and later, because the older versions cannot tell an outage from a bad message.
