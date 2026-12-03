> **Archived 2026-12-02.** Copied from `docs/superpowers/plans/2026-11-14-overtake-wolverine-and-allocations.md` at commit `9408659`, branch origin/perf/overtake-wolverine; the same file is on origin/feat/health-checks (head b78c7f6) and origin/bench/unmeasured-items-workstation-results (head b3797e5), with `git show 9408659:docs/superpowers/plans/2026-11-14-overtake-wolverine-and-allocations.md`. Until this copy it existed only on unmerged branches. The text below is unchanged apart from light rewording: it is a historical record, not current guidance, and its relative links may not resolve here.

# Overtake Wolverine and remove allocations (2026-11-14)

Owner decisions (2026-11-14):
- O-1: build OutboxCompletion.DeleteInline as an option; flip the default only after a quiet-host run shows it ahead at 512 B in 9 of 10 rounds and still ahead at 8 KB.
- O-2: Princz dispatch rows use the documented dispatch data source; a Princz-plainsource control row stays.
- O-3: rows that skip a guarantee (asynccommit, Wolverine-native-store-batch, end to end batch 1 against native/-confirmed) are by design, not targets.
- Traceparent: breaking change, OutboxStoredMessage.TraceParent becomes UTF-8 bytes end to end.
- O-6: EF maps the five default columns with SetBeforeSaveBehavior(Ignore).
- RabbitMQ.Client 7.2.2: BasicProperties is sealed and a confirm channel copies any other IAmqpHeader per publish, so no custom header type; byte[] header values are wire-identical to strings.

## Integration review

The implementation is in `perf/overtake-wolverine`. The historical measurements and estimates below predate this integration.

- O-1 measures the opt-in completion policy separately from O-3. The supported PostgreSQL floor is 14, so the policy uses stored payload size to approximate TOAST placement. It needs a quiet-host ten-round comparison before any default change.
- O-3 excludes the native-confirmed batch-one comparison from the required scoreboard because it skips the database claim. Its diagnostic row remains available. Publisher allocation comparisons require the same measurement boundary.
- O-5 still needs the 128 KiB memory check. The existing 64 KiB read-buffer and Tuning arms are experiments. The existing read defaults remain active.
- Item 9 separates the publisher's in-flight ownership from the caller's ownership of the returned waiter. Confirmation may arrive before the caller is ready to await it. The typed fast result is used only when the send finished writing and registered before confirmation took ownership.
- The worker retains cancelable notifier waits. Its allocation probe allows the cost of that wait. The Array writer pools its payload writer. The Batch and Copy writers still own theirs.
- The PostgreSQL read converts traceparent to UTF-8 bytea on the server so the transport receives UTF-8 even when the connection uses another encoding. Producer writes and storage remain text.

# Plan for the next stage: overtake Wolverine's remaining cells and remove allocations

This plan merges the seven analyst reports. I re-read their key claims against the code at `6866084` without changing anything, and nothing was built or run.

Where the numbers come from:
- **Q:** the quiet host, 10 rounds (`docs/performance/experiments-2026-11-12-pr10.md`).
- **CI:** `docs/performance/decision-gates-2026-11-12.md`.
- **W:** an undocumented Windows run in `artifacts/comparison-results` (2026-11-11, n=3, before B1). Treat W numbers as leads, not findings.

**Before item 1: the working tree is not clean.** Someone else's work is uncommitted, dated 2026-11-13 23:51:
- 9 modified files: `Directory.Packages.props`, `Princz.Outbox.sln`, `Princz.Outbox/Global.cs`, `Princz.Outbox/Princz.Outbox.csproj`, `Princz.Outbox.Test.csproj`, `benchmarks/compose.yml`, `ci/comparison-decide.sh`, `ci/services.sh`, `.latchkey/workflows/benchmarks.yml`.
- 2 untracked projects: `Princz.Outbox.Transport.Kafka` and `Princz.Outbox.Transport.Nats`.

What the next stage must do about it:
- Run `git pull --ff-only` without touching this work. Stash and pop only if the pull conflicts.
- Stage explicit paths only.
- Item 12 edits `Princz.Outbox.csproj`, which is in the dirty set. Merge with those edits; do not overwrite them.
- After the pull, re-check every line number cited below.

## 1. Where Wolverine still leads

"Default" means: Array writer, MarkProcessed, SingleTable, PublishParallelism 16, durable commits. In the harness every Princz row also uses the plain shared data source. Times are ms per operation.

Two caveats:
- The producer row named `Princz` is the Batch writer (`ComparisonHarness.cs:195`). The default writer is the `PrinczArray` row.
- Only cells 1, 2, 4, 5 and 14 have quiet-host numbers. Every other cell rests on W.

| # | Cell (lane, payload x batch) | Princz row (default) | Wolverine row | Numbers | Classification |
|---|---|---|---|---|---|
| 1 | complete 512x100 | `Princz` (Mark) 1.823 [1.742-2.096] Q; `Princz-delete` 1.067 [0.886-1.538] | `Wolverine` 1.222 [0.983-1.443] Q | Wolverine is ahead with ranges apart. Delete was faster in 7 of 10 rounds (1.11x); CI +10-20%, 8-10 of 10 | **Needs a default change (O-1).** MarkProcessed writes 814 B of WAL per row, against Wolverine's 54 B (plan §2.1). Fitting the Q medians gives ~10.6 µs per KB of WAL (inference). On that fit, even fillfactor 50 predicts 1.16-1.26 ms. |
| 2 | complete 512x1 | 0.621 [0.519-0.701] Q; delete 0.522; split 0.494 | 0.577 [0.453-0.669] Q | Level | **Needs a default change (O-1).** One fsync dominates. |
| 3 | complete 8Kx1 | 1.311 W | 1.610 W; `-asynccommit` 0.711 W | Durable: Princz has the better median | Durable: **ours**, not measured on Q. asynccommit: **by design** (no WAL flush). |
| 4 | complete 8Kx100 (Princz leads; listed because O-1 can lose it) | 1.765 [1.450-2.080] Q | 2.910 [2.636-4.032] Q | Princz ahead, ranges apart. DeleteMessage gives 2.635 [2.181-3.339], a tie | **Keep the lead** (item 2). |
| 5 | read 512x1 | 0.305 Q | 0.365 Q | Level (ranges overlap); Princz has the better median | **Ours, no guarantee change** (item 1). D1: 0.181 → 0.084 ms per read with the documented dispatch source. |
| 6 | read 8Kx1 | 0.963 [0.886-1.326] W, 1,878 B/op | 1.071 [1.028-1.188] W; `-asynccommit` 0.970 | Level | **Ours** (items 1 and 3). |
| 7 | read 8Kx100 | 11.342 [10.099-11.503] W, 31,937 B/op | 10.994 [10.663-11.132] W, 1,825,886 B/op | Level; Wolverine's median is better. Bound by moving 800 KB | **Ours** (item 3). |
| 8 | read+complete 512x1 (`compare_results.py:84`) | ~0.926 (sum of Q medians) | ~0.942; `-asynccommit` 1.479 W against Princz 2.120 W | Durable level; asynccommit ahead | Durable: O-1 plus item 1. asynccommit: **by design**. |
| 9 | read+complete 512x100 | 3.648 W | 4.106 W; `-asynccommit` 2.954 W | Durable not verified on Q: the Q read at x100 is not recorded | O-1 settles it. asynccommit: **by design**. |
| 10 | read+complete 8Kx1 | 2.274 W | 2.681 W; `-asynccommit` 1.681 W | asynccommit ahead | **By design.** |
| 11 | read+complete 8Kx100 | 13.856 W | 13.370 W | Level | **Ours** (item 3). |
| 12 | endtoend 512x1 | `PrinczDispatcher-p4` 3.104 W. The default p16 row has never run beside Wolverine | `-native` 1.805, `-native-asynccommit` 0.849, `-native-confirmed` 2.189 W; `-pass` 8.106 | All three native rows ahead | **By design (O-3):** native and asynccommit skip the read and claim and the confirms; asynccommit also skips the fsync; confirmed skips the read (one round trip). Only the rejected in-memory handoff closes it (it reached 0.96x). Items 1 and 2 shrink the gap to the confirmed row to an estimated 0.1-0.2 ms on localhost (unverified). |
| 13 | endtoend 8Kx1 | p4 4.028 W | 1.740 / 1.207 / 2.302 W | Same as cell 12 | **By design.** |
| 14 | inbox-duplicate, 0.5 ms database delay | `Princz-repository` 1.101 [0.885-1.482] Q | `Wolverine-store` 1.398 [1.334-1.511] Q | Level by the range rule; Princz ahead in 6 of 6 rounds | **Ours:** more rounds (item 5). On localhost Princz already leads, 0.420 against 0.936. |
| 15 | producer 512x1 | `PrinczArray` 7.441 [4.070-10.473] W | `Wolverine` 4.654 [3.357-7.507]; `-publish-batched` 4.435; `-store-batch` 3.393 | Level; Wolverine's medians are better | **Ours:** the work is equal (insert round trip, commit round trip, one fsync); not measured on Q. `-store-batch`: **by design** (no caller transaction). CommitWithInsert would win it but is a rejected default. |
| 16 | producer 512x100 | `PrinczArray` 12.991 [4.986-13.780] W, 3,562 B/op | `Wolverine` 8.776 [7.462-21.408] W | Level; historically 0.89x (0 of 5) | **Ours, cause unknown:** CommitWithInsert only levelled it, so the cost is per row. |
| 17 | producer 8Kx1 | `PrinczArray` 2.223 W | `-store-batch` 2.115 W; `Wolverine` 2.350 | Store-batch has the better median | **By design** (store-batch). |
| 18 | producer 8Kx100 | `PrinczArray` 26.797 [22.290-55.392] W, 56,484 B/op; Batch writer 21.997 | `Wolverine` 26.135 [23.435-66.528] W | Level against the default writer; the Batch writer leads | **Ours, cause unknown.** Choosing the writer by payload size is a default change (O-4). |

**No longer gaps:**
- Process lane: 1.96M against 1.04M msg/s on Q.
- End to end at batch 100: every Wolverine row trails.
- Inbox-first.
- The plan's "read batch 1: 2.7 against 1.2 ms" did not reproduce.

**By class:**
- Winnable without a guarantee change: cells 3 (durable), 5, 6, 7, 11, 14, 15, 16, 18.
- Needs a default change (O-1): cells 1, 2, 8, 9.
- By design: every asynccommit row, store-batch, and end to end at batch 1 against the three native rows.

## 2. Implementation items

**Workstreams and their files:**
- **H:** `benchmarks/Outbox.Comparisons`, `benchmarks/Outbox.Gates`. Items 1, 4, 5, 18, and the rows for 2 and 3.
- **P1:** `Persistence.Npgsql/Outbox/Storage/*`, the only owner of `OutboxStorageLayout.cs`. Items 2, 3, 13, and the SQL text of item 6.
- **P2:** `Persistence.Npgsql/Outbox/UnitOfWork/**`, `Inbox/**`, `NpgsqlOutboxNotifier.cs`. Items 6, 7 (Npgsql part), 10, 15.
- **C1:** `Princz.Outbox/.../OutboxDispatcher.cs` and `Transport.RabbitMq`. Items 8, 9, 14.
- **C2:** core worker loop, `OutboxMessageBatch.cs`, `InboxConsumerId.cs`. Items 7 (core part), 11, 12.
- **E:** EF Core and codecs. Item 17.
- **X:** Abstractions contracts. Item 16, which goes last.

**Files two items share:**
- `OutboxMessageBatch.cs` (items 12 and 2): item 12 lands first.
- `NpgsqlOutboxCommands.cs` (items 2 and 13): item 13 comes after item 2.

### 1. H: Princz dispatch rows on the documented dispatch data source (S)

**Cells:** 5, 6, 7, 8, 11, 12, 13.

**Files:**
- `ComparisonHarness.cs`: `Program` around :36-40.
- `OperationComparisons.cs:58-65` (StorageComparison).
- `BrokerComparison.cs:35-36` and `:61-67`.
- The Limitations text (`OperationComparisons.cs:94`, `BrokerComparison.cs:26`).
- The README row lists.
- In the library, the doc remark `NpgsqlPooledOutboxStore.cs:13`. It says the reset "costs every batch a round trip"; D1 shows it does not. It is reset statements sent with the read.

**Change:**
- Add `Program.CreateDispatchSource(bool asyncCommit)`: a `NpgsqlDataSourceBuilder(ConnectionString)`, `Options = "-c synchronous_commit=off"` when `asyncCommit`, then `.UseOutboxDispatchSettings(1, OutboxDispatchConnections.Pooled).Build()`. This is the shape of README.md:246-262. Assert the commit modes on it, as `AssertCommitModes` does.
- **Storage lane:** `Princz`, `Princz-delete`, `Princz-split` (`Layout = Split`) and `Princz-asynccommit` get `customStore: new NpgsqlPooledOutboxStore(dispatchDb){...}`.
- **Broker lane:** every `PrinczDispatcher-*` row gets the same.
- Writes, Reset and Verify stay on `db`. options.md:142 says never to share a No Reset On Close source.
- The adapter rows (`Princz`, Erickson, Slim, `Wolverine` over MassTransit) are unchanged.
- **Control in the same build:** a row `Princz-plainsource` (today's `new PrinczAdapter(db)`) in `--storage`.

**Details:**
- **Contract:** none.
- **Tests:** `python benchmarks/Outbox.Comparisons/test_compare_results.py`, and build the harness.
- **Measured by:** `read/{Princz,Princz-plainsource,Wolverine}/*/batch1` and `endtoend/PrinczDispatcher-p16/*/batch1`.
- **Effect:** -0.097 ms per read on localhost (0.181 → 0.084, experiments:163-164) and -0.046 ms on CI. The predicted read at 512x1 is ~0.21 ms against 0.365 (not measured). The complete lane does not change: the reset rides on the read. About 70 B less per batch (the reset's RowDescription string).
- **Risk:** low.
- **Depends on:** O-2.

### 2. P1: `OutboxCompletion.DeleteInline`, built as an option first (M)

**Cells:** 1, 2, 8, 9, and it keeps cell 4.

**Why:** DeleteMessage wins at 512 B but loses at 8 KB, because it deletes the TOAST chunks (experiments:53-64). This mode deletes rows stored inline and marks rows stored out of line.

**Files and members:**
- `OutboxStorageLayout.cs`:
  - The enum at :17-23 gets `DeleteInline = 2`.
  - FreshRead and DueRead get a 10th column `pg_column_size(content)` in both layouts: Single at :87-99, Split at :186-208 (as `pg_column_size(r.content)`).
  - The contract comment at :28-35.
  - `CompleteSql` and `Validate` at :313-322.
  - A DeleteMessage text over a second array parameter (`@deleted`).
- `NpgsqlOutboxCommands.cs:59-152`:
  - A second pooled `List<Guid>`.
  - The shape index becomes `(delete?1)|(mark?2)|(retry?4)`: 8 shapes plus 8 chained ones.
  - `Bind` takes the deleted and marked spans.
- `NpgsqlOutboxStore.ReadMessagesAsync` (:176-193) reads column 9 and flags the row when it is above `InlineLimit` (~2000 B).
  - It needs a `ponytail:` comment: the limit assumes the default `toast_tuple_target` of 2032.
- `OutboxMessageBatch.cs`: an internal `bool External` in `Descriptor` (:21-22), with an internal accessor.
- `NpgsqlOutboxReadBatch.SaveAsync` and `SaveAndReadNextAsync` (:56-138) route the confirmed ids:
  - They walk `messages` forward, because the dispatcher passes successes in batch order (`OutboxDispatcher.cs:140`).
  - A linear scan is the fallback.
  - The lists are pooled, so the routing allocates nothing.

**Behaviour:**
- Each statement keeps its own 1/CASE guard. COMMIT stays last, in one round trip.
- `PurgeProcessed` still removes the marked large rows after `ProcessedRetentionDuration`.
- Under Split, the mark touches only the state row.

**Contract:** an added enum value. Update options.md:85-91, `OutboxOptions.cs:123-127`, `NpgsqlOutboxServiceCollectionExtensions.cs:98-106`, storage-layouts.md and the release notes. The read sends 4 B more per row.

**Tests (both layouts):**
- `OutboxStoreContractTests`: the completion theory at :226-227, plus three new cases. A mixed batch deletes its 512 B row, marks its 8 KB row, and raises 22012 when either list mismatches.
- `OutboxLayoutTests` (with `OutboxLayoutCrossTests`).
- `OutboxPartitioningTests.Completions` (:292, :657).
- `OutboxChainedReadTests`, `OutboxRegistrationCompatibilityTests`, `OutboxDispatcherContractTests`.

**Measured by:** H adds `Princz-deleteinline` to `--storage` and `PrinczDispatcher-p16-deleteinline` to `--broker`.

**Effect (predicted, not measured):**
- 512 B: about DeleteMessage's times, 1.067 at x100 and 0.522 at x1, against 1.222 and 0.577.
- 8 KB: about MarkProcessed's 1.765 against 2.910.
- WAL at 512 B: 814 → 108 B per row.

**Risk:** medium. Neither 128 KiB nor compressible JSON has been measured.

**Depends on:** items 1 and 12.

**After O-1 (S): flipping the default.**
- `NpgsqlOutboxStore.cs:94`: the field initializer.
- `NpgsqlOutboxServiceCollectionExtensions.cs:116`: the fallback.
- `NpgsqlOutboxCommands.cs:87`: the default parameter.
- `LayoutDatabases.PooledStore`: the default parameter.
- `samples/Orders.Worker`: add an explicit `AddOutboxCompletion(OutboxCompletion.MarkProcessed)`, because `samples/smoke.sh` and `Outbox.SampleApps` read `processed_on_utc`.
- Harness rows: rename, and add the old names to `RETIRED_LEASE_ROWS`.
- Release notes: "Breaking (behaviour)".

### 3. P1 + H: arms for the 8 KB read cells (S)

**Cells:** 6, 7, 11.

**Change:**
- **H:** a row `Princz-readbuffer`, which is item 1's source with `ReadBufferSize = 65536`.
- **P1:** an internal `CommandBehavior ReadBehavior { get; init; } = SequentialAccess` on `NpgsqlOutboxStore`, used at `NpgsqlOutboxStore.cs:146` and `NpgsqlOutboxReadBatch.cs:104`. Add an `Outbox.Tuning --read-split` arm with `Default` plus a 64 KiB buffer. Tuning sees internals; Comparisons does not.
- **If an arm wins (O-5):** `UseOutboxDispatchSettings` (`NpgsqlOutboxDataSourceExtensions.cs:28-41`) sets `ReadBufferSize = 65536`, plus a doc bullet, and/or the default behaviour flips.

**Details:**
- **Tests:** on adoption, `OutboxDispatchDataSourceTests` and `OutboxStoreContractTests` at 512 B, 8 KB and 128 KiB.
- **Measured by:** `read/Princz-readbuffer/8192B/*` against `read/Princz`, 20 samples. Today's B/op spread is 7,753-27,826 (decision-gates:283-289).
- **Effect:** unknown. The analysts disagree whether the buffer alone helps. The Default arm removes about 400-450 B per payload read that waits for the socket (three Npgsql state machines), at the cost of one more copy.
- **Risk:** low.
- **Depends on:** item 1.

### 4. H: harness costs inside the clock (S)

**Cells:** the B/op of every Princz row in cells 5-13, and fairness to the Wolverine rows.

**Change:**
- **Assertions:** add `Program.Fail(string)` and write every check inside the clock as `if (!ok) Program.Fail($"...")`. Sites: `ComparisonHarness.cs:222, :231, :235, :237, :262, :337, :342` and `WolverineNativeAdapter.cs:97`. Today `:231` formats a record struct through a StringBuilder on every operation (~1 KB, est.).
- **Read clock:** `PrinczAdapter.ReadBatch` (:211-218) keeps one `Guid[] _ids` field and returns the batch itself. This removes 1,624 B plus a boxed tuple from the read clock at x100. `CompleteBatch` then saves `_ids.AsMemory(0, n)`.
- **Token source:** in `BrokerComparison.Operation` (:123-131), one CancellationTokenSource per row. Call `CancelAfter(30 s)` before each operation and `TryReset` after it. `OutboxPhaseDeadline.Start` (`OutboxPhaseDeadline.cs:38`) then registers on a long-lived token, as in a worker.
- **Wolverine adapter:** a `static readonly Uri`, replacing the new Uri per operation at `:332, :337, :342`. Pass an `Envelope[]` straight through instead of `ToArray` (:339, :344).
- **Optional:** `Adapter.Dispatch` returns a ValueTask. The gates harness measured 72-500 B per batch for such a wrapper (decision-gates:261-262).

**Details:**
- **Tests:** `test_compare_results.py`.
- **Measured by:** `read/Princz/*/batch100` B/op (~5 KB → ~3.4 KB, est.) and `endtoend/PrinczDispatcher-*` B/op.
- **Effect:** allocation only; the time saved is microseconds.
- **Risk:** low.

### 5. H: decide "overtaken" with paired checks across rows (S)

**Files:** `benchmarks/Outbox.Gates/gates.py` (`STEPS` :51, `ITEMS`, `CHECKS` :65), `test_gates.py`, the Gates README.

**Change:** one Step per lane, one arm per row, all on the head build:
- **storage:** `Princz`, `Princz-deleteinline`, `Princz-readbuffer`, `Wolverine`.
- **broker, batch 1:** `PrinczDispatcher-p16`, `Wolverine-native-confirmed`, `-pass`.
- **inbox:** `Princz-repository`, `Wolverine-store`, run with `delayed=True`.
- **producer:** `PrinczArray`, `Princz`, `Wolverine`, `Wolverine-native-publish-batched`.

Each check uses the rule `faster`, with a = head's Wolverine row, b = head's Princz row, and `ahead_share 0.9`.

**Why:** `compare_results.py` judges neither throughput nor ratios between libraries, and 3 samples cannot separate overlapping ranges.

**Details:**
- **Tests:** `test_gates.py`.
- **Depends on:** the rows of items 1-3.

### 6. P1 (SQL text) + P2: the producer transaction (S)

**Cells:** 15, 16, 18, through client CPU and allocation.

**Change:**
- **P1:** add `InsertUnnestPositional` to both layouts: $1 ids, $2 types, $3 encodings, $4 format, $5 traceparents, $6 correlations, $7 contents. Update the contract comment at `OutboxStorageLayout.cs:33-35`.
- **P2:**
  - `NpgsqlArrayWriteBuffer.cs:32-45, :67`: the plain shape uses unnamed parameters. `{InsertUnnest};\nCOMMIT` keeps its named parameters, because positional parameters cannot span two statements.
  - `NpgsqlArrayOutboxUnitOfWork.cs:70` and `NpgsqlOutboxUnitOfWork.cs:103`: replace `ExecuteNonQueryAsync` with `await using (await command.ExecuteReaderAsync(ct)) { }`.

**Why:**
- The pooled command moves between the business pool's connections. Each move re-parses the named SQL into a new string: ~770 B, or ~1,020 B under Split. This comes from the alloc-npgsql analyst's Npgsql 10.0.3 decompile.
- `ExecuteNonQueryAsync` is a non-pooled `async Task<int>` of ~140 B.

**Tests:**
- `OutboxWriteTests`, `OutboxLayoutTests`, `NpgsqlCommandReuseTests`, `OutboxWriterPerformanceContractTests`.
- A new bound in `OutboxWriterPerformanceContractTests`: an Array commit that alternates between two connections.
- A cancellation test for the reader path.

**Details:**
- **Measured by:** `producer/PrinczArray/*` B/op and time; `InsertOutboxMessagesInBusinessTransactionBenchmark`.
- **Effect:** ~0.9 KB less per transaction (est.). The time cannot be predicted. Cells 16 and 18 stay unexplained until the owner's profile (see the run list).
- **Risk:** low.
- **Depends on:** P1's SQL text.

### 7. P2 + C2: the inbox delivery (S)

**Cell:** 14 (allocation per delivery).

**Change:**
- `NpgsqlInboxInsert.cs:33-47`: a pooled `ValueTask<bool>`, using ExecuteReader and `RecordsAffected`.
- `NpgsqlInboxRepository.cs:70-77`: `ProcessingSession.CommitAsync` becomes non-async: it sets its flag and returns `transaction.CommitAsync(ct)`.
- `NpgsqlInboxServiceCollectionExtensions.cs:18`: register the repository with `TryAddSingleton`; it holds no state.
- `InboxConsumerId.cs:7` (C2): cache the id per type in a static `ConcurrentDictionary<Type,int>`. MassTransit resolves a consumer per message, and `StableName` allocates for generic consumers.

**Details:**
- **Contract:**
  - The repository becomes a singleton.
  - A second `CommitAsync` after a failed commit reports "already committed".
- **Tests:** `InboxIdempotencyTests`, `InboxProcessingTests`, `InboxDuplicateRollbackTests`, `InboxEndToEndTests`. New: `RecordsAffected` is 1 and 0 for `ON CONFLICT DO NOTHING`.
- **Measured by:** inbox-first and inbox-duplicate B/op (2,566-2,890 on Q).
- **Effect:** ~0.4-0.6 KB per delivery (est.), plus 0.2-1 KB for a generic consumer.
- **Risk:** low.

### 8. C1: the dispatch window holds the publisher's ValueTask (S/M)

**Frequency:** per message, on the default path with a real broker.

**Files:** `OutboxDispatcher.cs:298-324`, `:367-501`, `:503-530`.

**Change:**
- `Entry` holds a `ValueTask<OutboxPublishResult>` and an `Index`. `PublishWindow.Start` takes the batch, the results, `publishToken` and `abandonToken`.
- `Add`:
  - It returns early when `publishToken` is canceled (as :508).
  - It calls `publisher.PublishAsync` inside a try/catch, so a synchronous throw becomes an outcome.
  - A publish that completed is classified at once; otherwise `Add` registers `entry.Finished` as today (:434).
- `Observe` (:461-465) calls `GetResult` once, inside `PublishAtAsync`'s catch ladder (:510-528):
  - An OCE while abandoning is skipped.
  - An OCE on the publish limit is `Unavailable`.
  - Anything else is logged and counted as `Failed`.
  - Then `Classify`.
  - An exception from the logger or from `Classify` goes to `Error`.
- `PublishAtAsync` stays for count 1 (:95-98) and for isolation (:111-116).

**Details:**
- **Contract:** none.
- **Tests:**
  - All of `OutboxDispatcherWindowTests`, especially `PublishesFinishingOnOtherThreads_AreTakenOnlyAfterTheirCallbackRan` and `FaultedPublishTask_*`.
  - `OutboxDispatcherAllocationTests`, `OutboxDispatcherContractTests`, `OutboxDispatcherDeadlineTests`, `OutboxPublishResultTests`.
  - New, in Release: a publisher that completes on the thread pool, bounded with `GC.GetTotalAllocatedBytes(true)` to the publisher's own allocation.
- **Measured by:** `Outbox.Gates DispatchBenchmarks.AsynchronousPublish` (20.0 → 30.3-31.3 KB per batch since B1, decision-gates:85-86); `endtoend PrinczDispatcher-p16/-p64` B/op.
- **Effect:** up to ~10 KB per 100-message batch.
- **Risk:** low to medium.

### 9. C1: the RabbitMQ per-message path without async boxes (a: S, b: L)

**Frequency:** per message.

**Files:** `RabbitMqOutboxPublisher.cs:108-119, :403-424`; `RabbitMqConfirmedChannel.cs:56-77, :185-267`. Also the stale comments at :11-13 and :196-199: with tracking off, the client adds no sequence header.

**Change:**
- **(a)** Fold `SendAsync` into `PublishAsync`.
- **(b)** A synchronous fast path:
  - TryAcquire the send lock.
  - If `GetNextPublishSequenceNumberAsync` and `BasicPublishAsync` both complete synchronously, arm the waiter and return `new ValueTask<OutboxPublishResult>(waiter, version)`.
  - `ConfirmWaiter` gets an `IValueTaskSource<OutboxPublishResult>` face. Its `GetResult` classifies with `TryClassify` (:430-460), disposes the cancellation registration, calls `Leave()` once and releases its share.
  - Any other case falls back to today's path.

**Details:**
- **Contract:** none.
- **Tests:**
  - `RabbitMqOutboxPublisherTests` and `RabbitMqBatchPublishTests`, unchanged.
  - New: an allocation test over a fake `IChannel` that acks from another thread. Bound: 96 B per message, the MessageId string (:212).
- **Measured by:** `PrinczDispatcher-p16` against `-p16-batch` (208,047 against 187,995 B per batch) and p64 against p64-batch (267,702 against 193,469; experiments:111-115).
- **Effect:**
  - ~200 B per message at p16 and ~750 B at p64.
  - The batch path is 18-29% faster end to end at p16 (decision-gates:103); part of that may come back (unverified).
- **Risk:** (b) high.
- **Depends on:** item 8.

### 10. P2: the Batch writer resets its commands instead of renewing them (S, gated by a test)

**Frequency:** per message, on the `Princz` producer row (the Batch writer).

**Change:**
- First, add a sibling to `NpgsqlCommandReuseTests.PreparedBatchCommand_CannotMoveToAnotherConnection` (:107-124): self-assign `CommandText`, then `PrepareAsync` on another connection must succeed.
- Only if that passes:
  - `NpgsqlBatchWriteBuffer.cs:64-65`: replace `Renew()` with `insert.Command.CommandText = insert.Command.CommandText;`.
  - Cache the COMMIT batch command (:77).
  - Amend the 26000 rule in `library.md`.

**Details:**
- **Tests:** tighten `OutboxWriterPerformanceContractTests.BatchWriter_SteadyState_AllocatesNoParameterPerMessage` (:320-357).
- **Measured by:** `producer/Princz` B/op (37,767 at 512x100 on W).
- **Effect:** ~250 B per message, ~25 KB per 100-message commit.
- **Risk:** medium (driver behaviour). It rests on the analyst's reading of the 10.0.3 code: the setter calls `ResetPreparation`.

### 11. C2: the worker loop allocates nothing per wake (S)

**Frequency:** per wake. The comparison lanes do not show it, because they call the dispatcher directly.

**Change:**
- **Notifier** (`OutboxNotifier.cs:19`): `using (ct.UnsafeRegister(static s => ((OutboxNotifier)s!).SignalNewMessages(), this)) await _channel.Reader.ReadAsync(CancellationToken.None); ct.ThrowIfCancellationRequested();`. The bounded channel reuses its singleton reader only for a token that cannot be canceled (runtime behaviour, unverified on .NET 10).
- **Worker methods** (`OutboxBackgroundService.cs:57-84, :107`): `DrainUntilIdleAsync`, `DrainOnceAsync` and `RefreshOldestPendingAgeAsync` become pooled `ValueTask`s.
- **Drain** (`OutboxPipeline.cs:61-127`):
  - One reusable drain-state object (lock, totals, cached lane array, cached `OutboxChainedRead`).
  - Pooled instance methods.
  - Lanes awaited in turn instead of `Task.WhenAll`.
  - An Interlocked single-drain guard.
- **Wave API** (`OutboxPipeline.cs:33-51`) is pooled. With one lane it returns the dispatcher's ValueTask directly. Otherwise it rents a ValueTask[] and keeps the rule that a failure outranks a cancellation.

**Details:**
- **Contract:** none. Cancellation may now surface as an OCE instead of a TaskCanceledException.
- **Tests:**
  - `OutboxWorkerRegressionTests`, `OutboxDrainAndMetricsTests`, `OutboxProcessorTests`, `OutboxOldestPendingAgeTests`, `OutboxChainedReadTests`, `OutboxPerformanceOptionsTests`.
  - New: N wake→drain cycles over `MemoryOutboxStore`, with an allocation bound.
- **Effect:** ~0.5-0.9 KB per wake (est.).
- **Risk:** low to medium.

### 12. C2: OutboxMessageBatch without the DotNext writer (S)

**Change:**
- `OutboxMessageBatch.cs:25, :41-55, :69, :75, :81-83, :99-112, :136-149`: a plain `byte[] _slab` plus `int _written` on `ArrayPool<byte>.Shared`, the shape the file had before `ab900a8`.
- A public struct `Enumerator` here and in `NpgsqlOutboxReadBatch.cs:45-50`.
- `Princz.Outbox.csproj:25` can drop DotNext; this file is the core's only user.

**Details:**
- **Contract:** an added enumerator. This reverses simplification review F6 (`docs/reviews/2026-11-08-simplification-review.md:273`), which was decided without an allocation measurement.
- **Tests:** `OutboxMessageBatchTests`, `OutboxDispatcherAllocationTests`, `PackageBoundaryTests`.
- **Measured by:** the process lane B per batch: ~256 expected today (not re-measured since OutboxPhaseDeadline), ~72 after.
- **Effect:** 184 B per `CopyFrom` (est.).
- **Risk:** low.

### 13. P1: the pooled save without re-parsing (M, gated by item 10's test)

**Change:**
- `NpgsqlOutboxCommands.cs:100-152`: the save becomes an `NpgsqlBatch` of positional commands `[outcomes…, COMMIT]`, reset with the `CommandText` self-assignment.
- An error skips the rest of a batch (one Sync), so the 1/CASE guard still stops the COMMIT.
- The chained shape keeps its marker.
- The alternative that needs no code: `NpgsqlLaneOutboxStore`.

**Details:**
- **Tests:**
  - `OutboxStoreContractTests` (22012).
  - `OutboxChainedReadTests.ClaimFailingAfterTheCommit_ReportsTheSaveAsCommitted`.
  - `OutboxRowLockOwnershipTests`, `OutboxDispatcherContractTests` and `OutboxLayoutCrossTests`, on both layouts.
- **Effect:** ~575 B per MarkProcessed batch, ~1.1 KB with retries, +1.4 KB chained (computed from SQL lengths).
- **Risk:** medium.
- **Depends on:** items 10 and 2.

### 14. C1: the dispatcher's small paths (S)

**Change:**
- `OutboxDispatcher.cs:539-540`: keep the boxed type id in the dictionary. Saves 24 B per message of an unknown type.
- `:554-568`: compute `ErrorOf` once, from a static string per status. Saves ~160 B per failed message.
- `:238-253`: reuse the `List<ActivityLink>`. Saves ~4 KB per traced 100-message batch.
- `OutboxErrorText.cs:12-16`: truncate without a second string.

**Details:**
- **Tests:** `OutboxDispatcherContractTests`, `OutboxPublishResultTests`.
- **Risk:** low.

### 15. P2: unit-of-work objects and the NOTIFY sender (S/M)

**Change:**
- `NpgsqlOutboxUnitOfWorkProvider.cs:49` creates a DotNext `PoolingArrayBufferWriter` per unit (~184 B, est.). Move the payload buffer into the pooled write buffer; Copy mode keeps its own.
- `OutboxWriterLifetime.cs:8`: replace the `SemaphoreSlim` only after `BeginCommit` becomes a compare-and-swap. Review R44: the semaphore guards a dispose during a commit.
- `NpgsqlOutboxNotifier.cs:138`: create the command once, before the loop.

**Details:**
- **Tests:**
  - `OutboxWriterPerformanceContractTests`, `OutboxWriteTests`, `OutboxIntegrationBundleTests`.
  - The NOTIFY tests in `OutboxOptionsValidatorTests` and `OutboxWriterPerformanceContractTests`.
- **Effect:** ~0.3 KB per transaction and ~0.4 KB per NOTIFY round.
- **Risk:** medium (the lifetime change).
- **Depends on:** item 6.

### 16. X: contracts return ValueTask (M, breaking, last)

**Files:**
- `IOutboxUnitOfWork.cs:8`, `IInboxProcessingSession.cs:20`, `IInboxRepository.cs:15, :21-22`.
- The implementations: `NpgsqlOutboxUnitOfWork.cs:86`, `NpgsqlArrayOutboxUnitOfWork.cs:58`, `NpgsqlInboxRepository.cs:19,:70`, `EFCoreOutboxUnitOfWork.cs:65`, `EFCoreInboxRepository.cs:14,:58`.
- `InboxConsumer.cs:31-53`: a default interface method `ExecuteProcessingAsync<TState>(Func<TState,CancellationToken,ValueTask>, TState, ct)` called with a static lambda.

**Details:**
- **Contract:** breaking. The project rules allow it; record it in the release notes.
- **Tests:** the whole suite, on both layouts.
- **Effect:** ~150 B per commit and ~400 B per consume (est.).
- **Depends on:** items 6, 7, 15 and 17.

### 17. E: EF Core and the codecs (S/M)

**Change:**
- **MessagePack** (`MessagePackOutboxSerializer.cs:85-90, :107-115`): serialize into the thread-static scratch and call `ToArray` once. Saves 1-3x the payload per EF enqueue.
- **Zstd** (`ZstdDictionaryOutboxSerializer.cs:76-81, :104-111`): compress into a rented array. Add a default method `Serialize(object, Type, IBufferWriter<byte>)` to `IOutboxSerializer`. Saves 2-3x the payload.
- **Interceptor** (`OutboxSaveChangesInterceptor.cs:54-80, :190-213, :320-364`): one object per message, presized lists, no temporary list. Saves 60-90 B per message.
- **After O-6:** `SetBeforeSaveBehavior(Ignore)` on the five columns that always hold their default (mapping at `OutboxMessageEntity.cs:84-88, :122-148`). `HasPendingModelChanges` must stay false for both snapshots.

**Details:**
- **Tests:** `SerializationTests`, `MessagePackOutboxTests`, `PayloadFormatTests`, `OutboxInterceptorLifecycleTests`, `BringYourOwnDbContextTests`.
- **Measured by:** `EfInsertOutboxMessagesBenchmark`, and new tests that each byte[] overload allocates one array of the payload's size.

### 18. H: the rest of the harness (S/M)

- **F4:** the broker and publishers lanes warm up with 50 or more operations instead of 3. The storage and inbox lanes shuffle row order per sample with a fixed seed (today Princz always runs first, `OperationComparisons.cs:94`).
- **F5:** the producer lane starts and disposes each adapter per cell. The three started Wolverine hosts allocate inside every row's process-wide count.
- **F7:** the raw consumer reads only the id with a `Utf8JsonReader`, and reads with a token that cannot be canceled (`BrokerComparison.cs:55, :127`).
- **F8:** the publishers lane's per-message rows go through `OutboxDispatcher` instead of `Parallel.ForAsync` (`PublisherComparison.cs:142-143`).
- **F11, F15:** remove `PrinczV2` from README:44, :82 and `run-final-comparisons.ps1:25` (FilterAdapters throws on it, :118). Name `PrinczArray` as the default writer.
- **Tests:** `test_compare_results.py`.

### Runs the owner does after items 1-5 (each takes more than a minute)

1. Every lane, 10 interleaved rounds, head against base, on `benchmarks/compose.yml` settings. This gives quiet-host numbers for cells 3, 6-13 and 15-18.
2. Outbox.Gates with item 5's steps.
3. Producer attribution for cells 16 and 18:
   - `pg_stat_statements` for the UNNEST insert against Wolverine's insert.
   - `dotnet-trace` CPU and allocation ticks of `PrinczArray` at 512x100 and 8Kx100. The 56,484 B per operation is unexplained.
4. Item 3's arms, 20 samples.
5. Sample-app floors that use the sample's own routing and save shape, before any library change for those gaps (LAT-8, LAT-9).

## 3. Allocations not covered by an item

**Princz.Outbox**
- `OutboxDispatcher.cs:69, :85, :277-291`: ReadAsync's own pooled box, and a second deadline queue round trip. Move the read into DispatchAsync with one deadline per batch. Per batch; measure first.
- `OutboxPipeline.cs:68-113` with `ConcurrentBatches` above 2: in-flight boxes outnumber the per-thread cache. Measure with Outbox.Tuning at 1, 4 and 8 lanes first. Per batch.
- `OutboxEventId.cs:37`: `CorrelationOf(object?)` boxes struct events. Make it `CorrelationOf<T>(T)`. Per operation, struct events only.
- `IOutboxStore.cs:60-61`: add the pooling builder to the default SaveAndReadNextAsync. Per batch, for custom stores with ClaimWithSave.
- A public reuse path on OutboxMessageBatch for application stores (`CreateReusable`, `CopyFrom`, `Reset`): 72 B. Per batch, optional.
- `OutboxLogger.cs:8-9`: the scope per consume costs ~80 B. Decided by O-7. Per consume.
- Cold and error paths: replacing a fired deadline, `Task.Delay` per outage, gauges, the validator, startup. Keep them.

**Persistence.Npgsql**
- `NpgsqlArrayWriteBuffer.cs:36-43` and `NpgsqlOutboxCommands.cs:112-118`: Npgsql allocates a 72 B WriteState per array parameter per execution. That is a driver cost. An optional third insert shape without traceparents and correlations saves 144 B. Per transaction.
- `NpgsqlOutboxStore.cs:39`: a new NpgsqlConnection object per batch (~150-250 B). Use `NpgsqlLaneOutboxStore` (configuration). Per batch.
- `NpgsqlOutboxStore.cs:189`: a traceparent string per traced row (~136 B). Read with `GetChars` into a stack buffer and reuse an equal string. Per traced message.
- `NpgsqlOutboxStore.cs:165-167`: an empty read awaits its rollback (0.9-1.1 KB, plus a round trip). Return at once and roll back in the background, as E1 does (LAT-6). Per empty poll.
- `NpgsqlCommandPool.cs:13`: the pool keeps at most 2 x cores objects. Beyond that, each operation builds a whole buffer (1-3 KB). Retain up to the data source's MaxPoolSize. Under contention.
- `NpgsqlInboxRepository.cs:53-62`: the duplicate's background end (~350 B). Keep (E1).
- Retention, partitions, GetBacklogAsync and COPY: keep.

**Persistence.EFCore**
- `EFCoreOutboxUnitOfWork.cs:41-80`: EF costs ~15 KB per row (a CI lead). The fix is to write through UNNEST on the context's transaction (EF-2). It is L and a behaviour change, so ask the owner and review the commit semantics first. Per enqueue.
- `OutboxContentFormat.cs:28`: the payload byte[] for the EF column. Keep.

**Transport.RabbitMq**
- `RabbitMqConfirmedChannel.cs:212, :217`: the MessageId and CorrelationId strings (96 B each). Keep them. Per message.
- Inside RabbitMQ.Client 7.2.x: a `Task<PublisherConfirmationInfo?>` plus an info object per publish, and event args per ack, ~112-150 B together. Raise it upstream. Document `DOTNET_SYSTEM_BUFFERS_SHAREDARRAYPOOL_MAXARRAYSPERPARTITION` as a deployment option. Per message.
- `RabbitMqConfirmedChannel.cs:143-179` and `RabbitMqOutboxPublisher.cs:245-256, :311-326, :430-460`: one exception per failed message (1.5-3 KB plus a throw), and 64 throws per channel close at p64. Settle with an outcome code and static texts that keep the exception type names the tests assert. Error path; do it after item 9b.
- `RabbitMqOutboxPublisher.cs:343, :354`: two TaskCompletionSource objects per isolated republish. Keep.

**Transport.MassTransit**
- `MassTransitOutboxPublisher.cs:10-32`: a MessageIdPipe (~56 B) per message. An object pool is optional; unverified that MassTransit drops the pipe at completion.
- `InboxConsumer.cs:54-88`: a closure and a Func per delivery (~120 B). Item 16 covers it.

**Codecs**
- `MessagePackOutboxSerializer.cs:35-50`: the default LZ4 SequencePool allocates 393,248 B per 128 KiB encode. Decided by O-8.

**Samples and documentation**
- `samples/Orders.Worker/FaultInjectingPublisher.cs:24-50` decodes JSON per message, uses the default async builder and allocates two lists per batch. Fix: scan with a `Utf8JsonReader`, add the pooling builder, reuse the lists, and add an environment switch that bypasses the wrapper in the benchmark.
- In remaining-ideas.md:98, drop "boxed CommandBehavior": `HasFlag` is a JIT intrinsic.
- Close review item 4.5.4: the column stream is reused.
- release-notes.md:82 is a history entry for the in-place MessageId rewrite, which was dropped in `1189479`.

## 4. Do not do

- **A fillfactor default.** At 30-second checkpoints, vacuum's full-page images cancel the saving: at most 6% less WAL, with a heap 1.2-1.9x larger (experiments:271-277). Keep it opt-in.
- **HOT completion, or watermark/offset completion, or `xid8` ordering** (plan §5).
- **TOAST-forced content** (`STORAGE EXTERNAL` / `toast_tuple_target=128`, L1-T): +59% WAL, drain 0.54x (e12:100).
- **Delete plus a copy into a history table:** it rewrites the payload, about 820 B per row.
- **Advisory locks, `FOR KEY SHARE`, or claim-as-delete:** duplicates, or a race that rolls the batch back with 22012. Claim-as-delete only moves time between the two clocks.
- **The in-memory handoff, publish-after-commit, or commit-and-claim:** removed in `b1c94aa`, P95 got worse (sample-apps:135-141). The single-dispatcher advisory read is also retired.
- **A thin id claim with a second payload SELECT, labelled "claim-free"** (the claim-free handoff doc, :139-145).
- **Synchronous GetBytes reads** (options.md:136), and Npgsql auto-prepare instead of explicit preparation.
- **Moving a prepared NpgsqlBatch to another connection without the reset:** error 26000. Items 10 and 13 wait for the new test.
- **Positional parameters in a multi-statement command:** the protocol rejects them. `INSERT…;COMMIT` keeps named parameters.
- **These as defaults:** CommitWithInsert (options.md:23-25), async dispatch commits, BatchPublish, ClaimWithSave, Lanes.
- **NOTIFY inside the producer transaction:** 0.08x the commit rate (E13). Also unconfirmed publishing, UNLOGGED tables, and async commits for producer saves.
- **Reusing MessageId or CorrelationId strings, or a custom BasicProperties type:** see `RabbitMqConfirmedChannel.cs:211` and next-ideas-2026-11-04.md:125-130. It is unverified whether 7.2.2 copies a foreign properties type.
- **Pooling NpgsqlOutboxReadBatch or the unit of work:** it breaks "a list kept past dispose reads as empty" (`NpgsqlOutboxReadBatch.cs:15`), and callers can hold a unit after dispose.
- **A pooled ValueTask for the duplicate's background rollback:** nothing awaits it.
- **Rejected earlier:** an INCLUDE(content) index, native allocators, InlineArray or stackalloc across await, Nino or FastEnum, and the ArrayPool retention setting as a library default.
- **One batch object shared between the app and the outbox:** B through the EF interceptor is a correctness flaw (sample-apps:142-148).
- **Split as the EF model's default:** the next `dotnet ef migrations add` drops `outbox_messages` (storage-layouts.md:3, :45; `ModelBuilderExtensions.cs:24-25`).
- **Running the confirm continuation inline:** it puts library code on the RabbitMQ reader thread. Not without a trace from a saturated host.
- **Deciding any gate on the Windows workstation.**

## 5. Owner decisions

- **O-1, the completion default (cells 1, 2, 8, 9).** The options:
  - (a) Keep MarkProcessed and publish `Princz-delete` as the like-for-like row. It is level on Q (7 of 10 rounds) and ahead on CI.
  - (b) Make DeleteMessage the default. It is measured: it wins 512 B on medians, but the 8 KB x100 lead (1.765 against 2.910) becomes a tie (2.635), and there is no history.
  - (c) Make DeleteInline (item 2) the default. It is predicted to lead all four cells, keeps history only for large rows, and is not measured.
  - (d) Restore Split with DeleteState as an opt-in history mode. It cannot become the EF default.
  - **Recommended:** build (c) as an option. Make it the default if it leads at 512 B in at least 9 of 10 rounds and keeps the 8 KB lead; otherwise choose (b).
  - Either default breaks whatever reads `processed_on_utc` as the publish time: `samples/smoke.sh`, `Outbox.SampleApps`, `docs/monitoring.md`.
- **O-2, the data source in the comparison.** Recommended: Princz rows use the README's documented dispatch source, Wolverine rows stay on their default, and `Princz-plainsource` is the control. Say so in the Limitations text.
- **O-3, what "every cell" means.** Recommended: exclude the rows that give up a guarantee Princz keeps:
  - every `-asynccommit` row;
  - `Wolverine-native-store-batch`;
  - end to end at batch 1 against `Wolverine-native`, `-native-asynccommit` and `-native-confirmed`.

  Record them as "by design" in the README. The targets are `Wolverine`, `Wolverine-store`, `-native-pass`, `-publish` and `-publish-batched`.
- **O-4, the producer headline and the writer default.** Recommended: report `PrinczArray` as the default and keep the row names. Decide "Batch writer above a payload size" only after the 8Kx100 profile.
- **O-5, read defaults (item 3).** Read Buffer Size 64 KiB in `UseOutboxDispatchSettings`, and/or the Default behaviour. Recommended only if the 8 KB time or B/op spread improves with ranges apart and the 128 KiB memory stays acceptable.
- **O-6, EF insert columns.** Ignoring values a caller sets on the five default columns: recommended yes. Rows no longer tracked by the context (EF-2): recommended to defer.
- **O-7, the log scope per consume (~80 B).** Recommended: keep it.
- **O-8, MessagePack LZ4 with an ArrayPool-backed pool by default.** It trades allocation for retained memory and reverses an earlier choice. Recommended: keep the current default and document it.
- **O-9, starting a lane when a signal arrives while a batch runs (LAT-7).** It changes the rule that lanes start after a full batch (options.md:41). It is not a Wolverine cell. Recommended: defer.

Not checked:
- Npgsql and RabbitMQ.Client internals (the reparse, the CommandText reset, the client's allocations) rest on the analysts' decompiles and source reads, not on my reading.
- Every byte figure marked "est." is an estimate.
- The W numbers have not been reproduced on a quiet host.
- Only item 2's SQL and routing design was worked through in detail. Item 9b's fast path is the riskiest item.
