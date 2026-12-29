# What steps 3 to 8 need

> **Newer version:** [the design, version 2](2026-12-29-design-v2.md) counts where the two differ. This document stays for the
> detailed work for each step. Steps 2, 3, 5.1, 5.2 and 5.5 and the tools of step 4 are built since then.

Date: 2026-12-28. Written against `main` at `9d6e6dc5`, which contains step 1. Step 2 is designed and not built.

This guide says, for each later step: what it delivers, what must exist before it starts, which parts it has, which code it
touches, how it is proven, and what only the owner can supply. The reasons and the full rules stay in
[the adoption design](2026-12-26-adoption-questions-q5-q30.md); each step links to its sections. If the two texts differ, the
adoption design counts.

Words used here:

- **Decided:** the owner decided it. The number (for example C10 or W3) leads to section 3 of the adoption design.
- **Proposed:** a recommendation, not decided. This includes every split of a step into parts, which is new in this guide.
- **Open:** nobody has decided or measured it yet.

## 1. Overview

| Step | Result for a user | Must exist first | Who holds the key |
|---|---|---|---|
| 3 Wire contract | An unchanged MassTransit consumer reads the messages of this library | Step 2, except for part 3.1 | Development |
| 4 Proof | The promises about speed, memory and outages are measured | Steps 2 and 3 | Owner: machine and start of the runs |
| 5 Switch | A team can move a running service and move it back | Step 3 | Development |
| 6 Isolation | One hanging destination no longer slows the others | The [design](2026-12-29-step-6-isolation.md), which waits for the owner's decision. It must work with one broker for each database and with a shared one (W23). | Development |
| 7 Comparison | A fair figure against MassTransit, Wolverine and CAP | Steps 3 and 4 | Owner: machine and start of the runs |
| 8 Transparent integration | Existing publish calls stay as they are | Step 7 passed | Owner: whether it is still wanted |

**What can run side by side (proposed):**

- Part 3.1, the capture of the native producer, needs nothing from step 2. It can start now.
- The missing parts of the test harness for step 4 can be built while step 3 is built. The measured runs cannot: no build and no
  test may run on the machine during a measurement.
- The operator tools of step 5 (parts 5.2 and 5.3) need nothing from steps 3 and 4. Replay of many dead letters is wanted
  before the first production use, so it is a good candidate to come early.
- The design of step 6 can be written at any time. It should be built after step 4, so that its effect on speed can be compared.

**One release, after all steps** (decided, W22). Where this guide says "release notes" or "the same release", it means that one.

**What only the owner can supply:** a machine and a time window for the measured runs of steps 4 and 7, and after step 7 whether
step 8 is still wanted. Facts about one production environment are not needed, because the library serves many different
applications (decided, W23).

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
  object, and every call of step 2 that works keeps its meaning
  ([design of step 2](2026-12-27-step-2-publishing-calls.md#3-the-signatures)).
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
because the addresses contain it. It records the AMQP type of each header, and it covers MassTransit's raw JSON serializer and its
Newtonsoft serializer too (W19). One case publishes through an interface, `Publish<IOrderPlaced>(order)`: the native message goes to
the exchange of the interface, and only the interface is in its type list (run). The new calls take the runtime type, so such a team
sets `EntityName` and `Urns` to the interface, or declares the binding. `Publish<IOrderPlaced>(new { ... })` has no counterpart: an
anonymous type is refused. The team writes a class or a record that implements the interface, and registers it.

**3.2 Ids and storage.** All of the following belong into one change, because every publisher sends the row id today and must
send the wire id instead:

| Place today | What changes |
|---|---|
| `outbox.sql`, `outbox-split.sql`, `OutboxMessageEntity` | The new column. With `SingleTable` it is in `outbox_messages`, with `Split` in `outbox_message_records`. One SQL block adds it, in the library's migration and in that of an application. It sets the time limits, locks the table, refuses while a partition waits for the end of its detach, adds the column to detached partitions, and then to the table. An `ADD COLUMN` on the table alone misses such partitions (run). Since the repair of the open faults (not released) every cleanup skips such a partition with a warning while it holds rows that retention keeps, and goes on, but its pending rows are not sent. On PostgreSQL 18 a half detached partition cannot even be finished afterwards, and then no other partition is detached either (run). The block takes the name of the schema as a value (W11). The column gets no lz4 setting (decided, W18), so `OutboxSchema.PostCreateSql` and `OutboxSchema.PayloadCompressionSql` do not change. |
| The read, insert and COPY statements of both layouts, and every writer (Npgsql writer, units of work, EF Core) | All of them carry the new column. A forgotten writer loses the outside id without an error. |
| The check of the tables at the start | It looks for the new column too. Today it looks only for the tables, so a dispatcher that starts before the migration fails at every read instead of at the start. A host with only `AddOutboxWriter()` has no such check. There the first event fails with SQL state 42703 and its transaction rolls back, so nothing is lost silently. |
| `OutboxDispatcher` | `metadata` starts with a version number. A row with a higher number than this version knows waits like a row of an unknown type and spends no retry (decided, W8). The names at the top level belong to the library, and the application's headers stand under one of them (proposed). When the number rises, and which one a writer stores, stands in [Q15](2026-12-26-adoption-questions-q5-q30.md#q15-headers-routing-and-serialization). A row whose `metadata` is not valid JSON becomes a dead letter at once (proposed). The other rows of the batch go on in both cases. |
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
it asks whether the endpoint is connected, because Wolverine reports the endpoint as disconnected after a 404 (run). Healthy
messages never carried this code (run). But in 3 of 20 runs the missing exchange made RabbitMQ close Wolverine's whole connection.
Then all messages failed without the code for about 5 s, and they stay `Unavailable`. Both must be released together with
`AllowNoSubscribers()`, or present users with events that nobody reads get retries and dead letters after an upgrade (decided, C10
and C11). For a type without it, a message that no queue takes counts as `Failed` and is a dead letter after about 12.5 minutes
(decided, W7). This holds for the direct publishers on their own exchange too.

The two direct RabbitMQ publishers need the exception too. On AMQP 0.9.1 an exempt type is sent without the `mandatory` flag. On
AMQP 1.0 a released message on an open link counts as published for such a type (read, not run). The exception is for a named
exchange only. For a destination that names a queue, `AllowNoSubscribers()` is refused at the start, because RabbitMQ then
confirms a message to a queue that does not exist (run: 100 of 100).

**3.5 Bindings.** The step takes the exchanges and bindings from the capture. A type marked `[ExcludeFromTopology]` gets no
exchange, although it stays in the list of message types (run). If an exchange already exists with other settings, the step stops
and shows the broker's error. What it declared before that stays and is listed. After the repair the step can run again (run). It
can run at the start of the producer or as a command in the deployment (decided, W16). When the broker refuses it for a missing
right, it shows that error and the names of the exchanges. A consumer of an interface gets its messages only through such a binding.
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
- Each write path (`INSERT`, `unnest` with one format and with a format for each row, `COPY`, commit with insert, EF Core) stores
  the same outside id and headers with the same bytes, and each transport sends them.
- The one-line call is repeated with all values equal, and then with only another `MessageId`. The second one is an error.
- An ordinary message is returned while its headers hold an old `MT-Outbox-Seq`.
- An unchanged consumer of raw JSON receives a message and publishes a new one.
- A redelivery with `UseScheduledRedelivery`, one with `UseDelayedRedelivery`, and a message that is moved back from the error queue
  run the effect once.
- An event without a queue: alone, in a full batch of such events, and beside events that were sent. All three end in the same way.
- All of it on both table layouts. The migration also on a partitioned database, with a detached partition and with one whose detach
  is not finished, on PostgreSQL 17 and 18. The tests run only on version 17 today (read). A second job on GitHub runs the partition
  and schema tests on 18 (decided, W15).

### Open points

| Point | Who | Proposed |
|---|---|---|
| Column type: `jsonb`, `text` or `bytea` | development, before the column is released | `text`. It returns the stored text unchanged, takes a little less space than `jsonb` (run), and can be cast to `jsonb` for a search by hand. |
| An application with a correlation rule of its own in MassTransit | settled by W23 | The guide says that it must register the same rule here |
| A consumer that checks a signature over the whole envelope | settled by W23 | Such messages are refused with a clear error. The guide says so. |

### Upgrade

Every application with its own `DbContext` needs a migration for the new column. The order is schema, then dispatchers, then
producers. The release notes must say this and the following:

- **A limit for the lock.** The new column needs an exclusive lock for a short time. The migration sets `lock_timeout` and
  `statement_timeout` to 5 seconds. If it needs longer, it fails and changes nothing. On a partitioned table `lock_timeout` alone is
  not enough, because it counts for each partition (run). EF Core generates the statement without a limit. Then one open transaction
  holds up every insert and every claim that comes after it (run: 11.6 s). So the release notes tell applications with their own
  `DbContext` to replace the generated `AddColumn` by the SQL block of 3.2. It sets the limits and also reaches detached partitions.
- **An application that produces and dispatches.** Every process that runs the worker is a dispatcher. Deploy the new version to all
  processes on the database first, without anything that fills `metadata`: outside ids, headers, and the native MassTransit content,
  which stores the conversation id and the headers of a consumed message. Use them only in a second deployment.
- **Indexes in a migration of their own.** The same release brings back the indexes on the foreign keys of the application (decided,
  W3). EF Core would put them into one migration with the new column, and the outbox is then locked while the indexes are built
  (run, 4 million rows). So the release notes tell the user to add a second, empty migration and to move the `CreateIndex` calls
  (and their `DropIndex` calls) into it by hand. For large tables the index is written in the model with
  `HasIndex(...).IsCreatedConcurrently()`. For a one-to-one relation, look for double rows first, or the unique index cannot be
  built. Step 3 also corrects the three texts that call this migration planned: the section "Indexes on your own foreign keys"
  of the guide, the paragraph of the same name in the README, and the first point under "Missing until now" in the release
  notes.
- **The way back.** First stop everything that fills `metadata` (outside ids, headers and the native MassTransit content), and wait
  until the open transactions of the producers have ended. Roll back the dispatchers only when no row with `metadata` waits to be
  sent. Rows that wait for a retry count too, dead letters do not. The new column stays. An old dispatcher sends such rows without
  their outside id and headers, and there is no error. Until the new version is back, do not replay dead letters that have them, and
  do not send such published events again.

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

- **The disk of the test machine.** `pg_test_fsync` must run on the volume that holds PostgreSQL's WAL. It writes a test file there,
  and it takes minutes. Users can run the same command on their own disk and compare:

  ```bash
  pg_test_fsync -f /path/on/the/wal/volume/fsync-test.out
  ```

  The report keeps the whole output and the result of `SHOW wal_sync_method;`. Only the line of that method counts.
- **A written reference setup** (W23) with the values of `max_wal_size`, `checkpoint_timeout` and `checkpoint_completion_target`.
  With the default `max_wal_size` of 1 GB a checkpoint starts about every 108 s at 500 messages per second (calculated), so a
  steady run of the full path contains the start of one.
- Enough free disk on the test machine. At 500 messages per second, published events of one day need 0.2 to 0.4 TB. One hour
  of outage at 3,000 per second needs 46 to 94 GB (calculated).
- The free disk of the broker. The dispatcher empties the outbox faster than the consumer works, so most of the backlog can move
  into the queue: about 15 GB for one hour at 500 per second, and about 88 GB at 3,000 (calculated). A quorum queue keeps a copy on
  each of its three nodes. When they share one disk, it needs three times that. RabbitMQ stops its publishers when its disk is
  nearly full.
- A choice of the machine: the tuned WSL2 machine or the Linux server. One series that passes is enough (decided, C7). The
  machine is chosen before the first pair. A series on the other machine after a failed one is a new attempt and needs the
  owner's word.
- The reference broker is a cluster with quorum queues (W5). So the series runs on three nodes, see item 4 below.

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
| A test of the verdict with made-up pairs, one pair with a planted delay, and one run at 500 per second, one event per commit and a queue of 256, in which the producer stands still for 1.5 s | the harness | Otherwise nothing shows that the gate can turn red. The run with the stop must report dropped events. |
| The cleanup service, and old rows whose age runs out during the run | the harness | It registers no cleanup today (read) |
| More than 1,000,000 messages in one run | the harness, `Settings.cs:164` | The outage run needs at least 1.8 million, and up to 3.6 million with the load during the recovery (calculated). The harness refuses more than 1,000,000 today (read). |
| One startup entry with wake mode, retention, cleanup, publisher, completion mode and schema version | the host | Each run then records its own settings |
| A RabbitMQ cluster of three nodes for the runs | the start scripts | The series uses quorum queues with three members (W6) |
| Reasons to void a run, written down | the runbook | Decided before the series, never after |

### Order of the runs

Every run uses a PostgreSQL and a RabbitMQ that were started for the series, also on the production server, and never an instance
that holds real data.

1. **Control of the counters.** A known amount must be reported correctly.
2. **Pilot.** One run of the full path at 500 per second with the reference setup. It ends when one whole checkpoint has started
   **and** ended, as the server log shows, and it is judged in windows of 60 s. With a `checkpoint_timeout` of 5 minutes that takes
   about 10 minutes, unless `max_wal_size` starts one earlier. If a normal checkpoint breaks the 100 ms, stop here and ask the owner
   again about the pass rule (C8). If it passes, a direct run of the same length follows, about 10 minutes more. The two are the
   longer pair of Q22. The pilot also sets the length of the warm-up: after 2,000 messages about 4,000 methods were still compiled
   in the measured window, after 10,000 about 600 (run). The warm-up sends as fast as it can, also before a sparse run, as today
   (read). At 10 per second it would take 17 minutes for each run.
3. **The same build against itself,** eight pairs, four in each order. The 95% interval must stay within 5 ms either side of 0. The
   means of the two orders are printed apart, because an order effect of up to 5.5 ms cancels in the mean and passes (calculated).
   One more pair, at 10 per second, has a planted delay of 35 ms in one arm. The harness must report 25 to 45 ms (Q22).
4. **The series:** ten pairs in the sparse cell (10 per second) and ten in the steady cell (500 per second), one event per commit,
   8 KB. Quorum queues on a cluster of three nodes (decided, W6). When the three nodes run on one machine, they share its disk and
   have no real network between them. Every figure says so, here and in step 7. Classic queues get a short run: two pairs in each
   cell (proposed), published without a verdict.
5. **Allocation pairs,** with a fixed number of GC heaps. They say nothing about latency.
6. **Capacity:** 3,000 per second with 5 events per commit. It has its own verdict and does not block a release (C9).
7. **Soak:** 30 minutes at 500 per second, with the reference setup and cleanup at 1, 14 and 16 days. A second one compares the
   vacuum settings of the inbox table (Q26, proposed). The tables already hold 900,000 published rows of 8 KB and as many inbox
   markers, whose age runs out evenly during the 30 minutes. Rows that are past their retention at the start do not help: the first
   cleanup deletes all of them (run). The report gives the start, the duration and the deleted rows of each cleanup, and dropped
   partitions apart. After a full collection, once before and once after the 30 minutes, it gives live, committed and resident
   memory. Only the resident number shows a leak outside .NET (run). The harness makes its own records before the first number:
   900,000 of them take 213 MB (run). If the memory has clearly grown, the cause is found before any promise about memory.
8. **Edge runs:** one message after a pause, the sparse cell with a poll of 1 s (A14, ten full runs, 50 minutes), 1 against 5 events
   per commit, a table that holds old rows, the inbox on disk with MassTransit's own ids, the EF Core profile, a separate
   dispatcher.
9. **Outage:** the broker is stopped for one hour while the load goes on. The backlog is every event that was committed before the
   broker came back. The committed events are compared with the committed effects of each consumer. Second deliveries are counted
   apart. Two times are published, both from the return of the broker: to the last business commit of the backlog, and to the end of
   the five good minutes of Q27. In a second outage of 10 minutes the brokers are paused and answer nothing (decided, W14), because
   the library takes another path then (Q27). The client closes such a connection itself after a while: after 30 s with a heartbeat
   of 10 s, and after 211 to 241 s with the default of 60 s (run, `docs/guide.md`). So the report names the heartbeat. A third,
   short run stops one of the three nodes (proposed). Events that need a manual replay are counted apart. The rate is 500 per second
   during and after the outage (decided, W14). The recovery then takes about 9 to 60 minutes (calculated for a capacity of 3,970 to
   1,000 per second).

The pairs of items 3 and 4 take about 4.2 hours, and the short run with classic queues about 28 minutes more (calculated). Warm-up,
pilot, the pair with the planted delay, the allocation pairs, capacity test, soak, edge runs and the outage come on top. The owner
starts the runs.

The harness sends at even intervals. Real traffic comes in bursts, so the highest steady rate in practice is lower. The report says
so.

### Pass rule in short

`mean + 1.833 × standard deviation / √10` of the ten pair differences is at most 30 ms, in both cells, at the default poll of 5 s.
One full run above a 100 ms limit fails the series. The full rule, with the halves and the reasons to void a pair, is in Q22.

### Risks

- **The EF Core path probably misses the 10 KB of extra memory.** This does not block a release (C9). The figure is published.
- **Twice the peak rate is not shown.** Recovery after an outage needs about 6,000 messages per second if the peak is 3,000. The
  best short bursts reached 6,458 and 7,757, and only with groups in the inbox. If this fails, the text about recovery must change.
- **A pass says nothing about a slower disk.** So every published time names its machine and the time that its disk needs to confirm
  a write, and the promise is made for the reference setup only (W23).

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
| 5.5 Wolverine inbox | A middleware for the inbox. A message that a handler returns is a native publish and must become an outbox call. It gets a package of its own (decided, W17), because it needs EF Core and must work without RabbitMQ. | nothing |
| 5.6 Switch guide | Producer first, per event type. Then one consumer endpoint at a time. Import of the native duplicate marks. The way back. Both sets of retention values. | step 3, 5.1 |
| 5.7 Schema for each service | One setting for the schema of all tables of the library, `outbox` by default (decided, W11). Its place in step 5 is proposed. | nothing |

Part 5.2 comes before 5.3, because a tool that sends thousands of old messages again is dangerous without the limit.

### What it touches

- 5.1: `InboxConsumerId.cs`, which already warns that a rename changes the id, and the registrations of the MassTransit inbox.
  The hash must not change, because it is stored in every marker.
- 5.2: `IOutboxStore.ReplayAsync` and `NpgsqlOutboxStore.cs:296`. The present call stays as it is: one row, in the fresh lane,
  without a spent retry. It gets the age check. A row that is too old must not look like an unknown id, for which the call returns 0
  today. The limit is a bound on the id, `id >= outbox.id_upper_bound(statement_timestamp() - <ReplayWindow>)`, because a filter on
  `outbox.message_time(id)` reads every partition, and `clock_timestamp()` cannot use the index (run). Every run computes it again.
  A row that becomes too old after the dry run then stays a dead letter (run). The start refuses a `ReplayWindow` that is longer
  than `InboxRetentionDuration`, and warns when the margin is below 2 days (decided, W9): with 14 and 14 days a replay at the limit
  ran its effect twice, because the marker is already deleted (run with the real cleanup and an imitated claim). The check at the
  start sees only its own process, so the guide repeats the rule for consumers in other services.
- 5.3: a new call. It uses the retry lane, which has no lower bound, so there is nothing to clear (run).
  - **The start moment is fixed before the first run,** and only letters that failed before it are taken. Otherwise a message that
    fails again at once is replayed without end (run).
  - It picks its rows with `SKIP LOCKED`, like the resend statements. So it does not wait for rows that the cleanup or a second
    operator holds. It can still wait while a migration or another `ALTER TABLE` locks the whole table (run, with a lock set by
    hand). The library's own partition maintenance does not block it (read).
  - **A run that changes 0 rows is not the end,** because rows can be locked (run). The job is done when the dry run counts 0. The
    dry run counts the rows that became too old separately. Rows that are then still missing were deleted by the cleanup, or
    somebody else sent them again.
  - The start moment is an argument, so a stopped job goes on with the same one. Each run sets `synchronous_commit = on` for its
    transaction, as `ReplayAsync` does.
  - The next run starts only when no row of the last one is still due (proposed). After five runs in a row a normal retry was sent
    only after all 5,000 replayed rows (run). Spreading the due times is not needed: the lane sends one batch at a time.
  - A filter by error time uses `failed_permanently_on_utc` and its index, and never the id. A message can be created long before
    it fails, and with a producer clock that runs ahead its id can even be later than the failure (run).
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
- 5.7: every SQL text, both scripts, the partition functions, the check of the tables at the start, the EF Core model, the WAL
  watcher and the SQL texts in `docs/guide.md` and `docs/monitoring.md` contain the fixed name today. The lock for the partition
  maintenance has one number for the whole database. `docs/guide.md:971` asks for one cleanup in each database. With the setting
  each schema needs one, or its markers are never deleted and its partitions run out. The rules and tests stand in
  [the adoption design](2026-12-26-adoption-questions-q5-q30.md#several-services-in-one-database).

### Proof

- **A rehearsal with a real number of duplicate marks.** Count the marks per consumer before the start and compare. Import only
  MassTransit rows that are both consumed and delivered: a row that is consumed but not delivered still owes messages. What to do
  with such rows, and when to import, stands in [Q20](2026-12-26-adoption-questions-q5-q30.md#q20-downtime-for-the-switch).
- The producer is switched forward and back while messages wait. No row is ever in two outboxes.
- An endpoint is stopped, imported and started. A message from before the switch arrives again and does not run twice. The message
  comes from the native producer: once an ordinary message, and once a type with `IOutboxEvent` whose producer set `MessageId` to
  the id in the body. Without that `MessageId` the imported mark does not match, so such an endpoint is moved only after the wait of
  Q20.
- A dead letter older than `ReplayWindow` is refused, and it stays in the table.

### What the guide must say openly

An unchanged consumer without an inbox has no protection against a second copy, before or after the switch. The native window is
30 minutes in MassTransit and 5 minutes in Wolverine. A copy can arrive later than that, after a broker outage or a manual replay.

### What the guide covers for every application

Nothing is assumed about the applications (W23), so the switch guide must treat these cases:

| Case | What the guide says |
|---|---|
| Size of the inbox tables | A table of sizes for messages per day, added up for each database. 2,000 per second need 0.5 TB for 16 days. |
| The message id of the native envelope can differ from the id in the body, for types with `IOutboxEvent` | How a team checks it. Such an endpoint waits (Q20). |
| Two services share a database | Both need part 5.7 before they move |

Decided since the first version of this guide: a delayed redelivery takes at most 24 hours (W20), two services never share an inbox
table (W12), and the Wolverine middleware gets a package of its own (W17). Its name is `Princz.Outbox.Inbox.Wolverine`.

**Done when** the rehearsal passed in both directions, and an operator can find, count and resend dead letters without writing SQL.

## 5. Step 6: isolation

**Goal.** One destination that hangs no longer delays messages to healthy ones. Until then the project promises only total broker
outages, not partial ones (Q27).

**Read first:** [Q27](2026-12-26-adoption-questions-q5-q30.md#q27-outages-and-recovery), and D4 in
[section 4](2026-12-26-adoption-questions-q5-q30.md#d4-weaknesses-found-by-reading).

**State.** A design is written and waits for the owner's decision: [step 6, isolation](2026-12-29-step-6-isolation.md). It corrects
the candidate below, and its section 10 lists what is out of date here. Nothing is built.

**Why it is needed.** A batch waits until its last message is answered or until `PublishBatchTimeout` (30 s by default) ends. If one
destination hangs, a lane moves about 3 messages per second (calculated). **The worst case is a full stop.** When as many hanging
messages as `PublishParallelism` (16) stand first, nothing in the batch succeeds. The library takes that for an outage of the broker
and reads the same rows again (run, one lane: none of 980 healthy messages was sent in 18 s). `ChargeUnavailableAfter` ends this
stop, but it is off by default and spends retries. It did not end the stops of the two RabbitMQ publishers after many unanswered
messages (run). Since the repairs of the open faults (not released) they refuse further messages to such a destination as
`Unavailable`, so batches that also hold others go on, and a fresh batch of only refused rows is this full stop. The messages
of the hanging destination spend their retries too, whenever others in their batch succeed. With the default settings they are
dead letters after about 15 minutes (calculated).

**Two ways, which are probably needed together:**

| Way | For | Against |
|---|---|---|
| A time limit for each message | Notices the hang | A message that hits the limit may have arrived and is then sent twice. So the limit must lie above the slowest healthy confirmation, also while a broker changes its leader. Nobody has measured that. |
| A pause for each type or destination, after repeated failures | Few second copies. Healthy types go on. | Needs a rule for its start and for its end |

**Candidate to test first, without a schema change:**

1. Each send gets a short limit (1 s in the trial). At the limit the process asks the broker itself for an answer (a probe call).
   The send stays open until the probe has answered, and 0.25 s longer.
2. No answer to the probe: the send is reported as `Outage`, as for a closed connection today. Nothing is paused and no attempt is
   spent. On AMQP 0.9.1 a new connection must be asked first (see below).
3. An answer, and another message of the same type was answered since this send began: this message failed. It is charged as today.
4. Otherwise the process pauses the type. Its rows go to the retry lane for a fixed 15 minutes and spend no attempt. The error text
   marks them as paused.
5. After 5 s, and later every 60 s at most, the process claims one paused row before its time, in a batch of its own. When it is
   answered, the process claims the others early too: 1, 10, then 100 at a time.

A trial with the real dispatcher, an imitated broker, both layouts and two dispatchers hung one of two busy types for ten minutes at
50 messages per second. Every message was sent and no attempt was spent. Speed was not measured.

| A paused row is put off | Updates per row, average (most) | Last row sent after the repair |
|---|---|---|
| by the present rule, 1 to 15 minutes | 3.6 (5) | 604 s |
| to the end of the pause, at most 60 s | 5.9 to 6.8 (15 to 19) | 103 s |
| for 15 minutes, with the early claim | 1.0 (2) | 37 s |

**What a design must respect** (run on PostgreSQL 17 or RabbitMQ 4.4, unless marked):

- Paused rows must leave the fresh lane. With 300,000 paused rows, a filter on the type read 11,432 pages for one claim. After
  the rows had moved to the retry lane and a vacuum had run, it was 281. Before the vacuum the first claim read 12,481 and the
  second 1,332.
- Each paused message costs at least one update of its row, and none is a cheap HOT update. Moving a row to the retry lane costs the
  same as a new column. At 3,000 paused messages per second, a pause of ten minutes is 1.8 million updates with one update each
  (calculated). With the present delays of the retry lane a row is put off 3.6 times on average in that time and five times at most
  (run, both layouts).
- No row may be left behind. If a pause ends because no paused row is found, another dispatcher can add one just after that check,
  and nothing reads it again (5 of 5 in a test with two sessions). A wait of 5 s before the end of the pause does not help when a
  batch is open longer (run). In the candidate each paused row has a time, so it comes back even if nobody looks for it.
- During a rolling upgrade, the older version sends rows that only the new version knows as paused. It also cannot use an index with
  a new condition: it read 24,628 pages for one claim.
- On a new RabbitMQ channel, one message to a quorum queue without a majority held back the confirmations of healthy queues for
  65 s. On AMQP 1.0 a new link does this to the whole connection. A channel or link that used the queue before does not (run). So a
  design that opens new channels or links to help can make it worse.
- On AMQP 0.9.1 the number counts too. With 31 unanswered messages on a used channel nothing happened. With 33 or more the whole
  connection stood still after about 400 messages, without a sign from the broker (run). So a pause must start well before 32 for
  each channel. The candidate also adds one unanswered message with each failed early claim, about one per minute. A long pause then
  reaches the limit too: after about 17 minutes with one channel, after about 2 hours with the default of 4 (calculated). The design
  must limit this number. Since the repair (not released) the publisher limits it itself: once a message to a destination passed
  its time limit, it refuses further ones there on that channel as plain `Unavailable` at 31 unanswered, or when the channel holds
  16 such messages (run). A pause can rely on that, but not on a new channel, which the first message to the queue holds for 65 s
  (run); with `ChargeUnavailableAfter` below 65 s that hold cost every healthy row 3 of its 5 attempts. A fresh batch made only of
  refused rows is an outage for the dispatcher, so a pause, not the charge, is what should end it. Step 6 must isolate by
  physical destination (queue) or by connection: the counts per exchange and routing key cannot see that several keys lead
  to one quorum queue, and on three RabbitMQ 4.4 nodes three such keys with 16 unanswered messages each stopped the shared
  connection, healthy queue included (run).
- A batch keeps its transaction open while it waits, so a long hang also holds back vacuum in the whole database.
- A total outage must not start a pause for each type.

**The design must also answer:**

- How does it tell one hanging destination from a broker that answers nothing? An open connection proves nothing, and neither does
  another message that was answered since the send began: the broker can stop just after it. The trial always asked the broker and
  kept the send open meanwhile. It paused no type in 20 total stops. The other rules paused types wrongly in 3 to 9 of 20.
- Which call is the probe, and how long does the send wait after its answer? Proposed for RabbitMQ: a question that needs no queue,
  on the publisher's own connection. On AMQP 0.9.1 that is `BasicQos` on a channel that carries no messages, on AMQP 1.0
  `GetQueueInfoAsync`, where "not found" is an answer too. It answered within 4 ms while a queue hung, and not at all when the
  broker was frozen (run). On AMQP 0.9.1 no answer has a second meaning: the connection itself stands still. Then a new connection
  answers, and the publisher must replace its own. That alone is not enough: on the new channels the first message to the hanging
  queue holds back healthy ones for 65 s (run). A memory alarm comes as `ConnectionBlocked`. Other transports are not tested.
- How fast do the paused messages come back? The early claim keeps them out of the way of normal retries. But it read 253 pages
  after 500 batches, 819 while an old transaction was open, and about 5,000 when 300,000 rows of another paused type stood first
  (run on `SingleTable`). So it needs a lower bound, and a test at the full rate.
- What happens when a paused destination never comes back, or when the only message of a type is a bad one? In the trial, with a
  tenth of the delays, such a message was sent 11 times in 60 s and never became a dead letter. With the real delays that is about
  once per minute (calculated). **Decided (W13):** that stays so, with an alert after 5 minutes of pause.
- What do several dispatchers know of each other's pauses? Proposed: nothing, until a measurement shows a need. A pause in memory is
  lost at a restart, and the process must notice the hang again.
- How does an operator see a pause? Paused messages count neither in the present age metric nor in the backlog health check. They
  need a count and an age of their own, and an alert.
- What is the key? Today the type decides the destination. If step 3 stores a destination for each message, the key must contain it.
- Does it hold for all transports? With default settings NATS gives up after about 5 s and Kafka after about 20 s (read). The
  optional batch paths have one time limit for the whole batch. On AMQP 1.0 a destination with 128 unanswered sends was reported
  as an outage of the broker, and the worker then sent nothing more to any destination. Since the repair (not released) that holds
  only for a publisher with one target; with `RoutingKeyForType` or wire formats it is `Unavailable`
  ([open faults](2026-12-26-adoption-questions-q5-q30.md#open-faults-in-released-code-and-texts)).

**Material that exists:** the experiments `benchmarks/Experiments/e2-broker-stall` and the stall arm in
`benchmarks/Outbox.Gates/StallArm.cs`, and the proxies in the test project that pause or slow down a connection.
**None of them hangs a single destination on a real broker.** That test is new: for example three RabbitMQ nodes, a quorum queue
with only two members, and a healthy classic queue on a node that stays up. Stop one of the two members. With two nodes stopped
every quorum queue with the same three members loses its majority, and only the classic queue on the last node still works (run).
Run it on both table layouts, with used and with new channels, with more than 32 unanswered messages, and with several
routing keys bound to the queue that hangs.

**Test at least, on both layouts:** a first batch that hangs completely; a paused row that spent attempts before; healthy messages
and normal retries beside the pause; a second dispatcher; a restart during the pause; short total stops of the whole broker; one bad
message among good ones, and one that is the only message of its type. Check that attempts stay unchanged, count the updates per
paused row, and count second copies for each destination.

**Both kinds of installation count** (W23): one broker cluster for each service database, and a shared one, where partial outages
are more likely. The reference broker is a cluster with quorum queues (W5), so the test with a lost majority is required. The
repairs of the open faults (W2, not released) only end the stops of the RabbitMQ publishers after many unanswered messages; the
trial on AMQP 0.9.1 succeeded (run). On both transports a refusal is plain `Unavailable`, so a full outage spends no retries as long
as the process also reads fresh rows, but a fresh batch made only of the hanging queue's rows waits until
`ChargeUnavailableAfter`. They do not end the full stop described above, and they do not pause a destination.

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
  10.1.1. The repository tests 8.5.12, 6.59.1 and 10.0.2, and the Wolverine package is limited to versions below 7.0.
- **Wolverine 6 and 7 are both compared** (decided, W25). The two cannot be loaded in one process, so each has a build and a
  process of its own, and they run in turns. The native arms of version 7 need nothing from this library. An arm with this
  library's Wolverine package on version 7 needs that package to support 7 first.
- **The repair for Npgsql 11** ([open faults](2026-12-26-adoption-questions-q5-q30.md#open-faults-in-released-code-and-texts), W26).
  Wolverine 7.4.3 brings Npgsql 11, and without the repair this library's dispatcher cannot run in the same process.

### What must be built

1. **Separate processes for producer, dispatcher and consumer,** with real defaults. The present comparison runs in one process,
   and its own text says that it does not measure equal work. On one Linux host all processes share the clock behind `Stopwatch`
   (run), so their time stamps can be compared.
2. **Five arms for MassTransit:** direct publish without an outbox; native with defaults; native tuned; this library with the
   unchanged native consumer; this library on both sides. Then Wolverine 6 and 7, then CAP.
3. **Fault tests for every arm:** stop after the commit, kill between send and save, broker restart, lost confirmation (the
   connection stays open and only the answers of the broker are held back; the present test proxies cannot do this), database
   restart, consumer killed before and after its commit, a message without a route, a long outage, a producer switched while
   messages wait, a rollback after the event was added. "Kill" means SIGKILL, never a normal stop.
   - **Each fault run must show that the fault really happened at the planned point,** for example that a message was sent and
     its row not yet saved. Without that the run is void and does not count as passed.
   - A confirmed commit has exactly one effect, with the content and the application headers that were sent. A rolled-back one has
     none. A commit whose answer was lost may have none or one, never two.
4. **A control of the harness itself:** it must find a planted loss, a planted second effect, and a planted event of a transaction
   that was rolled back.

### Rules that are fixed before the first run

- An arm that fails a fault test gets no speed result. The direct arm is the exception: it is only the reference. A kill between
  its commit and its send must show a lost event. If it does not, the test finds nothing and is void.
- The settings of both sides are written down first. Failed and invalid runs are published with their reason (B7). Each run also
  records what was really active on both sides: broker confirmations, persistent messages, `synchronous_commit`, and the time for
  which duplicates are remembered. In the tuned arms both sides remember duplicates for the same time (proposed).
- **Cleanup counts.** MassTransit and Wolverine delete a sent row at once. This library's default only marks it, and the cleanup
  service, which the host must register, deletes it later. CAP also marks first and deletes later (read). So the main runs have
  cleanup on and old rows whose age runs out during the run, so that rows leave as fast as they come. A second arm deletes at once
  (`DeleteMessage`). Both results are published, with the note that this arm cannot send a published event again.
- One main result: the highest steady rate that keeps both 100 ms limits, at least 1.5 times that of the tuned native path. For
  users far below that rate: at least 30% less CPU time per message (decided, C20).
  - Each step of the rate is run three times on both sides, in turns, and counts only when all three keep the limits. Near the limit
    the steps lie at most 10% apart (both proposed). Each side publishes the highest rate that passed and the next one that failed.
    With steps of 10%, a result of 1.5 can stand for 1.36 to 1.65 (calculated).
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
- The wire contract of step 3, proven with an application that is not part of this repository. Otherwise one fault spreads to every
  publish call.
- A list of the framework features that applications commonly use, from the public samples of the frameworks (proposed). It decides
  what goes into the table below.
- The inbox on the context of the scope, `AddInboxServicesOnSharedContext` (step 2, part 4). With an inbox on a context of its
  own, the events of a handler and its marker are saved in two transactions. So the adapter refuses to start with such an inbox.
  An application without an inbox does not need this registration.

### What must be built

1. **A capture of the finished message,** after the framework's own filters have run once. Capturing the object would lose
   everything that the filters add. The dispatcher then sends the stored bytes, headers and address as they are. If it published the
   message through the framework again, the filters would run twice. One call can have several destinations: Wolverine makes one
   message with its own id for each route (run). Each one is stored.
2. **A rule for the transaction.** Supported is one context in the scope, a publish call before a save on this context, and a commit
   by the code that owns the transaction. An adapter that cannot tell which transaction owns an event must refuse it. Storing it in
   a transaction of its own could announce work that is rolled back.
3. **A published table** of what is preserved, what passes through as before, and what is refused:

| Preserved | Passed through as before | Refused with a clear error |
|---|---|---|
| Ids, addresses, headers, transport properties, content type | Request and response | Scheduled messages |
| Scope and transaction, exactly one durable copy for each destination | | Other serializers, encryption |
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

**Risk.** A call that looks saved and is not. For this reason the unknown case is refused and never passed on in silence. The
migration text shows a small check for development: after a request that returned normally, warn when `ChangeTracker.HasChanges()`
is true. It can only warn, because a request that is rejected without an exception looks the same (Q7).

**Afterwards: a full messaging library?** Four conditions must hold together (decided, C22): the speed and outage promises are
proven; two applications run in production for three months, one of them from outside; three users have a need that the adapters
cannot meet; and there is a second maintainer or a fixed weekly time budget, with no open correctness defect. After the first
condition a small RabbitMQ consumer host can be the step in between.

**Done when** one real application changes only its registration, and its own tests still pass.

## 8. What the owner needs to supply, by date of need

| Needed before | What | Effort |
|---|---|---|
| step 4 and step 7 | A quiet machine and a time window for the runs | a date |
| step 8 | Is it still wanted after the comparison? If yes, one application to prove it: one that saves after its publish calls, on one context | one decision and a name |

The earlier version of this table also asked for the production disk, the distances, the load, the services that share a database
and the names of applications. The adoption design lists [what takes their
place](2026-12-26-adoption-questions-q5-q30.md#decided-by-the-owner-on-2026-12-28) (W23).

## 9. Rules for every step

- A failing test first, on both table layouts.
- Each part is a change of its own that can be merged alone.
- No text claims a result that was not measured. A figure names its machine and its settings.
- Repairs of defects go first and never wait for a step.
- Before the release, which comes after all steps (W22): the release notes name every change that a present user notices, and the
  README describes the released version.

## 10. What was not checked for this guide

- The split into parts and the "can run side by side" list are proposals. Nobody has tried them.
- No size or duration of the development work is given, because there is no basis for one. The hours in step 4 are machine time.
- File names and line numbers were read at step 1 and will move with step 2.
- An outside review was checked after the first version of this guide. Its points on steps 3 to 6 are included
  ([list](2026-12-26-adoption-questions-q5-q30.md#the-review-of-all-documents)).
- Two more outside reviews read this guide itself. What was taken over and what was not stands in
  [the adoption design](2026-12-26-adoption-questions-q5-q30.md#the-review-of-the-guide). The behaviour of MassTransit, Wolverine
  and CAP in step 7 and of MassTransit's cleanup in step 5 was read in their source, not run.
- The last two reviews read all design documents together
  ([results](2026-12-26-adoption-questions-q5-q30.md#two-reviews-of-all-design-documents)). The candidate for step 6, the SQL block
  for the new column and the broker probe were tried in small programs. None of them is code of the library yet.
