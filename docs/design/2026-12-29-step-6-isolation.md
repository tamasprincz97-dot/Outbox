# Step 6: isolation of a destination that hangs

> **Newer version:** [the design, version 2](2026-12-29-design-v2.md) counts where the two differ.
> This document stays for the full design of step 6.

State on 2026-12-29: **decided, and nothing is built.** The owner took the recommended answer to each of the questions O1 to O6 and
wants all six parts of [section 12](#12-parts), after step 5.7. Written against `main` at `48d560e`. It answers
[section 5 of the guide](2026-12-28-steps-3-to-8-guide.md#5-step-6-isolation), which step 6 starts with (W24 in the
[adoption design](2026-12-26-adoption-questions-q5-q30.md)).

Every fact carries a mark. **Run:** seen in a run; "run, guide" means a run that the guide reports, "run, T1" to "run, T12" a
trial of [section 9](#9-trials). **Read:** read in the code of this branch. **Calculated** and **proposed** mean what they say. A
rule without a mark in sections 4 to 8 was proposed and is now decided, but not tested. A **destination** is the place that answers
for a message: a queue, a topic, a stream.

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
| R4 | A pause spends no attempt, and healthy rows spend none because of it. | Rules 2 to 5 |
| R5 | Few updates for each row: 1, and one more for each 15 minutes of pause. | Rule 5 |
| R6 | Both table layouts, and no schema change. | Section 7 |
| R7 | Several dispatchers, also when only one of them sees the hang. | Rule 8 |
| R8 | Every publisher works as today when isolation is off. One that cannot support it says so at the start. | Sections 5 and 6 |
| R9 | A total outage starts no pause. | Rule 2 |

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
- **A side connection** in the publisher for destinations that have not answered lately.

**What is different from the guide's candidate:** the two questions instead of one, the side connection, the full limit in the
retry lane, the limit that follows the answers, and the sweep for rows of other dispatchers. Trials T1, T2 and T10 show why the
first, the second and the last are needed.

### The rules

**Rule 1, the limit.** A send waits for its answer for `DestinationTimeout`, or for three times the last answer time of the same
destination if that is longer, at most `PublishBatchTimeout`. At the limit the publisher asks the path. The send stays open until
the question is answered (at most 0.5 s) and 0.25 s longer. An answer to the message always wins. Only a confirmation counts as
published.

**Rule 2, what silence means.** The first line that fits counts:

| Path answers | Broker answers | Another message of the destination was answered since this send began | Result |
|---|---|---|---|
| no | no | any | `Outage`, as today. No pause, no attempt spent. |
| no | yes | any | **The path is held.** A shared path is replaced and its messages are sent again, now by rule 6. Nothing is paused and nothing is charged. A path that only this destination uses: pause. |
| yes | yes | yes | **The message's own failure.** In the fresh lane it is charged. In the retry lane it first waits for the whole of `PublishBatchTimeout`, as today. |
| yes | yes | no | **Pause** the destination. |

The third line spends at most one attempt on a healthy row when a broker is slow. The later attempts have the full limit, so only
a message that gets no answer for 30 s each time goes on towards a dead letter, as today.

**Rule 3, during a pause.** Rows of the destination are recognised before they are sent. They are put off by rule 5. They cost no
wait. They do not count as an outage, so the drain goes on, also when a whole batch is put off.

**Rule 4, no fresh row is the probe.** Only the early claim sends to a paused destination.

**Rule 5, putting off.** The row goes to the retry lane for a fixed 15 minutes, with the marked error text and an unchanged
attempt count. The dispatcher already does this for rows it defers: it stores `retry_count - 1` and the statement adds 1 (read,
`OutboxDispatcher.cs:303`). If nobody looks for the row, it comes back after 15 minutes.

**Rule 6, the side connection.** A message may use the shared channels when its destination was answered on that channel before,
or anywhere in this process within the last second. Otherwise it goes over the side connection, where each destination has a path
of its own. After a restart, or after a channel was replaced, every destination therefore shows on the side connection that it
answers.

**Rule 7, the probe and the release.** 5 s after the start of the pause, then after 10, 20, 40 and every 60 s, the process claims
one marked row early, in a batch and a transaction of its own, over the side connection, with a limit of 5 s.

- Confirmed: the pause ends. The process claims the marked rows in batches of 1, 10, then 100 until a claim comes back short, and
  looks again for 35 s, because a batch that was open can still add rows. The answer time feeds rule 1.
- No answer, while the broker answers: the row is put off again by rule 5, without an attempt spent. It is now the last in the
  waiting room, so the next probe takes another row.
- A definite refusal (a negative confirmation, or a returned message because no queue is bound): **the destination has
  answered**, so the pause ends as after a confirmation. The probe row and each released row get the result that they get
  today. A `Failed` row spends an attempt, waits by the normal delays and becomes a dead letter, as decided for a missing binding
  (W7). A refusal that spends no attempt today, such as a full queue or a missing exchange, spends none here either.
- A rejection that no retry can change (an unknown type, a message that is too large): the row is handled as today. It says
  nothing about the destination, so the pause goes on and the next probe takes another row at once.
- The broker is silent: nothing changes, and the next probe comes after 1 s.
- No marked row is found: the pause goes on. The next message of the destination is put off and becomes the probe.

**Rule 8, several dispatchers and restarts.** Dispatchers know nothing of each other's pauses.

- *Restart:* the pause is lost and found again by rules 1 and 2. The rows keep their time. When a destination is answered for the
  first time in a process, the process looks for marked rows.
- *Two dispatchers disagree:* every 60 s each process makes the early claim for all destinations that it does not pause and that
  answered within the last 60 s. So the rows that one dispatcher put off are sent by the other, which can reach the destination.
- *Two dispatchers agree:* each sends one probe per minute at most. `SKIP LOCKED` gives them different rows.
- *A process ends for good:* its rows are found by the same sweep, or come back after 15 minutes.

**What a user sees when a destination never comes back:** its messages wait and never become dead letters (decided, W13). The same
holds for a type whose only message is a bad one. The alert of section 7 tells the operator.

### What the numbers come from

| Number | Reason | Mark |
|---|---|---|
| 1 s limit | The pause must start before 32 messages are unanswered on a channel. The slowest healthy confirmation, also while a queue changes its leader, is not measured. | proposed |
| 5 s to 60 s between probes | At most one message in flight per minute and process. The release is late by 60 s at most. | proposed |
| 15 minutes | 1.0 updates for each row on average and 2 at most, against 5.9 to 6.8 for a time that ends with the pause | run, guide |
| 60 s sweep | Bounds the delay when dispatchers disagree | proposed |

## 5. Each transport

| Publisher | Destination | Path question | Broker question | What cannot be seen, or is different |
|---|---|---|---|---|
| **RabbitMQ 0.9.1** | exchange and routing key; a user's function maps several keys to one name | `BasicQos` on the message's own channel. It answered in 2 ms beside a queue that hung, and not at all on a held channel (run, T1). | `BasicQos` on a channel without messages, then on a new connection | Several keys on one queue, unless they are mapped. An exchange bound to several queues: the confirmation should wait for all of them, so the whole type is paused, and the healthy queues get the copies too (not run). A memory alarm comes as `ConnectionBlocked` and stays an `Outage` (read). |
| **RabbitMQ AMQP 1.0** | the target address | A message to an address without a queue, on a link that was opened at the start. It comes back as `Released` when all is well, and not at all while a new link holds the connection (run, T1). `GetQueueInfoAsync` is **not** a path question: it answered in 20 ms while the connection was held (run, T1). | `GetQueueInfoAsync` on the same connection, then on a new one | As above. A held link holds the whole connection, so destinations go over the side connection one after the other, and a held side connection is replaced. |
| **NATS JetStream** | the subject; the user maps subjects to the stream | `PingAsync` on the connection (proposed, not run) | the same | One connection, no channels, so no held path is known. The server's ping says nothing about JetStream as a whole: when all streams have lost their leader, each destination is paused, and no row is charged. |
| **Kafka** (both clients) | the topic | none known | a request for metadata (proposed, not run) | **One partition without a leader.** The others of the topic answer, so its messages count as their own failure and are charged, as today. A send cannot be taken back: the client delivers it later, up to 20 s with the defaults (read), so it can arrive after a newer message. |
| **MassTransit bus, Wolverine bus** | not known to this library | none | none | The bus hides channel, connection and destination, and repeats a send itself. **Not supported:** the start fails with a clear text when isolation is on. Alternative A applies. |
| **A publisher of your own** | the type, unless it says otherwise | what it offers | what it offers | Without the new interface the start fails in the same way. |

Rules for the publishers in detail:

- **The limit is a time to ask, not a cancellation.** The send stays in the client. On AMQP 0.9.1 the publisher already keeps
  count of sends that nobody waits for, and a late confirmation brings the destination back (read,
  `RabbitMqConfirmedChannel.cs:68`).
- **Never more than 31 unanswered messages of one destination on a channel.** With 33 the connection stands still (run, guide).
  Today the publisher refuses only after a send has passed its limit (read). With isolation on it takes the next channel before
  that, and waits when none is free. The defaults, 16 in flight for each lane over 4 channels, stay far below (calculated).
- **The probes do not add up on the shared connection.** They run on the side connection. 45 unanswered messages there did not
  disturb the main connection (run, T1). The publisher replaces a side channel before the 32nd.
- **A held channel does not close.** The broker did not answer the close within 5 s (run, T1), so the publisher must replace it
  without waiting.
- **Replaced channels have a limit.** A replaced channel stays open at the broker until the hang ends. At most 4 of them may be
  open on one connection (proposed, as many as the default of shared channels). At the next one the publisher replaces the whole
  connection, and the old one takes its channels and all its unanswered messages with it. The healthy messages in flight on it are
  sent again, at most 16 for each lane. A connection is replaced at most once in 5 s, and until then the sends give `Outage`.
- **Abandoned confirmations have a limit too:** the present one of 16 on a channel (read, `RabbitMqConfirmedChannel.cs:68`). A
  channel that reaches it counts as held. So one connection holds at most 4 x 16 of them on replaced channels (calculated).
- **Each channel and link has a generation number, and each send keeps the one it was sent on.** The delivery tags of a new channel
  start at 1 again, so a confirmation counts only for a send of its own generation. One of an older generation can still
  complete its own row while the batch of that row is open. Later it changes no row, ends no pause and gives no answer time for
  rule 1. It only makes the next probe start at once.
- **Batch paths are not used while isolation is on.** `BatchPublish` and `IOutboxBatchPublisher` have one limit for the whole
  batch (read), so one hanging message would mark all others.

## 6. Settings

| Setting | Default | Meaning |
|---|---|---|
| `OutboxOptions.DestinationTimeout` | `null` = **off** | The limit of rule 1. 1 s is the recommended value. Isolation is on when it is set. Allowed: 100 ms up to `PublishBatchTimeout`. |
| `OutboxOptions.DestinationForType` | the publisher's own | A function from type id to a name. For several routing keys that lead to one queue. |

The other numbers (15 minutes, 5 s to 60 s, 60 s) are constants until somebody needs another value. Isolation takes one database
connection more in each process, for the early claim, and one more connection to the broker, for the side connection.
`ChargeUnavailableAfter` keeps its meaning for a silent broker.

**Off by default** (decided, question O1): the cost without a fault is not measured, two publishers cannot support it, and a
broker whose normal confirmations take longer than the limit would be asked and paused without need.

## 7. What changes in the library

- **Schema: none.** The pause uses `next_retry_at`, `error` and `retry_count`. An older version that runs beside the new one sees
  rows that wait for a retry, and sends them when they are due. It never sees a row that it could take for a new one.
- **Dispatcher:** one more result, *put off*. It is stored in both lanes without an attempt and does not set
  `PublisherUnavailable`, which would stop the drain (read, `OutboxDispatcher.cs:294`).
- **Publisher:** one optional interface with one call. It gets the limit and whether the send is a probe, and returns published,
  failed, `Outage`, or the new *no answer*. The questions, the replaced path and the side connection stay inside the publisher.
- **Store:** one optional interface for the early claim, in both layouts: the statement of the retry lane with
  `next_retry_at > now AND error = <mark>`. It walks the present index in the order of the time. Each claim of a release starts at
  the time where the last one ended, so rows of other paused destinations are read once and not for each claim.
- **A loop of its own for the early claim.** It must not run in the retry loop, which would then wait for the probe.

| Sign | Name | Content |
|---|---|---|
| Gauge | `outbox.destinations_paused` | 1 for each paused destination and process. **Alert after 5 minutes** (decided, W13). |
| Gauge | `outbox.messages_paused` | Marked rows, counted up to 10,001, read with the sweep |
| Gauge | `outbox.oldest_paused_age` | Age of the oldest marked row. Today such rows count neither in `outbox.oldest_pending_age` nor in the backlog (read). |
| Counter | `outbox.messages_put_off` | Rows put off, by destination |
| Counter | `outbox.early_claims` | By result: confirmed, no answer, empty |
| Counter | `outbox.paths_replaced` | Held channels or connections |
| Log, warning | `Destination {Destination} does not answer, the broker does. Its messages wait.` | Once at the start of a pause, and every 5 minutes |
| Log, information | `Destination {Destination} answers again after {Duration}.` | Once at the end |
| Log, warning | `A channel gave no answer for {Duration} and was replaced.` | Each time |
| Health | the check of the outbox | *Degraded* after 5 minutes of a pause, with the names. Never *Unhealthy*: a restart does not help. |

The destination name is a tag. Its number is bounded by the number of registered types.

## 8. Second copies, load and order

- **A hang costs second copies only for messages in flight.** At the start those are at most 16 for each lane and process. During
  the pause it is one for each probe: about 12 in ten minutes for each process (calculated). Today each row can be sent 5 times.
- **A healthy row is sent twice** when it was on a held path that is replaced. That is at most the number of its messages in
  flight.
- **Consumers need the inbox** or another way to drop copies, as today.
- **Updates.** 3,000 paused messages per second for ten minutes are 1.8 million updates (calculated). None is a cheap HOT update.
- **A pause longer than 15 minutes** puts each row off again when it is due: one more update for each 15 minutes (calculated). The
  retry lane then handles as many rows per second as were put off.
- **The way back.** Batches of 100 follow each other in one loop. If the pause was long, normal retries of the same time also
  bring rows back. The speed is not measured.
- **Order.** After a release new messages go out at once and the waiting ones beside them. Within the waiting ones the order is
  roughly that of the time they were put off.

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

- **Speed**, with and without a fault. The timer for each send, the way back after a long pause and the size of the retry lane
  need the harness of step 4.
- **AMQP 1.0, NATS, Kafka below the dispatcher.** Only the two questions of AMQP 1.0 were run, with the bare client.
- **A hang longer than 40 s.** So the refusal after 65 s, the replaced side channel before the 32nd message and the second round
  after 15 minutes were not seen with these rules.
- **The times.** The trials used a tenth of the 15 minutes, of the 60 s between probes and of the sweep.
- **The full limit in the retry lane** (rule 2, third line). In T9 no row was charged with or without it. It is a precaution.
- **The start point of the early claim** (section 7). The guide's run without one read about 5,000 pages behind 300,000 rows of
  another paused destination.
- **A connection that stands still** after 33 messages: that a new connection answers is known (run, guide), the replacement under
  the dispatcher is not run.
- **The limit of 31 at the start of the send**, and the mapping of several keys to one queue.

## 10. Statements of the guide that are out of date

| Guide, section 5 | Now |
|---|---|
| The probe on AMQP 0.9.1 is `BasicQos` "on a channel that carries no messages" | It cannot see a held channel, so healthy types are paused after a restart (run, T1 and T2). It is only the second question. |
| The probe on AMQP 1.0 is `GetQueueInfoAsync` | The same: it answered while the connection was held (run, T1). |
| "A design that opens new channels or links to help can make it worse" | True for the shared connection. On a connection of its own it is the cure (run, T1 and T3). |
| Failed early claims reach the limit "after about 17 minutes with one channel, after about 2 hours with the default of 4" | Calculated before the repair. The publisher now refuses at 31 for a destination, or at 16 abandoned messages on a channel (read, `RabbitMqConfirmedChannel.cs:68`). With rule 7 they are not on the shared channels at all. |
| A new connection "must be asked first" before an `Outage` on AMQP 0.9.1 | Only when both the path and an empty channel are silent. |
| Dead letters "after about 15 minutes" | 12 min 35 s of waits, plus up to 30 s for each of 5 attempts (calculated from the present defaults): at most about 15 minutes. |
| "There is no decided design" | This document. It is not decided. The guide now links to it. |

The line numbers that D4 of the adoption design gives for `RabbitMqConfirmedChannel.cs` are those of before the repairs.

## 11. Tests that prove it

All on both layouts, unless a line says otherwise.

| | Test | The fault it must find |
|---|---|---|
| 1 | A first batch of only hanging rows, 800 healthy ones behind it | The full stop: a batch that is put off counts as an outage and ends the drain |
| 2 | A hang beside healthy types, with rows that spent attempts before | An attempt spent by a pause; a normal retry that waits behind the probe |
| 3 | 20 short total stops of the broker | A pause although the broker was silent |
| 4 | A broker that confirms after 3 s | Healthy rows that lose attempts or stay paused for ever |
| 5 | One bad message among good ones; one that is the only one of its type | A whole destination paused for one message; a bad message that never reaches the dead letters although others are answered |
| 6 | Two dispatchers, one of them without a way to the destination | Rows that wait 15 minutes although the other could send them |
| 7 | A restart, and a crash, during the pause | Rows left behind |
| 8 | A confirmation that comes after the limit | A row stored as published by another send, or lost |
| 9 | Three RabbitMQ nodes, a queue without a majority, a restart during the fault | Healthy types paused, because one new channel is held |
| 10 | The same with the queue lost while the process runs, on used channels, for ten minutes | More than 31 unanswered messages on a channel |
| 11 | Three routing keys for one queue, with and without `DestinationForType` | A connection that stands still. Without the mapping the test documents the limit. |
| 12 | Tests 9 and 10 on AMQP 1.0; test 2 on NATS and on both Kafka clients | A question that the transport does not answer as described |
| 13 | A paused destination with 300,000 waiting rows of another one, pages counted | An early claim that reads all waiting rows each time |
| 14 | Isolation on with a bus publisher | A setting that is silently ignored |
| 15 | An older version beside the new one, during a pause (one layout) | Rows that the older version sends early or never |
| 16 | No fault, isolation on and off, in the harness of step 4, judged by the rule under O1 | A speed loss above the noise |
| 17 | Rule 7: the first probe gets silence, a missing binding, a full queue, a message that is too large | A missing binding that stays paused for ever, or a silent destination that spends attempts |
| 18 | More held paths than the limit, one after the other; then late confirmations of the old channels | Channels or messages in flight that grow without a limit; a row completed by the confirmation of another one |

## 12. Parts

Each part is a change of its own and leaves a library that works. Sizes are proposed: S is up to 200 lines without tests, M up to
500, L up to 1,000.

| | Part | Needs | Size |
|---|---|---|---|
| 6.1 | Dispatcher: limit, pause, put off, early claim, sweep. Store: the early claim in both layouts. Tests 1 to 8, 13, 15 and 17 with an imitated publisher. | nothing | L |
| 6.2 | Metrics, logs, health, texts for the operator, the alert | 6.1 | S |
| 6.3 | RabbitMQ 0.9.1: path question, side connection, replaced channels, at most 31. Tests 9 to 11 on three nodes, and test 18. | 6.1 | L |
| 6.4 | RabbitMQ AMQP 1.0: check link, side connection. Test 12. | 6.3 | M |
| 6.5 | NATS and both Kafka clients. Test 12. The start fails for the buses (test 14). | 6.1 | M |
| 6.6 | Ten-minute hang in the harness of step 4, and test 16 | 6.3 and step 4 | M |

6.1 to 6.3 give the value for the reference broker (W5). 6.4 and 6.5 can follow in any order. All of them belong to the one
release (W22).

## 13. Questions for the owner

**All answered on 2026-12-29: in each case the recommended option.**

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
runs with and without isolation in turn, at least 5 pairs for each cell, and the order swapped in every second pair. *No loss*
means in every cell: the 95% bound of the loss of speed is at most 3%, the 95% bound of the extra p99 from commit to handler is at
most 5 ms (the limit of the harness for two equal builds), and there was no pause and no spent attempt. A bound above a limit is a
loss when the mean is above it too. Otherwise the test is undecided: run more pairs, and the default stays off until then.

**Recommended:** off until test 16 has run. With no loss, on for RabbitMQ before the release. With a loss, off with the warning.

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
