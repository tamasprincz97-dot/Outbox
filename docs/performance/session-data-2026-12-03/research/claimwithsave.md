## Facts

**Definition and mechanism**
- `public bool ClaimWithSave { get; set; }` is defined at Princz.Outbox/Outbox/Options/OutboxOptions.cs:100. Default is false, and the doc comment is at :91-99. It needs a store whose batches implement `IOutboxReadBatch.SaveAndReadNextAsync`, and the Npgsql stores do (OutboxOptions.cs:93).
- The interface default saves and claims nothing, so custom stores are unaffected (Princz.Outbox.Abstractions/Outbox/Storage/IOutboxStore.cs:64).
- Npgsql implementation: Princz.Outbox.Persistence.Npgsql/Outbox/Storage/NpgsqlOutboxReadBatch.cs:97. It sends outcomes, COMMIT, BEGIN, a one-row marker and the claim as one command (:90-96).
- The pipeline creates a chain object per lane slot only when the option is on (Princz.Outbox/Outbox/BackgroundService/OutboxPipeline.cs:365).
- The dispatcher uses the chained save only when all of these hold (OutboxDispatcher.cs:227-234):
  - a chain exists,
  - `count >= BatchSize` (a full batch),
  - `successful + failedCount > 0`,
  - the publisher is not unavailable,
  - the token is not cancelled.
- Otherwise it calls plain `SaveAsync` (OutboxDispatcher.cs:235-238).
- The store falls back to a plain save when the lane is not `Fresh` or the save has no outcomes (NpgsqlOutboxReadBatch.cs:101-103). So the retry lane never chains, and neither does a lane's first batch, a partial batch, or an outage (docs/performance/options.md:108).
- The save and the claim are separate for failure purposes because of the marker row.
  - A failure before the marker is a failed save: it throws and the batch is faulted (NpgsqlOutboxReadBatch.cs:130-134).
  - A failure after the marker is a failed claim: the save is reported as committed with `Next = null`, the batch is marked `Faulted`, and the lane reads as usual (:135-143, IOutboxStore.cs:57-59).
- Locks and rollback:
  - The claimed rows stay locked from the save until their own dispatch, which starts at once (options.md:110).
  - If an outage, an error or a stop comes first, the claimed batch is rolled back (OutboxOptions.cs:97-98, options.md:110).
  - When the claim finds no row, one rollback ends the empty transaction. That is one round trip where the final empty read plus its rollback cost two (options.md:110).
- `outbox.read_duration` is recorded only for batches that were read on their own (release-notes.md:578).
- Batches under `DeleteInline` carry per-row flags, and the chained next batch gets them too (NpgsqlOutboxReadBatch.cs:114-115). Other completion modes use the same claim path; no mode-specific chain measurement exists.
- It was never flagged as a default in any decision (docs/performance/decision-gates-2026-11-12.md:20: "Keep as an option, off by default"). The sample worker opts in at samples/Orders.Worker/Program.cs:91 with `ConcurrentBatches = 2`, `BatchPublish = true`, `PublishParallelism = 16`.

**C2 numbers**

All of these are one-lane or four-lane drains of 8 batches x 100 messages at 512 B, with real RabbitMQ.

*experiments-2026-11-12-pr10.md:134-154, `Outbox.Tuning --stage chain`.* The PR build, 8 samples x 20 iterations, arms interleaved in one process. The doc does not name the host here; the same doc, and options.md:112, call the 0.66 ms row "quiet host". That attribution is a read, not verified. Here "ms" means added database delay. The experiments doc and OutboxOptions.cs:95 give the resulting round trip as 0.66 ms.

| DB delay | Lanes | Chained msg/s | Unchained msg/s | Ratio per sample |
|---|---|---|---|---|
| none (localhost) | 1 | 5,856 [4,814-6,232] | 5,957 [5,596-6,593] | 0.99 [0.78-1.07], ahead 4 of 8 |
| none | 4 | 7,722 [6,916-8,412] | 7,630 [6,945-8,205] | 1.02 [0.96-1.09], ahead 5 of 8 |
| 0.5 ms (about 0.66 ms round trip) | 1 | 5,346 [4,354-5,847] | 5,017 [4,464-5,329] | 1.09 [0.82-1.16], ahead 6 of 8 |
| 0.5 ms | 4 | 6,749 [6,474-7,032] | 6,533 [6,288-7,031] | 1.03 [0.96-1.12], ahead 5 of 8 |

- Every pair of ranges overlaps (:147-148). The 1.09x is a lead only.
- A batch takes 13-15 ms there, 10 ms of it the publish; one saved round trip of 0.66 ms is 4-5% of that. The gate's 10% needs about 1.5 ms (:149-151).
- The gate was 1.10x (experiments doc :153-154; decision-gates doc :45 says "the gate asks 1.10x"). Verdict: not met.

*decision-gates-2026-11-12.md:110-125, CI runs behind `delay_proxy.py`.* The host is a shared CI runner; the exact name is not restated in the lines I read. Run #4 is a 0.757 ms round trip and run #5 is 0.774 ms, against 0.055 and 0.063 ms direct.

| | Run #4 | Run #5 |
|---|---|---|
| One lane | 3,629 vs 3,398 msg/s, median +5.4%, 8 of 10 rounds | 4,231 vs 4,109 msg/s, median +1.2%, 6 of 10 |
| Four lanes | median -4.1%, 3 of 10 | median +3.5%, 8 of 10 |

- Later runs, one lane, delayed (decision-gates :163): +1.4% (6 of 10) and +2.4% (7 of 10).
- Run #10 on `7c14bc2` (:200): -1.3% (5 of 10).
- Decision-gates :124-125 says the gate needs about 2.5 ms, a different estimate from the 1.5 ms in the experiments doc. Different baselines (about 25 ms per batch on CI against 13-15 ms on the quiet host).
- Net: gate not met in all five CI runs; the 1.09x is the best reading and it is not significant.

*Not measured.*
- A round trip of 1 ms or more (release-notes.md:578; not-measured-2026-11-12.md:38).
- `--stage chain` since the control changed from the `UnchainedStore` wrapper to the option (not-measured :40).
- Planned item A4 (1 and 2 ms with netem, 10 processes each) has a plan at docs/performance/measurement-plan-2026-12-02.md:379-410 but no result in the files I read. Its decision rule: at least 1.10x with chained ahead in 9 of 10, then recommend from 1 ms or 2 ms. Below 1.05 at 2 ms means the owner decides on removal. The default stays off.
- Size dependence: not measured. The chain stage runs 512 B x 100 only (the `--payloads` flag exists, A4's command uses 512). No 1-4 KB, 8 KB or 128 KB chained result exists. By the code, the saving is one round trip per batch regardless of payload, so the relative gain should shrink as per-batch publish and save time grows with size. At 8 KB the drain is slower per batch (the 8 KB lines in experiments-2026-11-12-pr10.md, e.g. :53-66). That is inference, not a measurement.
- Interaction with `ConcurrentBatches` is measured only as the 4-lane row above, where the gain is smaller (1.03x). Other combinations are not measured.
- The following are not measured:
  - ClaimWithSave together with CommitWithInsert, the Split layout, or each completion mode;
  - claim-failure rate;
  - lock hold time quantified.
- Behaviour is covered by tests (`OutboxChainedReadTests`, e.g. `ClaimFailingAfterTheCommit_ReportsTheSaveAsCommitted`), not by rates.
- Another number is from an unrelated harness, not a ClaimWithSave measurement: docs/performance/data/unmeasured-items-2026-11-27/appendix-micro.md:762 ran with ClaimWithSave off.

**Drawbacks and interactions (all from source or docs)**
- The next batch's rows are locked from the combined save until their own publish. Other instances skip them (SKIP LOCKED), and the rows' transaction is held through the next batch's whole publish, as in any batch. The only change is that the lock starts at the save instead of at a separate read. The next claim itself costs no extra latency, because it rides on the save.
- Latency per message is not the benefit; drain throughput is. Under a sparse load there is no effect: one-message batches bypass the option (docs/performance/results-review-2026-12-02.md:196, 216).
- Failure semantics:
  - A failed combined round trip before the marker is a failed save. The batch rolls back and its publishes are resent as in the plain path.
  - A failure after the marker leaves the save committed and `Next` null; the lane reads as usual. The batch is then marked `Faulted` (NpgsqlOutboxReadBatch.cs:138-139), which I read as discarding the connection (inference, I did not open the disposal code).
- `ConcurrentBatches`: each lane has its own chain slot (OutboxPipeline.cs:365), so lanes chain independently. Gain was smaller with four lanes in every measurement above.
- Retry lane, first batch and partial batch use plain save (see above).
- Outage or host stop with a claimed batch outstanding: the claimed batch is rolled back, so a round trip's worth of work is wasted at those moments.
- `outbox.read_duration` under-reports reads when chained (release-notes.md:578).
- Custom `IOutboxStore` implementations get no benefit unless they override `SaveAndReadNextAsync`.
- CommitWithInsert is the producer-side insert (OutboxOptions.cs:88-89 area); the two do not share code paths and no interaction is documented. Not measured.

## README draft

### Save and next claim in one round trip (`ClaimWithSave`)

While a lane drains a backlog, each full batch normally costs two database round trips: one to save outcomes and commit, one to claim the next batch. With `ClaimWithSave` the save also claims the lane's next batch (outcomes, `COMMIT`, `BEGIN`, a marker row and the claim travel as one command), so each further batch costs one round trip.

It only helps where a database round trip is a visible share of a batch. A batch of 100 x 512 B takes 13-15 ms on the quiet host, so one saved 0.66 ms round trip is about 4-5%.

| Scenario (512 B x 100 per batch) | Chained vs unchained drain rate | Source |
|---|---|---|
| Localhost, 1 lane | 0.99x [0.78-1.07] | experiments-2026-11-12-pr10.md:140 |
| Localhost, 4 lanes | 1.02x [0.96-1.09] | :141 |
| About 0.66 ms round trip, 1 lane | 1.09x [0.82-1.16], ahead 6 of 8 (lead only, ranges overlap) | :142 |
| About 0.66 ms round trip, 4 lanes | 1.03x [0.96-1.12] | :143 |
| About 0.76 ms round trip (shared CI, behind `delay_proxy.py`), 1 lane | median +1.2% to +5.4% in two runs; +1.4%, +2.4%, -1.3% in later runs | decision-gates-2026-11-12.md:120, :163, :200 |
| 1 ms or more | not measured | not-measured-2026-11-12.md:38 |
| 1-4 KB, 8 KB, 128 KB messages | not measured | none |

Drawbacks:
- The rows of the next batch stay locked from the save until their own publish. Other instances skip them.
- A claimed batch that is not dispatched (outage, error, host stop) is rolled back.
- If the claim fails after the commit, the save is still reported as committed and the lane simply reads again; nothing is lost or duplicated by this.
- If the combined command fails before the commit, the save fails as it would without the option.
- A lane's first batch, a partial batch, the retry lane and custom stores save as before.
- `outbox.read_duration` is recorded only for batches read on their own.

When to use: a backlog drained batch after batch, with a database 1.5 ms or more away (the gate arithmetic; not measured at that distance). On a local database the gain is within noise, though it did no harm in the measurements above.

Opt in (property at Princz.Outbox/Outbox/Options/OutboxOptions.cs:100):

```csharp
builder.Services.Configure<OutboxOptions>(options =>
{
    options.ClaimWithSave = true;     // save of one batch also claims the next (default false)
    options.ConcurrentBatches = 2;    // optional; each lane chains independently
});
```
(Same form as samples/Orders.Worker/Program.cs:85-91. The surrounding registration calls there are `AddOutboxServices<OutboxDbContext>(...)`, `AddOutboxProcessorBackgroundService()`.)

## Default recommendation

Keep it off.
- At 4-8 KB nothing is measured. The only data is 512 B, where the best case is a 1.09x lead with overlapping ranges, and the CI runs show +1% to +5%.
- Both gates (decision-gates-2026-11-12.md:20, experiments doc :153-154) concluded "option, off by default". The saving shrinks as the batch time grows, which larger messages make worse (inference).
- On a local database it is level; its value is only where the database is far away.
- Production Linux/server GC is not measured for this option.
- No code change to the default. If the owner later wants a recommendation, run plan item A4 (measurement-plan-2026-12-02.md:379-410) at 1 and 2 ms with `--payloads` at 4 KB and 8 KB added (that part is my suggestion; A4 as written uses 512 B).
- Documentation changes would go in docs/performance/options.md:108-112 (add 4-8 KB "not measured" row and the opt-in snippet) and the README.
- If the owner insists on a default change: it would be `public bool ClaimWithSave { get; set; } = true;` at OutboxOptions.cs:100. I do not recommend it.