# Review brief: the Stage 1 implementation (2026-12-07)

This brief is for a reviewer who has not seen the session that wrote the code. Review the code on branch
`perf/protopromise-stage1`, not this brief. Write the review to
`docs/performance/protopromise-stage1-implementation-review-2026-12-07.md` on that branch.

Report each finding with:

- a severity:
  - **Blocker:** wrong behavior or memory safety;
  - **Major:** differs from the spec or leaves a gate unmeasurable;
  - **Nit:** style or clarity;
- the file and line;
- the problem;
- the evidence: upstream source, spec section, or a concrete interleaving;
- a proposed fix.

## What to review

| Commit or state | Contents |
| --- | --- |
| `ae6d8f2` | Core: `Princz.Outbox/Threading/SharedPoolValueTaskMethodBuilder.cs`, `SharedPoolBox.cs`, `BoxPool.cs`; `Princz.Outbox/THIRD-PARTY-NOTICES.md`; the pack item in `Princz.Outbox/Princz.Outbox.csproj`; `InternalsVisibleTo("Outbox.EndToEnd")` in `Princz.Outbox/Global.cs`; the attribute swap in the three publishers |
| A later commit on the branch, if present | Tests: `Princz.Outbox.Test/TestCases/SharedPoolBuilderTests.cs`, `TestUtils/ControlledValueTaskSource.cs`. Micro benchmarks: P01, P04 and `P07_ResumeCost` in `Princz.Outbox.Benchmark/Benchmarks/Micro/ProtoPromiseBenchmarks.cs`, and the `DeliverySource` flag in `NewIdeaBenchmarks.cs`. Harness: the `boxPools` and `gc` sections in `benchmarks/Outbox.EndToEnd/Program.cs` and `BenchmarkReport.cs` |

Run `git log --oneline main..perf/protopromise-stage1` first. Review everything on the branch, and say which commits you
covered. If only `ae6d8f2` is there, review the core and record the rest as not reviewed.

## The spec

The plan is on another branch. Read it with:

```
git show origin/docs/protopromise-vendoring-plan:docs/performance/protopromise-stage1-plan-2026-12-07.md
```

Section 2 is the implementation spec and section 3 the tests and gates. The plan's two Goldfish review reports are
next to it (`…-goldfish-round1-…`, `…-goldfish-round2-…`).

The upstream code the builder adapts is dotnet/runtime tag `v10.0.15`, under
`src/libraries/System.Private.CoreLib/src/System/`:

- `Runtime/CompilerServices/PoolingAsyncValueTaskMethodBuilderT.cs`
- `Runtime/CompilerServices/AsyncMethodBuilderCore.cs`
- `Runtime/CompilerServices/AsyncTaskMethodBuilderT.cs`
- `Threading/Tasks/Sources/ManualResetValueTaskSourceCore.cs`

Local copies, byte-identical for the first three, are in `C:\Users\tamas\source\repos\Outbox-wt\stage1-context\` if
that folder exists. Otherwise fetch them from GitHub.

## Context in five lines

- `Princz.Outbox.*` moves outbox messages from Postgres to a broker. The owner judges performance by messages per
  second from producer commit to inbox handler entry. Production is Linux, and WSL2 counts as Linux.
- Step 0 found that three publish methods allocate a BCL `PoolingAsyncValueTaskMethodBuilder` box about once per
  message: AMQP 1.0 `PublishCoreAsync` (~400 B), Dekaf `PublishAsync` (~335 B), NATS `SendAsync` (~155 B). The BCL's
  per-thread and per-core box cache misses under bursts of 16 in flight and when results return on other threads.
- Stage 1 swaps those three methods to an internal builder whose boxes come from one 256-slot pool per state-machine
  type, shared by all threads.
- Only public runtime APIs are available. The expected cost is about 32–40 B per resume when the awaited operation
  schedules its continuation; Dekaf does on every message.
- The owner runs every test and benchmark.

## Decisions that are not up for review

- Copying and adapting code instead of referencing ProtoPromise.
- `Task` and `ValueTask` on the public API.
- The residual 32–40 B per scheduled resume.
- A lock-based pool with always-on counters instead of `Microsoft.Extensions.ObjectPool` (plan section 2, "Pool").
- The gate definitions in plan section 3. Report a gate the code cannot feed, not the choice of gate.

## Questions the review must answer

1. **Builder shape.** Does the builder satisfy the C# async-method-builder pattern for `ValueTask<TResult>`? Check
   `Create`, `Start`, `Task`, `SetResult`, `SetException`, `SetStateMachine`, and both `Await*OnCompleted`.
   - Does `Start` go through the public BCL `Start` (context save and restore), never `MoveNext` directly?
   - Does synchronous success avoid a box?
   - Does a synchronous exception use the never-pooled `SyncFaultBox`, and is an `OperationCanceledException` with a
     default token reported as canceled with the original exception object?
2. **First yield.** Is the order the BCL's: capture the context, rent, assign `_box`, copy the state machine, set the
   context? Is the context written only when it changed? Is the state machine never copied to a local before
   `MoveNext`? A struct state machine copied that way loses its state.
3. **Registration exceptions.** Is an exception from `OnCompleted`/`UnsafeOnCompleted` caught and rethrown on the thread
   pool through `ExceptionDispatchInfo`, as the BCL's `Task.ThrowAsync` does, never returned into the state machine? Is
   the box then left unrecycled?
4. **Resumption.** With a null context, `MoveNext` must be called directly. Otherwise it must go through
   `ExecutionContext.Run` with a static callback. Is any box field read or written after `StateMachine.MoveNext()`
   returns? Look for such a read in the action, the callback or diagnostics. An inline continuation may recycle the
   box, and another thread rent it, before that frame unwinds.
5. **`GetResult` and recycling.** Is `GetStatus(token) == Pending` checked before the `try`, so a stale or premature
   read throws without recycling? Is the recycle order: clear the state machine, clear the context, `Reset`, then
   `Return`? Is every field read before `Return`? Walk at least these interleavings:
   - a read from inside the registered continuation;
   - a read through `Add` when the operation completed before registration (`OutboxDispatcher.cs:575-580`);
   - a stale-token read after the box was re-rented;
   - a faulted and a canceled result.
6. **Pool.** Under `System.Threading.Lock`:
   - Is each push and pop one lock hold?
   - Does a pop clear its slot?
   - Does a full pool drop the box?
   - Is the count bounded by 256?
   - Is `Contended` counted only when `TryEnter` fails?
   Do `Rented`, `Missed`, `Returned`, `Dropped`, `Retained`, `PeakRetained` and `PeakOutstanding` match their
   definitions in plan section 2, "Diagnostics"? Are the snapshot reads consistent, that is taken under the lock?
   Are registration in `BoxPoolDiagnostics` and `Snapshot()` thread-safe while pools are being created?
7. **Allocation.** On the warm path, after the first yield of a method with a box in the pool, does the builder or
   the box allocate anything apart from what the awaited operation's scheduling allocates? Check:
   - closures;
   - the `Action` (it must be created once per box);
   - `ContextCallback` (it must be static);
   - boxing of struct awaiters (the generic `ref` parameters must stay);
   - snapshot code on the hot path.
8. **Call sites.** Only the three attributes the plan names change, and nothing else in those methods. Confirm that
   every consumer of the three methods keeps to the consumer contract in plan section 2, "Box ownership and return":
   - `OutboxDispatcher` `Add`, `Reap` and `PublishAtAsync`;
   - NATS's batch loop;
   - Dekaf's isolated path;
   - the AMQP public wrappers;
   - tests that call `.AsTask()`;
   - the harness's traced publishers.
9. **Notices and headers.**
   - The adapted files keep the .NET Foundation MIT header and name v10.0.15 (`a3788b7`) and the upstream path.
   - `BoxPool.cs` does not claim to be adapted.
   - The notice carries the full MIT grant and the ProtoPromise design credit.
   - The pack item puts it at the package root.
   - `None Include` vs `None Update`: report a duplicate item if there is one.
10. **Tests, if present.**
    - Do the differential cases compare the BCL and shared-pool twins?
    - Are the shared-pool-only cases the ones plan section 3 lists, with the exact burst numbers (300, 300, 300, 44,
      256, 300, then `Missed` 0)?
    - Are they deterministic, with no sleeps used to synchronize and bounded waits?
    - Do they find their pool by the `+<Method>d__` key, treating a missing record as zero?
    - Is any test unable to fail?
11. **Benchmarks and harness, if present.**
    - Do P01 and P04 keep `Control` and `ControlAgain` on the non-generic `PooledAt`?
    - Do `ControlGeneric` and `SharedPoolGeneric` (P01, P04; named so `micro.py` pairs them by suffix) differ only in the builder?
    - Does P07 have the `Inline`, `AsyncSource` and `AsyncTask` sources and a source-only arm?
    - Does the end-to-end report write `boxPools` (`afterWarmup`, `afterFinal`, `delta`) and `gc` (gen0, gen1, gen2,
      pause) at the points the plan names?
    - Does `--warmup 0` still work?
12. **Anything simpler or safer** that keeps the same behavior.

## How to work

- Read code and upstream sources; reason through the interleavings. You may build (`dotnet build -c Release`) to check a
  claim, after checking that no `dotnet` process whose command line contains `Outbox.EndToEnd`, `testhost` or
  `Outbox.Benchmark` is running.
- Do not run tests or benchmarks; the owner does.
- Do not change code. Propose fixes in the review.

## Repository rules for any follow-up

- No AI or tool attribution in commits, pull requests or docs.
- Commit with explicit paths; never `git add -A`. Commit as
  `git -c user.name="Tamas Princz" -c user.email=<owner's email> commit`; ask the owner for the address.
- Touch only `outbox-*` Docker containers, and only if the owner asks.
