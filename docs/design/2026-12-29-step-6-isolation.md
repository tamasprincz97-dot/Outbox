# Step 6: isolation of a destination that hangs

> **Newer version:** [the design, version 2](2026-12-29-design-v2.md) counts where the two differ.
> This document stays for the full design of step 6.

State on 2026-12-29: **decided. Of the parts in section 12, 6.1 to 6.3 and the tools and shared-host runs of 6.6 are built.**
The owner took the recommended answer to each of the questions O1 to O6 and wants all six parts of [section 12](#12-parts), after
step 5.7. On 2026-12-30 the owner limited 0.3.0 to RabbitMQ over AMQP 0.9.1 (6.1 to 6.3 and 6.6), off by default, without test 16.
The 100 ms verdict and the 500/s run of 6.6 wait for the owner's quiet Linux machine ([section 16](#16-long-hang-checks-part-66)).
Corrected on 2026-12-30 after two reviews ([section 14](#14-changes-after-the-two-reviews)). Written against `main` at `48d560e`.
It answers [section 5 of the guide](2026-12-28-steps-3-to-8-guide.md#5-step-6-isolation), which step 6 starts with (W24 in the
[adoption design](2026-12-26-adoption-questions-q5-q30.md)).

Every fact carries a mark. **Run:** seen in a run; "run, guide" means a run that the guide reports, "run, T1" to "run, T12" a
trial of [section 9](#9-trials). The trials ran with the rules before the corrections. **Read:** read in the code of this branch.
**Calculated** and **proposed** mean what they say. A rule without a mark in sections 4 to 8 was proposed and is now decided, but
not tested. A **destination** is the place that answers for a message: a queue, a topic, a stream.

## 1. The problem

A lane reads a batch and waits until each message has an answer or `PublishBatchTimeout` (30 s) ends (read,
`OutboxDispatcher.cs:158` and `:173`). The rows stay locked and the transaction stays open meanwhile.

- **One message without an answer** holds its lane for 30 s. With batches of 100 that is about 3 messages per second (calculated).
- **As many as `PublishParallelism` (16) at the front stop the lane.** Nothing in the batch succeeds, so the dispatcher takes it
  for an outage of the broker, releases the rows and reads the same ones again (read, `OutboxDispatcher.cs:212`). None of 980
  healthy messages was sent in 18 s (run, guide). This is the default behaviour.
- **`ChargeUnavailableAfter` ends that stop, but at a price.** It is off by default. The rows spend attempts, and the hanging
  destination's rows become dead letters after 12 min 35 s of waits plus the time of the attempts (calculated from
  `OutboxOptions.cs:158`).
- **The retry lane has the same weakness.** It runs one batch at a time, so one hanging retry holds back all others for up to 30 s
  (read, `OutboxRetryService.cs`).
- **A new RabbitMQ channel makes it worse.** Its first message to a quorum queue without a majority holds back every later
  confirmation on that channel for 65 s, also those of healthy queues (run, T1). That is the state after each restart.

## 2. Requirements

| | Requirement | Where it is met |
|---|---|---|
| R1 | No event is lost. Every row that is put off has a time at which it comes back by itself. | Rule 5 |
| R2 | No row is stored as published without a confirmation. | Rule 1: only a confirmation gives `Published` |
| R3 | Ordering promises stay. The library promises no order for one entity (read, `README.md:291`). A pause makes disorder more likely: new messages of the type overtake the ones that waited. The guide must say so. | Section 8 |
| R4 | A pause spends no attempt, and healthy rows spend none because of it. A slow broker can cost a healthy row one attempt (rule 2). | Rules 2 to 5 |
| R5 | Few updates for each row: 1, one more after 15 minutes of pause, and then one for each hour. | Rule 5 |
| R6 | Both table layouts, and no schema change. | Section 7 |
| R7 | Several dispatchers, also when only one of them sees the hang. | Rule 8 |
| R8 | Every publisher works as today when isolation is off. One that cannot support it says so at the start. | Sections 5 and 6 |
| R9 | A total outage starts no pause. Exception: a server that answers questions but stores nothing, on NATS and Kafka ([section 5](#5-each-transport)). It costs updates, no attempts. | Rule 2 |

## 3. Alternatives

| | What it is | For | Against |
|---|---|---|---|
| **A** | **Build nothing, document.** Set `ChargeUnavailableAfter` above 65 s and a shorter `PublishBatchTimeout`. | No code. Works today with every publisher. | With a limit of 2 s a lane that meets one hanging row in each batch moves 50 messages per second (calculated). The limit ends the whole batch, so slow healthy messages are sent twice. The rows that hang become dead letters after about 13 minutes (calculated), against W13. |
| **B** | **Only a limit for each message.** At 1 s the message fails, the others go on. | Small: one rule in the dispatcher. No question to the broker. | Each row of the hanging destination is tried up to 5 times, so up to 5 copies, and is then a dead letter. Each batch still waits 1 s: at most 100 messages per second in a lane (calculated). A total outage looks the same as a hang. |
| **C** | **A lane or a claim for each destination.** | Complete separation. A hang needs no detection. | Each lane holds a connection and a transaction. The claim needs the type: with 300,000 waiting rows it read 11,432 pages (run, guide), or a new index, which is a schema change that the older version cannot use (24,628 pages, run, guide). On a shared channel the 65 s hold passes through all lanes. |
| **D** | **A pause column and a state table.** All dispatchers share one pause. | One hang is found once. | Schema change. The same cost for each row as the retry lane. Rows are left behind when a pause ends while another batch is open (5 of 5, run, guide). |
| **E** | **A pause in the memory of each process, rows in the retry lane, an early claim.** The guide's candidate, corrected. | No schema change. One update for each row. No attempt spent. | Each process finds the hang itself. New code in each publisher. One more connection to the database and one more to the broker. |

**Recommended: E.** A is the state until E is built, and stays the answer for publishers that cannot support E. B is a part of E.

## 4. The recommended design

### The parts

- **A limit for each send** in the dispatcher: `DestinationTimeout`, 1 s.
- **Two questions at the limit**, asked by the publisher: does the *path* of this message still answer (the same channel or
  connection), and if not, does the *broker*?
- **A pause for each destination**, in the memory of the process.
- **The retry lane as the waiting room.** The error text `Paused: <destination>` marks the rows.
- **An early claim** that fetches marked rows before their time, in a loop of its own.
- **A side connection** in the publisher, for the probes and for the destinations that were on a held path.

**What is different from the guide's candidate:** the two questions instead of one, the side connection, the full limit in the
retry lane, the limit that follows the answers, and the sweep for rows of other dispatchers. Trials T1, T2 and T10 show why the
first, the second and the last are needed.

### The rules

**Rule 1, the limit.** A send waits for its answer for `DestinationTimeout`, or for three times the last answer time of the same
destination if that is longer, at most half of `PublishBatchTimeout`. At the limit the publisher asks the path. The send stays open
until the questions are answered (at most 0.5 s each) and 0.25 s longer. An answer to the message always wins. Only a confirmation
counts as published.

- **The batch keeps time for the questions.** A send starts only when its limit and 2 s more still fit into the batch. A row that
  does not fit is not sent, spends nothing and comes with the next batch. The first sends of a batch always fit, so each batch
  moves on.
- **The limit counts only from the moment the client has taken over the message.** Until then the send can still read the memory of
  the batch. If it is still waiting there at the limit, the publisher cancels it, waits for its end and reports it as not sent.

**Rule 2, what silence means.** The first line that fits counts:

| Path answers | Broker answers | A message of the destination that was sent **after** this one was answered | Result |
|---|---|---|---|
| no | no | any | `Outage`, as today. No pause, no attempt spent. |
| no | yes | any | **The path is held.** A shared path is replaced and its messages are sent again, now by rule 6. Nothing is paused and nothing is charged. A path that only this destination uses: pause. |
| yes | yes | yes | **The message's own failure.** In the fresh lane it is charged. In the retry lane it first waits for the whole of `PublishBatchTimeout`, as today. |
| yes | yes | no | **Pause** the destination. |

The third column says *sent after*, and not only *answered since*. When a queue stops while 16 sends are in flight, an earlier send
is often answered just after the later ones began. Those healthy rows would each lose an attempt.

The third line spends at most one attempt on a healthy row when a broker is slow. The later attempts have the rest of their batch,
so only a message that gets no answer for that long each time goes on towards a dead letter, as today.

**Rule 3, during a pause.** Rows of the destination are recognised before they are sent. They are put off by rule 5. They cost no
wait. They do not count as an outage, so the drain goes on, also when a whole batch is put off.

**Rule 4, no fresh row is the probe.** While a destination is paused, only the early claim sends to it.

**Rule 5, putting off.** The row goes to the retry lane for 15 minutes, or for 1 hour when its event is older than 15 minutes (the
age is in the row's id). It gets the marked error text and keeps its attempt count. The dispatcher already does this for rows it
defers: it stores `retry_count - 1` and the statement adds 1 (read, `OutboxDispatcher.cs:303`). If nobody looks for the row, it
comes back at that time.

**Rule 6, the side connection.** Every destination uses the shared channels. When a channel is replaced because it was held, the
destinations with unanswered messages on it are suspects. Each suspect goes over the side connection, with a path of its own, until
it is answered there once. So the hanging one is found and paused, and the healthy ones return after one message.

**Rule 7, the probe and the release.** 5 s after the start of the pause, then after 10, 20, 40 and every 60 s, the process claims
one marked row early, in a batch and a transaction of its own, over the side connection. The limit is 5 s, or that of rule 1 if it
is longer.

- Confirmed: the pause ends. The process claims the marked rows in batches of 1, 10, then 100 until a claim comes back short. The
  answer time feeds rule 1. Rows that a batch adds later are found by the sweep of rule 8.
- No answer, while the broker answers: the claim is given back and **nothing is written**. The process remembers the place, so the
  next probe takes the next row.
- An answer of any other kind: **the destination has answered**, so the pause ends as after a confirmation. The probe row and each
  released row get the result that they get today. A `Failed` row spends an attempt, waits by the normal delays and becomes a dead
  letter. That holds for a missing binding (W7) and for a full queue.
- A row that this process cannot send at all (an unknown type, a message that is too large): it is handled as in the retry lane. It
  says nothing about the destination, so the pause goes on and the next probe takes another row.
- The broker is silent: nothing changes, and the next probe comes after 1 s.
- No marked row is found: **the pause ends.** Otherwise a destination without waiting rows would stay paused and raise the alert. If
  it still hangs, its next message starts a new pause after 1 s.

One loop does all of this. In each turn a destination gets one probe or one batch of its release, so a long release does not hold
back the probes of the others.

**Rule 8, the sweep.** Dispatchers know nothing of each other's pauses. At its start and then every 60 s each process makes one
early claim for **every marked row whose destination it does not pause itself**. If it finds some, it releases them as in rule 7.

- *Two dispatchers disagree:* the rows that one puts off are sent by the other, also when that one never used the destination.
- *A restart:* the pause is lost. The first sweep finds the rows. If the destination still hangs, rules 1 and 2 pause it again.
- *Two dispatchers agree:* each sends one probe per minute at most. `SKIP LOCKED` gives them different rows.
- *A process ends for good:* its rows are found by the same sweep, or come back at their time.

**What a user sees when a destination never comes back:** its messages wait and never become dead letters (decided, W13). The same
holds for a type whose only message is a bad one. The alert of section 7 tells the operator.

### What the numbers come from

| Number | Reason | Mark |
|---|---|---|
| 1 s limit | The pause must start before 32 messages are unanswered on a channel. The slowest healthy confirmation, also while a queue changes its leader, is not measured. | proposed |
| 5 s to 60 s between probes | At most one message in flight per minute and process. The release is late by 60 s at most. | proposed |
| 15 minutes at first | 1.0 updates for each row on average and 2 at most, against 5.9 to 6.8 for a time that ends with the pause | run, guide |
| 60 s sweep | Bounds the delay when dispatchers disagree, up to 100,000 waiting rows ([section 7](#7-what-changes-in-the-library)) | proposed |
| Half of the batch limit | Leaves room for the questions and for later sends of the batch | proposed |

## 5. Each transport

| Publisher | Destination | Path question | Broker question | What cannot be seen, or is different |
|---|---|---|---|---|
| **RabbitMQ 0.9.1** | exchange and routing key; a user's function maps several keys to one name | `BasicQos` on the message's own channel. It answered in 2 ms beside a queue that hung, and not at all on a held channel (run, T1). | First `BasicQos` on a channel without messages. If only that one is silent too, a check message on a new connection: to the default exchange, with a queue name that does not exist. Any answer counts, also a refusal. It is returned **and** confirmed when all is well, also beside a hanging queue, and gets no answer during a memory alarm (run, B1). | Several keys on one queue, unless they are mapped. An exchange bound to several queues: the confirmation should wait for all of them, so the whole type is paused, and the healthy queues get the copies too (not run). A memory alarm comes as `ConnectionBlocked`, but only after the first publish on that connection (run, B1), and stays an `Outage`. `BasicQos` on a new connection answers during an alarm, a message does not (run, B1), so the last question is a message. |
| **RabbitMQ AMQP 1.0** | the target address | A message to an address without a queue, on a link that was opened at the start. It comes back as `Released` when all is well, and not at all while a new link holds the connection (run, T1). `GetQueueInfoAsync` is **not** a path question: it answered in 20 ms while the connection was held (run, T1). | The same check message on a new connection. `Released` beside a hanging queue, no answer during a memory alarm (run, B2). | As above. A held link holds the whole connection, so destinations go over the side connection one after the other, and a held side connection is replaced. Suspects go before probes. The publisher has no handling of a memory alarm today (read), and the client shows nothing of it (run, B2). |
| **NATS JetStream** | the subject; the user maps subjects to the stream | `PingAsync` on the connection (run, B3) | **Open, the owner decides** ([section 15](#15-trials-with-the-bare-clients)). Only a message to a check stream told the cases apart. | One connection, no channels, and no held path was seen. The ping answers in every case, and account info said "ok" while nothing could be stored (run, B3). A stream without a leader is silent for 11 to 21 s and then gives an error in milliseconds, so it seldom reaches the limit. |
| **Kafka** (both clients) | the topic | none known | **Open, the owner decides** ([section 15](#15-trials-with-the-bare-clients)). A request for metadata is not enough: it answers in milliseconds while nothing can be stored (run, B4). | **One partition without a leader.** The others of the topic answer, so its messages count as their own failure and are charged, as today. A send cannot be taken back: the client delivers it later, up to 20 s with the defaults (read), so it can arrive after a newer message. |
| **MassTransit bus, Wolverine bus** | not known to this library | none | none | The bus hides channel, connection and destination, and repeats a send itself. **Not supported:** the start fails with a clear text when isolation is on. Alternative A applies. |
| **A publisher of your own** | the type, unless it says otherwise | what it offers | what it offers | Without the new interface the start fails in the same way. |

Rules for the publishers in detail:

- **The limit is a time to ask, not a cancellation.** Once the client has the message, the send stays in the client. On AMQP 0.9.1
  the publisher already keeps count of sends that nobody waits for, and a late confirmation brings the destination back (read,
  `RabbitMqConfirmedChannel.cs:68`).
- **Never more than 31 unanswered messages on a channel, of all destinations together** (decided, O3). With 33 for one queue the
  connection stands still (run, guide), and the publisher does not know which destinations share a queue.
  Today the publisher refuses only after a send has passed its limit (read). With isolation on it takes the next channel before
  that, and waits when none is free. The defaults, 16 in flight for each lane over 4 channels, stay far below (calculated).
- **The probes do not add up on the shared connection.** They run on the side connection. 45 unanswered messages there did not
  disturb the main connection (run, T1). The publisher replaces a side channel before the 32nd.
- **A held channel does not close.** The broker did not answer the close within 5 s (run, T1), so the publisher must replace it
  without waiting. It closes the old channel once the last message on it is answered or the channel shuts down.
- **A connection that stands still is replaced at once.** That is the case when the message's channel and the empty channel are both
  silent and only the new connection answers. Opening one more channel there would hang too.
- **The publisher must be able to open connections.** Today `CreateAsync` takes one connection of the caller, and
  `AddRabbitMqOutboxPublisher` promises never to call `connect` again after the first success (read). With isolation on, `connect`
  is called again for the side connection and for each replacement, and must return a new connection each time. The documentation
  says so. If it returns the same one, the publisher reports that as an error. `CreateAsync` gets an overload that takes such a
  function. With the overload that takes a connection, isolation is not supported.
- **Probes and overdue sends do not hold back others.** `PublishAloneAsync` waits until no send is active (read,
  `RabbitMqOutboxPublisher.cs`). Probes do not count there, and a send stops counting when its limit ends.
- **Replaced channels have a limit.** A replaced channel stays open at the broker until the hang ends. At most 4 of them may be
  open on one connection (proposed, as many as the default of shared channels). At the next one the publisher replaces the whole
  connection, and the old one takes its channels and all its unanswered messages with it. The healthy messages in flight on it are
  sent again, at most 16 for each lane. A connection is replaced at most once in 5 s, and until then the sends give `Outage`.
- **Abandoned confirmations have a limit too:** the present one of 16 on a channel (read, `RabbitMqConfirmedChannel.cs:68`). A
  channel that reaches it counts as held. So one connection holds at most 4 x 16 of them on replaced channels (calculated).
- **Each channel and link has a generation number, and each send keeps the one it was sent on.** The delivery tags of a new channel
  start at 1 again, so a confirmation counts only for a send of its own generation. An answer completes its
  row only until the publish call returns. After that it changes no row and ends no pause. It gives the answer time for rule 1 if it
  is of the present generation, and it makes the next probe start at once. Without that answer time a destination that always
  confirms after 6 s would be paused for ever, because each probe would give up after 5 s.
- **Batch paths and isolation exclude each other.** `BatchPublish` and `IOutboxBatchPublisher` have one limit for the whole batch
  (read), so one hanging message would mark all others. Section 6 says which one counts.

## 6. Settings

| Setting | Default | Meaning |
|---|---|---|
| `OutboxOptions.DestinationTimeout` | `null` | The limit of rule 1. 1 s is the recommended value. The three cases stand below. |
| `OutboxOptions.DestinationForType` | the publisher's own | A function from type id to a name. For several routing keys that lead to one queue. |

| `DestinationTimeout` | What happens |
|---|---|
| `null` (not set) | **The library decides.** Off until test 16 has passed. After that 1 s with a RabbitMQ publisher that can open connections, and off in every other case: `BatchPublish` is on, a bus publisher, NATS, Kafka, a publisher of your own. The start never fails. |
| Zero | **Off**, always. Everything works as today. |
| 100 ms up to half of `PublishBatchTimeout` | **On.** The start fails with a clear text when the publisher or the store cannot support it, and when `BatchPublish` is on. |

The start fails through a check that runs when the host starts, like the present one for the wire formats (read,
`OutboxWireFormatsCheck`). The dispatcher itself is made at the first batch (read, `OutboxPipeline.cs`). An error there would only
be logged and repeated.

A broker whose normal confirmations take longer than half of `PublishBatchTimeout` needs isolation off.

The other numbers (15 minutes, 1 hour, 5 s to 60 s, 60 s) are constants until somebody needs another value. Isolation takes one
database connection more in each process, for the early claim (so the pool and the held lanes of the dispatch settings grow by
one), and one more connection to the broker, for the side connection. `ChargeUnavailableAfter` keeps its meaning for a silent
broker.

**Off by default** (decided, question O1, for good on 2026-12-30): the cost without a fault is not
measured, two publishers cannot support it, and a broker whose normal confirmations take longer than the limit would be asked and
paused without need.

## 7. What changes in the library

- **Schema: none.** The pause uses `next_retry_at`, `error` and `retry_count`. An older version that runs beside the new one sees
  rows that wait for a retry, and sends them when they are due. It never sees a row that it could take for a new one. But when such
  a row is due and the destination still hangs, the older version charges an attempt if the row has spent one before, and otherwise
  replaces the mark (read, `OutboxDispatcher.cs`). So **switch isolation on only when every dispatcher has the new version.**
- **Dispatcher:** one more result, *put off*. It is stored in both lanes without an attempt and does not set
  `PublisherUnavailable`, which would stop the drain (read, `OutboxDispatcher.cs:294`). The result of a batch counts these rows
  apart. Without that, a batch of only such rows after a short outage would keep `outbox-broker` unhealthy (read,
  `OutboxBackgroundService.TrackStateOutage`), and `outbox.messages_deferred` would count them too.
- **Publisher:** one optional interface with one call. It gets the limit and whether the send is a probe, and returns published,
  failed, `Outage`, or the new *no answer*. The questions, the replaced path and the side connection stay inside the publisher.
- **Store:** one optional interface for the early claim, in both layouts and in the schema of step 5.7: the statement of the retry
  lane with `next_retry_at > statement_timestamp()` and a condition on the mark. For a probe and a release that is `error = <mark>`,
  for the sweep it is *any mark except those of my own pauses*. The mark is no part of an index, so each claim walks the present
  index in the order of `(next_retry_at, id)`:
  - It starts behind the last row that the one before looked at, also when that row did not fit. Both columns count, because many
    rows can have the same time.
  - It looks at 100,000 rows at most, and goes on from there in its next turn. So no claim reads the whole of a large backlog. With
    more waiting rows than that the sweep needs several minutes for one round, and a row is then found by its time at the latest.
  - The mark and the name it is compared with go through the same cut and repair of the error text (`OutboxErrorText.ForStorage`).
    The name of a type's destination is asked for once and kept.
- **A loop of its own for the early claim.** It must not run in the retry loop, which would then wait for the probe.

| Sign | Name | Content |
|---|---|---|
| Gauge | `outbox.destinations_paused` | For each paused destination and process, the seconds since the pause started. **Alert above 300** (decided, W13). A restart starts it again. |
| Gauge | `outbox.messages_paused` | Marked rows, counted up to 10,001, read with the sweep. Today such rows count neither in `outbox.oldest_pending_age` nor in the backlog (read). |
| Counter | `outbox.messages_put_off` | Rows put off, by destination |
| Counter | `outbox.early_claims` | By result: confirmed, failed, no answer, empty |
| Counter | `outbox.paths_replaced` | Held channels or connections. Comes with 6.3, because only a publisher replaces a path; so does its log line. |
| Log, warning | `Destination {Destination} does not answer, the broker does. Its messages wait.` | Once at the start of a pause, and every 5 minutes |
| Log, information | `Destination {Destination} answers again after {Duration}.` | Once at the end |
| Log, warning | `A channel gave no answer for {Duration} and was replaced.` | Each time |
| Health | `outbox-broker` | *Degraded* after 5 minutes of a pause, with the names. Never *Unhealthy*: a restart does not help. |

The destination name is a tag. There is at most one for each type id that the process has sent.

## 8. Second copies, load and order

- **A hang costs second copies only for messages in flight.** At the start those are at most 16 for each lane and process. During
  the pause it is one for each probe: about 12 in ten minutes for each process (calculated). Today each row can be sent 5 times.
- **A healthy row is sent twice** when it was on a held path that is replaced. That is at most the number of its messages in
  flight.
- **Consumers need the inbox** or another way to drop copies, as today.
- **Updates.** 3,000 paused messages per second for ten minutes are 1.8 million updates (calculated). None is a cheap HOT update.
- **A pause longer than 15 minutes** puts each row off again when it is due, and these repeats add up. At 3,000 paused messages per
  second (all calculated):

  | | 15 minutes each time | 15 minutes, then 1 hour (decided) |
  |---|---|---|
  | Repeats per second in the last quarter of the first hour | 9,000 | 3,000 |
  | All updates in the first hour | 27 million | 19 million |
  | Repeats per second after 4 hours | about 45,000 | about 12,000 |

  Normal retries share the lane with the repeats. A lane that cannot keep up handles both late. Part 6.6 measures it.
- **The way back.** Batches of 100 follow each other in one loop. If the pause was long, normal retries of the same time also
  bring rows back. The speed is not measured.
- **Order.** After a release new messages go out at once and the waiting ones beside them. Within the waiting ones the order is
  roughly that of the time they were put off.
- **The guide must also say:**
  - A dead letter that is replayed during a pause is put off again and is then no longer counted as due. Look at
    `outbox.messages_paused` before replaying more.
  - A pause can last longer than the inbox keeps its rows. A message that was sent before the pause and never confirmed can then
    have its effect twice.
  - Rows that wait keep their partition from being dropped.

## 9. Trials

The real dispatcher and store of `48d560e`, copied to a folder outside the repository, with rules 1 to 8 in a trial publisher and
a small change in the dispatcher and the store. PostgreSQL 18. Four types, about 50 rows per second for each of the two busy ones.
The machine was loaded, so there are no speed figures. The times of 15 minutes and 60 s were cut to a tenth. T1 to T5 used three
RabbitMQ 4.4 nodes. The queue `sick` is a quorum queue with two members, one of them stopped. In T2 to T5 the trial publisher used
the bare client below the real dispatcher, not `RabbitMqOutboxPublisher`.

| | Trial | Result |
|---|---|---|
| T1 | Bare client. One message to `sick`, then healthy ones, on a used and on a new channel; the same on AMQP 1.0 links | Used channel: only `sick` waits, and `BasicQos` on that channel answers in 2 ms. New channel: the healthy messages behind it wait 65 s, `BasicQos` there does not answer, but on another channel it does. A channel of its own, or 45 messages on a connection of its own, disturb nobody. AMQP 1.0: section 5. |
| T2 | **The guide's candidate**, one dispatcher, restarted while the majority is gone, 40 s | **Healthy types stop.** All three destinations were paused. The oldest healthy row was 40 s old at the end. 1,972 healthy rows were open. |
| T3 | **The recommended rules**, the same fault | Only `sick` was paused. The oldest healthy row was 1.8 s old at the start and 0.1 s after that. None was open at the end. |
| T4 | The recommended rules, `Split`, two dispatchers, no restart | Oldest healthy row 1.3 s, then below 0.1 s. Each dispatcher paused `sick` once. The guide's candidate does as well here: used channels are not held. |
| T5 | As T3, but the first messages were forced onto new shared channels, so rule 6 did not protect them | The held paths were replaced (10 sends met one). Only `sick` was paused. Oldest healthy row 3.6 s, then 0.1 s. |
| T2 to T5 | All rows, checked against the messages in the queues | Each of about 4,400 rows arrived. 8 to 19 second copies in each trial. No attempt spent. 1.0 updates on average for a row that was put off, at most 2. The rest was sent about 5 s after the last new row in T3 to T5, and 10 s after in T2. |
| T6 | Imitated broker that takes messages and never confirms. Hang of 40 s. One dispatcher on `SingleTable`, two on `Split`; rows with two spent attempts; normal retries. | No healthy row older than 0.5 s after the first 3 s. Attempts unchanged. A normal retry waited at most 1.0 s past its time, which is the poll interval. All sent. 8 and 17 second copies. |
| T7 | As T6 on `Split`, both dispatchers restarted in the hang | All sent, attempts unchanged, 38 second copies |
| T8 | 200 rows of the hanging type first, 800 healthy ones behind | All 800 sent after 1.7 s. Today this is the full stop. |
| T9 | Every confirmation takes 3 s, for 40 s | Each type was paused once, then rule 1 raised the limits. No attempt spent, all sent, 11 second copies. The lane was slow, as it must be without isolation too (calculated). |
| T10 | Two dispatchers, the first never gets an answer for one type | All sent, no attempt spent. The oldest open row was 6.2 s old, with the sweep every 6 s. **Without the sweep** 145 rows were still open 116 s after the last new row, because the first dispatcher put them off again. With a crash of the first dispatcher: all sent after 3.2 s. |
| T11 | One bad message among good ones, and one that is the only one of its type | The first spent 2 attempts in 60 s, and its type was not paused. The second was sent 7 times in about 65 s with the shortened times and spent none (W13). |
| T12 | 20 total stops of 0.3 to 4 s, ten types, 76,410 rows | No pause, no attempt spent, all sent, 64 second copies |

In T6 to T12 no row was stored as published without a confirmation.

**Not proven:**

- **Speed**, on a quiet Linux host, with and without a fault. Part 6.6 ran on a shared cloud VM at 10/s and gave leads only
  ([section 16](#16-long-hang-checks-part-66)); the 100 ms verdict at 500/s waits for a quiet Linux machine.
- **AMQP 1.0, NATS, Kafka below the dispatcher.** Only their questions were run, with the bare clients (section 15).
- **A hang longer than 40 s at full rate.** Part 6.6 ran 10-minute and 16-minute hangs on RabbitMQ 0.9.1 at 10/s on a shared
  VM with the real 15-minute, 1-hour, 5 s to 60 s probe and 60 s sweep times, proving the second round (58 rows put off for
  1 hour), zero lost events, zero spent attempts and zero dead letters ([section 16](#16-long-hang-checks-part-66)). A replaced
  side channel before the 32nd message and full-rate load during a long pause were not run.
- **The full limit in the retry lane** (rule 2, third line). In T9 no row was charged with or without it. It is a precaution.
- **The start point of the early claim** (section 7). The guide's run without one read about 5,000 pages behind 300,000 rows of
  another paused destination.
- **A connection that stands still** after 33 messages: that a new connection answers is known (run, guide), the replacement under
  the dispatcher is not run.
- **The limit of 31 at the start of the send**, and the mapping of several keys to one queue.
- **The corrections after the reviews** (section 14). T5 comes close to the new rule 6: its first messages went to new shared
  channels, and the held paths were replaced. Test 9 must show it again with the new rule.
- **The check message below the dispatcher.** With the bare clients it works, also during a memory alarm (section 15).

## 10. Statements of the guide that are out of date

| Guide, section 5 | Now |
|---|---|
| The probe on AMQP 0.9.1 is `BasicQos` "on a channel that carries no messages" | It cannot see a held channel, so healthy types are paused after a restart (run, T1 and T2). It is only the second question. |
| The probe on AMQP 1.0 is `GetQueueInfoAsync` | The same: it answered while the connection was held (run, T1). |
| "A design that opens new channels or links to help can make it worse" | True for the shared connection. On a connection of its own it is the cure (run, T1 and T3). |
| Failed early claims reach the limit "after about 17 minutes with one channel, after about 2 hours with the default of 4" | Calculated before the repair. The publisher now refuses at 31 for a destination, or at 16 abandoned messages on a channel (read, `RabbitMqConfirmedChannel.cs:68`). With rule 7 they are not on the shared channels at all. |
| A new connection "must be asked first" before an `Outage` on AMQP 0.9.1 | Only when both the path and an empty channel are silent. |
| Dead letters "after about 15 minutes" | 12 min 35 s of waits, plus up to 30 s for each of 5 attempts (calculated from the present defaults): at most about 15 minutes. |
| "There is no decided design" | This document, decided on 2026-12-29. The guide links to it. |

The line numbers that D4 of the adoption design gives for `RabbitMqConfirmedChannel.cs` are those of before the repairs.

## 11. Tests that prove it

All on both layouts, unless a line says otherwise.

| | Test | The fault it must find |
|---|---|---|
| 1 | A first batch of only hanging rows, 800 healthy ones behind it; also with the longest allowed limit, and after a short outage | The full stop: a batch that is put off counts as an outage and ends the drain, or no time is left for the questions; `outbox-broker` stays unhealthy |
| 2 | A hang beside healthy types that starts while 16 sends are in flight, with rows that spent attempts before; also in a schema of its own | An attempt spent by a pause or by the start of the hang; a fresh row sent during the pause; a normal retry that waits behind the probe; a silent probe that writes |
| 3 | 20 short total stops of the broker; on RabbitMQ also a memory alarm, before and after the connection opens | A pause although the broker was silent |
| 4 | A broker that confirms after 3 s, and one after 6 s | Healthy rows that lose attempts or stay paused for ever |
| 5 | One bad message among good ones; one that is the only one of its type | A whole destination paused for one message; a bad message that never reaches the dead letters although others are answered |
| 6 | Two dispatchers, one of them without a way to the destination; also with a single row, and the other one never used the destination | Rows that wait 15 minutes although the other could send them |
| 7 | A restart, and a crash, during the pause | Rows left behind |
| 8 | A confirmation that comes after the limit; a send that still waits for the client at the limit | A row stored as published by another send, or lost; a message sent with the bytes of a later batch |
| 9 | Three RabbitMQ nodes, a queue without a majority, a restart during the fault | Healthy types paused, because one new channel is held |
| 10 | The same with the queue lost while the process runs, on used channels, for ten minutes | More than 31 unanswered messages on a channel |
| 11 | Three routing keys for one queue, with and without `DestinationForType` | A connection that stands still, in both cases |
| 12 | Tests 9 and 10 on AMQP 1.0; test 2 on NATS and on both Kafka clients | A question that the transport does not answer as described |
| 13 | A paused destination with 300,000 waiting rows of another one, pages counted for the probe, the release and an empty sweep; many rows with the same time | An early claim that reads all waiting rows each time, or skips some |
| 14 | Each line of the table in section 6, with a bus publisher and with `BatchPublish` | A setting that is silently ignored; a start that fails although nothing was set |
| 15 | An older version beside the new one, during a pause and past the time of the rows (one layout) | Rows that the older version sends early or never. For the attempts it documents the limit of section 7. |
| 16 | **Not run** (decided on 2026-12-30). No fault, isolation on and off, in the harness of step 4, judged by the rule under O1 | A speed loss above the noise |
| 17 | Rule 7: the first probe gets silence, a missing binding, a full queue, a message that is too large, no row at all | A missing binding that stays paused for ever, a silent destination that spends attempts, or an alert for a destination without waiting rows |
| 18 | More held paths than the limit, one after the other; then late confirmations of the old channels | Channels or messages in flight that grow without a limit; a row completed by the confirmation of another one |

## 12. Parts

Each part is a change of its own and leaves a library that works. Sizes are proposed: S is up to 200 lines without tests, M up to
500, L up to 1,000.

| | Part | Needs | Size |
|---|---|---|---|
| 6.1 | Dispatcher: limit, pause, put off, early claim, sweep. Store: the early claim in both layouts. The three cases of the setting and the check at the start. Tests 1 to 8, 13 to 15 and 17 with an imitated publisher, and the present allocation test with isolation on. | nothing | L |
| 6.2 | Metrics, logs, health, texts for the operator, the alert. One test for the health check and the alert value. | 6.1 | S |
| 6.3 | RabbitMQ 0.9.1: the trial of the check message is done (section 15). Path question, side connection, replaced channels, at most 31. Tests 9 to 11 on three nodes, and test 18. | 6.1 | L |
| 6.4 | RabbitMQ AMQP 1.0: the trial is done too. Check link, side connection. Test 12. | 6.3 | M |
| 6.5 | NATS and both Kafka clients. The trial is done (section 15). The owner decides about the broker question of each before it is built. Then test 12. | 6.1 | M |
| 6.6 | Ten-minute hang in the harness of step 4: the 100 ms limit counts for the whole ten minutes, and the oldest healthy message of the first 10 s is reported too. A hang of more than 15 minutes under load, until the consumer has the last row. Without test 16. | 6.3 and step 4 | M |

6.1 to 6.3 give the value for the reference broker (W5). 6.4 and 6.5 can follow in any order. **Changed on
2026-12-30:** 0.3.0 has 6.1 to 6.3 and 6.6. 6.4 and 6.5 come after it, without a breaking change.

## 13. Questions for the owner

**All answered on 2026-12-29: in each case the recommended option.** After the reviews the owner extended O3 and O6 on 2026-12-30.

Each question first says what happens, then what the numbers assume. "Now" is the behaviour of today. The recommendation comes last.

### O1. Is isolation on or off when nobody sets it?

**What happens.** An application updates the library and changes no setting. Later one queue stops confirming, and the broker is
otherwise healthy.

**Assumed.** One dispatcher, the default of 16 sends at once, about 1,000 waiting rows, the hanging ones in front. The figures are
from runs on a loaded developer machine, with an imitated broker for the second one.

| Option | Effect |
|---|---|
| **Off** (now) | The lane stops: none of 980 healthy messages was sent in 18 s (run, guide). Nobody's sending changes with the update. |
| **On for each publisher that supports it** | All 800 healthy messages were sent after 1.7 s (run, T8). The sending of every such application changes, each process takes one more connection to the database and one to the broker, and the cost without a fault is not measured. |
| **Off, with a warning in the log at the start** | As off, but the operator learns of the setting. One more line for everybody who is content. |

**The rule for test 16**, written before it runs (proposed): a quiet Linux machine, both layouts, RabbitMQ 0.9.1 and AMQP 1.0, the
runs with and without isolation in turn, exactly 10 pairs for each cell (as in step 4), and the order swapped in every second pair.
*No loss* means in every cell: the 95% bound of the loss of speed is at most 3%, the 95% bound of the extra p99 from commit to
handler is at most 5 ms (the limit of the harness for two equal builds), and there was no pause and no spent attempt. A bound above
a limit is a loss when the mean is above it too. Otherwise the test is undecided, and the default stays off. Pairs are never added
to a series that has ended, because that makes a pass by chance more likely. A new try is a new series.

**Recommended:** off until test 16 has run. With no loss, on for RabbitMQ before the release. With a loss, off with the warning.

**Changed by the owner on 2026-12-30:** off, and test 16 is not run. Also with no loss, "on" would give every application one more
database connection and could change the order of its events, and only some setups gain from it. The rule for test 16 above stays as
the record of what would have been measured.

### O2. After how long does a send without an answer lead to the questions?

**What happens.** The dispatcher sends a message and gets no confirmation. After this time it asks the path and the broker, and
the destination may be paused.

**Assumed.** Batches of 100, one hanging row in a batch before the pause starts. How long a healthy quorum queue is silent while it
changes its leader is not measured.

| Option | Effect |
|---|---|
| **No such limit** (now) | Each batch with a hanging row lasts 30 s, about 3 messages per second (calculated) |
| **1 s** | The batch lasts about 1 s longer, once for each pause. A change of the leader that takes longer starts a pause of about 5 s, which costs one update for each row and no attempt. |
| **5 s** | The batch lasts about 5 s longer, once for each pause. Fewer pauses by a change of the leader. |

**Recommended:** 1 s.

### O3. Several routes lead to one queue: who says so?

**What happens.** Types A, B and C have a route each, and all three routes end in the same queue. The queue hangs. The library
sees three destinations and counts up to 31 unanswered messages for each. The connection stands still after 33 on one channel.

**Assumed.** RabbitMQ, a quorum queue without a majority. The 33 are from a run (run, guide); three routes together were not run.
With the MassTransit and Wolverine wire formats this is the normal case: each type has an exchange of its own and the routing key
is empty, so the *exchange* tells the routes apart and not the key. Therefore the function takes the type and not the key.

| Option | Effect |
|---|---|
| **Nobody** (now, there are no destinations) | Three routes can put 93 messages on one queue, and the connection can stand still |
| **The user names it with `DestinationForType`** | One pause for all three. A user who does not know the setting has the effect of the first line. |
| **The library asks the broker for the bindings** | Nothing to set. Needs the management interface, its address and its rights, and the bindings can change later. |
| **Count the limit of 31 for the whole channel** | The connection cannot stand still, whatever is bound. With 4 channels at most 124 messages are in flight, and three routes are found and paused one after the other. |

**Recommended:** the user names it, with a warning in the guide.

**Extended on 2026-12-30:** the last line is built as well. The name gives one pause for all three routes, and the limit protects
the connection when the name is missing. The defaults stay below 124 (calculated); with more in flight, raise `ChannelCount`.

### O4. What does isolation do with the MassTransit and Wolverine bus publishers?

**What happens.** An application sends through the bus of MassTransit or Wolverine and switches isolation on. The bus shows neither
the channel nor the destination, so no question can be asked.

**Assumed.** The figures for the second option are from 20 short total stops of a broker (run, guide).

| Option | Effect |
|---|---|
| **The setting does not exist** (now) | A hanging queue stops the lane; alternative A is the only help |
| **The start fails with a clear text** | Nobody believes in a protection that is not there. The user must remove the setting or change the publisher. |
| **Pause without a question to the broker** | Pauses wrongly in 3 to 9 of 20 total stops |
| **Ignore the setting and log a warning** | The application runs, and the warning is easy to miss |

**Recommended:** the start fails.

### O5. One Kafka partition has no leader

**What happens.** A topic has several partitions, and one of them takes no messages for minutes. The others answer, so the topic is
not paused.

**Assumed.** Isolation is on, the present retry delays and 5 attempts. Not run on Kafka.

| Option | Effect |
|---|---|
| **As now** | The messages for that partition spend attempts and are dead letters after about 13 minutes (calculated). They must be replayed by hand. |
| **The partition is part of the destination** | They wait as in every other pause. The library must know the partition before the send, but the clients choose it, so the library would have to choose it for them. |

**Recommended:** as now, and the guide says so.

### O6. For how long is a row of a paused destination put off?

**What happens.** A destination is paused, and each new row for it gets a time in the future. Normally the early claim fetches it
when the pause ends. The time counts only when nobody looks for the row, or when the pause lasts longer.

**Assumed.** 3,000 paused messages per second, as in section 8, and a pause of one hour, so 10.8 million rows. The updates are
calculated, not measured.

| Option | Effect |
|---|---|
| **There is no pause** (now) | With `ChargeUnavailableAfter` each row is tried 5 times and is then a dead letter |
| **15 minutes** | A row of the first minutes is updated 4 times in that hour. A row that nobody looks for is late by 15 minutes. |
| **1 hour** | Each row is updated about once. A row that nobody looks for is late by an hour. |

**Recommended:** 15 minutes.

**Extended on 2026-12-30:** 15 minutes, and 1 hour for a row whose event is older than 15 minutes. The table above left out that the
repeats of all rows add up ([section 8](#8-second-copies-load-and-order)). A row that nobody looks for can then be late by an hour.
One review proposed 15, 30 and then 60 minutes; this is the simpler form of it. The other kept 15 minutes and asked for
measurements.

### Changes while part 6.3 was built

| Design | Built | Reason |
|---|---|---|
| A new overload of `CreateAsync` on the RabbitMQ publisher | An own type, `RabbitMqIsolatingOutboxPublisher` | A publisher over the user's connection then does not implement the interface, so the start fails with a clear text |
| Late answers count only on the present channels | Those of replaced channels report their real time too | They are measured the same way, and the next answer corrects the limit |
| The check message is one of three questions in a row | It goes on in the background when it takes longer than 0.5 s | Batches do not wait for a slow connection; the next message finds the new one |

Test 10 ran for 40 seconds with a probe every second, not for ten minutes with the real times. Part 6.6 has the ten minutes.

## 14. Changes after the two reviews

Two independent reviews of 2026-12-29 found the direction right and named faults to repair before building. Each point was checked
against the code of `89881342`. What was taken is written into the sections above.

| Fault | Repair |
|---|---|
| With a long limit the batch ends before the questions are asked, and the lane stops as today | Rule 1: at most half of the batch, and room for the questions |
| A send that still waits at the limit could read the memory of the next batch | Rule 1: the limit counts from the handover; before it the send is cancelled |
| Healthy rows lose an attempt whenever a queue stops under load | Rule 2: *sent after* |
| A destination that confirms after 6 s stays paused for ever | A late answer gives the answer time |
| A row can wait for ever when one process fails and the other never used the destination | Rule 8: one sweep for every mark |
| The sweep read all waiting rows once for each healthy destination | One claim for each process, at most 100,000 rows |
| A silent probe wrote the same row again and again | It writes nothing |
| A destination without waiting rows stayed paused and raised the alert | The pause ends |
| Seldom used destinations stayed on the side connection for good | Rule 6: only suspects go there |
| A connection that stands still was treated like a held channel | It is replaced at once |
| The RabbitMQ publisher cannot open a second connection | `connect` is called again |
| A memory alarm can look like a hang | The last question is a message, and a trial comes first |
| `null` could not mean both *off* and *default* | Three cases in section 6 |
| The start would not have failed, because the dispatcher is made later | A check at the start |
| A forgotten `DestinationForType` could stop the connection | At most 31 unanswered messages on a channel (O3) |
| The repeats of a long pause add up, which section 8 denied | 1 hour from the second time on (O6) |
| A full queue was said to spend no attempt | It spends one, as today |
| Test 16 could be repeated until it passed | A fixed number of pairs |

**Parts that fell away:** the record of when each destination answered on each channel, the search at the first answer, the 35 s
watch after a release and the gauge `outbox.oldest_paused_age`. The sweep and rule 6 cover them.

**Not taken:**

| Proposal | Reason |
|---|---|
| An average or a maximum of the answer times instead of the last one | A wrong pause costs 5 s and one update, a wrong charge one attempt. Look again if test 4 shows more. |
| Asking the path and the broker at the same time, or twice | If the broker comes back between the questions, the cost is one replaced channel or a pause of 5 s. In 20 short stops it did not happen (run, T12). |
| A reserved, versioned and encoded mark | The mark is only a filter. Before a send the real destination decides. A wrong match costs one early try. |
| A longer limit for some seconds after a release | A second pause costs 5 s and no attempt. Part 6.6 measures the way back. |
| A stored start time of the pause, so that a restart does not reset the alert | It needs a schema change. `outbox.messages_paused` stays above zero across restarts. |
| Leaving Kafka out | The owner wanted all six parts (W27); since 2026-12-30 it comes after 0.3.0. The trial at the start of part 6.5 comes first. |

## 15. Trials with the bare clients

Run on 2026-12-30 for parts 6.3 to 6.5, without the library, each case 3 or 4 times unless it says otherwise. RabbitMQ 4.4.1 on
three nodes with RabbitMQ.Client 7.3.1 and RabbitMQ.AMQP.Client 1.6.0, NATS 2.15.3 on three servers with NATS.Client.JetStream
3.3.2, Kafka 4.4.0 with one controller and three brokers, Confluent.Kafka 2.16.0 and Dekaf 1.29.0. The machine ran other tests too,
so the times are rough and there are no speed figures. "No answer" means none within the wait, 3 s for RabbitMQ.

| | Trial | Result |
|---|---|---|
| B1 | RabbitMQ 0.9.1: a queue without a majority, a held channel, a connection that stands still, a memory alarm | The two questions of section 5 tell the cases apart. During an alarm `BasicQos` still answers on a connection that has not published, so it must not be the last question. 40 unanswered messages on one channel did not stop the connection; after 450 more to a healthy queue on that channel it stood still. |
| B2 | RabbitMQ AMQP 1.0: the same | The check message tells the cases apart. `GetQueueInfoAsync` answers while the connection is held. A new link to a hanging queue held the connection only when that connection had never sent to the queue. |
| B3 | NATS: one server gone, two gone, one disk full, all disks full | `PingAsync` answered always. Account info said "ok" for about 15 s after the majority was lost, and also with all disks full. Stream info named a leader for a stream that stored nothing. A message to a healthy stream was stored in the first and third case and not in the other two. |
| B4 | Kafka: one broker gone (one topic below its minimum), two gone (all topics below it) | Metadata answered in milliseconds in both cases. A message to a healthy topic was stored in the first and refused or timed out in the second. In the first 7 to 9 s nothing was confirmed in either case, because the dead broker still counted as in step. |

**What follows for the parts:**

- **6.3 and 6.4** can be built as section 5 says. On 0.9.1 the check message is returned *and* confirmed: a publisher that reads
  only confirmations sees an ordinary success.
- **6.5, NATS.** The error `NatsNoRespondersException` must count as *not stored*. By rule 7 it is an answer today, and would end a
  pause of a stream that has no leader.
- **6.5, Kafka.** `DescribeTopicsAsync` of the Confluent client must not be used: for a topic without a leader it gave no answer in
  30 s and the client was unusable afterwards. `GetMetadata` gives the same facts. With Dekaf, `DescribeClusterAsync` on a used
  client answered from memory. Some sends of Dekaf ended after 33 s and not after 20 s.

**Two questions for the owner, before part 6.5:**

| | Question | Ways |
|---|---|---|
| O7 | NATS: how does the publisher learn that JetStream as a whole cannot store? | (a) A message to a **check stream** with three replicas that the user creates. The only question that worked. (b) Only `PingAsync`: when nothing can be stored, silent destinations are paused instead of an outage being reported. No attempt is spent for them. (c) No isolation for NATS: a missing leader gives an error by itself after 11 to 21 s, and only a full disk was silent for longer. |
| O8 | Kafka: the same | (a) A message to a **check topic** that the user creates, from a second producer that gives up early. (b) Compare the replicas in step with `min.insync.replicas`: nothing to create, but wrong in the first 7 to 9 s. (c) No isolation for Kafka. |

**Not run:** a disk alarm of RabbitMQ, a server that freezes instead of ending, a cut network, limits of an account or a stream on
NATS, a full disk or a lost controller on Kafka, a check stream or check topic on the broken server, and the cost of a second
producer.

## 16. Long-hang checks (part 6.6)

### What was built

- `benchmarks/Outbox.EndToEnd` gained isolation and hang flags (`--destination-timeout-ms`, `--hang-share-percent`,
  `--hang-after-seconds`, `--hang-duration-seconds`, `--hang-node`, and `OUTBOX_COMPARISON_HANG_AMQP`) using the factory-based
  `AddRabbitMqOutboxPublisher` overload over AMQP 0.9.1. Pause starts are captured synchronously from `LogDestinationPaused`
  alongside metrics and state polling.
- The healthy 3-member quorum queue is led on `qr-r1` (`x-queue-leader-locator=client-local`). The hanging 2-member quorum
  queue is declared through `qr-r3` (port `26674`, `QR_AMQP_R3_PORT`), so stopping `qr-r3` removes its majority while healthy
  queues keep theirs. Before healing `qr-r3`, the harness captures committed hanging put-offs and snapshots first-round and
  second-round paused rows through the partial indexes, proving same-row repeated put-offs before heal.
- `benchmarks/quiet-run.sh --hang` (with `--smoke` and `--plan`) runs both 10-minute (600 s) and 16-minute (960 s) hangs on
  `SingleTable` and `Split` layouts (default `500/s`, `10,000` warm-up, 10% hanging, `--destination-timeout-ms 1000`, 10 s
  before hang, 30 s of load after heal, draining until the last hanging event commits and settles). `QR_SHARED_HOST=1` is
  accepted only with `--hang`. `benchmarks/quiet_run.py` requires all four cases, the `500/s` / `8192 B` / full-duration
  profile, and `preflight.txt` on WSL2 for a quiet-host 100 ms pass. `benchmarks/full-benchmark.sh` adds `hang`.

### Race condition repaired during 6.6 smoke testing

In the first Docker smoke run (`hang-10m-split`), a late confirmation (`AnsweredLate`) arrived before `SaveAsync` committed the
`PutOff` rows. `OutboxIsolation.ProbeAsync` found zero marked rows and ended the pause without starting a release, stranding 35
rows for 50.4 s until the 60 s sweep.

Repaired in `OutboxIsolation.cs` and `OutboxDispatcher.cs`: each probe walk captures the destination's put-off version at page
one, checks pending or newer put-off saves atomically with ending the pause under one lock (`TryEndPauseIfEmpty`), triggers an
immediate release if a save commits after a pause ends, rolls back pending save counts if pause-start callbacks throw, and
marks `saved = true` immediately after the store commit before recording duration metrics. Seven regression tests in
`Princz.Outbox.Test/TestCases/OutboxIsolationTests.cs` guard these paths.

### Shared-host runs (2026-12-30, run)

Host: shared 4-vCPU KVM Linux VM (`Intel Xeon @ 2.00GHz`, 16 GB RAM, kernel `6.18.65`), PostgreSQL 17.11 and three RabbitMQ 4.4
nodes on one disk (`pg_test_fsync` `fdatasync`: `342.182 ops/sec`, `2922 usecs/op`), `max_wal_size 8GB`,
`checkpoint_timeout 5min`, `checkpoint_completion_target 0.9`, 8 KiB JSON, `--destination-timeout-ms 1000`, 10% hanging.
Command: `QR_SHARED_HOST=1 QR_HANG_RATE=10 QR_WARMUP=200 bash benchmarks/quiet-run.sh --hang` (rate lowered to 10/s for the
shared disk; `0` dropped offers across all four runs; `6,400` admitted in each 10 m run and `10,000` in each 16 m run).

`Dup H/B` is duplicate deliveries (healthy / hanging). `Paused/2nd` is the pre-heal snapshot (`Paused` rows / rows with
`next_retry_at > now() + 30 min`). `Put-off B/H` is `outbox.messages_put_off` (hanging / healthy).

| Run | Layout | Hang, s | Healthy p50/p95/p99, ms | 1st 10 s, ms | Wait p99, ms | Dup H/B | Paused/2nd | Put-off B/H | Correct |
|---|---|---|---|---|---|---|---|---|---|
| hang-10m-single | single | 600/601.8 | 17.0 / 67.9 / 517.3 | 1427.1 | 155.0 | 1 / 3 | 602 / 0 | 614 / 21 | fail |
| hang-10m-split | split | 600/600.5 | 16.4 / 56.5 / 429.7 | 1209.7 | 180.2 | 0 / 4 | 600 / 0 | 609 / 0 | pass |
| hang-16m-single | single | 960/960.4 | 18.2 / 336.5 / 3594.4 | 2855.5 | 3440.0 | 19 / 4 | 960 / 58 | 1039 / 100 | fail |
| hang-16m-split | split | 960/960.5 | 17.8 / 92.9 / 571.1 | 1236.3 | 270.7 | 0 / 4 | 960 / 58 | 1039 / 0 | pass |

What these runs show:

- **Counts across all four runs (results):** `connectionsOpened = 2`, `0` lost events, `0` retries (`retriedRowsAtEnd = 0`,
  `messagesRetried = 0`), `0` dead letters (`deadLettersAtEnd = 0`, `messagesFailedPermanently = 0`). After `qr-r3` restarted,
  the pause ended in `8.5` to `12.0 s` and every hanging event (including the 30 s post-heal load window) committed and settled
  by `28.2` to `29.5 s` after heal.
- **Second round (result):** in both 16-minute runs, `58` rows had `next_retry_at > now() + 30 min` before heal and `1,039`
  total hanging put-offs exceeded the `960` hanging messages admitted during the hang (updated harness snapshots also record
  pre-heal first-round rows and pre-heal put-offs directly).
- **Healthy pauses on `SingleTable`:** `hang-10m-single` saw one brief healthy pause (`0.68 s`, 21 healthy put-offs) and
  `hang-16m-single` saw two (max `7.70 s`, 100 healthy put-offs), failing the `healthyDestinationEverPaused` gate on those two
  runs. Both runs also hit heavy shared-disk stalls (`scheduledToProducerCommitMs` max `1615.0 ms` in 10 m and `8826.6 ms` in
  16 m); shared-disk contention delaying RabbitMQ quorum confirms past the 1 s `DestinationTimeout` while `BasicQos` still
  answered from memory is the likely cause, though RabbitMQ WAL sync times were not measured directly. Both `Split` runs had
  zero healthy pauses and passed correctness.
- **Latency (leads only):** all four runs saw `0.58%` to `1.04%` overall CPU steal (`1.49%` to `2.59%` in 10 s windows). The
  `< 100 ms` healthy p99 verdict and the full `500/s` run on both layouts remain for a quiet Linux host via
  `bash benchmarks/quiet-run.sh --hang`.
