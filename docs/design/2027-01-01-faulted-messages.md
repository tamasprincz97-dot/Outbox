# Design study: `Faulted<T>` (M2)
Read on commit `2f24be21`. Nothing was built or run.
**[C]** read in this repository. **[B]** read in the RabbitMQ 4.4 documentation or the 4.3.0 broker source. **[I]** inferred, needs a test.
Short names: GP = `Princz.Messaging/GroupProcessor.cs`, RX = `Princz.Messaging.RabbitMq/RabbitMqReceiver.cs`, SE = `…/RabbitMqSession.cs`,
RQ = `…/RabbitMqQueue.cs`, WR = `Princz.Outbox.Persistence.Npgsql/…/NpgsqlOutboxWriter.cs`.

## 0. Result
1. **Recommended: design A+.** The worker stores the event in the outbox before the final reject. The library ends the message itself, one
   delivery before the broker would. The spare delivery exists only to finish a fault that a crash interrupted.
2. **Two assumptions of the open point are wrong in today's code.** The inbox does **not** check the age of an id. The **outbox writer** does, and
   the dispatcher also depends on a fresh row id. So the derived id must be the *message* id and not the *row* id. The library has an option for that.
3. **The hash must use the queue name and not the consumer number.** The number is unique only inside one host and its database.

## 1. What the receiver knows at the last attempt
### The count
| Fact | Evidence |
|---|---|
| The library reads no delivery count today. It always sends `reject(requeue: true)`, and the broker decides | [C] GP:438, SE:238-243; `x-delivery-count` is read only in tests |
| `DeliveryLimit` is 5 and becomes `x-delivery-limit`. The broker makes a dead letter when the count, **after** it was raised, is **greater** than the limit | [C] RQ:20, 30; [B] `rabbit_fifo.erl`, `return_one` |
| So there are limit + 1 = **6 attempts**. The header shows nothing, 1, 2, 3, 4, 5. **The last attempt is the one with `x-delivery-count` = limit** (5, not 6) | [C] `RabbitMqReceiverTests.cs:110` asserts limit + 1 attempts; [I] the values of the header in the handler |
| The header is missing when nothing was counted. Treat that as 0 | [C] the test helper, line 1160; [B] `add_delivery_count_header` |
| `redelivered` does not mean "failed": a nack sets it too | [C] archive `2026-12-30-rabbitmq-inbox-host.md:65-67` |

**A trap [B, I].** The broker writes its own count over a header of the same name only when it *has* a count. A message that was published again by
a shovel, or by a foreign publisher, can therefore bring an old `x-delivery-count`. Read it defensively: 0 when `redelivered` is false, otherwise
the smaller of `x-delivery-count` and `x-acquired-count`. The broker always writes the second one on a redelivery.

### What raises it
| Event at the last attempt | Counted? | Consequence |
|---|---|---|
| Handler fails, statement fails, timeout, handler left behind | yes, by our reject | The worker knows the message and the error (GP:422-442; left behind: GP:156-174) |
| Process killed, connection or channel lost | yes [B] | The broker makes the dead letter and **no code of ours runs**. Also for messages that only waited in the prefetch |
| Clean stop | no | A nack for everything that is open (SE:305). Canceled groups skip `SettleFailedAsync` (GP:135). The same last attempt comes again |
| Database away, deadlock, marker wait | no | Return with a nack (GP:464). It is never the reason for a dead letter |
| Consumer timeout of the broker | no [B] | The same last attempt comes again |
| Delayed retry, 1 s to 30 s | changes nothing | It only delays; the count stays [B] |

**The important case:** a message that *kills* the process (stack overflow, out of memory) never gets a fault from any design that runs only inside
the last attempt. That is a systematic loss and no small window.

### All ways to a dead letter
| Cause | Where | Is `T` known? | Can a `Faulted<T>` be made? |
|---|---|---|---|
| Limit after a failed handler | broker, after GP:438 | yes | yes |
| Limit after lost connections | broker alone | yes | only with a spare delivery (A+) or a consumer behind the dead letters (B) |
| JSON that is no `T` | worker, GP:438 `DeadLetter` | yes, by name | yes, without the message |
| `TransactionEndedException` | worker, GP:438 | yes | yes, with its own reason: the data may be committed |
| Larger than `MaxMessageBytes`; damaged compressed body | callback, RX:439-444, 485-491 | yes | not from the callback, which has no database step (SE:120-126). Later: hand the delivery to a worker without its body |
| No usable message id | callback, RX:429 | perhaps | no: there is no id to refer to. Log only |
| Unknown name or no name, older than a day | broker, RX:434-438, 496-508 | **no** | no typed event is possible. Log and counter exist (RX:522) |
| Message TTL | not set by the library (RQ:27-39). A policy or the `expiration` of a foreign publisher can do it [B] | yes | only B |
| `x-max-length` | not set; our `reject-publish` refuses new messages and drops none [B] | – | none |

**Duplicates inside one group:** a copy takes over the settlement of the first one (GP:483-484), but each delivery has a count of its own.
"Last attempt" must be decided for each delivery, or a copy with count 0 becomes a dead letter with its original.

## 2. Designs
### A. Store the event, then reject
In `SettleFailedAsync`, after the look for markers (GP:428-434) and before the settlement: for each delivery that ends now, serialize the
event and insert the rows, which commit by themselves. Then settle as `DeadLetter` (`requeue: false`). The body is still there: it is given back
only after `ProcessAsync` (RX:590-599).

### A+. The same, with a spare delivery for crashes
- The library ends the message at count = `DeliveryLimit`. The broker's `x-delivery-limit` becomes `DeliveryLimit + 1`. Users still see six attempts.
- A delivery with a count **above** `DeliveryLimit` is the spare one. It exists only after a crash or a lost connection at the last attempt.
  **Its handler does not run.** The worker looks for the marker: if there is one, it acknowledges (today the broker makes a dead letter of such a
  *finished* message). Otherwise it stores the fault with the reason `ConnectionLost` and rejects for good.
- If the insert of the fault fails or its answer is lost, settle with `reject(requeue: true)`. That leads to the spare delivery, so the handler does not
  run again. While the database is away, the spare delivery goes back uncounted, as every message does.

### B. A consumer behind the dead letters
The dead-letter exchange becomes a named fanout exchange with two queues: `….dead-letters` for people and `….faults` for the library. The
library reads the second one and stores marker and event in one commit, as for any message. Today's arguments send dead letters through
the default exchange to one queue (RQ:34-35), so **B needs other queue arguments**. Reading the dead-letter queue itself is no alternative:
it would empty what people need to see.

### C. The library writes the dead letter itself
One transaction stores the fault and a copy of the original for the dead-letter queue, then the message is acknowledged (the way of KFK-1 for
Kafka, guide lines 562-567). It needs Send to a queue, and rows whose bytes and type this process may not know. With KFK-1's marker of the original a
manual replay would be *acknowledged as a duplicate*, so the marker must stay out on RabbitMQ.

### Crash points
| The process or connection ends … | A | A+ | B | C |
|---|---|---|---|---|
| in the handler of the last attempt | **lost**, every time | stored by the spare delivery | stored | **lost** as in A, unless it has a spare too |
| after the failure, before the commit | **lost** | stored by the spare delivery | stored | as above |
| after the commit, before the reject or acknowledgement | one event; the broker makes the dead letter | twice, same id | twice at most; the marker stops the second | dead letter twice; event twice, same id |
| answer of the commit lost | a nack runs the handler again: twice with the same id, or a fault for a message that then succeeds | twice, same id; no handler runs | the marker decides | as A |
| after the commit, at the deadline of a stop (nack, uncounted) | the handler runs again: same id, or a fault followed by a success | the same; rare | not possible | acknowledged or repeated, same id |
| twice in a row, at the last attempt and at the spare one | – | **lost** | stored | – |

"Twice" always leaves one effect at a subscriber with an inbox. Without an inbox it is two.

### The rest
| | A | A+ | B | C |
|---|---|---|---|---|
| Cause is the database | Not a dead letter at all. When it goes away between the failure and the insert: back uncounted | the same; the spare one waits | faults wait in their queue | nothing can end while it is away |
| Insert refused for a reason of the deployment (right, table, partition) | return and pause, as for events (GP:450-456) | same | same, in its own queue | same, and no dead letter is written |
| Event itself cannot be stored | log and counter, then reject without a fault. Never an endless loop | same | its own dead-letter queue | the dead letter must still go out |
| Healthy message | 0 round trips, 0 bytes on the wire, 0 B if the flag is a field of the pooled `Delivery`. Headers are read for the trace already (RX:450) | same | same; but one more consumer | same |
| Each dead letter | +1 round trip and commit | +1; +1 delivery after a crash | a second copy on the broker, a delivery, a commit | +1 commit, two rows, two publishes |
| Knows the error type | yes | yes, except for the spare delivery | **no**, only the broker's reason | yes |
| Sees TTL and every broker cause | no | no | **yes** | no |
| Queue arguments change | no | `x-delivery-limit` | `x-dead-letter-exchange` | no |
| Effort | S to M | **M** | L | L, and waits for Send |

**Rolling deploy.**
- Changed arguments fail the start of the new version on an existing queue (RQ:57-58; design, "A deployment with a new message name"). The
  packages are not released (`IsPackable=false` in all three projects), so the change is free **now** and costs a new queue for each handler **later**.
- An old dispatcher that reads a row of an unknown type releases or defers it without spending a retry (`OutboxDispatcher.cs:318-350`). Safe.
- During a mixed deploy, an old instance at the last attempt ends the message without a fault.
- The fault can arrive before the message is in the dead-letter queue. Say so in the documentation.

**A+ without a new argument:** the library ends at count = limit - 1. That is five attempts instead of six, or the option must be read as "attempts". Works with
existing queues.

**Visible change of A+ and C:** the reason in `x-death` becomes `rejected` instead of `delivery_limit` for failed handlers. `RabbitMqReceiverTests.cs:109, 367`
assert the present text, and alerts of operators may use it. Messages with an unknown name still end at the broker's limit, with one delivery more.

## 3. Contract
```csharp
public sealed record Faulted<T>
{
    public required Guid FaultedMessageId { get; init; }  // the original id: the business key for a subscriber
    public T? Message { get; init; }                      // null when it could not be read
    public required string Queue { get; init; }           // "shipping.ship-order": who gave up
    public required FaultReason Reason { get; init; }     // as text: Failed, TimedOut, Unreadable, TransactionEnded, ConnectionLost
    public string? ExceptionType { get; init; }           // the full type name, never the text
    public required int Attempts { get; init; }
    public required DateTimeOffset FaultedAt { get; init; }
}
public sealed class CancelOrder : IHandle<Faulted<OrderPlaced>> { … }
```

| Point | Proposal | Why |
|---|---|---|
| Exception text and stack | Not sent, no option in the first version | The design forbids parameter values in dead-letter reasons and logs (line 340). The trace already sends the type only (`GroupProcessor.Tracing.cs:84-86`) |
| How `T` travels | The **original JSON**, decompressed, written as the member `message` | Writing the decoded object again loses fields that an older service does not know, and what the handler changed would leak in. `Utf8JsonWriter.WriteRawValue` into the writer's buffer, then `buffer.Add` with the type id of `Faulted<T>` (as WR:490). The subscriber reads a typed `T` |
| Size | Body + about 400 B [I] | A subscriber with a tight `MaxMessageBytes` would make a dead letter of the fault. Document it |
| Name on the wire | `orders.placed.v1.faulted`: fanout exchange and AMQP `type` | A name has at most 127 bytes (`MessageAttribute.cs:13`), so that of `T` may have 119. A longer one fails the start |
| Where the name comes from | One helper for both cases | Today three places read the attribute from the type itself, and a closed generic type has none: `OutboxWireFormats.cs:54`, `HandlerEndpoints.cs:80`, `RabbitMqMessagingBuilderExtensions.cs:40`. `IHandle<Faulted<T>>` therefore fails the start today |
| JSON with source generation | The subscriber adds `[JsonSerializable(typeof(Faulted<OrderPlaced>))]` | `HandlerEndpoints.cs:107` asks for the type information of the exact type |
| A failed handler of `Faulted<T>` | No fault of a fault; `IHandle<Faulted<Faulted<T>>>` fails the start | No chain without an end |
| Several consumers of `T` | One fault for each queue that gave up. A subscriber looks at `Queue` | It means "this queue gave up now", not "never done": people can replay |

**Opt-in or always.** An exchange without a queue makes the publish fail; the row is tried again and ends as a dead letter of the outbox
(`MessagingServiceCollectionExtensions.cs:19-20`). So each `Faulted<T>` needs `AllowNoSubscribers` in every dispatcher (`MessageTypeHelper.cs:108`) either way.
"Always" also costs one exchange for each handled name, and writes the body into the database once more for each dead letter: 100,000 dead letters
after a bad deployment are 100,000 rows. The subscriber is another service and cannot switch it on. **Proposed: opt-in for the service that fails,**
`messaging.PublishFaults()`, and the migration guide for MassTransit tells to call it.

## 4. The id
**Layout.** 48 bits of time from the original + 4 version bits (7) + 2 variant bits + **74 bits** of hash = 128. Correct.
Only ids of the same millisecond can meet; a million faults of one millisecond collide with a probability of about 3 × 10⁻¹¹.
SHA-256, cut to 74 bits, over: `"princz.faulted.v1"`, the original id in big-endian order, **the queue name**, the round. Separate the parts by their lengths.

**Not the consumer number.** It is checked for duplicates only inside one host (`MessagingBuilder.cs:175-177`) and can be set by hand, so two services can
both have `ConsumerId = 101`. Their faults for one message would have one id, and the subscriber would drop the second. A queue name is unique on a virtual host.

**Who looks at the time of an id** [C]:

| Place | Check | Original id as row id |
|---|---|---|
| Inbox table | only "not empty" (`outbox.sql:26`). Markers are removed by `processed_on_utc` (`OutboxStorageLayout.cs:184-188`) | accepted at any age |
| Outbox writer | `EnsureTimeOrdered` (WR:485): from 2020 to now + 1 min, and **not older than one day** with partitioning (`OutboxOptions.cs`, `MaxIdAge`) | **refused** for a message that waited longer, or with a random id from outside |
| Dispatcher | The lower bound of a claim skips old ids, and one old id turns the bound off for 10 min (`FreshClaimBound.cs`) | sent late, and slower for all |
| AMQP timestamp | made from the row id (`RabbitMqConfirmedChannel.cs:736`), and it decides the age of an unknown name (RX:529-545) | an old instance of the subscriber would count the attempts at once |
| Metric `inbox.message_age_at_handler` | reads the message id (`InboxProcessor.cs:365`) | shows the time since the *original*. Document it |

**So:** a new row id from `OutboxMessageIds.New()`, and the derived id as `OutboxPublishOptions.MessageId`. Scheduled messages do the same
(`OutboxScheduleSql.cs`, `Move`). The writer does not look for repeats of that id, which is fine: two rows, one id, one effect. The time bits are then
only for a good place in the inbox index; they need no check, also when the original id is random.

**Replay from the dead-letter queue.** No marker exists, so the handler runs, and its count starts again. If it fails again:

| Choice | Effect |
|---|---|
| Same id for ever | The second fault is dropped for 32 days (`InboxRetentionDuration`). A team that replays and fails again hears nothing |
| **New id for each round (proposed)** | The round is the newest entry for this queue in `x-death`: its `count` and `time` together; nothing on the first round. It is the same at every redelivery of one round. A subscriber that must act once uses `FaultedMessageId` |

`count` alone is not enough [B, I]: it starts at 1 again when a client publishes the message again. A tool that drops the headers falls back to the first choice.

## 5. Tests
| # | Test | Expected |
|---|---|---|
| 1 | Always fails, in a group with healthy neighbours | six attempts, one fault, one dead letter, neighbours once |
| 2 | Process or connection ends in the handler at the last attempt | no seventh run of the handler; one fault `ConnectionLost`; one dead letter |
| 3 | Ends after the failure and before the commit; after the commit and before the reject | one or two rows with **one** message id; one effect |
| 4 | Answer of the insert lost (proxy) | the handler does not run again; one effect |
| 5 | Connection lost at the last **and** the spare delivery; a finished message whose acknowledgement is lost at the last count | dead letter without a fault (the documented limit); acknowledged, no fault |
| 6 | At the last attempt: more clean stops than the limit; database away for 60 s, also at the spare delivery | no count and no fault until it is decided; nothing lost |
| 7 | Insert refused: missing right; a fault that cannot be serialized | the first waits; the second is a dead letter with a log line, no loop |
| 8 | JSON that is no `T`; a handler that commits; a handler left behind | reason `Unreadable` with null; `TransactionEnded`; `TimedOut` |
| 9 | Two copies in one group, with counts 5 and 0 | each delivery ends by its own count |
| 10 | Foreign header `x-delivery-count: 99` on a first delivery and after a nack | all six attempts run |
| 11 | Replay by shovel and by the management interface, fails again twice | three faults with three ids, one `FaultedMessageId` |
| 12 | Message 40 days old, a random id, a partitioned outbox | stored and sent |
| 13 | Two services with one `ConsumerId` give up on one message | two effects at the subscriber |
| 14 | No subscriber; one that starts later | published without an error; no dead letter in the outbox |
| 15 | Old and new dispatcher on one outbox; unknown fields in the original | the row waits for the new one; the fields arrive |
| 16 | Id: fixed vectors, version, variant, time bits, byte order | never change between versions |
| 17 | Gates: `WarmGroup_…RoundTrips`, `WarmReceiver_StaysInsideItsAllocationGate` with faults on | unchanged for healthy messages |

## 6. Recommendation
**A+, opt-in, with the derived id as the message id.** Main reason: it closes the systematic loss (a message that kills its process) and most of the
small windows with one extra delivery, keeps the type of the error, adds no queue and no consumer, and costs a healthy message nothing.
What stays open is a connection that ends twice in a row at exactly those two deliveries, and causes outside the handler. Promise "at least once, except …" and not more.

**First step:** the argument `x-delivery-limit = DeliveryLimit + 1` and the library's own decision, also when faults come later. That is the only part that gets expensive after a release.

**What would change it:**
- B, if a lost fault is not acceptable at all (money, compensation), or if TTL must be seen. Then change the dead-letter exchange before the release.
- C, if the dead-letter queue must carry the reason of the library, or when Kafka (M7) needs the same code anyway.
- Test 10 or 11 showing other headers than read here: then the count or the round needs another source.

**Decisions of the owner:** (1) the new queue limit now, or the loss of faults after a crash; (2) faults opt-in for each service, or always as in MassTransit.

## 7. Decided by the owner, 2027-01-01
1. **A+ with the new queue argument**: `x-delivery-limit = DeliveryLimit + 1`; six attempts stay; the spare delivery runs no handler.
2. **Opt-in for each service**: `messaging.PublishFaults()`.
