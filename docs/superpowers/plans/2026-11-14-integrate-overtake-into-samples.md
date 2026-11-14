# Integrate `perf/overtake-wolverine` into `samples/minimal-app`

Date: 2026-11-14. Source: `origin/perf/overtake-wolverine` @ `354bff1`. Target: `origin/samples/minimal-app` @ `6866084`.

## Where things stand

- The source branch is the target plus 9 commits (`c265028`, `6521f13`, six `wip(H/P1/P2/C1/C2/E)` commits, the 7-parent octopus merge `354bff1`). A fast-forward is possible; there is nothing to merge.
- Diff: 100 files, +4,723 / -934. Library, tests, benchmarks, docs and `samples/Orders.Worker`.
- Checked in this session, in the worktree `C:\Users\tamas\source\repos\Outbox-overtake` (detached at `354bff1`):
  - `Princz.Outbox.sln` and `samples/Samples.sln` build in Release with 0 errors.
  - The Python harness tests pass: `test_compare_results.py` 30/30 and `test_gates.py` 31/31.
  - 77 container-free .NET tests pass in Release. They cover dispatcher allocation and window, worker allocation, serializer allocation, traceparent, message batch, writer lifetime, serialization and package boundaries.
- Not checked: the Testcontainers suites (PostgreSQL, RabbitMQ, both layouts). The Docker daemon was not running. The handover says they passed; this session did not confirm that.

## Review result

The review used seven lenses: dispatch concurrency, PostgreSQL storage, allocations, benchmark method, contracts and samples, completeness, and over-engineering. Two refuters tried to knock down every finding. Result: no blockers, no majors, 10 minor findings confirmed and 12 rejected.

### Fix before integrating (small, correctness or hygiene)

| # | Where | Problem | Fix |
|---|---|---|---|
| F1 | `Princz.Outbox/Outbox/BackgroundService/OutboxDispatcher.cs` `PublishWindow.Add` (~472) | `UnsafeOnCompleted` on the publisher's raw `ValueTask` runs outside a try. If a faulty custom publisher's source throws (token mismatch, continuation already set), the exception leaves without draining the publishes in flight. The batch can then be disposed while publishes are still running. This is new: before, the window awaited the dispatcher's own async wrapper. | Wrap the registration. On a throw, undo the slot and observe it as a faulted publish, so the drain loop still runs. Add one test with a publisher whose `ValueTask` source throws in `OnCompleted`. |
| F2 | `benchmarks/Experiments/e1-retry-index/Program.cs:624,700`, `e9-include-split-size` ~979 | They reflect the library's Complete and Retry SQL, which is now positional (`$1..$4`), but still bind named parameters. They fail at the first complete with "there is no parameter $1". | Bind positional parameters in statement order, or pin a private copy of the old SQL. |
| F3 | `Princz.Outbox.Persistence.Npgsql/Utils/NpgsqlCommandPool.cs:19` | `MaximumRetained = Max(cores*2, 100)` also applies to the write-buffer pools. After a burst of 100 concurrent 1,000-row units, about 100 MB stays in Gen2. | Pass `maximumRetained: Environment.ProcessorCount * 2` for the two write-buffer pools in `NpgsqlOutboxUnitOfWorkProvider`. |
| F4 | `Princz.Outbox.Abstractions/Inbox/Repository/IInboxRepository.cs:21` | The generic `ExecuteProcessingAsync<TState>` has a default body. An implementer's old `Task ExecuteProcessingAsync(Func<CancellationToken,Task>, ...)` still compiles and is silently never called, so it loses its retry strategy. | Remove the default body. The release breaks the API anyway, and both built-in repositories implement the method. |
| F5 | `docs/handover-2026-11-14.md` | The "In flight" table and "Remaining" list still show finished work as running or still to do. | Rewrite the handover to the current state. Keep only the owner items (step 8, O-1, O-5) and the documented deferrals. |

### Owner decision (conflict with the plan)

- **D1, StringPool correlation id. Decided 2026-11-14: reverted to `CorrelationId?.ToString("D")`, and the RabbitMQ package no longer references CommunityToolkit.HighPerformance.** `RabbitMqConfirmedChannel.cs:321-328` interns every correlation id through `StringPool.Shared`. Plan §4 says "Do not do: reusing MessageId or CorrelationId strings". The handover's step 3 says to do it, so the plan and the handover disagree. Correlation ids are mostly unique, so nearly every lookup misses: it still allocates, takes a shared bucket lock and keeps the string alive longer. The reuse of the 55-byte traceparent header has no test. Recommended: go back to `CorrelationId?.ToString("D")`, or measure first with an allocation test on correlated, traced rows.

### Optional (not needed to merge)

- F6 (benchmark method): the 50-call warm-up in `ComparisonHarness.cs:105` and `BrokerComparison.cs:28` does not guarantee tier-1 code (tiering delay, TieredPGO). The comments say it does. Set `DOTNET_TC_CallCountingDelayMs=0` in the gate arm environment, or warm up by time. Do this before the owner's quiet-host run, not before the merge.
- F7 (simplification, about -80 lines): `OutboxWriterLifetime` keeps two commit/dispose protocols (move EF onto the CAS path). The batch-command `CommandText` reset is duplicated (`NpgsqlBatchWriteBuffer.Reset` and `NpgsqlOutboxCommands.cs:179`): add one `NpgsqlPreparation` helper and fold the two reset test classes into one. `_preparedOn` and `_boundTo` in `NpgsqlOutboxCommands` can become a `bool[]`.
- F8 (history): `354bff1` is an octopus merge whose six parents say "may not build", and about 3.6k lines exist only in the merge. A plain `git bisect` on the target lands on non-building commits.

## Plan

1. **Branch for fixes.** `git switch -c integrate/overtake-wolverine origin/perf/overtake-wolverine` in `Outbox-overtake`. Commit this plan file there.
2. **Fixes F1-F5 and D1 (done).** One commit per fix. F1 needs a test. Then rebuild both solutions in Release.
3. **Full verification** (the Docker daemon must be running):
   - `dotnet test Princz.Outbox.sln -c Release`, then again with `OUTBOX_TEST_LAYOUT=Split`.
   - Both Python harness tests.
   - `samples/compose.yml` up, then `samples/smoke.sh`. The sample worker changed (`FaultInjectingPublisher`, `Program.cs`), and the smoke test reads `processed_on_utc`, which O-1 could change later.
3a. **Done 2026-11-14:** the suite passes on both layouts (904 tests each), and `samples/smoke.sh` passes.
4. **History (F8), owner's choice. Decided 2026-11-14: (b), squashed into one commit on `6866084`.**
   - (a) Fast-forward as is, and note `git bisect --first-parent` in the handover. Keeps the record of the parallel work.
   - (b) Squash `c265028..HEAD` into one commit on top of `6866084`. Simple, and every commit builds.
   - (c) Rebuild as linear commits, one per implementer, each building. The most work.
   - Recommended: (b) if the WIP history has no value to anyone. Otherwise (a).
5. **Integrate.** `git push origin integrate/overtake-wolverine:samples/minimal-app` as a fast-forward. Pushing needs the interactive Git Credential Manager sign-in. If `samples/minimal-app` has an open PR to `main` (PR #12), it picks the change up. Re-run its CI (Latchkey).
6. **Clean up after it lands.** Remove the `Outbox-overtake` worktree, and the `Outbox-wt\{H,P1,P2,C1,C2,E}` worktrees and `wip/perf-*` branches if they still exist.
7. **Owner, after the merge (unchanged from the handover):** quiet-host run of 10 interleaved rounds; flip the completion default to DeleteInline only if it leads at 512 B in 9 of 10 rounds and keeps the 8 KB lead (O-1); check the 128 KiB memory before deciding O-5.

## Rejected findings, kept for the record

These were refuted on reading the code: the fast-path allocation bound's headroom; the pooled `ValueTask` on `OutboxPipeline.DispatchAsync`; the traceparent allocation test's strength; the producer lane's lost interleaving; the R3/ReadSplit config mismatch; O3 setup isolation; the strictness of the O1 rule; the inbox lifetime release note; TrySend suspended-path coverage; the sample's hand-written JSON scan (the plan asked for it); the positional/named twins of insert-unnest (the protocol forces them); the per-thread scratch helper (pre-existing).
