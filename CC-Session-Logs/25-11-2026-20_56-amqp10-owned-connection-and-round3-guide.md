# Session Log: 25-11-2026 20:56 - amqp10-owned-connection-and-round3-guide

## Quick Reference (for AI scanning)
**Confidence keywords:** Princz.Outbox, RabbitMqAmqp10OutboxPublisher, AMQP 1.0, ADR-1 Option B, owned connection,
ConnectionSettings, ReplaceConnectionAsync, ChangeState, LifeCycleCallBack, ConnectionLost, MayMeanTheSessionEnded,
Released, SenderRecoveryGrace removed, dropped items item 5, round3 open items guide, R-4, inbox allocation test, layout
allocation test, harness warm-up, CRLF, core.autocrlf
**Projects:** Outbox, worktree `C:\Users\tamas\source\repos\Outbox-wt\review-round3`, branch `feat/masstransit-wolverine-interop`
**Outcome:** Item 5 is done: the AMQP 1.0 publisher owns its connection. It had a fresh review and three Important
fixes, and nothing is committed. The open-items guide is reviewed and corrected. The owner asked to implement the guide's
items after the tests have run.

## Where things stand (20:56)

- Branch `feat/masstransit-wolverine-interop`, one commit ahead of origin (`df3522e`, the previous session log; not
  pushed). Origin is at `74e6a7c`.
- **Nothing from this session or the previous one is committed.** The owner asks for commits, and wants no AI
  attribution lines (no `Co-Authored-By`).
- The full suite with the review fixes:
  - default layout passed, 1,404 of 1,404;
  - the Split run was still running at 20:56. Its log is
    `.superpowers/sdd/2026-11-25-amqp10-owned-connection/suite2-split.txt`, and the background task wrote a summary to
    the task output file.
- The full suite before the review fixes passed 1,395 of 1,395 in both layouts.
- The suite on the section-1 fixes alone, before item 5, passed 1,389 of 1,389 in both layouts. The known inbox
  allocation test passed in all of these runs.
- The solution and all six harnesses build with 0 errors.
- The ledger with every ruling: `.superpowers/sdd/2026-11-25-amqp10-owned-connection/progress.md`. That folder is
  git-ignored scratch, so the rulings are copied below as well.
- Do not work in `C:\Users\tamas\source\repos\Outbox`: another branch there has uncommitted ProtoPromise work.

## Owner decisions this session

- Item 5 plan assumptions, all confirmed:
  - remove the public `IConnection` overload;
  - replace a connection at most once per `RetryOpenAfter` (1 s);
  - no metrics reporter option.
- Execution: native (implemented in this session, then one fresh reviewer).
- The round-3 open-items guide: "Yes, fix the guide". Then: implement its items after the tests have run.

## Item 5: the AMQP 1.0 publisher owns its connection (done, uncommitted)

Plan: `docs/superpowers/plans/2026-11-25-amqp10-owned-connection.md`. ADR:
`docs/design/2026-11-15-amqp10-connection-ownership.md`, now Accepted (Option B, 2026-11-25), with action items 1 to 5
ticked.

### Behaviour now

- **Breaking change:**
  - `CreateAsync(ConnectionSettings, options, ct)` replaces `CreateAsync(IConnection, ...)`, which is removed.
  - The publisher opens its connection from the settings, closes it again if the first link fails to open, and closes it
    at dispose.
  - Options are validated before connecting.
  - The internal test factory is `CreateAsync(Func<CancellationToken, Task<IConnection>> connect, options, send?, ct)`.
  - The internal `Connection` property is for tests.
- **Replacing the connection:** `ReplaceConnectionAsync(failed, ct)` runs one replacement at a time (semaphore
  `_replacing`), at most once per `RetryOpenAfter` (`_replacedAt`). It:
  1. detaches the old connection's `ChangeState` handler;
  2. clears the senders that belong to the old connection;
  3. closes the old connection quietly;
  4. connects a new one; if that connect fails, the closed connection stays current;
  5. on success, attaches the handler and clears every `link.Failed`.
- **When a replacement happens:**
  - Inside `OpenAsync`, when an open fails under an open connection, the target is not gone, and
    `Amqp10Outcomes.MayMeanTheSessionEnded(ex.Message)` returns true. That function returns false when the text names a
    missing target, or one of `resource-limit-exceeded`, `precondition-failed`, `invalid-field`, `not-allowed`,
    `not-implemented`, `resource-locked`.
  - After a replacement, the open is tried once more on the new connection.
  - A connection in state Closed is replaced before an open on it.
- **Before a send:** a sender is dropped when its connection is Closed, or when its connection is Open and the sender
  itself is not.
- **ChangeState handler:** `OnConnectionStateChanged(object, State, State, Error?)`, the client's `LifeCycleCallBack`,
  checked by reflection.
  - When the current connection leaves Open, it sets `Sender.ConnectionLost` and drops each sender of that connection.
  - The drop is fire-and-forget, so the client reattaches nothing.
  - This replaces `NotOpenSince` and the internal `SenderRecoveryGrace` (30 s), both removed.
- **Classification:**
  - Every connection-state check reads the sender's own connection.
  - `IsOpen` is `!ConnectionLost && sender connection Open && (sender Open || no longer the link's current sender)`.
  - `FailedOpen` records the connection the open was tried on.
  - `Released` with `!open` is now `Outage`; it was `Unavailable` and could be charged.
- **Dispose:** waits for `_isolation`, closes the links, then takes `_replacing` and closes the current connection. A
  close error on a connection already Closed is ignored.
- **Unchanged:** `LeftBehind` still closes the client entries left by failed opens that it can find by id. Replacing the
  connection discards the ones it cannot find.

### Files

- `Princz.Outbox.Transport.RabbitMqAmqp10/Outbox/BackgroundService/RabbitMqAmqp10OutboxPublisher.cs`: the above; the
  class summary and remarks are rewritten (the "Known limit" paragraph is replaced).
- `.../Amqp10Outcomes.cs`: the `Released` rule, `LinkFaults` and `MayMeanTheSessionEnded`.
- `.../RabbitMqAmqp10OutboxPublisherOptions.cs`: `SenderRecoveryGrace` removed; the `MaxMessageBytes` XML doc rewritten.
- Tests:
  - `RabbitMqAmqp10OutboxPublisherTests.cs`: about 45 call sites moved to `broker.Settings`, or to
    `broker.ConnectAsync` for fake-send tests.
  - `RabbitMqAmqp10WireFormatTests.cs`, `RabbitMqWireFormatEndToEndTests.cs`, `Amqp10OutcomesTests.cs`.
  - `TestUtils/RabbitMqPublisherFixture.cs`: new `Amqp10Settings(connectionString)`.
  - `TestUtils/Amqp10TestBroker.cs`: new `Settings` and `ConnectAsync(ct)`.
- `benchmarks/Outbox.Comparisons/PublisherComparison.cs`: passes the settings, and the separate amqp10 connection is
  removed.
- Docs:
  - `README.md`, "Publishing over AMQP 1.0": how to create it, and that a message over the size limit costs two
    connections.
  - `docs/performance/options.md` (AMQP 1.0 section).
  - `docs/performance/release-notes.md`: three entries (Breaking, Fixed, Changed) under 1.2.0-preview.2.
  - The ADR.
  - `docs/2026-11-23-dropped-items.md`: item 5 done.

### New tests (each seen failing first)

- `Create_FromSettings_OwnsItsConnection_AndDisposeClosesIt`
- `Dispose_ClosesTheLinks_AndItsConnection` (renamed)
- `Create_ForAMissingExchange_Throws`, which now checks that the publisher's own connection is Closed.
- `ASessionTheBrokerEnded_IsReplaced_AndPublishingWorksAgain` (replaces the characterization test `AnOversizedMessage_WithNoLocalLimit_...`)
- `SendsInFlightWhenTheConnectionIsReplaced_AreNeverCharged(released: false|true)`
- `AReplacementThatCannotConnect_IsAnOutage_AndIsTriedAgainAfterRetryOpenAfter`
- `Dispose_ClosesItsConnection_AlsoDuringAReplacement`
- `Dispatch_WithOneOversizedRowAndNoLocalLimit_DeadLettersIt_AndCompletesTheRest`, in `RabbitMqAmqp10DispatchTests`
- `AfterAConnectionRecovery_TheClientReattachesNoSender_AndTheNextSendOpensOne` (replaces `ASenderTheClientGaveUpRecovering_...`)
- `ASendInFlightWhenTheConnectionDrops_IsAnOutage_AlsoWhenItEndsAfterTheRecovery`
- `ASenderNotOpenUnderAnOpenConnection_IsReplacedByTheNextSend`
- `AFailedOpen_ReplacesTheConnection_OnlyWhenNoLinkFaultIsNamed`, a pure theory in `Amqp10OutcomesTests`
- A `Released, open: false` row in `Amqp10OutcomesTests`, which expects `Outage`.

### Rulings made on the owner's behalf (each with its cost if wrong)

1. No commit per task, one at the end on the owner's go-ahead. Cost: none.
2. `Dispose_ClosesItsConnection_AlsoDuringAReplacement` moved to Task 2, because Task 1 has no replacement. Cost: none.
3. Fake-send tests open a fresh connection per publisher, so the test's own reader connection is not closed. Cost: one
   extra connection per test.
4. The open is tried once more on the new connection after a replacement. Without that, a lone oversized row always
   met the dead session on its republish alone and was never dead-lettered. Cost: one extra attach per replacement.
5. Senders on a Closed connection are dropped, and a Closed connection is replaced before an open. Cost: none known.
6. `UnboundFormatExchange_IsFailed_WhileTheConnectionIsOpen` uses a connect that fails after the first one, because a
   closed connection is now replaced. Cost: none.
7. The handler's delegate signature was taken from reflection, where the plan guessed `ILifeCycle`. Cost: none.
8. `Sender.ConnectionLost` was added. Without it, a send in flight on a dropped sender that ended after a fast recovery
   was `Failed` (charged); the failure was shown first. Cost: none.
9. `Publish_WhileTheConnectionIsDown_IsAnOutage_AndWorksAgainAfterRecovery` also accepts `Interrupted`. The forced
   close's link error can arrive before the client reports the connection down, and `Interrupted` is not charged. The
   committed code was flaky in this test too: 3 of 15 runs threw `AmqpNotOpenException` out of `PublishAsync`, which
   Task 2 fixed. Cost: the test no longer catches a regression from Outage to Interrupted.
10. A sender is closed on the client's callback thread, fire-and-forget. Recovery tests passed 8 of 8 repeats with no
    hang. Cost: a stalled recovery; the fix would be to wrap the close in `Task.Run`.
11. An in-flight send on another link of an ended session that gets an `amqp:session:*` code with an exception would be
    `Failed`. The dispatch test shows the other 19 rows completed with RetryCount 0, so none was charged on RabbitMQ
    4.4. Cost: messages charged once per oversized row.
12. The link-fault deny-list has six conditions. An unlisted condition on a refused attach still replaces the
    connection once a second. RabbitMQ gives an ended session no condition code (the logged text is "message size
    (16905698 bytes) > maximum message size (16777216 bytes)"). Cost: an unlisted per-link refusal reconnects every
    second.

### Final review (fresh reviewer, Opus)

- Three Important findings were fixed, each RED then GREEN:
  1. `Released` was charged on connection loss.
  2. Any failed open other than a missing target replaced the connection.
  3. A sender built while the connection dropped could leave its link in outage for good.
- Deferred minor findings:
  - A sender dropped for a link error before the connection fails is not marked `ConnectionLost`, so its late outcome
    after a fast recovery can read as open (finding 4).
  - A replacement inside a publish connects with the publish deadline token and holds `link.Opening` meanwhile, so a
    slow connect is cancelled each time (finding 5).

### Not run or not checked

- Not measured: one more AMQP connection per publisher, and one attach on the first send per link after each recovery.
- No RabbitMQ cluster, TLS or OAuth2 settings were tested.
- The Split suite run with the review fixes had not finished at 20:56.

## Earlier in this session (before item 5)

The section-1 fixes from the previous session (items 3, 6, 8, 10 and 11) are still uncommitted. See
`CC-Session-Logs/25-11-2026-18_08-dropped-items-section1-rest-amqp10-plan.md`. Their suite passed 1,389 of 1,389 in both
layouts. Item 9 is deferred.

## The round-3 open-items guide (another session wrote it, and this session corrected it)

File: `docs/superpowers/plans/2026-11-25-round3-open-items.md` (uncommitted, CRLF).

### Items (owner: implement them after the tests have run)

1. **R-4, the most valuable: a real data-loss bug in shipped code.**
   - Where: `Princz.Outbox.Persistence.EFCore/EFCore/OutboxSaveChangesInterceptor.cs`, `AddPendingMessages` (line 191).
   - The bug: a nested save, called from a later interceptor's `SavingChanges`, ends the outer save's unwritten attempt
     (`FinishSave(false)`, lines 213-221) and then builds a new one. If a message fails `EnsureTimeOrdered` (line 260)
     or serialization (line 264), the catch detaches everything. The application swallows the exception, and the outer
     save commits its business rows without their outbox rows.
   - The fix: before healing, check every candidate (the bound entries in `state.Pending`, and the ambient chain from
     `ambientHead` through `Previous`) with `EnsureTimeOrdered` and `Serialize`, and claim nothing. A throw then leaves
     the outer attempt intact.
   - Mark it with a `ponytail:` comment: on the heal path only, each candidate is serialized twice.
   - Tests, next to `NestedSaveFailsInSavingChangesAndIsSwallowed_TheOuterSaveStillWritesItsOutboxRows` (line 711,
     helper `SaveInSavingChanges`):
     - `NestedSaveWithAnInvalidMessage_IsSwallowed_TheOuterSaveStillWritesItsOutboxRows`, a theory over `withAmbient`;
     - a sync twin;
     - a serializer variant (a property whose getter throws);
     - in each, also assert that the bad message stays pending and fails the next save.
   - Docs:
     - remove the limit from README line 224 ("fail the id check or serialization") and from the "Not fixed" line of
       the release notes;
     - add a Fixed entry;
     - mark R-4 done in section 6 of the handover.
2. **The inbox allocation test**, `InboxProcessingTests.cs:99`.
   - It fails intermittently; it passed in three full SingleTable runs today.
   - The cause: Npgsql's `Enum.HasFlag` boxes 576 B per delivery while its code is not yet optimized (tier 0).
   - The fix: warm up until the median per-delivery bytes of the last 20 deliveries is not lower than that of the 20
     before. Cap the warm-up at 5 s and fail clearly if the cap is reached. Give each delivery a new id, then measure
     15 deliveries against the same 1,800 B.
   - Proof: a temporary 600 B allocation in the test's helper must make it fail. Report how long the warm-up took.
3. **The layout allocation test**, `OutboxLayoutTests.cs:483`.
   - 16 rounds instead of 8, and a 5% margin instead of 3%. That is still under the 240 B regression the test guards
     against.
   - Warm up by time.
   - Keep the process-wide counter, because Npgsql continues on pool threads.
   - Print the medians through `ITestOutputHelper`.
   - Proof: run it 10 times per layout, and show that 24 B × 10 extra per batch fails it.
4. **Harness warm-up**, `ComparisonHarness.cs:105-106` and `BrokerComparison.cs:29`, both 50 calls today.
   - Warm up by time: at least 2 s, or until the last second's throughput is within 2% of the second before, capped at
     10 s. Count and print each cap that is reached.
   - This changes how comparisons are measured. It adds 2 to 10 s per cell, and rows from before are not comparable
     with rows after. Both go in the release notes.
   - Update the `Limitations` text and the comment.
   - `StallArm` already has `--warmup 5`.
   - Only urgent before the owner's quiet-machine gate run or M8 run.

### Decisions the guide leaves to the owner (record only, no code)

R-2 (keep `Enclosed`), R-3 (later), EF-1 (accept), EF-2 (accept), M-3 (keep, or exit 2), and the N25 runner size
(`.latchkey/workflows/micro.yml` runs on `small`).

### Not for an agent

- The M8 stall run.
- E5, E10 and the N25 BenchmarkDotNet job.
- Push, pull request and merge.
- Deleting `%LOCALAPPDATA%\docker-secrets-engine.stale-20261123`.

### The guide's done criteria

- 0 build errors, for the solution and every harness changed.
- Both full suites, with their result lines in handover section 8 or a new section 9.
- Release notes and README updated.
- One commit with no AI attribution, not pushed.
- A final report covering the defaults taken, the tests seen failing, and what was not run.

### Corrections this session made to the guide

- Line endings: the clone is CRLF (`core.autocrlf=true`). Do not use `sed -i`, and how to check a file is in the guide.
- Where to work:
  - stop if this worktree has uncommitted work, or else branch from the local branch tip;
  - R-4 edits the same `release-notes.md` and `README.md` lines as item 5.
  - Note: the owner then chose to implement the items here after the tests, so working in this worktree is the
    owner's choice.
- The inbox test is described as failing intermittently, and the regression proof is the required proof.
- Harness warm-up: the cost, comparability and `Limitations` text are noted.
- R-4 tests also assert that the bad message stays pending.

## Lessons and workarounds

- **Line endings:** Git Bash `sed -i` writes LF, but the working tree is CRLF (`core.autocrlf=true`).
  - Check a file with `grep -c $'\r' FILE` against `wc -l < FILE`.
  - Normalize with the scratch script `crlf.py` (in the session scratchpad; recreate it if needed). It reads bytes,
    turns `\r\n` into `\n` and then `\n` into `\r\n`.
- **Shell heredocs** with Python triple quotes break in the Bash tool. Write a script file with Write, then run it.
- **Reading the client's API:** PowerShell 5.1 cannot reflect .NET 8 assemblies. A throwaway console project (in the
  scratchpad, `probe/`) that references `RabbitMQ.AMQP.Client` 1.4.1 printed `LifeCycleCallBack(object sender, State
  previousState, State currentState, Error failureCause)`.
- **RabbitMQ.AMQP.Client 1.4.1 behaviour:**
  - `PublisherBuilder()` on a closed or reconnecting connection throws synchronously (`ThrowIfClosed`), so it must sit
    inside the `try`.
  - A link open on an ended session fails with the session's end reason and no AMQP condition code.
- **Testing the committed code:** to compare, create a temporary worktree with
  `git worktree add --detach <scratch> HEAD`, then remove it with `git worktree remove --force`.
- **Another session** wrote the guide file into this worktree at 19:32.

## Guide items 1 to 4: written at 21:01, not yet built or tested

Builds waited for the Split suite run (the review fixes) to finish.

- **R-4** (`OutboxSaveChangesInterceptor.cs`):
  - `AddPendingMessages` first reads, under the lock, whether an open attempt is unwritten (`unwritten`), and copies
    `state.Pending`.
  - It then calls the new `EnsureWritable(bound, ambientHead, unwritten)` before the heal.
  - `EnsureWritable` runs `EnsureTimeOrdered` and `Serialize` on every bound entry, and on each ambient node that is free
    or claimed by the unwritten attempt (new `PendingMessage.IsAvailableTo(owner)`).
  - A `ponytail:` comment notes the double serialization on that path.
  - Tests in `OutboxInterceptorLifecycleTests.cs`:
    - `NestedSaveWithAnInvalidMessage_IsSwallowed_TheOuterSaveStillWritesItsOutboxRows(withAmbient, serializerRefuses)`,
      product id 95;
    - `SyncNestedSaveWithAnInvalidMessage_...`, product id 96;
    - helpers `CreateContextWithRefusingSerializer`, `MessageWithAnIdTooOld` (an id at the Unix epoch) and
      `RefusingSerializer`, which refuses the name "unserializable".
  - **The tests have not yet been seen failing.** To do that: copy the interceptor aside, `git checkout --` the file, run
    the tests, copy the fixed file back and touch it.
- **Inbox test** (`InboxProcessingTests.cs`):
  - The class takes an `ITestOutputHelper output`.
  - The warm-up runs at least 2 s, then until the median of the last 20 deliveries is not lower than the 20 before.
    After 5 s it fails with a message. Each delivery gets a new id. It then measures 15 deliveries, median under 1,800 B.
  - **Ruling:** the 2 s minimum is not in the guide. Its "stopped falling" rule would end the warm-up at once, because
    the bytes stay flat before tier 1. Cost if wrong: about 2 s more test time.
- **Layout test** (`OutboxLayoutTests.cs`, `OutboxLayoutCrossTests`):
  - The class takes an `ITestOutputHelper output`.
  - The warm-up runs pairs of rounds for 2 to 5 s, until neither layout falls. At the cap it measures anyway and prints
    "(cap reached)".
  - Then 16 pairs, a 5% margin, the medians and pairs printed, and the `ponytail:` comment updated.
  - **Ruling:** reaching the cap does not fail this test, unlike the inbox test, because the paired differences cancel a
    common drift. Cost if wrong: a measurement taken before tier 1.
- **Harness warm-up:**
  - `Program.WarmUpAsync(cell, operation)` and `Program.WarmUpCapsReached` in `ComparisonHarness.cs`: at least 2 s,
    then until the last second's operations are within 2% of the second before, at most 10 s, and each cap reached is
    printed.
  - Used by `ComparisonHarness.cs` (which empties the table every 50 warm-up writes, because a long warm-up would
    otherwise grow it by gigabytes), `BrokerComparison.cs` (`WarmUpOperations` removed, and the `Limitations` text
    updated) and `PublisherComparison.cs`.
  - `benchmarks/Outbox.Gates/README.md` gets a paragraph: the stall arm's `--warmup 5` covers tier 1, and the gate starts
    no child processes.
  - **Ruling:** emptying the table every 50 writes during warm-up is not in the guide. Cost if wrong: Reset is included
    in the warm-up's throughput count.
- **Docs:**
  - README: the R-4 limit lines are removed.
  - Release notes: three new entries at the top (Fixed R-4, Tests, Harnesses), and the "Not fixed" sentence of the
    round-3 entry rewritten.
  - Handover section 6: R-4 marked done.

### Results after compaction (2026-11-25, late evening)

- Suite on item 5 with the review fixes (`suite2-*.txt`): SingleTable 1,404/1,404 (15 min 3 s), Split 1,404/1,404
  (14 min 51 s).
- Compile fix: both test files needed `using Xunit.Abstractions;` (xunit v2), not `using Xunit;`.
- **R-4 RED:** with the committed interceptor, all 5 new cases failed ("Expected: [outer] / [ambient, outer], Actual:
  []"). **GREEN:** with the fix, the 47 `OutboxInterceptor*` tests pass.
- **Inbox test:** bug found and fixed: the 5 s assert's message sliced `warmUp[^20..]` eagerly and threw when fewer than
  20 deliveries existed; it is now `if (elapsed >= 5 s) Assert.Fail(...)`. A `Measured:` line is printed. Alone, 3 of 3
  pass: warm-up 2.0 s (2,534 to 2,668 deliveries), median 1,288 B (values 1,288 or 1,472). **Proof:** an extra
  `new byte[552]` (576 B) per delivery gives median 1,864 B and fails.
- **Layout test:** 10 of 10 pass. Warm-up 2.4 to 3.8 s (10 to 17 pairs, cap never reached). Medians -31, -29, -28,
  -13, -7, -7, -6, 6, 7, 11 B of about 1,685 to 1,759 B (limit about 87 B). **Proof:** one extra `new object()` (24 B)
  per message in Split only gives medians 214 to 258 B and fails 5 of 5. Not run per `OUTBOX_TEST_LAYOUT`: the test
  builds both layouts itself.
- Solution and six harnesses build with 0 errors. No harness smoke run.
- Five files were LF and are now CRLF (interceptor, three test files, handover).
- Full suite on both layouts with the guide items (`suite3-*.txt`): SingleTable 1,409/1,409 (15 min 33 s), Split
  1,409/1,409 (15 min 19 s). Written into the handover's section 7.
- All of the guide's defaults were taken (no owner decision given). Not run: harness smoke runs.

## Pending tasks

1. Guide items 1 to 4: implemented and proven; the final full suites are running (see above).
3. Commit when the owner asks: one commit, explicit paths, no AI attribution. It covers the section-1 fixes, item 5,
   the guide items and these logs. Push `df3522e` and the new commit when asked.
4. Still open from earlier:
   - the default and value of `ChargeUnavailableAfter`;
   - R-2, R-3, EF-1, EF-2, M-3 and the N25 runner size;
   - the pull request;
   - committing the ProtoPromise work;
   - dropped-items sections 2 and 3;
   - the E12 text at `options.md:151`;
   - a release-notes entry for removing `OutboxDbMethods`.

## Quick Resume Context

In the worktree `Outbox-wt\review-round3`, item 5 (the AMQP 1.0 publisher owns its connection) is implemented and
reviewed, with the review fixes in. Nothing is committed. The default-layout suite passed 1,404 of 1,404, and the Split
run was pending. Next: check the Split result, then implement the four items of
`docs/superpowers/plans/2026-11-25-round3-open-items.md` here (R-4 first), then run both suites. Commit only when the
owner asks.
