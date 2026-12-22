# Performance ideas in detail, 2026-12-22

This page describes every open performance idea so that someone who did not follow the work can judge it, run it or
reject it. The order of work, the runs that are ready to start and the open decisions are in
[performance-plan-2026-12-22.md](performance-plan-2026-12-22.md). Older items that are still open are in
[remaining-ideas.md](remaining-ideas.md).

Code was read at `bd20ce8` plus the changes on this branch. Numbers keep their source. "Estimated" means that nobody has
measured the figure.

## How to read an idea

- **Today** says what the code or the database does now.
- **Change** is the smallest version that would show the effect.
- **Expected** gives the effect, with its evidence.
- **Risk** covers delivery guarantees first, then cost.
- **Settle** names the measurement and the rule that decides, fixed before the run.

The measure that counts is messages per second from the producer's business commit to the first line of the consumer's
business code. The target is 3,000 events/s with p99 under 100 ms, on a disk with durable commits. A gain before the
producer's commit makes producers faster but does not move that measure, and the text says so where it applies.
Allocation counts on any host. Time and rate count only on a quiet Linux host.

Three facts explain most of the ranking:

1. **On disk the limit is the number of durable commits.** At 3,000 events/s the disk makes about 760 WAL syncs per
   second at about 1.08 ms each, so the WAL is busy about 80% of the time
   ([quiet session](quiet-session-wsl-2026-12-07.md)).
2. **The inbox makes about 60 to 70% of the commits that write**, the producer most of the rest and the dispatcher 2 to
   14%. One event costs `1/events per producer transaction + 1/rows per dispatcher batch + 1/messages per inbox group`
   commits. That sum, times the rate, predicts the measured WAL syncs in memory to within 1 to 9%.
3. **At 8 KB the payload is 90% of the WAL.** Of 198 MB written for 20,500 messages, 179 MB came from the outbox insert
   ([matrix results](e2e-matrix-results-2026-12-04.md)).

## Overview

| Idea | Acts on | Moves the main measure | Needs |
|---|---|---|---|
| [1. Larger inbox groups](#1-larger-inbox-groups) | Commits | Yes | Run A |
| [2. `commit_delay`](#2-commit_delay) | Syncs per commit | Yes | Two arms on disk |
| [3. `lz4` for the payload column](#3-lz4-for-the-payload-column) | Producer insert | Indirectly | Owner decision |
| [4. Pooled context for EF producers](#4-pooled-context-for-ef-producers) | Allocation | No | Nothing, documented |
| [5. Prepared statements for EF and handler SQL](#5-prepared-statements-for-ef-and-handler-sql) | Server CPU | Partly | A benchmark switch |
| [6. Wait events of the producer transaction](#6-wait-events-of-the-producer-transaction) | Diagnosis | Indirectly | A sampler |
| [7. Array insert in the EF unit of work](#7-array-insert-in-the-ef-unit-of-work) | Allocation | No | The registered benchmark |
| [8. EF inbox with groups](#8-ef-inbox-with-groups) | Allocation, commits | Yes | One command |
| [9. Claim and business write in one statement](#9-claim-and-business-write-in-one-statement) | Round trips | Yes | A guide section |
| [10. No session reset for an inbox data source](#10-no-session-reset-for-an-inbox-data-source) | Server CPU | Slightly | A harness option |
| [11. Array passed through in `InboxBatchConsumer`](#11-array-passed-through-in-inboxbatchconsumer) | Allocation | No | Four lines and a test |
| [12. Pooled state machine for the group claim](#12-pooled-state-machine-for-the-group-claim) | Allocation | No | Two lines |
| [13. Separate RabbitMQ connection for publishing](#13-separate-rabbitmq-connection-for-publishing) | Tail latency | Yes | A balanced repetition |
| [14. More publishes in flight](#14-more-publishes-in-flight) | Tail latency | Yes | A balanced repetition |
| [15. Shared builder in two publishers](#15-shared-builder-in-two-publishers) | Allocation | No | Two lines, a benchmark |
| [16. Larger dispatcher batches](#16-larger-dispatcher-batches) | Dispatcher ceiling | Above 5,000/s | A higher goal |
| [17. Positional batch for `CommitWithInsert`](#17-positional-batch-for-commitwithinsert) | Allocation | No | The existing benchmark |
| [18. AMQP 1.0 buffer that grows once too often](#18-amqp-10-buffer-that-grows-once-too-often) | Allocation | No | A measurement, then upstream |
| [19. Pooled AMQP 1.0 encoding buffer](#19-pooled-amqp-10-encoding-buffer) | Allocation | No | Upstream |
| [20. A pair of runs under Server GC](#20-a-pair-of-runs-under-server-gc) | Validity of results | Validates it | One pair |
| [21. Statement counts beside the commit count](#21-statement-counts-beside-the-commit-count) | Validity of results | Validates it | One control run |

## Fewer durable commits

### 1. Larger inbox groups

**Today.** An inbox group is whatever is queued when a worker becomes free, up to a cap
(`InboxProcessor.ProcessBatchAsync`). With 8 workers and a cap of 4, the disk runs at 3,000/s had groups of about 2.1.
More workers make groups smaller: from 8 to 16 workers the mean group fell from 3.2–4.3 to 2.3–2.6, and WAL syncs rose by
20 to 31%.

**Change.** Nothing in the library. Use fewer workers with a larger cap, and if that is not enough let a worker wait a
few milliseconds for its group to fill. In MassTransit that is `BatchOptions` with a short time limit; the Shipping sample
uses 10 ms.

**Expected.** With a wait, a group fills to about `1 + rate × wait / workers`. Four workers and 10 ms give about 8 at
3,000/s, so the inbox share drops from about 0.45 to 0.12 commits per event. Syncs fall less than commits, because several
commits already share one sync. A lead on Windows: 4 workers with a cap of 16 reached groups of 4.5 to 6.4, against 2.6 to
3.9 for 8 workers with the same cap. Each of those cells ran once.

**Risk.** A failing message rolls its whole group back, so a larger group repeats more work. The markers and row locks
stay until the commit. The wait adds up to its full length to the first message of a group, most visibly at a low rate.

**Settle.** Run A of the plan: six arms, five rounds. Prefer the larger group when `writeTransactions` is lower than the
control in every round and p99 is not higher in more than one.

**Effort.** No library code. The result becomes one sentence of advice in the guide.

### 2. `commit_delay`

**Today.** PostgreSQL flushes the WAL as soon as a commit asks for it. Commits that arrive during the flush share the next
one. At 3,000/s a sync carries about 2.7 commits that write.

**Change.** Two server settings, no code: `commit_delay` at about 300 µs, half of the time `pg_test_fsync` reports for one
write, and `commit_siblings`. The server then waits a moment before the flush so that more commits join.

**Expected.** Unknown. It is worth its delay only if a typical sync gains at least one commit.

**Risk.** Durability does not change. The setting applies to the whole server and adds the delay to each flush. It acts
only while at least `commit_siblings` (default 5) other transactions are open. With 4 producers and 8 inbox workers that
is often false, so a run at the default can show nothing because the delay never happened. Include an arm with a lower
value.

**Settle.** Control, `commit_delay` at 300 µs with 5 siblings, and with 1 sibling, in five shuffled rounds on the disk
host. Judge by syncs per second and commits per sync, with p99 as a guard. It is advice for the guide at most.

**Effort.** About five lines in the session script.

## A shorter producer transaction

### 3. `lz4` for the payload column

**Today.** PostgreSQL compresses a row above about 2 KB with `pglz`. For 8 KB JSON the insert takes 84.6 µs per row with
`pglz`, 32.0 µs with `lz4` and 35.2 µs without compression. The WAL per row is 3,987 B, 4,114 B and 9,153 B
([options.md](options.md#payload-column-compression)). The end-to-end harness sends random text that does not compress, so
no end-to-end run could show the difference.

**Change.** `ALTER TABLE outbox.outbox_messages ALTER COLUMN content SET COMPRESSION lz4`. It affects new rows only and
rewrites nothing. It is documented as an option. The open question is whether new databases get it from the migration.

**Expected.** About 53 µs less per 8 KB row inside the producer's transaction, for 3% more WAL. At five events per
transaction that is about 0.26 ms of a transaction that takes about 5 ms on the disk host. Reading 100 rows for the
dispatcher takes less time too: 11.7 against 17.2 µs per row.

**Risk.** The statement fails on a server built without lz4, so a migration must check for it first. Below about 2 KB
nothing changes. Payloads that arrive compressed gain nothing.

**Settle.** The `order-lines` arm of run A shows how a payload that compresses behaves at 3,000/s. The insert times are
already measured and repeated within 3%.

**Effort.** One guarded statement in a migration and a test on both kinds of server, if the owner wants it by default.

### 4. Pooled context for EF producers

**Today.** `AddDbContext` and `AddDbContextFactory` build a new context for each scope or save. A save with one event then
allocates 64.7 KB, against 22 to 24 KB with a context from `AddPooledDbContextFactory`.

**Change.** The application registers a pooled factory. The interceptor is safe with it: pending messages are keyed by the
context's lease, so a reused context never sees an earlier user's messages.

**Expected.** About 42 KB less per save. Measured on this branch ([ef-2026-12-22.md](ef-2026-12-22.md)).

**Risk.** A pooled context must not hold state of its own between uses. That is the application's code, so the library
cannot switch it on.

**Settle.** Settled as an opt-in and documented in [options.md](options.md). What remains is optional: using it in the
Orders sample.

### 5. Prepared statements for EF and handler SQL

**Today.** The library prepares its own Npgsql statements. EF commands and a handler's plain `NpgsqlCommand` go out
unprepared, so PostgreSQL parses and plans them every time. Neither the guide nor the samples mention
`Max Auto Prepare`.

**Change.** Add `Max Auto Prepare=20;Auto Prepare Min Usages=2` to the connection string in a benchmark arm. No library
code.

**Expected.** Less server time per statement, no fewer round trips and no less WAL. The nearest figure is the lock-limited
claim, with a p50 of 363 µs prepared against 505 µs unprepared, on a host that was not quiet. It does not predict EF.

**Risk.** Prepared statements need care behind a pooler in transaction mode and after schema changes. The lock-limited
claim is left unprepared on purpose, so its table-lock test must also pass with the setting on.

**Settle.** Allocation with `EfInsertOutboxMessagesBenchmark`, which needs a switch because its base class sets the value
to 0. Time with an `ef` arm of the end-to-end harness. Recommend it in the guide if p50 of the save falls in every round.

**Effort.** About ten lines in the harness.

### 6. Wait events of the producer transaction

**Today.** On the disk host a producer transaction of five events takes about 5 ms, while one WAL sync takes about 1 ms.
Without sync cost the same transaction takes about 2.1 ms. Slow commits fill the producer queue, and then offers are
dropped. Nobody knows whether the rest is the sync, waiting for another backend's sync, the WAL insert lock, or the
client.

**Change.** Sample `pg_stat_activity` (`state`, `wait_event_type`, `wait_event`, `application_name`) every 10 ms during the
measured window and write one table per run: the share of samples per wait event and role. Producers, dispatcher and inbox
need their own `Application Name`.

**Expected.** No gain by itself. It tells which of ideas 1, 2, 3 and 5 can help the producer, before anybody spends a night
of runs on them.

**Risk.** The sampler is one more connection with about 100 short queries per second. Run it in a diagnostic run, not in a
run that decides something.

**Settle.** One control run on the disk host.

**Effort.** About 40 lines in the harness.

### 7. Array insert in the EF unit of work

**Today.** `EFCoreOutboxUnitOfWork` saves the outbox rows as tracked entities. That costs about 9.4 KB of EF and Npgsql
work per row, against about 2 KB per commit for the Npgsql writer.

**Change.** The unit already owns its transaction, so it can save the business rows with EF and then insert the outbox rows
with the Npgsql array insert on the same transaction.

**Expected.** Several KB less per event, at the price of one more round trip, because EF now sends both in one batch.

**Risk.** A second insert path to maintain. It does not apply to the save interceptor, which does not own a transaction.
Few producers use this unit; most use the interceptor.

**Settle.** Item B18 of [measurement-plan-2026-12-02.md](measurement-plan-2026-12-02.md) registers the benchmark and the
rule: do it if EF allocates at least twice as much per row. The figures above suggest yes, but they come from another
experiment.

**Effort.** About 60 lines and tests.

## Less work per consumed message

### 8. EF inbox with groups

**Today.** Every EF inbox measurement used one message per transaction: one context, one claim and one commit per message.
The pooled factory saves 42 to 45 KB per message there, and the saving is the price of building a context.

**Change.** Run the EF inbox with groups. The repository supports it already, and `ef-pairs.py` now accepts
`--inbox-batch`.

**Expected.** The context is paid once per group. At a real group of 4 the difference between the two factories should fall
to about 11 KB per message and at 16 to about 3 KB. Grouping also removes commits, which pooling does not. A short check at
500/s had groups of only 1.4 with a cap of 16, so the rate and the number of workers matter more than the cap.

**Risk.** One failed `SaveChanges` rolls back the whole group.

**Settle.** Two alternating rounds on any host decide the allocation, divided by the achieved group size
(`inboxMeanGroup`), not by the cap. It answers which advice EF users should get first: pooling or grouping.

**Effort.** One command.

### 9. Claim and business write in one statement

**Today.** A new message with one business statement makes three round trips: the marker insert, the business statement and
the commit.

**Change.** Nothing in the library. When the handler is one SQL statement, the marker and the business write fit in one
statement with its own transaction:

```sql
WITH claim AS (
    INSERT INTO outbox.inbox_messages (message_id, consumer_id)
    VALUES ($1, $2)
    ON CONFLICT (message_id, consumer_id) DO NOTHING
    RETURNING message_id
)
INSERT INTO payments (order_id, amount)
SELECT $3, $4 FROM claim;
```

The affected row count is 1 for a new message and 0 for a duplicate.

**Expected.** One round trip instead of three, with the same single commit. The gain is largest when the database is on
another machine. On disk the sync remains the larger cost, so groups (idea 1) come first.

**Risk.** Checked on PostgreSQL 17.11: a duplicate does nothing; a duplicate that arrives while the first is still open
waits for it, then does nothing if the first commits and does the work if it rolls back; a failing business insert leaves
no marker. The handler cannot read before it writes. An `UPDATE` that matches no row still commits the marker, so the
recipe suits inserts, or updates whose row count the caller checks in the same statement. The library's duplicate counter
and handler histogram do not see it.

**Settle.** Correctness is checked above. Time it with a third arm in `benchmarks/Experiments/e19-inbox-lock-wait`.

**Effort.** One guide section and a test that runs the statement from the guide.

### 10. No session reset for an inbox data source

**Today.** Each time a pooled connection is reused, Npgsql puts a reset script in front of the first command. That adds no
round trip and no WAL, but PostgreSQL runs it once per message or group. The dispatcher rents once per batch, yet it is the
only path where the option was measured.

**Change.** Give the inbox its own data source with `No Reset On Close=true`. The registration already accepts a data
source, so only the harness needs an option.

**Expected.** About 16 µs of server time per message. In memory the same option on the dispatcher's source showed no
confirmed effect on latency.

**Risk.** A handler that leaves session state behind (`SET`, a temporary table, a session advisory lock, `LISTEN`) would
hand it to the next message. It is safe only for a source that no such handler uses, and never for producers.

**Settle.** First the existing `RentAndReturnPooledConnectionBenchmark`. Continue only if it shows at least 5% of one inbox
transaction.

**Effort.** About 15 lines in the harness.

### 11. Array passed through in `InboxBatchConsumer`

**Today.** For each group the MassTransit batch consumer copies the new ids into a second `HashSet`, then filters the
messages with LINQ into a list, even when every message is new.

**Change.** When `NewMessageIds.Count` equals the number of messages, all of them are new and different, so pass the array
as it is.

**Expected.** Under 1 KB per group of 16, estimated. MassTransit's own allocations are much larger.

**Risk.** The handler receives an array instead of a list. The declared type is `IReadOnlyList<T>` in both cases, and the
order stays the same.

**Settle.** A test that the handler gets every message once and in order, with and without duplicates.

**Effort.** Four lines and a test.

### 12. Pooled state machine for the group claim

**Today.** `NpgsqlInboxInsert` uses `PoolingAsyncValueTaskMethodBuilder` for the single claim. The two group methods in
`NpgsqlInboxInsertMany` use the default builder, so each group allocates one state machine when it waits for the server.

**Change.** Add the attribute to both methods. The callers already await the result once.

**Expected.** A few hundred bytes per group, estimated. The larger the group, the less it matters.

**Risk.** None beyond the rule that a pooled `ValueTask` is awaited once.

**Settle.** `e19` reports bytes per claim: 4,556 B for a group of 100 today.

**Effort.** Two lines.

## Dispatching and publishing

### 13. Separate RabbitMQ connection for publishing

**Today.** The end-to-end harness publishes and consumes over one RabbitMQ connection. Deliveries and confirms then share
one socket, and a broker that slows publishers down slows the consumer's acknowledgements too.

**Change.** Nothing in the library: the application passes a second connection. In the harness,
`-CompareOption publisher-connection`.

**Expected.** In memory at 6,000/s the typical-second p99 fell from about 50 to 40 ms in all three rounds, with about 6%
less CPU per message. The second arm always ran last while the controls were improving too, so this is a lead.

**Risk.** One more connection per process. Delivery semantics do not change.

**Settle.** Balanced order (control first in half of the rounds), six rounds at a fixed rate, in memory and then on disk.
Recommend it in the guide if p99 falls in both orders.

**Effort.** `run-matrix.ps1` shuffles the order; it needs an option that balances it.

### 14. More publishes in flight

**Today.** `PublishParallelism` is 16. A batch of 100 rows therefore goes out in about seven waves of broker confirms.

**Change.** 64, as an option value.

**Expected.** In memory at 6,000/s the typical-second p99 fell by 6 to 9 ms in three rounds. The worse half of the window
got worse in two of them.

**Risk.** After a broker stall, up to `PublishParallelism` messages per batch are sent again, so duplicates grow with the
value. That is why the default stays until a run justifies it.

**Settle.** The same balanced run as idea 13, and each option alone before both together.

**Effort.** None beyond the balanced order.

### 15. Shared builder in two publishers

**Today.** The dispatcher starts up to 16 publishes from one thread. The runtime's pooled builder keeps one box per thread
and one per core, so about 87% of those publishes allocate a new state machine. `SharedPoolValueTaskMethodBuilder` fixed
that in the AMQP 1.0, Dekaf and NATS publishers. `MassTransitOutboxPublisher` and `WolverineOutboxPublisher` still use the
runtime's builder.

**Change.** One attribute in each.

**Expected.** 220 to 280 B per message, estimated. The same change measured 291, 236 and 127 B in the other three.

**Risk.** The shared pool keeps the boxes of the busiest moment alive. A pooled `ValueTask` must be awaited once, which the
dispatcher does.

**Settle.** Allocation per message with 16 publishes in flight, before and after. Any host counts.

**Effort.** Two lines and one benchmark case.

### 16. Larger dispatcher batches

**Today.** A dispatcher batch holds up to 100 rows. One batch at a time reached 4,960/s in memory, about 20 ms per cycle.

**Change.** `BatchSize` 250 or 500 with one batch at a time.

**Expected.** Little. The fixed round trips are about 5% of a cycle, while reading 100 rows of 8 KB takes 9 to 10 ms and
grows with the batch. Below 5,000/s batches are not full, so nothing changes.

**Risk.** Longer transactions, which hold rows and delay vacuum, and more duplicates after a crash.

**Settle.** Only if 6,000/s becomes a goal: one batch of 250 against two batches of 100.

### 17. Positional batch for `CommitWithInsert`

**Today.** With `CommitWithInsert` the array writer sends one command with seven named parameters and the text
`INSERT …; COMMIT`. Npgsql parses named parameters again whenever the command moves to another connection.

**Change.** An `NpgsqlBatch` with two commands, as the dispatcher's save and `NpgsqlBatchWriteBuffer` already do.

**Expected.** About 770 B per move between connections, estimated from decompiled code.

**Risk.** A prepared batch that moves needs its command text reset, or execution fails with error 26000. The option is off
by default.

**Settle.** Measure bytes per operation with `InsertOutboxMessagesInBusinessTransactionBenchmark` first. Change the code
only if the saving is at least 500 B.

**Effort.** About 40 lines.

## Broker clients

### 18. AMQP 1.0 buffer that grows once too often

**Today.** The AMQP 1.0 client estimates the encoded size before it allocates the buffer. With the MassTransit and
Wolverine wire formats the estimate is 3 to 62 B too small, because it assumes fixed sizes for annotations and
properties. The buffer then grows to twice its size: about 25.5 KB instead of 8.5 KB for an 8 KB body.

**Change.** First measure it: extend `Amqp10InteropBenchmark`, which builds the message today but never encodes it. Then
report it to the client's maintainers with the numbers.

**Expected.** About 17 KB less per interop message. The figure comes from a model of the client's encoders.

**Risk.** The library cannot fix it. Shorter type names avoid it in some cases, which is not advice anybody should follow.

**Settle.** Bytes per encode for both wire formats, with and without a correlation id and a trace. Any host counts.

**Effort.** About 30 lines in the benchmark. The report needs the owner's approval.

### 19. Pooled AMQP 1.0 encoding buffer

**Today.** Each message allocates an array of the size of its encoded body, 8,456 B at 8 KB. AMQPNetLite can take buffers
from a pool, but RabbitMQ.AMQP.Client offers no way to configure one, and it never releases the buffer after a settled
delivery.

**Change.** Upstream: a buffer manager property and a release after the transfer.

**Expected.** At most 8.4 KB of the 8.6 KB per message.

**Risk.** A buffer that is released while a late frame still reads it would send wrong bytes. That is why it belongs in
the client, not in a workaround here.

**Settle.** An owner decision whether to propose it.

**Related.** RabbitMQ.AMQP.Client 1.6.0 no longer throws when a publish completes twice during a link detach. The version
in use can throw there. The publisher catches it, so the effect is a reconnect and retries, not a lost message. It is a
reason to update, independent of allocation.

## Trust in the measurements

### 20. A pair of runs under Server GC

**Today.** Production uses Server GC. The paced end-to-end runs on Linux used workstation GC. The Windows screen of
2026-12-04 used Server GC, but ran each configuration once and without a paced rate.

**Change.** The control arm with and without `DOTNET_gcServer=1`, at a rate both can hold.

**Expected.** Unknown. It decides whether allocation items deserve more or less attention. In memory the garbage
collector paused the process for 507 to 534 ms per 60-second run, and good and bad runs had about the same.

**Risk.** None.

**Settle.** Item C8 of the [measurement plan](measurement-plan-2026-12-02.md) has the rule. Add the pair to run A or C.

**Effort.** One environment variable.

### 21. Statement counts beside the commit count

**Today.** The explanation for the doubled commit count is Npgsql's session reset. It fits the arithmetic and the
transaction ids, but nobody has compared it with the server's own count of reset statements.

**Change.** Save the `pg_stat_statements` rows for `RESET ALL`, `DISCARD ALL` and `COMMIT` of one control run beside
`xact_commit` and `writeTransactions`.

**Expected.** `commits − writeTransactions` equals the number of resets plus read-only transactions.

**Risk.** None.

**Settle.** One control run on any host.

## Considered and rejected

| Idea | Why not |
|---|---|
| An API that sends the caller's `NpgsqlBatch` together with the inbox marker | With error barriers in the batch each part is its own transaction. The marker can commit while the business write fails, and the redelivery is skipped: a lost message. Idea 9 gives the same round trips without an API |
| Sending the last business statement with the outbox insert | An `UPDATE` that matches no row would still commit its event, because the caller sees the row count only after the commit |
| Turning EF savepoints off inside `InboxFilter` | Consumer retries rely on a transaction that survives a failed save |
| Returning from an EF duplicate before its rollback ends | The scoped context can be used again while the rollback runs. The gain exists only for duplicates over a network |
| Asynchronous commits for the dispatcher | It makes only 2 to 14% of the commits that write, and the option changes what a crash can lose |
| Skipping `SaveChangesAsync` in the inbox when nothing is tracked | Outbox messages that the handler added are written during that save, so they would be lost |
| Checking the payload in the harness without deserializing it | The harness already reports that cost separately, and a real consumer does deserialize |
