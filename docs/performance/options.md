# Performance options introduced after main 3419ffb

These options are explicit choices. They preserve durable initial saves, persistent mandatory broker confirmations, outcomes saved under the claim's row locks with a per-id count check, and at-least-once recovery. They do not provide global message ordering.

## Producer selection

```csharp
services.AddNpgsqlOutboxServices(dataSource, writerMode: OutboxWriterMode.Array);
```

Factory-created Npgsql writers expose `INpgsqlOutboxUnitOfWork.Connection` and `.Transaction` for business commands. Cast the returned unit, enlist commands in that transaction, and finish with the unit's `CommitAsync`. Do not commit or dispose those resources independently. A unit commits once: a second `CommitAsync` while the first runs throws `InvalidOperationException` at once, on the Npgsql and the EF writers alike. Both rollback and commit of business writes through the unit's transaction are covered by integration tests.

Modes are `Array` (the default: typed UNNEST), `Batch` (formerly `Compatibility`: one INSERT per message in one pooled `NpgsqlBatch`, one SQL text with every value a parameter) and `Copy` (binary COPY). The `useArrayInsert` and `useBinaryCopy` flags were removed; `OutboxWriterMode` is the only selector.

With one business statement whose result it does not read, a producer can pass the statement to `NpgsqlArrayOutboxUnitOfWork.CommitAsync(command, expectedRows, ct)` instead: it travels with the insert, so the transaction takes two round trips instead of the default three (`BEGIN` with the statement, the insert, `COMMIT`). See [One business statement: send it with the insert](../guide.md#one-business-statement-send-it-with-the-insert).

Prepared statements remain attached to their owning connector. (The optional CommandPool adapter this paragraph used to mention was deleted in `03021df`.)

## Committing in the insert's round trip

```csharp
services.Configure<OutboxOptions>(options => options.CommitWithInsert = true);
```

Off by default. The `Batch` and `Array` writers then send `COMMIT` in one batch with the insert, so a save waits on one round trip instead of two. PostgreSQL still flushes before replying, and a failed insert skips the `COMMIT`. A unit with no messages commits as before. `Copy` has no batch to carry it and is rejected, and the EF writer ignores the option; EF Core has [`UseCommitWithInsert()`](../../README.md#ef-core-usecommitwithinsert) instead.

Use it when you accept this cost: the ambiguous window now covers the insert as well as the commit. If the client process dies, loses its connection, or gives up without a successful cancel while the insert waits on a lock, such as behind a migration's table lock, the transaction can still commit after the caller stopped waiting. The server has already received `COMMIT`. The save stays atomic and nothing is lost, but a caller that retries can repeat its business writes and message, so use this only where retries are idempotent.

## Publishing committed bytes from memory (removed)

This mode inserted rows with a lease so a local queue could publish them without reading them back. It depended on persisted leases, which the row-lock dispatcher removed (`b1c94aa`). The mode, its queue and its options (`CommittedBatchCapacity`, `MaxCommittedBatchBytes`) no longer exist, so there is nothing left to select. [Why it is not being rebuilt](sample-apps-2026-11-13.md) is in the 2026-11-13 write-up, under "Sharing one batch object". Its measured gain was small outside multi-message transactions. Earlier results remain in [the result notes](results-2026-11-04.md).

## Bounded overlapping dispatch batches

```csharp
services.Configure<OutboxOptions>(options =>
{
    options.ConcurrentBatches = 2; // default 1; allowed 1 to 16; size the dispatch pool for it
    options.PublishParallelism = 16; // default 16, per batch: up to 2 × 16 = 32 publishes in flight
});
```

The worker runs up to `ConcurrentBatches` lanes, each repeating read/publish/save in its own transaction. Lanes start after a full batch and stop on a partial one, so sparse traffic costs one read and a slow message delays only its own lane while the drain runs. Each lane holds a slot of its own until it ends. A read that comes back full fills the free slots at once, before its batch publishes, and the drain takes the notifier's wakes while it runs: the next lane that comes back partial reads once more for a wake, and if none does within 50 ms, a free slot serves it. So a slow batch delays only its own lane, also for rows committed while it hangs (pinned by `OutboxDrainAndMetricsTests.ARowCommittedWhileOneLaneHangs_IsClaimedByAnIdleLane`, `AWakeDuringAHungFirstRead_StartsAnotherLane` and `AFullFirstBatchThatHangs_DoesNotHoldBackTheRestOfTheBacklog`). The slow batch keeps its slot, so a hang still costs one lane's share of throughput for up to `PublishBatchTimeout`. With `ConcurrentBatches` 1 there is no other slot, and a row committed during a hang waits for it. The public `OutboxPipeline.DispatchAsync` remains a finite wave. This allows the database read for one batch to run while another batch waits for broker confirms. Each cycle keeps its own transaction, row locks, outcome commit and payload ownership, and holds one dispatch connection until it commits, so the dispatch pool needs at least `ConcurrentBatches` connections, plus one for the retry lane of the hosted worker.

Each batch limits only its own publishing to `PublishParallelism`; nothing caps batches together, so one pipeline can have up to `ConcurrentBatches * PublishParallelism` publishes in flight. That bound is per pipeline, and the hosted worker runs a second one beside it, the retry lane, with one batch at a time. So a deployment can have up to `instances * (ConcurrentBatches + 1) * min(BatchSize, PublishParallelism)` sends in flight, and nothing caps that total. The retry lane also needs one dispatch connection and keeps one more transaction open while it publishes. A broker stall is classified per batch: on the fresh lane a batch with nothing confirmed counts as an outage and spends no retries (until `ChargeUnavailableAfter`, if set, has expired), while a batch that had a confirmed publish charges a retry to its own messages still in flight. A retry-lane batch charges them too, unless a fresh batch of this process met an outage within the last `PublishBatchTimeout` + 30 s, no batch that started to publish after that fresh batch has published, and no fresh batch has been charged through `ChargeUnavailableAfter` since, or unless the row was only ever deferred. A closed shared channel can interrupt messages of several batches. An interrupted message is republished through `IOutboxPublisher.PublishAloneAsync`: `RabbitMqOutboxPublisher` holds back every other send, from all batches, until it finishes, so only its own failure is charged to it. A send held back until its batch's deadline was never sent; it is released without a retry and is not an outage. A custom publisher keeps this guarantee only if it overrides `PublishAloneAsync`. Messages not started before the batch's publish deadline spend no retry. The shared gate this replaces allocated about 170 B per message under contention (measured 2026-11-07).

Each batch's read transaction stays open while it publishes, so it pins PostgreSQL's xmin horizon and vacuum cannot clean dead rows behind it, in any table. In the worst case, a stalled broker, `ConcurrentBatches` + 1 transactions per instance (one for the retry lane) stay open for up to `PublishBatchTimeout` plus the fixed 30-second save, and every instance adds its own. Alert on `outbox.transaction_duration` approaching that bound, and set `idle_in_transaction_session_timeout` above `PublishBatchTimeout` + 30 seconds; a lower value kills healthy batches and their publishes are sent again.

A fresh batch with no successful publish and only `Unavailable` failures (publish timeouts included) counts as an outage: no retry is spent and the lane reads the same rows again after a pause. Messages that hang on their own, as many as `PublishParallelism` allows or a whole small batch, look the same and stall the fresh lane on those rows until they are removed. `ChargeUnavailableAfter` (default null, no limit) ends such an outage: once fresh batches have published nothing for that long, their `Unavailable` messages are charged a retry and move to the retry lane. A fresh batch with a success or a publisher's `Outage` restarts the clock, and an `Outage` is never charged. The cost is that a real broker stall the publisher reports only as `Unavailable` and that lasts longer spends retries and can dead-letter messages, so keep it well above the longest stall to ride out. Not measured; it adds no work to a batch with a success.

Rows this process cannot send, those of an unknown type id and those whose destination a publisher with several destinations reports missing (`OutboxPublishResult.DestinationMissing`), follow a fixed rule. When they fill at least half of a full fresh read (for unknown types, usually when this process reads them a second time), and always on the retry lane while they were never charged, they are deferred: put off for their age, at least one and at most fifteen minutes, with the stored retry count unchanged, and counted in `outbox.messages_deferred`. This keeps a full batch of them from stopping every row behind them. When they are charged a retry, and when a batch of them counts as an outage, is stated once in [monitoring](../monitoring.md#rows-that-cannot-be-sent). It is fixed, not an option, and needs no schema change. Not measured; a full fresh read makes one more pass over its outcomes, and a warm batch of unknown types allocates nothing. Limits and the query to find such rows are in [monitoring](../monitoring.md#rows-that-cannot-be-sent).

`ConcurrentBatches` is capped at 16 (`OutboxOptions.MaxConcurrentBatches`). The dispatch pool does not bound the work: every batch's task is created before it waits for a connection, so tasks, queued work, pending confirms and memory grow with the setting, not with the pool. Beyond 16, one dispatch database and broker channel stop gaining throughput while open transactions and locked rows keep growing; add instances instead.

This is overlapping batch dispatch, not arbitrary prefetch or an unbounded channel. At most `ConcurrentBatches * BatchSize` locked rows are held by the normal pipeline. Custom stores must support the lifetimes/concurrency selected by their DI registration; the EF-backed scoped store holds one batch per scope.

For a paced 8 KiB workload with inbox groups of up to four, the December 15 WSL diagnostic measured similar median p99 at 1,500 offered events/s across one, two and four dispatcher batches. At 6,000/s one batch saturated, while two and four held the rate. Two batches passed the latency screen in 5 of 5 runs of the Dispatch phase and 0 of 12 in the later Topology phase; four passed 5 of 5 and 11 of 12. Both phases interleaved the settings, so why the gap appeared only later is open. These runs were in memory and are not production rates. The default stays at 1 until a disk-backed comparison supports another value. [WSL dispatch results](wsl-inmemory-results-2026-12-15.md#rabbitmq-dispatch-and-topology).

## Dispatch connections

`OutboxDispatchConnections.Pooled` rents a pooled connection per batch and is the default. Migrate from the obsolete `Lanes` option by using `Pooled` in both the service registration and `UseOutboxDispatchSettings`. `Lanes` keeps one open connection per lane, with its statements prepared once. E10's latency sweep (2026-11-22, one Windows workstation, 5 runs per arm and delay) added a constant delay to every database reply. Across round trips of 0.3, 1.4, 2.4, 4.4 and 10.5 ms (`SELECT 1` p50), at `ConcurrentBatches` 1 and 4, Lanes never read faster with ranges apart, and its drain was not faster than Pooled's (in a later localhost run at `ConcurrentBatches` 4, Pooled led 5 of 5 runs, 40,310 against 38,157 msg/s, ranges overlapping; [release notes](release-notes.md)): per-run read p50 ratios were 0.96 to 1.17 on localhost and 0.97 to 1.02 from a 1.4 ms round trip on. A claim costs about one round trip plus 0.4 to 0.5 ms in both modes. Nothing was lost after a backend kill or a server restart in either mode. So there is no round trip in this range from which Lanes helps; keep `Pooled`. Not measured: `ConcurrentBatches` above 4, round trips above 10.5 ms, jitter or packet loss, a real remote server, a pooler. Measure: `benchmarks/Experiments/e10-pooled-vs-lanes -- --reps 5 --delays <list> --pg-container <name>` (write-up: `experiments-2026-11-08.md`, E10).

## Batch publish path

`OutboxOptions.BatchPublish`, default off. With it on, a publisher that implements `IOutboxBatchPublisher` gets each batch of more than one message in one `PublishBatchAsync(messages, results, maxInFlight)` call, with `PublishParallelism` as `maxInFlight`, and writes one `OutboxPublishResult` per message. A batch of one, a republish alone and `PublishParallelism = 1` use the single calls. With it off, every publisher gets one call per message. `RabbitMqOutboxPublisher` sends a batch on one channel: as many messages as the limit allows go out back to back under one hold of the channel's send lock, and the oldest confirmation is awaited when the limit is reached. A publisher without a batch path is called once per message from the dispatching thread, at most `PublishParallelism` unfinished.

What changes with the batch path: a batch's in-flight messages share one channel instead of four, so a message that closes the channel interrupts up to `PublishParallelism` messages of its batch. They are republished alone, and the rest of the batch goes on a replacement channel.

Measured on 2026-11-12, and off by default since. The gate was the publisher lane at parallelism 16 reaching the per-message rate at 64 (plan 2026-11-11, item C1), and it was not met: 0.79x on a quiet host, below it in 10 of 10 rounds, and 18% to 26% behind in four CI runs. What the path gives: 10% less allocation per batch at parallelism 16 and 28% less at 64, about 1.1x its per-message twin at 64, level with it at 16 ([experiments-2026-11-12-pr10.md](experiments-2026-11-12-pr10.md), [decision-gates-2026-11-12.md](decision-gates-2026-11-12.md)). Duplicates after a broker stall on this path were measured once, before the option existed: run #6 of 2026-11-12 on `6e237ce` (GitHub-hosted runner, 2 vCPU, Intel Xeon 6975P-C), five repetitions, gave 32, 32, 32, 32 and 16 at parallelism 16 and 100 to 128 at 64, so up to twice `PublishParallelism` ([decision-gates-2026-11-12.md](decision-gates-2026-11-12.md)). The comparison with the per-message path and with the base commit is still owed (E3 with `--batch-publish`, measurement plan A3). The comparison rows `PrinczDispatcher-p16-batch` and `-p64-batch` run it next to their default twins.

## Zero-copy publish body (RabbitMQ.Client 7.3)

`RabbitMqOutboxPublisherOptions.ZeroCopyBody` is obsolete. Remove this setting to use the default copy path. Existing opt-ins still use the same path. With it on, the publisher passes each payload to RabbitMQ.Client 7.3's `bodyOwner` publish. The client then writes the body from the batch's own memory into its socket pipe, where it otherwise copies it into a pooled buffer of its own first. That is one copy fewer per message, not none.

What it needs: a message with a `ContentLease` (`IOutboxContentLease`). `OutboxMessageBatch` is the lease of every message it hands out, so the Npgsql stores and `OutboxMessageBatch.CopyFrom` qualify. A message without a lease is copied as before.

What changes: the client reads the payload until its write loop has flushed it, which can be after the publish deadline when the broker has stopped reading. The publisher still returns at the deadline. A batch that ends while the client holds one of its payloads leaves its slab to those holds and takes a new one, so the transaction, the row locks and the connection end on time, and the next batch cannot overwrite bytes that are still being sent. The last hold returns the slab to the array pool.

What it costs: one interlocked hold per message; one hold object for a batch instance, at its first hold; and a new slab and hold object for the next batch whenever a batch ends with a payload still held. That last case is not only a broker stall. The client releases a body just after its flush, and the broker's confirm can arrive before that. A store that saves outcomes over a round trip ends its batch later than that. The publishers lane saves to memory, so it shows the case: in one smoke-run cell on the shared VM (51,200-byte payloads, batch 100, one sample of two iterations) the `-zerocopy-p16` row allocated 4.3 MB per batch against 76 KB for its control. That is a lead from one sample and decides nothing.

`OutboxOptions.StrictContentLeases` (off by default, since 0.2.0) guards the holds a zero-copy transport takes on a batch's payload memory: a second dispose releases once, and a hold taken after the batch ended throws `ObjectDisposedException`. It costs one small object per batch and one per hold, and applies to the built-in PostgreSQL stores. This page does not cover every option; the [user guide](../guide.md) has the others, such as `PollInterval`, `BatchReadTimeout` and `MaxIdAge`.

`RabbitMqClientBodyOwnerTests` pins that the client releases the owner exactly once after a confirmed publish, an empty body, a publish whose token was already canceled and a publish on a closed channel.

Measurement: one workstation run (2026-11-27, [results of 2026-11-27](unmeasured-items-results-2026-11-27.md), D4), which does not meet the gate below. E16, ten interleaved rounds: the owner arm publishes 1.167 times as many messages per second at 1,048,576 B (ranges apart) and 1.078 times at 65,536 B (ranges overlap), and shows no difference at 512 and 8,192 B. Processor time per message is not lower with the owner at any size (4,334 against 3,906 µs at 1 MiB, 373 against 334 µs at 64 KiB, ranges overlap), read from a Windows process clock that steps in 15.6 ms. The `-zerocopy` rows of the publishers lane show no difference against their controls up to 51,200 B, and the 4.3 MB per batch of the smoke cell above did not come back (93,516 B against 94,810 B at 51,200 B x 100, two runs of five samples). So the option stays off by default, and whether it stays at all waits for E16 on the quiet host. Before that run: E8 found dispatch allocating about 0.02x the payload, so the expected gain is processor time per message for large payloads. E16 (`benchmarks/Experiments/e16-body-owner`, client level: copy against owner) and the `RabbitMQ.Client-confirmed-raw-zerocopy-p16` and `-zerocopy-batch-p16` rows of the publishers lane measure it; each row's control is the row of the same name without `-zerocopy`. The gate of the plan: the option stays only if E16 shows the owner arm ahead in processor time per message at a payload size that matters, with ranges that do not overlap.

## Wire formats on the AMQP 0.9.1 publisher

`RabbitMqOutboxPublisherOptions.WireFormats`, default null. Registered types go out in a MassTransit or Wolverine format
(guide, [MassTransit and Wolverine consumers](../guide.md#masstransit-and-wolverine-consumers)). Without it every path
checks one field and sends as before; the batch path also stops sending on a channel as soon as a settled result shows it
closed, where it used to find out at the next send.

What it costs per message (measured in the micro rounds of 2026-11-27, 10 rounds on a workstation: the envelope write
takes 3.02 times a plain copy of the stored bytes at 256 B, 24.5 against 8.1 µs per batch, and 1.74 times at 4,096 B;
the Wolverine-native property setup 1.17 times the plain one; no allocation difference): a dictionary lookup of the type's resolved format, and for a format with an
exchange a second one for the missing-exchange mark; the row check (format, encoding, and for the envelope a scan to the
first non-whitespace byte); one to three extra headers on the reused properties, whose values are a pre-encoded constant,
the message id and correlation id strings already made for the properties, or the waiter's trace buffer; and for the
MassTransit envelope a write of the envelope into a buffer the confirm waiter keeps (grow-only: each waiter keeps its
largest envelope, and the waiters are bounded by the in-flight window). The envelope is always copied by the client, also
with `ZeroCopyBody`. Micro items `I01_MassTransitEnvelopeWrite` (the writer against a plain copy of the stored bytes) and
`I02_FormattedPublishSetup` (a plain against a Wolverine-native property setup) measure it, and
`RabbitMqPublisherFastPathTests` bounds a warm Wolverine-native and a warm envelope dispatch at the plain bound.

`RabbitMqOutboxPublisherOptions.MissingExchangeRetryDelay`, default 5 seconds, must be positive. After the broker reports
a format's exchange missing (a `404` that closed a channel with that one message in flight), its messages fail without a
send for this long. After that every message of the exchange is sent again, so a consumer that has declared it in the
meantime gets all of them. While the exchange is still missing, the first `404` on each channel closes that channel,
makes the messages in flight on it go out again alone, and the mark is set anew, so a shorter delay costs throughput
while the exchange is missing and buys nothing for retried rows. 5 seconds is the default first retry interval: a host that changes that interval sets this to match. Not
measured.

## Save and next claim in one round trip

`OutboxOptions.ClaimWithSave`, default off. With it on, while a lane drains, a full batch that made progress saves through `IOutboxReadBatch.SaveAndReadNextAsync`: outcomes, `COMMIT`, `BEGIN`, a one-row marker and the lane's next claim travel as one command. The marker is what separates the two: a failure before it is a failed save, a failure after it is a failed claim, which is reported as a committed save with no next batch. A lane's first batch, a partial batch, the retry lane and custom stores (the interface default) save as before.

The claimed rows are locked from the save until their own dispatch, which starts at once. If an outage, an error or a host stop comes first, the lane rolls the claimed batch back. When the claim finds no row, the empty transaction is ended with a rollback: one round trip, where the final empty read and its rollback cost two.

Measured on 2026-11-12, and off by default since. The gate was a drain rate at least 10% higher at 512 B x 100 where a database round trip costs 0.5 ms or more (plan item C2), and it was not met: 1.09x with one lane and 1.03x with four at a 0.66 ms round trip on a quiet host, level on localhost, and 1% to 5% in four CI runs at 0.76 ms ([experiments-2026-11-12-pr10.md](experiments-2026-11-12-pr10.md), [decision-gates-2026-11-12.md](decision-gates-2026-11-12.md)). It saves one round trip per batch, about 5% of a batch that takes 13 to 15 ms, so it is for a database about 1.5 ms or more away; 1 ms and 2 ms were not measured. `Outbox.Tuning --stage chain` has both arms.

## Inbox duplicate

No option. With the Npgsql inbox repository a duplicate delivery returns as soon as the insert reports the conflict; the rollback of its empty transaction runs in the background and then returns the connection. The caller saves a round trip of waiting. The server does the same work and the connection is busy as long, so a burst of duplicates needs the same pool as before. A rollback that fails closes its connection and reports nothing.

Measured on 2026-11-12 and kept: with 0.5 ms added to the database's replies a duplicate takes 1.10 ms against 1.77 ms (ranges apart, 6 of 6 rounds); on localhost there is no gain, because a round trip costs 0.04 ms. In four CI runs it was 33% to 42% ahead of `Wolverine-store`. It costs about 350 B per duplicate ([experiments-2026-11-12-pr10.md](experiments-2026-11-12-pr10.md)).

## Pooled EF inbox context

```csharp
// Opt-in: the dedicated inbox context comes from a pool instead of being built for every delivery.
services.AddPooledDbContextFactory<ShippingDbContext>(o => o.UseNpgsql(dataSource));
services.AddInboxServices<ShippingDbContext>();
```

`AddInboxServices<TContext>()` takes one context per scope from `IDbContextFactory<TContext>` and disposes it with the scope. With `AddDbContextFactory` that builds a new context for every delivery. With `AddPooledDbContextFactory` the dispose returns the context to a pool and a later delivery reuses it. `AddDbContextPool` alone is not enough: it pools the scoped context but does not register the factory, so resolving `IInboxRepository` throws (checked on EF Core 10.0.8). `AddInboxServices()` without a type argument uses the scope's `OutboxDbContext` and is a separate choice.

**Warning: the dedicated context has its own transaction.** Only writes through the session commit with the inbox marker. A plain MassTransit consumer behind `InboxFilter<T>` does not get the session. When it saves through its own injected context, that save commits separately: if the delivery fails afterwards, the business row stays without a marker, and the redelivery writes it a second time. Changes that it only tracks on its own context are never saved by the inbox. This comes from the dedicated context and not from the pool, so `AddDbContextFactory` has the same property. Choose one of these:

- **`InboxFilter<T>` with a plain consumer:** `AddInboxServices()`, and the consumer injects the same scoped `OutboxDbContext`, or a derived context registered as that instance (`services.AddScoped<OutboxDbContext>(sp => sp.GetRequiredService<ShippingDbContext>())`). This context is not the dedicated one, so the pooled factory above does not apply to it.
- **`AddInboxServices<TContext>()`:** derive from `InboxConsumer<T>` and write through `session.DbContext`, which is null when the session belongs to another backend. With the Npgsql inbox use `session.Transaction` and its connection.

A pooled context outlives the delivery, so check these points before you enable it:

- **Constructor.** The context needs exactly one public constructor that takes its `DbContextOptions`. Keep it to the options. EF Core 10 also accepts singleton services there, but it resolves them once from the root provider, so a scoped service fails or is shared by every delivery. `OnConfiguring` must not change the options: EF Core throws when pooling is on.
- **Your own state.** EF Core clears the change tracker and restores its own settings, such as `Database.AutoSavepointsEnabled`, between leases. It does not reset fields you add. The inbox takes the context from the factory itself, so set or clear a tenant id or other per-delivery field on `session.DbContext` at the start of every handler. Do this for a message without a tenant too, or the handler runs with the tenant of an earlier delivery.
- **Interceptors.** The options are built once, so an interceptor added to them serves every delivery and runs concurrently. It must not hold a scoped dependency or per-delivery state.
- **Driver and session state.** EF Core does not know what you changed on the `NpgsqlConnection` or in the PostgreSQL session, for example with `SET` or a session-level advisory lock. Restore it in a `finally` block. Npgsql resets the session only when the connection goes back to its pool, and not at all with `No Reset On Close=true`.
- **Connections.** Balance every `Database.OpenConnectionAsync()` with a `CloseConnectionAsync()` in a `finally` block. EF Core keeps counting an unbalanced open in the next leases too: their connection stays open after the transaction ends, until the context goes back to the pool.

The inbox tests run an attempt that fails in the handler, in the final save or at the commit, and a canceled one, on a pool of one. The next delivery got the same instance, wrote only its own row and found automatic savepoints on. Another test shows that a tenant field keeps its value until the next delivery sets it.

Measured on 2026-12-18 with the end-to-end harness on RabbitMQ (8 KiB JSON, 2,000 messages/s offered, eight consumers, one tracked business row per delivery): 74,907 B per admitted message with `AddDbContextFactory` (`--inbox ef`) and 31,146 B with `AddPooledDbContextFactory` (`--inbox ef-pooled`), 58% less. This is one run of each on a shared host, and the bytes cover the whole process, including the producer, the dispatcher and the harness's own payload check. Both runs failed the 100 ms durable screen and their backlogs differed, so the result says nothing about the sustainable rate or latency. Details: [Allocation summary](allocation-summary-2026-12-18.md#ef-inbox-pooling). On 2026-12-22 four alternating 70-second pairs of the same workload repeated it (74,945 to 31,051 B, medians), again without passing the latency screen. Six-second pairs measured 42 to 45 KB less per message with the pooled factory, for handlers that tracked a row, ran SQL or wrote nothing: [EF save interceptor and inbox allocation](ef-2026-12-22.md#inbox-factory-comparison).

## Pooled EF producer context

The registration in the README, `AddDbContextFactory`, builds a new context for every producer operation. `AddPooledDbContextFactory` reuses contexts. In the save benchmark, one business row and one 512 B event per context, a new context per save allocated 64.7 KB and a pooled one 22 to 24 KB, about 42 KB less. The time of the save itself did not change; the benchmark does not time the construction. Details: [EF save interceptor and inbox allocation](ef-2026-12-22.md#new-context-per-producer-save).

It is an opt-in for the application, because the points above apply here too: options-only constructor, no per-request state left in the context, no scoped dependency in an interceptor. `UseOutbox(sp)` can stay in the options of a pooled factory. Messages that were added to a context and never saved are dropped when it goes back to the pool; the next user of the instance does not send them.

## Default publish parallelism

`PublishParallelism` defaults to 16 (was 4). In experiment E3 ([write-up](experiments-2026-11-08.md#e3-publish-parallelism)), 16 published 2.0x the messages per second of 4 (median 10,897 against 5,436; the ranges do not overlap), with confirm p99 0.85 -> 1.21 ms on localhost. The cost is the stall: a broker stall after a confirmed publish charges a retry to every message still in flight, so duplicates grow with parallelism: up to `PublishParallelism` per stall, or twice it when the batch had a confirmed publish and retries were charged. E3's medians (2026-11-08, one Windows workstation) were 16 at 16 and 8 at 4. On the default per-message path, leads from a shared 4-vCPU VM at 16, two repetitions per build, gave 16 and 32 on `main` and 32 twice on `7c14bc2` ([decision-gates-2026-11-12.md](decision-gates-2026-11-12.md)). Run #6 there measured the batch path only (see [Batch publish path](#batch-publish-path)). Above 32 the gain is small and the p99.9 tail grows about 10x. E3 ran one host with a local broker and 4 channels in every arm; set 4 if a stall's duplicates matter more than throughput.

## Retry lane

```csharp
services.Configure<OutboxOptions>(options => options.RetryPollInterval = TimeSpan.FromSeconds(1)); // default; must be at least 1 ms
```

Failed messages wait in their own stream. The fresh drain claims only rows with no pending retry (`IX_outbox_messages_fresh`, write order); a separate hosted service, registered by `AddOutboxProcessorBackgroundService`, wakes every `RetryPollInterval` and dispatches retries whose time has come (`IX_outbox_messages_due`, earliest first), one batch at a time until a batch comes back short. In experiment E1 a single stream filtering `next_retry_at` row by row fell to 3.2k msg/s with read p99 62 ms behind 200k waiting retries, and a retry burst starved fresh rows; two lanes held 20-30k msg/s, p99 ~1.7 ms, with neither stream starved. The cost is latency: a retry goes out up to `RetryPollInterval` after its delay (E1 retry wait p50 22-29 ms at a 50 ms poll), and the retry lane takes one more dispatch connection while it runs (see `UseOutboxDispatchSettings`). With `OutboxDispatchConnections.Lanes` it keeps its own held lane, so it never waits for a fresh lane and fresh batches never wait for it.

## Completion mode

```csharp
services.AddOutboxCompletion(OutboxCompletion.DeleteMessage); // delete published rows at once, no history; before or after AddOutboxServices<T> / AddNpgsqlOutboxServices
```

`MarkProcessed` is the default from 0.1.1 (and was before 0.1.0); `DeleteMessage`, the 0.1.0 default, is an opt-in: the save deletes each published message instead of setting `processed_on_utc`. The library targets 4-8 KB messages, and a MassTransit-style event of that size is stored out of line (TOAST), where marking completes faster (below). The delete keeps the completion's safety check: every id must delete exactly one row of the batch, or a division by zero aborts the transaction before the `COMMIT` in the same command. The enum's numbers are unchanged (`MarkProcessed` 0, `DeleteMessage` 1, `DeleteInline` 2).

The evidence by size, with its limits (this list made `DeleteMessage` the 0.1.0 default; it still holds for small messages):

- Complete lane, 512 B x 100, on one quiet Linux host (2 vCPU KVM server, PostgreSQL 17 on localhost), median of 10 rounds: `Princz-delete` 1.067 ms, `Wolverine` 1.222 ms, `Princz` (`MarkProcessed`) 1.823 ms ([experiments-2026-11-12-pr10.md](experiments-2026-11-12-pr10.md#a1-princz-delete-and-princz-split-rows)). Delete was ahead of Wolverine in 7 of 10 rounds, so that write-up calls the two level, not faster.
- WAL per message, E12 under SingleTable: `DeleteMessage` wrote 38% to 47% less than `MarkProcessed` at 256 B, 1 KiB, 4 KiB JSON and the mixed profile M; at 64 KiB it wrote about 7% more ([experiments-2026-11-10-e12.md](experiments-2026-11-10-e12.md#verdicts)). E4 ([write-up](experiments-2026-11-08.md#e4-delete-on-completion-vs-update-plus-cleanup)) also saw half the dead tuples and cleanup cut from 225 to 28 ms at 512 B.
- Windows workstation, 2026-11-27, complete lane at 512 B x 100, six runs ([lanes-cells.csv](data/unmeasured-items-2026-11-27/lanes-cells.csv)): `MarkProcessed` reached 0.82 to 0.95 of Wolverine's throughput in 6 of 6 runs; `DeleteMessage` reached 0.96 to 1.13, ahead in 5 of 6. A lead on that host, not a verdict.
- The cost: at 8 KB payloads the delete was 1.5x slower than `MarkProcessed` in the same quiet-host run (2.635 against 1.765 ms), because it also removes the TOAST chunks the update leaves alone. There is no processed history (no audit or query of published messages), so read published counts from the `outbox.messages_*` counters, and `ProcessedRetentionDuration` deletes nothing. The cleanup service still deletes dead letters and inbox rows, and with partitioning `ProcessedRetentionDuration` still sets when a partition may be dropped. Retries, dead letters and replay are unchanged, and inbox deduplication does not depend on outbox rows.

Still owed (measurement plan [A1](measurement-plan-2026-12-02.md#a1-delete-on-complete-as-the-default)): the quiet-host run of gate O1 (`benchmarks/Outbox.Gates/gates.py`), and numbers for `DeleteInline`. The comparison rows `Princz` and `PrinczDispatcher-*` without `delete` in their name pin `MarkProcessed`, so they measure the default again; the `-delete` rows measure the opt-in.

A store built by hand takes `new NpgsqlPooledOutboxStore(source) { Completion = OutboxCompletion.DeleteMessage }` (or the lane store); its default is `MarkProcessed` too. The mode is fixed per store, so its pooled save commands never mix statements.

`DeleteInline` uses PostgreSQL's `pg_column_size(content)` to delete confirmed rows at or below 2,000 stored payload bytes. Larger rows are marked processed and retained on both layouts. This approximates inline storage under default TOAST settings. Compression, row width and custom TOAST settings affect the approximation. Select it with `services.AddOutboxCompletion(OutboxCompletion.DeleteInline)`. There is only one lead from a Windows host for it, no measurement ([storage lane](e2e-performance-research-2026-12-04.md#postgresql-and-ef-core-component-results)); it is meant to keep the 8 KB cost of `DeleteMessage` away.

## Storage layout

```csharp
// EF path: the layout comes from the context's model.
services.AddPooledDbContextFactory<OutboxSplitDbContext>(o => o.UseNpgsql(dataSource)); // or a context overriding StorageLayout => Split
services.AddOutboxServices<OutboxSplitDbContext>();
// Npgsql path: say it once; the store, the writer and retention follow.
services.AddNpgsqlOutboxServices(dataSource);
services.AddOutboxStorageLayout(OutboxStorageLayout.Split);
```

`SingleTable` (default) keeps every column in `outbox.outbox_messages`. `Split` writes the immutable columns (id, type, format, encoding, traceparent, correlation id, metadata, content) once into `outbox_message_records` and the mutable ones into a narrow `outbox_message_state`, so completions, retries and dead-lettering rewrite only the state row. The cost is a second row per message on insert and a primary-key probe of records per claimed message. The layout is fixed when the database is created (`outbox.sql` or `outbox-split.sql`, or the matching migration set); there is no conversion. A store built by hand takes `Layout = OutboxStorageLayout.Split`. Bring-your-own EF contexts call `modelBuilder.AddOutboxEntities(OutboxStorageLayout.Split)`.

Which layout to pick per payload size and completion mode is E12's question (`benchmarks/Experiments/e12-split-layout`). Its core run ([write-up](experiments-2026-11-10-e12.md); the owner stopped it after 99 of 126 runs, so most Split cells have two runs) recommends Split for payloads of 1 to 4 KiB with MarkProcessed or retries: 32% to 36% less WAL per message than the better SingleTable arm. At 256 B (10% less) and 64 KiB (about 0%) SingleTable stays the choice, and without a need for history SingleTable with DeleteMessage is the cheapest below 64 KiB. **SingleTable stays the default**: at profile M Split writes about 22% less WAL, where the rule to switch the default needs 25%. Still open: the third repetition of most cells, a per-record WAL breakdown (missing in that run), and checkpoint intervals longer than its 30 seconds ([experiments-2026-11-12-pr10.md](experiments-2026-11-12-pr10.md) calls them a worst case for arms that touch pages late). (Corrected 2026-12-02: this said E12's results were pending and recommended no size band.) See [storage-layouts.md](../storage-layouts.md#choosing-a-layout) for the fixed decision rules and the expected trade-off.

## Payload column compression

PostgreSQL compresses a payload when the row is larger than about 2 KB. Its default method, `pglz`, is slow: for JSON it takes most of the time of the outbox insert, which the producer waits for. `lz4` needs far less. Against `pglz` it stores structured JSON (order lines, mixed fields, ids) between 16% smaller and 3% larger, and long prose or series of numbers up to about 23% larger (table below).

Since 0.2.0 the payload column (`outbox.outbox_messages.content`, or `outbox.outbox_message_records.content` under Split) uses `lz4` in databases created or upgraded with 0.2.0 or later: `OutboxSchema.PayloadCompressionSql(layout)` is part of `PostCreateSql`, and the migrations `OutboxPayloadCompression` and `OutboxSplitPayloadCompression` run it on existing databases. `outbox.sql` and `outbox-split.sql` contain both, so running the current script again upgrades a database. The setting:

- affects rows written afterwards. Stored rows keep their bytes and stay readable, and rows below about 2 KB are not compressed at all, so nothing changes for them;
- is skipped on a server built without lz4, which keeps its default without an error (not tested: every official image checked, `postgres:14-alpine` to `18-alpine`, has lz4);
- needs an `ACCESS EXCLUSIVE` lock on the table, and on a partitioned table on each partition while the parent stays locked. It is brief, but it waits behind open transactions and everything else queues behind it, so the statement waits at most 5 s in all, parent and partitions together, or the caller's `lock_timeout` when that is shorter (`lock_timeout` for this statement only, restored afterwards). After that the migration fails with 55P03 and changes nothing; run the deployment again. The 5 s apply to one attempt: `EnableRetryOnFailure()` treats 55P03 as transient, so with its defaults a blocked upgrade tries 7 times and fails after about 92 s (measured), stalling writers for up to 5 s each time. Run this migration with a context without a retrying execution strategy, or through the script. A second run on a column already on `lz4` takes no lock;
- reaches every partition of a partitioned table. `SET COMPRESSION` on a partitioned parent does not change its existing partitions (PostgreSQL 14 to 18), so the statement sets them one by one; partitions created later copy it from the parent.

An application with its own `DbContext` ran `PostCreateSql` once in its own migration, so an existing one adds a migration that runs `OutboxSchema.PayloadCompressionSql(layout)` (see the [guide](../guide.md)). Benchmark results from databases created before and after this change differ in this setting; check `pg_attribute.attcompression` (`l` is lz4) or `pg_column_compression(content)` when comparing them.

Measured on 2026-12-22 with E20 (`benchmarks/Experiments/e20-toast-compression/run.sh`): PostgreSQL 17.11, data directory in memory, one session, 4,000 rows per statement, medians of three rounds after a warm-up round. A second run of the script gave the same insert times within about 3%.

| Payload | Method | Insert, µs per row | Read, µs per row | WAL, B per row |
|---|---|---:|---:|---:|
| JSON, 3,072 B | pglz | 28.9 | 2.4 | 1,646 |
| | lz4 | 15.2 | 0.4 | 1,673 |
| | none (`EXTERNAL`) | 26.6 | 10.7 | 3,612 |
| JSON, 8,192 B | pglz | 84.6 | 17.2 | 3,987 |
| | lz4 | 32.0 | 11.7 | 4,114 |
| | none (`EXTERNAL`) | 35.2 | 11.7 | 9,153 |
| JSON, 16,384 B | pglz | 159.7 | 35.7 | 7,539 |
| | lz4 | 44.2 | 24.7 | 7,681 |
| | none (`EXTERNAL`) | 49.5 | 13.0 | 17,906 |

At 512 B nothing is compressed and the methods do not differ. Random text of 8,192 B, which does not compress, cost 40.6 µs with pglz and 36.1 µs with lz4. The JSON is synthetic order lines; real events compress differently. In a model of the producer's transaction with 1.08 ms per WAL sync, five 8 KB JSON rows took 0.1 ms less with lz4 in 5 of 5 rounds (E21, `run.sh lz4`). No end-to-end run has measured this yet: the harness sends random text by default, on which the method makes little difference. The `order-lines` arm of the `InboxGroups` phase sends text that compresses.

The stored size depends on the payload. `shapes.sh` in the same folder stores six shapes of synthetic JSON with both methods (PostgreSQL 17.11, 200 rows per cell, 2026-12-24). The table shows the stored size with lz4 against pglz; the WAL per row differs by nearly the same percentages:

| JSON | 2 KB | 4 KB | 8 KB | 16 KB |
|---|---:|---:|---:|---:|
| Order lines | −1% | +1% | +3% | +2% |
| The same in a MassTransit envelope | −1% | +1% | +2% | +2% |
| Mixed fields (text, numbers, times, ids) | −5% | −16% | −16% | +3% |
| List of ids | −1% | −3% | −6% | −8% |
| Series of measurements | +11% | +17% | +21% | +23% |
| Prose | +4% | +16% | +22% | +22% |

Text from a very small vocabulary is worse for lz4: 8 KB of JSON built from 20 words took about 40% more in an upgrade test. To see your own payloads, compare `pg_column_size(content)` of rows written before and after the upgrade.

## Retention

`ProcessedRetentionDuration`, `FailedRetentionDuration` and `InboxRetentionDuration` must be positive and at most `OutboxOptions.MaxRetentionDuration` (36,500 days). `InboxRetentionDuration` must also be at least `FailedRetentionDuration`, and its default is 32 days (7 at first, then 30), two more than that of dead letters: `ReplayAsync` can resend any dead letter still stored, and a replayed message whose inbox row cleanup already deleted is processed twice. Validation sees one service's options only, so when the producer is another service, set the consumer's inbox retention by hand. Make it longer than the producer's failed retention by the longest outage, retry and queue time you expect: equal values pass validation but leave no margin, because the marker is written before the message is dead-lettered ([inbox transactions](../guide.md#inbox-transactions)).

## Direct RabbitMQ binary default and explicit codecs

Package `Princz.Outbox.Serialization.MessagePack`, one of the 15 packages `ci/pack.sh` packs.

```csharp
using Princz.Outbox;
using Princz.Outbox.Serialization.MessagePack;

services.AddRabbitMqOutboxSerializer(
    legacySerializer: new SystemTextJsonOutboxSerializer(jsonOptions));
```

The new RabbitMQ helper defaults to plain MessagePack (LZ4 is opt-in) with a contractless resolver for public event classes. With no explicit legacy serializer, it reads JSON using `JsonSerializerDefaults.Web`; pass the original serializer for custom JSON settings. Explicit `AddSystemTextJsonSerializer(...)` and `AddMemoryPackSerializer()` remain supported; register one serializer, since a second registration throws. MemoryPack needs generated event contracts. This helper selects the stored/wire representation for a new RabbitMQ setup; it does not override existing registrations or change MassTransit's transport envelope.

`MessagePackOutboxSerializer.CreateRabbitMqDefault(...)` provides the same selection for constructing a serializer/publisher before building the host; register that serializer instance as `IOutboxSerializer`. The default uses MessagePack's built-in sequence pool backed by `ArrayPool<byte>.Shared`, removing repeated large scratch-buffer allocations at the cost of retaining more reusable memory. See the [paired codec and incremental-reader results](rabbitmq-codecs-streaming-2026-11-05.md) and the integration README for concrete startup code.

The lower-level `AddMessagePackOutboxSerializer(...)` keeps the standard resolver and takes the same optional legacy serializer. The body is plain MessagePack, or an `Lz4BlockArray` extension when compressed, so any MessagePack reader understands it. Nothing is prefixed and nothing sniffs bytes: the format and the compression are stored in the row's `content_format` and `content_encoding` columns, and rows of another format go to the legacy serializer. Both registration helpers use MessagePack's untrusted-data security settings. Compression is opt-in: with `useLz4: true`, LZ4 is applied per payload only when the serialized body is at least `lz4MinBytes` (default 1024). Plain is the default because high-entropy payloads measured slower compressed; enable LZ4 for repetitive text. Supply resolver options for explicit contracts.

The core `IOutboxSerializer.DeserializeMemory` default method preserves existing custom serializers while allowing memory-based codecs to avoid the span-to-array copy. The normal MassTransit publisher now calls that method and continues to produce its usual MassTransit transport envelope.

The direct RabbitMQ adapter sends the stored bytes as they are. The content type comes from each row's stored format through `OutboxContentTypes`, so JSON rows go out as `application/json` and MessagePack rows as `MessagePackOutboxSerializer.ContentType`. `RabbitMqOutboxPublisherOptions.Serializer` is needed only for custom formats (1000 and above); an unmapped format is sent as `application/octet-stream`. An explicit publisher `ContentType` overrides all rows; omit it for mixed tables. Receivers need a MessagePack decoder that honours `Lz4BlockArray` when LZ4 is on, and the legacy fallback for JSON rows.

## Direct RabbitMQ over AMQP 1.0

`RabbitMqAmqp10OutboxPublisher` in `Princz.Outbox.Transport.RabbitMqAmqp10`, on `RabbitMQ.AMQP.Client` 1.6.0. Register it as `IOutboxPublisher`; `CreateAsync(ConnectionSettings, ...)` opens a connection the publisher owns, replaces it when it can no longer open a link on it (at most once per second), and closes it at dispose. It awaits the broker's outcome for each message on one sender link per routing key, allocates per message and has no batch path, so `OutboxOptions.BatchPublish` does not change it. [Publishing over AMQP 1.0](../guide.md#publishing-over-amqp-10) in the guide has the message mapping and the outcomes.

| Option | Default | What it does | Measurement |
|---|---|---|---|
| `IdFormat` | `Text` | `Text` sends the row id and the correlation id as "D" text. For plain rows, `Uuid` sends AMQP 1.0 UUIDs. An AMQP 1.0 reader gets a Guid and an AMQP 0.9.1 reader gets `urn:uuid:` and the id | none |
| `WireFormats` | none | MassTransit and Wolverine rows use "D" text ids and any format destination takes priority. Unknown type ids return `UnknownType`. A missing format destination or binding returns `Failed` with the format's retry delay if specified. A connection outage remains `Outage` | I03: 1.24x the plain path's time, same allocation (micro rounds, Windows workstation, 2026-11-27, a lead; [results](unmeasured-items-results-2026-11-27.md) D7) |
| `DeliveryDelayForType` | none | A delay per type id, counted from the publish. The delegate is asked when a type id is first published and its answer is kept, so it must give the same answer for the same type id (two first publishes at once can both ask). A quorum queue on RabbitMQ 4.4 or later holds the message back; a classic queue ignores the delay and delivers the message at once. A negative delay throws on every publish of that type | none |
| `QueueFullRetryDelay` | null (`RetryIntervals`) | The retry delay of a message that a full queue refused (overflow `reject-publish`). It never adds an attempt | none |
| `MaxMessageBytes` | 16,711,680 (16 MiB less 64 KiB) | A row with more body bytes is dead-lettered without being sent. The body includes the MassTransit envelope if one is used. Null sends everything | none |

Keep `MaxMessageBytes` below the broker's `max_message_size` (16 MiB by default; the broker counts the whole message, its properties included). RabbitMQ 4.4 answers a larger message by ending the AMQP session, and client 1.6.0 has one session per connection and does not replace it. The publisher then replaces the connection: the messages in flight with the large one are an outage or interrupted until it has, and the large one, sent alone on the new connection, is dead-lettered and ends that session too. `MaxMessageBytes` saves both replacements. `ASessionTheBrokerEnded_IsReplaced_AndPublishingWorksAgain` and `Dispatch_WithOneOversizedRowAndNoLocalLimit_DeadLettersIt_AndCompletesTheRest` pin this. Not measured.

What the publisher does about a link that stops working. These are fixed, not options:

| Situation | Result | What happens next |
|---|---|---|
| The target was deleted (`amqp:not-found`, `amqp:resource-deleted`) or is closed to the user (`amqp:unauthorized-access`) | `Outage` when the publisher has one target; a missing destination (`Unavailable` with `DestinationMissing`) when `RoutingKeyForType` or wire formats are set; it is charged or deferred by the rule in [monitoring](../monitoring.md#rows-that-cannot-be-sent) | The link is dropped. A publish opens a new one once the target exists |
| The client refuses a send itself with the link's old error (the broker detached the link, and client 1.6.0 goes on reporting it open) | `Interrupted`, so the dispatcher republishes the message alone; `Unavailable` when it was sent alone | The link is dropped and the next send opens a new one |
| A link cannot be opened | As the first row for a missing target, otherwise `Outage` | The failure is kept for one second, so the sends waiting for that link share it. The publisher closes the publisher object the client leaves registered in the connection |
| A send passed its deadline | The publish throws `OperationCanceledException` | The client keeps the send. With 128 of them unanswered on a link, further publishes there are an `Outage` when the publisher has one target, and `Unavailable` with `RoutingKeyForType` or wire formats, and are not handed to the client. Sends already with the client then can pass their deadline too, so a link holds up to 127 plus the sends in flight at that moment |
| The connection goes down | `Outage`; a send in flight can also be `Interrupted`. Neither is charged | The publisher closes its links. After the client has recovered the connection, the next send on each link opens a new one |

Allocation of the publisher alone (2026-12-02, cloud container, broker in Docker, measurement plan B12a): 3,249 to 3,316 B per message at 512 B and 54,010 B at 51,200 B, against 352 and 356 B for AMQP 0.9.1. Most of it is AMQPNetLite's encode buffer, a new array per send; the fix needs a change upstream. Older leads, not measurements: a probe on 2026-11-14 (16 publishes in flight, 512-byte bodies, one link) showed about 9,100 messages per second and about 3.2 KB allocated per message, and a smoke run of the publishers lane on 2026-11-15 showed about 4 KB plus the payload size per message. Both were one run on a shared VM. The `RabbitMQ.AMQP.Client-confirmed-raw-p16` and `-p64` rows of the publishers lane measure it against `RabbitMQ.Client-confirmed-raw-p16` and `-p64`. Whether the package needs a batch path is still open. Those rows ran on a workstation on 2026-11-27 ([results of 2026-11-27](unmeasured-items-results-2026-11-27.md), section 4.3), five samples in each of two runs: the AMQP 1.0 rows allocate 4,347 B per message at 512 B, 12,045 B at 8,192 B and 55,076 B at 51,200 B (batch 1, parallelism 16), about 3.8 KB plus the payload, where the 0.9.1 rows allocate 1,064 to 1,431 B whatever the payload. The counter is process-wide, so it includes the consumer; which side makes the copy is not known. Throughput is not separable on that host (2,283 against 2,372 msg/s at 512 B and batch 1).

## Kafka and NATS JetStream publishers

- `WireFormats` is optional on the Confluent, Dekaf and NATS options. A format named topic or subject overrides the
  publisher's selector and default. With the registry set, a missing type id returns `UnknownType`.
- For a missing format destination, `Failed` carries `RetryMissingDestinationAfter` when set. Confluent changes only explicit
  unknown-topic or unknown-partition results. With default metadata timing, the first sends may time out as `Unavailable`.
  With `WireFormats`, Confluent disables automatic topic creation unless its configuration explicitly specifies it.
  Dekaf treats missing-topic metadata and a metadata timeout for an unseen topic with no brokers reachable the same.
  NATS applies the format failure only when the connection is open and no responder captures the subject.
- With `TopicForType`, `SubjectForType` or `WireFormats`, a topic or subject without a destination is reported as a
  missing destination (`DestinationMissing`): on Confluent `UnknownTopicOrPart`, `Local_UnknownTopic`,
  `Local_UnknownPartition` and `TopicAuthorizationFailed`; on Dekaf the broker's `UnknownTopicOrPartition`,
  `InvalidTopicException` and `TopicAuthorizationFailed`, but not a metadata timeout or a produce error without a code;
  on NATS no responders. A format's own topic or subject is the format's failure instead, with these exceptions: on
  Confluent `TopicAuthorizationFailed`, and on Dekaf the broker's three codes, are a missing destination for a format's
  own topic too. With one topic or subject these stay `Unavailable`.
- I04 to I06 compare plain and formatted header setup over the same input. Measured in the micro rounds of 2026-11-27
  (10 rounds on a workstation, a lead for time): the formatted setup takes 1.31 times the plain one on Confluent, 1.29
  on Dekaf and 1.45 on NATS.

Register one publisher as `IOutboxPublisher`. `OutboxOptions.BatchPublish` enables its batch path, and `PublishParallelism` caps outstanding deliveries per dispatch batch. The optional `TopicForType` and `SubjectForType` callbacks can run more than once during concurrent first use of a type id. Keep them deterministic and free of side effects. On NATS, a callback that throws, or that returns an empty subject or one with whitespace, fails its own message (`Failed`) also before the first connect. `ContentType` overrides the stored format's mapping, and `Serializer` supplies the mapping for custom formats.

Kafka defaults to `acks=all` and idempotence. With `acks=1`, explicitly turn off idempotence. The publisher requires broker acknowledgements and owns its producer. `message.timeout.ms` defaults to 20 seconds unless you set it or `delivery.timeout.ms`; keep it below `PublishBatchTimeout`, or a stalled broker leaves a queued copy for each time the dispatcher sends the row again. A request already on the wire still waits for `request.timeout.ms`. Messages have a null key; `KeyByCorrelationId` sends a row's correlation id (the header's text) as the key, so rows that share one go to one partition. That does not order them, because publishes run concurrently and retries come later. A missing or unauthorized topic is `Unavailable`; with `TopicForType` or wire formats it is a missing destination, charged or deferred by the rule in [monitoring](../monitoring.md#rows-that-cannot-be-sent). `OnError` can forward client diagnostics to the host logger. A broker-side batch rejection can affect multiple records, so the dispatcher retries interrupted records in separate single-record Kafka batches. Cancellation after a send was accepted or shutdown without a report leaves the delivery outcome unknown. The payload copy needs an array of the message's exact length, because Confluent sends only whole arrays. Each publishing thread keeps the last array (up to 1 MiB) and, with `ReuseAlternatePayloadArray` (on by default), also the array that one replaced when it is 16 KiB or less. A message whose length matches either kept array allocates nothing; any other length allocates one array. Keep it on when lengths alternate between two values or come in runs of a few message types; turn it off to save one array of at most 16 KiB per publishing thread when payloads have one fixed length, a new length each time (JSON of varying size), or both alternating lengths above 16 KiB. Evidence so far (`N24`, allocations per 1,024 messages, not times): alternating 512/2,048 B went from 1,335,296 B to 0 (smoke run); Burst (runs of 8 over four lengths) 0.67x and Skewed (90% one length) 0.77x of the keep-last-only control (dry run); Fixed, Jitter and Rotating 1.00x; the option-off arm `AlternateOff` matches the control. Times, one in-process run on a workstation (a lead): alternating 43.3 µs to 12.4 µs per 1,024 messages, Burst and Skewed 0.94x, Fixed level, Jitter and Rotating 1.04x (every length new, so the option only adds a check); the option off matches the control. A small alternate array survives a message over 16 KiB: with the stream `LargeBetween` (512, 32,768, 1,024 and 512 B, repeated), a dry run gave 8,597,504 B against the control's 8,800,256 B per 1,024 messages; ten rounds are still to run. N24 shows allocation only: a decision on the second array needs the same acknowledged Kafka workload with allocated and promoted bytes, heap size after GC and the GC pauses that overlap the chosen latency percentile; the second array keeps up to 16 KiB alive per publishing thread. `linger.ms` defaults to 0 unless you set it or `queue.buffering.max.ms` (since 2026-12-02). Before that the publisher left librdkafka's own 5 ms default, under which a batch lane waits about 5 ms per `PublishParallelism` messages; the `-linger0` comparison rows price that difference, and a run against the new default is still owed.

NATS uses a host-owned connection and a subject captured by a provisioned JetStream stream. `AckTimeout` defaults to the connection's request timeout and should fit within the dispatch deadline. A PubAck with the stream and stored sequence confirms delivery, including a duplicate within JetStream's deduplication window. After cancellation during an open-connection request, the client may already have sent it. In the single-publish API this cancellation propagates. In the batch API the outcome is `Unavailable`. A store the stream refused (err_code 10077: a stream or per-subject limit with `DiscardNew`) and a duplicate id still being stored (10158) are `Unavailable` too, so they are charged as `Unavailable` is (see `OutboxPublishStatus.Unavailable`).

See the [comparison harness](../../benchmarks/Outbox.Comparisons/README.md) for the publishing and end-to-end workloads.

## Kafka over Dekaf

`KafkaDekafOutboxPublisher` in `Princz.Outbox.Transport.KafkaDekaf`, on Dekaf 1.29.0, a Kafka client written in C#. It sends the records `KafkaOutboxPublisher` sends and is opt-in; the Confluent publisher is unchanged. Register it as `IOutboxPublisher` with a delegate that configures Dekaf's `ProducerBuilder`. [Publishing to Kafka over Dekaf](../guide.md#publishing-to-kafka-over-dekaf) in the guide has the limits to know first.

**Measured for allocation only** (workstation, 2026-11-27, [results of 2026-11-27](unmeasured-items-results-2026-11-27.md), section 4.3): against the Confluent rows with linger 0, Dekaf allocates 263 to 278 B less per message at 512 B and batch 1 (-13% to -14%), and 19,020 B (p16) to 43,958 B (batch-p16) less per batch of 100; at 8,192 B and more the difference is under 5%. Throughput is not separable on that host, and at batch 100 with 8,192 B or more Dekaf's median was half of Confluent's in one of two runs. With a 5 ms linger the two are not comparable at batch 1 (Confluent about 64 msg/s, Dekaf about 2,200). E17 gave no sample: the broker did not answer within 20 s in both runs. The workstation runs left the transport choice open. Further measurements include the `Dekaf-confirmed-raw-*` rows of the publishers lane beside the `Confluent.Kafka-confirmed-raw-*` rows (set `OUTBOX_COMPARISON_PUBLISHERS=Confluent.Kafka,Dekaf` to run only those), the `PrinczDispatcher-kafkadekaf-*` rows of the broker lane, the probe `benchmarks/Experiments/e17-kafka-clients` (both publishers alternating per cell: messages per second, processor time, allocated bytes and collections per message; with `--arm` one client alone for memory and threads; with `--paths batch,window --lanes 1,4` and `--slow-neighbour` the batch path against a window of awaited sends under several lanes), and `KafkaClientMessageBenchmark` for what each publisher does to a row before its client takes it. On the shared development VM both clients published every cell of the lane and of E17 without a failure; the numbers there are leads only.

| Option | Default | What it does | Measurement |
|---|---|---|---|
| `Topic`, `TopicForType`, `ContentType`, `Serializer`, `KeyByCorrelationId` | as the Confluent publisher's | The same meaning as in `KafkaOutboxPublisherOptions`. A `TopicForType` that throws fails that message, on both publishers. With `KeyByCorrelationId` a key also lands on the same partition as with the Confluent publisher (see the partitioner below) | none; a test pins the placement on a six-partition topic |
| `MaxMessageBytes` | 1,032,192 (1 MiB less 16 KiB) | A message with more content bytes is dead-lettered without being sent. Dekaf 1.29.0 cannot send a request over 1 MiB and its builder cannot raise that; lower the limit to the topic's `max.message.bytes` to spare the round trip. Null sends everything, and the client then answers an oversized value with an `ArgumentOutOfRangeException`, which is charged like any failure | none |

The December 15 paced 8 KiB run held 1,500 events/s in all three control runs for each publisher. Dekaf's explicit 1 ms linger passed two of three rounds and had a 4.94-second consumer receipt gap in the third while producer commits continued. Use the measured 0 ms linger as the reference for this workload and test any linger change with paced entry and settlement metrics. The better 5 ms linger and batch-publish results came from a separate burst shape. [WSL Kafka results and receipt timeline](wsl-inmemory-results-2026-12-15.md#kafka-publisher-and-consumer-progress).

What the publisher sets on the builder, and when:

| Setting | Value | Why | Can the delegate change it |
|---|---|---|---|
| Delivery timeout | 20 s (Dekaf: 120 s) | Below the default `PublishBatchTimeout` of 30 s, so a stalled broker is a timed-out delivery before the deadline, and the client does not keep a record long after the dispatcher sent the row again | yes; it must be at least the request timeout (15 s) plus the linger |
| Maximum block | 10 s (Dekaf: 60 s) | How long a send waits for topic metadata or buffer room, and the start for a broker | yes |
| Buffer memory | 64 MiB (Dekaf: sized from the process's memory, at least 32 MiB) | A known footprint | yes; it must exceed the largest message |
| Partitioner | With `KeyByCorrelationId`: librdkafka's default, `ConsistentRandom` (CRC32 of the key; a random partition for a record without a key). Without it: not set (Dekaf: Murmur2 for a key, one partition per batch for a record without one) | A host that moves a topic with several partitions from the Confluent publisher keeps each correlation id on its partition. Not set without keys, because for those records this partitioner picks a partition per record | yes; a host whose other producers are Java clients sets `PartitionerType.Default` |
| Topic auto-creation | off (Dekaf: on) | A typo in a topic name must not create a topic with the broker's defaults | yes |
| `acks`, idempotence | all, on | A published message is on every in-sync replica, and the client's retries neither duplicate nor reorder it | no: set after the delegate |
| Linger | not set (Dekaf: 0 ms) | | yes |

How a send is made, and why the paths differ:

| Path | Dekaf call | Why |
|---|---|---|
| `PublishAsync` | The awaited `ProduceAsync`, with the caller's token | The client sends an awaited record at once. It honours the deadline: a canceled publish is `Unavailable` and returns |
| `PublishBatchAsync` | `FireAsync` with a delivery handler for each record, then `FlushAsync` for each run of `maxInFlight` | No allocation per record when warm. The flush is needed: with a linger of 0 the client leaves a partial batch open while an earlier batch is in flight and sends it on a periodic pass only. On the bare client that held 16 concurrent callers at about 400 to 800 messages per second where the awaited call reached 20,000 to 50,000 (shared VM, a lead). **Open:** the flush is the producer's. Before it seals, the client waits until every record batch it holds has left it, so with several dispatch lanes a batch waits for the other lanes' sends and a slow partition holds back the others. E17's `window` path is the alternative (awaited sends, at most `maxInFlight` at a time); see the release notes for the lead |
| `PublishAloneAsync` | The same call and flush, on a second producer, one record at a time | Kafka has no setting for one record per batch. The next record is handed over when the client has reported the one before it, also when that one's caller stopped waiting |

Outcomes (the client reports an exception per record; the broker's per-record errors are not read, so a broker error reaches every record of its batch):

| What happened | Outcome |
|---|---|
| The broker acknowledged the record | `Published` |
| The record is over the topic's size limit (the client split its batch and failed it alone) or over the client's own request or buffer size (`MessageTooLarge`) | `Rejected` |
| The broker rejected the batch: `InvalidRecord`, `CorruptMessage`, `RecordListTooLarge` | `Interrupted`, so the dispatcher republishes each record alone; `Rejected` when it was sent alone |
| A timeout of the client (delivery, maximum block, metadata), a topic that has no partitions or was not found, a record in flight when the publisher was disposed, a purge | `Unavailable` |
| `RequestTimedOut`, `NetworkException`, `NotEnoughReplicas`, `NotEnoughReplicasAfterAppend`, `LeaderNotAvailable`, `NotLeaderOrFollower`, `KafkaStorageError`, `ThrottlingQuotaExceeded`, `UnknownTopicOrPartition`, `InvalidTopicException`, `TopicAuthorizationFailed` | `Unavailable` |
| Authentication failed, `ClusterAuthorizationFailed`, `SaslAuthenticationFailed`, `InvalidRequiredAcks`, `UnsupportedVersion`, `UnsupportedForMessageFormat`, `UnsupportedCompressionType`, the idempotent producer's sequence and epoch errors, no memory for a batch, the producer could not start, the publisher is disposed | `Outage` |
| Anything else (`InvalidTimestamp`, `PolicyViolation`, an exception that is not Dekaf's, a `TopicForType` that threw) | `Failed` |

The retriable broker errors and the sequence errors normally never arrive as themselves: the client retries them and reports a delivery timeout when its time is up, with the last error in the text. A topic that was not found is kept for one second, during which every publish to it gets the same result without waiting, and after which one publish at a time asks again.

Differences from the Confluent publisher that a host can notice: no `OnError` (use the logger factory); the start needs a broker and is lazy; a missing topic takes the maximum block to report the first time; no replacement of a producer after a fatal error, because Dekaf has no such state for a producer without transactions; messages over 1 MiB cannot be sent; a second `traceparent` on singly published records when the host listens to the `Dekaf` activity source.

## Payload reads and allocation work

Payloads are read with asynchronous streaming. A synchronous `GetBytes` option was removed: it could block a thread on network I/O and showed no consistent gain.

The dispatcher rents failure scratch arrays only when needed. Existing pooled payloads and struct descriptors remain in use; the old span-based `PooledOutboxMessageStructDto` is not promoted into the asynchronous publishing path.

Metrics include `outbox.read_duration`, `outbox.save_duration` (outcomes and commit), `outbox.rollback_duration` (a batch disposed without a successful save), `outbox.transaction_duration` (from opening the connection until it is returned) and `outbox.messages_acquired`, alongside the publish duration. `outbox.messages_failed_permanently` is exact. The lease-era `outbox.claim_duration`, `outbox.complete_duration`, `outbox.committed_queue_age`, `outbox.messages_claimed` and `outbox.claims_lost` were removed.

For a data source used only for dispatch, `No Reset On Close=true` skips Npgsql's state reset on each pool return. A local run showed about 23% more store operations per second, which matters little at batch 100. Do not set it on a source other code shares.

## Measurement and acceptance

The `benchmarks/Outbox.Tuning` harness:
- Uses real PostgreSQL and RabbitMQ, logged durable saves and confirmed mandatory publishing.
- Decodes consumer payloads and checks message identity, duplicates and completed-row counts.
- Randomizes case order and warms each configuration.
- Records throughput, producer/dispatch time, raw operation latencies, p50/p95/p99, managed allocation, process CPU, WAL bytes and stage times.
- Measures overlapping batches with matching `WorkBatches` controls.
- Supports repetitive and seeded high-entropy payloads.
- Could include the source-pinned optional CommandPool package until `03021df` deleted it, together with the separate dispatch comparison harness. The row lock is no longer a benchmark-only prototype: it has been the only dispatcher since `b1c94aa`, and the `row-lock` stage now runs the current store.

Raw samples, traces and packages go under git-ignored `artifacts/`. Published conclusions must name the machine, exact builds, measured guarantees and limits. These are not sustained-load or power-loss benchmarks.

See [the local evaluation and selected candidates](results-2026-11-04.md) and [preview release notes](release-notes.md).

Future experiments and their acceptance criteria are listed in [remaining performance ideas](remaining-ideas.md).
