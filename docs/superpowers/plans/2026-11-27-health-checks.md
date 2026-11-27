# Health checks (G2) Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Kubernetes can probe a host that runs the outbox: liveness fails when the dispatcher has stalled, readiness fails during a long broker outage, and a backlog shows as `Degraded`.

**Architecture:** The core gets a public read-only snapshot, `OutboxDispatchState`, a singleton that the fresh lane writes to: when the worker started, when the last fresh batch ended, and when the current outage began. It also reads the cached oldest-pending age. A new package, `Princz.Outbox.Diagnostics.HealthChecks`, registers three `IHealthCheck`s that read only the snapshot, the options and the clock. Nothing queries the database or the broker during a probe.

**Tech Stack:** .NET 10, `Microsoft.Extensions.Diagnostics.HealthChecks` 10.0.0, xunit v2.

**Spec:** `docs/2026-11-26-feature-gaps-and-interop.md` section G2, plus the owner's answers of 2026-11-27 (grilling rounds 2 and 3: Q6 = new package, Q7 = signals 1 to 3, Q21 = status and tag mapping, Q22 = public snapshot, Q23 = defaults on).

## Global Constraints

- The new package is named `Princz.Outbox.Diagnostics.HealthChecks`; its namespace is the same (namespace rule of `PackageBoundaryTests`).
- It references `Princz.Outbox` (and through it the Abstractions) and `Microsoft.Extensions.Diagnostics.HealthChecks` only. The core gets no new package reference.
- A probe does no I/O. It reads `OutboxDispatchState`, `IOptions<OutboxOptions>`, `IOptions<OutboxHealthCheckOptions>` and `TimeProvider`.
- Check names, statuses and tags (Q21):
  - `outbox-backlog`: `Degraded` when the oldest pending age is over the threshold, never `Unhealthy`; tag `outbox`.
  - `outbox-broker`: `Unhealthy` when the fresh lane's outage is older than the threshold; tags `outbox`, `ready`.
  - `outbox-worker`: `Unhealthy` when the worker has stalled; tags `outbox`, `live`.
- Defaults (Q23, chosen, not measured): `DegradedPendingAge` 5 min; `UnhealthyOutage` 2 min; `StallAfter` null, which means `BatchReadTimeout + PublishBatchTimeout + 60 s + PollInterval` (125 s at the defaults).
- **Deviation from Q23, to confirm with the owner:** Q23 proposed a stall limit of `PollInterval × 3 + 30 s` (45 s at the defaults). That is shorter than one healthy batch can take, which is read 30 s, publish 30 s and save 30 s. The formula above covers the three phase limits plus the 30 s outage or error delay plus one poll.
- The dispatch hot path stays allocation-free: one `TimeProvider.GetUtcNow()` and one `Volatile.Write` per fresh batch. `OutboxDispatcherAllocationTests` must pass unchanged.
- No AI attribution lines in commits.

## Review Focus

1. **A host that registers the dispatcher but not the worker** (`AddOutboxDispatcher` without `AddOutboxProcessorBackgroundService`) must not report `outbox-worker` unhealthy: `WorkerStartedAt` stays null and the check returns `Healthy` with the description "worker not running in this process". The test goes in Task 2.
2. **A long, healthy drain of a big backlog** updates `LastFreshBatchEndedAt` after every batch, not once per drain, so it never looks stalled. The test goes in Task 1 (two batches, two timestamps).
3. **A retry lane that keeps running while the fresh lane hangs** must not hide the stall: only fresh batches update the timestamp. The test goes in Task 1 (a retry-lane dispatch leaves it unchanged).
4. **An outage that ends** clears `OutageSince`, and a read error during an outage does not clear it (`Record` already keeps the outage when `error` is not null). The test goes in Task 1.
5. **Two hosts in one process** (tests, multi-host apps) share the static pending-age cache. `OldestPendingAge` documents this as process-wide, as the gauge is. This is documentation only and needs no test.

---

### Task 1: `OutboxDispatchState` in the core

**Files:**
- Create: `Princz.Outbox/Outbox/BackgroundService/OutboxDispatchState.cs`
- Modify: `Princz.Outbox/Outbox/BackgroundService/OutboxDispatcher.cs` (constructor and the end of the fresh-lane `DispatchAsync`)
- Modify: `Princz.Outbox/Outbox/BackgroundService/OutboxBackgroundService.cs` (`ExecuteAsync` start, `Record`)
- Modify: `Princz.Outbox/Outbox/BackgroundService/OutboxServiceCollectionExtensions.cs` (both `AddOutboxProcessorBackgroundService` and `AddOutboxDispatcher`: `services.TryAddSingleton<OutboxDispatchState>()`)
- Test: `Princz.Outbox.Test/TestCases/OutboxDispatchStateTests.cs`

**Interfaces:**
- Produces:
  ```csharp
  public sealed class OutboxDispatchState
  {
      public DateTimeOffset? WorkerStartedAt { get; }
      public DateTimeOffset? LastFreshBatchEndedAt { get; }
      public DateTimeOffset? OutageSince { get; }
      public TimeSpan OldestPendingAge { get; }          // from OutboxInstrumentation.OldestPendingAgeSeconds; process-wide
      internal void WorkerStarted(DateTimeOffset now);
      internal void FreshBatchEnded(DateTimeOffset now);
      internal void OutageStarted(DateTimeOffset now);   // keeps the first value while an outage lasts
      internal void OutageEnded();
  }
  ```
  Store each time as UTC ticks in a `long` (0 = null) with `Volatile.Read` and `Volatile.Write`.
- `OutboxDispatcher` gets a last optional constructor parameter, `OutboxDispatchState? dispatchState = null`. This is binary breaking for direct callers, so record it in the release notes.

- [ ] **Step 1: Write the failing tests** in `OutboxDispatchStateTests` (use `MemoryOutboxStore` and a manual `TimeProvider` like `ManualClock` in `OutboxDispatcherContractTests`):
  - `FreshDispatch_RecordsEachBatchEnd`: two fresh `DispatchAsync` calls at clock T1 and T2 → `LastFreshBatchEndedAt == T1`, then `== T2`.
  - `RetryLaneDispatch_LeavesTheFreshBatchEndAlone`: `DispatchAsync(OutboxReadLane.Retry)` → `LastFreshBatchEndedAt` is still null.
  - `EmptyFreshDispatch_StillRecordsTheEnd`: no rows → the timestamp is set (an idle worker's polls are progress).
  - `Outage_SetsSinceOnce_AndARecoveryClearsIt`: a worker over a publisher that returns `Outage` for N drains, then `Published` → `OutageSince` equals the first outage drain's time throughout, then null.
  - `ReadErrorDuringAnOutage_KeepsOutageSince`: outage, then a drain that throws on read → `OutageSince` is unchanged.
  - `Worker_SetsWorkerStartedAt`: after the host starts, `WorkerStartedAt` is not null; with only `AddOutboxDispatcher` it is null.
- [ ] **Step 2: Run them and see them fail**
  Run: `dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release --filter "FullyQualifiedName~OutboxDispatchStateTests"`
  Expected: compile error, `OutboxDispatchState` not found.
- [ ] **Step 3: Implement** `OutboxDispatchState`. In `OutboxDispatcher`, call `dispatchState?.FreshBatchEnded(_timeProvider.GetUtcNow())` once per fresh-lane dispatch on every exit path (a `finally`, or at the single return plus the throw path). In `OutboxBackgroundService.Record`, call `OutageStarted` where `_consecutiveOutages` goes from 0 to 1 and `OutageEnded` where it resets; call `WorkerStarted` at the top of `ExecuteAsync`. The worker gets `OutboxDispatchState? dispatchState = null` as a constructor parameter.
- [ ] **Step 4: Run the new tests, then the allocation and contract tests**
  Run: `dotnet test ... --filter "FullyQualifiedName~OutboxDispatchStateTests|FullyQualifiedName~OutboxDispatcherAllocationTests|FullyQualifiedName~OutboxDispatcherWindowTests|FullyQualifiedName~OutboxWorkerAllocationTests"`
  Expected: all pass. The allocation bounds are unchanged.
- [ ] **Step 5: Commit**
  `git add Princz.Outbox/Outbox/BackgroundService/*.cs Princz.Outbox.Test/TestCases/OutboxDispatchStateTests.cs`
  `git commit -m "feat: OutboxDispatchState, a public snapshot of the fresh lane's progress and outage"`

### Task 2: The `Princz.Outbox.Diagnostics.HealthChecks` package

**Files:**
- Create: `Princz.Outbox.Diagnostics.HealthChecks/Princz.Outbox.Diagnostics.HealthChecks.csproj` (copy the shape of `Princz.Outbox.Transport.Nats.csproj`: `RootNamespace` `Princz.Outbox`, package metadata, a reference to `../Princz.Outbox/Princz.Outbox.csproj`, `PackageReference Include="Microsoft.Extensions.Diagnostics.HealthChecks"`)
- Create: `Princz.Outbox.Diagnostics.HealthChecks/Global.cs` (internals visible to `Princz.Outbox.Test` only)
- Create: `Princz.Outbox.Diagnostics.HealthChecks/OutboxHealthCheckOptions.cs`, `OutboxHealthChecks.cs` (the three checks, internal sealed), `OutboxHealthChecksBuilderExtensions.cs`
- Modify: `Directory.Packages.props` (`Microsoft.Extensions.Diagnostics.HealthChecks` 10.0.0), `Princz.Outbox.sln`, `Princz.Outbox.Test/Princz.Outbox.Test.csproj` (project reference)
- Modify: `Princz.Outbox.Test/TestCases/PackageBoundaryTests.cs` (the assembly list, the namespace list, and a new `DiagnosticsHealthChecks_ReferencesOnlyTheRuntime`: `Assert.Equal([RuntimeName, AbstractionsName], SpecificReferences(DiagnosticsHealthChecks))`)
- Test: `Princz.Outbox.Test/TestCases/OutboxHealthCheckTests.cs`

**Interfaces:**
- Consumes: `OutboxDispatchState` (Task 1), `OutboxOptions.BatchReadTimeout`, `PublishBatchTimeout`, `PollInterval`.
- Produces:
  ```csharp
  namespace Princz.Outbox.Diagnostics.HealthChecks;
  public sealed class OutboxHealthCheckOptions
  {
      public TimeSpan DegradedPendingAge { get; set; } = TimeSpan.FromMinutes(5);
      public TimeSpan UnhealthyOutage { get; set; } = TimeSpan.FromMinutes(2);
      public TimeSpan? StallAfter { get; set; }            // null: BatchReadTimeout + PublishBatchTimeout + 60 s + PollInterval
  }
  public static class OutboxHealthChecksBuilderExtensions
  {
      public static IHealthChecksBuilder AddOutboxChecks(this IHealthChecksBuilder builder, Action<OutboxHealthCheckOptions>? configure = null);
  }
  ```
  `AddOutboxChecks` also does `TryAddSingleton(TimeProvider.System)` and `TryAddSingleton<OutboxDispatchState>()`, so a check resolves even when registered before the dispatcher.

- [ ] **Step 1: Write the failing tests** in `OutboxHealthCheckTests`. Build each check through DI with a manual clock and set the state through its internal methods:
  - `Backlog_UnderThreshold_IsHealthy` (age 4 min) and `Backlog_OverThreshold_IsDegraded_NeverUnhealthy` (age 6 min, and 6 h: still `Degraded`).
  - `Broker_ShortOutage_IsHealthy` (1 min), `Broker_LongOutage_IsUnhealthy` (3 min), `Broker_NoOutage_IsHealthy`.
  - `Worker_NotStarted_IsHealthy_WithItsReason` (description contains "worker not running in this process").
  - `Worker_RecentBatch_IsHealthy`; `Worker_NoBatchSinceStart_PastTheLimit_IsUnhealthy`; `Worker_LastBatchPastTheLimit_IsUnhealthy`.
  - `StallAfter_Default_Is125Seconds_AtDefaultOptions`, and `StallAfter_Set_Wins`.
  - `AddOutboxChecks_RegistersThreeChecks_WithTheirTags`: read `IOptions<HealthCheckServiceOptions>.Value.Registrations`; names `outbox-backlog`, `outbox-broker` and `outbox-worker`, with tags `{outbox}`, `{outbox, ready}` and `{outbox, live}`.
  - Each unhealthy or degraded result's description names the value and the threshold (for example "fresh lane in outage for 00:03:00, limit 00:02:00").
- [ ] **Step 2: Run them and see them fail**
  Run: `dotnet test ... --filter "FullyQualifiedName~OutboxHealthCheckTests|FullyQualifiedName~PackageBoundaryTests"`
  Expected: compile error.
- [ ] **Step 3: Create the project and the three checks.** The worker check: if `WorkerStartedAt` is null → `Healthy`. Otherwise `last = LastFreshBatchEndedAt ?? WorkerStartedAt`, and `now - last > limit` → `Unhealthy`.
- [ ] **Step 4: Run the tests and build the solution**
  Run: `dotnet build Princz.Outbox.sln -c Release -nologo -v q`, then the filter above.
  Expected: 0 errors; all pass.
- [ ] **Step 5: Commit**
  `git add Princz.Outbox.Diagnostics.HealthChecks Directory.Packages.props Princz.Outbox.sln Princz.Outbox.Test`
  `git commit -m "feat: Princz.Outbox.Diagnostics.HealthChecks, backlog, broker and worker checks"`

### Task 3: Docs, and the whole suite

**Files:**
- Modify: `docs/performance/release-notes.md` (1.2.0-preview.2): "New package" (the three checks, names, tags, defaults, chosen not measured); "New" `OutboxDispatchState`; "Breaking (small)" `OutboxDispatcher`'s new optional constructor parameter; "Changed, not measured" one clock read and one volatile write per fresh batch, measured by the micro dispatcher session (`MICRO_BASE_COMMIT`, `docs/performance/unmeasured-items-benchmark-guide.md` R4) and bounded by `OutboxDispatcherAllocationTests`.
- Modify: `README.md`: a "Health checks" section with `builder.Services.AddHealthChecks().AddOutboxChecks();`, `MapHealthChecks("/health/live", new() { Predicate = r => r.Tags.Contains("live") })` and the same for `ready`, the three checks' meaning, the note that `Degraded` returns 200 by default, and that a backlog never fails a probe on purpose. Add the package to the package table.
- Modify: `docs/performance/options.md`: the three `OutboxHealthCheckOptions` entries, each "chosen, not measured", with the stall formula and why it covers one batch's phase limits.
- Modify: `CLAUDE.md` "Packages" list (fifteen projects, one line for the new package) and `.claude/rules/library.md` if it counts packages.
- Modify: `docs/performance/unmeasured-items-benchmark-guide.md`: add U17 (the fresh-batch timestamp) to the table, under R4.

- [ ] **Step 1: Write the docs above.**
- [ ] **Step 2: Run the whole suite on both layouts**
  Run: `dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release`, then the same with `OUTBOX_TEST_LAYOUT=Split`.
  Expected: everything passes except the known flaky `Create_ForAMissingExchange_Throws`. Report it if it fails, with no retry-until-green.
- [ ] **Step 3: Build the harnesses that use `OutboxDispatcher`'s constructor** (`benchmarks/Outbox.Comparisons`, `Outbox.Tuning`, `Outbox.Gates`, `Experiments/e12-split-layout`, `Experiments/e17-kafka-clients`). Expected: 0 errors. The optional parameter keeps source compatibility.
- [ ] **Step 4: Commit**
  `git add README.md CLAUDE.md docs/performance/release-notes.md docs/performance/options.md docs/performance/unmeasured-items-benchmark-guide.md .claude/rules/library.md`
  `git commit -m "docs: health checks"`

Not in this plan: per-publisher connection state (Q7 option 4), retry-lane outages, a check that queries the database.
