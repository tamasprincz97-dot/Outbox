# What steps 3 to 8 need

Date: 2026-12-28. Written against `main` at `9d6e6dc5`, which contains step 1. Step 2 is designed and not built.

This guide says, for each later step: what it delivers, what must exist before it starts, which parts it has, which code it
touches, how it is proven, and what only the owner can supply. The reasons and the full rules stay in
[the adoption design](2026-12-26-adoption-questions-q5-q30.md); each step links to its sections. If the two texts differ, the
adoption design counts.

Words used here:

- **Decided:** the owner decided it. The number (for example C10) leads to section 3 of the adoption design.
- **Proposed:** a recommendation, not decided. This includes every split of a step into parts, which is new in this guide.
- **Open:** nobody has decided or measured it yet.

## 1. Overview

| Step | Result for a user | Must exist first | Who holds the key |
|---|---|---|---|
| 3 Wire contract | An unchanged MassTransit consumer reads the messages of this library | Step 2, except for part 3.1 | Development |
| 4 Proof | The promises about speed, memory and outages are measured | Steps 2 and 3, the disk measurement | Owner: machine and start of the runs |
| 5 Switch | A team can move a running service and move it back | Step 3 | Development, with two facts from the owner |
| 6 Isolation | One hanging destination no longer slows the others | A design, which does not exist yet | Owner: one broker for each database, or a shared one |
| 7 Comparison | A fair figure against MassTransit, Wolverine and CAP | Steps 3 and 4 | Owner: machine and start of the runs |
| 8 Transparent integration | Existing publish calls stay as they are | Step 7 passed | Owner: whether it is still wanted |

**What can run side by side (proposed):**

- Part 3.1, the capture of the native producer, needs nothing from step 2. It can start now.
- The disk measurement (step 0) takes minutes and can happen at any time. Without it, step 4 cannot start.
- The missing parts of the test harness for step 4 can be built while step 3 is built. The measured runs cannot: no build and no
  test may run on the machine during a measurement.
- The operator tools of step 5 (parts 5.2 and 5.3) need nothing from steps 3 and 4. Replay of many dead letters is wanted
  before the first production use, so it is a good candidate to come early.
- The design of step 6 can be written at any time. It should be built after step 4, so that its effect on speed can be compared.

**The three things that hold up the most, and that only the owner can supply:** the disk measurement, the names of the first two
or three real applications, and a time window on the measuring machine.

## 2. Step 3: wire contract

**Goal.** Only the producer changes. A MassTransit 8 consumer that was built earlier and is not rebuilt reads every message
and finds the same ids, headers and addresses as before.

**Read first:** [Q12](2026-12-26-adoption-questions-q5-q30.md#q12-the-first-migration-example),
[Q13](2026-12-26-adoption-questions-q5-q30.md#q13-which-identity-survives),
[Q15](2026-12-26-adoption-questions-q5-q30.md#q15-headers-routing-and-serialization),
[Q16](2026-12-26-adoption-questions-q5-q30.md#q16-destination-without-a-binding),
[Q17](2026-12-26-adoption-questions-q5-q30.md#q17-what-a-team-changes-when-it-adopts-the-inbox).

**Needed before the start**

- Step 2 with ordinary message types (step 2, part 1) for everything except part 3.1.
- Room in the calls of step 2 for options such as `MessageId` and headers. This is settled: step 3 adds one overload with an options
  object, and the calls of step 2 keep their meaning ([design of step 2](2026-12-27-step-2-publishing-calls.md#3-the-signatures)).
- A broker for tests that is really used, and an empty one. Some faults show only on one of them.

### Parts (proposed split)

| Part | Content | Needs |
|---|---|---|
| 3.1 Capture | A small MassTransit 8.5 producer and consumer pair, with contracts that do not reference this library. A tool that records body, properties, headers, exchange, routing key and bindings. The consumer is built once and its file hash is recorded. | nothing |
| 3.2 Ids and storage | The `metadata` column in both table layouts, the outside id `MessageId`, and the wire id in every publisher | step 2 |
| 3.3 Content | Native JSON style, correlation, conversation and initiator id, addresses, custom headers, the filter for copied headers, the refusals | 3.1 and 3.2 |
| 3.4 Missing destinations | `AllowNoSubscribers()` for each event type, and the check in the bus publishers | nothing from 3.2 or 3.3 |
| 3.5 Bindings | An optional step that declares the same exchanges and bindings as the native publisher, and never deletes any | 3.1 |
| 3.6 Inbox | Ordinary messages in `InboxFilter<T>`, `InboxConsumer<T>` and `InboxBatchConsumer<T>`, with MassTransit's original message id as the key | step 2 |

Part 3.1 comes first because it decides the format of 3.3. Without it the format would be a guess (decided, A9).

### What each part touches

**3.1 Capture.** One contract holds all common property types, among them `decimal`, nullable, enum, dates, a dictionary, a nested
object and a property whose type is an interface. The capture runs once on the default virtual host and once on a named one,
because the addresses contain it. It records the AMQP type of each header, and it covers MassTransit's raw JSON serializer too.
One case publishes through an interface, `Publish<IOrderPlaced>(order)`: the native message goes to the exchange of the interface,
and only the interface is in its type list (run). The new calls take the runtime type, so such a team sets `EntityName` and `Urns`
to the interface, or declares the binding. `Publish<IOrderPlaced>(new { ... })` has no counterpart: an anonymous type is refused.
The team writes a class or a record that implements the interface, and registers it.

**3.2 Ids and storage.** All of the following belong into one change, because every publisher sends the row id today and must
send the wire id instead:

| Place today | What changes |
|---|---|
| `outbox.sql`, `outbox-split.sql`, `OutboxMessageEntity` | The new column. With `SingleTable` it is in `outbox_messages`, with `Split` in `outbox_message_records`. The lz4 setting must cover it. The SQL that `OutboxSchema.PostCreateSql` and `OutboxSchema.PayloadCompressionSql` return also runs in older migrations, before the column exists, so it must not name the column without a check. |
| The read, insert and COPY statements of both layouts, and every writer (Npgsql writer, units of work, EF Core) | All of them carry the new column. A forgotten writer loses the outside id without an error. |
| The check of the tables at the start | It looks for the new column too. Today it looks only for the tables, so a dispatcher that starts before the migration fails at every read instead of at the start. |
| `RabbitMqConfirmedChannel.cs:305` (returned messages) and `:411` (message id) | Match a return first by the publish number in `MT-Outbox-Seq` **and** the wire id, else by the row id. The number alone never decides. It is sent as a signed 64-bit value, because the client refuses an unsigned one (run). |
| `Amqp10Messages.cs:72` and `:77` (id as UUID and as text), `MassTransitOutboxPublisher.cs:55`, `KafkaDelivery.cs:166`, `KafkaDekafDelivery.cs:35` | Wire id instead of row id |
| `NatsOutboxPublisher.cs:255` and `:268` | `Nats-Msg-Id` keeps the event id. The outside id travels in another header (proposed name: `message-id`). The `id` header of Wolverine's format takes the wire id. Today both come from one variable. |
| `OutboxWireValue.RowId`, and `MassTransitEnvelope` in `OutboxWireFormat.cs:70` | The message id of a wire format is the wire id |
| Every time that is read from an id: `sentTime` in the envelope, `Amqp10Messages.cs:67`, `RabbitMqConfirmedChannel.cs:414` | Stays on the row id |
| `WolverineOutboxPublisher.cs:108` (envelope id and stored trace parent) | Both take the wire id, or the trace is lost |
| The age metric in `InboxProcessor` | The age never comes from an outside id. Messages without a known time are counted. |

If the matching of returned messages is forgotten, a message that the broker returned is saved as published, and is lost. This is
the most dangerous point of step 3. For the same reason the handler for returned messages must never throw: the client swallows the
exception, the confirmation follows, and the row counts as published (run with the client alone). A header of an unexpected type
counts as no number. Today the handler reads only the library's own id and cannot throw.

**3.3 Content.** `MassTransitEnvelope` writes five fields today and copies the stored JSON unchanged. So the native JSON style
is decided when the message is serialized, not when it is sent. **Open:** how an application selects that style. Present users
must not get another format through an upgrade alone. A converter for `decimal` is not enough for that style. The other differences
that a run showed stand in [Q15](2026-12-26-adoption-questions-q5-q30.md#q15-headers-routing-and-serialization).

**3.4 Missing destinations.** The MassTransit bus publisher sets `Mandatory` on RabbitMQ and handles `MessageReturnedException`.
The Wolverine bus publisher reports a missing exchange (reply code 404) as a missing destination. It must look for that code before
it asks whether the endpoint is connected, because Wolverine reports the endpoint as disconnected after a 404 (run). Both must be
released together with `AllowNoSubscribers()`, or present users with events that nobody reads get retries and dead letters after an
upgrade (decided, C10 and C11).

The two direct RabbitMQ publishers need the exception too. On AMQP 0.9.1 an exempt type is sent without the `mandatory` flag. On
AMQP 1.0 a released message on an open link counts as published for such a type (read, not run). The exception is for a named
exchange only. For a destination that names a queue, `AllowNoSubscribers()` is refused at the start, because RabbitMQ then
confirms a message to a queue that does not exist (run: 100 of 100).

**3.5 Bindings.** The step takes the exchanges and bindings from the capture. A type marked `[ExcludeFromTopology]` gets no
exchange, although it stays in the list of message types (run). If an exchange already exists with other settings, the step
stops, shows the broker's error and changes nothing. A consumer of an interface gets its messages only through such a binding.
Without it the message does not reach that consumer, and there is no error.

**3.6 Inbox.** The three classes carry `where T : class, IOutboxEvent` (`InboxFilter.cs:57`, `InboxConsumer.cs:11`,
`InboxBatchConsumer.cs:19`). For messages with `IOutboxEvent` the key stays the id in the body, so existing markers stay valid.
A message without an id is an error, never a silent pass. `InboxProcessor` reads the age from the id today, so it gets one more
overload that takes the sent time. The present calls stay as they are.

### Proof

- The unchanged consumer file, checked by its hash, reads messages of both producers from one queue, also while messages wait.
- Two messages in flight share one outside id, and the broker returns one of them. The other one is stored as published, the
  returned one is not. The broker returns the **later** one, and the test also crosses a multiple of 64 publish numbers. Otherwise
  a match by the id alone can pass by accident.
- Each write path stores an outside id and headers, and each transport sends them.
- An ordinary message is returned while its headers hold an old `MT-Outbox-Seq`.
- An unchanged consumer of raw JSON receives a message and publishes a new one.
- A redelivery with `UseScheduledRedelivery`, one with `UseDelayedRedelivery`, and a message that is moved back from the error queue
  run the effect once.
- An event without a queue: alone, in a full batch of such events, and beside events that were sent. All three end in the same way.
- All of it on both table layouts.

### Open points

| Point | Who | Proposed |
|---|---|---|
| Column type: `jsonb`, `text` or `bytea` | development, before the column is released | `text`. It returns the stored text unchanged, takes a little less space than `jsonb` (run), and can be cast to `jsonb` for a search by hand. |
| What a returned message means for a type without `AllowNoSubscribers()` | owner | `Failed` with retries. The price: after a broker is rebuilt without its queues, events become dead letters after about 12.5 minutes instead of waiting. |
| Does an application use a correlation rule of its own in MassTransit? | owner | It must register the same rule here |
| Does a consumer check a signature over the whole envelope? | owner | Assumed: no. Such messages are refused. |

### Upgrade

Every application with its own `DbContext` needs a migration for the new column. The order is schema, then dispatchers, then
producers. The release notes must say this and the following:

- **A limit for the lock.** The new column needs an exclusive lock for a short time. The migration waits at most 5 seconds for
  it, then fails and changes nothing, as the lz4 change of 0.2.0 does. EF Core generates the statement without a limit. Then one
  open transaction holds up every insert and every claim that comes after it (run: 11.6 s). So the release notes show
  applications with their own `DbContext` how to set the limit.
- **The way back.** Roll back the producers first, and the dispatchers only when no row with an outside id or headers waits. An old
  dispatcher sends such rows without them, and there is no error. Until the new version is back, do not replay dead letters that
  have them, and do not send such published events again.

**Done when** the unchanged consumer passes on a used and on an empty broker, every remaining difference to the native output is on
a written list with a reason, and the chain "receive, change, publish" works with ordinary messages from end to end.

## 3. Step 4: proof

**Goal.** Figures that decide whether the project may state its promises: at most 30 ms extra on average, commit to handler below
100 ms at p99, no dropped, lost or doubled event, and a broker outage of one hour.

**Read first:** [Q21](2026-12-26-adoption-questions-q5-q30.md#q21-the-first-standalone-workload),
[Q22](2026-12-26-adoption-questions-q5-q30.md#q22-the-pass-rule),
[Q23](2026-12-26-adoption-questions-q5-q30.md#q23-the-memory-budget),
[Q25](2026-12-26-adoption-questions-q5-q30.md#q25-waking-a-separate-dispatcher),
[Q27](2026-12-26-adoption-questions-q5-q30.md#q27-outages-and-recovery).

**Needed before the start**

- **The disk measurement (step 0).** It must run on the volume that holds PostgreSQL's WAL. It writes a test file there, and it
  takes minutes:

  ```bash
  pg_test_fsync -f /path/on/the/wal/volume/fsync-test.out
  ```

  Send the whole output, and the result of `SHOW wal_sync_method;`. Only the line of that method counts.
- The production values of `max_wal_size` and `checkpoint_timeout`. With the default `max_wal_size` of 1 GB a checkpoint starts
  about every 108 s at 500 messages per second (calculated), so a steady run of the full path contains the start of one.
- The free disk, with the WAL archive included. At 500 messages per second, published events of one day need 0.2 to 0.4 TB. One hour
  of outage at 3,000 per second needs 46 to 94 GB (calculated).
- The free disk of the broker. The dispatcher empties the outbox faster than the consumer works, so most of the backlog can move
  into the queue: about 15 GB for one hour at 500 per second, and about 88 GB at 3,000 (calculated). RabbitMQ stops its
  publishers when its disk is nearly full.
- A choice of the machine: the tuned WSL2 machine or the Linux server. One series that passes is enough (decided, C7). The
  machine is chosen before the first pair. A series on the other machine after a failed one is a new attempt and needs the
  owner's word.
- Is the production broker a single node or a cluster of three? This decides what the quorum figures are worth, see item 4 below.
- Step 3, for the runs with the unchanged consumer. The runs of the Npgsql path alone do not depend on it.

### What must be built first

| Missing part | Where | Why |
|---|---|---|
| Event ids made when a request is admitted, and kept on a retry | `benchmarks/Outbox.EndToEnd/Program.cs:592` makes all ids before the warm-up | Otherwise the dispatcher searches without its shortcut, which is not the normal case |
| A direct arm: write, commit, send, without an outbox | the harness | "Extra" is a difference, so it needs both sides |
| Checkpoints reported apart from disturbance, with number, reason and WAL bytes | `MeasureDiskAsync` in the harness, `run-quiet-session.ps1` | Today every run with a checkpoint is marked as disturbed, and the script then drops its pair. A checkpoint does not void a pair (Q22). |
| Mean, p99.9 and the bound over pairs | the report | The promise is about a mean, and today's report has none |
| The p99 limit for the wait before the commit, in both halves | the report | It is checked only from the commit to the handler today |
| Allocation counter, with a control that allocates a known amount and stores each array in a static field | the harness | The counter was wrong in 15 of 20 runs. The likely cause is a fault of .NET 10. Without the static field .NET 10 may put the array on the stack, and the counter rightly shows 0 (run). |
| A gauge "wake connected", a line for each reconnect, a counter "work found by the poll" | `OutboxInstrumentation.cs`, the notifiers, and `PollAsync` and `RefreshOldestPendingAgeAsync` in `OutboxBackgroundService` | Without them a run with a lost wake signal looks like a slow run. Both methods wake the worker with the same signal as a commit, so each must leave a mark first. |
| A test of the verdict with made-up pairs, and one pair with a planted delay | the harness | Otherwise nothing shows that the gate can turn red |
| One startup entry with wake mode, retention, cleanup, publisher and schema version | the host | Each run then records its own settings |
| Reasons to void a run, written down | the runbook | Decided before the series, never after |

### Order of the runs

Every run uses a PostgreSQL and a RabbitMQ that were started for the series, also on the production server, and never an instance
that holds real data.

1. **Control of the counters.** A known amount must be reported correctly.
2. **Pilot.** One run of the full path with production settings. It ends when one whole checkpoint has started **and** ended, as the
   server log shows, and it is judged in windows of 60 s. With a `checkpoint_timeout` of 5 minutes that takes about 10 minutes,
   unless `max_wal_size` starts one earlier. If a normal checkpoint breaks the 100 ms, stop here and ask the owner again about
   the pass rule (C8). The pilot also sets the length of the warm-up: after 2,000 messages about 4,000 methods were still
   compiled in the measured window, after 10,000 about 600 (run).
3. **The same build against itself,** eight pairs, four in each order. The 95% interval must stay within 5 ms either side of 0.
   One more pair has a planted delay of 35 ms in one arm, and the harness must find it.
4. **The series:** ten pairs in the sparse cell (10 per second) and ten in the steady cell (500 per second), one event per commit,
   8 KB. Classic and quorum queues. The quorum runs use one broker, where a quorum queue copies nothing to other nodes. Every quorum
   figure says so, here and in step 7. It is no statement about a cluster.
5. **Allocation pairs,** with a fixed number of GC heaps. They say nothing about latency.
6. **Capacity:** 3,000 per second with 5 events per commit. It has its own verdict and does not block a release (C9).
7. **Soak:** 30 minutes at 500 per second, with production settings and cleanup at 1, 14 and 16 days. The table already holds
   rows past their retention, or cleanup has nothing to do. The report gives the memory in use after a full collection, once before
   and once after the 30 minutes. If it has clearly grown, the cause is found before any promise about memory.
8. **Edge runs:** one message after a pause, 1 against 5 events per commit, a table that holds old rows, the inbox on disk with
   MassTransit's own ids, the EF Core profile, a separate dispatcher.
9. **Outage:** the broker is away for one hour. Afterwards the committed events are compared with the committed effects. The
   published time runs from the return of the broker to the last business commit of the backlog. **Open:** the rate during the
   outage, proposed 500 per second.

The pairs of items 3 and 4 take about 4.2 hours, and about 8.4 hours with both queue types (calculated). Warm-up, pilot, the pair
with the planted delay, the allocation pairs, capacity test, soak, edge runs and the outage come on top. The owner starts the runs.

The harness sends at even intervals. Real traffic comes in bursts, so the highest steady rate in practice is lower. The report says
so.

### Pass rule in short

`mean + 1.833 × standard deviation / √10` of the ten pair differences is at most 30 ms, in both cells, at the default poll of 5 s.
One full run above a 100 ms limit fails the series. The full rule, with the halves and the reasons to void a pair, is in Q22.

### Risks

- **The EF Core path probably misses the 10 KB of extra memory.** This does not block a release (C9). The figure is published.
- **Twice the peak rate is not shown.** Recovery after an outage needs about 6,000 messages per second if the peak is 3,000. The
  best short bursts reached 6,458 and 7,757, and only with groups in the inbox. If this fails, the text about recovery must change.
- **A pass on WSL2 says nothing about a slower production disk.** So every published time names its machine.

**Done when** each promise is passed, or the measured limit is published and no text claims more. Every attempted pair is
published, the voided ones with their reason.

## 4. Step 5: switch

**Goal.** A team moves a running service to this library without downtime for the producer, with a planned pause for each consumer
endpoint, and can go back.

**Read first:** [Q14](2026-12-26-adoption-questions-q5-q30.md#q14-duplicate-history-through-renames-and-moves),
[Q20](2026-12-26-adoption-questions-q5-q30.md#q20-downtime-for-the-switch),
[Q26](2026-12-26-adoption-questions-q5-q30.md#q26-replay-window-and-retention),
[Q28](2026-12-26-adoption-questions-q5-q30.md#q28-help-for-installation-tests-and-diagnosis).

### Parts (proposed split)

| Part | Content | Needs |
|---|---|---|
| 5.1 Names | A logical name for each consumer at registration, hashed to the same number as today. Two names with one hash in a process stop the start. Without a name, the log prints the constant to paste. | nothing |
| 5.2 Age limit | `ReplayWindow`: the age of the event id decides whether a message may be sent again. The same check in `ReplayAsync`, in the replay of many and in the SQL statements of the guide (A19). | nothing |
| 5.3 Replay of many | Filter by type, time or error. A dry run with a count and the attempts left. At most 1,000 rows at a time, through the retry lane, starting with `retry_count = 1`. | 5.2 |
| 5.4 Alerts | A file with Prometheus rules (C19), with free disk space among them | the metrics of step 4 |
| 5.5 Wolverine inbox | A middleware for the inbox. A message that a handler returns is a native publish and must become an outbox call. | a decision about its place, see below |
| 5.6 Switch guide | Producer first, per event type. Then one consumer endpoint at a time. Import of the native duplicate marks. The way back. Both sets of retention values. | step 3, 5.1 |

Part 5.2 comes before 5.3, because a tool that sends thousands of old messages again is dangerous without the limit.

### What it touches

- 5.1: `InboxConsumerId.cs`, which already warns that a rename changes the id, and the registrations of the MassTransit inbox.
  The hash must not change, because it is stored in every marker.
- 5.2: `IOutboxStore.ReplayAsync` and `NpgsqlOutboxStore.cs:296`. The present call stays as it is: one row, in the fresh lane,
  without a spent retry. It gets the age check. The limit is written as a bound on the id, as the resend statements do, because a
  filter on `outbox.message_time(id)` reads every partition (run). The start refuses a `ReplayWindow` that is longer than
  `InboxRetentionDuration`. It sees only its own process, so the guide repeats the rule for consumers in other services.
- 5.3: a new call. It uses the retry lane, which has no lower bound, so there is nothing to clear (run).
  - **The start moment is fixed before the first run,** and only letters that failed before it are taken. Otherwise a message that
    fails again at once is replayed without end (run).
  - It picks its rows with `SKIP LOCKED`, like the resend statements. So it never waits for the cleanup, and two operators cannot
    block each other.
- 5.2: `docs/monitoring.md` and `docs/guide.md`, where the resend statements check no age today.
- 5.4: the rules for the 100 ms limits use the share of the histogram bucket at 0.1 s, which is exact, and not an estimated p99.
  The gauge `outbox.dead_letters` above 0 reports the first dead letter, and `absent(...)` on it only that no dispatcher reports.
  The exporter can append the unit to the name, so the file names the exporter it was written for. A long transaction is an alert
  when its age, `now() - xact_start`, is above `PublishBatchTimeout` plus 30 s and the session has a `backend_xmin` or a
  `backend_xid`. The rules for the disk and for long transactions need an exporter for the host and for PostgreSQL. The file says
  which rule needs which.
- 5.5: one call of the library registers `AutoApplyTransactions()` and the middleware in the right order. In the wrong order every
  message fails and goes to the dead letter queue (run). Nothing is lost.
- 5.6: the import names, for each endpoint, MassTransit's `ConsumerId`, which is a GUID, and the number of the new consumer.

### Proof

- **A rehearsal with a real number of duplicate marks.** Count the marks per consumer before the start and compare. Import only
  MassTransit rows that are both consumed and delivered: a row that is consumed but not delivered still owes messages. What to do
  with such rows, and when to import, stands in [Q20](2026-12-26-adoption-questions-q5-q30.md#q20-downtime-for-the-switch).
- The producer is switched forward and back while messages wait. No row is ever in two outboxes.
- An endpoint is stopped, imported and started. A message from before the switch arrives again and does not run twice.
- A dead letter older than `ReplayWindow` is refused, and it stays in the table.

### What the guide must say openly

An unchanged consumer without an inbox has no protection against a second copy, before or after the switch. The native window is
30 minutes in MassTransit and 5 minutes in Wolverine. A copy can arrive later than that, after a broker outage or a manual replay.

### Needed from the owner

| Fact or decision | Assumed until then |
|---|---|
| The longest delayed redelivery in use | 24 hours |
| The number of consumers with an inbox | not known. Each needs about 0.1 TB at 500 per second for 16 days. |
| Do services that are deployed apart share one inbox table? If yes, they need a common list of names and numbers. | no |
| Where the Wolverine middleware lives: in the present Wolverine package or in one of its own | open |

**Done when** the rehearsal passed in both directions, and an operator can find, count and resend dead letters without writing SQL.

## 5. Step 6: isolation

**Goal.** One destination that hangs no longer delays messages to healthy ones. Until then the project promises only total broker
outages, not partial ones (Q27).

**Read first:** [Q27](2026-12-26-adoption-questions-q5-q30.md#q27-outages-and-recovery), and D4 in
[section 4](2026-12-26-adoption-questions-q5-q30.md#d4-weaknesses-found-by-reading).

**State.** There is no decided design. This step starts with one, and its size is not known before that. A first candidate to test
stands below.

**Why it is needed.** A batch waits until its last message is answered or until `PublishBatchTimeout` (30 s by default) ends. If one
destination hangs, a lane moves about 3 messages per second (calculated). **The worst case is a full stop.** When as many hanging
messages as `PublishParallelism` (16) stand first, nothing in the batch succeeds. The library takes that for an outage of the broker
and reads the same rows again (run, one lane: none of 980 healthy messages was sent in 18 s). `ChargeUnavailableAfter` ends this
stop, but it is off by default and spends retries. The messages of the hanging destination spend their retries too, whenever others
in their batch succeed. With the default settings they are dead letters after about 15 minutes (calculated).

**Two ways, which are probably needed together:**

| Way | For | Against |
|---|---|---|
| A time limit for each message | Notices the hang | A message that hits the limit may have arrived and is then sent twice. So the limit must lie above the slowest healthy confirmation, also while a broker changes its leader. Nobody has measured that. |
| A pause for each type or destination, after repeated failures | Few second copies. Healthy types go on. | Needs a rule for its start and for its end |

**Candidate to test first, without a schema change:** a short limit for each send, then a pause that each process keeps for a
type. Its messages are put off through the retry lane and spend no retry. A small trial with an imitated broker sent every
message in the end. Its speed was not measured.

**What a design must respect** (run on PostgreSQL 17 or RabbitMQ 4.4, unless marked):

- Paused rows must leave the fresh lane. With 300,000 paused rows, a filter on the type read 11,432 pages for one claim. After
  the rows had moved to the retry lane and a vacuum had run, it was 281. Before the vacuum the first claim read 12,481 and the
  second 1,332.
- Each paused message costs at least one update of its row, and none is a cheap HOT update. Moving a row to the retry lane costs the
  same as a new column. At 3,000 paused messages per second, a pause of ten minutes is 1.8 million updates with one update each.
  With the present delays of the retry lane a row is put off about five times in that time (both calculated).
- No row may be left behind. If a pause ends because no paused row is found, another dispatcher can add one just after that check,
  and nothing reads it again (5 of 5 in a test with two sessions).
- During a rolling upgrade, the older version sends rows that only the new version knows as paused. It also cannot use an index with
  a new condition: it read 24,628 pages for one claim.
- On a new RabbitMQ channel, one message to a quorum queue without a majority held back the confirmations of healthy queues for more
  than a minute. So a design that opens new channels or links to help can make it worse.
- A batch keeps its transaction open while it waits, so a long hang also holds back vacuum in the whole database.
- A total outage must not start a pause for each type.

**The design must also answer:**

- How does it tell one hanging destination from a broker that answers nothing? An open connection proves nothing. To wait for a
  success elsewhere fails when a whole batch belongs to the hanging destination, because the healthy rows behind it are never read.
- How do the paused messages come back? The retry lane sends one batch at a time, so a large number returns slowly and holds up
  normal retries.
- What do several dispatchers know of each other's pauses? Proposed: nothing, until a measurement shows a need. A pause in memory is
  lost at a restart, and the process must notice the hang again.
- How does an operator see a pause? Paused messages count neither in the present age metric nor in the backlog health check. They
  need a count and an age of their own, and an alert.
- What is the key? Today the type decides the destination. If step 3 stores a destination for each message, the key must contain it.
- Does it hold for all transports? With default settings NATS gives up after about 5 s and Kafka after about 20 s (read). The
  optional batch paths have one time limit for the whole batch. On AMQP 1.0 a destination with 128 unanswered sends is reported
  as an outage of the broker, although others still work (run).

**Material that exists:** the experiments `benchmarks/Experiments/e2-broker-stall` and the stall arm in
`benchmarks/Outbox.Gates/StallArm.cs`, and the proxies in the test project that pause or slow down a connection.
**None of them hangs a single destination on a real broker.** That test is new: for example three RabbitMQ nodes and a queue that
lost its majority, on both table layouts, once with channels that used the queue before and once with new ones.

**Needed from the owner:** one broker for each service database, or a shared one? And is it a single broker or a cluster of three?
With a shared broker, partial outages are more likely, and this step should move forward. Only a cluster needs a test of a lost
node. Assumed: one broker for each database.

**Done when** one destination hangs for ten minutes and messages to the others still meet the 100 ms limit (proposed), no event is
lost, and the number of second copies is counted and documented. The speed without a fault must not drop beyond the noise of
step 4.

## 6. Step 7: comparison with the frameworks

**Goal.** A figure that a sceptical reader accepts: how much better or worse is this library than the native outbox, and for whom?

**Read first:** [Q18](2026-12-26-adoption-questions-q5-q30.md#q18-the-first-complete-comparison-with-a-framework),
[Q24](2026-12-26-adoption-questions-q5-q30.md#q24-the-gain-that-justifies-a-migration).

**Needed before the start**

- Step 3, because one arm is this library's producer with the unchanged native consumer.
- The harness, the pairs and the reasons to void a run from step 4. Step 7 uses the same ones.
- Current versions of all three frameworks. On 2026-12-26 NuGet listed MassTransit 8.5.13 and 9.3.1, Wolverine 7.4.3 and CAP
  10.1.1. The repository tests 8.5.12, 6.59.1 and 10.0.2, and the Wolverine package is limited to versions below 7.0. **Open:** test
  Wolverine 6, or first support version 7.

### What must be built

1. **Separate processes for producer, dispatcher and consumer,** with real defaults. The present comparison runs in one process,
   and its own text says that it does not measure equal work. On one Linux host all processes share the clock behind `Stopwatch`
   (run), so their time stamps can be compared.
2. **Five arms for MassTransit:** direct publish without an outbox; native with defaults; native tuned; this library with the
   unchanged native consumer; this library on both sides. Then Wolverine, then CAP.
3. **Fault tests for every arm:** stop after the commit, kill between send and save, broker restart, lost confirmation, database
   restart, consumer killed before and after its commit, a message without a route, a long outage, a producer switched while
   messages wait, a rollback after the event was added. "Kill" means SIGKILL, never a normal stop.
   - **Each fault run must show that the fault really happened at the planned point,** for example that a message was sent and
     its row not yet saved. Without that the run is void and does not count as passed.
   - A confirmed commit has exactly one effect, and a rolled-back one has none. A commit whose answer was lost may have none or one,
     never two.
4. **A control of the harness itself:** it must find a planted loss, a planted second effect, and a planted event of a transaction
   that was rolled back.

### Rules that are fixed before the first run

- An arm that fails a fault test gets no speed result.
- The settings of both sides are written down first. Failed and invalid runs are published with their reason (B7). Each run also
  records what was really active on both sides: broker confirmations, persistent messages, `synchronous_commit`, and the time for
  which duplicates are remembered.
- **Cleanup counts.** MassTransit and Wolverine delete a sent row at once. This library's default only marks it, and the cleanup
  service, which the host must register, deletes it later. CAP also marks first and deletes later (read). So the main runs have
  cleanup on and a table that holds rows past their retention, so that rows leave as fast as they come. A second arm deletes at
  once (`DeleteMessage`), and both results are published.
- One main result: the highest steady rate that keeps both 100 ms limits, at least 1.5 times that of the tuned native path. For
  users far below that rate: at least 30% less CPU time per message (decided, C20).
  - Each step of the rate is run three times on both sides, in turns, and counts only when all three keep the limits. Near the limit
    the steps lie at most 10% apart (both proposed).
  - CPU time means producer, dispatcher and consumer together. The CPU time of PostgreSQL and of the broker is published beside it.
    Proposed: no claim of 30% when these two rise by more than was saved.
- "Faster" needs nine of ten pairs and a median gain of at least 5%.
- Against Wolverine the case of a single message counts too (decided, C21).

### Risk that is known today

With one message at a time Wolverine was faster in November: 630 against 488 messages per second at 512 bytes. It sends from memory
and does not read the row again. If the gap stays, the report says that the goal is missed for this case.

**Done when** the report names the winner of each case, also where it is the other side, and says that MassTransit 9 was not run.

## 7. Step 8: transparent integration

**Goal.** An application keeps its publish calls. Only the registration changes.

**Read first:** [Q19](2026-12-26-adoption-questions-q5-q30.md#q19-transparent-integration-later),
[Q30](2026-12-26-adoption-questions-q5-q30.md#q30-evidence-needed-before-a-full-messaging-library).

**Needed before the start**

- Step 7 passed. If the comparison shows no gain, there is no reason to build this step.
- The wire contract of step 3, proven with a real application. Otherwise one fault spreads to every publish call.
- A list of the framework features that the first applications really use. It decides what goes into the table below.
- The inbox on the context of the scope, `AddInboxServicesOnSharedContext` (step 2, part 4). With an inbox on a context of its
  own, the events of a handler and its marker are saved in two transactions. So the adapter refuses to start with such an inbox.
  An application without an inbox does not need this registration.

### What must be built

1. **A capture of the finished message,** after the framework's own filters have run once. Capturing the object would lose
   everything that the filters add. The dispatcher then sends the stored bytes, headers and address as they are. If it published the
   message through the framework again, the filters would run twice.
2. **A rule for the transaction.** An adapter that cannot tell which transaction owns an event must refuse it. Storing it in a
   transaction of its own could announce work that is rolled back.
3. **A published table** of what is preserved, what passes through as before, and what is refused:

| Preserved | Passed through as before | Refused with a clear error |
|---|---|---|
| Ids, addresses, headers, transport properties, content type | Request and response | Scheduled messages |
| Scope and transaction, exactly one durable copy | | Other serializers, encryption |
| Handler output that commits with the marker | | Several contexts in one scope, the saga outbox, expiry |

**Two things change for an application that publishes without an outbox today,** and the migration text must say both:

- The call no longer fails when the broker is away. An error appears at the save, or later as a dead letter. Code that catches a
  broker error around the call must be checked.
- A message that is published **after** the last save goes straight to the broker today. With captured calls it is never stored, and
  nobody notices. Such calls must move before the save, so for this application more than the registration changes. The list of used
  features must show them.

### Proof

For each row of the table one test with the unchanged calls. For the first column also: roll back, and nothing is sent; stop the
process after the commit, and it is sent exactly as captured; publish in a handler, and it commits with the marker.

**Risk.** A call that looks saved and is not. For this reason the unknown case is refused and never passed on in silence.

**Afterwards: a full messaging library?** Four conditions must hold together (decided, C22): the speed and outage promises are
proven; two applications run in production for three months, one of them from outside; three users have a need that the adapters
cannot meet; and there is a second maintainer or a fixed weekly time budget, with no open correctness defect. After the first
condition a small RabbitMQ consumer host can be the step in between.

**Done when** one real application changes only its registration, and its own tests still pass.

## 8. What the owner needs to supply, by date of need

| Needed before | What | Effort |
|---|---|---|
| now, at any time | `pg_test_fsync` on the production WAL volume, with `SHOW wal_sync_method;` and a note of the kind of disk, the RAID and the write cache | minutes |
| now, at any time | Names of the first two or three real applications, and the framework features that they use, among them the serializer (System.Text.Json or Newtonsoft) and consumers that read raw JSON | a list |
| step 3 | What a returned message means for a type without `AllowNoSubscribers()`; correlation rules and signatures in use; whether a context that derives from `OutboxDbContext` keeps the automatic foreign key indexes of the application's own tables | four answers |
| step 4 | Distance between application, database and broker; free disk with the WAL archive, and on the broker; `max_wal_size` and `checkpoint_timeout`; a single broker or a cluster of three; machine and time window | facts and a date |
| step 5 | Longest delayed redelivery; number of consumers with an inbox; shared inbox tables; place of the Wolverine middleware | four answers |
| step 6 | One broker for each database, or a shared one | one answer |
| step 7 | Wolverine 6 or 7; machine and time window | one answer and a date |
| step 8 | Is it still wanted after the comparison? | one decision |

## 9. Rules for every step

- A failing test first, on both table layouts.
- Each part is a change of its own that can be merged alone.
- No text claims a result that was not measured. A figure names its machine and its settings.
- Repairs of defects go first and never wait for a step.
- Before a release: the release notes name every change that a present user notices, and the README describes the released version.

## 10. What was not checked for this guide

- The split into parts and the "can run side by side" list are proposals. Nobody has tried them.
- No size or duration of the development work is given, because there is no basis for one. The hours in step 4 are machine time.
- File names and line numbers were read at step 1 and will move with step 2.
- An outside review was checked after the first version of this guide. Its points on steps 3 to 6 are included
  ([list](2026-12-26-adoption-questions-q5-q30.md#the-review-of-all-documents)).
- Two more outside reviews read this guide itself. What was taken over and what was not stands in
  [the adoption design](2026-12-26-adoption-questions-q5-q30.md#the-review-of-the-guide). The behaviour of MassTransit, Wolverine
  and CAP in step 7 and of MassTransit's cleanup in step 5 was read in their source, not run.
