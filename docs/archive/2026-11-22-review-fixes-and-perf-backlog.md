> **Archived 2026-12-02.** Copied from `docs/superpowers/plans/2026-11-22-review-fixes-and-perf-backlog.md` at commit `6aaa033`, branch origin/bench/unmeasured-items-workstation-results (head b3797e5); the same file is on origin/feat/health-checks (head b78c7f6), with `git show 6aaa033:docs/superpowers/plans/2026-11-22-review-fixes-and-perf-backlog.md`. Until this copy it existed only on unmerged branches. The text below is unchanged apart from light rewording: it is a historical record, not current guidance, and its relative links may not resolve here.

# Review fixes and performance backlog (2026-11-22) Implementation Plan

**Goal:** Close the correctness findings on `977238d`, make every open performance idea of 2026-11-22 either measurable or parked with a reason, and do it in workstreams that can run at the same time.

**Architecture:** Three bug-fix workstreams (EF interceptor, Wolverine publisher, micro benchmarks) and one harness workstream are ready now and touch disjoint files. The performance changes to the dispatch path (pipeline lanes, fresh-claim bound) are gated on a measurement the owner runs, and they are ordered because they share files. Shared documents are edited only by the integration task at the end.

**Tech Stack:** .NET 10, EF Core 10.0.8, Npgsql 10.0.3, PostgreSQL 17, WolverineFx 6.59.1, Confluent.Kafka 2.16.0, xUnit with Testcontainers, BenchmarkDotNet.

**Spec:** this plan merges five sources. Read the one a task names before starting it.

- `docs/handover-2026-11-22-allocation-review.md` (the review of `8c20985`, the EF fix as shipped)
- `docs/performance/ideas-review-2026-11-22.md` (six ideas, eleven refuted)
- `docs/handover-2026-11-22-perf-review.md` and `docs/performance/ideas-review-2026-11-22-second-pass.md` (four findings, four ideas with probes)
- the external review of `977238d` received on 2026-11-22 (two reproduced EF failures, the Wolverine finding, the decision table, three new concepts). Its files were outside the repository, so the parts a task needs are copied into this plan.

## Global Constraints

- Branch `feat/masstransit-wolverine-interop`. Commit only when the owner asks; one commit per workstream is the default if they ask for a split. Stage explicit paths. No attribution lines.
- No push, no pull request, no history rewrite without the owner's word.
- A run longer than about a minute (harness, experiment, BenchmarkDotNet beyond a dry job) is the owner's. A task may add the arm, build it and smoke-run it for under a minute against a disposable database.
- Docker: only containers whose name starts with `outbox-`.
- Build: `dotnet build Princz.Outbox.sln -c Release -nologo -v q` (warnings are normal, an error is not).
- Tests: `dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release --filter "FullyQualifiedName~<Class>"`, then the same with `OUTBOX_TEST_LAYOUT=Split` for anything that touches storage or the EF interceptor.
- Library style: no `ConfigureAwait(false)`; a deliberate shortcut gets `// ponytail: <the limit>, <when to upgrade>`; hot paths allocate nothing per message when warm (`OutboxDispatcherAllocationTests`, `OutboxDispatcherWindowTests`, Release).
- A performance change is described as "not measured" until the owner has measured it, and it ships with its control in the same build.
- **Shared files are off limits to workstreams.** `docs/performance/release-notes.md`, `docs/performance/options.md`, `README.md` and `benchmarks/Outbox.Micro/micro.py` are edited only in Task Z1. Each workstream returns the text it wants added in its report.
- Do not propose again what is already decided: the refuted list of `ideas-review-2026-11-22.md`, and watermark or offset-row completion, advisory locks in the claim, claim-as-delete, HOT completion, a fillfactor default, forced TOAST, DeleteState, an INCLUDE(content) index, commit-and-claim, UNLOGGED, async commit as a default.

## Review Focus

Inputs the sources imply and no existing test exercises. Each has its test in the task named.

1. A save that an interceptor answers without writing (before or after the outbox interceptor) must not mark messages as saved (Tasks A1, A2).
2. A second context that saves in the same async flow while the first save is still deciding whether to fail must not compete for the same message id (Task A1).
3. A Wolverine version that calls the envelope callback after `SendRawMessageAsync` returned must still stamp each envelope with its own id, because the id is the dedup key (Task B1).
4. A row with an id below the claim bound that becomes eligible late (late commit, replay, released by another lane or instance) must still be claimed within a stated time, with and without `ClaimWithSave` (Task F2).
5. A drain with one batch stuck in publish must still end at shutdown, stop at an outage, and never run two readers on the notifier (Task E2).

## Workstreams

| Id | Work | Owns (nobody else edits these) | Needs first | State |
|---|---|---|---|---|
| A | EF interceptor: ownership until a real failure, suppressed saves | `Princz.Outbox.Persistence.EFCore/EFCore/OutboxSaveChangesInterceptor.cs`, `Princz.Outbox.Test/TestCases/OutboxInterceptorLifecycleTests.cs` | nothing | ready, blocks the merge |
| B | Wolverine: envelope id hand-off | `Princz.Outbox.Transport.Wolverine/**`, `Princz.Outbox.Test/TestCases/WolverineOutboxPublisherTests.cs` (or a new test file beside it) | nothing | ready |
| C | Micro benchmarks N23 and N24, Kafka second array | `Princz.Outbox.Benchmark/Benchmarks/Micro/AllocationPassBenchmarks.cs`, `Princz.Outbox.Transport.Kafka/Outbox/BackgroundService/KafkaDelivery.cs` | owner decision C-1 for the library part | benchmark part ready |
| D | Measurement harness: E5 baseline, pinned horizon, single-lane stall | `benchmarks/Experiments/e5-autovacuum/**`, a new stall arm in `benchmarks/Outbox.Gates/**` | nothing | ready |
| E | Pipeline: end-of-drain barrier, early sibling lanes | `Princz.Outbox/Outbox/BackgroundService/OutboxPipeline.cs`, `OutboxDispatcher.cs`, `Princz.Outbox.Test/TestCases/OutboxDrainAndMetricsTests.cs` | E1 nothing; E2 and E3 need the stall arm of D and the owner's go | E1 ready, rest gated |
| F | Fresh-claim bound | `Princz.Outbox.Persistence.Npgsql/Outbox/Storage/**` | owner run M3; workstream H merged first if both go ahead | gated |
| G | Confluent `linger.ms` default | `Princz.Outbox.Transport.Kafka/Outbox/BackgroundService/KafkaOutboxPublisher.cs` | owner run M6 | gated |
| H | Split COPY writer | `Princz.Outbox.Persistence.Npgsql/Outbox/UnitOfWork/**`, one new member in `OutboxStorageLayout.cs` | owner run M7 | gated |
| I | AMQP 1.0 send gate: micro only | a new file `Princz.Outbox.Benchmark/Benchmarks/Micro/Amqp10SendGateBenchmarks.cs` | nothing | ready (measurement artifact) |
| K | Complexity cuts from the audit | the files each item names; K1 shares storage files with F | owner decision per item; K1 before or after F, never beside it | K4, K5, K7 ready; rest owner |
| M | Owner measurements | none | D for M3 and M8 | owner |
| Z | Integration: shared documents, both layouts, harness builds | the shared files listed above | every workstream that ran | last |

A, B, C (benchmark part), D, E1 and I can start together: six workstreams, no shared file. E, F and H are one after another where they go ahead, because E and F both change how a lane reads and F and H both touch `OutboxStorageLayout.cs`.

## Verdict on the external review

Checked against the code at `8e043cd` and against EF Core's `DbContext.cs` (tag v10.0.0; the repository pins 10.0.8, same servicing line).

| Review item | Verdict | Evidence |
|---|---|---|
| P1: ambient claim released before a later interceptor can suppress | Correct. Fix first. | `FaultSave` releases in `ThrowingConcurrencyException` (`OutboxSaveChangesInterceptor.cs:165-197`). The `ponytail:` comment at `:305-307` says a second context "writes it again (same id), at least once holds"; that is wrong, because the id is the primary key: the second insert waits on the first transaction's uncommitted row (55P03 with a lock timeout, a hang without one) or fails with 23505. It needs a suppressing interceptor after ours plus a second context in the same flow, so it is rare; the fix deletes code, which settles the priority. |
| P1: a suppressed retry consumes pending events | Correct, and it is finding 4 of `handover-2026-11-22-perf-review.md`, now reproduced. Predates `977238d`. | `SavingChanges` skips on `result.HasResult` (`:87`), EF then calls `SavedChanges` (`DbContext.SaveChanges`: `interceptionResult.HasResult ? interceptionResult.Result : StateManager.SaveChanges(...)`, then `SaveChangesCompleted`), and `FinishSave(succeeded: true)` completes the stale attempt. |
| EF's `DbContext.SaveChangesFailed` event as the true-failure signal | Correct. | The `catch (DbUpdateConcurrencyException)` block raises `SaveChangesFailed?.Invoke(...)` and never calls the interceptor's `SaveChangesFailed`; the general catch calls both. A pooled context resets the event to its configuration snapshot (`SaveChangesFailed = _configurationSnapshot.SaveChangesFailed`), so a handler added during a lease does not leak into the next. |
| P2: Wolverine pooled callback | Correct, same as finding 1 of the handover. | `SendRaw` returns the holder in `finally` (`WolverineOutboxPublisher.cs:78-84`). |
| P3: N24 duplicates the shipped code and is marked `new` | Correct. | `micro.py:87` has `"new"`. |
| E5 diagnostic query does not match the shipped claim | Correct. | `benchmarks/Experiments/e5-autovacuum/Program.cs:70-76` still has the mixed predicate `(next_retry_at IS NULL OR next_retry_at <= clock_timestamp())` and `FOR UPDATE`; the shipped `FreshRead` is fresh-only with `FOR NO KEY UPDATE` (`OutboxStorageLayout.cs:115-120`). |
| Sibling lanes wait for the first batch's publish and save | Correct. | `Drain.RunAsync` awaits the whole first `DispatchAsync` before it starts lanes (`OutboxPipeline.cs:130-147`). |
| A bounded empty chained claim can end a lane | Correct, and it shapes Task F2. | An empty chained result becomes `EmptyOutboxReadBatch.Instance` (`NpgsqlOutboxReadBatch.cs:148`), which the lane dispatches without a read. |
| "A Worker template does not automatically enable Server GC" | Accepted; `ideas-review-2026-11-22-second-pass.md` section 3 says the opposite for Worker hosts. Corrected in Task Z1. | Microsoft Learn, Worker services, template defaults. Not re-read for this review. |
| The 93% heap figure and the WAL arms of the strip-payload probe | Accepted: the arms ran one after another on different page states. The second-pass report already calls the result mixed; its wording gets the boundary in Task Z1. | second-pass report, section 4 |

Two more gaps found while checking the EF source. Both are from reading, not reproduced; each has a reproducing test as its first step.

- A suppressing `SavingChanges` interceptor registered **after** the outbox interceptor: the attempt exists, EF skips the write, `SavedChanges` marks the messages saved (Task A2).
- `SaveChangesStarting` and `TryDetectChanges()` run **outside** EF's `try`. An interceptor after ours that throws in `SavingChanges`, or a `DetectChanges` that throws, leaves the attempt open with no callback at all: the context then throws "already in progress" on every save and its ambient claims are never released (Task A3).

---

## Workstream A: EF interceptor

Read first: section 2 of `docs/handover-2026-11-22-allocation-review.md`.

### Task A1: Keep the claim until EF reports a real failure

**Files:**
- Modify: `Princz.Outbox.Persistence.EFCore/EFCore/OutboxSaveChangesInterceptor.cs`
- Test: `Princz.Outbox.Test/TestCases/OutboxInterceptorLifecycleTests.cs`

**Idea.** End the attempt where EF says the save failed, not where it is about to throw. Subscribe a static handler to `DbContext.SaveChangesFailed` when an attempt is created, unsubscribe when it ends. Then `ThrowingConcurrencyException`, `FaultSave`, the `Faulted` flag, the lazy detach and the re-claim are all dead and are deleted. A later interceptor that suppresses the exception lets the save go on with the claim still held; one that does not lets EF raise the event, and the attempt ends as failed at once (release, detach, bound entries kept).

**Interfaces:**
- Produces: `private static void OnSaveChangesFailed(object? sender, SaveChangesFailedEventArgs e)`; `FinishSave` keeps its signature.

- [ ] **Step 1: Add the two reproducing tests** (from the external review's probe, renamed)

```csharp
[Fact]
public async Task ConcurrencyFailure_ThenSaveAnsweredByEarlierInterceptor_KeepsAmbientAndBoundMessages()
{
    await ResetAsync();
    var suppressor = new SuppressSave();
    using var context = new FirstMicroserviceDbContext(
        new DbContextOptionsBuilder<FirstMicroserviceDbContext>()
            .UseNpgsql(TestDbContextFactory.ConnectionString)
            .AddInterceptors(suppressor, new OutboxSaveChangesInterceptor(TestDataFactory.JsonOutboxSerializer, TimeProvider.System))
            .Options);
    var missing = new Product { Id = 404, Name = "missing" };
    context.Products.Remove(missing);
    OutboxSaveChangesInterceptor.AddPendingMessage(Message("ambient"));
    OutboxSaveChangesInterceptor.AddPendingMessage(context, Message("bound"));
    await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => context.SaveChangesAsync());
    context.Entry(missing).State = EntityState.Detached;

    suppressor.Suppress = true;
    Assert.Equal(0, await context.SaveChangesAsync());
    Assert.Empty(await ReadNamesAsync());

    context.ChangeTracker.Clear();
    suppressor.Suppress = false;
    await context.SaveChangesAsync();
    Assert.Equal(new[] { "ambient", "bound" }, await ReadNamesAsync());
}

[Fact]
public async Task ConcurrencyFailure_SuppressedAfterAnotherContextSavedInTheFlow_WritesTheMessageOnce()
{
    await ResetAsync();
    var suppressor = new SuppressConcurrencyAfter(async ct =>
    {
        using var other = CreateContext();
        await using var transaction = await other.Database.BeginTransactionAsync(ct);
        await other.Database.ExecuteSqlRawAsync("SET LOCAL lock_timeout = '750ms'", ct);
        await other.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
    });
    using var context = CreateContext(suppressor);
    context.Products.Remove(new Product { Id = 404, Name = "missing" });
    OutboxSaveChangesInterceptor.AddPendingMessage(Message("outer"));
    await context.SaveChangesAsync();
    Assert.Equal(new[] { "outer" }, await ReadNamesAsync());
}

private sealed class SuppressSave : SaveChangesInterceptor
{
    public bool Suppress { get; set; }
    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(Suppress ? InterceptionResult<int>.SuppressWithResult(0) : result);
}

private sealed class SuppressConcurrencyAfter(Func<CancellationToken, Task> callback) : SaveChangesInterceptor
{
    public override async ValueTask<InterceptionResult> ThrowingConcurrencyExceptionAsync(
        ConcurrencyExceptionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
    {
        await callback(cancellationToken);
        return InterceptionResult.Suppress();
    }
}
```

- [ ] **Step 2: Run them and see both fail**

Run: `dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release --filter "FullyQualifiedName~OutboxInterceptorLifecycleTests"`
Expected: the first ends with an empty outbox, the second with PostgreSQL `55P03`. The other 17 pass.

- [ ] **Step 3: Move the failure handling to the event**

In `AddPendingMessages`, where `state.Attempt = attempt;` is set, add `dbContext.SaveChangesFailed += OnSaveChangesFailed;`. In `FinishSave`, right after `state.Attempt = null;`, add `dbContext.SaveChangesFailed -= OnSaveChangesFailed;`. Add:

```csharp
// EF raises this event for every failed save. A concurrency exception reaches only the event: the interceptor's
// SaveChangesFailed is not called for it, and ThrowingConcurrencyException runs before a later interceptor may suppress it.
private static void OnSaveChangesFailed(object? sender, SaveChangesFailedEventArgs e) =>
    FinishSave((DbContext)sender!, succeeded: false);
```

Delete: both `ThrowingConcurrencyException` overrides, `FaultSave`, `SaveAttempt.Faulted`, the `if (state.Attempt is { Faulted: true } faulted)` block in `AddPendingMessages`, and the `if (attempt.Faulted) node.TryClaim(attempt);` lines with their comment in `FinishSave`. Keep the interceptor's `SaveChangesFailed` and `SaveChangesCanceled` overrides: the second call of `FinishSave` finds no attempt and returns 0.

- [ ] **Step 4: Add the lifecycle tests the event needs**

- `SyncConcurrencyFailure_SuppressedByLaterInterceptor_WritesTheMessageOnce` (the sync twin of the existing async test).
- `ConcurrencyFailure_OnPooledContext_NextLeaseWritesItsMessageOnce` (planned as `..._LeavesNoHandlerForTheNextLease`; EF clears the events on return to the pool, so a leak cannot be seen there): `AddDbContextPool`, fail a save with a concurrency exception, dispose the scope, lease again, add a bound message, save; assert one row and no exception. Model it on `ContextBoundMessage_DisposedPooledContext_DoesNotLeakIntoNextLease`.
- `ConcurrencyFailure_InsideUserTransaction_ThenRetry_WritesTheMessageOnce`: `BeginTransactionAsync`, failing save, detach the missing entity, save again, commit; assert one row.
- `ConcurrencyFailure_DetachesTheOutboxEntitiesAtOnce`: after the exception, `context.ChangeTracker.Entries<OutboxMessageEntity>()` is empty. This closes the review point of the allocation handover (entities visible as Added until the retry).

- [ ] **Step 5: Run the class on both layouts**

Run the Step 2 command, then again with `OUTBOX_TEST_LAYOUT=Split`.
Expected: all pass, including the four concurrency tests of `977238d`.

**Alternatives, in the order to try them if the event does not hold up:**
1. Subscribe once per context lease (in `ResetForLease` and when the state is created) instead of per attempt. Fewer add/remove calls; needs care that a pooled lease re-subscribes after EF's reset.
2. Keep `FaultSave` but release nothing in it; release in the event only. Keeps more code for no gain; use only if deleting `Faulted` breaks a case not seen here.
3. Restore the `8c20985` interceptor for the concurrency path (no release at all) and document that a discarded context loses its ambient messages after a concurrency exception. This is the state before `977238d`; last resort.

**If it does not work:** the likely trap is the event not firing for a provider-specific path. Then log which catch block EF took (a test with a `DbUpdateException` that is not a concurrency exception, and one with cancellation) and compare with the three callbacks; the interceptor's `SaveChangesFailed` and `SaveChangesCanceled` stay as the net for those.

### Task A2: A suppressor registered after the outbox interceptor

**Files:** as Task A1. Do it after A1; it changes two lines of `FinishSave`.

**Idea.** In `SavedChanges`, a real save wrote at least this attempt's rows. If EF reports fewer saved entities than the attempt added, nothing of it was written: end the attempt as failed.

- [ ] **Step 1: Write the failing test**

```csharp
[Fact]
public async Task SaveAnsweredByLaterInterceptor_KeepsAmbientAndBoundMessages()
{
    await ResetAsync();
    var suppressor = new SuppressSave { Suppress = true };
    using var context = CreateContext(suppressor); // registered after the outbox interceptor
    OutboxSaveChangesInterceptor.AddPendingMessage(Message("ambient"));
    OutboxSaveChangesInterceptor.AddPendingMessage(context, Message("bound"));
    Assert.Equal(0, await context.SaveChangesAsync());
    Assert.Empty(context.ChangeTracker.Entries<OutboxMessageEntity>());

    suppressor.Suppress = false;
    await context.SaveChangesAsync();
    Assert.Equal(new[] { "ambient", "bound" }, await ReadNamesAsync());
}
```

- [ ] **Step 2: Run it and see it fail** (same command; if it passes, the gap does not exist: delete the test's premise from this plan and stop).

- [ ] **Step 3: Implement.** Give `FinishSave` a third parameter, `int written = int.MaxValue`; both `SavedChanges` overrides pass `eventData.EntitiesSavedCount`. Inside the lock, before `saved` is computed:

```csharp
// A save that an interceptor answered wrote nothing, and EF still reports it as saved.
// ponytail: a suppressor that returns a count at least this large still looks like a save; compare the entities'
// states (Added after a suppressed save) if one ever does. With acceptAllChangesOnSuccess false they stay Added
// after a real save too, so that check needs the flag from DbContext.SavedChanges.
if (succeeded && written < attempt.AddedMessages.Count) succeeded = false;
```

Also assert in the test that `outbox.messages_enqueued` did not count and the notifier was not signalled, if the class has a helper for either; otherwise skip.

- [ ] **Step 4: Run the class on both layouts.**

**Variation (only if a real suppressor returns a non-zero count):** move the success path from the interceptor's `SavedChanges` to the `DbContext.SavedChanges` event, whose arguments carry `AcceptAllChangesOnSuccess`; with it true, an outbox entity still in state `Added` proves the save was suppressed.

**Alternative without code:** document "register the outbox interceptor after any interceptor that answers a save" in `README.md`. Choose this if the owner does not want the count check.

### Task A3: An attempt left open when EF never calls back (owner decision A-3)

**Files:** as Task A1.

**What is known:** EF runs the interceptors' `SavingChanges` and `DetectChanges` before its `try`. If something throws there after the outbox interceptor built its attempt, no callback follows. From reading only.

- [ ] **Step 1: Write the test that shows it**

```csharp
[Fact]
public async Task LaterInterceptorThrowsInSavingChanges_ThenRetry_WritesTheMessageOnce()
{
    await ResetAsync();
    var thrower = new ThrowOnceInSavingChanges();
    using var context = CreateContext(thrower);
    OutboxSaveChangesInterceptor.AddPendingMessage(Message("kept"));
    await Assert.ThrowsAsync<InvalidOperationException>(() => context.SaveChangesAsync());
    await context.SaveChangesAsync();
    Assert.Equal(new[] { "kept" }, await ReadNamesAsync());
}
```

`ThrowOnceInSavingChanges` throws `new InvalidOperationException("probe")` from `SavingChangesAsync` on its first call and passes `result` through afterwards.

- [ ] **Step 2: Run it.** Expected today: the second save throws "An outbox SaveChanges operation is already in progress on this context." If it passes, record that in the report and stop.

- [ ] **Step 3: Report to the owner before changing anything.** The choice:
  - **(a) Treat a leftover attempt as stale:** in `AddPendingMessages`, replace the "already in progress" throw with `FinishSave(dbContext, succeeded: false)` followed by building the new attempt. It heals the same context. It gives up the library's own detection of two saves running on one context at the same time (EF's concurrency detector still reports most of those). A context that is discarded instead of retried still strands its ambient claims.
  - **(b) Leave it and document** the registration order (outbox interceptor last).
  - **(c) Both.**
  Recommendation: (a), because the throw protects against a misuse EF already reports, and the stuck state is permanent for the context.

---

## Workstream B: Wolverine envelope id hand-off

### Task B1: Stamp each envelope from state the send owns

**Files:**
- Modify: `Princz.Outbox.Transport.Wolverine/Outbox/BackgroundService/WolverineOutboxPublisher.cs:12,66-107`
- Test: `Princz.Outbox.Test/TestCases/WolverineOutboxPublisherTests.cs` (or `WolverineSendMetadataTests.cs` beside it, to stay out of the broker fixture)

**Idea.** The envelope id is the consumer's dedup key. Today the callback reads a pooled holder that is back in the pool before the send has finished; it is correct only because Wolverine 6.59.1 calls the callback before its first await. Capture the two values per send and delete the pool. The cost is one closure and one delegate per send (about 100 B), next to `Content.ToArray()` and two strings that the send allocates anyway; the pool was never measured.

- [ ] **Step 1: Make `SendRaw` reachable and write the failing test.** Change `private static ValueTask SendRaw(...)` to `internal static`. Test with a fake `IDestinationEndpoint` that stores the `Action<Envelope>` instead of calling it:

```csharp
[Fact]
public void ACallbackInvokedAfterTheNextSendStarted_StillStampsItsOwnId()
{
    var endpoint = new DeferringEndpoint();
    var route = new WolverineOutboxGuard.Route(new Uri("rabbitmq://exchange/orders"), endpoint);
    var first = Row();
    var second = Row();
    _ = WolverineOutboxPublisher.SendRaw(route, typeof(OrderPlaced), first);
    _ = WolverineOutboxPublisher.SendRaw(route, typeof(OrderPlaced), second);

    var envelopes = endpoint.Configure.Select(configure => { var e = new Envelope(); configure(e); return e; }).ToArray();
    Assert.Equal(first.Id, envelopes[0].Id);
    Assert.Equal(second.Id, envelopes[1].Id);
    Assert.Equal(first.CorrelationId?.ToString("D"), envelopes[0].CorrelationId);
}
```

`DeferringEndpoint` implements `IDestinationEndpoint`: `SendRawMessageAsync(byte[], Type?, Action<Envelope>?)` adds the callback to `List<Action<Envelope>> Configure` and returns `ValueTask.CompletedTask`; every other member throws `NotSupportedException`. Use the test file's existing message type in place of `OrderPlaced`.

- [ ] **Step 2: Run it and see it fail** (`--filter "FullyQualifiedName~ACallbackInvokedAfterTheNextSendStarted"`): the first envelope carries the second id.

- [ ] **Step 3: Replace the pool.** `SendRaw` becomes:

```csharp
internal static ValueTask SendRaw(WolverineOutboxGuard.Route route, Type type, in OutboxStoredMessage message)
{
    var id = message.Id;
    var correlationId = message.CorrelationId?.ToString("D");
    var previousParent = t_storedParent;
    try
    {
        t_storedParent = (id, message.TraceParent.IsEmpty ? null : Encoding.ASCII.GetString(message.TraceParent.Span));
        // Wolverine owns the payload even if the caller cancels its wait. The callback owns its values, so the
        // envelope gets this message's id whenever Wolverine calls it; the id is the consumer's dedup key.
        return route.Endpoint.SendRawMessageAsync(message.Content.ToArray(), type, envelope =>
        {
            envelope.Id = id;
            envelope.CorrelationId = correlationId;
        });
    }
    finally
    {
        // The stored parent is matched by envelope id in WolverineOutboxGuard, so a late callback sends no parent.
        t_storedParent = previousParent;
    }
}
```

Delete `MetadataPool`, the `SendMetadata` class and `using Microsoft.Extensions.ObjectPool;` (about 23 lines net). No package reference changes: the pool package comes through the core project.

- [ ] **Step 4: Run** `--filter "FullyQualifiedName~Wolverine"` (needs the RabbitMQ container). Expected: all pass. Keep the `OnlyOnFaulted` continuation in `PublishAsync`: the review confirmed that the outer send can still fault after the wait was canceled.

**Alternatives:**
1. Keep the pool; return the holder only from inside `Apply` (a flag that `Apply` sets, or `Apply` returning it). Correct for a late one-shot callback, wrong if Wolverine ever calls the callback twice. More code than today.
2. Keep the pool and the `finally`; add a test against the real Wolverine endpoint that fails when the callback has not run by the time `SendRawMessageAsync` returns. It pins the upstream behaviour and fails on the upgrade that breaks it, instead of removing the dependency on it.
3. Keep the pool and hold the holder until the send's task completes (a continuation per send). Costs more than the allocation it saves.

**If the closure shows up in a profile later:** measure first with an arm in `AllocationPassBenchmarks` (pooled against closure, send completing on another thread), then take alternative 1.

---

## Workstream C: Micro benchmarks N23 and N24

### Task C1: N24 measures the shipped type

**Files:**
- Modify: `Princz.Outbox.Benchmark/Benchmarks/Micro/AllocationPassBenchmarks.cs` (class `N24_KafkaPayloadReuse`, from line 111)

- [ ] **Step 1:** Make the candidate arm call `KafkaMessageScratch` (the benchmark assembly already sees it) instead of its copy of the logic. The control keeps a hand-written "keep the last array only" path, with the same header work as the candidate.
- [ ] **Step 2:** Add two length streams beside Fixed, Alternating, Rotating and Jitter: `Burst` (runs of 8 messages of one length, then another length) and `Skewed` (90% one length, 10% spread over 16 others). Deterministic, seeded.
- [ ] **Step 3:** Dry run: `dotnet run -c Release --project Princz.Outbox.Benchmark -- --filter "*N24*" --job Dry`. Expected: every arm and stream runs once without error.
- [ ] **Step 4:** Report for Task Z1: the `micro.py` line for N24 changes from `"new"` to the status string `micro.py` uses for an already applied change (read the file's other entries for the exact word).

### Task C2: Owner decision C-1, the second Kafka payload array

The second array gains only on two strictly alternating lengths; fixed, rotating and jittered streams gain nothing (N24, smoke run). Options:

- **Drop it** (recommended unless Burst or Skewed gain in CI): `KafkaMessageScratch` in `KafkaDelivery.cs:152` goes back to one array, N24 is deleted with its `micro.py` line, the release note of `8c20985` for it is withdrawn.
- **Keep it** if the CI run of C1 shows a gain on Burst or Skewed. Then record which stream decided it.
- **Variation:** keep two arrays but pick the victim by size distance instead of age. Only worth an arm if Skewed shows misses that this would fix.

### Task C3: N23 after CI

When the owner's `[benchmark-micro]` run (M1) confirms the smoke result: delete the `WhenAny` arm and the ValueTaskSupplement package reference of the benchmark project, and the N23 line in `micro.py`. If CI contradicts the smoke run, add an arm where the send completes on another thread after the wait started (the review's point: today each send completes on the calling thread, the best case for the pooled builders) and a cancellation case, and rerun before deciding anything.

---

## Workstream D: Measurement harness

### Task D1: E5 measures the shipped claim

**Files:**
- Modify: `benchmarks/Experiments/e5-autovacuum/Program.cs:69-76` and where `PlanSample` is filled

- [ ] **Step 1:** Replace `ReadSql` with the text of `OutboxLayoutSql.FreshRead` for SingleTable (`OutboxStorageLayout.cs:115-120`), `LIMIT 100` in place of `$1`. Change the comment to name that member and line, since the harness cannot see the internal.
- [ ] **Step 2:** `PlanSample` records shared blocks hit and read separately (`EXPLAIN (ANALYZE, BUFFERS, FORMAT JSON)`: `Shared Hit Blocks`, `Shared Read Blocks`), sampled every `--sample` seconds, not only at start and end.
- [ ] **Step 3:** The summary prints the number of autovacuum runs seen on the table and refuses to print a verdict when it is below 3 ("not enough vacuum cycles: raise --duration or lower --naptime").
- [ ] **Step 4:** Build (`dotnet build benchmarks/Experiments/e5-autovacuum -c Release`) and smoke-run under a minute with `--duration 30 --naptime 5 --rate 200 --seed-rows 20000`. Expected: a results folder, the refusal message or at least 3 vacuum runs, non-zero hit blocks.
- Correction (review of `c0173a3`): "under a minute" does not hold for the default four processes and three arms (at least six minutes of measurement). The harness README has the short commands.

### Task D2: A pinned-horizon arm for E5

**Files:** as D1.

- [ ] **Step 1:** Add `--pin-seconds N` (default 0): a separate connection runs `BEGIN; SELECT txid_current();` at one third of the run and holds it for N seconds, then rolls back. Record the pin's start and end in the window series.
- [ ] **Step 2:** Add `--claim after-last` as a diagnostic-only second EXPLAIN per sample: the same claim with `AND id > <the highest id whose row is processed>` (one `SELECT max(id) ... WHERE processed_on_utc IS NOT NULL` per sample). This prices the bound of workstream F on the real workload without a library change. Label it "diagnostic, completed-prefix floor": the review notes that the proposal's floor (highest claimed id) differs.
- Correction (review of `c0173a3`): the rows stay diagnostic and print the rows each claim returned; an arm enters the read-p99 comparison only when its runs kept the rate (plan `2026-11-22-review-round3-ef-nested-saves.md`, Task H2).
- [ ] **Step 3:** Smoke-run with `--pin-seconds 10`. Expected: hit blocks of the unbounded claim rise during the pin and fall after it; the bounded sample stays flat.

### Task D3: A single-lane stall arm

**Files:**
- Create: an arm in `benchmarks/Outbox.Gates` (follow the existing arms; `STEPS` and `CHECKS` in `gates.py` are empty and stay empty until the owner decides to gate on it)

E2 pauses the whole broker, so it cannot show whether healthy lanes keep working. This arm stalls one publish and leaves the rest alone.

- [ ] **Step 1:** A stub `IOutboxPublisher` that completes at once, except every N-th message (default 1 in 1,000), which waits `--stall-ms` (default 2,000).
- [ ] **Step 2:** `ConcurrentBatches` 4, open-loop producer at about half of the measured capacity, 512 B payloads. Report `outbox.message_age_at_publish` p50, p99 and p99.9 for the messages that were not stalled, and the count of reads per second.
- [ ] **Step 3:** A second mode `--stall first` that stalls a message of the first batch after an idle period, with a backlog of 10 batches already committed. Report the time from the wake to the first confirmed message of any other batch. This is the measurement for Task E3.
- [ ] **Step 4:** Build and smoke-run under a minute.

---

## Workstream E: Pipeline

Read first: idea 2 of `ideas-review-2026-11-22.md`, and `OutboxPipeline.cs` whole (220 lines).

### Task E1: Pin today's behaviour and correct the documentation claim (ready)

**Files:**
- Test: `Princz.Outbox.Test/TestCases/OutboxDrainAndMetricsTests.cs`

- [ ] **Step 1:** Write `ARowCommittedWhileOneLaneHangs_IsNotClaimedUntilTheHangEnds`, in the style of `OutboxDispatcherWindowTests`: `ConcurrentBatches` 2, a publisher whose first message blocks on a `TaskCompletionSource`, enough rows for one full batch plus one partial; wait until the second lane has exited; insert one more row and signal the notifier; assert it is not published within 500 ms; release the blocked publish; assert it is published afterwards. It passes today and documents the barrier. Mark the assertion that Task E2 flips with a comment.
- [ ] **Step 2:** Report for Task Z1: `docs/performance/options.md:41` ("a slow message delays only its own lane") gets the limit: rows committed after the other lanes went idle wait until the slow batch ends, at most `PublishBatchTimeout`.

### Task E2: The second-to-last lane waits for the notifier (gated: stall arm shows the barrier, owner go)

**Files:**
- Modify: `Princz.Outbox/Outbox/BackgroundService/OutboxPipeline.cs` (class `Drain`), its constructor registration
- Test: `OutboxDrainAndMetricsTests.cs`, `OutboxDispatcherAllocationTests` (bounds must hold unchanged)

**Idea.** While the worker awaits a drain, nobody reads the notifier. Let one lane of the drain do it: a lane whose batch came back partial, while exactly one or more siblings still work and no lane is waiting yet, waits on the notifier instead of exiting, and reads again when woken. The last working lane wakes it when it exits, so the drain always ends. No cancellation source, no timer, no second reader.

**Interfaces:**
- `OutboxPipeline` gets an optional constructor parameter `IOutboxNotifier? notifier = null`; without one, lanes behave as today.
- `Drain` gets `private int _active;` (lanes neither waiting nor exited) and `private bool _waiting;`, both under `_lock`.

Sketch of the lane loop:

```csharp
while (MayRead())
{
    // ... dispatch as today ...
    if (AddOutcomes(result)) continue;
    if (!TryWait()) break;                     // under _lock: notifier present, _active > 1, !_waiting => _waiting = true, _active--
    try { await notifier.WaitAsync(_ct); }
    catch (OperationCanceledException) { break; }   // the host is stopping; the worker handles it
    finally { lock (_lock) { _waiting = false; _active++; } }
}
// lane exit, in the existing finally:
lock (_lock) wake = --_active == 0 && _waiting;
if (wake) notifier.Wake();                     // the waiting lane reads once more and ends the drain
```

Rules that must hold, each with a test:
- **One reader:** at most one lane waits (`_waiting`), and the worker is inside `DrainAsync` meanwhile. Test: 4 lanes, 3 partial at once, exactly one `WaitAsync` call on a counting notifier.
- **The drain ends:** when the stalled batch finishes, the waiting lane wakes, reads once (the wake may have swallowed a real signal, so it must read) and exits. Test: the E1 test with its marked assertion flipped (the late row is published before the hang ends), then the drain completes within a second of the release.
- **Outage and error:** `MayRead()` is checked after every wake; a sibling that records an error and is the last active lane wakes the waiter, which exits without reading. Tests: outage during the wait, error during the wait.
- **Shutdown:** the stopping token ends the wait; `RunAsync` still awaits every lane. Test: stop while one lane hangs and one waits.
- **Sparse traffic unchanged:** a drain whose first batch is partial starts no lanes and never waits. Existing tests cover it; the allocation tests must pass unchanged.
- **Cost:** one extra, usually empty, read at the end of each multi-lane drain.

```csharp
// ponytail: during a stall one lane serves new commits; restart the exited siblings from the waiter if a stalled
// lane plus traffic above one lane's rate shows up in the stall arm.
```

**Alternatives if this falls short:**
1. **Overlapping drains:** the worker does not await the drain; a pipeline-level count caps lanes at `ConcurrentBatches` across drains, and a pipeline-level stop flag replaces `MayRead`. Full throughput during a stall; allocates a `Drain` per overlap, changes what `_totalIterations` and the outage log mean, and needs the allocation bounds re-derived.
2. **Restart siblings from the waiter** (the upgrade the `ponytail:` comment names).
3. **No code:** document the limit (Task E1) and recommend a shorter `PublishBatchTimeout` where one slow route is expected.

**Measurement:** the stall arm of Task D3, current build against the change, non-stalled p99 and p99.9 and reads per second. Not measured until the owner runs it (M8).

### Task E3: Start sibling lanes when the first claim is full (gated: `--stall first` shows the wait, owner go; after E2)

**Idea.** Today lanes start after the first batch has been read, published and saved. If its publish stalls, a known backlog waits behind it. Start the siblings as soon as the first read returns a full batch.

**How, smallest first:**
- **(a) A callback after the claim (recommended):** `OutboxDispatcher.DispatchAsync` gets an optional `Action<int>? claimed` it calls once with the number of rows read. `Drain` passes a cached delegate (`_onFirstClaim ??= OnFirstClaim`) for the first dispatch only; `OnFirstClaim` starts the lanes when the count is at least `BatchSize`. `RunAsync` then starts lanes after the first batch only if the callback did not. The phase deadline and the batch ownership stay inside the dispatcher.
- **(b) Split the dispatcher** into claim and process, and hand the claimed batch to lane 0. Cleaner ownership, larger change: the read needs its own deadline and the chain parameter today doubles as the `ClaimWithSave` switch.

**Rules, each with a test:** a sparse drain still issues exactly one read; lanes started by the callback stop at the same gate on outage or error; a first batch of only unknown types still ends the drain without a tight loop (the siblings read past the locked rows, find known rows or nothing; check `MayHaveMore` and the `outbox.unknown_type` counter); the lane and connection cap is unchanged; the allocation tests pass unchanged.

**Conflict to resolve first:** `ideas-review-2026-11-22.md` refuted "ramping lanes up" because the rule "lanes start after a full batch" was measured. This variant changes the rule to "after a full claim". The owner reruns the Tuning stage that measured the rule, with the arm on and off, before it is adopted.

**If it shows no gain:** drop it; E2 already removes the barrier for rows that arrive later, and a whole-broker stall holds every lane either way.

**Added by the review of `c0173a3`:** the first batch is identified directly (by its first message id), not as "the next publish"; at most `ConcurrentBatches` minus one siblings run while it is active; the siblings are joined before a failure returns; and a test covers a partial batch that releases rows.

---

## Workstream F: Fresh-claim bound (gated on M3)

Read first: section 1 and the appendix of `ideas-review-2026-11-22-second-pass.md`; `docs/storage-layouts.md`.

**What the probe showed (single run, a lead):** an unbounded claim walks every completed index entry that vacuum has not removed: 1,122 buffers in the scan after 290,000 completions, 7,796 on every claim under a pinned horizon, against 12 with `AND id > <last completed id>`.

**Entry condition:** the corrected E5 (Tasks D1, D2) over at least three vacuum cycles with production table options shows buffers per claim growing between vacuums by an amount the owner calls material, or the pinned-horizon arm does. Otherwise take F0 only.

### Task F0: No code

Report for Task Z1: `docs/performance/options.md` gets a note that a database holding an outbox benefits from `autovacuum_naptime` of 5 to 15 s (cluster setting; the table's threshold cannot make vacuum run more often than the naptime), marked "not measured", and that it does nothing against a pinned horizon.

### Task F1: Bound the chained claim by the batch's own last id (first prototype)

**Files:**
- Modify: `Princz.Outbox.Persistence.Npgsql/Outbox/Storage/OutboxStorageLayout.cs` (a new member `FreshReadAfter`, both layouts), `NpgsqlOutboxCommands.cs:70-152` (`_nextClaimSql` and its parameters), `NpgsqlOutboxReadBatch.cs:100-151`
- Test: `OutboxLayoutTests`, the store contract tests, both layouts

**Idea.** Keep all state inside the batch: the save that claims the lane's next batch adds `AND id > $2`, where `$2` is the highest id of the batch being saved. No store-level state, no interface change, no shared bound to reset. It applies with `ClaimWithSave` only; direct reads stay unbounded.

Liveness, inside the store:
- A bounded claim that returns fewer than `batchSize` rows is topped up in the same transaction by a second statement, the same claim with `AND id <= $2` and `LIMIT batchSize - n`. It costs one more round trip only when the lane reaches the end of the backlog. (SKIP LOCKED does not skip rows this transaction locked, hence `<=` and not an unbounded repeat.)
- Every K-th chained claim of a batch chain is unbounded (K = 64 to start), so a row that commits late, is replayed or was released by another lane or instance waits at most K batches of one lane during a continuous backlog. Carry the counter from batch to batch.
- A batch that released rows chains nothing today, so its lane's next read is a direct, unbounded one.

- [ ] Tests first: (1) rows with ids below the bound inserted after the first claim are claimed by the top-up when the bounded claim is partial; (2) the same rows are claimed within K batches when the bounded claims stay full; (3) a row replayed through `ReplayAsync` with an old id is claimed without a notifier signal within K batches; (4) rows locked by a second store instance are skipped and claimed after it releases them; (5) an empty bounded claim does not return `EmptyOutboxReadBatch.Instance` before the top-up ran; (6) `DeleteInline` flags of the topped-up rows are right; (7) the batch-order walk in `RequireOwned` still accepts a batch whose rows are not in id order.
- [ ] Control for measurement: a harness wrapper or the `ClaimWithSave` off row, per the benchmark rules (`docs/performance/benchmark-rules.md`).
- [ ] Deterministic metric: `pg_stat_statements` `shared_blks_hit / calls` of the chained claim.

### Task F2: A store-level bound shared by lanes (only if F1 leaves a measured gap)

The design of the second-pass report: the store keeps the highest id it has claimed; every read of the process uses it; an unbounded read happens at the start of a drain, after any batch that released rows or ended without a save, after a partial bounded read, and at least every N seconds. Gains over F1: it covers `ClaimWithSave` off, and lanes stop walking over each other's locked rows.

Requirements the review added, each a test:
- A reset must reject results of claims already in flight (an epoch number read with the bound and compared on return).
- A bounded empty or partial result must be followed by a real unbounded read before a lane ends, including the chained sentinel.
- `ReplayAsync` resets the bound.
- Two instances; `ClaimWithSave` on and off; unknown types at the head.
- Under partitioning, count locks per partition from `pg_locks` during a bounded claim; do not infer them from the plan (pruning at execution start can still leave locks on pruned partitions).

**If neither holds up:** F0, and an alert on `n_dead_tup` of the outbox table and on the age of the oldest `backend_xmin`.

**Do not confuse with** the rejected watermark completion: here the row state stays and the bound only orders the reads.

---

## Workstream G: Confluent `linger.ms` default (gated on M6)

**Files:** `Princz.Outbox.Transport.Kafka/Outbox/BackgroundService/KafkaOutboxPublisher.cs:177-191`.

**Change, after the owner's decision:** beside the `message.timeout.ms` default, set `linger.ms` to `"0"` when the caller set neither `linger.ms` nor `queue.buffering.max.ms`. Test: a config without either gets `0`; a config with either keeps its value (`KafkaOutboxPublisherTests`).

**Decision rule (first report, tightened by the review):** flip when the `linger0` rows win msg/s with ranges that do not overlap at both a sparse and a saturated rate, with idempotence, acks and caller overrides held constant, and broker CPU per message and produce request size do not regress materially. Read `outbox.transaction_duration` p99 for the lock hold.

**Variations:** `linger.ms = 1` as a middle arm if 0 wins sparse and loses saturated; leave the default and document `linger.ms = 0` for latency-bound outboxes if the result is mixed.

## Workstream H: Split COPY writer (gated on M7)

**Files:** `OutboxStorageLayout.cs:316-323` (new member `InsertStateRows`), `NpgsqlOutboxUnitOfWork.cs:117,132-155`.

**Change:** keep the COPY for the records; send the state rows as one positional batch command, `INSERT INTO outbox.outbox_message_state (id) SELECT * FROM unnest($1::uuid[])`, filled from a pooled id buffer; delete the second COPY. 5 round trips become 4. Allowing `CommitWithInsert` for Split Copy (5 to 3) is a separate owner decision; if taken, add tests for a failing state insert and for a lost commit acknowledgment.

**Entry condition:** the E12 copy cells, never reported, priced with `--delay` 0.5 ms. On localhost one round trip of about 0.1 ms is noise.

**If it shows nothing at remote round-trip times:** drop it; record it in the refuted list.

## Workstream I: AMQP 1.0 send gate, micro only (ready)

### Task I1: N25

**Files:**
- Create: `Princz.Outbox.Benchmark/Benchmarks/Micro/Amqp10SendGateBenchmarks.cs`

- [ ] Class `N25_Amqp10SendGate`: Control takes and releases a DotNext 6.12.1 `AsyncReaderWriterLock` read lock; candidate `CountThenCheck` is the 0.9.1 protocol (`RabbitMqOutboxPublisher.cs:96-106, 230-261`). Run single-threaded and with 4 and 8 contending threads. `[MemoryDiagnoser]`.
- [ ] Dry run as in Task C1 with `*N25*`.
- [ ] Report for Task Z1: the `micro.py` `ITEMS` line.

The library change (port of N17 to `RabbitMqAmqp10OutboxPublisher`) stays out until this micro says "apply" in CI **and** a transport profile shows the lock in the samples; the review asks for concurrent isolated-send, cancellation and dispose tests before the swap. Expected gain is tens of nanoseconds per message on a path that waits for a round trip.

---

## Workstream K: Complexity cuts

From a read-only audit of the fourteen library projects for code that can go (scope: over-engineering only, not bugs or speed). Each item was checked by search across the repository in the audit; none was re-verified line by line for this plan, so the first step of each is to confirm the callers named. The audit found no unused types, options, logger messages or instruments, and no internal interface with a single implementation.

Already covered above: the `Faulted` mechanism of the EF interceptor (Task A1 removes its 32 lines and keeps the suppression case, which a direct `FinishSave` at the throw would drop), the pooled Wolverine holder (Task B1), the second Kafka array (Task C2).

| Id | Cut | Where | Needs | Size |
|---|---|---|---|---|
| K1 | Delete the `Lanes` dispatch-connection mode; `Pooled` stays. E10 measured no end-to-end read difference. Review of `c0173a3`: removal also drops public registration signatures (a binary break for callers that omitted the optional argument), and keeping Lanes has a cost of its own (held lanes bypass `Connection Lifetime`; a failed lane clears the pool). `OutboxDispatchConnections`, the `connections` parameters, `IOutboxDispatchSession` and `NewSave(keepConnection:)` go with it. | `Princz.Outbox.Persistence.Npgsql/Outbox/Storage/NpgsqlLaneOutboxStore.cs`, the two service-collection extensions, `NpgsqlOutboxStore.cs:515-523`, `NpgsqlOutboxCommands.cs:86,98,267`; harnesses e3, e4, e8, e10, e12, Comparisons, Tuning | owner: a public enum and a documented option; breaking, release note | about 175 lines |
| K2 | Replace `ByteAether.Ulid` with `Guid.CreateVersion7()`; the Abstractions package then has no dependency. | `Princz.Outbox.Abstractions/Utils/OutboxMessageIds.cs` | owner, and a measurement first: ULID generation was tuned (10.2 ns per id) and `GuidBenchmark.cs:31` already has a `MicrosoftGuidVersion7` arm with no recorded verdict | 8 lines, 1 package |
| K3 | `AsyncExclusiveLock` to `SemaphoreSlim(1,1)` in the RabbitMQ 0.9.1 publisher. Together with the AMQP 1.0 port (workstream I) it removes `DotNext.Threading` from both transports. | `RabbitMqConfirmedChannel.cs:35,68`, `RabbitMqOutboxPublisher.cs:406,436` | a micro arm: `SemaphoreSlim.WaitAsync` allocates under contention, the DotNext lock does not; taken once per send run | 0 lines, 1 package with I |
| K4 | Delete `MessageTypeHelper.ClearCache` and the generation stamp that exists for it; only a test calls it, and `Add` forbids rebinding an id. | `Princz.Outbox/Utils/MessageTypeHelper.cs:15-17,20-23,35-42,75-84`, `MessageTypeHelperTests.cs:45,52` | nothing; check that no other test relies on clearing between cases | 12 lines plus a 30-line test class |
| K5 | Remove the unused `CommunityToolkit.Diagnostics` reference of the RabbitMQ project; replace the single call in MemoryPack (`MemoryPackOutboxSerializer.cs:19`) and the nine in Zstd with plain throws, which drops the package from those two. | the csproj files and the two serializers | nothing for RabbitMQ. For MemoryPack and Zstd, note that `977238d` restored a plain throw in MessagePack for the same reason; cold paths only | 4 package edges |
| K6 | Delete `OutboxWriterLifetime.Operation` and `BeginDispose()`, kept only for the N20 control arm and a producer prototype. | `OutboxWriterLifetime.cs:12-17,39-40`, `PersistenceBenchmarks.cs:148-157`, `benchmarks/Outbox.ProducerComparison/ArrayCommitPrototype.cs:61-102` | owner: N20 is a measurement control; the arms would carry their own copy | 8 lines |
| K7 | `OutboxWireText.TypeNameUtf8`: `Encoding.UTF8.GetBytes(TypeName(id))` instead of `Utf8Formatter` with a stackalloc; it runs once per type id. | `Princz.Outbox/Outbox/Storage/OutboxWireText.cs:35-40` | nothing | 4 lines |
| K8 | Inline `OutboxThrowHelper` (two callers, both dispose paths). | `Princz.Outbox/Utils/OutboxThrowHelper.cs`, `RabbitMqOutboxPublisher.cs:733`, `RabbitMqAmqp10OutboxPublisher.cs:490` | check first why `977238d` restored this file instead of deleting it | 10 lines |

Order by value: K1 is most of the total and is the only one that changes what users can configure. K4, K5 (RabbitMQ line) and K7 need no decision and no measurement. Total possible: about 280 lines and one package (two with K3 and I).

---

## Workstream M: Owner measurements

| Id | Run | Decides |
|---|---|---|
| M1 | CI micro run (`[benchmark-micro]`) for N23, N24 (after C1), N25 | C2, C3, I |
| M2 | The e15 dispatch rerun, open since the allocation handover | whether `8c20985` moved dispatch at all |
| M3 | Corrected E5 (D1, D2): default naptime and 15 s, at least three vacuum cycles, production table options, one run with `--pin-seconds 30`; read hit and read blocks per claim, `outbox.read_duration` p50 and p99 | F |
| M4 | The matched one-message path: reproduce 3.32 ms publish and 2.07 ms save at 20 orders/s first, then 100/s; per-batch wall times for publish and confirm, continuation scheduling, PostgreSQL execution and commit; `dotnet-trace` CPU samples; `pg_stat_statements` for server time (its remainder against the span mixes network and client and cannot split them) | where the next work goes; do this before more micro work |
| M5 | One end-to-end row pair under Workstation and Server GC, DATAS on and off stated (`DOTNET_gcServer`, `DOTNET_GCDynamicAdaptationMode`), CPU quota recorded | whether allocation leads are worth more than their bytes; NATS and MassTransit items below |
| M6 | Existing linger rows, sparse and saturated | G |
| M7 | E12 copy cells with `--delay` 0.5 ms | H |
| M8 | Stall arm (D3), both modes, current build and E2 or E3 builds | E2, E3 |

## Parked, with the condition that reopens each

- **NATS PubAck struct parser** (first report, idea 5): about 85 B per message. Reopen if M5 shows allocation moving msg/s under the production GC mode, or if allocation stacks name the parser. Then micro `N27_NatsPubAckParse` first (N26 is the K3 lock arm), run over recorded success, duplicate, unknown fields, escaped stream name, empty and malformed replies against the client's parser.
- **MassTransit trace-parent Activity only with listeners** (idea 6): about 328 B per traced row on hosts without a listener. Reopen as above. The review's caution stands: a probe source with the same name can get a different listener decision than MassTransit's own source.
- **Mark processed and drop the inline payload** (second pass, idea 4): mixed result; total WAL was level (1,420 against 1,493 B/row). Reopen only if the owner wants processed history without payload; then an E12 arm at 30 s and 5 min checkpoints, each arm from an identical starting relation.
- **Compact completion receipts** (external review, concept 3): `DELETE ... RETURNING` into a small receipts table in the same transaction. Needs a real audit requirement and a query contract; adds a table, indexes and a migration. Reopen with that requirement.
- **Instance-local type eligibility** (concept 2): filter the claim by the types this worker can publish, so a head of unknown types does not stop its drain during a rolling deploy. Reopen when a deployment shows the `outbox.unknown_type` counter with a stalled drain. E3 softens the same case. Note for whoever picks it up: a type registry is not enough where routes decide eligibility (Wolverine), and under Split the filter needs a join before the LIMIT.
- **Saving by `ctid`:** refuted by probe; in the refuted list.

---

## Task Z1: Integration (after the workstreams that ran)

**Files:** `docs/performance/release-notes.md`, `docs/performance/options.md`, `README.md`, `benchmarks/Outbox.Micro/micro.py`, `docs/performance/ideas-review-2026-11-22-second-pass.md`, `docs/handover-2026-11-22-allocation-review.md`.

- [ ] Release notes: the EF behaviour changes of A1 to A3 (a failed save now detaches the outbox entities at once after a concurrency exception; a save answered by an interceptor keeps its messages pending; the "already in progress" change if A-3 went with (a)); the Wolverine change of B1; whatever C2 decided; each gated item that went in, marked "not measured".
- [ ] `options.md:41` wording from E1; the naptime note from F0.
- [ ] `micro.py`: N24 status, N25 line, N23 removal if C3 ran. Run the test file beside `micro.py` (19 tests at `8e043cd`).
- [ ] Corrections to earlier documents: second-pass report section 3 (a Worker template does not enable Server GC by itself; ASP.NET Core does) and section 4 (the 93% is incremental file growth in that sequence of arms, not retained size); allocation handover section 2 (the `ponytail:` claim about a duplicate write was wrong, replaced by A1).
- [ ] Build the solution; run the whole suite on SingleTable and with `OUTBOX_TEST_LAYOUT=Split`; build the harnesses that use a changed member (`Outbox.Gates`, `e5-autovacuum`, `Princz.Outbox.Benchmark`, and `Outbox.Tuning`, `e12-split-layout` if F or H ran).
- [ ] Final report: what ran, what did not, what is still "not measured".

## Owner decisions collected

| Id | Question | Recommendation |
|---|---|---|
| A-3 | Stale attempt: heal, document, or both | heal (a) |
| C-1 | Second Kafka payload array: keep or drop | drop unless Burst or Skewed gain in CI |
| E-2 | In-drain wait: implement after M8 shows the barrier | yes if the non-stalled p99 moves |
| E-3 | Lanes on a full claim: changes a measured rule | only after the Tuning stage is rerun |
| F | Claim bound: F0, F1 or F2 | decide from M3; F1 before F2 |
| G | `linger.ms` default | decide from M6 |
| H | Split COPY state rows; `CommitWithInsert` for Split Copy | decide from M7; the commit option separately |
| K1 | Delete the `Lanes` connection mode (public option) | yes, E10 found no difference; breaking |
| K2, K3, K6 | Ulid package, DotNext lock, N20 control members | **Decided 2026-11-22:** K2 keep ULID (closed); K3 keep the DotNext lock, micro `N26_RabbitMqSendLock` built; K6 open |
| Merge | Hold `977238d` until A1 and A2 are in | yes |
