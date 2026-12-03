## Facts

Paths are relative to /home/user/Outbox. Option definitions are in `Princz.Outbox/Outbox/Options/OutboxOptions.cs`. No number below is for the 4-8 KB band itself: measured sizes are 512 B, 8 KB (8,192 B) and 51 KB, so 4 KB is not measured. Nothing here was run for this report; every number is quoted from the repo docs or data files.

**API (exact names)**
- `OutboxOptions.PublishParallelism`: `int`, default 16, per batch, bounds in-flight publishes (OutboxOptions.cs:34). Validation: must be > 0 (OutboxOptions.cs:209-210).
- `OutboxOptions.ConcurrentBatches`: `int`, default 1 (OutboxOptions.cs:72). `MaxConcurrentBatches = 16` (OutboxOptions.cs:80). Validation: 1 to 16 (OutboxOptions.cs:193-196).
- `OutboxOptions.BatchPublish`: default false (OutboxOptions.cs:50). `PublishBatchTimeout`: default 30 s (OutboxOptions.cs:111).
- `NpgsqlDataSourceBuilder.UseOutboxDispatchSettings(int concurrentBatches, OutboxDispatchConnections connections)` (Princz.Outbox.Persistence.Npgsql/Outbox/Storage/NpgsqlOutboxDataSourceExtensions.cs:28). It sets `MinPoolSize = concurrentBatches + 1` for Pooled and `MaxPoolSize = concurrentBatches + ConnectionsBesideFreshLanes` (lines 32-34). It also sets `NoResetOnClose = true` and `Enlist = false`.
- `AddNpgsqlOutboxServices(NpgsqlDataSource dataSource, OutboxWriterMode writerMode = Array, NpgsqlDataSource? dispatchDataSource = null, OutboxDispatchConnections connections = Pooled)` (Princz.Outbox.Persistence.Npgsql/Outbox/BackgroundService/NpgsqlOutboxServiceCollectionExtensions.cs:70).
- `RabbitMqOutboxPublisher.ChannelCount`: default 4 (Princz.Outbox.Transport.RabbitMq/Outbox/BackgroundService/RabbitMqOutboxPublisher.cs:26).
- Real usage: samples/Orders.Worker/Program.cs:90-93 sets `ConcurrentBatches = 2`, `ClaimWithSave = true`, `BatchPublish = true`, `PublishParallelism = 16`. samples/Billing.Service/Program.cs:31 and :52 pair `ConcurrentBatches` with the data-source settings.

**E3, publish parallelism (the only measured stall-duplicate and p99/p99.9 table)** (docs/performance/experiments-2026-11-08.md:93-106)
- Host: one Windows workstation, Docker Desktop on WSL2, local RabbitMQ 4.4.0, 4 channels in every arm, ConcurrentBatches 1, batch 100, 20k messages of **512 B**, one 10 s stall with PublishBatchTimeout 5 s, 5 processes per arm. The doc says the ranges do not overlap and calls this one noisy host (experiments-2026-11-08.md:222-224).
- No other size and no other broker was run in E3.

| p | msg/s min / median / max | vs p4 | confirm p99 ms | confirm p99.9 ms range | stall duplicates (median) | recovery s |
|---|---|---|---|---|---|---|
| 4 | 5,268 / 5,436 / 5,581 | 1.00x | 0.85 | 1.10 to 1.34 | 8 | 1.46 |
| 16 | 10,510 / 10,897 / 11,330 | 2.00x | 1.21 | 1.55 to 7.30 | 16 | 0.25 |
| 32 | 13,192 / 13,324 / 13,757 | 2.45x | 1.67 | 6.44 to 15.8 | 32 | 0.12 |
| 64 | 14,511 / 15,369 / 15,851 | 2.83x | 2.43 | 8.87 to 16.9 | 64 | 0.12 |

- Source rows: experiments-2026-11-08.md:99-102. Verdict (change default 4 to 16): experiments-2026-11-08.md:105-106 and options.md:122.
- Stall retries charged are "bimodal: usually 0, with occasional jumps to 4 to 16" (experiments-2026-11-08.md:104).
- p32 is 1.22x and p64 1.41x of p16 on E3 (results-review-2026-12-02.md:91, owner decision O7).
- Not measured: E3 with the channel count varied, a remote broker, E3 at 8 KB or any other size (experiments-2026-11-08.md:106 says "re-measure").

**p16 vs p64 on a quiet Linux KVM host (end to end, real dispatcher, RabbitMQ, batch 100)** (docs/performance/experiments-2026-11-12-pr10.md:7-10, 107-120)
- Host: KVM virtual server, 2 vCPU AMD EPYC 9645, Linux 6.12, PostgreSQL and RabbitMQ on localhost in Docker. 10 rounds, median [min-max]. Linux, but not server GC (see below).

| Row (build) | 512 B msg/s | 8 KB msg/s |
|---|---|---|
| p16 per-message (base `main`) | 7,808 [7,219-8,995] | 6,080 [5,424-6,273] |
| p64 per-message (base `main`) | 11,529 [9,152-13,071] | 7,501 [5,503-8,216] |

- So p64 is 1.48x p16 at 512 B (experiments-2026-11-12-pr10.md:101-120; results-review-2026-12-02.md:91). At 8 KB p64 is about 1.23x p16 by the medians; the ranges overlap (my arithmetic: 7,501 / 6,080).
- A PR build's per-message twin gave 8,152 / 12,041 at 512 B and 5,626 / 9,617 at 8 KB for p16 / p64 (experiments-2026-11-12-pr10.md:113-115). The windowing code changed between builds, so treat it as a lead.
- The text says "a higher `PublishParallelism` gives more than C1 [BatchPublish] does" (experiments-2026-11-12-pr10.md:130-131).
- Publisher-only lane on the same host, msg/s: `raw-p16` 17,936 / 12,717 / 7,484 and `raw-p64` (base) 25,031 / 17,873 / 8,483 at 512 B / 8 KB / 51 KB (experiments-2026-11-12-pr10.md:100-103). Ranges overlap at 8 KB and 51 KB.

**Other brokers (publisher-only lane, p4/p16/p64)**
- Host: Windows 11 workstation, Ryzen 9 9900X, Docker Desktop (unmeasured-items-results-2026-11-27.md:4, 9, 64). That file calls the lanes' throughput "not usable on this host" (:312-314), so every row below is a lead only.
- Source: docs/performance/data/unmeasured-items-2026-11-27/r3-publishers.csv, column `base_msgs_median`, batch 100, per-message path unless noted. The CSV carries min and max; the table gives only medians.

| Broker / client | 512 B p4 / p16 / p64 | 8 KB p4 / p16 / p64 |
|---|---|---|
| NATS JetStream | 9,051 / 23,135 / 56,084 | 6,342 / 12,058 / 13,267 |
| AMQP 1.0 (RabbitMQ.AMQP.Client) | not measured at p4 / 23,059 / 46,332 | not measured at p4 / 12,855 / 15,239 |
| RabbitMQ.Client AMQP 0.9.1 | not measured at p4 / 18,919 / 17,692 | not measured at p4 / 7,186 / 7,620 |
| Kafka, Confluent (default linger) | not measured at p4 / 918 / 3,223 | not measured at p4 / 918 / 3,244 |
| Kafka, Dekaf | not measured at p4 / 15,286 / 44,233 | not measured at p4 / 4,099 / 7,528 |

- RabbitMQ 0.9.1 on this host does not scale from p16 to p64. The plan quotes 21,248 to 21,737 msg/s flat (measurement-plan-2026-12-02.md:253-254), but the CSV medians above are 18,919 / 17,692 with wide ranges (p64 min 5,173, max 24,182). The cause is unexplained (hypotheses H1-H5, measurement-plan-2026-12-02.md:262-271), and item A2 has not been run.
- Kafka's default rows are bound by linger: p16 at batch 100 is about 109 ms per batch (data/unmeasured-items-2026-11-27/lanes-samples.csv, `r1-a` rows). With linger 0 the same p16 gives about 17,887 msg/s at 512 B. These rows have only 3 samples per cell, and the Kafka p64 8 KB row has a spread ratio of 3.1 at 51 KB.
- Kafka and NATS stall duplicates, and confirm p99/p99.9 for any broker other than RabbitMQ 0.9.1 localhost E3: not measured.

**Duplicates after a broker stall**
- The documented bound is up to `PublishParallelism` duplicates per stall, or 2x it when the batch had a confirmed publish and charged a retry to each message still in flight (OutboxOptions.cs:20-33; options.md:122).
- GitHub-hosted runner (2 vCPU Xeon 6975P-C), run #6, batch path, 5 repetitions: p16 gave 32, 32, 32, 32, 16 duplicates (retries charged 16, 16, 16, 16, 0). p64 gave 128, 121, 128, 100, 128 (retries charged 64, 57, 64, 36, 64). Duplicates = parallelism + retries charged (decision-gates-2026-11-12.md:218-232).
- Shared 4-vCPU VM, per-message path, p16, 2 repetitions per build: `main` gave 16 and 32, `7c14bc2` gave 32 and 32 (decision-gates-2026-11-12.md:233-239; leads only). So `main` also reaches the doubled case.
- Per-message path vs batch path on the same build: not measured (plan A3; not-measured-2026-11-12.md:31).
- E2 stall, 300 s, ConcurrentBatches 1 vs 4, parallelism **4**: 21 [21-22] vs 21 [21-23] duplicates per run (experiments-2026-11-08.md:262-263). That is parallelism 4, not 16, and it is not the same mechanism as E3's short stall.

**Ordering**
- "No per-entity ordering. Batches publish concurrently and retries go to a separate lane, so two events of one aggregate can arrive in either order. Put an aggregate version in the event and let the consumer discard stale ones." (docs/guide.md:72). The fresh drain claims rows in write order, and failed messages go to a separate retry lane (options.md:130).
- With `BatchPublish`, a batch's messages share one channel and go out back to back. A closed channel interrupts up to `PublishParallelism` messages, which are republished alone and so land after later ones (options.md:61).
- Kafka: the publisher defaults to acks=all with idempotence (options.md:235, :261). Per-key order is not defended by the outbox either way. No ordering measurement exists for any broker, and no per-key ordering test result was found in the docs I read: not measured.

**ConcurrentBatches 1 / 2 / 4 / 8**
- E10 (Windows, Ryzen 9900X, localhost, real RabbitMQ, batch 100, parallelism 16 by default, 5 runs): Pooled cb1 12,103 [10,406-13,344] msg/s; Pooled cb4 40,196 [38,067-42,312]. Ranges apart. Read p50 0.76 ms vs 1.04 ms (experiments-2026-11-08.md:318-320).
- E12 (Windows, Ryzen 9900X, PostgreSQL in Docker, payload "M" = 80% 500 B, 18% 4 KB, 2% 64 KB JSON, drain msg/s, L1-U): cb1 5% failures 24,835; cb4 81,157; cb8 129,234; cb8 with 5% failures 102,300. Claim p99 about 1.05 to 1.11 ms (experiments-2026-11-10-e12.md:75-87). The doc also lists L1-U/M at cb1 as 26,727 in a different phase (line 65). Whether E12 used a real broker: not checked. cb2 is not measured anywhere I found.
- E2 (parallelism 4, 300 s RabbitMQ pause, Windows): recovery cb1 22.84 s [21.83-23.83] vs cb4 6.84 s [6.83-7.83]. xmin age and idle-in-transaction were identical (5,995 xids, 29.95 s). Producer commit p99 during the stall was 23.79 vs 54.81 ms, but the plan says not to cite it because the ranges overlap and Windows timer floors apply (experiments-2026-11-08.md:255-271; results-review-2026-12-02.md:92). The recovery gap predates `9da333c`, and the stall semantics changed after it (results-review-2026-12-02.md:92).
- Overlap with real publish at 4-8 KB or at 128 KiB on Linux: **not measured**. Plan items A12 (128 KiB, Linux), B9 and B11 (stall costs of cb above 1) have not run: measurement-plan-2026-12-02.md:6-10, 76, 101, 626-654, 656-722.
- Owner/plan wording: the default of 1 is "keep 1 and document the trade-off, or raise it after a VPS run at 1 and 4. Do not cite E2's commit p99" (changes-status-2026-12-02.md:88; results-review-2026-12-02.md:92).
- Connections: each batch holds one connection until it commits, so the pool needs >= `ConcurrentBatches` (options.md:41, 55). The helper sizes `ConcurrentBatches + 1` (the retry lane) minimum and `ConcurrentBatches + ConnectionsBesideFreshLanes` maximum (NpgsqlOutboxDataSourceExtensions.cs:32-34; guide.md:213, 460). In-flight bound per pipeline is `ConcurrentBatches x PublishParallelism`; per deployment, instances x that, and nothing caps the total (OutboxOptions.cs:62-70; options.md:43).
- Cost of more batches: open transactions per instance up to `ConcurrentBatches`, each for up to `PublishBatchTimeout` + the 30 s save during a stall. This pins vacuum database-wide (options.md:45; guide.md:219-224). A task per batch is created before it waits for a connection (options.md:49; OutboxOptions.cs:75-80). Locked rows are up to `ConcurrentBatches x BatchSize` (options.md:51).
- Without overlap, a slow or hung batch delays all later rows in that lane. With lanes, a hang costs one lane's share for up to `PublishBatchTimeout` (options.md:41).
- RabbitMQ interaction: an interrupted message's alone-republish holds back every other send from all batches until it finishes (options.md:43; OutboxOptions.cs:68-69).

**Interaction with BatchPublish and PublishBatchTimeout**
- BatchPublish at p16 is level with per-message: 8,486 vs 8,152 msg/s at 512 B, 5,960 vs 5,626 at 8 KB. At p64 and 512 B it is about 1.1x (13,728 vs 12,041), level at 8 KB (9,826 vs 9,617). Every range overlaps (experiments-2026-11-12-pr10.md:111-124). It is off by default because its gate was not met. Its cost is that a closed channel interrupts up to p messages of the batch (options.md:61-63).
- A batch with nothing confirmed that hits `PublishBatchTimeout` counts as an outage and spends no retries. A batch that had a success charges its in-flight messages (OutboxOptions.cs:111; guide.md:230-244).
- `idle_in_transaction_session_timeout` must exceed `PublishBatchTimeout` + 30 s, or the server kills healthy batches (options.md:45).
- As many hanging messages as `PublishParallelism` allows can stall the fresh lane (OutboxOptions.cs:116; guide.md:240-244). `ChargeUnavailableAfter` ends that; it is not measured (options.md:47).

**GC / host caveat**
- No run under server GC on any host. E3 ran workstation concurrent GC (results-review-2026-12-02.md:91, owner decision O6). The cloud VM note says benchmarks there cannot decide a gate.

## README draft

### Publish concurrency: `PublishParallelism` and `ConcurrentBatches`

Two settings control how much of the broker work overlaps:

- `PublishParallelism` (default **16**) is how many messages of one batch wait for broker confirmation at once.
- `ConcurrentBatches` (default **1**, allowed 1 to 16) is how many batches run at once. Each batch has its own database transaction and connection. The in-flight total is `ConcurrentBatches x PublishParallelism` per pipeline.

Both only add overlap. Neither changes delivery semantics: delivery is still at least once and there is still no per-entity ordering.

**Performance (512 B / 8 KB messages, RabbitMQ).** Numbers are medians from three different hosts. Compare within a row, not across rows.

| Setting | 512 B | 8 KB | Host and source |
|---|---|---|---|
| `PublishParallelism` 4 / 16 / 32 / 64 (msg/s) | 5,436 / 10,897 / 13,324 / 15,369 | not measured | Windows workstation, local RabbitMQ, 5 runs, E3 |
| Confirm p99 ms at p4 / 16 / 32 / 64 | 0.85 / 1.21 / 1.67 / 2.43 | not measured | same |
| Confirm p99.9 ms at p4 / 16 / 32 / 64 | 1.1-1.3 / 1.6-7.3 / 6.4-15.8 / 8.9-16.9 | not measured | same |
| p16 vs p64 end to end (msg/s) | 7,808 vs 11,529 | 6,080 vs 7,501 (ranges overlap) | Linux KVM 2 vCPU, 10 rounds, PR #10 |
| `ConcurrentBatches` 1 vs 4 (msg/s) | 12,103 vs 40,196 | not measured | Windows workstation, E10, 5 runs |

Kafka, NATS and AMQP 1.0 scale p16 to p64 differently (publisher-only, Windows workstation, leads only):

| Broker, 512 B publisher only | p4 | p16 | p64 |
|---|---|---|---|
| NATS JetStream | 9,051 | 23,135 | 56,084 |
| AMQP 1.0 | not measured | 23,059 | 46,332 |
| Dekaf (Kafka) | not measured | 15,286 | 44,233 |
| RabbitMQ AMQP 0.9.1 | not measured | 18,919 | 17,692 (flat, unexplained) |

At 8 KB the NATS and AMQP 1.0 gain from p16 to p64 is only 1.1x to 1.2x.

**Drawbacks and risks**

- **Duplicates after a broker stall grow with `PublishParallelism`.** Up to p, or 2p when the batch had already confirmed a publish and charges a retry to each in-flight message. Measured: 16 (p4: 8) in E3, 32/32/32/32/16 at p16 and 100-128 at p64 on a CI runner. Consumers must be idempotent.
- **Confirm tail latency rises with p.** p99.9 at p32 was 6.4-15.8 ms against 1.6-7.3 ms at p16 on E3.
- **Ordering.** Messages of one batch publish concurrently, and retries go through a separate lane. Per-key ordering is not preserved. Use an aggregate version in the event, or run `PublishParallelism = 1` with `ConcurrentBatches = 1` if your consumer cannot tolerate reordering. That setting is not measured.
- **More `ConcurrentBatches` means more open transactions.** Each batch holds a connection and row locks until its publishes finish. During a broker stall up to `ConcurrentBatches` transactions per instance stay open for up to `PublishBatchTimeout` + 30 s, pinning vacuum database-wide. Size the dispatch pool for `ConcurrentBatches + 1` and keep `idle_in_transaction_session_timeout` above `PublishBatchTimeout` + 30 s.
- **Nothing caps the deployment total.** `instances x ConcurrentBatches x PublishParallelism` publishes can be in flight against one broker.
- **Not measured:** these settings at 4-8 KB (the 8 KB figures above are the nearest), under server GC, on a remote broker, Kafka/NATS/AMQP 1.0 stall duplicates, `ConcurrentBatches` 2 or 8 with a real publish, per-key ordering effects, and `ConcurrentBatches` above 1 on Linux.

**When to use.** Keep the defaults for most workloads. Raise `PublishParallelism` (32 to 64) if the broker's confirm latency is the limit and your consumers tolerate more duplicates. Raise `ConcurrentBatches` to 2 or 4 if you run one instance that must drain a backlog faster and the database has room for the connections. Lower `PublishParallelism` if stall duplicates matter more than throughput.

**Opt in**

```csharp
// Publishing overlap
services.Configure<OutboxOptions>(options =>
{
    options.PublishParallelism = 32; // default 16; messages in flight per batch
    options.ConcurrentBatches = 2;   // default 1; allowed 1..16
});

// Dispatch pool sized for ConcurrentBatches + 1 (the retry lane)
var dispatch = new NpgsqlDataSourceBuilder(connectionString)
    .UseOutboxDispatchSettings(concurrentBatches: 2, OutboxDispatchConnections.Pooled);
await using var dispatchDataSource = dispatch.Build();
services.AddNpgsqlOutboxServices(dataSource, dispatchDataSource: dispatchDataSource);
```

Keep `idle_in_transaction_session_timeout` above `PublishBatchTimeout` + 30 s.

## Default recommendation

- **`PublishParallelism`: keep 16.**
  - The only size-by-size stall data is E3 at 512 B: 16 doubles p4 with duplicates of 16 and confirm p99 of 1.2 ms (experiments-2026-11-08.md:99-102).
  - p32 and p64 give 1.22x and 1.41x on E3 and about 1.48x on the Linux KVM at 512 B (results-review-2026-12-02.md:91), but p99.9 grows and duplicates double each step (experiments-2026-11-08.md:101-102; decision-gates-2026-11-12.md:218-232).
  - At 8 KB the p16-to-p64 gain is smaller and its ranges overlap (experiments-2026-11-12-pr10.md:113-115). I would not raise the default for 4-8 KB.
  - Linux and server GC are untested (results-review-2026-12-02.md:91, O6; plan A2/A3 owed). The owner has not set a decision rule (O7). If one is wanted, use the plan's example: p32 >= 1.2x p16 in both processes, p99.9 within 2x, duplicates within 2x p.
  - No code change: OutboxOptions.cs:34 stays `= 16`. Only the README and options.md:122 would change. Add the quiet-KVM 1.48x figure to options.md:122 and state that p64 is opt-in.
- **`ConcurrentBatches`: keep 1.**
  - The throughput gain is large on localhost (3.3x E10, cb1 to cb4; 3.1x E12 on a stub-or-broker drain not checked). But:
    - It is Windows-only; Linux, 4-8 KB and a remote database are not measured.
    - It multiplies open transactions, vacuum pinning, connections and locked rows.
    - B9/B11 (stall costs at cb above 1) and A12 have not run.
    - The owner's review (O8) says keep 1 and document the trade-off, or raise it after a VPS run at 1 and 4 (results-review-2026-12-02.md:92; changes-status-2026-12-02.md:88).
  - OutboxOptions.cs:72 stays `= 1`. Document `ConcurrentBatches = 2` to 4 as the opt-in for backlog drains, with the pool and `idle_in_transaction_session_timeout` requirements.
- **Not for this default decision:** BatchPublish stays off (gate not met, closed channel interrupts up to p messages, per-message vs batch duplicates not measured; OutboxOptions.cs:50).
- **Doc inconsistency found (not in my topic):** README.md:226 says `DeleteMessage` is the default, while samples/Billing.Service/Program.cs:42-43 says the library default is `MarkProcessed` "since 0.1.1". The owner's request says to make MarkProcessed default, so the README needs checking.