# Session Log: 10-11-2026 12:49 - review-fixes-e12-codecs

Continues `2026-11-09-22_40-storage-layouts-split-partitioning.md`. Covers 2026-11-09 22:40 to 2026-11-10 12:49.

## Quick Reference (for AI scanning)
**Confidence keywords:** Princz.Outbox, Outbox-alloc, perf/dispatch-allocations, storage layouts, Split, SingleTable, E12, WAL per message, TOAST, pglz, partitioning, DeleteState, DeleteMessage, MarkProcessed, fillfactor, foreign key index convention, AddOutboxConventions, full library review, 104 items, OutboxPublishResult, retry policy, RetryAfter, IOutboxNotifier.WaitAsync, LISTEN/NOTIFY, NpgsqlOutboxNotifier, PollInterval TimeSpan, CreateUnitOfWorkAsync, OutboxWriterMode Array Batch Copy, NpgsqlBatchWriteBuffer, inbox uuid consumer_id, MessagePack native resolvers, MemoryPack, Zstd dictionary, ZstdSharp, Princz.Outbox.Zstd, payload codec sizes, Outbox.PayloadCodecs, workflow, worktrees, BenchmarkDotNet
**Projects:** `C:\Users\tamas\source\repos\Outbox-alloc` (git worktree of `Outbox`), branch `perf/dispatch-allocations`, pushed to origin at `82953f4`
**Outcome:** Storage-layout seam and Split layout committed and benchmarked (E12: SingleTable stays default), all 104 accepted review items plus owner decisions and five payload formats implemented, 709/710 tests green in both layouts, pushed.

## Commits this session (oldest first, all pushed)

| Commit | What |
|---|---|
| `458c8aa` | docs: review of nine outbox articles against the storage-layout plan |
| `21d0b89` | feat!: switchable storage layouts with an optional split-by-mutability layout (seam, Split, format columns, time-ordered ids, partitioning, integration bundle, no FKs, tuning, OutboxCompletion) |
| `7180fe5` | bench: E12 split-layout harness with WAL, bloat, IO and lock diagnostics |
| `c6cacaa` | docs: storage layouts design (revisions 1-7), user guide, monitoring, release notes |
| `718a260` | refactor!: remove every automatic foreign-key index (model-wide, owner decision) |
| `daa815a` | bench: E12 core results (99/126 runs), synthetic events, payload codec size report, review docs |
| `d40f361` | test: retry schedule pinned, hang bounds, shutdown/timeouts/hosted loops |
| `b85be36` | refactor!: cleanups from the library review (Polly, Demystifier, MassTransit abstractions, sample app deleted, ...) |
| `1f1cb0a` | bench!: drop cross-library ratios, gate both sides, dry-run every benchmark in CI |
| `5e58875` | docs: E12 core results, payload formats, withdrawn benchmark claims |
| `30c4dc8` | refactor(inbox)!: uuid message id + integer consumer id key, prepared pooled insert |
| `30b07c7` | feat: native MessagePack resolver and zstd dictionary payload encoding |
| `0b9e52c` | refactor!: grouped interface changes (retry policy, publish result, notifier, options, writers, API) |
| `1d242bd`, `6a71060`, `5660a0b` | merges of the inbox, formats and docs worktree branches |
| `82953f4` | fix!: address the final review (EF NOTIFY, Batch prepared again, stable generic ConsumerId, Error logging, gauge cap test, Array first in enum, CI image pins) |

## Decisions Made
- **SingleTable stays the default layout.** E12: Split saves 22.1% WAL/msg at profile M vs the pre-fixed 25% bar (1,699 vs 2,180 B against L1-UF).
- **DeleteState not recommended:** 10.6% less WAL than S-U vs 15% bar. **fillfactor 50 rejected:** 2-5% WAL, heap doubled. **L1-T (forced TOAST) rejected:** 1.6x WAL, 3x claim p99.
- **No automatic FK indexes anywhere** (`AddOutboxConventions` removes `ForeignKeyIndexConvention` model-wide; derived/BYO contexts too). Reviewer's "scope it to the outbox entity" fix was reverted on owner request.
- **E12 stopped early** at 99/126 runs (owner: no new finding expected). WAL is repeatable to +-0.5% between reps.
- **Retry semantics B:** N RetryIntervals = N attempts (today's behaviour), documented. Policy moved into the dispatcher (`OutboxDispatcher.RetryAfter`); store binds the given delay; `null` = dead-letter; `MaxRetries` renamed `MaxAttempts`.
- **Publishers return `OutboxPublishResult`** (`OutboxPublishStatus` Published=0/Failed/Rejected/Unavailable/Outage/Interrupted/NotSent/UnknownType + Error + RetryAfter hint); exception taxonomy deleted.
- **`IOutboxNotifier.WaitAsync`** + opt-in `NpgsqlOutboxNotifier` / `AddOutboxListenNotify` (LISTEN/NOTIFY, reconnect backoff, poll fallback). `OutboxOptions.NotifyChannel` makes writers NOTIFY in-transaction; EF provider and interceptor take `notifyChannel` by constructor.
- **Writers:** `Compatibility` renamed `Batch`; Batch writer pooled (`NpgsqlBatchWriteBuffer`, one SQL text, pooled parameters, fresh batch commands per commit, prepared); **Array is the default** (owner decision regardless of benchmark); enum order Array=0, Batch=1, Copy=2.
- **Realistic workload:** 1-5 events per business commit (typically 3-5); 100 only in rare cases. Typical events are small (under ~2 KB); 5-10 KB is the large tail.
- **Payload formats supported:** MemoryPack, MessagePack, MemoryPack + Zstd3 dictionary, MessagePack native resolvers + Zstd3 dictionary, MessagePack standard + Zstd3 dictionary. Zstd lives in `integrations/Princz.Outbox.Zstd` (ZstdSharp.Port 0.8.8, managed); dictionary chosen by the zstd frame's dictionary id from a registry. Native resolvers are .NET-only, little-endian-only.
- **Package split later**, after interfaces settle.
- **All 104 review items accepted** (list in `docs/reviews/2026-11-10-review-do-items.md`).
- **Retention for MarkProcessed in production = partition drops**, so per-row retention cost does not apply to the partitioned design.
- Kept by owner rule: Split layout, partitioning, OutboxCompletion modes, Lanes (opt-in), store NpgsqlCommandPool, `integrations/Princz.Outbox.CommandPool`, NativePrepareStore, 2 KiB error cap.

## Key Learnings
- **TOAST threshold decides the Split win, not the layout:** rows under ~2,032 B stay inline, so a MarkProcessed update rewrites the payload (Split saves 32-36% at 1-4 KiB JSON). Out-of-line TOAST values are not rewritten by an update (Split ~0% at 64 KiB).
- **Delete-on-complete single table (L1-D) writes the least WAL** at every realistic size (1,406 B/msg at M vs 2,252 L1-U, 1,518 S-DS), smallest tables, cleanest p99.
- **No HOT updates in any arm:** every update changes a column used in a partial-index predicate.
- **Split's churn table is ~12 MB vs 146 MB** heap for the single table at M, but indexes are 50% larger (two PKs) and autovacuum runs on two tables.
- **E12 caveats:** pg_walinspect breakdown failed (58P01, WAL segments recycled by 30 s checkpoints); retention barely ran inside the ~80 s cell (MarkProcessed arms exclude the retention delete); 10 msgs per commit vs realistic 1-5; p99 values dominated by checkpoint noise.
- **Payload sizes (60/30/10 mix of 0.3/1.8/7 KB JSON events, 2,000 msgs):** JSON 1,347 B mean (31% above 2 KB), MessagePack 804, MemoryPack 975, MessagePack native + Zstd3 488-497, MessagePack + trained Zstd3 dictionary 247-269 (0% above 2 KB). LZ4/Snappy do nothing on small events. MessagePack beats MemoryPack on size (fixed-width ints/Guids/decimals).
- **MessagePack native resolvers:** Guid 38 -> 18 B, decimal larger (8 -> 18 B for money values), DateTime ~1 B smaller, no DateTimeOffset native resolver.
- **`UnsafeUnmanagedStructFormatter<T>` needs `T : unmanaged`:** an event with strings can never use it; it only applies per field type (Guid, decimal, DateTimeOffset).
- **A prepared `NpgsqlBatchCommand` cannot move to another physical connection** (`26000 _auto0 does not exist`); pool the parameters, build fresh batch commands per commit, then prepare.
- **Lanes "24-30% faster" claim was a measurement artifact** (unequal invocation counts); withdrawn from docs.
- **The PC slept overnight mid-E12;** the harness resumed; keep-awake holds only while the session is active.

## Solutions & Fixes
- Lanes store drops all idle lanes and calls `NpgsqlConnection.ClearPool` when one lane breaks (`092a924`, E10 recovery 6.07 s -> 2.05 s).
- Review fixes via workflow: tests-first stage, cleanups stage, then grouped interface changes in the main worktree in parallel with inbox, formats and docs in sibling worktrees (`../Outbox-review-*`), merge agent, one combined test run, reviewer agent, fix agent.
- Owner asked to run tests less: each stage builds and runs targeted tests, full suite once at the end in both layouts.

## Files Modified (main ones)
- `Princz.Outbox/Outbox/Storage/*`: storage seam, OutboxLayoutSql, IOutboxRetention, OutboxPartitioning, OutboxSchema, OutboxSchemaCheck (Split fresh-index/FK check), dead-letter gauge cap.
- `Princz.Outbox/Outbox/BackgroundService/OutboxDispatcher.cs`: `RetryAfter`, `Classify` on `OutboxPublishResult`, Error logging.
- `Princz.Outbox/Outbox/BackgroundService/NpgsqlOutboxNotifier.cs` (new), `IOutboxNotifier.WaitAsync`.
- `Princz.Outbox/Outbox/UnitOfWork/Npgsql/Pooling/NpgsqlBatchWriteBuffer.cs` (new), `NpgsqlOutboxUnitOfWork.cs`, `OutboxWriterMode.cs`.
- `Princz.Outbox/Outbox/Database/OutboxModelConventions.cs`: model-wide FK index convention removal.
- `Princz.Outbox/Inbox/*`: uuid message id, `InboxConsumerId` (FNV-1a of a stable name; generic consumers hashed without assembly parts), prepared pooled insert, abstract `ConsumeMessage`.
- `integrations/Princz.Outbox.MessagePack/*`: Standard/Native resolver option; `integrations/Princz.Outbox.Zstd/` (new).
- `benchmarks/Experiments/e12-split-layout/*`, `results-core/` (runs.csv, relations.csv, io.csv, environment.json).
- `benchmarks/Experiments/Shared/SyntheticOrderEvent.cs`: `OrderStatusChanged`, `OrderPlaced`, `SyntheticOrders.Mixed` (60/30/10).
- `benchmarks/Outbox.PayloadCodecs/`: size report (`results/sizes.md`, `sizes.csv`); BDN timing suites built but never run.
- `docs/reviews/2026-11-09-full-library-review.md`, `2026-11-10-library-review-verification.md`, `2026-11-10-review-do-items.md`, `2026-11-09-outbox-articles-review.md`.
- `docs/design/2026-11-09-storage-layouts.md` (REVISIONS 1-7 + FK follow-up), `docs/storage-layouts.md`, `docs/performance/experiments-2026-11-10-e12.md`, `docs/performance/release-notes.md`, README.
- `.github/workflows/tests.yml`: Split matrix leg, `--blame-hang`, concurrency, pinned images.

## Setup & Config
- E12 container `outbox-e12-pg` (127.0.0.1:55434, checkpoint_timeout 30s, max_wal_size 4GB, track_io_timing on): **stopped**, kept.
- Shared benchmark Postgres `outbox-comparisons-pg` 127.0.0.1:55432; diagnostics image `outbox-diagnostics-pg` 127.0.0.1:55433.
- Commit identity per command: `git -c user.name="Tamas Princz" -c user.email="tamas.princz3@gmail.com" commit`; no AI trailers.
- New pinned packages in `Directory.Packages.props`: MessagePack.Experimental 3.1.12, Snappier 1.3.1, K4os.Compression.LZ4 1.3.8, NativeCompressions.LZ4/Zstandard 1.2.0, ZstdSharp.Port 0.8.8, SharpCompress 0.50.7.

## Pending Tasks / Next Steps
1. **Owner decisions still open:** default completion mode (DeleteMessage vs MarkProcessed); keep Split as opt-in for 1-4 KiB or remove it (YAGNI); remove DeleteState (failed its bar).
2. **E12 follow-up (optional):** realistic payloads (synthetic mix in the chosen binary formats) with partitioned arms L1-U-P / S-U-P, 3-minute window so partition drops land inside; 2 reps. Owner currently thinks no new finding would come from E12.
3. **Codec timing benchmark** (`benchmarks/Outbox.PayloadCodecs`, BDN suites built, never run): serialize/compress/decompress/deserialize times; needed to pick the default binary format ("whatever performs best").
4. **Writer benchmark** at 1, 3, 5, 20, 100 messages per commit (docs guidance only; Array is the default).
5. **Package split** (core, Postgres, EF Core, RabbitMQ, MassTransit, codecs, Testing) now that interfaces settled.
6. **Unbuildable projects:** `integrations/Princz.Outbox.CommandPool`, `benchmarks/Outbox.DispatchComparison`, `benchmarks/Outbox.StreamingComparison` (retired lease contract). Deleting needs owner approval.
7. **Allocation test** is Release-only now: run it in Release to confirm the dispatch allocation figure.
8. Backlog from the research adoption review: E11 lease vs held claim, long-transaction run, E5 rerun, remote/quorum runs, inbox dedup key.

## Errors & Workarounds
- PC slept mid-E12; Docker restarted; run resumed; keep-awake requested (only lasts while the session is active).
- `pg_walinspect` 58P01 in every cell: WAL range recycled before read; total WAL from LSN diff still valid.
- First implementation workflow killed on interruption; second workflow regrouped stages and finished the interrupted agent's uncommitted retry edits.
- Codec research dropped EasyCompressor/SharpCompress as redundant; SharpCompress LZMA/BZip2 kept on record in the size report.
- Agents reported Batch-writer prepare impossible; reviewer showed the per-commit fresh-command path keeps preparation; fixed in `82953f4`.

## Key Exchanges
- Owner: "Remove all Foreign Key indexes" -> model-wide removal, tests flipped (`718a260`).
- Owner: "Core arms only (~3h)", later "Finish E12 we wont get any new finding" -> stopped at 99/126.
- Owner corrected payload assumptions twice: binary is compressible (MessagePack LZ4, MemoryPack Brotli), and most events are short.
- Owner answered review decisions: 1 B, 2 yes, 3 yes, 4 yes, 6 interfaces first; "All 104 accepted"; "use array as default"; pool the Batch writer and rename it.
- Owner: "Group interface changes together", "Start parallel worktrees", run tests less.
- Owner: "Push and clean up" -> pushed `82953f4`, removed the three review worktrees and branches.

## Custom Notes
None.

---

## Quick Resume Context
Work is on `C:\Users\tamas\source\repos\Outbox-alloc`, branch `perf/dispatch-allocations`, pushed at `82953f4`; the tree is clean except untracked benchmark output. Everything from the full library review, the owner's interface decisions and the five payload formats is implemented and green (709/710, both layouts). Next: owner picks the default completion mode and whether Split/DeleteState stay, then run the codec timing benchmark to choose the default binary format, then the package split.

---

## Raw Session Log
The full transcript (including tool output) is at
`C:\Users\tamas\.claude\projects\C--Users-tamas-source-repos-Outbox\94edff88-4f7c-4688-87e7-53ff7f210a93.jsonl`.
Condensed user messages since the previous log, in order:
"How long until tests finish?" / "Commit and push work that is ready and tested" / "Yes, when green" / "Remove all Foreign Key indexes; Show detailed benchmark results" / "Core arms only (~3h)" / full library review upload + receiving-code-review, csharp-expert, csharp-refactoring, ponytail-audit / "1 B, 2 yes, 3 yes, 4 yes, 5 which one?, 6 first fix interfaces then do it; List 104 items" / "What if we pool Npgsql batch as well...? rename it; How does array writer send everything at once for 2 tables? All 104 accepted" / "Realistic message count is about 3-5 max" / "But use array as default" / "What is E12 testing?" / "Results so far?" / "Show other metrics" / "Status?" / "Can you make a decision based on results so far?" / "Realistic payloads I saw were about 5-10KB; compression; binary format default" / "Also delete will be used with partitioning...; Binary is not incompressible (MessagePack, MemoryPack links)" / "Build a synthetic one and show me" / "Most events are shorter than that" / "Consider native MessagePack resolvers, struct formatter, other compressions (EasyCompressor, NativeCompressions, SharpCompress); measure serialization, compression time and sizes" / "Finish E12 we wont get any new finding from that" / "We would have to make message a struct for Struct resolver to work no?" / "Status?" / "Support options: MemoryPack, MessagePack, MemoryPack Zstd3 dict, MessagePack native + Zstd3 dict, MessagePack standard + Zstd3 dict. Then stop benchmark and proceed to fixes" / "How long approximately?" / "Why so long?" / "Group more changes together so we dont run tests so much; Start parallel worktrees; Group interface changes together" / "Status?" x2 / "Push and clean up" / this compress request.
