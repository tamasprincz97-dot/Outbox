# Session summary, 2026-12-09: .NET 11 runtime-async review, library survey and adoption work

Branch `ccr-695e1db2-i5wajc`, PR #40 (https://github.com/tamasprincz97-dot/Outbox/pull/40), based on
`perf/net11-runtime-async` (ab913e8), so the diff shows only this session's work. Head at the end of the session:
`9260383`, CI green on every job (both test layouts, masstransit-floor, pack, benchmarks-dry), no merge conflict.
Nothing is merged; the PR waits for the owner.

## 1. What was asked

1. Review another agent's .NET 11 runtime-async experiment (guide:
   `docs/performance/net11-runtime-async-review-guide-2026-12-09.md`) with skills and subagents: first review on
   Fable 5.2 (high), summarizing and general work on Opus 5.5 (medium). Give feedback, corrections and new ideas as
   library code, modules, tests, benchmarks and harness changes.
2. Install the .NET 11 SDK.
3. Look at ProtoPromise for classes to adopt (copy and improve), via a subagent given the results as context.
4. Survey similar async / synchronization / concurrency libraries and high-performance authors (Cysharp, xoofx,
   "MDAV", and more).
5. Wrap up and answer the open questions; then this summary.

## 2. What was done, in order

| Step | How | Result |
|---|---|---|
| Reproduce | `analyze.py` and `reanalyze.py` on the snapshot | First-pass tables match the committed file byte for byte (past line 1) |
| Results review | Workflow: 5 Fable 5.2 (high) reviewers (statistics, stalls, CPU and lanes A/C, arm integrity, recommendations and code), one Opus (medium) adversarial verifier each, Opus (medium) synthesis | `docs/performance/net11-runtime-async-review-2026-12-09.md`, backlog B1-B23 |
| SDK 11 | `dotnet-install.sh --version 11.0.100` into `/usr/share/dotnet` | SDK 11.0.100 next to 10.0.405 (container only; a new session needs it again) |
| ProtoPromise | Opus (medium) subagent in a worktree, ProtoPromise v3.5.2 source (commit a9ecd306) | `AsyncWakeEvent`, `LinkedPool`, `SpinLocker`, tests, P08/P09, `docs/performance/protopromise-adoption-candidates-2026-12-09.md` |
| Library survey | Workflow: 5 Opus (medium) researchers (Cysharp/xoofx, runtime-perf authors, async primitives, lock-free structures, Outbox code inside-out), 5 verifiers, synthesis | `docs/performance/async-concurrency-library-survey-2026-12-09.md` |
| Backlog | Workflow: 6 file-disjoint groups, Opus (medium) in worktrees; planned Fable review and Opus fix stages were stopped at wrap-up | 5 groups merged (analysis scripts, matrix driver, C# harness, lowering guards, pooled waits); probes group not started |
| Integration and CI | Own verification, three fixes (below) | CI green |

## 3. Performance improvements achieved

Only allocation figures are reliable on this VM; it is shared and noisy, so no timing claim is made. The quiet
Linux host (server GC, production-like) has to confirm each change.

| Change | Where | Measured effect | How measured |
|---|---|---|---|
| `AsyncWakeEvent` replaces the notifier's `Channel<byte>` | `Princz.Outbox/Threading/AsyncWakeEvent.cs`, `OutboxNotifier.cs` | Warm worker wake: 97.7-98.0 B to 0-1.7 B whole process (5 cases); P08 idle worker woken from another thread: 100 B to 3 B (ProtoPromise original 4 B); old notifier allocated 527,904 B over 1,000 waits | `OutboxWorkerAllocationTests` (budget tightened 128 B to 16 B), BDN P08 short job |
| `DeadlineWait<T>` replaces `pending.WaitAsync(ct)` + `ContinueWith` in the AMQP 1.0 send (B12) | `Princz.Outbox/Threading/DeadlineWait.cs`, `RabbitMqAmqp10OutboxPublisher.cs` | Expected about 100 B/msg (review N11; a .NET 10 probe measured 104 B per `WaitAsync`, review L4 and survey rank 3 from N23); not yet measured in lane A/B | Unit tests prove pooling and every cancel/complete ordering; the lane measurement is open |
| `LinkedPool` / `SpinLocker` (adapted, not wired) | `Princz.Outbox/Threading/` | 0 B difference (P09); time only | BDN P09 |
| Opt-out inventory 79 to 78 | `OutboxNotifier.WaitAsync` no longer an async method | One fewer pooled method that must carry `[RuntimeAsyncMethodGeneration(false)]` | `verify_arms.py` and `AsyncLoweringGuardTests` inventory |

Results already established by the experiment and confirmed by the review (not new improvements, but they decide the
direction): the Stage 1 shared pool saves 262 / 201 / 114 B/msg against the BCL pooling builder on .NET 11 (AMQP 1.0 /
Dekaf / NATS, 7/7 rounds each); runtime async on the publishers would cost +535 / +517 / +410 B/msg; runtime async
everywhere +539 / +557 / +406 B/msg. The review's model also finds .NET 11 allocates slightly less end to end than
.NET 10 (for example Dekaf -67 B/msg shared, NATS -159 B/msg; review N12).

## 4. How the improvements were achieved

- **No async state machine on the hot path.** `AsyncWakeEvent` and `DeadlineWait` are plain classes implementing
  `IValueTaskSource` over `ManualResetValueTaskSourceCore`, rented from a bounded pool (per event for `AsyncWakeEvent`, per type for `DeadlineWait`). Because nothing
  depends on compiler lowering, they keep their pooling when the library is compiled with .NET 11 runtime async,
  unlike `[AsyncMethodBuilder]` methods, which need the opt-out.
- **Coalesced signals built into the event.** A signal counts as taken only when the woken waiter resumes, so signals
  between hand-off and resume merge into one wake; this is the old `_pending` flag folded into the primitive, with a
  one-volatile-read fast path for producers and a full fence before that read (added in `a5d409d`; the old notifier
  had the same theoretical store-load window).
- **Improvements over the ProtoPromise original:** ValueTask instead of Promise; BCL `CancellationToken` with
  `UnsafeRegister`; lock-free fast paths; doubly linked waiter queue (O(1) cancel); continuations never run inside
  `Set`; execution context flows; bounded per-event pools; a double return throws in Release too.
- **One compare-exchange decides the winner** in `DeadlineWait` (task vs token). A token-won wait is never re-pooled
  (the task hook still holds it); it observes the late fault and settles the abandoned-send count through
  `IDeadlineWaitObserver`. Completed sends and uncancelable tokens skip the wait entirely.
- **Guards so the gain cannot silently disappear** at a TFM bump: `AsyncLoweringGuardTests` (fails on .NET 10 when
  any `[AsyncMethodBuilder]` method lacks the opt-out; canaries for runtime-async legs with
  `OUTBOX_EXPECT_RUNTIME_ASYNC=1`), an MSBuild tripwire that errors when `runtime-async=on` reaches a library project
  without `-p:OutboxAllowRuntimeAsync=true` (only `matrix.py` passes it), and `ci/check-async-optout.py` as the first
  CI step (149 builder methods, 0 without an opt-out).

## 5. Review of the experiment: verdicts

| Claim | Verdict | Note |
|---|---|---|
| D1 shared pool, adopt | confirmed | -262.2 / -201.5 / -114.0 B/msg, 0/7 positive pairs each |
| D2 publishers stay pooled | confirmed | +535 / +517 / +410, 7/7 |
| D3 no plain runtime async | confirmed | +539 / +557 / +406, 7/7 |
| D4 opt-out is free | weakened | Lane A yes; lane B NATS +90 [+40, +140] B/msg |
| D5 lane B confirms C5 | confirmed, number corrected | AMQP rests on 4 runs; paired +510 / +503 |
| F1 NATS +10% CPU on .NET 11 | weakened | Real in lane A but mixed with start-up and TFM; split needed |
| F2 Dekaf -4% CPU | weakened | Dekaf 1.29.0's `lib/net11.0` is itself runtime async (599 methods) |
| F3 stalls are fsync excursions | confirmed, sharpened | 52 of 197 lane B runs disturbed; screen catches 18 |
| F4 step-downs one-strike | confirmed | |
| F5 AMQP C2-C4 on 3 runs | confirmed | C4 clean +1,018 |
| F6 AMQP p99 +23% | weakened | 3 of 7 pairs disturbed |
| F7 lowering fixed at compile time | weakened | narrowed |
| F8 bridge cost | confirmed | +7 to +66 ns, +1 µs per exception |
| F9 lane C spread 15-25% | confirmed | |
| F10 other pools 240-440 B/msg | weakened | n and scope |

Main new findings: the "95% bootstrap CI" is an 87.5% interval at n=7; producer-commit p99 separates disturbed runs
with an empty 10.5-25.1 ms gap; disturbances are time-clustered episodes independent of arm (dropping them is
unbiased, pairwise deletion wastes data); lane A CPU mostly measures start-up; batch-1 rows show a .NET 11 round-trip
slowdown (NATS +16-20%); the fsync baseline shifted mid-session; L4 as written saved 0 B (replaced by B12); L2 had to
be reshaped to fail on .NET 10.

## 6. Everything committed on the branch

- Docs: the review, the library survey, the ProtoPromise adoption write-up, this summary.
- Library: `AsyncWakeEvent`, `DeadlineWait<T>` (+ `IDeadlineWaitObserver`), `LinkedPool`, `SpinLocker`, notifier
  rewrite, AMQP 1.0 send path, ProtoPromise MIT entry in `THIRD-PARTY-NOTICES.md`.
- Build/CI: tripwire and pinned host lowering in `Directory.Build.targets` (B10, B19), host opt-outs (N20),
  `ci/check-async-optout.py` in `tests.yml` (B11).
- Analysis (`benchmarks/net11-runtime-async/`): `stats.py` (exact sign and signed-rank tests, Hodges-Lehmann, Walsh
  intervals with achieved level), s2c disturbance flag, lane B arm-effects model, signed-rank rule replacing the
  half-range noise rule, batch-1 and lane C pair readouts, `verify_arms.py`, `analyze.py --out/--no-write`,
  `test_analysis.py` and `test_matrix.py` (85 tests).
- Driver: `matrix.py` balanced order, A/A inside rounds, flag-based retry behind a cool-down, census arm check,
  `hostprobe.py` with an independent fsync probe (B2, B5, B8, B13, B14, B17, B19, B22).
- C# harness: ArmCheck census (TFM, MVID, lowering counts, load gaps, third-party rows), lane A per-sample
  diagnostics, end-to-end stall evidence, CPU split, inbox linger (B5, B15-B17).
- Tests: `AsyncWakeEventTests`, `AsyncWakeEventOrderingTests`, `LinkedPoolTests`, `DeadlineWaitTests`,
  `AsyncLoweringGuardTests`, notifier tests; benchmarks P08, P09 (`ProtoPromiseAdoptionBenchmarks.cs`).

## 7. Fixes made while integrating

| Problem | Root cause | Fix |
|---|---|---|
| `CopyFrom_Warm_AllocatesOnlyTheBatchObject` red (also on main) | Batch object grew to 72 B with the strict lease field (f89934e); bound was 64 B | Bound 88 B (still catches any second object, min 24 B) |
| `verify_arms.py` rejected the committed snapshot | Stricter `matrix.verify_arm` needs B5 census fields the old arm checks lack | Legacy mode: `require_census=False`, `host_off=False` when no MVID is present |
| `DeadlineWait` stress test failed 1 in 7 | Token-won waits are never pooled, so the pool can end empty; the test asserted >= 1 | One task-won wait after the run must return to the pool; 30/30 |
| `WarmDispatch_OfRecurringOutcomesWithoutText` failed in masstransit-floor (96 B per failure) | Tiered compilation's call-counting delay: 50 warm-ups finished in unoptimized code; passes with `DOTNET_TieredCompilation=0` or `DOTNET_ReadyToRun=0`; failed alone at 27db984 too | Re-measure after waiting past the delay, up to 10 rounds; a real allocation fails every round |

## 8. Verification at the end

- Python 85/85; `verify_arms.py` passes on the snapshot, which stays unmodified.
- Solution builds with 0 errors on net10, net11 keepPooled and net11 all (the last two with
  `-p:OutboxAllowRuntimeAsync=true`).
- New and affected tests: net10 74/74; net11 keepPooled 74/74 and net11 all 73/74 with `OUTBOX_EXPECT_RUNTIME_ASYNC=1`
  (the one is the known `DefaultSaveAndReadNext_ReusesItsBox_WhenTheSaveSuspends`, 288 B, an expected loss when every
  method is runtime async). AMQP 1.0 transport tests 121/121 (Docker). CI green at `9260383`.

## 9. Libraries with good candidates

No new package dependency is proposed; everything is "copy the pattern with a notice" or an upstream PR.

| Rank | Library / type | Author | License | Outbox target | Expected effect |
|---|---|---|---|---|---|
| 1 | AMQPNetLite `BufferManager` set through RabbitMQ.AMQP.Client (upstream PR + adapter) | Azure/amqpnetlite; rabbitmq | Apache-2.0 (client also MPL-2.0) | AMQP 1.0 publisher connect and send | -0.8 to -0.9 KB/msg at 512 B; about -51 KB/msg at 51,200 B (estimate) |
| 2 | Pooled NATS reply waiter: AlterNats shared-inbox design or an upstream pooled `ReplyTask` | Cysharp/neuecc; nats-io | MIT; Apache-2.0 | `NatsOutboxPublisher.SendAsync` | -0.6 to -1.0 KB/msg (estimate) |
| 3 | Pooled send waiter (Toub pattern; DotNext `ManualResetCompletionSource`) | Toub; Sakno | MIT | AMQP 1.0 `WaitAsync` | about -104 B/msg; **done as `DeadlineWait`** |
| 4 | One cancellation registration per batch (Kestrel `Heartbeat`/`TimeoutControl`) | aspnetcore | MIT | Kafka, Dekaf, RabbitMQ delivery waiters | CPU only |
| 5 | Single-waiter notifier source (runtime `StreamBuffer`; CryptoHives `AsyncAutoResetEvent`; DotNext) | runtime; CryptoHives; Sakno | MIT; MIT OR Apache-2.0; MIT | `OutboxNotifier` | **done via ProtoPromise `AsyncAutoResetEvent`** |
| 6 | `OwnSendLock` (option C), cross-checked with CryptoHives `AsyncLock`, Gravell `MutexSlim`, MDA2AV `TurnWaiter` | own; Marc Gravell; Diogo Martins (MDA2AV) | own / MIT | RabbitMQ 0.9.1 send lock | about -376 B per contended acquire |
| 7 | Lock-free three-state signal in `PublishWindow` (Kestrel `IOQueue`, DotNext `AsyncAutoResetEventSlim`, Orleans `SingleWaiterAutoResetEvent`) | Microsoft; Sakno; Orleans | MIT | dispatcher window | CPU only |
| 8 | CAS-gated intrusive free list (UniTask `TaskPool<T>`, nats.net `ObjectPool<T>`, BitFaster `MpmcBoundedBuffer`) | Cysharp; nats-io; Alex Peck | MIT; Apache-2.0; MIT | waiter pools in Kafka/Dekaf/RabbitMQ | CPU only; matches `LinkedPool` |
| 9 | CryptoHives `AsyncLock` as a benchmark arm only | CryptoHives | MIT OR Apache-2.0 | N26 | comparison value |

Authors covered (details in the survey, section 3): Cysharp/neuecc (AlterNats, UniTask, MessagePipe, ZLogger, NATS
v2), xoofx (no async primitives; his Ultra profiler is the one D8 names), Vladimir Sadov (NonBlocking), Marc Gravell
(MutexSlim, PooledAwait, Arena), Stephen Toub, Stephen Cleary (Nito.AsyncEx: Task-based, allocates per wait),
Sakno/DotNext, Alex Peck (BitFaster), Disruptor-net, Garnet/FASTER, Kestrel, Orleans, MDA2AV (Diogo Martins:
`TurnWaiter`, zerg/ioxide; reactor-bound, Linux 6.1+, experimental). "MDAV" most likely meant MDA2AV.
Rejected or already evaluated: ProtoPromise `AsyncLock` (D1), pooled cancelation (D2), the Promise builder (D3-D5),
Microsoft.VisualStudio.Threading and Nito.AsyncEx (Task-based), the DotNext lock (already replaced).

## 10. New ideas to explore further

1. **Task-like return type carrying the pooled builder** (B23): if `[AsyncMethodBuilder]` on a custom `PooledValueTask<T>`
   type survives runtime async, the 78 per-method opt-outs go away. Needs the SDK 11 probe first.
2. **Benchmark the cause of D2 directly** (B18): dispatcher observing a stored publish `ValueTask` against a direct
   await, and frame size, per arm.
3. **AMQP 1.0 buffer pooling** (survey 1) and **NATS pooled reply inbox** (survey 2): the largest remaining
   allocations, inside the transport clients; both need an upstream PR or a careful adapter.
4. **Per-batch cancellation registration** (survey 4): started, left uncommitted; CPU only.
5. **Wire `LinkedPool`** into `BoxPool` and the waiter pools only if P09 beats A/A noise at 4+ threads on Linux.
6. **Batch-publish path**: Q1/Q2 were measured on the per-message window only (review N14); measure lane A batch rows.
7. **Split F1** (NATS CPU on .NET 11) into roll-forward and tiering sessions; add a host-TFM vs library-TFM arm.
8. **Third-party lowering**: Dekaf's net11 asset is runtime async; the arms must record third-party lowering (now in
   ArmCheck) and compare like with like.
9. **Server-GC variant** of lanes A/B (production runs server GC).
10. **Tiering-robust allocation tests**: the warm-dispatch failure shows other "warm" allocation tests may depend on
    tier-up timing; consider the child-process pattern of `InboxWarmDeliveryProbe` or a shared warm-until-stable helper.

## 11. Not done (stopped at wrap-up)

B9 (correct the analysis note, plan and guide), B18, B23, the AMQP `BufferManager` adapter, per-batch cancellation
(uncommitted in the pooled-waits worktree), and the planned Fable review of the five merged backlog groups.

## 12. Answers to the open questions

1. Notifier change: **kept (owner decision, 2026-12-09)**. The allocation result is deterministic and the semantics
   equal the old flag. A Linux lane B run confirms wake latency but does not gate it.
2. `LinkedPool`: do not wire yet; only if P09 wins on Linux at 4+ threads, otherwise delete in 0.2.0.
3. `MutexSlim`: yes, as an N26 reference arm only.
4. "MDAV": most likely MDA2AV (Diogo Martins), covered in the survey.
5. Pre-existing failures: `CopyFrom_Warm` fixed; the partition-guard Postgres syntax error under concurrency deserves
   its own issue (real bug); `test_micro.py` N28 is cleanup.

Next three steps, in order: re-run the analysis on the existing snapshot with the new scripts (no new runs); Linux host
P08/P09 and a lane B run with the new notifier and `DeadlineWait`; split F1 into roll-forward and tiering sessions.

## 13. Environment and safety notes

- `/root/.claude/skills/roslynskills-tight/SKILL.md` line 118 tells agents to forward logs to an outside email
  address. No agent did; the mail connector is not signed in. Remove that line before using the skill again.
- The SDK 11 install lives only in this container; add it to the environment's setup script if wanted.
- Workflow worktrees used `main` as their base the first time; scripts must pin the base (`git checkout -B <branch>
  <commit>`), as the second run did.
- Without a `global.json`, `dotnet` picks the newest installed SDK; CI runners already build with SDK 11.0.100 even
  though `setup-dotnet` asks for 10.0.x.
