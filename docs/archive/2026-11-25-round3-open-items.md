> **Archived 2026-12-02.** Copied from `docs/superpowers/plans/2026-11-25-round3-open-items.md` at commit `aad4fe8`, branch origin/feat/health-checks (head b78c7f6); the same file is on origin/bench/unmeasured-items-workstation-results (head b3797e5), with `git show aad4fe8:docs/superpowers/plans/2026-11-25-round3-open-items.md`. Until this copy it existed only on unmerged branches. The text below is unchanged apart from light rewording: it is a historical record, not current guidance, and its relative links may not resolve here.

# Plan 2026-11-25: the open items after review round 3

For whoever implements them. It is self-contained: read it, then the files it names. Every item says what to
change, where, how to prove it, and what is the owner's to decide. Where the owner has not decided, the item gives a
default; build the default and say in the final report that it is a default.

## 0. Before you start

**Where to work.** The branch is `feat/masstransit-wolverine-interop`. Its worktree
`C:\Users\tamas\source\repos\Outbox-wt\review-round3` holds earlier work: the dropped-items section 1 fixes
and item 5 (the AMQP 1.0 publisher owns its connection), uncommitted on 2026-11-25. That work edits the top of
`docs/performance/release-notes.md` and `README.md`, which R-4 edits too, so a branch cut from origin before it is
committed will conflict on merge. Do not work in `C:\Users\tamas\source\repos\Outbox` (another branch, uncommitted
ProtoPromise work).

Run `git -C C:\Users\tamas\source\repos\Outbox-wt\review-round3 status --short` first.

- Uncommitted changes there (other than this plan file): stop and ask the owner to commit that work first. Do not touch
  that worktree.
- Clean: create a worktree of your own on a new branch from the local branch tip (which then includes that work), and
  leave the merge to the owner:

  ```
  git -C C:\Users\tamas\source\repos\Outbox-wt\review-round3 worktree add -b fix/round3-open-items C:\Users\tamas\source\repos\Outbox-wt\round3-open-items feat/masstransit-wolverine-interop
  ```

  Copy this plan file into the new worktree if it is not committed.

**Read first, in this order.**

1. `docs/reviews/2026-11-23-review-of-round3.md`: the independent review. Section 4 lists what is accepted as it is;
   section 6 lists the owner decisions.
2. `docs/handover-2026-11-22-review-round3.md`. Section 3 has R-4 and the other rulings, section 6 the decisions, and
   section 8 the latest fixes, the suite results and the diagnosis of the inbox allocation test.
3. `docs/2026-11-23-dropped-items.md`: the wider backlog. Read the top paragraph "Done since" and section 3, item 1.

**Rules that apply to every item.**

- TDD: write the test, watch it fail for the reason the item names, then fix. A test that passes before the fix is a
  finding; report it, do not bend the test.
- The repository's git identity is set. Make one commit for the whole plan unless the owner asks for more, stage
  explicit paths, and do not push or open a pull request.
- Files keep their encoding and line endings. Some `.cs` files have a UTF-8 BOM. The clone has `core.autocrlf=true`, so
  the working tree is CRLF; Git Bash `sed -i` writes LF, so do not edit files with it. Check a file you changed with
  `grep -c $'\r' FILE` against `wc -l < FILE` (equal means CRLF). Shell heredocs with doubled quotes break on this
  machine; write files with the editor tools or a small Python patch script. After restoring a file with `Copy-Item`,
  touch it, or MSBuild reuses a stale assembly.
- Docker: use only containers whose name starts with `outbox-`. If a fixed host port does not publish (it happened with
  55440), use a random one, `-p 127.0.0.1::5432`. No benchmark or experiment run longer than about a minute.
- Every behaviour change gets an entry at the top of `docs/performance/release-notes.md` (under `# 1.2.0-preview.2`),
  and, where users would look for it, in `README.md` or `docs/performance/options.md`.

## 1. R-4: a nested save's invalid message must not strip the outer save's outbox rows

**Default: implement.** The review recommends it, and the handover proposed it as its own small task.

**The bug.** It is pre-existing, since `c0173a3`. File: `Princz.Outbox.Persistence.EFCore/EFCore/OutboxSaveChangesInterceptor.cs`,
method `AddPendingMessages` (about line 188). An interceptor registered after the outbox interceptor calls
`SaveChanges` from its own `SavingChanges`, after the outer save built its attempt. That nested save enters
`AddPendingMessages`, finds the outer attempt open and not written, and heals it: `FinishSave(dbContext, succeeded: false)`
releases its ambient claims and detaches its `OutboxMessageEntity` rows. It then builds a new attempt from the outer
save's messages plus its own. If one of those messages fails `OutboxMessageIds.EnsureTimeOrdered` or the serializer, the
`catch` calls `FinishSave(false)` again, which detaches everything, and rethrows. The application swallows the nested
exception, the outer save goes on with no outbox entities tracked, and its business rows commit without their outbox
rows. The README lists it as a known limit: search `README.md` for "fail the id check or serialization".

**The fix.** Check before healing. Only the heal path pays for it, so the hot path does not change.

1. In `AddPendingMessages`, before the first `lock (state)` block that heals, find whether a heal will happen: an open
   attempt that is not written (`state.Attempt is not null && !IsWritten(state)`, read under the lock).
2. If it will, validate every candidate the new attempt could take, without claiming anything:
   - the bound entries in `state.Pending` (copy them under the lock);
   - the ambient chain from `ambientHead` through `Previous`, skipping consumed nodes. A node claimed by the open attempt
     counts, because the heal releases it to the new attempt.

   For each candidate, call `OutboxMessageIds.EnsureTimeOrdered(id, now, _maxIdClockSkew, _maxIdAge)` and
   `_serializer.For(type).Serialize(message, type)`, and throw what they throw. Take `now` once from `_timeProvider`.
3. A throw from step 2 leaves the outer attempt untouched, because nothing was healed. The nested save fails before EF's
   `try`, the application swallows it, the outer save continues and its `SavedChanges` ends the outer attempt as saved.
   Its own rows are written.
4. Leave the existing `try`/`catch` around the build as it is. It still covers a failure between the check and the
   build, for example a serializer that fails only the second time.

Cost: on the heal path only, each candidate is checked twice and serialized twice. Do not cache the serialized payloads
to avoid that. A dictionary per save would allocate on a path that is rare, and the owner measures allocations.
Mark it with a `ponytail:` comment that names this ceiling.

**Tests**, in `Princz.Outbox.Test/TestCases/OutboxInterceptorLifecycleTests.cs`, next to
`NestedSaveFailsInSavingChangesAndIsSwallowed_TheOuterSaveStillWritesItsOutboxRows`. Reuse its helper
`SaveInSavingChanges`.

- `NestedSaveWithAnInvalidMessage_IsSwallowed_TheOuterSaveStillWritesItsOutboxRows`, as a `[Theory]` with `bool
  withAmbient`:
  - the outer save adds a product (id 95) and a context-bound message `outer`, plus an ambient message when `withAmbient`;
  - the nested callback adds a context-bound message whose id fails `EnsureTimeOrdered`, then calls `SaveChangesAsync`
    inside `try`/`catch` and records that it threw. For the bad id, use an id older than the 2020-01-01 floor, or one far
    beyond `MaxIdClockSkew`; see `Princz.Outbox.Abstractions/Utils/OutboxMessageIds.cs` for how to build one with a given
    time.
  - Assert: the nested save threw; the product exists; the outbox rows are exactly `outer` (and `ambient`).
  - Also assert what happens to the bad message itself, so nobody reads it as a regression: it stays in the context's
    pending entries, and the next save on that context fails the same check again. That is today's behaviour for a
    bound message that fails the check; the fix does not change it.
- A sync twin of the same test (the sync `SavingChanges` path runs the callback with `GetAwaiter().GetResult()`).
- A serializer variant: a message the serializer refuses. If no serializer in the test project throws on demand, add a
  message type whose property throws in its getter, which makes `System.Text.Json` throw.

Expected before the fix: the outbox rows are missing, which is the bug. Run the tests on the unchanged code first and
keep the output.

**Docs.** Remove the R-4 limit from `README.md` and from the "Not fixed" line of the round-3 release-note entry. Add a
"Fixed" release-note entry that names the tests. In handover section 6, mark R-4 as done.

## 2. The inbox allocation test

`Princz.Outbox.Test/TestCases/InboxProcessingTests.cs:99`, `NpgsqlRepository_WarmDelivery_StaysUnderItsAllocationBound`.
It fails intermittently: 1,880 to 2,064 B against a bound of 1,800 B on the SingleTable runs of 2026-11-23, but it
passed in three full SingleTable runs on 2026-11-25 (1,389, 1,395 and 1,404 tests). You may not be able to watch it fail
first; the regression proof in step 4 (a temporary allocation that must make it fail) is the required proof, and the
TDD rule above is met by that. The diagnosis is in
handover section 8, "The inbox allocation test, diagnosed". Npgsql 10.0.3 calls `Enum.HasFlag` on `ConnectionState`
and `CommandBehavior` in the delivery's path, and code that is not yet optimized (before tier 1) boxes 576 B per
delivery. Twenty-five deliveries are too few for those methods to be promoted. The library is not at fault.

**Owner decision.** The options are in handover section 8. **Default: warm up until the code is optimized, keep the
bound.**

1. Replace the fixed 10 warm-up deliveries with a loop that delivers until the per-delivery bytes stop falling. For
   example, stop when the median of the last 20 deliveries is not lower than the median of the 20 before. Cap it at 5
   seconds, and fail with a clear message if the cap is reached. The diagnosis saw promotion after about 1.5 s,
   roughly 450 deliveries. Report how long the warm-up took in each proof run; if any run comes near the cap, say so,
   because a slower CI runner could then turn this into a different flaky failure.
2. Then measure 15 deliveries and assert the median under the same 1,800 B.
3. Give each warm-up delivery its own id. The test inserts by message id, and a repeated id is a dedup hit, which is a
   different path.
4. Prove it: the test passes three times in a row alone (`--filter "FullyQualifiedName~InboxProcessingTests"`), and
   once inside the full SingleTable suite. To show it still catches a regression, add a temporary 600 B allocation per
   delivery in the test's own delivery helper, not in the library: the test must fail. Then remove it.

If the owner picks another option, the handover lists its trade-off.
- Raising the bound to about 2,200 B: change the constant and give the reason in the assert message's comment.
- A separate test run with `DOTNET_TC_CallCountingDelayMs=0`: a CI change in `.latchkey/workflows/`, and the owner's
  call.

## 3. The flaky layout allocation test

`Princz.Outbox.Test/TestCases/OutboxLayoutTests.cs`, `OutboxLayoutCrossTests.SteadyStateReadAndSave_AllocatesTheSameInBothLayouts`
(about line 482). It compares the median of 8 paired per-batch differences between Split and SingleTable, and fails
when that median exceeds 3% of the batch, about 52 B of about 1,746 B. Observed failures: +66 B (suite at `b94d611`)
and -84 B (one of nine isolated reruns, in the review). It reads the process-wide `GC.GetTotalAllocatedBytes`.

**Owner decision.** The review offers two options: widen the margin, or read a per-thread counter. **Default: both
cheap parts, without a per-thread counter.**

1. More pairs: 16 rounds after the warm-up round instead of 8, so the median moves less. Check that the test stays
   under about 20 s; each round stores and reads 1,000 rows per layout.
2. Margin: 5% (about 87 B). It still catches the regression the test exists for, one more object per message: at least
   24 B × 10 messages = 240 B per batch. Update the `ponytail:` comment with the numbers.
3. Apply item 2's lesson: run the warm-up round until both layouts' bytes per batch stop falling (cap 5 s), so neither
   layout is measured on code that is not optimized yet.

Do not switch to `GC.GetAllocatedBytesForCurrentThread`. The test's own comment explains that Npgsql continues on pool
threads, so a per-thread counter misses real work.

Prove it: run the test alone ten times on each layout (`OUTBOX_TEST_LAYOUT=Split` for the second) and report the
medians it prints. To print them on a pass, add the numbers to an `ITestOutputHelper` line. Inject the helper through
the constructor; see how other test classes here take it, if any do, and otherwise add it. Show that a temporary extra
allocation of 24 B × 10 per batch in one layout's loop makes it fail, then remove it.

## 4. Tier-1 warm-up in the harnesses (prerequisite of the owner's M8 and gate runs)

`docs/2026-11-23-dropped-items.md`, section 3, item 1. Fifty warm-up calls do not guarantee optimized code; the inbox
diagnosis showed 576 B per delivery of unoptimized Npgsql.

**Default: implement**, because it is small and the owner's quiet-host runs depend on it.

- `benchmarks/Outbox.Comparisons/ComparisonHarness.cs:106` and `benchmarks/Outbox.Comparisons/BrokerComparison.cs:29`
  assume 50 calls are enough. Replace that with warm-up by time: at least 2 s, or until the throughput of the last
  second is within 2% of the second before, capped at 10 s. Count each cap that is reached and print it with the run,
  because on a noisy machine the 2% rule may never hold and every cell then runs to the cap.
- This changes how the comparisons are measured. Say so in the release notes:
  - each cell now spends 2 to 10 s warming up, so a whole comparison run takes much longer (estimate the added time
    from the number of cells and put it in the entry);
  - rows measured before the change are not comparable with rows after it.
- Update the `Limitations` text in `BrokerComparison.cs`, which says "after 50 warm-up operations per cell", and the
  comment at `ComparisonHarness.cs:105`.
- `benchmarks/Outbox.Gates`: the stall arm (`StallArm.cs`) already warms up for `--warmup 5` seconds. Leave it. Check
  that the gate scripts or arms that spawn processes set `DOTNET_TC_CallCountingDelayMs=0`, or warm up by time.
  Document whichever you choose in `benchmarks/Outbox.Gates/README.md`.
- Build each harness you change (`dotnet build benchmarks/<name> -c Release`). A smoke run under a minute is allowed;
  more is the owner's. Describe the change as not measured.

## 5. Decisions to record, not to implement

Ask the owner for each, or, if the owner told you the answers, write them into handover section 6 and, where the
release notes name the item, there too. Change no code for these.

| Id | Question | Recommendation (review and handover) |
|---|---|---|
| R-2 | Keep `Enclosed`: a failed retry after an early throw keeps its ambient claims until the next save | keep |
| R-3 | Release the ambient claims of a context discarded after a throw before EF's `try` | later, its own change. Hard: EF raises nothing on `Dispose`; pooled leases are already covered by `ResetForLease` |
| EF-1 | `acceptAllChangesOnSuccess: false` + user transaction + strategy retry after a failed commit sends no signal (messages wait for the poll) | accept |
| EF-2 | A `SavedChanges` handler that throws gives two terminal callbacks for one save | accept (the comment above `OnSavedChanges` says so) |
| M-3 | `micro.py`: N25 with no contended case judged shows `oversubscribed: not judged` and exits 0 | keep, or switch to exit 2 if the owner wants CI to fail until a larger runner is used |
| N25 runner | `.latchkey/workflows/micro.yml` runs on `small` (1 physical core); N25's `Threads=2` needs 3 or more | the owner picks the runner size, or accepts that N25 is judged only on the dedicated host |

## 6. Left to the owner

- The stall arm's M8 run: `benchmarks/Outbox.Gates/README.md`, `--stall every --rate 5000 --every 10000`, 30 s window.
  The owner runs it on a quiet machine. On the workstation on 2026-11-23, 5,000 msg/s was overloaded (3,354 msg/s
  confirmed), so the owner may pick a lower common `--rate` from the capacity phase (`--stall every` without `--rate`).
- E5, E10 and the N25 BenchmarkDotNet job.
- Push, pull request, and merging `fix/round3-open-items` if you created it.
- Deleting `%LOCALAPPDATA%\docker-secrets-engine.stale-20261123`: a stale Docker folder from 2026-11-23, safe to delete
  and the owner's to do.

## 7. Order and done

Order: 1 (R-4), 2 (inbox test), 3 (layout test), 4 (harness warm-up), then 5 (record what the owner answered).

Done means:

- `dotnet build Princz.Outbox.sln -c Release -nologo -v q` and every harness you changed: 0 errors.
- The full suite on both layouts, finished before you report:
  - `dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release`;
  - the same with `OUTBOX_TEST_LAYOUT=Split`.

  Each takes about 15 minutes; run them in the background. Write both result lines into handover section 8, or a new
  section 9. If a test fails, rerun its class once and report both results, before and after.
- Release notes and README updated for R-4 and for any test or harness behaviour change.
- One commit with explicit paths, not pushed.
- A final report with:
  - each item as done or not done, with the reason;
  - which defaults you took instead of an owner decision;
  - each test you watched fail first, with the failing line;
  - what you did not run;
  - anything new you found.
