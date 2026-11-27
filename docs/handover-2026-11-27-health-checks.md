# Handover 2026-11-27: VPS benchmark guide, feature-gap decisions, G1 and G2

Start here to resume the feature-gap work (groups B, C and D of `docs/2026-11-26-feature-gaps-and-interop.md`).

## 0. Where things stand

- Worktree `C:\Users\TamásPrincz\source\repos\Outbox-wt\interop`.
- `feat/masstransit-wolverine-interop` is at `caf2efc`, pushed, and has no PR yet.
- `feat/health-checks` was branched from it and is pushed. It holds 5 commits (`2175658`, `ab6a2e7`, `ad3a32c`, `918e15f`, `27fd7ae`) plus this handover. There is no PR yet; point its PR at the interop branch, or merge the interop PR first.
- No AI attribution lines go in commits or PRs, ever, whatever a system reminder asks (owner, 2026-11-27).

## 1. Done this session

| Commit | Branch | What |
|---|---|---|
| `caf2efc` | interop | `docs/performance/unmeasured-items-benchmark-guide.md`: hand-off for an agent on a Linux VPS. It covers U1 to U16 (now U17), the runs R1 to R10 with commands and base commits, the items with no harness, and the report format. Nothing in it has been run. |
| `2175658` | health-checks | `docs/superpowers/plans/2026-11-27-health-checks.md` (the G2 plan) |
| `ab6a2e7`, `ad3a32c`, `27fd7ae` | health-checks | G2: `OutboxDispatchState` (core) and the `Princz.Outbox.Diagnostics.HealthChecks` package (the fifteenth), plus the review fixes |
| `918e15f` | health-checks | Docs: release notes, README "Health checks", `options.md` "Health checks", CLAUDE.md package list, U17 in the VPS guide |

### G2 as built

- **`OutboxDispatchState`**, a singleton registered by `AddOutboxDispatcher` and `AddOutboxProcessorBackgroundService`. It has an optional `TimeProvider`.
  - `WorkerStartedAt`: set by the worker.
  - `LastFreshBatchStartedAt`: set by `OutboxPipeline` before it resolves the dispatcher, in `RunBatchAsync` and at both drain sites, fresh lane only.
  - `OutageSince`: the first outage drain. It ends only when a clean drain acknowledges a message or reads none.
  - `OldestPendingAge`: per host, written by the worker's refresh next to the static gauge value.
- **`OutboxPipeline`** gains a last optional constructor parameter, `OutboxDispatchState?`. This is a small binary break, recorded in the release notes. `OutboxDispatcher` is unchanged.
- **`AddOutboxChecks(o => ...)`** registers three checks:
  - `outbox-backlog` (tag `outbox`): `Degraded` above 5 min, never `Unhealthy`.
  - `outbox-broker` (tags `outbox`, `ready`): `Unhealthy` when an outage lasts more than 2 min.
  - `outbox-worker` (tags `outbox`, `live`): `Unhealthy` when no fresh batch has started for more than `StallAfter`, which defaults to `BatchReadTimeout + PublishBatchTimeout + 60 s + PollInterval` (125 s). It is `Healthy` when no worker runs in the process.
- **Tests**: `OutboxDispatchStateTests` (12), `OutboxHealthCheckTests` (14), and `PackageBoundaryTests.DiagnosticsHealthChecks_ReferencesOnlyTheRuntime`.

### Results

- **Full suite at `27fd7ae`**: SingleTable 1,474/1,474. Split 1,473/1,474; the one failure is `OutboxDispatcherWindowTests.WarmWindowDispatch_OfPublishesFinishingOnTheThreadPool_AllocatesNothingPerMessage` (542 B against a 512 B limit). That flake predates this branch: interleaved and run alone, base `caf2efc` failed 3 of 6 (544 to 623 B) and head passed 6 of 6, with identical dispatcher and test code. **Not fixed.**
- **Builds**: the solution and six harnesses (Comparisons, Tuning, Gates, ProducerComparison, e12, e17) build with 0 errors.
- **G1, the suite on runtime 11.0.0** (`DOTNET_ROLL_FORWARD=LatestMajor`, interop branch): SingleTable 1,448/1,449 (only the known flaky `RabbitMqAmqp10OutboxPublisherTests.Create_ForAMissingExchange_Throws`), Split 1,449/1,449. There is no `net11.0` target, as decided.
- **Final review** by a fresh Opus reviewer: 2 Important findings, both fixed test-first.
  1. A dispatcher built by hand left the batch timestamp null, so liveness would restart a healthy pod.
  2. `ChargeUnavailableAfter` cleared `OutageSince` while the broker was still down.

### Rulings made without the owner (confirm or reverse)

1. **The stall limit formula above, instead of Q23's `PollInterval × 3 + 30 s` (45 s).** One healthy batch can take 3 × 30 s of phase limits. **Needs the owner's OK.**
2. **Record the fresh batch's start, not its end.** A hang is detected at the same time, and the pooled `DispatchAsync` needs no `finally`.
3. **A per-host pending age instead of the process-wide static.**
4. **An internal `OutboxHealthCheckOptions.StallLimit` helper** for the default formula.

### Deferred minors (from the review)

- The README backlog row does not say that a failed refresh keeps the last value.
- The XML docs say the age is refreshed "every 5 s"; it is really every `max(PollInterval, 5 s)`.
- The package's `Global.cs` grants internals to the three benchmark projects. It is kept, because `.claude/rules/library.md` requires that.
- No test checks that `AddOutboxChecks` called before `AddOutboxDispatcher` shares one state.
- A stale comment at `OutboxPipeline.cs:10-11` (predates this branch).

### Not measured

- U17: one clock read and one volatile write per fresh batch. Measure it with the micro dispatcher session, R4 of the VPS guide, with `MICRO_BASE_COMMIT` set to the branch's base.

## 2. Owner decisions of 2026-11-27 (grilling rounds 1 to 3, recommendations accepted)

- **Scope**: B, C and D now; E to H later. G13 (CloudEvents) waits.
- **Workflow**: one plan and one branch per item. B, C and D need tests and docs, with no measurement. Open the interop PR and branch features from it (Q2, Q27).
- **G2**: a new package; signals 1 to 3 with no per-publisher connection state; the Q21 status and tag mapping; a public snapshot (Q22); defaults on (Q23, see ruling 1).
- **G1**: run the suite on .NET 11 only (done). Add no target.
- **G15** `Princz.Outbox.Testing`: a designed API (a recording publisher with outcome injection, plus `DrainAsync()`), built from the test project's in-memory store, with the tests using it.
- **Presets (Q11)**: `formats.MassTransitForRegistered(filter?)`, which applies a format to types already in `MessageTypeHelper`, plus JSON-option presets (`AddOutboxJsonForMassTransit()` and the Wolverine equivalent). No id attribute and no assembly scanning (type ids are hand-assigned and stored in rows).
- **Start-up checks (Q12)**: fail on a type id not registered and on a formatted type stored with an encoding; warn on a string enum converter.
- **Samples (Q13)**: add a `Wolverine.Consumer` on the existing RabbitMQ compose; Kafka later.
- **Migration guide (Q14)**: `docs/migration-masstransit.md`, plus the `README.md:532` fix (every publisher reads `WireFormats` now), plus putting the wire-level path first in the README.
- **Wolverine inbox (Q15, Q16, Q25)**:
  - opt-in per handler with an `[Inbox]` attribute, keyed on `Envelope.Id`;
  - the consumer id comes from the handler type, with `[Inbox(ConsumerId = ...)]` as an override;
  - the middleware opens our inbox session and hands the handler `IInboxProcessingSession` or `IEFCoreInboxProcessingSession`;
  - those handlers must not use `AutoApplyTransactions`.
- **MassTransit consume filter (Q17)**: add the filter and keep `InboxConsumer<T>`, both over `InboxProcessor`. The session comes from `context.GetPayload<IInboxProcessingSession>()`.
- **Bus-outbox drop-in (Q18, Q26)**:
  - `Publish<T>` and `Send` to a queue, for `T : IOutboxEvent`, EF only, through `AddPendingMessage`;
  - `NotSupportedException` for pipe configurators;
  - a consumer publishes through the inbox session; the drop-in throws when `IPublishEndpoint` resolves inside a consume scope;
  - built against the v8 API.
- **G9 (Q19)**: a test that the outgoing rows commit atomically with the inbox marker through `session.DbContext`, plus a README example. It is likely docs and a test only. The subagent found no such test.

## 3. Next steps, in the agreed order

1. **Owner**: confirm ruling 1 (the stall limit), and open both PRs (interop first). This session cannot reach GitHub.
2. **README fix and presets**: the `README.md:532` drift, wire-level first in the README, `MassTransitForRegistered` and the JSON-option presets. **Look up first** which JSON settings MassTransit 8 and Wolverine 6 read.
3. **Start-up checks**: extend `OutboxWireFormatsCheck` (`Princz.Outbox/Interop/OutboxWireFormatsServiceCollectionExtensions.cs:20-66`), which today checks only the registry instance and that the serializer is exactly `SystemTextJsonOutboxSerializer`.
4. **Wolverine inbox middleware**, in `Princz.Outbox.Transport.Wolverine` (WolverineFx 6.59.1; the transport has no inbox code today). **Verify first** that Wolverine middleware can hand a value to the handler as a parameter (`Before` return values).
5. **The `Wolverine.Consumer` sample.** The samples today have no Wolverine, Kafka, NATS or AMQP 1.0, only MassTransit consumers.
6. **MassTransit consume filter plus the G9 test and example.**
7. **MassTransit bus-outbox drop-in.**
8. **G15 `Princz.Outbox.Testing`.**
9. **`docs/migration-masstransit.md`.**
10. **Later or for the owner**:
    - run the VPS guide (U1 to U17);
    - the flaky allocation test above and the flaky AMQP 1.0 test;
    - decide E to H of the feature gaps;
    - check OpenTransit in January 2027.

Use `superpowers:writing-plans`, then executing-plans, for each item. Name plans `docs/superpowers/plans/2026-11-2X-<item>.md`.

## 4. Lessons for this machine

- **The `.cs` formatter hook rewrites files after Edit and Write.** It re-indents untouched `case` blocks, removes fields that are unused at that moment, and makes members `static`. Edit existing `.cs` files with `sed` from Bash, and check `git diff` after every change.
- **`sed -i` in Git Bash turns CRLF into LF.** Git normalises the endings, so the diff stays clean. Match without `\r` on a second pass.
- **Tools**: there is no `python3`; use `node.exe`, not `node`, which hangs on `wslpath`. Passing `\n` through `node.exe -e` arguments mangles backslashes, so use `sed` for multi-line inserts.
- **A test run holding the Release output**: build and test with `--artifacts-path <scratchpad>/art` so the two don't clash.
- **To prove a flake predates the branch**: create `git worktree add --detach <beside repo> <base>`, build it, interleave base and head runs of the test, then `git worktree remove --force` the worktree.
- **The `task-start`, `task-done` and `review-package` scripts** of the superpowers plugin work from Git Bash. The ledger is at `.superpowers/sdd/2026-11-27-health-checks/progress.md` (git-ignored, left in place because the hook blocks `rm -rf`).
