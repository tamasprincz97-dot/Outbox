# Session Log: 25-11-2026 18:08 - dropped-items-section1-rest-amqp10-plan

## Quick Reference (for AI scanning)
**Confidence keywords:** Princz.Outbox, dropped items, section 1, uuid_constant, pg_node_tree, partition bounds,
OutboxMessageBatch, _slabHint, RoutingKeyForType 255 bytes, MassTransitOutboxPublisher PublishAloneAsync,
outbox_message_types, ADR-1, Option B, RabbitMqAmqp10OutboxPublisher, ConnectionSettings, ChangeState,
SenderRecoveryGrace, LeftBehind, ReplaceConnectionAsync, plan, fix, docs
**Projects:** Outbox (worktree `C:\Users\tamas\source\repos\Outbox-wt\review-round3`, branch `feat/masstransit-wolverine-interop`)
**Outcome:** Section 1 items 3, 6, 8, 10 and 11 of `docs/2026-11-23-dropped-items.md` were fixed or documented, and they are
not committed. Item 5 was planned (ADR-1 Option B) and is not implemented. Item 9 is deferred.

## Where things stand

- Branch `feat/masstransit-wolverine-interop`, one commit ahead of origin: `df3522e`, the previous session log, not pushed.
  Origin is at `74e6a7c`.
- **Uncommitted working-tree changes** (this session):
  - `Princz.Outbox/Outbox/Storage/OutboxMessageBatch.cs`: item 10.
  - `Princz.Outbox.Test/TestCases/OutboxMessageBatchTests.cs`: item 10 test.
  - `Princz.Outbox.Persistence.Npgsql/Outbox/Storage/OutboxPartitioning.cs`: item 3.
  - `Princz.Outbox.Test/TestCases/OutboxPartitioningTests.cs`: item 3 test.
  - `Princz.Outbox.Transport.RabbitMq/Outbox/BackgroundService/RabbitMqOutboxPublisher.cs`: item 8a doc comment.
  - `README.md`: items 6 and 8a.
  - `docs/storage-layouts.md`: items 3 and 11.
  - `docs/performance/release-notes.md`: four new entries under 1.2.0-preview.2.
  - `docs/2026-11-23-dropped-items.md`: the "Done since" note.
  - `docs/superpowers/plans/2026-11-25-amqp10-owned-connection.md`: new, the item 5 plan.
  - `CC-Session-Logs/25-11-2026-18_08-dropped-items-section1-rest-amqp10-plan.md`: this file.
- Do not work in `C:\Users\tamas\source\repos\Outbox`: branch `ccr-8a016b22-p3stqa` has uncommitted ProtoPromise work.
- No pull request.

## Verification done

- Full suite on `74e6a7c` (finished after the previous log):
  - SingleTable: 1,387 of 1,388 passed. The one failure is the known
    `InboxProcessingTests.NpgsqlRepository_WarmDelivery_StaysUnderItsAllocationBound`.
  - Split: 1,388 of 1,388 passed.
  - All six harnesses built.
- After this session's edits:
  - The solution builds with no errors.
  - `OutboxPartitioningTests`, `OutboxMessageBatchTests` and `RabbitMqOutboxPublisherTests` passed, 73 of 73.
- **Not run:** the full suite on this session's changes and the harness builds. No harness member changed.
  - Item 3 is tested on PostgreSQL 17 only.

## Decisions Made (owner, 2026-11-25)

- **Item 3** (partition bounds read by a regex over `pg_node_tree`): "Fail loud".
  - `outbox.uuid_constant` is now plpgsql and raises `outbox: cannot read uuid constant N ... on PostgreSQL <version>`,
    with a HINT, instead of returning NULL.
  - The bounds-table alternative was rejected.
- **Item 5** (AMQP 1.0 failed link open leaks a client publisher entry): "Option B redesign": the publisher owns its connection
  and its link recovery. A plan is written; nothing is implemented.
- **Item 9** (exact version ranges between packages): deferred to just before the first publication.
- **Item 11** (`outbox_message_types` is never read or written): keep the table and fix the docs.
- **Item 8b** (a replaced RabbitMQ 0.9.1 channel is aborted, not disposed): left as it is. The code comment explains that
  aborting leaves the close reason to other callers.
- Items 6, 8a and 10 needed no decision.

## Solutions & Fixes

- **Item 10, `OutboxMessageBatch.TryReset`:** when the slab is over `RetainedPayloadBytes` (1 MiB), it now sets
  `_slabHint = RetainedPayloadBytes` before `ReturnSlab()`, so the next batch starts at 1 MiB, not 128 B.
  - Test: `Reset_GivesBackAnOversizedSlab_AndKeepsANormalOne` now also asserts `PayloadCapacity >= 1 << 20` after the next
    `ReservePayload(1)`.
- **Item 3, `OutboxPartitioning.FunctionsSql`:** `uuid_constant` changed from LANGUAGE sql to plpgsql, still IMMUTABLE and
  PARALLEL SAFE, with variable `v_id`. It raises when the result is NULL.
  - Test: `UuidConstant_OfAnExpressionItCannotRead_RaisesInsteadOfReturningNull`. It creates `outbox.not_bounds` with
    `CHECK (x > 0)` and calls `uuid_constant` on its `conbin`.
  - Existing databases need `FunctionsSql` run again.
- **Item 8a, docs:** `RoutingKeyForType` documents the 255 UTF-8 byte AMQP 0.9.1 limit, in the XML doc and in the README.
- **Item 6, docs:** the README says `MassTransitOutboxPublisher` does not override `PublishAloneAsync`, so a failure of the
  shared channel is charged to every message in flight on it.
- **Item 11, docs:** `storage-layouts.md` says the library never reads or writes `outbox_message_types`, and that the table
  stays for compatibility. It also explains that `uuid_constant` raises.

## Item 5 plan (`docs/superpowers/plans/2026-11-25-amqp10-owned-connection.md`)

Four tasks:

1. **The publisher owns its connection.**
   - Public `CreateAsync(ConnectionSettings, options, ct)`.
   - Internal `CreateAsync(Func<CancellationToken, Task<IConnection>> connect, options, send?, ct)`.
   - `Sender` records its connection, and an internal `Connection` property is added for tests.
   - About 45 test call sites move to `broker.Settings` (a new `RabbitMqPublisherFixture.Amqp10Settings` helper).
   - `PublisherComparison.cs:71-73` is updated.
2. **`ReplaceConnectionAsync`.** On a failed open under an open connection that is not a missing target, close the old
   connection, then connect a new one, at most once per `RetryOpenAfter`. Classification reads the sender's own
   connection state.
   - New tests:
     - `ASessionTheBrokerEnded_IsReplaced_AndPublishingWorksAgain`;
     - `SendsInFlightWhenTheConnectionIsReplaced_AreNeverCharged`;
     - `AReplacementThatCannotConnect_IsAnOutage_AndIsTriedAgainAfterRetryOpenAfter`;
     - `Dispatch_WithOneOversizedRowAndNoLocalLimit_DeadLettersIt_AndCompletesTheRest`.
3. **A `ChangeState` handler** closes all senders when the connection leaves `Open`. This removes `NotOpenSince` and
   `SenderRecoveryGrace`.
   - Test `AfterAConnectionRecovery_TheClientReattachesNoSender_AndTheNextSendOpensOne`.
   - The client DLL has `ILifeCycle.ChangeState` / `LifeCycleCallBack`. Verify the delegate's parameters in the 1.4.1 source.
4. **Docs, release notes (breaking), ADR status Accepted, harness builds, full suite in both layouts, commit on go-ahead.**

**Assumptions waiting for the owner's confirmation:**
1. Remove the public `IConnection` overload.
2. Replace a connection at most once per `RetryOpenAfter` (1 s).
3. No metrics reporter option.

**Also waiting:** the execution approach, native (recommended in the question) or subagent-driven.

## Pending Tasks

- The owner confirms the three plan assumptions and the execution approach, then item 5 is implemented.
- Commit this session's changes (owner's go-ahead). Push `df3522e` and the new commit when asked.
- Run the full suite on the uncommitted changes, in both layouts.
- Still open from earlier:
  - the default and value of `ChargeUnavailableAfter`;
  - the inbox test bound;
  - R-2, R-3, R-4, EF-1 and EF-2;
  - the N25 runner size;
  - the M-3 ruling;
  - the PR;
  - committing the ProtoPromise work.
- Dropped-items list:
  - section 1 is now done except 5 (planned) and 9 (deferred);
  - sections 2 (tests) and 3 (measurements) are untouched.
- Smaller leftovers:
  - a tier-1 JIT warm-up in the harnesses before the quiet-host gate run;
  - the E12 text at `options.md:151`;
  - a release-notes entry for removing `OutboxDbMethods`.

## Errors & Workarounds

- `sed -i` with `\r$` anchors did not match `OutboxMessageBatch.cs`, so the Edit tool was used instead.
  - All files edited are CRLF and were checked: CRLF count equals the line count.
  - Git's "LF will be replaced by CRLF" warnings are harmless.
- The Bash tool resets its cwd to `C:\Users\tamas\source\repos\Outbox`, so every command must `cd` into the worktree.

## Key Exchanges

- "Continue / summarize": state reported; the owner chose "Next section-1 items".
- Mid-turn, the owner asked for questions with pros and cons, the business process each affects, and the basis of each
  problem. Four questions were asked (items 3, 5, 9 and 11) and answered as recorded above.
- "Plan it first": produced the item 5 plan.
- "Write a summary document so I can compact": this file. It is not committed.

## Custom Notes

None.

---

## Quick Resume Context

The worktree `Outbox-wt\review-round3` has uncommitted fixes for dropped-items section 1 items 3, 6, 8, 10 and 11, and a plan
for item 5 at `docs/superpowers/plans/2026-11-25-amqp10-owned-connection.md`. Next, the owner answers the plan's three
assumptions and picks native or subagent-driven execution; commit the current changes when asked. The previous log is
`CC-Session-Logs/23-11-2026-23_59-dropped-items-reliability-fixes.md`.

---

## Raw Session Log

Earlier parts are summarized in the previous log and in `docs/handover-2026-11-22-review-round3.md`. The transcript is at
`C:\Users\tamas\.claude\projects\C--Users-tamas-source-repos-Outbox\252a3652-52b6-45ff-ab9c-a173d9e10e82.jsonl`.

1. User: "Continue outbox repo tasks / Summarize current state and next steps". Assistant: reported the branch state,
   the open decisions and the candidates.
2. User: "Next section-1 items". Assistant: read items 3, 5, 6 and 8 to 11. Fixed item 10 and its test, then documented
   items 6 and 8a.
3. User (mid-turn): "ask me any questions needed... pro vs con... business process... basis". Assistant: wrote the
   detail per item and asked four questions. Answers: 3 fail loud, 5 Option B, 9 defer, 11 keep and fix the docs.
   Assistant: implemented item 3 and its test, the docs for 11 and the release notes; build clean; 73 tests pass.
4. User: "Plan it first". Assistant: read the ADR, the publisher (493 lines), the tests and the client API, then wrote the
   plan with Review Focus and assumptions.
5. User: "Write a summary document so I can compact". Assistant: this file.
