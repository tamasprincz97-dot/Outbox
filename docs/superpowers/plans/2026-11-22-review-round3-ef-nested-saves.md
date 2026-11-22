# Review round 3: EF nested saves, Kafka scratch, harness and handover fixes

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Close the findings of the review of `c0173a3`: three ways the EF interceptor loses or misplaces outbox events around nested and suppressed saves, one Kafka array-reuse regression, and the harness and handover corrections.

**Architecture:** The interceptor stops trusting counts and callbacks it cannot attribute. An attempt ends as saved only on evidence that EF wrote its rows; a save that an earlier interceptor answered is counted so that its callback is not taken for the attempt's own. Everything else is small and independent.

**Tech Stack:** .NET 10, EF Core 10.0.8, Npgsql 10.0.3, Confluent.Kafka 2.16.0, xUnit with Testcontainers.

**Spec:** the review of `c0173a3` (text and probes copied into this plan; the originals were in a temporary checkout), `docs/handover-2026-11-22-review-fixes-round2.md` on the feature branch, and `docs/superpowers/plans/2026-11-22-review-fixes-and-perf-backlog.md`.

**Assumption to confirm with the owner before Task A1:** fix forward. The alternative is to restore `OutboxSaveChangesInterceptor.cs` and its tests from `8e043cd`; that removes findings 1 and 2 and brings back the two failures the first review reproduced (the lock timeout when a second context saves in the flow, the suppressed retry that drops events). Finding 3 exists on both.

## Where to work

- Branch `feat/masstransit-wolverine-interop` at `c0173a3`. The reviewer's live query found origin at the same commit.
- The main checkout `C:\Users\tamas\source\repos\Outbox` is on another branch with uncommitted work. Do not switch it. Create a worktree outside the repository folder: `git worktree add C:\Users\tamas\source\repos\Outbox-wt\review-round3 feat/masstransit-wolverine-interop`.
- This plan file is untracked in the main checkout. Copy it into the worktree's `docs/superpowers/plans/` so it is part of the change.

## Global Constraints

- Commit only when the owner asks; one commit unless they ask for a split; stage explicit paths; no attribution lines. No push, no pull request without the owner's word.
- A run longer than about a minute (harness, experiment, BenchmarkDotNet beyond a dry job) is the owner's.
- Docker: only containers whose name starts with `outbox-`.
- Build: `dotnet build Princz.Outbox.sln -c Release -nologo -v q`.
- Tests: `dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release --filter "FullyQualifiedName~<Class>"`, then the same with `OUTBOX_TEST_LAYOUT=Split` for workstream A.
- Library style: no `ConfigureAwait(false)`; a deliberate shortcut gets `// ponytail: <the limit>, <when to upgrade>`.
- `docs/performance/release-notes.md`, `docs/performance/options.md`, `README.md`, `CLAUDE.md`, the handover and the earlier plan are edited only in Task D1. Workstreams return their text in their report.

## Review Focus

1. A nested `SaveChanges` that an earlier interceptor answers must not detach the outer save's outbox rows (Task A1).
2. A nested save that throws before EF's `try` and is swallowed must not have its messages marked as saved by the outer save (Task A1).
3. A suppressor that returns a positive count must not consume messages (Task A1).
4. An interceptor that throws from `SavedChanges` after EF wrote the rows must not make the retry write the same ids again (Task A2).
5. A nested save that fails for real inside the outer save's `SavingChanges`, is swallowed, and is followed by a successful outer save must not commit business rows without their outbox rows (Task A3).

## Workstreams

| Id | Work | Owns | State |
|---|---|---|---|
| A | EF interceptor | `Princz.Outbox.Persistence.EFCore/EFCore/OutboxSaveChangesInterceptor.cs`, `Princz.Outbox.Test/TestCases/OutboxInterceptorLifecycleTests.cs` | ready, blocks the release |
| B | Kafka scratch | `Princz.Outbox.Transport.Kafka/Outbox/BackgroundService/KafkaDelivery.cs`, `Princz.Outbox.Test/TestCases/KafkaMessageScratchTests.cs` | ready |
| H1 | Stall arm timing | `benchmarks/Outbox.Gates/StallArm.cs`, its README section | ready |
| H2 | E5 validity check | `benchmarks/Experiments/e5-autovacuum/**` | ready |
| H3 | Micro registry, E10 cleanup | `benchmarks/Outbox.Micro/micro.py` and its test file, `benchmarks/Experiments/e10-pooled-vs-lanes/Program.cs` | ready |
| D | Documents | the shared files above | last |

A, B, H1, H2 and H3 touch disjoint files and can run at the same time.

---

## Workstream A: EF interceptor

### What is wrong

`FinishSave` ends whichever attempt is open on the context and decides "saved" from a count. EF gives a callback no save identity, a suppressor can return any count, and nested saves on one context interleave their callbacks.

| Finding | Sequence | What happens at `c0173a3` |
|---|---|---|
| 1 | Interceptors: suppressor, outbox, a third one that calls `SaveChanges` again from `SavingChanges`. The suppressor answers the nested call with 0. | The nested `SavedChanges` arrives with count 0 while the outer attempt is open; the attempt ends as failed and its entities are detached. The outer write commits the product without its outbox row. Passed at `8e043cd`. |
| 2 | Interceptors: audit (saves again from `SavedChanges`, catches), outbox, one that throws in `SavingChanges` during the nested call. | The nested attempt stays open; the outer `SavedChanges` passes its own count and the nested messages are marked saved while their entities are still `Added`. A context discarded after the save loses them. Passed at `8e043cd`. |
| 3 | A suppressor registered after the outbox interceptor returns `SuppressWithResult(2)` with two outbox rows tracked. | The count guard passes; both messages are consumed, nothing is written. Fails at `8e043cd` too. |

### The rules that replace the count guard

1. **Evidence.** An attempt ends as saved only when EF wrote and accepted its rows: its first outbox entity is `Unchanged`. One save writes all of an attempt's rows or none, so one entity is enough. When the save ran with `acceptAllChangesOnSuccess: false`, entities stay `Added` after a real write, so only then the saved count decides.
2. **A suppressed save is counted.** When the outbox `SavingChanges` sees `result.HasResult` while an attempt is open, EF still owes one terminal callback for that save. The attempt counts it, and that callback is swallowed (it may end the attempt as saved if the evidence is there; it never ends it as failed).
3. **One terminal callback per save.** Success and failure come from the `DbContext.SavedChanges` and `DbContext.SaveChangesFailed` events, cancellation from the interceptor's `SaveChangesCanceled`. The interceptor's `SaveChangesFailed` overrides are deleted, because EF calls them and raises the event for the same failure, which would break the count of rule 2.
4. The interceptor's own `SavedChanges` stays as an early exit: if the evidence is there, the attempt ends as saved at once, in registration order, as today.

Verified against EF Core `DbContext.cs` (tag v10.0.0; the repository pins 10.0.8): `SavedChanges?.Invoke` follows the interceptors' `SaveChangesCompleted`; the concurrency catch raises only the `SaveChangesFailed` event; the general catch calls the interceptor and then raises the event; cancellation calls only the interceptor's `SaveChangesCanceled`; `SavedChangesEventArgs` carries `AcceptAllChangesOnSuccess` and `EntitiesSavedCount`.

### Task A1: Evidence and the suppressed-save count

**Files:**
- Modify: `Princz.Outbox.Persistence.EFCore/EFCore/OutboxSaveChangesInterceptor.cs`
- Test: `Princz.Outbox.Test/TestCases/OutboxInterceptorLifecycleTests.cs`

**Interfaces (all private):**
- `SaveAttempt.SuppressedSaves` (`int`), `SaveAttempt.FirstEntry` (`EntityEntry<OutboxMessageEntity>?`), `SaveAttempt.OnSaved` (`EventHandler<SavedChangesEventArgs>?`)
- `static bool IsWritten(SaveAttempt attempt)` replaces `IsWritten(DbContext, SaveAttempt)`
- `static void NoteSuppressedSave(DbContext? dbContext)`
- `static int FinishIfWritten(DbContext? dbContext)`
- `static int EndSave(DbContext? dbContext, SavedChangesEventArgs? saved)`
- `void OnSavedChanges(object? sender, SavedChangesEventArgs e)` with a cached delegate field `_onSavedChanges`
- `FinishSave(DbContext?, bool succeeded)` loses its `written` parameter

- [ ] **Step 1: Add the three reproducing tests and the helper changes**

Helper changes: `SuppressSave` gets `public int SuppressedCount { get; init; }` and returns `SuppressWithResult(SuppressedCount)`; `ThrowOnceInSavingChanges` gets `public bool Enabled { get; set; } = true;` and throws only when `Enabled && _throw`.

```csharp
[Fact]
public async Task SuppressedNestedSave_DoesNotDetachTheOuterSavesOutboxRows()
{
    await ResetAsync();
    var suppressor = new SuppressSave();
    var nested = new SaveInSavingChanges();
    using var context = new FirstMicroserviceDbContext(new DbContextOptionsBuilder<FirstMicroserviceDbContext>()
        .UseNpgsql(TestDbContextFactory.ConnectionString)
        .AddInterceptors(suppressor, new OutboxSaveChangesInterceptor(TestDataFactory.JsonOutboxSerializer, TimeProvider.System), nested)
        .Options);
    nested.Run = async ct =>
    {
        suppressor.Suppress = true;
        try { Assert.Equal(0, await context.SaveChangesAsync(ct)); }
        finally { suppressor.Suppress = false; }
    };
    context.Products.Add(new Product { Id = 91, Name = "committed" });
    OutboxSaveChangesInterceptor.AddPendingMessage(context, Message("outer"));
    await context.SaveChangesAsync();

    using var check = TestDbContextFactory.CreateDbContext();
    Assert.True(await check.Products.AnyAsync(product => product.Id == 91));
    Assert.Equal(new[] { "outer" }, await ReadNamesAsync());
}

[Fact]
public async Task SwallowedNestedFailure_KeepsItsMessagesForTheRetry()
{
    await ResetAsync();
    var audit = new SaveAgainInSavedChanges();
    var thrower = new ThrowOnceInSavingChanges { Enabled = false };
    using var context = new FirstMicroserviceDbContext(new DbContextOptionsBuilder<FirstMicroserviceDbContext>()
        .UseNpgsql(TestDbContextFactory.ConnectionString)
        .AddInterceptors(audit, new OutboxSaveChangesInterceptor(TestDataFactory.JsonOutboxSerializer, TimeProvider.System), thrower)
        .Options);
    var nestedThrew = false;
    audit.OnSaved = async ct =>
    {
        OutboxSaveChangesInterceptor.AddPendingMessage(context, Message("nested"));
        thrower.Enabled = true;
        try { await context.SaveChangesAsync(ct); }
        catch (InvalidOperationException e) when (e.Message == "probe") { nestedThrew = true; }
        finally { thrower.Enabled = false; }
    };
    OutboxSaveChangesInterceptor.AddPendingMessage(context, Message("outer"));

    await context.SaveChangesAsync();
    Assert.True(nestedThrew);
    Assert.Equal(new[] { "outer" }, await ReadNamesAsync());
    context.ChangeTracker.Clear();
    await context.SaveChangesAsync();
    Assert.Equal(new[] { "nested", "outer" }, await ReadNamesAsync());
}

[Fact]
public async Task SaveAnsweredWithAPositiveCount_KeepsAmbientAndBoundMessages()
{
    await ResetAsync();
    var suppressor = new SuppressSave { Suppress = true, SuppressedCount = 2 };
    using var context = CreateContext(suppressor); // registered after the outbox interceptor
    OutboxSaveChangesInterceptor.AddPendingMessage(Message("ambient"));
    OutboxSaveChangesInterceptor.AddPendingMessage(context, Message("bound"));

    Assert.Equal(2, await context.SaveChangesAsync());
    Assert.Empty(await ReadNamesAsync());
    Assert.Empty(context.ChangeTracker.Entries<OutboxMessageEntity>());

    suppressor.Suppress = false;
    await context.SaveChangesAsync();
    Assert.Equal(new[] { "ambient", "bound" }, await ReadNamesAsync());
}

/// <summary>Runs a callback from its first SavingChanges, after the outbox interceptor has built its attempt.</summary>
private sealed class SaveInSavingChanges : SaveChangesInterceptor
{
    private bool _invoked;
    public Func<CancellationToken, Task> Run { get; set; } = _ => Task.CompletedTask;

    public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
        InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        if (!_invoked)
        {
            _invoked = true;
            await Run(cancellationToken);
        }
        return result;
    }
}
```

- [ ] **Step 2: Run the class and see the three fail**

Run: `dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release --filter "FullyQualifiedName~OutboxInterceptorLifecycleTests"`
Expected: the first finds the product and no outbox row; the second ends with only `outer`; the third ends with an empty outbox. Everything else passes.

- [ ] **Step 3: Implement**

`SaveAttempt` gets the three members. In the loop of `AddPendingMessages` that adds the entities: `var entry = outboxContext.OutboxMessages.Add(entity); attempt.FirstEntry ??= entry;`. Where the attempt is stored, also subscribe the success event:

```csharp
state.Attempt = attempt;
dbContext.SaveChangesFailed += OnSaveChangesFailed;
attempt.OnSaved = _onSavedChanges ??= OnSavedChanges;
dbContext.SavedChanges += attempt.OnSaved;
```

`FinishSave` unsubscribes both (`if (attempt.OnSaved is { } onSaved) dbContext.SavedChanges -= onSaved;`) and loses the `written` parameter, the count guard and its `ponytail:` comment.

```csharp
/// <summary>True when EF wrote and accepted the attempt's rows. One save writes all of them or none, so the first decides.</summary>
private static bool IsWritten(SaveAttempt attempt) => attempt.FirstEntry is { State: EntityState.Unchanged };

// A save that an earlier interceptor answered writes nothing, and EF still ends it with one callback. While an attempt
// is open that callback is not the attempt's own, so it is counted here and swallowed in EndSave.
// ponytail: a later interceptor that throws in SavingChanges of that suppressed save leaves the count one too high; the
// attempt's own callback is then swallowed, which still ends it as saved on evidence and otherwise leaves it to the
// context's next save. Track save frames if that shows up.
private static void NoteSuppressedSave(DbContext? dbContext)
{
    if (dbContext is null || !Contexts.TryGetValue(dbContext, out var state)) return;
    lock (state)
    {
        state.ResetForLease(dbContext.ContextId);
        if (state.Attempt is { } attempt) attempt.SuppressedSaves++;
    }
}

/// <summary>Ends the attempt as saved when EF has written its rows; otherwise leaves it for the save's terminal callback.</summary>
private static int FinishIfWritten(DbContext? dbContext)
{
    if (dbContext is null || !Contexts.TryGetValue(dbContext, out var state)) return 0;
    lock (state) return state.Attempt is { } attempt && IsWritten(attempt) ? FinishSave(dbContext, succeeded: true) : 0;
}

/// <summary>
/// A save's terminal callback: EF's SavedChanges or SaveChangesFailed event, or a cancellation. <paramref name="saved"/> is
/// null for a failure. Saved needs evidence: the rows are Unchanged, or the save kept them Added on purpose
/// (acceptAllChangesOnSuccess false) and reports at least as many saved entities as the attempt added.
/// </summary>
private static int EndSave(DbContext? dbContext, SavedChangesEventArgs? saved)
{
    if (dbContext is null || !Contexts.TryGetValue(dbContext, out var state)) return 0;
    lock (state)
    {
        if (state.Attempt is not { } attempt) return 0;
        var written = IsWritten(attempt);
        if (attempt.SuppressedSaves > 0)
        {
            attempt.SuppressedSaves--;
            return written ? FinishSave(dbContext, succeeded: true) : 0;
        }
        // ponytail: with acceptAllChangesOnSuccess false a suppressor that returns a count this large still looks like a
        // save; nothing in EF's callbacks tells the two apart.
        written |= saved is { AcceptAllChangesOnSuccess: false } && saved.EntitiesSavedCount >= attempt.AddedMessages.Count;
        return FinishSave(dbContext, written);
    }
}
```

Callbacks:

```csharp
// both SavingChanges overrides
if (result.HasResult) NoteSuppressedSave(eventData.Context);
else AddPendingMessages(eventData.Context);

// both SavedChanges overrides (the interceptor's)
SignalOrDefer(eventData.Context, FinishIfWritten(eventData.Context));

private void OnSavedChanges(object? sender, SavedChangesEventArgs e)
{
    var context = (DbContext)sender!;
    SignalOrDefer(context, EndSave(context, e));
}

private static void OnSaveChangesFailed(object? sender, SaveChangesFailedEventArgs e) => EndSave((DbContext)sender!, saved: null);

// both SaveChangesCanceled overrides
EndSave(eventData.Context, saved: null);
```

Delete the interceptor's `SaveChangesFailed` and `SaveChangesFailedAsync` overrides. The heal in `AddPendingMessages` keeps its logic and calls `IsWritten(open)`. Update the comment above `OnSaveChangesFailed` and the heal comment so they describe the rules above.

- [ ] **Step 4: Run the class on both layouts**

Run the Step 2 command, then with `OUTBOX_TEST_LAYOUT=Split`. Expected: all pass, including `NestedSaveFromEarlierInterceptorsSavedChanges_WritesEachMessageOnce` with two notifier signals, `SaveAnsweredByLaterInterceptor_KeepsAmbientAndBoundMessages`, the concurrency tests and `ContextBoundMessage_Buffered_AllocatesNoObjectPerMessage`.

- [ ] **Step 5: Add the two remaining coverage tests** the review asked for

- `SuppressedNestedSave_FromSavedChangesOfAnEarlierInterceptor_LeavesTheOuterSaveSaved`: suppressor first, then an audit interceptor that saves again from `SavedChanges` with the suppressor on, then the outbox interceptor. One row, one notifier signal.
- `SyncSuppressedNestedSave_DoesNotDetachTheOuterSavesOutboxRows`: the sync twin of the first test (`SaveInSavingChanges` gets a sync override).

**If a step does not hold:**
- A test that expects the attempt to end inside the interceptor's `SavedChanges` rather than at the event: check its interceptor order; rule 4 keeps the early exit for the written case, so only a not-written case can move.
- `FirstEntry.State` not `Unchanged` after a real save in some provider path: fall back to `dbContext.Entry(attempt.AddedMessages[0]).State` and report it.
- If the events prove unusable (a pooled-context case fails): keep the interceptor callbacks and take alternative 2 below.

**Alternatives, in order:**
1. Frames instead of a count: give each `SaveChanges` call that reaches the interceptor a frame and attribute callbacks to the top frame. It also covers Task A3 without a flag, and costs a leak-tolerant stack.
2. No events: decide in the interceptor's `SavedChanges` from the entity state only and treat `Added` as "not written". This breaks the documented `acceptAllChangesOnSuccess: false` retry pattern (rows written, messages released, the retry writes the same ids), so it needs the owner's word.
3. Restore the interceptor of `8e043cd` (see the assumption at the top).

### Task A2: An interceptor that throws from `SavedChanges` after the rows were written

**Files:** as Task A1, after it.

- [ ] **Step 1: Write the test**

```csharp
[Fact]
public async Task EarlierInterceptorThrowsInSavedChanges_TheRetryDoesNotWriteTheMessageAgain()
{
    await ResetAsync();
    var thrower = new ThrowOnceInSavedChanges();
    using var context = new FirstMicroserviceDbContext(new DbContextOptionsBuilder<FirstMicroserviceDbContext>()
        .UseNpgsql(TestDbContextFactory.ConnectionString)
        .AddInterceptors(thrower, new OutboxSaveChangesInterceptor(TestDataFactory.JsonOutboxSerializer, TimeProvider.System))
        .Options);
    OutboxSaveChangesInterceptor.AddPendingMessage(Message("ambient"));
    OutboxSaveChangesInterceptor.AddPendingMessage(context, Message("bound"));
    await Assert.ThrowsAsync<InvalidOperationException>(() => context.SaveChangesAsync());
    Assert.Equal(new[] { "ambient", "bound" }, await ReadNamesAsync());

    await context.SaveChangesAsync();
    using var other = CreateContext();
    await other.SaveChangesAsync();
    Assert.Equal(new[] { "ambient", "bound" }, await ReadNamesAsync());
}
```

`ThrowOnceInSavedChanges` throws `new InvalidOperationException("probe")` from its first `SavedChangesAsync` and passes `result` through afterwards.

- [ ] **Step 2: Run it.** With Task A1 in place it should pass: the failure event finds the rows `Unchanged` and ends the attempt as saved. If it fails with 23505, the evidence check is missing on the failure path; fix `EndSave`. Record in the report whether it failed at `c0173a3` (expected: yes, the failure callback detached and released rows that were written).

### Task A3: A real nested failure inside the outer save's `SavingChanges`

**Files:** as Task A1, after A2. From reasoning, not reproduced: write the test first and stop if it passes.

- [ ] **Step 1: Write the test** `NestedSaveFailsInSavingChangesAndIsSwallowed_TheOuterSaveStillWritesItsOutboxRows`: interceptors outbox, `SaveInSavingChanges` and the existing `CancelFirstCommand(cancellation)`. The callback calls `context.SaveChangesAsync(cancellation.Token)` and catches `OperationCanceledException`; the token must not be canceled before the call, or the outbox interceptor throws before it touches the attempt and the test proves nothing. `CancelFirstCommand` cancels during the nested save's first command, so the nested save fails inside EF's `try`. The outer save has a product and a bound message and uses no token. Assert the product and the outbox row are both there, and that the callback did catch the cancellation.

- [ ] **Step 2: Run it.** Expected at this point: the product without its outbox row. The nested call heals the outer attempt as failed and rebuilds it as its own; its failure detaches the rebuilt rows; the outer write then has no outbox rows.

- [ ] **Step 3: Implement.** `SaveAttempt.Enclosed` (`bool`), set on an attempt that `AddPendingMessages` builds right after ending a not-written attempt as failed: the save that owned the old attempt may still write. In `EndSave`, before `FinishSave(dbContext, written)`:

```csharp
// The save that built this attempt took it over from one that may still write. Its rows stay tracked for that save.
// ponytail: after a throw before EF's try (no enclosing save in fact) a failing retry now keeps its claims until the
// context's next save instead of releasing them at once.
if (!written && attempt.Enclosed)
{
    attempt.Enclosed = false;
    return 0;
}
```

- [ ] **Step 4: Run the class on both layouts.** `LaterInterceptorThrowsInSavingChanges_ThenRetry_WritesTheMessageOnce`, `DetectChangesThrows_ThenRetryOnSameContext_WritesTheMessageOnce` and `StaleAttempt_HealedByAnEmptySave_LetsAnotherContextWriteTheAmbientMessage` must still pass.

- [ ] **Step 5: Report the trade to the owner** before it is kept: it closes the atomicity gap, and it delays the release of ambient messages by one save in the case named in the `ponytail:` comment.

### Known limits that stay (documented in Task D1, no code)

- `SaveChanges(acceptAllChangesOnSuccess: false)` followed by a nested save: EF inserts every entity still `Added` again, outbox rows included, and fails with 23505. Reproduced by the review; `8e043cd` rejected the nested save with its "already in progress" exception.
- A context discarded after a throw before EF's `try`, without another save, keeps its ambient messages claimed. Reproduced by the review on both commits. Possible later fix, owner decision: let another context take a claim whose attempt belongs to a disposed context or an ended pool lease.
- With `acceptAllChangesOnSuccess: false`, a suppressor that returns a count at least as large as the outbox rows is read as a save.
- Found by the final review, not fixed (owner decision): with `acceptAllChangesOnSuccess: false`, an interceptor that throws from `SavedChanges` after the write ends the attempt as failed and releases its ambient ids; another context in the flow then fails with 23505.
- Found by the final review, not fixed, also at `c0173a3` (owner decision R-4): a nested save inside the outer save's `SavingChanges` whose messages fail `EnsureTimeOrdered` or serialization, swallowed, leaves the outer save without its outbox rows (the heal detached them before the build threw). Fix sketch: run the id check and serialization on the candidates before the heal.
- Found by the final review, deferred: a failed or canceled save whose rows were written (Task A2's path) sends no notifier signal; the rows wait for the poll.

---

## Workstream B: Kafka scratch

### Task B1: Keep the alternate array when the outgoing array is too large to keep

**Files:**
- Modify: `Princz.Outbox.Transport.Kafka/Outbox/BackgroundService/KafkaDelivery.cs` (`KafkaMessageScratch.GetOrAllocatePayload`)
- Test: `Princz.Outbox.Test/TestCases/KafkaMessageScratchTests.cs`

- [ ] **Step 1: Write the failing test.** Raise `Slab` to `new byte[32 * 1024]`.

```csharp
[Fact]
public void A_small_alternate_survives_a_large_array_when_on()
{
    var scratch = new KafkaMessageScratch();
    var first = Fill(scratch, 512, reuseAlternate: true);
    Fill(scratch, 32 * 1024, reuseAlternate: true);
    Fill(scratch, 1024, reuseAlternate: true);
    Assert.Same(first, Fill(scratch, 512, reuseAlternate: true));
}
```

- [ ] **Step 2: Run** `--filter "FullyQualifiedName~KafkaMessageScratchTests"`. Expected: the new test fails, the three others pass.

- [ ] **Step 3: Fix.** Inside `if (length <= MaxKeptPayload)`:

```csharp
// Off keeps the last array only and lets go of an alternate an earlier publisher on this thread kept. On, an outgoing
// array that is too large to keep leaves the alternate as it is.
if (!reuseAlternate) _alternatePayload = [];
else if (_payload.Length <= MaxAlternatePayload) _alternatePayload = _payload;
_payload = payload;
```

- [ ] **Step 4: Run** the class again, then `--filter "FullyQualifiedName~Kafka"`. Expected: all pass.

---

## Workstream H: Harnesses

### Task H1: Stall arm timing (`benchmarks/Outbox.Gates/StallArm.cs`, around lines 231 to 260)

- [ ] The wake-to-first-confirmation stopwatch starts at the notifier signal, not after `CommitAsync` returns (publishing may have started by then).
- [ ] Between repetitions the arm waits until the worker is idle (no drain running, no row pending) before it commits the next backlog.
- [ ] The repeated-stall mode takes the offered rate as an argument and uses the same rate for the base and the candidate build; a rate calibrated per build is printed and not used for the comparison.
- [ ] `--stall first` stalls the batch that was claimed first, identified directly (by its first message id), not "the next publish call": once sibling lanes start earlier, a sibling could take the stall.
- [ ] Build `benchmarks/Outbox.Gates` and smoke-run under a minute. Report the README text for Task D1.

### Task H2: E5 judges only comparable runs (`benchmarks/Experiments/e5-autovacuum/Program.cs`, around lines 575 to 634)

- [ ] An arm enters the read-p99 comparison only when its runs kept the fixed rate (achieved rate within 5% of the target) and ended with a comparable backlog; otherwise it is listed as "not comparable: rate not kept" with its numbers.
- [ ] The `--claim after-last` rows stay labelled diagnostic, and print the number of rows the bounded claim returned next to the unbounded one.
- [ ] Build and smoke-run with the short command of the harness README. Note for Task D1: the earlier plan's D1 "under a minute" smoke is wrong for the default four processes and three arms (at least six minutes of measurement); the README has the right commands.

### Task H3: Micro registry and E10 cleanup

- [ ] `benchmarks/Outbox.Micro/micro.py`: N26 is informational while the owner's decision "keep the DotNext lock" stands: it must not produce an "apply" recommendation. Use the status the script already has for comparison-only items, or add one with a test. N25 recommends only from the cells of its agreed runner conditions; oversubscribed cells (more contending threads than processors on the runner) are reported and not judged.
- [ ] Run the test file beside `micro.py`. Expected: all pass, plus the new cases.
- [ ] `benchmarks/Experiments/e10-pooled-vs-lanes/Program.cs`, around line 873: remove the unused `results` parameter of `Cbs` and its two call-site arguments. Build the harness.

---

## Task D1: Documents (after the workstreams)

**Files:** `docs/performance/release-notes.md`, `docs/performance/options.md`, `README.md`, `docs/handover-2026-11-22-review-fixes-round2.md`, `docs/superpowers/plans/2026-11-22-review-fixes-and-perf-backlog.md`, `CLAUDE.md`.

- [ ] **Release notes:** the EF behaviour after workstream A (a save answered by an interceptor keeps its messages whatever count it returns; a nested suppressed save no longer touches the outer save's rows; a `SavedChanges` interceptor that throws after the write no longer causes a second write on retry; the three limits that stay). The Kafka fix: with the option on, a small alternate array survives a message over 16 KiB.
- [ ] **README, the interceptor paragraph (about line 209):** registration order matters only for an interceptor that throws in `SavingChanges`; a suppressing interceptor may sit on either side. List the three limits.
- [ ] **Handover:**
  - Section 0: replace "Not pushed" with the state found by `git ls-remote origin feat/masstransit-wolverine-interop`, dated.
  - Section 3.1: the "accepted as a nit" limit was event loss (finding 2), fixed by this plan.
  - Sections 7 to 9: mark as history with their date and leave one current action list in section 0.
  - E10 wording: the data supports "none of the five sampled round trips met the E10 rule" and Pooled as the default. It does not show equal throughput: at localhost with four concurrent batches Pooled's median was 40,310 msg/s against 38,157 for Lanes, ahead in all five paired runs. P4 and P5 did not interrupt a publish in flight.
- [ ] **Earlier plan:** D1's smoke duration and D2's `--claim after-last` (from Task H2); E3 needs the first batch identified directly, at most `ConcurrentBatches` minus one siblings while it is active, siblings joined before a failure returns, and a test for a partial batch that releases rows; K1's removal also drops public registration signatures (a binary break for callers that omitted the optional argument), and keeping Lanes has a cost of its own (held lanes bypass `Connection Lifetime`; a failed lane clears the pool).
- [ ] **`options.md`, Kafka paragraph:** N24 shows allocation only. A decision on the second array needs the same acknowledged Kafka workload with allocated and promoted bytes, heap size after GC and the GC pauses that overlap the chosen latency percentile. The second array keeps up to 16 KiB alive per publishing thread.
- [ ] **`CLAUDE.md`:** one "Where to look" line for this plan.
- [ ] Build the solution; run the whole suite on SingleTable and with `OUTBOX_TEST_LAYOUT=Split`; build `benchmarks/Outbox.Gates`, `e5-autovacuum`, `e10-pooled-vs-lanes` and `Princz.Outbox.Benchmark`.
- [ ] Final report: what ran, what did not, which limits stay, and the Task A3 trade for the owner.

## Owner decisions

| Id | Question | Recommendation |
|---|---|---|
| R-1 | Fix the interceptor forward (workstream A) or restore it from `8e043cd` | fix forward |
| R-2 | Keep Task A3's `Enclosed` rule after its report | yes if the test reproduces the gap |
| R-3 | Release ambient claims of a disposed context (the second limit) | later, as its own change |
| Q14 | Delete the `Lanes` mode | stays open; Pooled stays the default |
