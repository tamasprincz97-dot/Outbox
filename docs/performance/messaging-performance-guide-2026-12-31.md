# Performance guide for the messaging library and the outbox below it

Date: 2026-12-31. Code read at commit `f9d822b3`; line numbers are of that commit, so check a line before you edit it.

This page is for an engineer who was not here and who will review this work or carry it out. It says what the paths cost today, what to
change in which order, how to measure each change, and which rule then decides. It covers the messaging library
([design](../design/2026-12-30-messaging-library.md)), the dispatcher, PostgreSQL, Npgsql and EF Core, RabbitMQ, Kafka and NATS, memory and
garbage collection, and the measuring itself.

**It is a plan.** Built are [MSG-1](#msg-1-one-failure-must-not-fail-the-neighbours-built) and the corrections [FIX-1 to FIX-5](#faults-to-correct-first). Three reviews came in after it was written; [section 12](#12-what-three-later-reviews-changed) says what they changed. The main claims were read again in the code; [section 11](#11-what-was-not-checked) lists what was not.

- [1. The short version](#1-the-short-version)
- [2. Rules for the work](#2-rules-for-the-work)
- [3. What the paths cost today](#3-what-the-paths-cost-today)
- [4. Order of work](#4-order-of-work)
- [5. Items before the packages are published (M1b)](#5-items-before-the-packages-are-published-m1b)
- [6. Items of the later milestones](#6-items-of-the-later-milestones)
- [7. Measuring](#7-measuring)
- [8. Small or conditional items](#8-small-or-conditional-items)
- [9. Do not do](#9-do-not-do)
- [10. Decisions for the owner](#10-decisions-for-the-owner)
- [11. What was not checked](#11-what-was-not-checked)
- [12. What three later reviews changed](#12-what-three-later-reviews-changed)

## 1. The short version

**Correct the faults first.** [FIX-1 to FIX-6](#faults-to-correct-first) come before any performance work. All six are corrected.

1. **The runtime itself is nearly free of allocations.** Of the 849 B for each message in groups of 16, about 760 B are RabbitMQ.Client. Our own
   processor takes 53 to 160 B in groups. More pooling in our code gains nothing that a user could see.
2. **The largest cheap gain was a setting.** `UseNpgsql(string)` left automatic preparation off, so PostgreSQL parsed and planned every
   statement of every group. All gates were measured with it on ([DB-1](#db-1-prepare-the-statements-by-default), built).
3. **Three things had no limit that need one:** the bytes that a receiver holds ([GC-1](#gc-1-bound-the-bytes-that-a-receiver-holds), built), the
   idle statements that a worker keeps per shape ([GC-2](#gc-2-bound-the-pool-of-recorded-statements), built) and the bytes of a claimed batch ([GC-3](#gc-3-bound-the-bytes-of-a-claimed-batch)).
4. **Some choices cannot be changed after the first release,** above all the arguments of a queue ([RMQ-3](#rmq-3-decide-where-the-queue-leaders-go)).
5. **M2 and M3 need rules before they are built:** a key at most once in a group ([MSG-3](#msg-3-a-group-holds-a-key-once-m2)), the destination
   from the row ([OUT-2](#out-2-take-the-destination-from-the-row-m2), built) and a paced scheduler ([OUT-1](#out-1-pace-the-scheduler-m3)).
6. **Rates and latency of the library are unproven.** It has no end-to-end harness ([MEA-2](#mea-2-the-end-to-end-harness)), and the comparison with other
   frameworks runs with the wrong garbage collector ([MEA-1](#mea-1-the-framework-comparison-needs-server-gc)).

## 2. Rules for the work

**Order of goals:** no lost message, effects once, clean stop and documented contracts come first. Then performance and few allocations.

**Labels.** Each figure has one of these:

| Label | Meaning |
|---|---|
| MEASURED | Measured for this page on 2026-12-31, on a shared virtual machine with 4 cores: .NET 10, Npgsql 10.0.3, PostgreSQL 17.11, RabbitMQ 4.4.2 |
| RECORDED | From another document of this repository |
| ESTIMATE | Arithmetic or reading; no run behind it |
| LEAD | A time or a rate from a shared machine. It decides nothing |

**What counts where** ([benchmark rules](benchmark-rules.md)):

- Bytes, statements, round trips, plans, buffers and WAL bytes are results on any host.
- Time, rate, CPU and p99 count only from a quiet Linux host. **There is none at present.** Items that need one are marked.
- Counts that depend on how full a group gets, such as acknowledgement frames, depend on time as well.
- Production is Linux with Server GC.

**How to carry out one item**

1. Read the item, then the `EGM.md` of the folder and the code. Search the performance documents for earlier trials.
2. Write the test or the measurement first and see it fail, or write down the figure of today.
3. The decision rule stands in the item. If you need another rule, write it down and commit it **before** the run.
4. Make the smallest change. Run the tests that the item names and then the whole suite: one table and Split layout, Npgsql 10.0.3 and 11.0.0.
5. Apply the rule word for word. A missed part means "not adopted" and the default stays. That does not prove that there is no gain. A new attempt
   needs a new rule, and the owner decides whether to make one.
6. Write down the result, also a bad one, with commit, host, samples and what was not measured.

**Safety.** Tests and harnesses create, truncate and drop. Point them only at a database that you made for them. Do not build or test
while a measurement runs on the machine.

**Settled; do not reopen:** Kafka's `linger.ms=0`; `AsyncWakeEvent`; `PublishParallelism` and `ConcurrentBatches` change only by a rule written before a run;
the default completion is `MarkProcessed` (`OutboxOptions.cs:205`) and `DeleteMessage` is the option.

**The probes** behind the MEASURED figures were throw-away programs and are not in the repository. Each item says enough to build its probe again. A figure that decides a default or a release must first become a test or a benchmark in the repository.

## 3. What the paths cost today

### 3.1 Receive, handle, commit, acknowledge

| Step | Where | Cost |
|---|---|---|
| Read the frame, make the delivery | RabbitMQ.Client | About 790 B with single acknowledgements and 786 B with one for 16. 8 KiB bodies cost the same (MEASURED) |
| Copy the body into a rented array, find the route | `RabbitMqReceiver.cs:212-230` | One copy; the client takes its buffer back after the callback |
| Take what waits, up to `GroupSize` | `RabbitMqReceiver.cs:255-267` | No wait for a fuller group. Wakes one idle worker ([RMQ-2](#rmq-2-wake-one-worker), built) |
| One DI scope for each group, only if the handler needs it | `GroupProcessor.cs:165-175` | 336 B with the handler (MEASURED) |
| Decode and run the handlers one after another | `GroupProcessor.cs:120-133` | One virtual call of ours |
| `Execute` | `RecordedSql.cs` | 0 B for each statement when warm (MEASURED) |
| One batch: lock limit, markers, statements, events | `NpgsqlRecordedBatch.cs:158-183` | One round trip and one commit for the group |
| Acknowledge | `RabbitMqSession.cs:170-188` | Usually one frame for the group |

**Bytes for each message, without broker and without the decoded message** (MEASURED, last three of four repeats, spread 10 B or less):

| Handler | Group of 16 | Alone |
|---|---:|---:|
| Only the marker, or one insert | 53 | 772 |
| One or four inserts and one event | 128 | 806 |
| Scoped handler | 149 | 1,142 |
| Scoped handler with a scoped service | 150 | 1,165 |
| Transient handler | 160 | 957 |

About 800 B is the fixed price of one send. A group of 16 divides it by 16.

**The whole path** (RECORDED, medians of three, Npgsql 10.0.3): 849 B in groups of 16 (gate 1,300 B) and 2,028 B alone (gate 2,400 B). This
is what is left for new features when messages come alone (ESTIMATE; the parts come from different programs, so measure the sum):

| Addition | Bytes | Sum alone |
|---|---:|---:|
| Today, singleton handler | | 2,028 |
| Scoped handler | +336 | 2,364 |
| One activity for each message, with its trace parent parsed | +472 | 2,500 without the scope: **over the gate** |
| Short consumer tag ([RMQ-1](#rmq-1-send-a-short-consumer-tag)) | -64 to -68 | |

**When something fails** (MEASURED, groups of 16):

| Case | Round trips | Handler runs |
|---|---:|---:|
| Healthy | 1 | 16 |
| 1, 4 or 16 failing statements | 3, 6, 17 | 16 |
| 1, 4 or 16 throwing handlers | 2, 2, 1 | 16 |
| 1 or 16 duplicates | 3, 2 | 16 |
| A constraint that is checked at the commit | 18 | 32 |
| 16 `ExecuteOne` on 16 rows | 1 | 16 |
| 16 `ExecuteOne` on **one** row | **31** | **31** |

### 3.2 The group on the wire

MEASURED with a counting proxy over 100 groups; one insert and one event for each message. CPU of the server process is a LEAD.

| Group | Settings | B/message | Server CPU, µs/group | Parse messages | Bytes sent for a group |
|---:|---|---:|---:|---:|---:|
| 1 | as `UseNpgsql(string)` makes them | 836 | 527 | 5 | 1,179 |
| 1 | + automatic preparation | 801 | 253 | 0 | 510 |
| 1 | + that and `No Reset On Close` | 728 | 153 | 0 | 377 |
| 16 | as `UseNpgsql(string)` makes them | 129 | 1,100 | 20 | 5,653 |
| 16 | + automatic preparation | 128 | 660 | 0 | 3,778 |
| 16 | + that and `No Reset On Close` | 123 | 520 | 0 | 3,645 |

### 3.3 Dispatch

| Step | Where | Cost |
|---|---|---|
| Signal after the commit | `OutboxNotifier.cs:21-25` | No allocation. A handler's own events wake the dispatcher of the same process without `NOTIFY` |
| Claim | `NpgsqlOutboxStore.cs:203-251` | One round trip. A claim of 100 out of 100,000 pending rows reads 117 buffers and writes 5,400 B of WAL (MEASURED) |
| Publish | `OutboxDispatcher.cs:715-1036` | At most `PublishParallelism` (16) unanswered |
| Save, commit, next claim | `NpgsqlOutboxReadBatch.cs:65-151` | One round trip for a full batch |

- The warm core allocates 0.0 B for each row without a listener (MEASURED). `WarmSequentialDispatch_AllocatesNothing` guards it.
- A batch keeps its connection and its row locks until its slowest message has finished. With one lane, the default, nothing else is claimed
  meanwhile. The limit is `PublishBatchTimeout`, 30 s.
- With `MarkProcessed` a row of 480 B writes 493 B of WAL for the insert and 490 B for the mark (MEASURED). The mark is never a HOT update, because
  `processed_on_utc` stands in the conditions of the partial indexes.
- The publisher over AMQP 0.9.1 takes 352 to 356 B for each message (RECORDED, [options](options.md)).

### 3.4 Good already; leave it

One round trip for each group and no connection held while handlers run. Typed parameters, reused statements, plain values for a group of one. Partial
indexes, sorted marker ids, the lower bound of the claim, `NOTIFY` outside the business transaction. Our own confirm tracking and pooled builders. One pooled
buffer for the payloads of a batch. No finalizers, no pinned handles, no `GC.Collect`. Open-loop load and planted faults in the harnesses.

## 4. Order of work

Effort: S is up to a day, M some days, L more than a week for one engineer.

| Phase | Items | Why now |
|---|---|---|
| **0. Built** | MSG-1 | A correctness fault |
| **0b. Before the registration is merged** | FIX-3, FIX-1, FIX-2, FIX-4, in this order | FIX-3: events are never sent. FIX-1: dead letters of healthy messages. FIX-2: a start that hangs |
| **1. Before M1b is published, any host** | FIX-5, FIX-6, GC-1, GC-2, RMQ-1, RMQ-2, DB-1 (all built; the time part of DB-1 is in phase 4), DB-2 (the warning is built), then MEA-3 with MSG-6, MEA-4 with DB-6 | Small, or they set defaults and public names that are hard to change later |
| **1. Decide before M1b is published** | RMQ-3, the queue argument of RMQ-9, OUT-3 | The arguments of a queue cannot change afterwards |
| **2. With the open parts of M1b** | DB-3 (EF Core), DB-4 (built), MSG-5 (activities), the rules for compressed bodies in MSG-10, MSG-7, GC-4 | Part of those features |
| **3. The harness** | MEA-1 and MEA-9 first, then MEA-2, MEA-6, MEA-8, MEA-10, GC-5 | Nothing about time can be decided before |
| **4. Quiet host** | The time part of DB-1; MSG-4, RMQ-6, OUT-3 (b), GC-6 | Needs the host |
| **5. M2** | OUT-2 (built), MSG-3, RMQ-9, MSG-10 | Rules of the milestone |
| **6. M3, M4** | OUT-1 and PG-4; PG-5 | Rules of the milestones |
| **7. M6, M7** | RMQ-4; KFK-1 to KFK-3 and NAT-1 | Largest work. KFK-1 comes before both new receivers |
| **Any time** | PG-3 (reproduce), OUT-4, PG-7 and section 8 | Independent |

## 5. Items before the packages are published (M1b)

### Faults to correct first

Two later reviews of the registration and the receiver named FIX-1 to FIX-5, and a third led to FIX-6. FIX-1 to FIX-4 were reproduced with throw-away tests on 2026-12-31 at `88481248`, and FIX-5 at `87c24e4a` with the test that stayed; FIX-6 rested on reading until its tests failed at `75966ab1`. Each starts with the test that fails today.

**FIX-1 to FIX-6 are built**, each with tests that failed before. The findings below describe the code before that. What came out differently from the text:

- **FIX-1:** the counters are `inbox.unknown_names_returned` and `inbox.unknown_names_counted` ([monitoring](../monitoring.md)).
- **FIX-2:** RabbitMQ.Client looks at a token only before it sends a request, and then waits 20 s for the answer (measured with 7.3.1), so each of these waits has a limit of its own. While the broker is away all queues of a host wait together.
- **FIX-3:** the servers are asked also when both addresses are equal, because the handlers need a database that answers. The store of the application, which nothing can compare, stops the start too.
- **FIX-4:** the faults found after an outage are part of FIX-2. The pool is made with the container, so two containers from one registration do not share it. A connection string without a host still fails in `UseNpgsql`.
- **FIX-5:** with 2 workers and a prefetch of 4 the receiver held 8 arrays after the first lost connection and 44 after the tenth; now 6 after each (MEASURED). The limit is one prefetch and the running groups, also those that began before the loss. A session puts a delivery into the buffer under its lock, so none can arrive after the buffer was emptied. A consumer that the broker canceled frees its bodies too, but its messages go back only when its running groups end: that is part of FIX-6. After a loss in the middle of the answers nothing more is written to the channel.
- **FIX-6:** a handler has 30 s for one message (`HandlerTimeout` of the host, `[Handler(TimeoutSeconds = …)]` for one handler, no limit on request). Then its token is canceled and the attempt counts, also when the handler returns normally afterwards, because it can have stopped in the middle. One that still runs 5 s later is left behind: another processor settles its group, only its own message counts, and its body goes back to the pool when it ends. At 8 of them the queue is no longer received from, its messages go back to the broker, and the health check is `Unhealthy` until one ends; this limit is provisional. The timer is not set for each message, so a healthy one costs two short locks and no memory. Not covered: a scoped service whose disposal never returns. A consumer timeout set on the broker was not tried in a test. The eight are not a hard maximum: handlers that run while the queue is being closed can be left behind too. `inbox.handlers_left_behind` shows how many there are.

#### FIX-1. The age of an unknown name must not come from the message id

- **Where:** `RabbitMqReceiver.ForUnknownName`.
- **Finding:** the age is read from the id on the wire. An event with an id from outside carries that id, so its time says nothing. MEASURED for a fresh message with a fresh AMQP timestamp: our own id goes back uncounted; a version 4 id and a version 7 id that is 40 days old are **counted**. In a deployment such messages reach the dead-letter queue, which is what the wait should prevent.
- **Change:** read the age from the AMQP timestamp. `RabbitMqConfirmedChannel` already sets it from the id of the outbox row, in whole seconds. Without a timestamp, use the id as today. A time more than `UnknownNameWait` away in either direction counts. The id stays the key of the inbox. Limit the line for counted messages to one a minute for each name, and publish a counter for returned and for counted ones without the name as a label, because names come from outside.
- **What stays:** the clock starts when the event is written. A replayed event, or one that waited in the outbox for more than a day, arrives too old and is counted. Say so, and say that `UnknownNameWait` can be raised for a long rollout.
- **Tests:** an event with an outside id through the real publisher, returned more often than the delivery limit: the broker's count stays 0; then the new consumer starts: one marker, one effect, one event, nothing dead. Also: no timestamp, a timestamp in the far future, and a wait of zero, which counts at once.
- **Effort S.**

#### FIX-2. A failed start must end

- **Where:** `RabbitMqReceivers.StartAsync`.
- **Finding:** if one queue is refused while a handler of another queue already runs, the rollback waits for that handler without a limit. MEASURED: with a handler that waits for its token, the start had not ended after 20 s, and the error stayed hidden. Without a running handler the same error came after 56 ms.
- **Change:** first connect and declare for all endpoints, then begin to consume. A refused queue is then found before any message is taken. If a start still fails, stop with a token that is canceled already: handlers are canceled, `AbortWait` (5 s) bounds the rest, and their messages go back uncounted. The first error is the one that is thrown.
- **Tests:** the case above with a barrier; afterwards no queue of the host has a consumer, and the message of the canceled handler has a count of 0.
- **Effort S to M.**

#### FIX-3. Handlers and dispatcher must use one database

- **Where:** `MessagingBuilder.AddStorage`; `OutboxRegistration.CheckAsync`.
- **Finding:** if the host has registered the outbox for database A, `UseNpgsql(B)` changes nothing there. MEASURED: the store reads from A and the handlers commit to B. Their messages are acknowledged and **their events are never sent**. The present check compares the registered writer with the store, and both are A. So by reading it logs nothing in this case.
- **Change:** give the data source of the handlers its own `OutboxRegistration`, so that the check sees it. For messaging a proven difference in server, database, layout or schema must fail the start and not only log. If only the text differs, ask both servers, as `CheckAsync` does, **before** the receivers take messages; while a server is away, the receivers wait.
- **Tests:** two databases with the same schema and layout fail; two pools on one database pass; both in both layouts and with another schema.
- **Effort M.**

#### FIX-4. Ownership and the check of handlers

- **The pool is not disposed.** `UseNpgsql(string)` disposes its data source only if somebody resolved `NpgsqlDataSource`. MEASURED: when nobody did, or when the host had registered one before, the pool still gave connections after the host was disposed. Let `MessagingDataSource` own it: the messaging services always resolve that one. A pool that the caller gave stays the caller's.
- **Keyed handlers.** A handler that is registered only with a key counts as registered, and the start fails with "No service for type …" (MEASURED). Ignore keyed registrations in `Register`, `InstanceOf` and `CheckHandlersAsync`.
- **A derived handler hides its base.** `CheckHandlersAsync` skips a type if any single instance is assignable to it. MEASURED outside Development: with a derived singleton the start passes although the base handler lacks a service, and then every message of the base fails. Remember the exact type for each endpoint.
- **Faults found after an outage.** A host that starts while the broker is away learns of a wrong password, an old broker or a refused queue only later, and then writes the same warning as for an outage for ever (read). Log these as errors and show them in a health check.
- **Tests:** each case above, with the registrations in both orders.
- **Effort S to M.**

#### FIX-5. Old messages must leave memory at a reconnect

- **Where:** `RabbitMqReceiver._buffer`.
- **Finding:** the prefetch bounds one channel, and the buffer is shared by all. If the workers are busy while the channel is lost, the copied bodies of the old channel stay until a worker reads them, and the new channel adds a full prefetch. N reconnects hold up to N + 1 of them (read, not reproduced).
- **Change:** when a session refuses further use, take its deliveries out of the buffer and give their arrays back, before the next session opens. Do not wait for a worker. Together with it [GC-7](#8-small-or-conditional-items), the body that arrives after the end. An array must be given back exactly once.
- **Test:** blocked workers and ten lost channels: the arrays held never exceed the prefetch plus the running groups; each array is returned once; all messages are committed once afterwards.
- **Belongs to** [GC-1](#gc-1-bound-the-bytes-that-a-receiver-holds): without it the limit there does not hold. **Effort M.**

#### FIX-6. A handler that does not return must end and count

- **Where:** `GroupProcessor`, `RabbitMqSession.EndAsync`, `RabbitMqMessagingOptions`.
- **Finding** (read, not reproduced): only a stop cancels the token of a handler, and the limit of one minute for a group is looked at between two steps. So a handler that waits for ever keeps its worker and the messages of its group.
  The broker does not help. Quorum queues have no consumer timeout by default, and from RabbitMQ 4.3 one that fires returns the message **without** raising `delivery-count` ([RabbitMQ](https://www.rabbitmq.com/docs/quorum-queues#when-is-delivery-count-incremented)). It also cancels the consumer. Our receiver then opens a new session while the old one waits for the group without a limit, and the message takes the next worker. It never becomes a dead letter.
- **Change:** a `HandlerTimeout` for each handler. At its end the token is canceled, and an exception that follows counts as the message's own; its neighbours do not count. A handler that ignores its token: after `AbortWait` log an error, reject its message, return the rest of the group uncounted, and go on with a **new** worker and processor. The old recorder must never be used again, because the handler may still write into it.
  State that a consumer timeout set on the broker must be longer than a whole group may take. One reusable timer for each worker, so that a healthy message costs 0 B.
- **Tests:** a handler that waits for its token and one that ignores it, each in a group with healthy neighbours: a dead letter after the delivery limit, every neighbour done once with a count of 0, and all workers still at work. One run with a consumer timeout on the broker.
- **Effort M.** Owner decision: the default. 30 s is a proposal; no limit by default keeps the fault for everybody who does not know the setting.

### MSG-1. One failure must not fail the neighbours (built)

- **Where:** `GroupProcessor.RecordAsync`.
- **Finding:** after a handler threw, the group went on in the same DI scope. If the exception left a scoped service unusable, as a `DbContext` that keeps what
  it could not save, each later message of the group failed too, and its attempt counted. MEASURED: of 8 messages with one bad one, 6 were rejected, 5 of them healthy.
  Repeated, that can bring healthy messages to the delivery limit.
- **Change:** the scope ends when a handler throws, and the next message gets a new one. What earlier messages recorded is values and does not need the scope.
  Cost: about 336 B for each message that throws; nothing for healthy groups.
- **Test:** `HandlerThatThrows_LeavesNothingInTheScopeOfItsNeighbours`. It failed before the change and passes after it.
- **What stays open:** a service that breaks without an exception. A test with a real `DbContext` belongs to [DB-3](#db-3-pool-the-context-of-ef-core).

### DB-1. Prepare the statements by default

**Built**, without part (d) of the rule, which needs a quiet host. The finding below describes the code before that.

- Counted on the wire: a warm group of 1 sends 0 Parse messages instead of 5 and a group of 16 sends 0 instead of 20, with one Sync for each group in both cases.
- **A migration found a fault.** When a table gets a column, the server refuses the old plan of a `SELECT *` or `RETURNING *` once for each connection, and the first message of the group was charged an attempt for it. Such an
  error now repeats the group, as a deadlock does. Other errors with the code 0A000 still count.
- The lock limit holds on a cold and on a warm connection, and a handler's own read that ends with a lock timeout leaves no broken statement, at any of its first four uses.

- **Where:** `MessagingBuilder.cs:50-53`; the batch in `NpgsqlRecordedBatch.cs:158-183`.
- **Finding:** `UseNpgsql(string)` sets only `Include Failed Batched Command`. Npgsql's `Max Auto Prepare` is 0 by default, and nothing else prepares the group. So the server parses and plans the
  lock limit, the markers, the outbox insert and each statement of the handlers, for every group. The allocation tests use `Max Auto Prepare=20` and the prototype used 50. **A user does not get what the gates measured.**
- **Change:** when the string does not name the setting, set `Max Auto Prepare=50` and `Auto Prepare Min Usages=2`. A value of the caller wins, also 0. Ask a plain `DbConnectionStringBuilder` whether the key was
  given; check first how `NpgsqlConnectionStringBuilder.ContainsKey` answers for a known key without a value. For `UseNpgsql(NpgsqlDataSource)` change nothing and write one line at the start when the value is 0.
  50 is a proposal: it must be more than the number of different texts that one connection sees.
- **Gain:** Parse messages from 5 to 0 for a group of 1 and from 20 to 0 for 16; bytes sent -57% and -33% (MEASURED). Server CPU -52% and -40% (LEAD). Allocation hardly moves. Round trips and WAL do not change, so with a slow disk the rate can stay the same.
- **Risks and tests:**
  - PgBouncer in transaction mode needs `max_prepared_statements` above 0: possible from 1.21, the default since 1.24. The dispatcher prepares explicitly, so it has that need already. Document `Max Auto Prepare=0` as the way out.
  - The server keeps the plans for each connection, so its memory grows with `Maximum Pool Size × Max Auto Prepare`. Say so beside the setting.
  - A text that sees the limit too late: the insert must not be parsed before the lock limit is set (`NpgsqlLockLimitedInsert.cs:15-18`). Within the batch the order holds. Add a test: a `LOCK TABLE` on the inbox still ends after `MarkerWait`, on a cold and on a warm connection.
  - A table that changes between two groups can raise "cached plan must not change result type" (0A000), above all with `SELECT *` or `RETURNING *`. Add a test and a sentence for migrations.
  - Handlers that read over the same data source have no protection against half-prepared statements after a local error. Add a test with a lock timeout there.
- **Rule:** adopt if (a) a warm group sends 0 Parse messages; (b) `GroupProcessorTests`, `InboxLockWaitTests` and `NpgsqlRecordedBatchTests` pass with the new default; (c) bytes for each message rise by at most 2%; and (d) on a quiet host
  the rate is at least 98% of the old one in the median of six alternating pairs, for groups of 1 and of 16. Until (d) can run, the owner may accept (a) to (c), because the prototype was measured with this setting.
- **History:** new here. For EF Core and handler SQL open as item 9 of [performance ideas](performance-ideas-2026-12-22.md).
- **Effort S.** Owner decision.

### DB-2. Compare the pool with the handlers at the start

**The warning is built**, for a connection string and for a given data source. A pool is never raised: that is the open decision below. A full pool is tested: the group goes back uncounted and commits later. The log does not name the full
pool beyond the error of Npgsql.

- **Where:** `MessagingBuilder.cs:50-90`; `GroupProcessor.cs:245-248`.
- **Finding:** all handlers, the dispatcher, the cleanup and the handlers' own reads share one pool. Npgsql allows 100 connections and waits 15 s for one. 13 handlers with 8 workers can ask for 104. When the wait ends, the group is treated as if the database were away: it goes back and
  the worker pauses. Nothing is lost, but a small pool looks like an outage. (Read, not reproduced.)
- **Change:** compute `sum(Concurrency) + ConcurrentBatches + 3` at the start. If the string names no `Maximum Pool Size`, set the larger of 100 and that sum; else, and for a given data source, warn when it is too small. Name an exhausted pool in the log. Document that
  `instances × Maximum Pool Size` must stay below `max_connections`. An `IHandleInTransaction<T>` handler holds its connection longer and can take a second one: count it twice.
- **Gain:** no throughput. It prevents 15 s of standstill and a wrong diagnosis. A connection is held only for the batch, so 1,000 groups/s at 3 ms need 3 of them (ESTIMATE).
- **Test and rule:** a pool of 1, two workers and one connection held outside: the new log line, and a commit afterwards. Adopt when it passes.
- **Effort S.** Owner decision: raise the pool, or only warn.

### GC-1. Bound the bytes that a receiver holds

**Built.** The finding and the change below describe the code before that. What came out differently:

- **`MaxMessageBytes` is a real limit.** A larger message is a dead letter at once, without a copy and without a handler. It is logged at most once a minute for each name and counted in `inbox.messages_too_large`. If it were handled, 32 messages of 16 MiB could take 512 MiB from a limit of 64 MiB.
- **`MaxBufferedBytes` needs `MaxMessageBytes`**, and at least the array for one message of that size. Otherwise the host does not start. The limit is for each handler class in each process: ten classes with 64 MiB can hold 640 MiB.
- **An array goes back before its message has its answer**, because the broker sends the next message for the answer.
- **After a lost connection** the new session starts with what the running groups leave free. When they have ended, a second consumer on the same channel gets the rest. If nothing is free, the receiver waits before it asks for messages, and never in a callback.
- **A handler that is left behind** keeps its place until it ends. If a message then finds no room, the receiver gives it back uncounted and opens a new session with a smaller prefetch.
- **The rule about the live heap was replaced**, because the heap also holds what the limit cannot cover: arrays that wait in the shared pool, the buffers of the client and the deserialized messages. The rule is now that the arrays in use never exceed the limit: under load, after a lost connection and beside a handler that is left behind; that a message above the limit is neither copied nor handled; and that the allocation gates hold without the options. The tests check all three. With blocked handlers, messages of 1 MiB and one byte and a limit of 64 MiB, the live heap grew by 76 MiB in three of three samples (MEASURED, one run), so the old rule of the limit and 10% would have been missed.
- The client has a limit of its own, `ConnectionFactory.MaxInboundMessageBodySize`. Keep it above `MaxMessageBytes`: it ends the connection and not only the message.

- **Where:** `RabbitMqReceiver.cs:36, 55, 226`; `RabbitMqMessagingOptions.cs`.
- **Finding:** the prefetch, 128 by default, bounds messages and not bytes. Arrays come from `ArrayPool`, which rounds up to a power of two: 128 bodies of 1 MiB and one byte take **256 MiB**, and all of it was still held after more than 20 full collections (MEASURED for the pool alone).
  Ten such handlers would need 2.5 GiB (ESTIMATE). A database outage or a slow handler keeps the prefetch full. The gate "memory inside a limit set before" has no such limit to use.
- **Change:** a `Prefetch` setting for each handler, and optional `MaxMessageBytes` and `MaxBufferedBytes`. At the start:
  ```csharp
  var bucket = (long)BitOperations.RoundUpToPowerOf2((ulong)Math.Max(16, maxMessageBytes));
  prefetch = (ushort)Math.Clamp(maxBufferedBytes / bucket, 1, workers * Math.Max(2, groupSize));
  ```
  Log the worst case. **Never 0:** in AMQP that means no limit. **Do not wait for a byte budget in the delivery callback:** the client has an unbounded queue of its own, and the memory would only move there.
- **Gain:** 64 instead of 256 MiB for those bodies with a limit of 64 MiB (ESTIMATE). Nothing for small bodies: 128 × 2 KiB is 256 KiB. A low prefetch makes smaller groups and so more commits.
- **Tests:** a body above the budget is still handled; prefetch 1 with 8 workers and groups of 16 goes on; a stop settles everything.
- **Rule:** with blocked handlers and a full prefetch the live heap is at most `MaxBufferedBytes` + 10% in three of three samples, and without the options the bytes for each message do not change.
- **Effort S to M.** Owner decision on the names. Apply the same limit to Kafka and NATS in M7.

### GC-2. Bound the pool of recorded statements

- **Implemented:** each recorded SQL shape keeps at most 256 idle commands. After a group's `Used` list grows beyond 4,096 entries of capacity, its capacity is reset to 16. The values of reusable commands are cleared and commands affected by provider errors are discarded. `RecordedSqlPoolTests` checks both limits. Three isolated .NET 10 Release pool-only probes on WSL with tiered compilation disabled measured 254,560 B retained after 10,000 three-parameter commands of one shape and again after 1,000 groups of 16. Each passed the 300,000 B rule. The per-shape bound does not bound the number of distinct SQL shapes or the separate recorded batch's memory. Reproduce with `DOTNET_TieredCompilation=0 dotnet exec Princz.Outbox.Test/bin/Release/net10.0/Princz.Outbox.Test.dll recorded-sql-retention` after building the test assembly in Release.
- **Where before the change:** `RecordedSql.cs`. The pool retained its largest group, including for a handler that calls `Execute` in a loop.
- **Finding:** a worker keeps one command for each statement of the largest group that it ever saw (MEASURED, three parameters): 100,312 B after 100 statements, 1,008,752 B after 1,000 and 10,233,392 B after 10,000. After 1,000 small groups it was still 10 MB. With 8 workers that is about 82 MB for one handler (ESTIMATE).
- **Change:** `if (_free.Count < 256) _free.Push(pooled);` in `Shape.Return`. Replace `Used` when its capacity is above 4,096. Correct the comment.
- **Rule:** at most 300 KB kept after the 10,000 case, and `WarmGroup_AllocatesLittleForEachMessage` keeps its limits. A group above 256 statements of one text then allocates about 1 KB for each further one.
- **Effort S.**

### GC-3. Bound the bytes of a claimed batch

- **Where:** `OutboxMessageBatch.GrowSlab`, `NpgsqlOutboxStore.ReadBatchAsync`.
- **Endless claim: real, and fixed.** MEASURED with PostgreSQL 17 and a limit of 4 KB instead of 2 GiB, in both table layouts: every drain failed on the same rows, sent nothing, charged no retry and released all rows, so small rows behind the large ones waited as well. The store now ends the transaction of such a claim and claims again only as many rows as fitted, at least one, so a second dispatcher gets all the others (`OutboxClaimPayloadLimitTests`). A claim cut short counts as a full one: the next read follows at once, and large rows at the head that this process cannot send are deferred as in a full batch, so the rows behind them go out. The store logs the first one as a warning, with the rows asked for and the rows that fitted.
- **Limit that stays: the time to read.** The second claim reads its rows again, the failed one first receives all its rows, and both share `BatchReadTimeout`. A claim just above 2 GiB so moves about 4.3 GB. Within the default 30 s that needs about 145 MB/s from PostgreSQL, and a larger claim needs more. A link of 1 Gbit/s carries about 118 MB/s, so there the claim takes about 36 s, times out and starts again without end: lower `BatchSize` or raise `BatchReadTimeout`. ESTIMATE: this is arithmetic, not a measurement.
- **Finding:** a claim is limited by rows. 100 rows of 1 MiB need at least 100 MiB, and while the buffer doubles, the old and the new one live together: about 192 MiB for a moment (ESTIMATE). The endless claim above `Array.MaxLength`, about 2 GiB, needs rows of 21 MB on average at 100 rows, or 2.1 MB at 1,000.
- **Still open:** record the size of the buffer (`outbox.batch.payload_bytes`).
- **Then, by the rule:** an optional `MaxBatchBytes`. The claim stops at the row that passes the limit and always takes at least one. PostgreSQL allows no window function beside `FOR UPDATE`, so the sum must stand over a CTE with the locked rows:
  ```sql
  WITH locked AS MATERIALIZED (SELECT id, octet_length(content) AS size, … ORDER BY id LIMIT $1 FOR NO KEY UPDATE SKIP LOCKED)
  SELECT … FROM (SELECT *, sum(size) OVER (ORDER BY id) - size AS before FROM locked) q WHERE before < $2
  ```
  **Do not build it like this.** The inner query locks all rows of the claim before the outer one drops any. MEASURED with 100 rows and room for 5: 5 were taken, and a second worker got **none** of the other 95 until the first one had committed. Only the rows that are taken may be locked. Open is how: to choose the ids without a lock and then lock only those lets two dispatchers choose the same ones, and the second then gets fewer or none. Test with two.
- **Rule:** build the option only if the recorded buffer passes 64 MiB in a workload that the owner names. Else document `BatchSize × largest body × (ConcurrentBatches + 1)`.
- **History:** open in [remaining ideas](remaining-ideas.md), section 3. Reading piece by piece was tried and closed. **Effort M.**

### RMQ-1. Send a short consumer tag

**Built.** The tags are the numbers 0, 1 and so on, because a receiver that gets more room adds a consumer to its channel. Median of three rounds: 866 to 793 B in groups of 16 and 2,064 to 2,021 B alone. The single rounds
differ by more than that gain.

- **Where:** `RabbitMqSession.cs:84`.
- **Finding:** without a tag of ours the broker makes a long one, and the client builds it as a new string for each delivery.
- **Change:** `BasicConsumeAsync(queue, autoAck: false, "c", this, ct)`. A tag must be unique in its channel, and a session has one channel with one consumer.
- **Gain:** 64 to 68 B for each delivery, 8% of the client's part: 790 to 722 B with single acknowledgements, 786 to 722 B with one for 16 (MEASURED).
- **Rule:** keep it if `WarmReceiver_StaysInsideItsAllocationGate` falls by at least 40 B for both group sizes, in the median of three. The management page then shows "c" for each consumer; the name of the connection tells them apart.
- **Effort S.** Do it first.

### RMQ-2. Wake one worker

**Built** as below. With one message at a time, eight workers cost 602 to 619 B more for each message than one worker before, and 148 B after. With a full queue, eight alternating pairs gave 786 B before and 792 B after in groups of 16, and
2,095 B and 2,082 B alone.

- **Where:** `RabbitMqReceiver.cs:55, 255-267`.
- **Finding:** all idle workers wait in `WaitToReadAsync`, and one message wakes them all (MEASURED, one message at a time):

  | Waiting workers | Wake-ups for a message | Bytes for a message |
  |---:|---:|---:|
  | 1 | 1.00 | 0 to 2 |
  | 2 | 1.90 to 1.99 | 92 to 96 |
  | 8, the default | 7.84 to 7.98 | 659 to 670 |
  | 16 | 15.92 to 15.98 | 1,433 to 1,438 |

  The gate test starts with a full queue and hardly shows this. Sparse and steady traffic pays it.
- **Change:** only one worker waits at a time, and it passes the turn on before it runs its group.
  ```csharp
  await _turn.WaitAsync();                       // SemaphoreSlim(1, 1)
  try { more = await reader.WaitToReadAsync(CancellationToken.None); if (more) Fill(group); }
  finally { _turn.Release(); }
  if (!more) break;                              // The next one sees the end of the buffer too.
  ```
  The semaphore allocates as well when a worker waits, so the gain is less than 660 B. It was not measured.
- **Tests:** a stop while all wait; a stop during a reconnect; one blocked handler while the others go on.
- **Rule:** with 8 workers and one message at a time at most 2 wake-ups and at least 300 B less for each message, and the gate test rises by at most 10 B.
- **Effort S to M.**

### RMQ-3. Decide where the queue leaders go

- **Where:** `RabbitMqQueue.cs:27-39`.
- **Finding:** a queue's leader is created on the node that the declaring connection reached. With one node in the connection string all leaders can gather there. The argument `x-queue-leader-locator` cannot be added later: the broker refuses the same queue with another value, code 406, in both directions (MEASURED). Every new instance would then fail its start.
- **Change, recommended:** document the policy `queue-leader-locator: balanced`, which needs no argument. The other way is the argument, now.
- **Rule:** on three nodes with 20 queues declared by one host: recommend it if without it one node holds more than half of the leaders and with it none holds more than 8.
- **Effort S.** Owner decision before the first release.

### OUT-3. One bad queue must not hold the others

- **Where:** `MessagingBuilder.cs:85-90`; `OutboxIsolation.cs:41-60`.
- **Finding:** a messaging host sends to many queues with one lane and without isolation. A queue that does not confirm holds its batch for up to 30 s, and all others wait. At 500/s these are 15,000 messages (ESTIMATE). The RabbitMQ publisher supports isolation already.
- **Change:** two separate switches for `AddMessaging`: (a) `DestinationTimeout` = 1 s and (b) `ConcurrentBatches` = 2. The defaults of the outbox packages stay.
- **Cost:** (a) needs one more database connection for each dispatcher and every dispatcher must know it; it must stay off where confirms normally take longer than half of `PublishBatchTimeout`. (b) weakens the order between batches and holds up to 200 rows locked.
- **Rule:** (a) if in five of five samples at least 95% of the healthy messages offered during a hang of 30 s complete within it and nothing is lost. (b) only by the gate that the owner kept on 2026-12-24 in the [performance plan](performance-plan-2026-12-22.md).
- **Effort S, tests M.** Owner decision. (a) works on any host, (b) needs the quiet one.

### DB-3. Pool the context of EF Core

- **Where:** the planned `UseEntityFramework<TContext>()`; one scope for each group in `GroupProcessor.cs`.
- **Finding** (MEASURED, bytes for each message with `IHandle<T>` and a scoped handler):

  | Handler | Context | Alone | Group of 16 |
  |---|---|---:|---:|
  | Touches the context | `AddDbContext` | 62,553 | 4,152 |
  | Touches the context | `AddDbContextPool` | 1,441 | 333 |
  | One LINQ read | `AddDbContextPool` | 12,157 | 11,026 |
  | The same, compiled query | `AddDbContextPool` | 4,975 | 3,850 |
  | The same, plain Npgsql | none | 3,391 | 2,365 |

- **Change:** register the context with `AddDbContextPool` on the messaging data source. Refuse at the start, in clear words, a context whose constructor does not fit a pool, and offer `pooled: false`. Recommend `EF.CompileAsyncQuery` for frequent reads.
- **Risk:** fields of the user's own context survive a lease, for example a tenant. Repeat the tenant test of [options](options.md), and test that a failed message leaves nothing for the next one, now that [MSG-1](#msg-1-one-failure-must-not-fail-the-neighbours-built) ends the scope.
- **Rule:** the pooled arm stays within 500 B of the same handler without a context, alone and in 16.
- **Effort M.** Owner decision: pooled by default.

### DB-4. `IHandleInTransaction<T>`: the last insert travels with the commit

**Built for the events that a handler publishes.** The insert takes the place of the check in front of the `COMMIT`, because it fails in an
aborted transaction as well. Counted on the wire, a warm message whose handler runs one statement takes 3 round trips with 0, 1 and 3 events; with events
it took 4. In one run the array insert with a round trip of its own allocated 2,778 B for each message with one event, and now 1,427 B (lowest of nine rounds).
A refused commit still counts its message, and a missing grant on the outbox still does not. Events that a handler adds to a context of EF Core are tracked rows as before.

- **Where:** planned. Reuse `NpgsqlInboxInsert`, `NpgsqlCheckedCommit`, `NpgsqlArrayWriteBuffer.BindRecorded` and `EFCoreCheckedSave`.
- **Finding:** `WarmMessage_IsThreeRoundTrips_WithAndWithoutEvents` now asserts three client Syncs for a warm transaction, including one statement of the handler. As tracked rows of EF Core, one event costs 21.1 KB and five cost 62.0 KB, against 11.6 KB with the array insert; that insert needed one more round trip in the unit of work and was undone (RECORDED, [EF commit](ef-commit-2026-12-24.md)). Here the runtime owns the transaction and the events, so the insert and `COMMIT` can share one batch.
- **Change:** (1) `BEGIN` with the claim; a duplicate ends here. (2) Use that transaction in the context, without EF's savepoints, and run the handler. (3) `SaveChangesAsync` only if there is something to save. (4) One batch with the events and `COMMIT`; without events the checked commit.
- **Risks and tests:**
  - PostgreSQL answers `COMMIT` of a failed transaction with a rollback and no error. Test: a handler that catches a failed statement must not be acknowledged.
  - EF's own commit interceptors do not run. Write that into the contract, and wake the dispatcher from the runtime.
  - Whether `NpgsqlTransaction` ends cleanly after a `COMMIT` sent as text is open. Try that first.
- **Rule:** use the batch if it needs no more writes to the socket than tracked rows with 1 and 5 events, allocates at least 5 KB less with one event, and all risk tests pass. Else use tracked rows.
- **Effort L.**

### MSG-5. Activities: one for each group

- **Where:** missing; `GroupProcessor.cs`, `NpgsqlOutboxWriter.cs:479`.
- **Finding** (MEASURED with a listener): an activity for each message costs 472 B with its parent parsed; one for 16 messages with a link to each costs 282 B a message, 144 B of it for parsing the string. For each message the gates would be missed: 849 + 472 = 1,321 B and 2,028 + 472 = 2,500 B (ESTIMATE).
- **Change:** nothing at all without a listener. With one: a span for each group with links, as the dispatcher has, and one for each message in groups of 1. Read the header as bytes with `TraceParentUtf8`. **Keep the parent of each message with its delivery and give it to the events which that message publishes,** or all events of a group join one trace.
- **Test:** two messages of two traces in one group; each event stays in its own trace.
- **Rule:** without a listener at most 16 B more. With one, report the figure. Proposed for the design: its gates hold without a listener. With one, a scoped handler alone would need about 2,770 B even with the short tag of RMQ-1 (ESTIMATE), over the gate of 2,400 B.
- **Effort M.** Owner decision. Users of MassTransit expect one span for each message.

### MSG-7. Say which message types are cheap

With reflection metadata and eight number and `Guid` fields, a positional record costs 320 B to decode, `required init` 128 B and plain `init` 64 B, which is the object itself (MEASURED). System.Text.Json collects constructor arguments first. Add a paragraph to the guide: `init` properties for messages of high volume, and `required` to notice a missing field.
First check that source-generated metadata has the same order. **Effort S.**

### GC-4. One memory recipe for the host

Put this table into the [user guide](../guide.md):

| Setting | Advice | Change it when |
|---|---|---|
| Server GC | `<ServerGarbageCollection>true</ServerGarbageCollection>` in worker projects; web projects have it | One CPU: the runtime takes Workstation GC anyway |
| DATAS | Leave it on | Pauses above 3% at full load, and below with `DOTNET_GCDynamicAdaptationMode=0` in the same run |
| Memory limit of the container | Always set. Bodies in flight (GC-1) + batches (GC-3) + base + native memory + 30% | |
| `GCHeapHardLimitPercent` | Leave it | Native memory, as the queues of librdkafka, needs more than the rest |
| `GCHeapCount`, `GCConserveMemory`, thread-pool minimum | Do not set | Only with a measurement of your own service |

The environment values of the heap settings are **hexadecimal**: 75 is `0x4B`. The settings were not compared for this library. Also state that trimming and native AOT are not supported: the handlers are found by reflection, once at the start. **Effort S.**

## 6. Items of the later milestones

### OUT-2. Take the destination from the row (M2)

- **Built.** `OutboxQueues` holds the allowed names by their UTF-8 bytes, and `OutboxDispatcher.CanSend` reads the metadata once for the check and
  the destination. The publisher still gets the row and looks the name up again, without an allocation, because the name of its own
  destination must also hold for a probe and for a message sent alone. Tests: `HangingQueue_PausesItsOwnRows_AndNoOtherRowsOfTheType` and
  `WarmSequentialDispatch_AllocatesNothing`, where 100 rows with a queue allocate less than 24 B together. The rest of this item is the state before.
- **Where:** `OutboxIsolation.cs:62-68` keeps the destination for each **type**; callers `OutboxDispatcher.cs:476, 933, 1084`; `RabbitMqIsolatingOutboxPublisher.cs:163`.
- **Finding:** in M2 the metadata of a row names a queue. One type then goes to several queues, and the pause for a hanging queue would stop healthy ones or be booked to the wrong one.
- **Change:** resolve one destination object for each message: from the metadata bytes if they name a queue, else from the type id. Keep a frozen table of the allowed queues, made at the start, with UTF-8 bytes as key and no string for a message. Pass the object to the publisher instead of `GetDestination(int)`. Parse the metadata once.
  An unknown name must not add an entry to the table.
- **Do this before the API of M2 is fixed:** `GetDestination(int)` is part of `IOutboxIsolatingPublisher`. A second method with a default body avoids a break.
- **Rule:** one type, two queues, one hangs and the other goes on; and rows with a destination allocate less than 1 B more than rows without.
- **Effort M.**

### MSG-3. A group holds a key once (M2)

- **Finding:** all handlers of a group read before anything is committed. So the second message for one row is always out of date: 2, 4, 8 and 16 messages for one row take 3, 7, 15 and 31 batches **and** handler runs (MEASURED). Alone they would take 2, 4, 8 and 16.
- **Change:** for `InOrderOf` it is not enough to run a key one after another. When a worker meets a key that its open group has, it closes the group and keeps the message as the first of the next. Until then the text of `ExecuteOne` should say: a row that many messages change belongs in `GroupSize = 1` or `IHandleInTransaction<T>`.
- **Risk:** the kept message is taken and in no group. A stop must settle it or give it back. Test that.
- **Decide first** where the key comes from. If the message must be decoded for it, do not decode twice.
- **Rule:** at most N batches and N runs for N messages of one key, and one batch for 16 keys.
- **Effort M.**

### RMQ-9. What the broker can do for order (M2)

- **Finding:** order over all instances needs `x-single-active-consumer`. That is an argument of the queue, and adding it later is refused with 406 (MEASURED). Also a returned message comes back behind later ones, so a failed message loses its place.
- **Change:** `InOrderOf` within a process maps the key to a worker. Order over instances is a choice when the queue is created. After a failure, later messages of that key wait instead of passing the failed one.
- **Rule:** two instances, one key and a failure in the middle: the committed order is right 100 times. Handlers without `InOrderOf` allocate at most 10 B more.
- **Effort M to L.** Owner decision: what order means after a failure, and the queue argument before the first release.

### MSG-10. Rules for filters, group handlers, sagas and compressed bodies

- **Filters:** compose the routes at the start. No `Func<Task> next` made for each message; pass a small readonly struct. A filter that returns after `next` still runs before the commit. Say so.
- **Group handlers:** a view over a list that the worker reuses and clears. A failure names no message, so one bad message costs up to 18 round trips and 32 runs, as a constraint at the commit does today. Offer a way to name it.
- **Sagas:** one read and one write for a group, with arrays. Several messages of one saga run on one loaded state.
- **Compressed bodies:** decode in the worker, not in the callback. Do not use `TryDecompress` (`ZstdDictionaryOutboxSerializer.cs:149`), which makes a new array. An unknown dictionary is a fault of the deployment and goes back uncounted; a damaged frame is a dead letter.
- **Rule for each:** 0 B in `WarmGroup_AllocatesLittleForEachMessage` when it is not used.

### OUT-1. Pace the scheduler (M3)

- **Finding:** the claim takes rows in the order of their ids. If all due rows move at once, every later normal message waits behind them: 100,000 rows are 9.2 s at 10,897/s, and one move of 1,000 rows is 92 ms of the 100 ms limit (ESTIMATE from a RECORDED rate on Windows). The gate of M3 would fail.
- **Cost of a move** (MEASURED, rows of 1,008 B, claims of 100, delete on completion): the move writes 1,433 B of WAL for each message and the dispatch 123 B.
- **Change, step 1:**
  1. `pg_try_advisory_xact_lock`, so that one instance moves at a time.
  2. Count the pending fresh rows up to a limit: `SELECT count(*) FROM (SELECT 1 … LIMIT $cap) q`.
  3. Move `greatest($floor, $cap - count)` due rows. The floor keeps normal traffic from starving the scheduled messages.
  4. Signal after the commit, and go on while rows are due and there is room.
  Start with `cap` = drain rate × 50 ms, about 500 rows at 10,000/s.
- **Step 2, only by the rule:** publish due rows straight from `scheduled_messages`. It saves the 1,433 B. It needs an id that was stored when the message was scheduled.
- **Rule:** step 1 ships if the p99 of 500/s normal traffic stays within 100 ms in five of five samples while 100,000 messages fall due in one second, and nothing is lost. Step 2 is built only if it then drains them at least 1.3 times faster in five of five pairs.
- **Effort M; step 2 L.** Quiet host for the gate.

### PG-4. The table of scheduled messages (M3)

Sketch, **not run**:

```sql
CREATE TABLE outbox.scheduled_messages (
  id uuid PRIMARY KEY, due_at timestamptz NOT NULL,
  type_id int NOT NULL, content_format smallint NOT NULL, content_encoding smallint NOT NULL,
  correlation_id uuid, traceparent text, metadata text, content bytea COMPRESSION lz4 NOT NULL
) WITH (/* the parameters of OutboxSchema.cs:22-32 */);
CREATE INDEX ON outbox.scheduled_messages (due_at, id);

WITH picked AS MATERIALIZED (
  SELECT id FROM outbox.scheduled_messages WHERE due_at <= statement_timestamp()
  ORDER BY due_at, id LIMIT $1 FOR UPDATE SKIP LOCKED),
moved AS (DELETE FROM outbox.scheduled_messages s USING picked p WHERE s.id = p.id RETURNING s.*)
INSERT INTO outbox.outbox_messages (…) SELECT … FROM moved;
```

- **The id of a moved row must come from the time of the move,** not from the due time. `FreshClaimBound` skips ids that are too old, and such a row would wait. `uuidv7()` exists only from PostgreSQL 18; else send the ids from .NET.
- **Cancel** is `DELETE … WHERE id = $1`, without `SKIP LOCKED`. One row means in time; none means too late. No status column.
- **Recurring messages:** a unique key of schedule and due time with `ON CONFLICT DO NOTHING`, so that two hosts create an occurrence once.
- No updates, so no free space in the pages. A new due time is a delete and an insert.
- **Rule:** each message moves exactly once in 20 runs with two hosts, and the last move reads at most twice the buffers for a message that the first one reads.

### PG-5. The tables of sagas (M4)

- Sketch, not run: `id`, `version`, `state jsonb COMPRESSION lz4`, `completed_at`; `fillfactor = 80`; one partial index on `completed_at`. **No index on a column that changes at each step,** so that the updates stay HOT.
- **One lock order everywhere:** the inbox markers sorted by id, then the insert of missing sagas, then `SELECT … ORDER BY id FOR UPDATE`, then one update for each saga with the last state of the group.
- **Purge** a completed saga only after the inbox retention and a margin, so that it outlives its last marker.
- **Measure** the share of HOT updates and the WAL for a step at fill factors 100, 90, 80 and 70 and states of 300 B, 1 KB and 4 KB. Above about 2 KB the state goes to TOAST, and each step writes it anew, although the update of the row stays HOT. So add 8 KB, and report the growth of the TOAST table beside the share of HOT updates.
- **Rule:** the highest fill factor with at least 90% HOT updates at 1 KB; if none reaches it, 100. And no deadlock with 1,000 sagas and one hot one on 8 workers.

### RMQ-4. A receiver of our own (M6)

- **Finding:** after RMQ-1 the client still takes about 720 B for a delivery. No setting avoids its strings, its properties object and its copy of the frame. The prototype took 7 B (RECORDED).
- **The gates are not safe with it alone:** the prototype with its own receiver needed 1,252 B in groups of 16 and 2,344 B alone, against gates of 500 and 1,600 B. That count includes the decoded message, and the gates do not, so measure the real path first.
- **Parts:** a reader over a large pooled segment; each delivery holds a count on its segment, and a body that crosses segments is copied; answers of a group in one write, rejects first; `basic.qos` as today and also a limit for the segments held.
- **Missing in the prototype:** heartbeats, TLS, SASL EXTERNAL, `connection.blocked`, a close or a cancel by the broker, a new secret, reconnect.
- **Stages:** (1) the parser, fed at every split position of a recorded stream and with random damage; (2) plain TCP behind an internal setting; (3) TLS and the rest; (4) all receiver tests against both receivers and a long run with faults; (5) opt-in release. RabbitMQ.Client stays the default until that has run in production.
- **What it is worth:** the client is 761 of 2,019 B in the prototype at 512 B, but 757 of 17,358 B at 8 KiB, 4% (RECORDED). Decoding takes the rest, and MSG-7 lowers that for a paragraph of documentation. The outbox is tuned for 4 to 8 KiB.
- **Begin only if** a prototype on the quiet host shows a higher rate or a lower p99 at 4 to 8 KiB, by a rule written before the run, or the owner names small messages as a goal. Stage 1 may come earlier.
- **Rule:** the gates of the design: at most 50 B for a delivery, 500 B and 1,600 B for the path. **Effort L.** Owner decision: whether to carry an implementation of AMQP.

### KFK-1. A failed Kafka message moves on with its marker (M7)

- **Finding:** Kafka cannot return one message. The design writes a row for a retry or dead-letter topic "into the same batch", but the failed message was taken out of that batch. An insert of its own without a guard is wrong too: after a crash between the insert and the offset the message comes again, has no marker, fails again and makes a **second** retry event.
- **Change:** a step of the processor for brokers that do not count deliveries. For each failed message one transaction writes the marker of the original **and** one outbox row for the retry topic, or at the limit for the dead-letter topic. If the marker exists, the row is not written. Then the offset may pass.
  The retry needs a marker id of its own, derived from original id, consumer and attempt. Give it a version 7 layout: the 48 time bits of the original, then 74 bits of a hash over those three. The inbox reads the age from the time, and it keeps new markers together in the index. A version 5 id has no time. The original id and the attempt travel as headers. The retry topic belongs to one consumer. A message without a valid id gets one from topic, partition and offset.
- **Cost:** nothing without failures; one commit for each failed message.
- **Rule:** the process is killed between that commit and the offset, 100 of 100 times with one retry event for each attempt and at most one effect; the normal path has the same statements and 0 B more.
- **Effort M.** Owner decision: does the key of a failed message wait and block its partition, or move on and lose its order? Recommended: chosen for each handler, with "move on" as the default.

### KFK-2. The Kafka receiver (M7)

1. One thread polls, and only it calls pause, resume, seek and assign. It never waits for a handler.
2. Each assigned partition is a session with a generation, a bounded queue and at most one group in flight. Groups hold records of one partition in order; partitions run in parallel.
3. After the commit, store the offset behind the longest prefix that is finished. What comes again finds its marker.
4. First version: both automatic settings off, and an explicit commit of the finished prefix after each group. The variant with `EnableAutoCommit=true` and one `StoreOffset` for each group needs fewer requests, but commits up to 5 s later. Adopt it only if it passes the tests of a revoke and a rebalance, and then by a rule written before the run.
5. A full queue pauses its partition and goes on at half.
6. Database away: pause, new generation, seek back to the first open offset, resume later.
7. Revoked: take no new group, wait for the running one for a bounded time, commit the prefix, unassign. Lost: wait for nothing and commit nothing.
8. Only the incremental assign calls, with `cooperative-sticky` as the default.
9. Lower `queued.max.messages.kbytes`. Its default is 64 MiB of native memory for each consumer; start with 8 MiB. This is the limit of [GC-1](#gc-1-bound-the-bytes-that-a-receiver-holds) for Kafka.

Keep the offsets in Kafka. An offset row in PostgreSQL adds an update for each group and does not replace the marker. **Rule:** no lost and no doubled effect in each failure test of M1, in a rebalance with a group in flight and in a stop with a gap. Rates only on the quiet host. **Effort L,** after KFK-1.

### KFK-3. Choose the Kafka client by its bytes (M7)

- **Finding:** from the client's code, Confluent makes about 1.0 to 1.3 KB of objects for a record with five headers (ESTIMATE). Dekaf has a raw batch API with structs.
- **Change:** a small internal interface around the client: poll, pause, resume, seek, store, revoked. With Confluent: only the headers in `ConsumeResultFields`, and a deserializer that copies the body into a rented array.
- **Rule:** if the raw path of Dekaf takes at least 500 B less for a record and passes the failure tests, offer it as the second receiver. Confluent comes first. **Effort S** to measure; owner decision.

### NAT-1. The NATS receiver must not spend deliveries on an outage (M7)

- **Finding:** `MaxDeliver` counts each delivery, also after a `Nak` or a timeout. The design's "`Nak` with a delay" while the database is away uses up the attempts of healthy messages. At the limit the server stops delivering, and it has no dead-letter queue.
- **Change:** a durable pull consumer with `MaxDeliver=-1`; the receiver decides about dead letters by the delivery number. Database away: keep the group, send `AckProgress` before half of `AckWait` has passed, and fetch nothing. `AckWait` of 2 minutes, longer than a group may take. A plain `Ack`; a lost one brings a duplicate that its marker skips. A dead letter is written as in KFK-1, then `Term`. A crash still costs one attempt; document it.
- **Rule:** no dead letter and no lost message when the database is away for ten minutes with a limit of 5. **Effort L.** Owner decision on `MaxDeliver=-1`.

## 7. Measuring

### MEA-1. The framework comparison needs Server GC

- **Where:** `framework_comparison.py:194`; `Shared/RoleSettings.cs:60`.
- **Finding:** the harness starts its processes without `DOTNET_gcServer`, and no project sets it. The mode is written down and nobody checks it. A session of up to 20 hours would answer the question for the wrong collector. The fault results stay valid.
- **Change:** `env=dict(os.environ, DOTNET_gcServer='1')`, and a run with a role that says `serverGc: false` is void. Leave DATAS on for times.
- **Rule:** no measured session before every role says true. **Effort S.** The same for the gates and experiments that force Workstation GC (GC-6): write the mode into each result.

### MEA-9. A failed control must fail the session

`session()` returns early when the control fails (`framework_comparison.py:917-919`), and `main` returns 0 (`1062-1064`). `full-benchmark.sh` then does not name the part. Return the result, with a unit test. **Effort S,** together with MEA-1.

### MEA-3. Tight limits beside the gates

- **Where:** `GroupProcessorTests.cs:609-636`, `RabbitMqReceiverTests.cs:568-605`, `WarmAllocation.cs`.
- **Finding:** the limit for a group of one is 1,640 B, and the path needs 802 to 832 B; for 16 it is 540 B against 108 to 147 B (MEASURED, one process, ten rounds). Commit `9992133c` made it that cheap and could be undone without a failing test. `WarmAllocation` also stops at the first round below the limit, so one lucky round hides an increase.
- **Change:** keep the gates of the design. Add a second limit in a process of its own with `DOTNET_TieredCompilation=0`, median of nine rounds, no early stop: the recorded median + the larger of 24 B and 3%, one constant for each Npgsql version. A figure 5% below asks for a lower constant.
- **With it (MSG-6):** add an arm with a scoped handler, limits + 40 B in 16 and + 400 B alone, and send the headers and properties that our own publisher sends.
- **Rule:** adopt when ten unchanged processes pass on two hosts and the undone commit fails ten of ten times. If the spread is above 3%, keep only the test of the group. **Effort M.** Do it before M2.

### MEA-4. Count round trips in CI

**Built** for PostgreSQL through Npgsql, without an EF Core handler and with the store of the dispatcher, not its loop: 20 warm rounds each have the same number of `Sync` and of `Query` messages, because a separate `COMMIT` of Npgsql is a `Query` without a `Sync`. New group 1, all duplicates 2, some duplicates 3, a failed statement 3, a handler that throws 2, `IHandleInTransaction<T>` 3 with one statement of its handler, claim 1, save 1, save with the next claim 1. The finding below describes the tests before that.

- **Finding:** the gate "one round trip for a group" has no test. The gate counts `ReadyForQuery`, and with the shipped settings a warm group answers with 2 of them, because the session reset of the pool has its own. It is still one round trip (MEASURED). Read literally, the gate fails although the code is right (DB-6).
- **Change:** a proxy that reads the frames and counts the **`Sync` messages of the client**. 20 fixed groups, straight into `GroupProcessor`, after the warm-up. The same for the claim and save of the dispatcher, a duplicate group and a failed group. One added `SELECT 1` must make the test fail.
- **Rule:** the same whole number in 20 of 20 runs. **Effort M.** The new wording of the gate is the owner's decision.

### MEA-2. The end-to-end harness

New arms of `benchmarks/Outbox.FrameworkComparison`. It makes seven gates of the design decidable.

- **Path:** business commit with event, outbox, dispatcher, RabbitMQ, receive, handler, commit, acknowledgement. Producer, dispatcher and consumer are processes of their own on one host. Three RabbitMQ nodes with quorum queues; PostgreSQL with `benchmarks/postgresql.conf`; Server GC.
- **Arms:**

  | Arm | Consumer | Purpose |
  |---|---|---|
  | `guide-1`, `guide-16` | The loop of the user guide | Reference of the 95% gate |
  | `messaging-1`, `messaging-16` | `Princz.Messaging` | Under test |
  | `masstransit-tuned` (version 8), `wolverine6-tuned`, `wolverine7-tuned` | Theirs, tuned | C20 and C21 |
  | `library-library` | Framework handler with our inbox | What users have today |

  Compare 1 with 1 and 16 with 16. Never compare 16 with 1 and call it the speed of the library.
- **Cells:** 8 KiB, one insert and one event, one consumer, local database, `MarkProcessed`. Then change one factor at a time: 512 B and 64 KiB; groups of 4 and 64; an empty handler, a read with `ExecuteOne`, a wait of 20 ms, 1% bad messages; 2 and 4 consumers; 1 ms more to the database; `DeleteMessage`.
- **Load:** open loop. Event *n* is due at `start + n / rate`, and its latency starts there. What cannot be sent counts as dropped. 10/s for 300 s, 500/s for 120 s, then the highest rate in steps of 10%, three passes each.
- **A hook is needed:** a handler returns before its group commits, so a time taken in it is too early. `GroupProcessor` should call an internal hook with the ids after the commit. Check that it allocates nothing.
- **In every run:** each confirmed business commit has exactly one effect for each consumer, a rolled-back one has none, and an unknown one has zero or one. One lost or doubled effect fails the run and gives no speed.
- **Controls first:** a planted loss, a planted double, a planted event of a rolled-back transaction, an arm against itself, and a planted delay of 35 ms that must read as 25 to 45 ms.
- **Faults beside the present eleven:** the channel alone closed; the consumer cancelled; one of three nodes lost; packets dropped; the database away for 60 s; a marker held by an open transaction; a poison message. Each must show that it happened.
- **Recovery** ends at the last business commit of the backlog, not at an empty outbox.
- **Overload:** ten minutes at 1.5 times the highest rate with a memory limit (proposed 512 MB): no restart, and flat memory in the second half.
- **Rules:** at least 95% of the guide's loop with the same group size, and at 1 ms more and groups of 1 at least one step higher; C20 and C21 as they are; p99 within 100 ms in every run; with 1% bad messages at least 80% of the healthy rate; below 3% of the time in pauses.
- **Order:** the role and the controls, the faults, a smoke run, allocations and round trips, then the quiet session, about 7.5 hours (ESTIMATE). **Effort L.**

### GC-5. How to look at memory

Release build, Server GC, two minutes of warm-up, a constant rate. The commands were not run for this page.

```bash
dotnet-counters collect -p $PID --counters System.Runtime --refresh-interval 5 --duration 00:10:00 --format csv -o counters.csv
dotnet-trace collect -p $PID --profile gc-collect --duration 00:10:00 -o gc.nettrace
dotnet-gcdump collect -p $PID -o before.gcdump
```

Take a second dump after at least 30 minutes of the same load. A dump forces a full collection, so never take one inside a timed window.

| Metric | Limit | Counts on a shared host |
|---|---|---|
| Bytes for each message | The gates | Yes, with `DOTNET_GCDynamicAdaptationMode=0`: with DATAS the counter can read too low (RECORDED) |
| Live bytes after a full collection, first against last quarter of 30 minutes | +2% or 2 MB, the larger | Yes |
| Bytes promoted from generation 0, over ten minutes | Slope at most 5% | Mostly |
| Share of time in pauses | Below 3% | No |

The soak contains three lost broker connections, three outages of the database, one group with 10,000 statements and one burst of large bodies. Runs for bytes turn DATAS off, runs for pauses leave it on. Do not mix them.

### The protocol for the quiet host

1. Linux on x86-64 with dedicated cores: at least 8 for end-to-end runs (a proposal), 4 for micro runs. .NET 10, Docker, Python 3.12. At least 100 GB free for the outage of one hour.
2. Check out one commit, with MEA-1 and MEA-9 in it. No worktree inside the folder.
3. Write the question, the one main result, the threshold and the reasons for a void run into a file, and commit it before the run.
4. Stop `cron` and the timers of the updates. `sudo bash benchmarks/Outbox.Gates/host.sh tune` on bare metal.
5. `bash benchmarks/Outbox.Gates/host.sh check`: no steal and no CPU pressure. Again after an hour. Steal of 1% or more: stop.
6. Keep the output of `pg_test_fsync` on the volume of the WAL.
7. `RESULTS=$HOME/results/smoke bash benchmarks/full-benchmark.sh --smoke`, then look for `serverGc` in the results. Every value must be true.
8. Run in `tmux`. Nobody logs in, builds or tests meanwhile. Step 4 takes about 9 hours, all parts at most about 36 (calculated by the script).
9. Before reading a result: the controls passed, an arm against itself shows no difference, and each void run has a reason from the list.
10. Apply the rule word for word. Write the document with commit, host, collector, samples, ranges, void runs and what was not measured.
11. `host.sh restore`, start the stopped services, copy the results away.

**Statistics:**

| Question | Samples | Rule |
|---|---|---|
| Faster | 10 pairs, order alternating | Ahead in 9 of 10, **and** the median gain is at least the threshold: 5% shared, 3% dedicated, 1% bare metal, or twice the spread of an arm against itself |
| Not slower | 10 pairs | `mean - 1.833 × sd / √10` of the ratio is at least 0.95 |
| Highest rate | 3 passes for each step | All three hold the limits |

The rule in an item wins over this table. The pair is the sample, not the message. No further rounds after looking. Never average percentiles. "No difference shown" is not "equal".

### Smaller items for the harnesses

- **MEA-6:** build `Outbox.EndToEnd`, `Outbox.Comparisons` and the comparison projects in `tests.yml` too. A change of the library can break them today without a sign in its pull request. All of them compile at this commit. Rule: less than 2 more minutes. **S.**
- **MEA-7:** start the allocation comparison of base and head by a label and once a week, with a lane for messaging. Rule: three runs of base against itself report no difference. Owner decision, because it costs CI minutes. **S to M.**
- **MEA-8:** `host.sh:6-8` advises `isolcpus` for harnesses with many threads. The kernel then does not spread them, and all can end on one core. Use a cpuset or `taskset` there and keep `isolcpus` for one busy thread. From the kernel's documentation, not reproduced. In the same edit: `ServerGarbageCollector` in `protopromise-benchmarks-guide.md:285` and `e15-pipeline-allocations.csproj:6` is no property of the SDK; it is `ServerGarbageCollection`. **S.**
- **MEA-10:** `Outbox.Micro/dedicated-host.md` checks out an old branch in step 1. Move the protocol above into [benchmark rules](benchmark-rules.md) when it has been used once. **S.**
- **MEA-5:** use `WarmAllocation` only for tests that count the whole process in one round. No false failure was reproduced. **S.**

## 8. Small or conditional items

| Item | Finding | Change and rule | Effort |
|---|---|---|---|
| **MSG-4** Commit slow groups in parts | With handlers of 5 ms and 16 waiting messages the mean time to the commit was 128 ms in a group of 16, 81 ms in groups of 4 and 71 ms alone (LEAD). Nothing commits before the last handler | Send when 10 ms have passed since the last send. Adopt if p99 falls by at least 20% at 5 ms in five of five pairs and the rate at 0 ms stays at 98%. Until then advise a small `GroupSize` for handlers that read | S to M, quiet host |
| **MSG-9** Two checks for our own commands | `Execute` searches all recorded commands for the same object (`NpgsqlRecordedBatch.cs:92`): S²/2 comparisons | A path for pooled commands that skips it. Only if it takes over 5% of the time of 1,000 messages with 10 statements. `COMMIT` must still be refused | S |
| **PG-2** Vacuum of the inbox | `inbox_messages` has the server's defaults, so a vacuum starts after 20% dead rows. One marker takes 119 B (MEASURED). Two documents disagree on the change | `VACUUM` takes an exclusive lock to cut empty pages off the end of a table. The purge deletes the oldest markers, so few pages at the end get empty; whether it ever happens is to be seen. In the planned soak compare scale factor 0.02 and `vacuum_truncate = false` with today. Adopt if the size is at least 15% smaller, vacuum reads at most 1.5 times as much, and the p99 of the insert rises by at most 5% | S, soak L |
| **PG-3** The plan after `ANALYZE` of an empty outbox | After an `ANALYZE` with 0 to 20 rows and 7 polls the kept plan reads and sorts everything: 7,243 buffers and 53 MB on disk for one claim of 100, against 117 (MEASURED). Not shown without a manual `ANALYZE` | Reproduce with autovacuum on. If it comes in 1 of 5 runs, turn sorting off for the claim, as `NpgsqlOutboxStore.cs:255` does for another query. Else one sentence in the README | S |
| **PG-6** Free space in the primary key | Fill factor 70 saves no WAL and leaves the key 29% smaller, in one session (MEASURED) | Repeat with 4 sessions that hold a claim for 5 and 50 ms. Adopt only at 20% smaller in both and at most 1% more WAL. Only for `MarkProcessed` | S |
| **PG-7** Random message ids | A marker with a random id writes 3,230 B of WAL after a checkpoint, one with a time-ordered id 321 B (MEASURED) | Tell users to make their own ids with `Guid.CreateVersion7()`. Name `wal_compression=lz4` only if a quiet host shows 15% less WAL and at most 5% less throughput | S |
| **PG-8** The two lock limits in each group | They cost no round trip | After DB-1 look at `pg_stat_statements`. Below 3% of the server's time: leave them. Without the second one the limit would hold for the statements of the handlers too: a change of the contract | S |
| **OUT-4** Links to traces that were not sampled | With a listener each row with its own trace parent costs 218 B, sampled or not (MEASURED) | Skip the parse and the link when the sampled bit is 0. Merge if such a row costs below 20 B and a sampled one no more than today. Owner decision, because the telemetry changes | S |
| **OUT-5** Compression that does not help | Random or base64 bodies become up to 36 B larger, and the consumer still decompresses (MEASURED) | Keep the plain body unless the other is at least 1/16 smaller. No body may be larger than plain | S |
| **OUT-6** The echo of `NOTIFY` | A process that sends and listens wakes twice: 100 wake-ups for 50 commits (MEASURED) | An id of the instance in the payload. The owner closed this earlier; messaging hosts do not use `NOTIFY` by themselves | S |
| **OUT-7** The pause after an outage | The worker sleeps up to 5 s although the broker is back | End the pause when the publisher connects. Adopt if the last business commit comes at least 1 s earlier in five of five pairs | M, quiet host |
| **OUT-8** One Zstd dictionary for all contexts | Each context has its own copy, at least 3.4 MiB for 32 of the largest (ESTIMATE) | Share it if the binding can. Adopt at 50% less memory. Open in [remaining ideas](remaining-ideas.md) | S to M |
| **KFK-4** The batch path of Dekaf | One flush waits for the batches of all partitions and lanes. The time was never measured | A window of awaited sends, about 265 B more for a message (RECORDED). Only if E17 shows 20% less batch time with 4 lanes and a slow neighbour in 8 of 10 rounds, and at most 5% more with one lane | S to run, M to change; quiet host |
| **KFK-5** Kafka without a broker | librdkafka has a mock cluster; it started here, and nothing was measured with it | An allocation benchmark over it. Keep it if three runs agree within 2%. Never use it to prove delivery | S |
| **KFK-6** Locks of the Confluent publisher | Four for each message | Join them. Only at 5% less processor time in 8 of 10 rounds | M, quiet host |
| **NAT-2** Strings of the NATS publisher | 1,912 B for a message, of which the client takes about 1,570 (MEASURED against a small stand-in for the server) | Reuse the correlation and trace strings of neighbouring rows, up to 232 B (ESTIMATE). Adopt at 200 B less for equal rows and at most 5 B more for others | S |
| **DB-5** The session reset between groups | It costs no round trip but server CPU (table in 3.2, LEAD) | A second data source with `No Reset On Close` for groups and dispatcher. Then a `SET` in recorded SQL reaches other groups. **Advice: wait** | M, quiet host |
| **DB-7** The insert command of `ExecuteBatchAsync` | It is built for each call; at most 2 KB for each commit (RECORDED) | Take it from the pool. Adopt at 1 KB less | S |
| **DB-8** `CommitWithInsert` | Named parameters are parsed again on another connection, about 770 B (ESTIMATE) | Two positional commands. Adopt at 500 B less | S |
| **RMQ-5** Acknowledgements out of order | A group that ends before an older one sends up to 16 single frames | Count first. Work on it only above 0.20 frames for a message. Then a watermark: a worker leaves its acknowledgements to the one that finishes the oldest group. A held acknowledgement is an open message, which a lost connection counts, so hold at most one group for each worker | S to count, M to change |
| **RMQ-6** A larger prefetch | A full group for each worker and no reserve while an acknowledgement travels | Twice the prefetch, only if the rate at 2 ms distance rises by 5% in 4 of 5 pairs. From RabbitMQ 4.3 a lost connection counts for **every** open message, so repeated crashes can make dead letters of healthy ones, and a larger prefetch makes that worse | S, quiet host |
| **RMQ-7** Confirms for many messages | 16 messages in one confirm make 16 work items | One item for the range. Adopt at half the items and less time in 4 of 5 pairs | M, quiet host |
| **RMQ-8** One connection for several handlers | 20 handlers open 21 connections | Measure first. An option only if an idle connection holds more than 10 times the memory of a channel. Never share with the publisher | M |
| **RMQ-10** Larger reads from the socket | 2.1 reads for a message of 8 KiB (MEASURED) | Leave it to M6 | |
| **GC-7** A body that comes after the end of a session | `RabbitMqSession.cs:103` leaves the rented array to the collector. No leak and no lost message | **Built with FIX-5:** it goes back outside the lock, and so does one that comes while the session ends | S |
| **GC-8** Buffers kept by each thread | At most about 4 MiB for each thread that saw large bodies (ESTIMATE) | Only if the soak shows more than 10% of the live heap | S |
| **OUT-9** The first batch of a drain | At one lane it does not claim the next batch with its save (`RunWaveAsync`). Matters only with `ClaimWithSave`, which is off by default | Count round trips. Adopt if a drain of two full batches needs one fewer and a single batch no more | S |
| **OUT-10** `NOTIFY` under load | One round trip follows another | Wait 2 to 5 ms between two, never before the first. The whole way takes 4.5 ms at p50 today (RECORDED), so: at least 50% fewer at 1,000/s, and p99 at most 1 ms higher | S, quiet host |
| **OUT-11** Metadata is read several times for a message | From the audit; not checked here | Partly built with version 3: the dispatcher reads it once to check the row and to find its destination. The publisher still reads it for the id, the headers and the queue, and the bookkeeping of a put-off row once more | S |
| **NET-1** A shared pool of boxes for `ValueTask` without a result | `SharedPoolValueTaskMethodBuilder` exists only with a result. The audit expects up to 752 B, which cannot come from the messaging path: that takes 53 to 160 B in groups. A review adds that a builder of one's own keeps a method out of runtime async in .NET 11 (not checked) | Not in M1b. Measure one method of the dispatcher or a transport. Adopt at 50 B less for a message | S to M |
| **DB-9** The purge returns its keys | Up to 1,000 for each batch, in a job that runs every five minutes | Let SQL return one row, together with other work there. A plan that is 4 to 6 times slower on old statistics needs a reproduction first | S |
| **DB-10** One event in a unit of work | The array insert is used for one event too. The group path has a form for one already | A plain insert for one. Adopt at 1 KB less for each commit | S |

## 9. Do not do

| Idea | Why not |
|---|---|
| Keep a connection for each worker | Tried: saves 180 B alone and 50 B in 16, and holds connections of an idle service |
| Wait for a fuller group | Adds latency at low load, where a commit is cheap |
| Run the handlers of a group in parallel | Context, recorder and scope belong to one thread. More workers do the same safely |
| Pool the DI scope | The container has no reset. 21 B a message in groups is not worth a leak of state |
| `ON CONFLICT` for the markers of a group | Saves dead rows, but the handlers have run already and the whole batch must fail |
| Decode in the callback of the client, or a byte budget there | It holds up all other deliveries, or moves the memory into the client |
| Higher dispatch concurrency of the consumer | Breaks the order of the tags that the acknowledgements need |
| The client's own confirm tracking, or `tx` | Allocates for each message; ours exists |
| `x-max-length` or another overflow | Trials showed refused events and lost dead letters |
| A shared source with `No Reset On Close` | State of one user would reach another |
| The array insert in the unit of work of EF Core | Tried: slower in all twelve cases |
| Publish before or beside the commit | Breaks at-least-once delivery |
| `NOTIFY` in the producer's transaction | 1,119 against 13,820 commits/s (RECORDED) |
| `commit_delay`, asynchronous inbox commits, an unlogged outbox, the Split layout as default | Measured and rejected |
| Batches of 250 or 500, `ClaimWithSave` as default, a shorter wake grace | Measured and closed |
| Runtime async, or .NET 11 for speed | 410 to 535 B more for each message (RECORDED) |
| `GC.Collect`, a no-GC region or a thread-pool minimum in the library | They belong to the host |
| Linger above 0, or compression by default, for Kafka | The owner's decision; a run with 1 ms had a gap of 4.94 s (RECORDED). Small batches compress badly |
| An atomic batch of JetStream | One doubled id rejects the whole batch |
| Kafka transactions, or Kafka's share groups first | The first leave out PostgreSQL; the second give up the order in a partition |
| Changes to the MassTransit and Wolverine bridges | What they allocate is the price of the other API |
| Twice the prefetch without a measurement | More open messages lose an attempt with each lost connection. The rule of RMQ-6 stands |
| Fewer awaits and comparisons in a healthy group | 256 comparisons of ids for 16 messages, beside a commit. The path allocates 53 B. Open again only if a profile shows 5% |
| `ConfigureAwait(false)` everywhere | The workers start with `Task.Run`, so there is no context to leave |
| A stricter check of the trace parent (hyphens) | The parser of the runtime accepts the same text (MEASURED), and ours follows it on purpose |
| A special path for an acknowledgement on a closed channel | It fails, `SettleAsync` catches it, and the message comes again and meets its marker. A check for 0 is a tidy-up |
| `AllowSynchronousContinuations = false`, or a copy of the `ConnectionFactory` | The first is the default of the channel; each receiver has a factory of its own already |
| No lock limit for the markers | A marker in another open transaction could then hold a worker. For its cost see PG-8 |
| A version 5 UUID for `Faulted<T>` | The inbox reads a time from the id. Derive it as in KFK-1, which keeps the time bits (built: `GroupProcessor.FaultId`) |
| Skip the checked commit, or the savepoint, on Npgsql 11 | **Events and business rows would be lost without an error.** `CommitAsync` after a failed and swallowed statement returned normally on 10.0.3 and on 11.0.0, and no row was kept (MEASURED). Open upstream as [npgsql 6775](https://github.com/npgsql/npgsql/issues/6775). Only a released version that passes this test on every supported version could change it |
| `return` in `AnswerAsync` when no tag is open | `Remove` gives 0 only after the session was closed. Then each acknowledgement goes alone, fails on a dead channel, and is caught. On a channel that still lives it is right to send it |
| Time gates on hosted runners | They measure the runner |

## 10. Decisions for the owner

Sorted by when they are needed.

| Step of the flow | Options | Recommendation |
|---|---|---|
| **Before the first release:** a handler does not return | End it after 30 s and count it: a slow but healthy handler must set a longer time. No limit by default: one such message can stop a queue, and never becomes a dead letter | A limit by default (FIX-6). Decided: 30 s, built |
| An instance gets a message whose name it does not know | Uncounted for a day: a mistyped name reaches the dead letters only after it. Counted at once: 173 and 180 of 1,000 healthy messages became dead letters in two runs with three old instances and one new (MEASURED) | Keep the day, with its age from the AMQP timestamp (FIX-1) |
| **Before the first release:** a host creates its queues | Leaders by a broker policy: no code, operators must set it. By a queue argument: automatic, never changeable. Nothing: all leaders can gather on one node | The policy (RMQ-3) |
| **Before the first release:** order over several instances | Offer it when the queue is created: one instance works at a time. Leave it out: a new queue is needed later | Leave it out of the default and name it in the design (RMQ-9) |
| A group is sent to PostgreSQL | Prepare by default: 0 instead of 5 to 20 Parse messages, but an old PgBouncer in transaction mode needs a setting. Leave it: works everywhere, more CPU on the server | Prepare by default (DB-1) |
| One queue hangs | `DestinationTimeout` 1 s for messaging hosts: one more connection. `ConcurrentBatches` 2: weaker order. Leave it: up to 30 s of standstill for all | The timeout after its test; two batches only by the old gate (OUT-3) |
| Many handlers share a pool | Raise the pool: can reach `max_connections`. Only warn: the user must act | Raise it only when the string names no size, and log it (DB-2) |
| Large bodies wait in memory | Names `Prefetch`, `MaxMessageBytes`, `MaxBufferedBytes`. Or only a sentence in the guide | Decided: the three options, the limits in bytes off by default, and a message above `MaxMessageBytes` is a dead letter (GC-1, built) |
| A handler uses EF Core | Pooled by default: 1.4 instead of 62.6 KB alone, but fields of the context survive. Not pooled: the usual behaviour, far over the gate | Pooled, with a clear refusal and a way out (DB-3) |
| Traces of handled messages | One span for each group with links: 282 B. One for each message: 472 B, over both gates, but what MassTransit users know | One for each group (MSG-5) |
| The gates for allocation | They hold without a listener for activities: a host with tracing pays more, and the figure is reported. They hold with one: about 2,770 B alone with a scope needs a higher gate | Without a listener (MSG-5) |
| **M6:** a receiver of our own | Build it: 38% less at 512 B and 4% at 8 KiB, and an AMQP implementation to maintain. Wait for a measured gain. Drop it | Wait (RMQ-4) |
| The gate for round trips | Count `Sync` messages. Or keep the text, which today's correct code misses | Count `Sync` (MEA-4) |
| Traces that were not sampled | No link: 209 B less for each such row. Keep it: nothing changes | No link (OUT-4) |
| **M7:** a Kafka message fails | Its key waits: order stays, one bad message stops the partition. It moves to a retry topic: the flow goes on, its order is lost | Chosen for each handler, "move on" by default (KFK-1) |
| Allocation comparison in CI | By a label and weekly: up to 120 minutes for a run. By hand: only when someone remembers | A label and weekly (MEA-7) |

## 11. What was not checked

- **No time was decided.** Every time and CPU figure here is a lead or recorded elsewhere.
- **The three reviews** of section 12 read and calculated; none ran anything. Read again in the code for this page: MSG-1, DB-1, GC-2, RMQ-1 to RMQ-3, OUT-2, OUT-4, MEA-1, MEA-3, MEA-9 and the throw of GC-3. The other items rest on one reading.
- The whole path with a scoped handler, with our publisher's headers, or on Npgsql 11 with these changes. The figures by part come from Npgsql 10.0.3.
- The fix of RMQ-2 and the stall of DB-2. Both are findings from a part or from reading.
- The SQL of GC-3, PG-4 and PG-5; PG-3 with autovacuum on; PG-6 with several sessions.
- Acknowledgement frames with 8 workers, writes for each publish, and memory for each connection and channel (RMQ-5, 7, 8).
- Kafka: the bytes of both publishers and both consumers, a rebalance, and whether derived ids fit the age rules of the inbox. NATS: a real server.
- PostgreSQL 18, a cluster of RabbitMQ, TLS, PgBouncer and a comparison of the GC settings.
- Not read: `RabbitMqAmqp10OutboxPublisher.cs` for the most part, `NpgsqlWalOutboxNotifier.cs`, `OutboxPartitioning.cs`, the health checks and the plans of the retry and dead-letter queries.
- The purge of the outbox starts at the lowest id each time. Whether it walks dead index entries, as the inbox purge did before its cursor, was not measured.

## 12. What three later reviews changed

### The first two

On 2026-12-31 a review of the registration work and a performance audit with 32 items came in. Both read the code; neither measured. The claims that would change the plan were checked in the code, and those of the first review with tests. Only the audit's summary was at hand, and not the detailed text of its items.

**The review of the registration work:** all five of its findings are taken, as FIX-1 to FIX-5. It also adds to the measurements:

- Count a message as done by its row in PostgreSQL. The receiver's counters are no proof: a handler is counted before its commit, and the number of open deliveries can be 0 before the last acknowledgement is written ([MEA-2](#mea-2-the-end-to-end-harness)).
- Test against RabbitMQ 4.3 as well. The library names it as the oldest version, and the tests use 4.4.
- A round-trip count for `IHandleInTransaction<T>`: three and those of the handler ([MEA-4](#mea-4-count-round-trips-in-ci)). Build it for Npgsql first, then for EF Core.
- Watch the pause share, the live heap after a drain, rented bytes and native memory, beside bytes for each message ([GC-5](#gc-5-how-to-look-at-memory)).

**The audit, already covered here:**

| Audit | Here | Note |
|---|---|---|
| M1b-01, array after the close | GC-7, FIX-5 | Real, but no leak: the collector takes the array. Not critical |
| M1b-05, prepared statements | DB-1 | Agrees. It proposes 64 and we 50; either must exceed the number of texts |
| M1b-06, the two lock limits | PG-8 | Agrees on the finding, not on the change: without the limit a marker in another transaction can hold a worker |
| M1b-09, EF Core pooling | DB-3 | Agrees. Its scan of tracked entities runs on a new, empty context, so it costs almost nothing |
| M1b-04, one connection | RMQ-8 | Measure first |
| CORE-01, confirms inline | RMQ-7 | Same idea |
| CORE-05, bytes of a batch | GC-3 | Same |
| CORE-06, dictionaries and scratch buffers | OUT-8, GC-8 | Adds that `ZstdDictionaryOutboxSerializer` cannot be disposed: correct, belongs to OUT-8 |
| DB-01, vacuum of the inbox | PG-2 | Not before the soak: two documents disagree |
| DB-03, positional `CommitWithInsert` | DB-8 | Same |
| M3-01, M4-01 | OUT-1, PG-4, PG-5 | Its fill factor of 70 is one arm of PG-5, not the answer |
| M6-01 | RMQ-4 | Adds a real fault of the prototype: a message with an empty body is never delivered. Test it in stage 1 |
| M7-01, M7-02 | KFK-1 to KFK-4, NAT-1 | Agrees |

**Where the rest went:** seven items of the audit are new and stand in [section 8](#8-small-or-conditional-items), each with a rule: the watermark in RMQ-5, OUT-9, OUT-10, NET-1, DB-9, DB-10 and OUT-11. What was not taken stands in [section 9](#9-do-not-do) with the reason.

### The third: a review of all five documents

It compared this guide, the design, the audit, a plan made from both and the benchmark rules. It had this guide only in part. Its claims about the code, Npgsql and RabbitMQ were checked before anything was taken.

**New here because of it:**

| Point | Where | Checked how |
|---|---|---|
| A consumer timeout does not count towards the delivery limit | [FIX-6](#fix-6-a-handler-that-does-not-return-must-end-and-count) | RabbitMQ's documentation; the rest by reading our code |
| Npgsql 11 still commits a failed transaction without an error | [Section 9](#9-do-not-do) | Run on 10.0.3 and 11.0.0 |
| The sketch of GC-3 locks rows that it does not take | [GC-3](#gc-3-bound-the-bytes-of-a-claimed-batch) | Run with two connections |
| A receiver of our own saves 4% at 8 KiB | [RMQ-4](#rmq-4-a-receiver-of-our-own-m6) | Calculated again |
| The gates do not say whether a listener is on | [MSG-5](#msg-5-activities-one-for-each-group), design section 8 | Calculated again |
| Explicit offsets first | [KFK-2](#kfk-2-the-kafka-receiver-m7) | Reasoning |
| The layout of derived ids | [KFK-1](#kfk-1-a-failed-kafka-message-moves-on-with-its-marker-m7) | 48 + 74 bits beside version and variant |
| TOAST tables of sagas, LZ4 on the server | [PG-5](#pg-5-the-tables-of-sagas-m4), design section 7 | The item named TOAST already; the size of its table is new |
| The design's Kafka row and the cleared parameters were out of date | Design sections 4 and 6 | Read; corrected |

**It agrees with:** the order of work, prepared statements by default (DB-1), the leaders by a policy (RMQ-3), order as an option (RMQ-9), one activity for each group (MSG-5), no larger prefetch before GC-1 (RMQ-6), counting frames before a watermark (RMQ-5), and Kafka's `linger.ms=0` as settled.

**Not taken:**

| Point | Why |
|---|---|
| The missing hyphens of a trace parent as a fault | The parser of the runtime accepts the same text (MEASURED); see section 9 |
| The guard for "no open tag" as a fault | See section 9: nothing is acknowledged wrongly |
| `AllowSynchronousContinuations` of the buffer | Checked: the channel is made with its defaults, so it is off |
| The scan of tracked entities as an early fix | The scan is in `EFCoreInboxRepository`, on a context that must be empty and is refused otherwise. It costs little there |
| `set_config(…, true)` for the lock limit as an experiment | The code does exactly that already (`NpgsqlLockLimitedInsert.LimitSql`) |
| Vacuum of the inbox without a measurement | The lock is real, the case for this table is not shown (PG-2) |
| The design lacks FIX-1 to FIX-5 | True at `88481248`; they stand in it since `00657141` |
