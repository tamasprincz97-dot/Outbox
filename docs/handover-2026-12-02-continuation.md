# Handover 2026-12-02 (evening): ProtoPromise decisions, results review, earlier work

Status and next steps for branch `ccr-797285bf-fsu7qd` (PR #27): what was done, what was verified, what is open and
which runs the owner still has to make. It continues
[handover-2026-12-02-protopromise-desktop.md](handover-2026-12-02-protopromise-desktop.md).

## 0. Status update (latest first)

- **All of this work is done and on PR #27** (head after `32acda8`; title "ProtoPromise decisions (D1,
  D2/D5, D4, D7) and the 2026-12-02 review changes"). Nothing is still running and no extra git worktree is left.
  - Work packages WP1-WP10 and the integration package are cherry-picked; the follow-up fixes the review listed
    (counters.py second controls, Kafka linger texts, AMQP 1.0 probe timeout, package readmes, remaining-runs.sh, N26
    4/8-task wording) are cherry-picked too.
  - D7 is fixed in `CounterRunner` (`0bd23ce`): a full collection before every block. Reproduced and fixed on the Linux
    VM with gen0 held at 16 MB; the desktop is not verified. The caveats from its review are
    written into section 4.2 of the results page (`docs/performance/protopromise-results-2026-12-02.md`).
  - Verified on the Linux VM: solution build 0 errors; `dotnet test` 1,528 passed; python tests Micro 44, Comparisons
    35, Gates 36; standalone harnesses (Comparisons, Gates, CodecComparison, E2-E5, four samples) build.
  - The chart page is regenerated from the updated .html.
- **Next, for the owner:** the decisions listed in `docs/performance/changes-status-2026-12-02.md` (license and
  RepositoryUrl, Authors spelling "Tamás Princz", Orders.Worker's MarkProcessed default, Kafka linger default
  `53766ab` keep or revert, K1 Lanes, health checks, ConcurrentBatches/PublishParallelism defaults, R28 runner minutes)
  and the quiet-Linux-host runs in `docs/performance/measurement-plan-2026-12-02.md` (D1 A vs C = B15, D4 = B16, D8).

### Earlier status entries

- **Work packages WP1-WP10:** ten file-disjoint packages, each implemented on its own branch, reviewed and fixed where
  needed, then an integration package (release notes `# Unreleased`, measurement-plan entries,
  `docs/performance/changes-status-2026-12-02.md`). Integration steps: cherry-pick every package's commits onto
  `ccr-797285bf-fsu7qd` (integration package last), remove the temporary worktrees (`git worktree remove --force`,
  delete branches), then `docker-up`, `dotnet build Princz.Outbox.sln -c Release`, `dotnet test ... --no-build`, python
  tests in `benchmarks/Outbox.Micro`, `benchmarks/Outbox.Comparisons`, `benchmarks/Outbox.Gates`, build the standalone
  harnesses touched; push; update PR #27's description; watch CI.
- **D7 in progress** (branch `d7-counter-gc`, based on `cd6bb0b`): cherry-pick after its review verdict, then remove
  the worktree.
- **Reviews done and committed** (`1f58651`): `docs/performance/results-review-2026-12-02.md` (R1-R53, O1-O13) and
  `docs/performance/open-changes-2026-12-02.md` (S1-S44, O1-O9, B1-B7). Owner decisions in both are not implemented.
- **origin/main merged** (`afca613`); **PR #27 retargeted to `main`** (it includes PR #26's commits).
- **Integrated:** D1 `2edf8ba`, D4 `a66586a`, benchmark fix from main `0c2c851` (CI `benchmarks-dry` failure root cause:
  the lane's own save command defaulted to DeleteMessage after `8477393`), review fixes `be5498b` (the D4 mirror now uses
  `SemaphoreSlim`). D1/D4 worktrees removed.
- Known: the D1 release-note entry repeats the P06 unit error (per queue of 16, not per send); WP1 and the integration
  package fix it.

## 1. Scope agreed with the owner

1. Continue from the desktop ProtoPromise handover above.
2. **D1: go, plus option C.** Replace the RabbitMQ 0.9.1 send lock (DotNext `AsyncExclusiveLock`,
   `Princz.Outbox.Transport.RabbitMq/Outbox/BackgroundService/RabbitMqConfirmedChannel.cs:35`) with `SemaphoreSlim(1, 1)`,
   drop DotNext.Threading from the transport, and add an own-lock arm ("C") to N26 for the owner's Linux run.
3. Also: **D4** promise publisher arm (publishers lane), **D7** interleaved-runner inflation, **D2/D5** removal of P02
   and P05, and a review of **all** results with a list of the changes to make.
4. Look beyond ProtoPromise: find more changes to implement from the earlier benchmarks and earlier work.
5. Implement all high- and medium-priority changes once the reviews are finished.

Standing facts: production is mostly Linux (D6), so Linux numbers decide time; the Linux VM (4 cores, shared) only
proves a harness runs. Owner decisions D1-D9 are recorded in `docs/performance/protopromise-results-2026-12-02.md`.

## 2. State of git and GitHub (when the work started)

| What | State |
| --- | --- |
| Branch | `ccr-797285bf-fsu7qd`, pushed. Base commit `1315831` (= `bench/protopromise-guide`, PR #26) |
| Commits on it | `cd6bb0b` bench: remove ProtoPromise items P02 and P05 (D2, D5) |
| PR | **#27** `ccr-797285bf-fsu7qd` -> `bench/protopromise-guide` (stacked on #26); later retargeted to `main` |
| PR #26 | Now targets `main` (PR #25 merged 2026-12-02 10:51 UTC), mergeable, clean. Merge #26 before #27, or retarget #27 to `main` after |
| CI on #27 | Was running at 21:45 UTC (tests SingleTable/Split, pack, masstransit-floor, benchmarks-dry). Latchkey jobs skipped/neutral |

**Warning (from the desktop handover):** a git worktree nested in the checkout gives BenchmarkDotNet two projects with
one name. After merging their commits, remove such worktrees (`git worktree remove --force <path>`; then
`git branch -D` the temporary branches) **before** running any BenchmarkDotNet job from the main folder.

## 3. Work items and what each had to verify

| Item | Content |
| --- | --- |
| ProtoPromise decisions | D2/D5 removal (done, `cd6bb0b`), D1 lock + C, D4 promise arm; each followed by an independent review |
| Results review | Every `docs/performance/*.md` group read, findings checked, one change list |
| Earlier work | Earlier Outbox work from 2026-11-02 to 12-02, 33 unmerged branches, raw result folders and CI gates; findings checked, one change list |
| D7 interleaved inflation | Investigation (with a possible `CounterRunner` fix), then a review trying to refute it |

Verification required per item:

- **D1**: build `Princz.Outbox.sln -c Release`, the whole test suite (`docker-up` first), a smoke run of N26 with all
  three arms, a throwaway stress test of the own lock, a release-notes entry marked *not measured*, D1 marked done on the
  results page. The known risk is that `SemaphoreSlim.Dispose` does **not** wake waiters (DotNext's lock fails them with
  `ObjectDisposedException`), so every dispose/close path of `RabbitMqConfirmedChannel` must not leave a waiter
  hanging. Also exception types on cancel and double release, and the `TryAcquire` fast path (`:125`) pairing.
- **D4**: row `RabbitMQ.Client-confirmed-promise-p16` (or similar) in `benchmarks/Outbox.Comparisons`, differing from
  `RabbitMQ.Client-confirmed-raw-p16` only in async plumbing; README with the owner's Linux command; plus a <=15-line
  assessment of whether ProtoPromise's flowing switch is acceptable in a library (evaluation points 1 and 2).
- **D7**: hypotheses: cross-arm gen0 GCs inside blocks, GC settings vs BDN, 40 ms blocks, calibration, thread pool;
  fix in `CounterRunner` (e.g. full collection between blocks, gen0 column) or document the limit; update guide and the D7
  row.

## 4. Integration procedure

1. **Integrate the implementation work.** For each of D1, D4, D7: read the implementation report *and* the review
   verdict. Fix every "needs-fix" issue first. Then `git cherry-pick <sha>` onto `ccr-797285bf-fsu7qd` in the main
   folder. Expect small conflicts in `docs/performance/protopromise-results-2026-12-02.md` (status column) and possibly
   `benchmarks/remaining-runs.sh`.
2. **Verify on the merged tree** (no claim without output): `docker-up`; `dotnet build Princz.Outbox.sln -c Release`;
   `dotnet test Princz.Outbox.sln -c Release --no-build`; python tests under `benchmarks/Outbox.Micro` and
   `benchmarks/Outbox.Comparisons` (`test_*.py`); a dry/short run of N26 and of the new publishers row. Remove nested
   worktrees before BDN (section 2).
3. **Merge the two change lists** (results review + earlier work) into one document,
   `docs/performance/changes-review-2026-12-02.md`: dedupe across both, keep evidence citations, keep the owner-decision
   subsection and the dropped appendix. Commit it.
4. **Implement every high- and medium-priority item** of that list that does not need an owner decision.
   - Group items by touched files so parallel work on separate branches does not collide; each item is implemented,
     then reviewed independently; then cherry-pick, build, full tests, as in step 2.
   - Library behaviour changes: a release-notes entry each; mark *not measured* where no Linux number backs it.
   - Items of kind `decision-for-owner`: do **not** implement; list them for the owner with a recommendation.
   - Items of kind `unmerged-work`: bring over only what the list says main lacks, with the branch's own tests; never
     rewrite or push those branches.
   - Low-priority items: leave listed, not done.
5. Push `ccr-797285bf-fsu7qd`, update PR #27's description (what landed, what is not measured, the owner's runs to do),
   and keep watching CI until green.

## 5. Owner runs still to make (cannot be decided on the VM)

| Run | Where | What it decides |
| --- | --- | --- |
| N26 (`N26_RabbitMqSendLock`) with Control / Semaphore / Own arms | Quiet Linux host | D1's choice between `SemaphoreSlim` and the own lock |
| Publishers lane row `RabbitMQ.Client-confirmed-raw-p16` before/after D1 | Quiet Linux host | D1 end to end |
| Publishers lane promise row vs raw-p16 | Quiet Linux host (reserved cores) | D4 (internal `async Promise`) |
| Interleaved counters after the D7 fix | Linux with PMU | Whether P03/P04 interleaved time now matches BDN |
| Ultra profiles (D8) | Linux, with D4's run | Where promise code saves cycles |

## 6. Open items and risks

- D1's dispose/waiter semantics: check the review verdict before merging.
- D4's flowing switch: a process-wide, one-way ProtoPromise setting; whether a library may set it is an owner decision
  (the D4 assessment goes into the merged change list).
- D9 housekeeping: remove the ProtoPromise package once D1 and D4 are settled; merge #26 then #27.
- Untracked `benchmarks/desktop-host.ps1` lives only on the desktop; the owner decides whether to commit it.

## 7. Where things are

| What | Where |
| --- | --- |
| Decisions D1-D9 and the results | `docs/performance/protopromise-results-2026-12-02.md` |
| Previous handover | `docs/handover-2026-12-02-protopromise-desktop.md` |
| Run guide | `docs/performance/protopromise-benchmarks-guide.md` |
| Send lock | `Princz.Outbox.Transport.RabbitMq/Outbox/BackgroundService/RabbitMqConfirmedChannel.cs` |
| N26 | `Princz.Outbox.Benchmark/Benchmarks/Micro/RabbitMqSendLockBenchmarks.cs` |
| Interleaved runner | `Princz.Outbox.Benchmark/Benchmarks/Micro/CounterRunner.cs`, `benchmarks/Outbox.Micro/counters.py` |
| Publishers lane | `benchmarks/Outbox.Comparisons/PublisherComparison.cs`, `README.md`, `run-ci.sh` |
| Release notes | `docs/performance/release-notes.md` |
