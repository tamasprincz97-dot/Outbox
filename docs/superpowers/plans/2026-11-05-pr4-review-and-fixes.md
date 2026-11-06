# PR #4 Review and Fixes Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Fix the correctness and performance problems found in [PR #4](https://github.com/tamasprincz97-dot/Outbox/pull/4), bring in the worthwhile part of the local-only commits, and cut what the branch does not need.

**Architecture:** The background worker moves from fixed waves to bounded refilling lanes. Lease renewal moves to a primary-key lookup. The publisher, metrics and options fixes stay local to their files. `CommitWithInsert` joins as an opt-in writer option, off by default.

**Tech Stack:** .NET 10, Npgsql 10.0.3, RabbitMQ.Client 7.2.2, PostgreSQL 17, xUnit, Testcontainers.

**Spec:** This document's Parts 1 to 5 are the review. Part 6 is the plan. The final code is in the commit that adds this document. Mentions of `2026-11-05-pr4-fixes.patch` below refer to a first-draft patch that was not committed.

**Status, 2026-11-05:** Issues 1 to 11 are applied, uncommitted, in the `Outbox` working tree, so Tasks 0 to 8 record what was done rather than what remains. The patch is the review's first draft. The working tree also adds the requested code-style pass: throw helpers, sealing, pooled `ValueTask` and source-generated logging. Parts 3 and 5 are not applied, except the P5 and P6 documentation.

## Global Constraints

- Base all work on PR head `66d16f7`, not local `df5c8f7`. The two have diverged.
- Do not force-push `codex/performance-options`.
- Keep durable saves, persistent mandatory confirmed publishing, token-fenced outcomes and at-least-once recovery.
- `CommitWithInsert` stays off by default.
- Public `OutboxPipeline.DispatchAsync` stays finite.
- No new package dependencies.

## Review Focus

These failure modes are the most likely to hurt users. Each has a test in the task that owns the code.

1. A client dies while a one-trip save waits on a lock. The caller sees a failure, but the row can still commit (Task 7).
2. A partial batch leaves queued publish-after-commit batches behind. They must drain without waiting for a poll (Task 2).
3. One lane fails while siblings have already published. Their counts and outage signal must survive (Task 2).
4. The host stops while API requests still save. New rows must stay claimable by other instances (Task 3).
5. A publisher has no serializer configured and the row holds binary bytes. It must not be labelled as JSON (Task 4).

---

# Part 1: Verdict and evidence

**Do not merge PR #4 yet.** The core performance work is sound, and the worker needs the fixes in Part 2 first. Bring in the production half of `df5c8f7` as an opt-in. Leave the 876 KB research file out.

## What was and was not tested

| Item | Status |
|---|---|
| `66d16f7` plus the patch | Full test suite: 263 of 263 passed, including 24 new test cases |
| `66d16f7` merged with `df5c8f7` | Merges cleanly and builds. The 99 writer and performance-option test cases passed. The full suite was not run on this merge |
| Patch applied on top of the merge | Not tested together |
| New tests failing without their fixes | Observed only for the worker-stop test, which also exposed a bug in my first draft of that fix. Task steps below require checking each test against unfixed code |
| Real RabbitMQ in probes | Not used. Probes use a fake publisher. The RabbitMQ tests in the suite do use a real broker |
| Remote network, replicated broker, sustained load | Not tested |

All probes ran on one Windows host with Docker Desktop, using 3 to 5 repeats. Treat the figures as direction, not capacity.

## Measurements at `66d16f7`

| Probe | Current | Alternative |
|---|---:|---:|
| Claims for 1 message on an idle worker, `ConcurrentBatches` 1 / 2 / 4 | 2 / 4 / 8 | 1 with the fix (tested for 1 and 4) |
| Empty claims, single-message saves, 4 lanes, real PostgreSQL | 215 to 242 of about 490 | Not re-measured |
| Simulated throughput, no slow publishes | about 1,980 msg/s | about 1,975 msg/s, no change |
| Simulated throughput, 1 in 1,000 publishes slow | 1,047 msg/s | 1,766 msg/s, +69% |
| Simulated throughput, 1 in 100 publishes slow | 562 msg/s | 714 msg/s, +27% |
| Lease renewal, 1M pending rows | 57 ms, seq scan, 35,696 buffers | 0.79 ms by id, 1,399 buffers |
| Claim behind 200k retry-waiting rows | 23 ms, 9,754 buffers | 0.95 ms with none waiting |
| Empty claim, 200k retry-waiting rows | scans all 200k, 8,131 buffers | Not fixed yet |
| Store operation, dispatch data source | about 2,360 ops/s, 1,064 B | about 2,900 ops/s, 990 B, with `No Reset On Close` |

The simulated "alternative" rows used a simple refilling-lane probe, not the final `DrainAsync`. That method ramps up after its first full batch, so re-measure it in Task 8.

---

# Part 2: Issues, with reasons and fixes

Line numbers refer to `66d16f7`.

## Issue 1: Single-dispatcher mode silently loses option validation

**Where:** `ServiceCollectionExtensions.cs:114`, with the registrations at lines 32 and 133.

**Problem:** `AddOptions<OutboxOptions>().Validate(...)` registers an `IValidateOptions<OutboxOptions>` first. The later `TryAddSingleton<IValidateOptions<OutboxOptions>, OutboxOptionsValidator>()` then does nothing.

**Why it matters:** With `singleDispatcher: true`, empty `RetryIntervals` or a zero `LeaseDuration` no longer fail at startup. They fail later at runtime, when `RetryAsync` throws or the `PeriodicTimer` rejects its period.

**Fix:** Options validators are multi-registration services, so use `TryAddEnumerable`. It removes the ordering trap.

```csharp
services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<OutboxOptions>, OutboxOptionsValidator>());
```

**Test:** `SingleDispatcherRegistration_StillValidatesEveryOption`.

## Issue 2: Wave barrier stalls every lane behind the slowest batch

**Where:** `OutboxPipeline.cs:24`.

**Problem:** The type summary and `options.md` promise overlapping cycles, but `Task.WhenAll` makes them waves. No lane can claim again until the slowest batch finishes.

**Why it matters:** One message hanging until `PublishBatchTimeout` (30 s) idles the other lanes for that whole time, while work waits. The simulation shows no cost when all publishes are equal, and a 27% to 69% loss with occasional slow ones. Real brokers have occasional slow confirms, so the simulated benefit should be checked with a real one.

**Fix:** Add an internal `DrainAsync` for the worker. Public `DispatchAsync` stays as the finite wave for its existing callers and tests.

```csharp
async Task<bool> StepAsync()
{
    lock (sync)
    {
        if (stop || remaining == 0) return false;
        remaining--;
    }
    OutboxDispatchResult result;
    try { result = await RunBatchAsync(instanceId, gate, isolation, ct).ConfigureAwait(false); }
    catch (Exception ex)
    {
        lock (sync) { (errors ??= []).Add(ex); stop = true; }
        return false;
    }
    lock (sync)
    {
        total = Add(total, result);
        more |= result.Released > 0 || result.Retried > 0 || result.PublisherUnavailable;
        stop |= result.PublisherUnavailable;
    }
    return !result.PublisherUnavailable && MayHaveMore(result, settings.OutboxProcessorBatchSize, committedBatches);
}

async Task LaneAsync() { while (await StepAsync().ConfigureAwait(false)) { } }

// Lanes start only after a claim proves there is a backlog.
if (await StepAsync().ConfigureAwait(false))
{
    var lanes = new Task[settings.ConcurrentBatches];
    for (var i = 0; i < lanes.Length; i++) lanes[i] = LaneAsync();
    await Task.WhenAll(lanes).ConfigureAwait(false);
}
more |= remaining == 0 || committedBatches?.HasQueued == true;
```

**Known limits:**

- A slow first batch delays lane start-up.
- `BatchesPerDrain = 64` leaves one short barrier per 64 batches. It exists so the worker still reports progress under sustained load.
- `Outbox.Tuning` calls the public wave, so it does not measure the worker's real path until Task 8 changes it.

**Tests:** `Drain_SlowMessageDelaysOnlyItsOwnLane`, `Backlog_DrainsWithoutAnotherSignal`.

## Issue 3: One failed batch discards sibling results

**Where:** `OutboxPipeline.cs:24` and `OutboxBackgroundService.cs:78-101`.

**Problem:** `Task.WhenAll` rethrows, so `ProcessBatchAsync` never sees the results of batches that succeeded or hit an outage.

**Why it matters:** `_totalProcessedMessages` undercounts, and the `PublisherUnavailable` signal is lost. The worker then takes the generic error delay instead of the outage backoff.

**Fix:** Lanes record their outcome and the first failure stops new claims. `DrainAsync` returns `OutboxDrainResult(Result, MayHaveMore, Error)`. The worker updates its counters and outage state first, then rethrows.

```csharp
if (error is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(error);
return mayHaveMore;
```

**Scope:** Public `DispatchAsync` keeps its old `WhenAll` behaviour. The worker no longer uses it.

**Test:** `Drain_FailedLaneKeepsSiblingOutcomes`.

## Issue 4: Every partial batch triggers a wasted claim

**Where:** `OutboxBackgroundService.cs:46` and `OutboxPipeline.cs:23`.

**Problem:** The worker loops while `Acquired > 0`, and a wave always claims on every lane.

**Why it matters:** One message costs 8 claims at 4 lanes, each with its own DI scope and pooled connection. In the real-PostgreSQL run, 44% to 50% of claims were empty. Empty claims also scan any retry-waiting rows (Issue 12), so these two problems multiply.

**Fix:** A partial batch means the table had no more eligible rows at that moment.

```csharp
internal static bool MayHaveMore(in OutboxDispatchResult result, int batchSize, OutboxCommittedBatchQueue? queue) =>
    result.Acquired >= batchSize || result.Released > 0 || result.Retried > 0 || result.PublisherUnavailable || queue?.HasQueued == true;
```

**Why each condition is there:**

| Condition | Reason |
|---|---|
| `Acquired >= batchSize` | There may be more rows |
| `Released > 0` | Released rows can be claimed at once |
| `Retried > 0` | `RetryIntervals` allows a zero delay |
| `PublisherUnavailable` | The outage backoff must still run |
| `HasQueued` | Without this, queued publish-after-commit batches wait for the next poll, because one notifier signal can cover several batches |

**Why stopping is safe:** `OutboxNotifier` is level-triggered, so a commit during a drain leaves a signal that wakes the worker. Rows from other processes and expired leases already rely on the poll.

**Tests:** `OneMessageOnAnIdleWorker_CostsOneClaim`, `MayHaveMore_StopsOnlyOnAPartialCleanBatch`, `QueuedBatch_KeepsWorkerLooping`.

## Issue 5: Saves keep taking leases after the dispatcher stops

**Where:** `OutboxCommittedBatchQueue.cs:34`.

**Problem:** `_hasDispatcher` is set on first read and never cleared.

**Why it matters:** During a rolling deploy's drain, API requests still commit. Up to `CommittedBatchCapacity` batches take leases that nothing will publish. Other instances cannot claim those rows until `LeaseDuration` expires, 5 minutes by default.

**Fix:** Add a sticky stop flag, set when the worker's stop token fires.

```csharp
internal void MarkDispatcherStopped() => _dispatcherStopped = true;

// OutboxBackgroundService.ExecuteAsync
// Not disposed on exit: cancellation can finish this method before later-run callbacks, and disposing here would drop this one.
_ = stoppingToken.Register(static queue => ((OutboxCommittedBatchQueue?)queue)?.MarkDispatcherStopped(), committedBatches);
```

**A trap this avoids:** My first draft used `using var`, and the new test failed. Cancellation runs callbacks in reverse order, so the notifier wait's callback ran first and finished `ExecuteAsync` synchronously. That disposed the registration before its own callback ran. Keep the comment.

**Scope:** Batches already queued at stop still wait out their lease. Releasing them is idea P11 in Part 3.

**Test:** `WorkerStop_StopsNewSavesTakingLeases`.

## Issue 6: Binary payloads labelled as JSON

**Where:** `RabbitMqOutboxPublisher.cs:102`.

**Problem:** With no `Serializer` or `ContentType`, every row is labelled `application/json`. `AddRabbitMqOutboxSerializer()` does not wire the DI serializer into the publisher, so this is an easy mistake.

**Why it matters:** PBOXMPK/LZ4 bytes go out labelled JSON. Consumers that choose a decoder by content type then fail or dead-letter every message, and the publisher reports no error.

**Fix:** Keep the legacy JSON label for real JSON events, and stop claiming JSON for anything else. I rejected throwing when both settings are missing, because that would break the documented default and many existing call sites.

```csharp
internal static string UnconfiguredContentType(ReadOnlySpan<byte> body) =>
    body is [(byte)'{' or (byte)'[', ..] ? SystemTextJsonOutboxSerializer.ContentType : "application/octet-stream";
```

**Known limits:** This is a first-byte heuristic. A binary payload starting with `{` or `[` is still mislabelled. A top-level JSON string or number event becomes `application/octet-stream`. Setting `Serializer` remains the right answer.

**Test:** `UnconfiguredContentType_DoesNotCallBinaryJson`.

## Issue 7: Dead-letter metric never fires

**Where:** `OutboxInstrumentation.cs:67`.

**Problem:** After `OutboxProcessor` was deleted, nothing increments `MessagesFailedPermanently`. The local competition research found the same gap independently.

**Why it matters:** Dashboards and alerts on `outbox.messages_failed_permanently` stay at zero while poison messages accumulate.

**Fix:** The dispatcher knows the retry count, so it can count exhausted messages. `RetrySql` sets the dead-letter time at the same threshold.

```csharp
if (batch[i].RetryCount + 1 >= _options.RetryIntervals.Length) deadLettered++;
// ...
// ponytail: a fenced retry is not attributed to a row, so a lost claim can undercount here; have the store report it if that matters.
OutboxInstrumentation.MessagesFailedPermanently.Add(Math.Min(deadLettered, retried));
```

**Test:** `FailedPublish_CountsOnlyExhaustedMessagesAsPermanentFailures`.

## Issue 8: Latency histograms record work that never ran

**Where:** `OutboxDispatcher.cs:58` and `:164`.

**Problem:** `outbox.claim_duration` records about 0 ms on queue hits. `outbox.complete_duration` records about 0 ms when nothing was completed.

**Why it matters:** In publish-after-commit mode p50 and p95 can look healthy while real database claims are slow. These metrics exist for tuning, so false zeros defeat them.

**Fix:** Record each only when the store call ran.

**Tests:** `QueueHit_RecordsNoClaimDuration`, `NothingToComplete_RecordsNoCompleteDuration`.

## Issue 9: `UseSynchronousPayloadReads` is partly ignored and unproven

**Where:** `OutboxOptions.cs:31`, `ServiceCollectionExtensions.cs:65,118`, `NpgsqlOutboxStore.cs:21,121-131`.

**Problem:** The EF store and single-dispatcher mode ignore the option with no error, although `options.md` says it applies to the built-in Npgsql store.

**Why it matters:** Someone can benchmark it and credit results to an option that never took effect. The PR's own report says it did not show enough consistent benefit, and it can block a thread on network I/O. One test (`BothPayloadReadModes_PreserveLargeRandomPayloads`) covered it through the constructor, and it now covers the async path only.

**Fix:** Delete the option, the constructor overload, the `synchronousReads` branch and the `Outbox.Tuning` setting. Deleting removes the bug and the thread-blocking risk together. This is not in the patch.

## Issue 10: Lease renewal cost grows with the backlog

**Where:** `NpgsqlOutboxStore.cs:77-81` and `OutboxDispatcher.cs:66,241`.

**Problem:** `RenewSql` filters on `locked_by`, which has no index. With 1M pending rows it ran a sequential scan.

**Why it matters:** The cost grows just as the system falls behind, and the table also holds up to 7 days of processed history. The measurement took 57 ms with cold pages against 0.79 ms by id. Renewal runs for every active batch, every third of the lease.

**Why not an index on `locked_by`:** It adds index writes on every claim and complete. The dispatcher already holds the ids, so no index is needed.

**Fix:** Add an overload. The default forwards to the token version, so custom stores keep working.

```csharp
ValueTask<int> RenewAsync(ReadOnlyMemory<Guid> messageIds, string claimToken, TimeSpan leaseDuration, CancellationToken ct = default)
    => RenewAsync(claimToken, leaseDuration, ct);
```

```sql
UPDATE outbox.outbox_messages SET leased_until = clock_timestamp() + $3
WHERE id = ANY($1) AND locked_by = $2 AND processed_on_utc IS NULL AND failed_permanently_on_utc IS NULL
  AND leased_until > clock_timestamp()
```

**Scope:** `CommandPoolOutboxStore` still needs its own override (Task 5). `NpgsqlSingleDispatcherOutboxStore` correctly keeps the default, because its renewal is a session ping.

**Tests:** `RenewByIds_ExtendsOnlyTheNamedRowsThatTheTokenOwns`, `AgedClaim_RenewsWithTheBatchIds`.

## Issue 11: Exception text built and never read

**Where:** `OutboxDispatcher.cs:217,221`.

**Problem:** `ex.ToString()` runs for `Interrupted` and `Outage`, but `Error` is only read for `Failed` and reachable `Unavailable`.

**Why it matters:** During an outage, each message in each batch builds a stack-trace string that is thrown away. Exceptions are already slow, and this adds allocation just when the process is under stress. It is a small win, since the outage path has backoff.

**Fix:** Store `null` for those two states.

## Issue 12: Retry-waiting rows are scanned on every claim

**Where:** `ClaimSql`, `NpgsqlOutboxStore.cs:49-63`, and the `IX_outbox_messages_pending` index.

**Problem:** The index covers all unprocessed rows, ordered by `occurred_on_utc, id`. Rows waiting for `next_retry_at` sit at its head and are filtered one at a time.

**Why it matters:** This is the main risk during partial failures. 200k waiting rows made a claim 24 times slower, and an empty claim still scanned all of them. Each poll pays that cost.

**Fix:** This is idea P3 in Part 3. It needs a schema change and has not been tested, so it is not in the patch.

---

# Part 3: Performance improvements

Ordered by expected value for effort. "Measured" means I ran it. "Hypothesis" means I did not.

| ID | Idea | Status |
|---|---|---|
| P1 | Refilling lanes and stopping on partial batches | Measured in simulation, patch ready |
| P2 | Renew by id | Measured, patch ready |
| P3 | Separate retry-waiting rows from the claim path | Hypothesis |
| P4 | `CommitWithInsert` | Measured, see Part 4 |
| P5 | State publish-after-commit's real scope | Measured |
| P6 | `No Reset On Close` on the dispatch source | Measured |
| P7 | Raise publish parallelism safely | PR's own data |
| P8 | Retest pools under Server GC | Hypothesis |
| P9 | Complete batch N and claim N+1 in one trip | Correctness probe only, per the PR's docs |
| P10 | Transfer the producer buffer instead of copying | Hypothesis |
| P11 | Release queued leases on shutdown | Hypothesis |
| P12 | LZ4 size threshold | PR's own data |

**P3: Separate retry-waiting rows.** Reason: claim cost should depend on eligible rows, not on how many rows are parked. Use one partial index for rows with no retry pending and one on `next_retry_at`:

```sql
CREATE INDEX CONCURRENTLY "IX_outbox_messages_ready" ON outbox.outbox_messages (occurred_on_utc, id)
  WHERE processed_on_utc IS NULL AND failed_permanently_on_utc IS NULL AND next_retry_at IS NULL;
CREATE INDEX CONCURRENTLY "IX_outbox_messages_retry_due" ON outbox.outbox_messages (next_retry_at, id)
  WHERE processed_on_utc IS NULL AND failed_permanently_on_utc IS NULL AND next_retry_at IS NOT NULL;
```

The claim then takes up to `$3` rows from each index with `FOR UPDATE SKIP LOCKED`, and keeps the oldest `$3`. Run it against the 200k case first. Check WAL cost, because rows move between indexes on retry, and check starvation under a full ready backlog. `CREATE INDEX CONCURRENTLY` must run outside transaction-wrapped migrations. Single-dispatcher `ReadSql` needs the same shape.

**P5: State publish-after-commit's real scope.** Reason: with 16 producers saving single messages and `CommittedBatchCapacity = 8`, only about 6% of messages used the queue at 1 lane and about 13% at 4 lanes. The rest fell back to polling. Complete calls rose 2.5 times (about 275 against 105), and throughput did not improve (4,344 to 4,444 msg/s against 4,011 to 5,364). The PR's win is on 100-message transactions. The new `PrinczDispatcher-p64-aftercommit` row is serial and calls the dispatcher directly, so its 1.78 ms is a best case. Add this to `options.md`. Coalescing queued batches would need a new token model, so measure demand first.

**P6: `No Reset On Close`.** Reason: about 23% more operations per second and 7% less allocation on a dispatch-only source, because Npgsql skips the state reset on each pool return. At batch 100 the saved 80 µs or so is small next to commit time. Document it only for a dedicated dispatch source, since state set by other code on a shared source would leak. The store itself uses only `SET LOCAL`.

**P7: Raise publish parallelism safely.** Reason: the PR measured 1.67 times the throughput from 4 to 32, and the default stays at 4 because a stall charges retries to everything in flight. The research's stall-aware charging idea (charge a timed-out message only if a publish started after it was confirmed) removes that reason. Needs an outage time limit.

**P8: Retest pools under Server GC.** Reason: the PR's measurements use workstation GC, while ASP.NET hosts usually use Server GC, which changes allocation budgets. Payloads of 85 KB or more use LOH arrays, so a pool drop becomes gen2 work (Kokosa rules 15, 18 and 23). The PR's retention of 256 arrays per partition cut four-batch store allocation about 98.4%. Document it as a knob for large payloads, with its memory cost.

**P9: Complete and claim together.** Reason: it reduces healthy polled round trips from 2N to N+1 under backlog. Risks recorded in the PR's docs: a read failure rolls back the completion, and a stop can strand a prefetched lease.

**P10: Transfer the producer buffer.** Reason: `CopyBatch` rents and copies every payload, while DotNext's `DetachBuffer` can transfer ownership. It needs one explicit owner, because `OutboxMessageBatch.Dispose` returns each descriptor's array and shared slices would double-return.

**P11: Release queued leases on shutdown.** Reason: it reduces recovery from up to 5 minutes to immediate for batches queued at stop. Bounded by `CommittedBatchCapacity`. It must never release work a publisher still holds.

**P12: LZ4 size threshold.** Reason: on high-entropy data the PR measured plain MessagePack at 3,207 msg/s against 2,438 with LZ4. The header already marks plain and compressed rows, so a size or savings rule fits without a format change.

**Rejected:**

| Idea | Reason |
|---|---|
| Fillfactor 80 | HOT only rose from 1.6% to 14.9%, and WAL per message was noisy (1,546 to 2,162 B against about 1,797 B). A claim rewrites most rows on a page, and completion cannot be HOT because `processed_on_utc` is in an index predicate |
| Sealing the 10 unsealed classes | They are mostly public or EF types, not hot |
| Replacing pipeline LINQ | It runs once per wave |
| Replacing the publisher's `lock` | Far cheaper than a broker confirm. Not measured |
| Moving provider checks out of `CreateUnitOfWork` | Nanoseconds against milliseconds of database work, by reasoning rather than measurement |
| Reducing `CreateCommitBatch` allocation | About 1.6 KB of short-lived gen0 per save against a 1.3 ms operation (Kokosa rule 6: measure first) |

---

# Part 4: Local-only commits

Local `codex/performance-options` is at `df5c8f7`. It split off at `8b9207c`, adds `39440d8` and `df5c8f7`, and lacks the PR's `1c78870`, `eaf74a3` and `66d16f7`.

| Part | Decision | Reason |
|---|---|---|
| `CommitWithInsert` and its tests | **Take, opt-in, with the changes below** | About 40 production lines for 20% more single-message throughput |
| Comparison rows in `Outbox.Comparisons` | **Take** | They measure code the branch already has |
| `competition-rows-2026-11-04.md` | **Take, with a note** | Measured results. They predate `1c78870` to `66d16f7`, so re-run them |
| `competition-research-2026-11-04.md` | **Leave out; fold open items into `remaining-ideas.md`** | Unbuilt estimates, and partly stale. It would be a third backlog beside `remaining-ideas.md` and `next-ideas` |
| `competition-research-full-2026-11-04.md` | **Leave out** | See below |

**Why the full research file stays out:** it is 876,063 bytes and 5,635 lines of generated research log. It holds no credential-like strings by keyword search, but it does contain local paths from the author's machine, despite its header saying local paths were changed. It also records third-party article findings. Keep it under the git-ignored `artifacts/` folder.

## `CommitWithInsert` measurements

I ran these on the merged tree, 5 randomized repeats, 512 B payload, `fsync` and `synchronous_commit` on. Medians:

| Writer | Case | Two trips p50 | One trip p50 | Two trips tx/s | One trip tx/s |
|---|---|---:|---:|---:|---:|
| Compatibility | batch 1 | 1.466 ms | 1.170 ms | 668 | 824 |
| Compatibility | batch 1 + business insert | 1.813 ms | 1.488 ms | 545 | 643 |
| Compatibility | same, 16 producers | 3.223 ms | 2.607 ms | 5,010 | 6,065 |
| Compatibility | batch 100 | 3.578 ms | 3.343 ms | 261 | 285 |
| Prepared | batch 1 | 1.467 ms | 1.182 ms | 678 | 835 |
| Prepared | batch 100 | 3.635 ms | 3.451 ms | 252 | 281 |
| Array | batch 1 | 1.608 ms | 1.300 ms | 607 | 762 |
| Array | batch 100 | 3.633 ms | 3.374 ms | 258 | 282 |
| PublishAfterCommit | batch 1 | 1.636 ms | 1.348 ms | 598 | 717 |

This agrees with your 0.28 ms figure. The saving is one network round trip, so it should grow on a real network, but I did not test that. Allocation fell slightly for Compatibility and Prepared. It rose about 1.6 KB per save for Array and about 2.2 KB for PublishAfterCommit, which is short-lived.

## The risk is real and wider than documented

I killed a client process while its save waited on a table lock, then released the lock, with connections warm:

| Writer | Two trips | One trip |
|---|---:|---:|
| Compatibility | 0 rows in 6 of 6 runs | **1 row in 6 of 6 runs** |
| Prepared | 0 rows in 6 of 6 runs | **1 row in 6 of 6 runs** |
| Array | 0 rows in 6 of 6 runs | **1 row in 6 of 6 runs** |

The server has already received `COMMIT` when it blocks on the insert, so it commits after the client is gone. No message is lost and the save stays atomic. But a caller that retries a failed request can now repeat its **business writes** as well as its message, and the exposure lasts as long as the lock wait rather than only the commit. This is why it must stay opt-in.

## Required changes before taking it

1. **Correct the docs.** `options.md` and the `CommitWithInsert` summary describe only "the client gives up and its cancel request also fails". A process crash, host loss or network failure needs no cancel attempt. Suggested text:

   > The ambiguous window now covers the insert as well as the commit. If the client process dies, loses its connection, or gives up without a successful cancel while the insert waits on a lock, the transaction can still commit after the caller stopped waiting. The save stays atomic and nothing is lost. A caller that retries can repeat its business writes and message, so use this only where retries are idempotent.

2. **Fix `OneTrip_TokenCancelledDuringBlockedInsert_SavesNothing` for `v1-onetrip` and `v2-onetrip`.** On a cold connection `batch.PrepareAsync` blocks first, because parsing an `INSERT` needs a conflicting table lock. `COMMIT` is never sent, so the test does not exercise the one-trip batch for those writers. Evidence: with cold connections, Compatibility and Prepared gave 0 rows after client death, and with warm ones 1 row. Save one message on a `Maximum Pool Size=1` source before taking the lock.

3. **Delete the dead condition.** In `NpgsqlOutboxUnitOfWorkV2`, `|| useBinaryCopy` can never matter, because the provider never sets `CommitWithInsert` on the COPY path.

4. **Add a note to `competition-rows-2026-11-04.md` and the README.** The 0.95x batch-1 result is serial and calls the dispatcher directly. Under concurrent producers, the queue took only 6% to 13% of messages (P5).

**How to land it:** a plain push of the local branch would be rejected because it has diverged. Do not force-push. Task 7 has the commands.

---

# Part 5: Ponytail cuts

Over-engineering only. These are suggestions, and none is in the patch.

```text
Princz.Outbox/Outbox/Repository/*:L1-423: delete: IOutboxRepository and two implementations have no production caller since OutboxProcessor went. Move BringYourOwnDbContextTests to IOutboxStore and drop MemoryOutboxRepository from OperationComparisons.
OutboxOptions.cs:31, NpgsqlOutboxStore.cs:21,121-131: delete: UseSynchronousPayloadReads (Issue 9).
benchmarks/Outbox.StreamingComparison/*:L1-783: delete: rejected prototype; results are in docs.
benchmarks/Outbox.Tuning/RowLock*.cs:L1-385: delete: pilot not adopted. Keep on a branch.
benchmarks/Outbox.Serialization.WriterReuse/*:L1-261: delete: decision shipped; regression tests cover it.
benchmarks/Outbox.DispatchComparison/*:L1-561: delete: no consistent speed win. Outbox.Tuning compiles NativePrepareStore.cs from here, so move or drop that file too.
docs/performance/next-ideas-2026-11-04.md:L1-168: shrink: merge open items into remaining-ideas.md.
SystemTextJsonOutboxSerializer.cs:55-63: shrink: nothing visible disposes the pooled writer, so drop the ObjectDisposedException catch.
OutboxDispatcher.cs:23-24: yagni: compatibility constructor while nothing is published. Delete unless a compiled caller exists; OutboxRegistrationCompatibilityTests must change too.
OutboxPipeline.cs:19,35-36: delete: duplicate option checks, once Issue 1 is fixed. Check direct-construction callers first.
```

net: about -2,500 lines possible, none of it delivery logic. Removing benchmarks is your call, since they are evidence for published numbers.

---

# Part 6: Implementation plan

Run tests with:

```bash
dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release --filter "FullyQualifiedName~<name>"
```

The suite needs Docker. Tasks 1 to 6 are in the patch and split it by concern, so a reviewer can reject one and approve its neighbour. `Princz.Outbox.Test/TestCases/OutboxDrainAndMetricsTests.cs` in the patch holds their tests, and it is the source for each test named below.

## File Structure

- Modify: `OutboxPipeline.cs` (drain), `OutboxBackgroundService.cs` (worker loop), `OutboxCommittedBatchQueue.cs` (`HasQueued`, stop flag), `OutboxDispatcher.cs` (metrics, renewal, error text), `RabbitMqOutboxPublisher.cs`, `ServiceCollectionExtensions.cs`, `IOutboxStore.cs`, `NpgsqlOutboxStore.cs`, `CommandPoolOutboxStore.cs`
- Create: `Princz.Outbox.Test/TestCases/OutboxDrainAndMetricsTests.cs`

### Task 0: Create the working branch

- [ ] **Step 1: Create a worktree from PR head**

```bash
git worktree add -b review/pr4-fixes ../Outbox-pr4-fixes 66d16f7
```

- [ ] **Step 2: Check the patch applies**

```bash
git -C ../Outbox-pr4-fixes apply --check --ignore-whitespace docs/superpowers/plans/2026-11-05-pr4-fixes.patch
```

The patch path is relative to the new worktree only if the file exists there, so copy the two plan files in first. Expected: no output.

### Task 1: Validator registration (Issue 1)

**Files:** Modify `ServiceCollectionExtensions.cs:32,133`. Test `OutboxDrainAndMetricsTests.cs`.

- [ ] **Step 1: Add `SingleDispatcherRegistration_StillValidatesEveryOption`**. Asserts `OptionsValidationException` naming `RetryIntervals` when `RetryIntervals = []` and `singleDispatcher: true`.
- [ ] **Step 2: Run it.** Expected: FAIL, nothing is thrown.
- [ ] **Step 3: Replace both `TryAddSingleton` calls with `TryAddEnumerable`.**
- [ ] **Step 4: Run it.** Expected: PASS.
- [ ] **Step 5: Commit** `fix: register options validator alongside other validators`.

### Task 2: Worker drain (Issues 2, 3, 4)

**Files:** Modify `OutboxPipeline.cs`, `OutboxBackgroundService.cs`, `OutboxCommittedBatchQueue.cs`.

**Interfaces:**
- Produces: `internal readonly record struct OutboxDrainResult(OutboxDispatchResult Result, bool MayHaveMore, Exception? Error)`
- Produces: `internal Task<OutboxDrainResult> OutboxPipeline.DrainAsync(string instanceId, CancellationToken ct)`
- Produces: `internal static bool OutboxPipeline.MayHaveMore(in OutboxDispatchResult result, int batchSize, OutboxCommittedBatchQueue? queue)`
- Produces: `internal bool OutboxCommittedBatchQueue.HasQueued`
- Changes: `OutboxPipeline` and `OutboxBackgroundService` constructors gain a trailing `OutboxCommittedBatchQueue? committedBatches = null`

- [ ] **Step 1: Add the tests** `OneMessageOnAnIdleWorker_CostsOneClaim`, `Backlog_DrainsWithoutAnotherSignal`, `Drain_SlowMessageDelaysOnlyItsOwnLane`, `Drain_FailedLaneKeepsSiblingOutcomes`, `QueuedBatch_KeepsWorkerLooping`, `MayHaveMore_StopsOnlyOnAPartialCleanBatch`.
- [ ] **Step 2: Add a publish-after-commit worker test to `OutboxPerformanceOptionsTests`, `QueuedBatches_DrainWithoutWaitingForThePoll`.** Save 3 messages with `OutboxProcessorFrequencySeconds = 3600` before the worker starts, then assert all 3 complete within 5 s. This one is not in the patch.
- [ ] **Step 3: Run them.** Expected: FAIL, or a compile error until the signatures exist. Stub `DrainAsync` over the old wave to see the behaviour tests fail.
- [ ] **Step 4: Apply the `OutboxPipeline.cs`, worker and `HasQueued` hunks from the patch.**
- [ ] **Step 5: Run the tests plus `OutboxWorkerRegressionTests`.** Expected: PASS.
- [ ] **Step 6: Commit** `perf: drain with refilling lanes and stop on partial batches`.

### Task 3: Stop leasing on worker stop (Issue 5)

**Interfaces:** Produces `internal void OutboxCommittedBatchQueue.MarkDispatcherStopped()`.

- [ ] **Step 1: Add `WorkerStop_StopsNewSavesTakingLeases`.** Asserts `TryReserve(1, 1)` is null after `StopAsync`.
- [ ] **Step 2: Run it.** Expected: FAIL.
- [ ] **Step 3: Apply the hunk, keeping the undisposed registration and its comment.**
- [ ] **Step 4: Run it.** Expected: PASS.
- [ ] **Step 5: Add the shutdown line to `options.md`, then commit** `fix: stop taking publish-after-commit leases once the worker stops`.

### Task 4: Content type (Issue 6)

**Interfaces:** Produces `internal static string RabbitMqOutboxPublisher.UnconfiguredContentType(ReadOnlySpan<byte> body)`.

- [ ] **Step 1: Add the `UnconfiguredContentType_DoesNotCallBinaryJson` theory.** Cases: `{"a":1}` and `[1]` give `application/json`. `PBOXMPK\0` and empty give `application/octet-stream`.
- [ ] **Step 2: Run it, apply the hunk, run it plus `RabbitMqOutboxPublisherTests`.** Expected: PASS.
- [ ] **Step 3: Update the sentence in `options.md`, then commit** `fix: stop labelling non-JSON payloads as JSON`.

### Task 5: Renew by id (Issue 10)

**Interfaces:** Produces the `IOutboxStore.RenewAsync(ReadOnlyMemory<Guid>, string, TimeSpan, CancellationToken)` default method.

- [ ] **Step 1: Add `RenewByIds_ExtendsOnlyTheNamedRowsThatTheTokenOwns` and `AgedClaim_RenewsWithTheBatchIds`.**
- [ ] **Step 2: Run them.** Expected: compile error, then FAIL.
- [ ] **Step 3: Apply the store and dispatcher hunks.** Dispose `_renewById` in both dispose paths.
- [ ] **Step 4: Override the overload in `CommandPoolOutboxStore`.** Not in the patch. Without it, that store keeps the token scan.
- [ ] **Step 5: Run `OutboxStoreContractTests`, `OutboxDispatcherContractTests` and the CommandPool suite.** Expected: PASS. Note that the CommandPool suite needs the private pinned package.
- [ ] **Step 6: Commit** `perf: renew leases by primary key`.

### Task 6: Metrics and error text (Issues 7, 8, 11)

- [ ] **Step 1: Add `FailedPublish_CountsOnlyExhaustedMessagesAsPermanentFailures`, `QueueHit_RecordsNoClaimDuration` and `NothingToComplete_RecordsNoCompleteDuration`.**
- [ ] **Step 2: Run them.** Expected: FAIL.
- [ ] **Step 3: Apply the dispatcher hunks.**
- [ ] **Step 4: Run them plus `OutboxDispatcherAllocationTests`.** Expected: PASS.
- [ ] **Step 5: Commit** `fix: report dead letters and record only real store durations`.

### Task 7: Bring in `CommitWithInsert`

**Files:** The production, test and benchmark files from `df5c8f7`, `docs/performance/options.md`, `docs/performance/competition-rows-2026-11-04.md`.

- [ ] **Step 1: Apply the commit without committing**

```bash
git cherry-pick -n df5c8f7
```

Expected: a conflict on `competition-research-2026-11-04.md`, which does not exist on this base. This exact command was not run; only the merge was. Remove that file from the result:

```bash
git rm -f --cached docs/performance/competition-research-2026-11-04.md
```

- [ ] **Step 2: Change the `OneTrip_TokenCancelledDuringBlockedInsert_SavesNothing` test** to use `;Maximum Pool Size=1` and save one message before taking the lock. Assert exactly 1 row afterwards, not none.
- [ ] **Step 3: Delete `|| useBinaryCopy`** from the commit condition in `NpgsqlOutboxUnitOfWorkV2`.
- [ ] **Step 4: Replace the `options.md` risk paragraph and option summary** with the text in Part 4.
- [ ] **Step 5: In `competition-rows-2026-11-04.md`, remove the research links** and add the base-commit note and the concurrency note.
- [ ] **Step 6: Run `OutboxWriterPerformanceContractTests` and `OutboxPerformanceOptionsTests`.** Expected: PASS.
- [ ] **Step 7: Build `benchmarks/Outbox.Comparisons`.** Expected: succeeds.
- [ ] **Step 8: Commit** `feat: add opt-in CommitWithInsert and publish-after-commit comparison rows`.

### Task 8: Remove the unproven option and verify the whole branch

- [ ] **Step 1: Delete `UseSynchronousPayloadReads`** per Issue 9, including `o.UseSynchronousPayloadReads = config.SyncRead` at `benchmarks/Outbox.Tuning/Program.cs:314` and its `SyncRead` case.
- [ ] **Step 2: Change `Outbox.Tuning` line 360** to measure `DrainAsync` for `ConcurrentBatches > 1`. Otherwise the harness keeps measuring a path the worker no longer uses.
- [ ] **Step 3: Update `options.md`:** "overlapping batch dispatch", drain behaviour, publish-after-commit scope (P5).
- [ ] **Step 4: Run the full suite.** Expected: all pass. Task 7 tests were not run together with the patch, so this is the first run of the combination.
- [ ] **Step 5: Re-run the tuning comparison** with real RabbitMQ and compare wave against drain. Accept only if the drain is no worse with even publishes.
- [ ] **Step 6: Commit** `refactor: remove synchronous payload reads and measure the worker's drain`.

Parts 3 and 5 are not tasks. P3 needs its own plan, because it changes the schema. The Part 5 deletions are your decision.

## Self-review notes

- **Coverage:** Issues 1 to 8, 10 and 11 map to Tasks 1 to 6. Issue 9 maps to Task 8. Issue 12 is deliberately deferred to P3.
- **Proportion:** This is longer than a normal plan, because you asked for each issue's fix and reasoning. The full code is in the patch rather than repeated here.
