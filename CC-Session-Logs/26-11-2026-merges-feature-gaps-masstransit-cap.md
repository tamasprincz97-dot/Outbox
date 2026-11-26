# Session Log: 26-11-2026 - merges, feature gaps, MassTransit cap

Continues `CC-Session-Logs/25-11-2026-20_56-amqp10-owned-connection-and-round3-guide.md` (item 5, the round-3 guide,
the rulings and lessons up to 25 November). Read that one for anything before "Results after compaction".

## Quick Reference (for AI scanning)

**Keywords:** Princz.Outbox, feat/masstransit-wolverine-interop, review-round3 worktree, AMQP 1.0 owned connection,
R-4 EnsureWritable, InboxProcessor merge, Stryker, ProtoPromise, feature gaps G1-G16, RabbitMQ streams, Kafka, interop,
MassTransit v9 licence, OpenTransit, version cap [8.5.12,9.0), NU1608, flaky Create_ForAMissingExchange_Throws.

**Outcome:** Everything is committed and pushed. The branch holds item 5, the round-3 guide items, three merged
branches, a feature-gap analysis and a MassTransit version cap. No pull request is open.

## Where things stand

- **Worktree:** `C:\Users\tamas\source\repos\Outbox-wt\review-round3`, branch `feat/masstransit-wolverine-interop`,
  equal to `origin` at `0c125f3`, working tree clean (apart from this log).
- **Main checkout:** `C:\Users\tamas\source\repos\Outbox` on `protopromise-quiet-run` (`23d66ab`, equal to origin),
  with untracked `auto-vasarlas/`, `pp-run.time`, `results-host-pp.csv` and `results/`. Not touched, not committed.
  The plan file `docs/superpowers/plans/2026-11-22-review-round3-ef-nested-saves.md` that used to be untracked there is
  no longer listed as untracked.
- **Docker Desktop** was not running on 26 November (the machine had restarted); it was started with
  `C:\Program Files\Docker\Docker\Docker Desktop.exe` and was ready after about 20 s.
- **No pull request** for the branch. The owner has not answered "open the PR?".

## Commits this session (first-parent, oldest first)

| Commit | What |
|---|---|
| `aad4fe8` | feat: AMQP 1.0 publisher owns its connection (item 5) and the round-3 open items (R-4, inbox and layout warm-ups, harness warm-up), docs, plans, session logs |
| `6ad1c94` | Merge of `origin/ccr-4a4aa5d2-10i05y`: the transport-neutral `InboxProcessor` (conflicts resolved, see below) |
| `3abc6e0` | Merge of `origin/feature/stryker-mutation-testing`: Stryker.NET setup, first run results, `OutboxDispatcherDetailTests`, options-validator boundary tests |
| `75e90b6` | Merge of `protopromise-quiet-run`: ProtoPromise P01-P06 benchmarks, counter runner, evaluation, handovers, guide |
| `6fa8c35` | docs: `docs/2026-11-26-feature-gaps-and-interop.md`, plus a pointer line in `CLAUDE.md` |
| `d581390` | docs: G1 corrected (.NET 8 and 9 left support; .NET 11 has shipped) |
| `9ee4f31` | docs: section 7 on MassTransit's licence, v8's end of support and the OpenTransit fork |
| `0c125f3` | build: MassTransit, MassTransit.RabbitMQ and MassTransit.Kafka capped at `[8.5.12,9.0)` |

`df3522e` (25 November) and all of the above are pushed.

## Results

### Test suites (`.superpowers/sdd/2026-11-25-amqp10-owned-connection/`)

| Run | SingleTable | Split |
|---|---|---|
| `suite2-*`: item 5 with the review fixes | 1,404/1,404 (15 min 3 s) | 1,404/1,404 (14 min 51 s) |
| `suite3-*`: plus the round-3 guide items | 1,409/1,409 (15 min 33 s) | 1,409/1,409 (15 min 19 s) |
| `suite4-*`: plus the three merges | 1,448/1,449 (13 min 46 s) | 1,449/1,449 (13 min 42 s) |

- The one `suite4` failure is `RabbitMqAmqp10OutboxPublisherTests.Create_ForAMissingExchange_Throws`
  ("Assert.Throws() Failure: No exception was thrown", `RabbitMqAmqp10OutboxPublisherTests.cs:128`). Run alone it
  failed 3 of 8 times on the merged branch and 3 of 10 times on `df3522e` (built in a temporary worktree, since
  removed), so it is pre-existing and not caused by the merges or item 5. Likely cause, not proven: the client's
  `PublisherBuilder().BuildAsync` sometimes returns before the broker's detach for a missing exchange arrives. The
  RabbitMQ test image is `rabbitmq:4.4-alpine`; a new patch release pulled after the restart may have changed timing.
  Earlier suites passed it. **Not fixed.**
- After the cap (`0c125f3`): solution, six harnesses and `samples/Samples.sln` build with 0 errors; the MassTransit,
  inbox, package-boundary and wire-format tests pass 178/178. The full suite was not rerun after the cap.

### Round-3 guide items (all in `aad4fe8`)

- **R-4:** the 5 new tests (`NestedSaveWithAnInvalidMessage_*` x4, `SyncNestedSaveWithAnInvalidMessage_*`) failed on
  the committed interceptor ("Expected: [outer] / [ambient, outer], Actual: []") and pass with the fix; 47
  `OutboxInterceptor*` tests pass.
- **Inbox allocation test:** a bug in the new warm-up was found and fixed: the 5 s assert built its message eagerly
  and sliced `warmUp[^20..]` before 20 deliveries existed (ArgumentOutOfRange). Now `if (elapsed >= 5 s) Assert.Fail(...)`,
  and a `Measured:` line is printed. Alone, 3/3 pass: warm-up 2.0 s, median 1,288 B (values 1,288 or 1,472). Proof: an
  extra `new byte[552]` (576 B) per delivery gives 1,864 B and fails.
- **Layout allocation test:** 10/10 pass, warm-up 2.4 to 3.8 s (cap never reached), medians -31 to +11 B of about
  1,700 B (limit about 87 B). Proof: one extra `new object()` per message in Split only gives +214 to +258 B and fails
  5/5.
- Both test files needed `using Xunit.Abstractions;` (xunit v2) for `ITestOutputHelper`.

### Merges (26 November)

The owner asked to merge "work on other branches here" and named the inbox consumer work. A survey of all ~40 local
and remote branches (`git cherry` plus a check of which added files exist here) found three with real unmerged work.

- **`origin/ccr-4a4aa5d2-10i05y`** (includes `origin/feat/inbox-processor`): `InboxProcessor` in the core,
  `InboxConsumer<T>` as its wrapper, public `InboxConsumerId`, README and release notes, 136 lines of tests.
  Conflict resolutions:
  - The branch removed the core's `InternalsVisibleTo("Princz.Outbox.Transport.MassTransit")` and added
    `Runtime_GrantsNoInternalsToTheMassTransitTransport`. The interop branch's `MassTransitOutboxPublisher` needs the
    core's internal `TraceParentUtf8` (build error CS0122 without it), so the grant stays, the test was dropped, and
    `.claude/rules/library.md`, `CLAUDE.md` and the release note were corrected to say so.
  - HEAD's `histogram.Enabled` guard (no clock reads when nothing listens) was ported into `InboxProcessor`.
  - Inbox and package-boundary tests: 65/65 before committing.
- **`origin/feature/stryker-mutation-testing`** (same content as `origin/ccr-ac6f76fb-rx2uut`): no conflicts.
- **`protopromise-quiet-run`**: no conflicts; adds the ProtoPromise package to the benchmark project only.

Not merged, with the reason:

- Already here under other commits: `origin/feat/inbox-processor`, the interop design docs of
  `origin/ccr-e424345e-6rp1y4`, `origin/ccr-ac6f76fb-rx2uut`, `origin/perf/protopromise-evaluation` and
  `ccr-8a016b22-p3stqa` (inside `protopromise-quiet-run`).
- Superseded: `micro/integration` and the `worktree-wf_*` branches (the decided micro items are in via `9ce11fa`),
  `origin/perf/overtake-wolverine`, the six `origin/wip/perf-*` ("may not build"), `perf/local-fixes-wip`, the
  `codex/*` branches (before the 22 November allocation review), `feature/transactionalbox-adaptation`,
  `feature/outbox-dispatch-di-v2`.
- Backups: `backup/*`.
- Raw result dumps (keep as their own branches): `perf/bench-results`, `origin/bench/protopromise-cloud-vm-results`,
  `origin/bench/pr-10-evaluation`.
- Small CI or chore commits, probably stale, not checked one by one: `origin/fix/ci-flock-close-fd`,
  `origin/chore/claude-skills`, `origin/latchkey/*`, `origin/bench/undecided-in-ci`,
  `origin/fix/message-identity-and-simplification`, `origin/ccr-d7f444ce-cckf2d`, `origin/ccr-e691e94d-9pkks7`.

### Feature-gap analysis (`docs/2026-11-26-feature-gaps-and-interop.md`)

Compared with MassTransit, NServiceBus, Wolverine, CAP and Brighter (their documentation, read 26 November). Sections:
method, where the library is ahead, a ranked table, G1 to G16 with design sketches, streams, interop, MassTransit
licence and the fork, recommended order, not checked. Main content:

- **Ahead:** inbox for any transport, outages that spend no retries, separate fresh and retry lanes, the WAL watcher,
  two layouts, measured performance, wire formats from stored JSON.
- **Gaps:** G1 run the suite on .NET 11 (no `net8.0`: .NET 8 and 9 left support on 10 November 2026; SDK 11.0.100 and
  runtime 11.0.0 are installed), G2 health checks, G3 custom headers, G4 delayed delivery (reuse `next_retry_at` and
  the retry lane), G5 expiry, G6 ordering per key (biggest, needs its own design), G7 Azure Service Bus and SQS,
  G8 dead-letter admin endpoints, G9 handler-side outbox in one call, G10 claim check, G11 multi-tenancy, G12 SQL
  Server (backlog already defers it: UUIDv7 sorts badly), G13 CloudEvents, G14 encryption, G15 a public test harness,
  G16 more brokers.
- **Streams:** both RabbitMQ publishers can address a stream queue today (no test covers it). Missing: the native
  stream protocol and super streams. The stream protocol's broker-side dedup needs strictly rising publishing ids per
  producer; concurrent batches and the retry lane break that, so enabling it would silently drop real messages.
  Kafka: missing a key of the user's choice (only `KeyByCorrelationId`), order per key, Schema Registry formats,
  tombstones, custom headers. Kafka transactions are not needed.
- **Interop:** publishing to MassTransit and Wolverine consumers is mostly done (all publishers read `WireFormats`);
  consuming is half done (no Wolverine inbox middleware); ease of use is the weak part. Doc drift found and **not
  fixed**: `README.md:532` still says only the AMQP 0.9.1 publisher reads `WireFormats`.
- **Ease-of-use ideas:** presets per framework, stronger start-up checks (string enum converter, encoded types,
  unregistered type ids), a Wolverine inbox middleware, a MassTransit consume filter instead of the base class,
  Wolverine and Kafka consumers added to `samples/` (no new sample app needed), a migration guide.
- **Replace modules:** MassTransit's bus outbox, yes for the common subset (`Publish<T>`, `Send` to a queue); its
  consumer inbox, yes as a consume filter; Wolverine's durable outbox and inbox, no (built into its runtime).
- **MassTransit licence and OpenTransit (section 7):** v9 needs a paid licence at run time; v8 stays Apache-2.0, with
  fixes promised "through at least the end of 2026" and no end date on the vendor's pages. OpenTransit
  (github.com/OpenTransitLab/OpenTransit), checked through GitHub's and NuGet's APIs: 137 stars, 6 forks, no releases,
  no NuGet packages, commits mostly merges of upstream v8 plus "Ported RabbitMQ reconnect fixes from version 9",
  names unchanged. A v8 mirror today; check again in January 2027.
- **Recommended order:** G2 and a .NET 11 suite run; the interop usability items, the README fix and the cap (done);
  G3, G4, G5; the Wolverine inbox middleware, then the MassTransit bus-outbox drop-in and inbox filter against the v8
  API; G7; G6 with its own design; G12 only on request; OpenTransit check in January 2027.

### MassTransit cap (`0c125f3`)

- `Directory.Packages.props`: `MassTransit`, `MassTransit.RabbitMQ`, `MassTransit.Kafka` at `[8.5.12,9.0)` with a
  comment; `benchmarks/Outbox.Comparisons` keeps its exact `8.5.12` pins.
- Packed nuspec: `<dependency id="MassTransit" version="[8.5.12, 9.0.0)" />`.
- Verified with a scratch project referencing our package and `MassTransit 9.*`: restore resolves 9.3.0 (a direct
  reference wins) with warning NU1608. So the cap stops NuGet from bringing v9 in through our package and warns a user
  who picks v9; it does not block them. The release note says exactly that.
- README package table and release notes (1.2.0-preview.2, "Changed (packaging)") updated.

### Benchmarks

The owner deferred all benchmark runs. How to run them was explained: `docker compose -f benchmarks/compose.yml up -d`;
the publisher lane with `OUTBOX_COMPARISON_PUBLISHERS` set to the `RabbitMQ.Client-confirmed-raw-p16`, `-p64` and
`RabbitMQ.AMQP.Client` rows; the producer and broker lanes; the Gates harness with `OUTBOX_GATES_BASE_ROOT`. The new
warm-up prints a line when it hits its 10 s cap. Commands are in `benchmarks/Outbox.Comparisons/README.md` and
`benchmarks/Outbox.Gates/README.md`.

## Next steps

1. **Open the pull request** for `feat/masstransit-wolverine-interop` (asked, not answered). Then CI runs both
   layouts and M1.
2. **Flaky test** `Create_ForAMissingExchange_Throws`: investigate (pre-existing, about 30% alone).
3. **Fix `README.md:532`** (wire formats are read by every publisher now).
4. **Owner decisions** (recommendation in brackets): R-2 keep `Enclosed` (keep), R-3 release ambient claims on
   dispose (later), EF-1 accept, EF-2 accept, M-3 keep exit 0 or exit 2, the default and value of
   `ChargeUnavailableAfter`, the N25 runner size.
5. **Benchmarks for the owner on a quiet machine:** the harness warm-up row, the AMQP 1.0 owned-connection publisher
   comparison, N25 with the larger runner, the not-measured release-note entries.
6. **Feature gaps:** pick the first plan. Offered: G2 health checks, or the MassTransit bus-outbox drop-in. Use
   `superpowers:writing-plans` and save under `docs/superpowers/plans/`.
7. **Smaller open items:** dropped-items sections 2 to 4 (`docs/2026-11-23-dropped-items.md`), the release-notes
   entry for removing `OutboxDbMethods`, the E12 text at `options.md:151` (waits for E12), deferred review minors 4
   and 5 of item 5, the full suite after the cap.
8. **Main checkout:** decide what to do with the untracked `auto-vasarlas/`, `results/`, `results-host-pp.csv`,
   `pp-run.time` on `protopromise-quiet-run`.
9. **January 2027:** check OpenTransit (packages, patches after upstream v8 support ends).

## Lessons and workarounds

- `cat >> /dev/null` in a Bash command waits on stdin forever; the command hung until stopped with TaskStop. Use
  `</dev/null` on commands that might read stdin (`git push` included).
- The dotnet-claude-kit hook blocks any `rm -rf` in a project directory, even in the scratchpad; write to a new
  directory instead.
- `gh` is not installed; the GitHub REST API through `curl -H "User-Agent: outbox-research"` works without auth for
  public data (`/users/<org>/repos` when `/orgs/<org>/repos` returns 404).
- NuGet: a central `Version="8.5.12"` means `>= 8.5.12`; a range in `Directory.Packages.props` flows into the packed
  nuspec; a direct reference outside a dependency's range wins with NU1608.
- xunit v2 needs `using Xunit.Abstractions;` for `ITestOutputHelper`.
- `git merge-tree --write-tree --name-only HEAD <branch>` previews conflicts without touching the worktree.
- To prove a test is pre-existing flaky: `git worktree add --detach <tmp> <old commit>`, build, run it 10 times, then
  `git worktree remove --force <tmp>`.
- After a machine restart, start Docker Desktop before any test; Testcontainers otherwise fails every container test
  with "Failed to connect to Docker endpoint".

## Quick Resume Context

In the worktree `Outbox-wt\review-round3`, branch `feat/masstransit-wolverine-interop` is pushed at `0c125f3` with
item 5, the round-3 guide items, the InboxProcessor, Stryker and ProtoPromise merges, the feature-gap analysis and the
MassTransit cap. Next: ask whether to open the pull request, then the flaky AMQP 1.0 test, the README line 532 fix, and
the first feature-gap plan (health checks or the MassTransit bus-outbox drop-in). Commit and push only when the owner
asks.
