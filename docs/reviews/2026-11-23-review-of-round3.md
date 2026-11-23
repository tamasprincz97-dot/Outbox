# Review of `6aaa033` and `b94d611` (review round 3), 2026-11-23

An independent review of the range `c0173a3..b94d611` on `feat/masstransit-wolverine-interop`. The author's own account is
`docs/handover-2026-11-22-review-round3.md`; this file corrects it where the two differ.

Method: five reviewers, one per lens (EF correctness against the EF Core 10.0.8 source, async and memory, tests and Kafka,
harness validity, the micro script with docs and over-engineering), each followed by a skeptic that tried to refute its
findings against the code, plus one investigator for the failing test. 21 findings, 20 confirmed, 1 refuted. The two
deciding findings (`StallArm.cs:226-243`, `micro.py:211-281`) were read again by the deciding reviewer; the others rest on
a reviewer and a skeptic.

## 1. Verdict

Keep both commits. No sequence was found that loses or duplicates an event in a default configuration. `b94d611` is not
ready for the M8 run or for a merge: one harness rule is wrong, the micro script has two verdict holes, three regression
tests are missing, and the handover needs corrections. Section 3 lists the fixes.

## 2. The author's claims, checked

| Claim | Result |
|---|---|
| Full suite for `b94d611` | SingleTable 1,380 of 1,380. Split 1,379 of 1,380: `OutboxLayoutCrossTests.SteadyStateReadAndSave_AllocatesTheSameInBothLayouts` failed ("median 66 B of about 1746 B"). The handover does not record this. |
| That failure | A known flaky test, not caused by the range. The path it measures (the Npgsql pooled store) is not in the range. Nine isolated reruns: eight passed, one failed with the opposite sign (-84 B). It failed in CI on 2026-11-12 (`docs/handover-2026-11-12.md:78`). Its 3% margin (about 50 B) is smaller than the noise of the process-wide allocation counter it reads. |
| The leak fix | Holds for the `DbContext`. A stuck attempt still roots the interceptor instance through the `OnSaved` and `OnFailed` delegates (new in the range) and the serialized payload (as before the range). It matters only with one interceptor instance per context. Low. |
| Signal on a failed or canceled save | Correct. `Unchanged` implies the automatic transaction committed, so the signal goes only for committed rows; a rolled-back user transaction sends none. |
| Pooled contexts ("not confirmed") | Confirmed safe. EF Core 10.0.8 `DbContext.SetLeaseInternal` reassigns `SavingChanges`, `SavedChanges` and `SaveChangesFailed` from the configuration snapshot on every lease, so handlers left by a dropped attempt are gone. |
| Callback order in the comment above `OnSavedChanges` | Matches the 10.0.8 source for sync and async saves, except EF-2 below. The handover cites v10.0.0; the repository pins 10.0.8. |
| Every-mode smoke with 0 msg/s confirmed | Not reproduced. The same command ran three times on a fresh PostgreSQL 17 container: 1,000 msg/s confirmed, p99 about 290 ms. The notifier wiring is correct. Probable cause: host load from the suite running in the background. Not a blocker for M8. |
| R-4 (pre-existing, its own task) | Agreed. `c0173a3` already healed before it built. |
| Handover section 5 spot checks (five) | All hold: no `[module: SkipLocalsInit]`; scripts read `GATES_HARNESS_CPUS`; `OutboxWireFormats.Merge` accepts a third registration; stale `micro.py` statuses; the E10 summary is git-ignored. |

## 3. Findings to fix

### Before the M8 run

**H-1, medium, from `b94d611`: `benchmarks/Outbox.Gates/StallArm.cs:226-231, 243`.** The overload test counts the
confirmations whose time falls inside the window and allows 5%. When a stall holds the whole drain, the confirmation lag
moves between about 0 and `--stall-ms`, so the count differs from the offered count by up to `stall / duration`: 6.7% at
the README's settings (2 s stall, 30 s window). A build that keeps up and drains is then marked `Valid=false` with exit 2,
depending on the stall's phase at the window edges. The rejections fall mostly on the build with the end-of-drain barrier,
which is the effect the arm measures. Fix: judge overload by backlog growth, or by every message scheduled in the window
being confirmed by `measureEnd + stall-ms + slack`.

### Before a merge

| Id | Where | Problem | Fix |
|---|---|---|---|
| M-1 | `benchmarks/Outbox.Micro/micro.py:211-214` | `uncontended_only` counts a `MISSING` row above one thread as judged, so the `Threads=1` row prints "apply" with no contended measurement | count only `FASTER`, `LEVEL`, `SLOWER` rows; add the case to `test_micro.py` |
| M-2, medium | `micro.py:270-281` | a contended item whose `Threads=1` case is faster and whose `Threads=2` case is level or slower shows **faster** and "apply". The logic is older than the range; `b94d611` made it reachable on 4-core hosts | compute the item state and the advice from judged cases above one thread; always label the `Threads=1` row "uncontended cost only" |
| M-3 | `micro.py:410` | exit code 0 while the summary shows a contended item "not measured" | make them agree |
| M-4 | `micro.py:248, 335`, comments at `100-101, 230` | the text says "more threads than the runner's processors"; the rule is cores minus one, physical where recorded (4 threads on 4 cores is excluded) | correct the wording |
| M-5 | N25 on CI | the `small` runner has 1 physical core, so `Threads=2` is always oversubscribed and N25 is never judged there; it needs 3 or more physical cores. The release note presents `Threads=2` as making N25 decidable | say so in the release notes; the runner size is the owner's decision |
| T-1 | `OutboxSaveChangesInterceptor.cs:330` | the `acceptAllChangesOnSuccess: false` success branch has no test. It is EF's documented pattern with a retrying strategy; a regression gives 23505 on every later save of the context | test: `SaveChanges(false)` in an explicit transaction, commit, `AcceptAllChanges`, a second save on this context and on another one; each row exists once; ambient and bound message; sync twin |
| T-2 | `OutboxInterceptorLifecycleTests.cs:706` | the `Enclosed` path is tested with a bound message only. A regression in the release and re-claim of an ambient node is event loss | the same scenario with an ambient message added |
| T-3 | `OutboxInterceptorLifecycleTests.cs:669` | the leak test does not assert that the attempt was stuck, so it passes with no attempt if the interceptor order changes | assert in the helper that one `OutboxMessageEntity` is tracked after the throw |
| D-1 | `docs/performance/release-notes.md:18, 29` | the superseded N25 rule and the old thread list (now 1, 2, 4, 8) stand next to the new rule | remove the old text |
| D-2 | `README.md:81` | says a `TransactionScope` gives no signal; the interceptor signals at save, before the scope commits (only the XML doc was corrected) | correct the line |
| D-3 | `OutboxSaveChangesInterceptor.cs:160` | "one terminal callback per save" is not exact (EF-2) | correct the comment |
| D-4 | `docs/handover-2026-11-22-review-round3.md` | section 7 lacks the suite result; section 3 has four statements that section 2 above corrects (pooled contexts, EF version, the override's reason, what the leak fix frees) and the smoke that did not reproduce | correct them |

## 4. Accepted as they are (low)

- **EF-2, from `6aaa033`.** EF invokes the `SavedChanges` event inside its `try`, so a handler that throws there gives
  `SavedChanges` and then `SaveChangesFailed` for one save. The interceptor sees both only when its first callback did not
  end the attempt (a suppressed-save swallow or the `Enclosed` keep) and a handler subscribed after it throws. A loss
  needs a nested-saving interceptor, a suppressing interceptor, a late handler that throws and a swallowed exception.
- **EF-1, older than the range.** With `acceptAllChangesOnSuccess: false`, a user transaction and a strategy retry after a
  failed commit, the rows are written in the retried transaction and no signal is sent (`SavedIn` holds the first
  transaction's id). The messages wait for the poll.
- **The `SavedChanges` override.** The handover keeps it so that an interceptor registered after the outbox one can save
  again from its `SavedChanges`. The heal path in `AddPendingMessages` already covers that case. The override changes an
  outcome only when a later `SavedChanges` detaches the outbox entities before EF's event. Keep it; the stated reason is
  wrong. Not tested with the override removed.
- **E5, `Program.cs:627`.** An arm whose dispatcher fell behind because of the variable under test is labelled "not
  comparable: rate not kept" on every row, the backlog row included. The numbers are still printed.
- **Refuted:** that `ChangeTracker.Clear()` on an open written attempt poisons the context beyond what the handover's
  deferred minor says.

## 5. Checked and found correct

- No sequence leaves `SuppressedSaves` too low, apart from EF-2. A nested save inside a later interceptor's
  `SavingChanges` rebuilds the bound entries and re-claims the released ambient nodes.
- An execution-strategy retry inside EF runs the interceptors' `SavingChanges` once. A savepoint rollback keeps the rows
  `Added`, so the attempt ends as failed.
- A cancellation inside EF's `try` reaches only `SaveChangesCanceled` (a probe test confirmed it), so `Enclosed` is not
  consumed twice.
- No lock is held across an `await`; the nested lock entries are on one thread. No behaviour depends on the
  `Pending.Value` write in `FinishSave`.
- Per save with one message, against `c0173a3`: one event add and remove more, one table lookup and one re-entrant lock
  entry more. Nothing measures it.
- The seven lifecycle tests and the notifier assertion fail without their fixes and assert on database rows. The red logs
  cover only A1.
- Kafka: the alternate array logic is right at first use, at exactly 16,384 bytes, above 1 MiB and after a shrink. No
  array is shared by two messages in flight.
- Stall arm: open loop with scheduled times in the ids, no off-by-one in the reps, the lane arithmetic is right. E5: six
  processes give six runs per arm in alternating order. E10: the removed parameter was unused.
- `test_micro.py`: 22 of 22. Each behaviour change in the range has a release note marked "not measured". No public
  member was added.

## 6. Owner decisions

| Question | Recommendation |
|---|---|
| R-2, keep `Enclosed` | yes |
| R-4, fix the nested serialization-failure path | yes, its own task |
| The flaky layout test | widen the margin or read a per-thread allocation counter; its own task. It will fail suites again |
| Runner size for N25 | 3 or more physical cores, or accept that N25 is judged only on the dedicated host |

## 7. Not run, not checked

- The full suite was not rerun for this review; the lifecycle class was not rerun on Split.
- The README's M8 command (30 s) was not run. The 6.7% bound in H-1 is arithmetic plus two 8 s smokes.
- E5, E10 and the BenchmarkDotNet N25 job were not run.
- The medians of the flaky test's passing runs are unknown (it prints numbers only when it fails), and nine runs do not
  give its failure rate.
- The lifecycle tests were not run with the `SavedChanges` override removed.
- Handover section 4 (the abandoned ideas) was not verified.
