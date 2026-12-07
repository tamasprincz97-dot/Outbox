# Goldfish review, round 1: the Stage 1 plan (2026-12-07)

**Target:** [`protopromise-stage1-plan-2026-12-07.md`](protopromise-stage1-plan-2026-12-07.md) (full file, as of c655836)

**Reviewers:** `implementation_readiness` (implementation-readiness standard), `codebase_details`
(implementation-readiness standard), `design_critic` (feature-spec standard), `zoom_out` (zoom-out standard), and a
sources check against dotnet/runtime v10.0.0, `release/10.0`, the C# async-method-builder spec and ProtoPromise
a9ecd30. All five completed. Each ran in a fresh context with only the plan, its predecessors, the runtime sources and
the call-site code.

Findings raised by several reviewers are merged. The plan was revised in the same commit; its section 7 maps each
finding to its change.

## Blocker and Major findings

### 1. Public-API registration allocates per scheduled resume (Blocker: design_critic; Major: three others)

- **Scope:** plan lines 101-115, 191.
- **Discrepancy:** The claim that `Task`, `ValueTask` and `IValueTaskSource` awaiters take the cached `Action` without
  allocating holds for registration only. The BCL hands its box to these awaiters through internal interfaces, so the
  thread pool queues the box itself. A public `Action` is wrapped when the operation schedules its continuation:
  `QueueUserWorkItemCallbackDefaultContext` (about 32 B) for an asynchronously continuing `IValueTaskSource`, or
  `AwaitTaskContinuation` (about 40 B) for a `RunContinuationsAsynchronously` task. Dekaf schedules on every message.
- **Evidence:** AsyncTaskMethodBuilderT.cs:99-146; ValueTaskAwaiter.cs:160 and 179; ManualResetValueTaskSourceCore.cs:229-231;
  ThreadPoolWorkQueue.cs:1736-1746; TaskContinuation.cs:810-821. ProtoPromise pays the same cost.
- **Decision:** PROPOSE FIX. There is no public API that avoids it. Documented with the expected residual, measured by a
  new `P07_ResumeCost`, and the adopt rule now requires a net drop.

### 2. Registration exceptions are not propagated by the BCL (Blocker: design_critic; Major: three others)

- **Scope:** plan lines 111-112.
- **Discrepancy:** The BCL catches an exception from `OnCompleted`/`UnsafeOnCompleted` and rethrows it on the thread
  pool (`Task.ThrowAsync`), so it never re-enters `MoveNext` while a registered callback might also run it.
- **Evidence:** PoolingAsyncValueTaskMethodBuilderT.cs:116-123; AsyncTaskMethodBuilderT.cs:118-145.
- **Decision:** PROPOSE FIX. Mirror the BCL with `ThreadPool.UnsafeQueueUserWorkItem` and `ExceptionDispatchInfo`. The
  box stays rented. Code review instead of a test, because the rethrow ends the test host.

### 3. Stale and premature reads, and the completion window (Major: all four)

- **Scope:** plan lines 117-126.
- **Discrepancy:** The core's `GetResult` throws the same way for a bad token, an unfinished operation and a stored
  error, and the BCL recycles in `finally` regardless. Completion is visible before the completer invokes the
  continuation, so a read in that gap can reset fields still in use.
- **Evidence:** ManualResetValueTaskSourceCore.cs:96-113 and 210-247; PoolingAsyncValueTaskMethodBuilderT.cs:418-441;
  OutboxDispatcher.cs:598-602.
- **Decision:** PROPOSE FIX. A `GetStatus` check before the `try`, and a written consumer contract that the dispatcher
  already meets.

### 4. Type structure left to the implementer (Major: implementation_readiness, codebase_details; Nit: design_critic, sources)

- **Scope:** plan lines 80-99.
- **Discrepancy:** Box generics, the synchronous-fault box (in the BCL a weakly typed box whose read does return it to
  a cache nobody rents from), the sync-success representation, `Task` before the first yield, `SetStateMachine`, the
  `Start` delegate, the compiler's member list, and whether an internal builder compiles.
- **Decision:** PROPOSE FIX. A types table, an exact member list, a never-pooled `SyncFaultBox`, and a compile-first step
  with a public fallback.

### 5. Diagnostics cannot be reached or enabled as written (Blocker: implementation_readiness; Major: three others)

- **Scope:** plan lines 139-145, 200-206.
- **Discrepancy:** No accessor shape; compiler-generated box types cannot be named by tests; the AppContext switch has
  no mechanism in the repository and latches on first use; `Outbox.EndToEnd` cannot see internals; no contention counter.
- **Decision:** PROPOSE FIX, following zoom_out: counters always on inside the lock the pool already takes, so no switch;
  a registry keyed by state-machine type name; `InternalsVisibleTo("Outbox.EndToEnd")` and a `boxPools` report section;
  a `Contended` counter.

### 6. File boundary, packing and the micro work (Major: all four)

- **Scope:** plan lines 80-87, 153-159, 166-192, 224-232.
- **Discrepancy:** Test files, benchmark files, harness files and the csproj packing item were not listed; nothing packs
  a notice today; the micro arms had no names and no consumer.
- **Decision:** PROPOSE FIX. A create/modify table; the pack item and an owner check; micro work trimmed to P01, P04 and
  `P07_ResumeCost`, marked diagnostic. P03, the cross-thread read case and the counter-runner filter move to Stage 2.

### 7. Adoption rule has no minimum and no tolerance (Major: design_critic, zoom_out, implementation_readiness)

- **Scope:** plan lines 163, 213-222.
- **Discrepancy:** Any drop beyond A/A noise adopts; the miss tolerance has no value; an inconclusive time verdict has
  no outcome; no GC metrics despite gen2-resident boxes.
- **Decision:** PROPOSE FIX. Defaults the owner may change before runs: at least 50 B/message net, misses at most 1% of
  rents and no drops after warm-up, no regression at 3,000 messages/s or the highest sustained rate, gen0 and gen2 counts
  read.

### 8. No pool alternative and no risks section (Major: design_critic, zoom_out)

- **Discrepancy:** `Microsoft.Extensions.ObjectPool` is already referenced and lock-free.
- **Decision:** PROPOSE FIX. One sentence on why the pool is custom (the gates need drop, depth and outstanding counts),
  and a risks table.

### 9. Upstream revision (Major: zoom_out; Nit: three others)

- **Discrepancy:** The plan named v10.0.15; the supplied sources were v10.0.0.
- **Decision:** PROPOSE FIX. Checked: the three files are byte-identical at v10.0.0, v10.0.15 and `release/10.0`.
  Headers name v10.0.15 (`a3788b7`).

## Nits

| Finding | Decision |
| --- | --- |
| Debugger `m_task` tracking (implementation_readiness) | PROPOSE FIX: stated as knowingly lost |
| Suppressed-flow expectation implicit (codebase_details) | PROPOSE FIX: stated in the test list |
| Sizing omits the library's unbounded `PublishParallelism` and shared pipelines (codebase_details) | PROPOSE FIX |
| Ponytail note lacks an upgrade path (design_critic) | PROPOSE FIX |
| Run script for margins unnamed (design_critic, implementation_readiness) | PROPOSE FIX: `benchmarks/Outbox.EndToEnd/stage1-gates.md`, written by the owner |
| Tests should be differential (zoom_out) | PROPOSE FIX |
| Dekaf waiter detail is not actionable for the implementer (zoom_out) | PROPOSE FIX: reduced to a pointer to the earlier review |
| BCL per-core return can overwrite a box (sources) | DECLINE: no change needed |
| Optional `Interlocked` consumed flag against double reads (design_critic) | DECLINE: double reads are outside the contract and the only consumer is `Reap`; recorded as a risk |

## Contested or escalated

None.
