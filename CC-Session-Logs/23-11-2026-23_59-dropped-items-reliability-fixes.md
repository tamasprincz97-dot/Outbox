# Session Log: 23-11-2026 23:59 - dropped-items-reliability-fixes

## Quick Reference (for AI scanning)
**Confidence keywords:** Princz.Outbox, outbox, inbox, drift report, dropped items, ChargeUnavailableAfter, fresh lane,
outage, Unavailable, Outage, XX000, partition maintenance, PollAsync, RefreshOldestPendingAgeAsync, wire formats,
AddOutboxWireFormats, IOutboxWireFormatsPublisher, RetryMissingDestinationAfter, WolverineWireFormat.TypeName, RawJson,
zstd, Npgsql HasFlag, tiered JIT, inbox allocation bound, ProtoPromise, fix, commit, push
**Projects:** Outbox (worktree `C:\Users\tamas\source\repos\Outbox-wt\review-round3`, branch `feat/masstransit-wolverine-interop`)
**Outcome:** Four dropped reliability items from section 1 of `docs/2026-11-23-dropped-items.md` fixed, tested,
documented, committed as `74e6a7c` and pushed; the full suite was still running at push time.

## Where things stand

- Worktree `C:\Users\tamas\source\repos\Outbox-wt\review-round3`, branch `feat/masstransit-wolverine-interop`.
- Origin at `74e6a7c` (pushed). This log is committed on top of it, not pushed.
- Do not work in `C:\Users\tamas\source\repos\Outbox`: branch `ccr-8a016b22-p3stqa` with uncommitted ProtoPromise work.
- No pull request.

Commits this session, on top of `5d140b0`:

- `84d09bc` docs: diagnosis of the inbox warm-delivery allocation test, handover state.
- `9a6ff3d` docs: handover state, diagnosis commit pushed.
- `0d4c4e8` docs: drift report of docs/ against the code (`docs/2026-11-23_DRIFT_REPORT.md`), dropped ideas and fixes
  collected (`docs/2026-11-23-dropped-items.md`, about 75 items).
- `74e6a7c` fix: dropped reliability items (fresh outage limit, XX000, poll loop, interop minors).

## Decisions Made

- **Item 1 (fresh lane has no outage time limit) is opt-in.** New `OutboxOptions.ChargeUnavailableAfter`
  (`TimeSpan?`, default null = old behaviour). A default-on limit would break the README promise "a broker outage does
  not spend retries" for stalls a publisher reports only as `Unavailable`. Whether to turn it on by default, and the
  value, is the owner's call.
- An `Outage` outcome restarts the clock and is never charged (broker-wide evidence); a batch with a success also resets.
- XX000: narrowed to messages starting "could not open relation" (the 2026-11-10 verification's recommendation), not
  removed.
- Poll loop: awaited in `finally`; the gauge query stays inline but gets a 5-second linked-token limit (moving it out
  was judged not needed).
- Two-step wire-format trap: the start-up check (`OutboxWireFormatsCheck`) now takes `IOutboxPublisher?` and fails when
  a built-in publisher's `WireFormats` is not the registered instance (null or another registry). Publishers have no DI
  helpers, so "the DI helper takes the instance" was not possible.

## Solutions & Fixes

- `OutboxDispatcher`: field `_freshOutageSince` (TimeProvider timestamp, 0 = none, shared across concurrent fresh
  batches via `Interlocked.CompareExchange`); method `FreshOutageExpired(ReadOnlySpan<PublishResult>, TimeSpan)`. For
  the fresh lane with the option set: `brokerReachable ||= FreshOutageExpired(...)`; reset on reachable.
- `OutboxPartitioning.GuardAsync`: `when (e.SqlState is "42P01" || (e.SqlState is "XX000" && e.MessageText.StartsWith("could not open relation", Ordinal)))`.
- `OutboxBackgroundService`: `var poll = PollAsync(...)`, awaited in `finally` (OCE on stop swallowed);
  `RefreshOldestPendingAgeAsync` uses `CreateLinkedTokenSource(ct)` + `CancelAfter(5 s)`.
- Wire builders: `WolverineWireFormat.Build` throws on `TypeName` + `RawJson()` without `Publish()`;
  `OutboxWireNameRules.RetryNeedsDestination` throws when `RetryMissingDestinationAfter` is set and the destination has
  no exchange, topic or subject (MassTransit and Wolverine).
- `internal interface IOutboxWireFormatsPublisher { OutboxWireFormats? WireFormats { get; } }` implemented explicitly by
  RabbitMq, RabbitMqAmqp10, Kafka, KafkaDekaf and Nats publishers; `OutboxWireCache.Formats` added for the three that
  hold a cache.

## Files Modified (commit 74e6a7c)

- `Princz.Outbox/Outbox/BackgroundService/OutboxDispatcher.cs`: outage time limit.
- `Princz.Outbox/Outbox/Options/OutboxOptions.cs`: `ChargeUnavailableAfter` + validation (nonnegative).
- `Princz.Outbox/Outbox/BackgroundService/OutboxBackgroundService.cs`: awaited poll, gauge query limit.
- `Princz.Outbox.Persistence.Npgsql/Outbox/Storage/OutboxPartitioning.cs`: narrowed XX000.
- `Princz.Outbox/Interop/OutboxWireFormatBuilders.cs`, `OutboxWireCache.cs`,
  `OutboxWireFormatsServiceCollectionExtensions.cs`: interop minors and the publisher check.
- Five publisher files: `IOutboxWireFormatsPublisher`.
- Tests: `OutboxDispatcherContractTests.ChargeUnavailableAfter_EndsAFreshOutageOfHangingMessages_AndAnOutageRestartsItsClock`
  (with a `ManualClock : TimeProvider`); `OutboxWireFormatsTests.StartUpCheck_RefusesAZstdWrappedJsonSerializer`,
  `StartUpCheck_RefusesABuiltInPublisherBuiltWithoutTheRegisteredFormats`, `SettingsThatWouldBeIgnored_Throw`.
- Docs: `README.md` (outage paragraph, wire-format sample comment), `docs/performance/options.md` (outage paragraph),
  `docs/performance/release-notes.md` (four entries at the top), `docs/2026-11-23-dropped-items.md` ("Done since" note).

## Pending Tasks

- **Full suite result.** Started in the background before the push (both layouts, output to the scratchpad file
  `fix-suite.txt`); not finished at the time of this log. Re-run if the result is lost:
  `dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release`, then again with `OUTBOX_TEST_LAYOUT=Split`.
  Known flaky/failing and not caused by this work: `InboxProcessingTests.NpgsqlRepository_WarmDelivery_StaysUnderItsAllocationBound`
  (SingleTable, tier-1 JIT timing), `OutboxLayoutCrossTests.SteadyStateReadAndSave_AllocatesTheSameInBothLayouts`.
- **Harness builds not run** after `74e6a7c`: `benchmarks/Outbox.Comparisons`, `Outbox.Tuning`, `Outbox.Gates`,
  `Outbox.ProducerComparison`, `Experiments/e12-split-layout`, `Experiments/e17-kafka-clients`.
- Not tested: XX000 against a real concurrent drop; the poll-loop change has no new test.
- Owner decisions still open: default and value of `ChargeUnavailableAfter`; the inbox test bound (options: warm up to
  tier 1, separate no-tiering CI run, raise bound to about 2,200 B, upstream Npgsql); R-2, R-3, R-4, EF-1, EF-2; N25
  runner size; M-3 ruling; the PR; committing the ProtoPromise work.
- Next candidates from the dropped-items list: section 1 items 3 (`pg_node_tree` regex), 5 (AMQP 1.0 publisher entry
  leak), 6 (MassTransit `PublishAloneAsync` doc), 8 to 11; tier-1 warm-up in harnesses before the quiet-host gate run;
  `options.md:151` E12 text; release-notes entry for removing `OutboxDbMethods`.

## Errors & Workarounds

- Edit tool refuses files not yet Read in this context: Read a few lines first.
- Working copy files are CRLF; `sed -i` appends needed an explicit `\r`. Git warns "LF will be replaced by CRLF" for
  some files; checked: no mixed line endings.
- Earlier (before compaction): sed newline in C# broke a build (CS1010); EventListener got no events, used dotnet-trace;
  TypeTrace names needed keywords 0x1280001.

## Key Exchanges

- "Push all changes / analyze earlier documents for forgotten items / drift report": produced `0d4c4e8`.
- "Fix the four small reliability items?" "Yes": produced `74e6a7c`.
- "Commit and push all changes": pushed while the full suite was still running.
- "Write and commit a summary document so I can compact": this file.

## Custom Notes

None (defaults taken: all sections preserved, no custom notes).

## Rules that apply

- Commit, push, PR, history rewrite only on the owner's request; one commit; explicit paths; no AI attribution lines.
- Docker: only `outbox-` containers; random host port if a fixed one does not publish.
- No benchmark or experiment run longer than about a minute.
- Files keep their encoding and line endings.

---

## Quick Resume Context

Branch `feat/masstransit-wolverine-interop` in the worktree `Outbox-wt\review-round3` has the four section-1 fixes at
`74e6a7c` (pushed) plus this log. First check the full-suite result on both layouts and build the six harnesses; then
the owner picks the next items from `docs/2026-11-23-dropped-items.md` or decides the open questions above.

---

## Raw Session Log

The conversation before this point was compacted twice; its earlier parts are summarized above and in
`docs/handover-2026-11-22-review-round3.md` (sections 0 and 8). The transcript is at
`C:\Users\tamas\.claude\projects\C--Users-tamas-source-repos-Outbox\252a3652-52b6-45ff-ab9c-a173d9e10e82.jsonl`.

After the last compaction:

1. User: "Resume previous session". Assistant: gave the scratchpad summary path and asked whether to fix section 1
   items 1, 2, 4 and 7.
2. User: "Yes". Assistant: read the items and the code; narrowed XX000; awaited the poll loop and limited the gauge
   query; added opt-in `ChargeUnavailableAfter` with a test; added the interop throws, the publisher check and three
   tests; built (no errors); ran the affected classes (158 passed, both layouts); updated README, options.md,
   release notes and the dropped-items list; started the full suite in the background.
3. User: "Status?". Assistant: reported the above, suite still running, nothing committed.
4. User: "Commit and push all changes". Assistant: committed `74e6a7c` (18 files) and pushed `0d4c4e8..74e6a7c`; noted
   the suite was unfinished and harnesses unbuilt.
5. User: "Write and commit a summary document so I can compact". Assistant: wrote this file and committed it.
