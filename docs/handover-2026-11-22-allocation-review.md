# Handover 2026-11-22: review of 8c20985, the EF concurrency fix and the new perf ideas

Branch `feat/masstransit-wolverine-interop`. This session reviewed the allocation commit `8c20985` ("perf: reduce Outbox allocations and streamline error paths"), reverted what did not hold up, fixed a pre-existing EF interceptor bug it found, and ran a search for new performance ideas. Everything is in one commit after `8c20985`. A reviewer should check the points in section 5.

## 1. Review of 8c20985

A review workflow ran six lenses (async correctness, allocation claims, benchmark hygiene, behaviour and delivery guarantees, docs, package boundaries), each finding checked by an adversarial verifier. The disputed changes were then measured with two new micro classes (section 3).

### Reverted

- **Wolverine wait through ValueTaskSupplement `ValueTaskEx.WhenAny`.** Measured worse (N23): 312 B per pending send against 104 B for `send.AsTask().WaitAsync(ct)`, and about 3.8 times slower. Wolverine's send is Task-backed, so `AsTask()` allocates nothing. `WolverineOutboxPublisher.PublishAsync` is back on `WaitAsync`, with a direct await when the send already completed or the token cannot be canceled, and an `OnlyOnFaulted` continuation that observes a send that faults after the wait was canceled. The ValueTaskSupplement reference is removed from the Wolverine project; the benchmark project keeps it for the N23 `WhenAny` arm only.
- **ObjectPool for the EF interceptor's `SaveAttempt`, and `StructLayout.Auto`.** Unmeasured; it saved about 250 B per `SaveChanges` but made every exit path keep a release-before-return invariant. `OutboxSaveChangesInterceptor.cs` is back at `8c20985^` plus the fix in section 2.
- **Throw-helper edits inside measured micro arms** (`Benchmarks/Micro/{Id,Layout,NewIdea,Persistence,Validation}Benchmarks.cs`) and in e15. They changed the code the recorded verdicts were measured on and would trigger the micro CI for no new measurement.
- **Rewritten throw methods** in `OutboxMessageIds`, `OutboxThrowHelper`, and the helper-wrapping-a-helper in `MessagePackOutboxSerializer` (plain `throw new InvalidDataException` / `NotSupportedException` restored).

### Changed

- **Trace-parent hand-off to Wolverine is fail-closed.** `WolverineOutboxPublisher` sets a thread-static `(Guid Id, string? Parent)` around `SendRawMessageAsync`; `WolverineOutboxGuard.RestoreStoredParent.ApplyCorrelation` applies the parent only when the envelope id matches, otherwise it clears `ParentId`. Wolverine 6.59.1 runs `Configure` and the metadata rules synchronously before its first await, so the match always holds today; a future version that runs them elsewhere sends no parent instead of another message's.
- **`OutboxErrorText.ForStorage`** uses `IndexOfAnyInRange('\uD800', '\uDFFF')` instead of a hand-built 2048-character `SearchValues`.

### Kept from 8c20985

- Kafka (Confluent) keeps a second payload array of 16 KiB or less beside the last one (N24: two alternating lengths go from 1,335,296 B to 0 per 1,024 messages; fixed, rotating and jittered lengths gain nothing).
- The pooled Wolverine send metadata, the MessagePack try/finally, the `ForStorage` rewrite (covered by the test in `OutboxIntegrationBundleTests.cs`), ThrowHelper conversions on cold paths, and the LoggerMessage for the wire-format startup log.

### Rejected in review

- Thread-static Wolverine id and correlation id instead of the pool: gain below measurement, and the envelope id is the dedup key, so it should not ride on that hand-off.
- A lower Kafka `MaxKeptPayload`: no stream in N24 benefits.

## 2. Fixed: EF interceptor stuck after a concurrency exception

**Bug (pre-existing).** EF reports a `DbUpdateConcurrencyException` through `ISaveChangesInterceptor.ThrowingConcurrencyException` and never calls `SaveChangesFailed`. The interceptor's attempt stayed open: the next save on that context threw "An outbox SaveChanges operation is already in progress on this context.", and the ambient messages it had claimed could never be claimed by another context, so a discarded context lost them.

**Fix** (`Princz.Outbox.Persistence.EFCore/EFCore/OutboxSaveChangesInterceptor.cs`):

- `ThrowingConcurrencyException` and its async twin call `FaultSave` unless an earlier interceptor already suppressed the exception. `FaultSave` marks the attempt `Faulted` and releases its ambient claims at once.
- The outbox entities stay tracked until that context's next save, which detaches them and clears the attempt before building a new one. Context-bound entries were never removed, so the retry saves them.
- If an interceptor registered after ours suppresses the exception, the save finishes and `FinishSave(succeeded: true)` re-claims each released node before completing it. A context that claimed a node in that window would write it a second time with the same id (at-least-once holds); this is marked with a `ponytail:` comment. Correction (2026-11-22): wrong, the id is the primary key, so the second insert waits on the first transaction's row (55P03 under a lock timeout) or fails with 23505. Replaced by Task A1 of `docs/superpowers/plans/2026-11-22-review-fixes-and-perf-backlog.md`: the attempt now ends on EF's `DbContext.SaveChangesFailed` event, and the outbox entities are detached at once.
- Detaching at the throw was rejected: EF is still inside its update pipeline, and a later suppression would leave EF accepting changes on detached entries.

**Tests** (`OutboxInterceptorLifecycleTests`): `AmbientMessage_ConcurrencyFailureThenRetryOnSameContext_IsWrittenOnce`, `AmbientMessage_SyncConcurrencyFailure_ReleasesItForAnotherContext`, `ContextBoundMessage_ConcurrencyFailureThenRetry_IsWrittenOnce` (all three failed before the fix) and `AmbientMessage_ConcurrencyFailureSuppressedByLaterInterceptor_IsWrittenOnce`. The concurrency failure is a `Remove` of a product that does not exist, so the DELETE affects 0 rows.

## 3. Benchmarks added

- `Princz.Outbox.Benchmark/Benchmarks/Micro/AllocationPassBenchmarks.cs`
  - `N23_WolverineSendWait`: Control (`AsTask().WaitAsync`), `WhenAny` (the 8c20985 design), `NoToken`.
  - `N24_KafkaPayloadReuse`: Control (keep the last array) against Alternate (also keep one earlier array of 16 KiB or less), over the streams Fixed, Alternating, Rotating and Jitter.
- Both are in `ITEMS` of `benchmarks/Outbox.Micro/micro.py`.
- The figures above come from single in-process smoke runs on a busy workstation. Allocations are exact; times are leads only.

## 4. New performance ideas

`docs/performance/ideas-review-2026-11-22.md` is the full report. Six finders (dispatch, Npgsql, EF, RabbitMQ, Kafka and NATS, interop and codecs) read the code and the measured history; each idea then went to a skeptic told to refute it. 6 of 17 survived. None is implemented or measured:

1. Confluent Kafka: default `linger.ms` to 0 when the caller sets no linger (lock-hold time per batch; rows exist already).
2. One hung publish holds the whole drain open with `ConcurrentBatches` above 1; `options.md:41` overstates the guarantee.
3. Split-layout COPY writer: 5 round trips per commit can become 3.
4. AMQP 1.0 publisher: interlocked send counting instead of an `AsyncReaderWriterLock` read lock (the N17 change, already approved for 0.9.1).
5. NATS: a struct PubAck parser, about 80 to 90 B fewer per message.
6. MassTransit: create the trace-parent Activity only when MassTransit's source has listeners, about 328 B per traced message.

The report also lists the 11 refuted ideas with reasons, so they are not proposed again.

## 5. Verification and what was not done

- Build: solution, `Princz.Outbox.Benchmark` and e15 with 0 errors.
- Tests: 1353 of 1353 passed on the default (SingleTable) layout, Release, after all changes.
- Not run: the suite with `OUTBOX_TEST_LAYOUT=Split`; the harnesses Comparisons, Tuning, Gates, ProducerComparison, e12, e17 (not rebuilt either, since no member they use changed); quiet-host or CI timing for N23 and N24 (`[benchmark-micro]`); the e15 dispatch rerun.
- Points for a reviewer:
  - The lazy detach in section 2: a user who inspects `ChangeTracker` between the concurrency exception and the retry still sees the outbox entities as Added. Other failure paths detach immediately.
  - The suppression window in section 2 (duplicate write with the same id).
  - Whether the `WaitAsync` fault-observing continuation in `WolverineOutboxPublisher` is needed, given Wolverine's own handling.
