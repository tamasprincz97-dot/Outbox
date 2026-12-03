## Facts

Scope: completion modes `OutboxCompletion.MarkProcessed / DeleteMessage / DeleteInline`. All paths are relative to /home/user/Outbox. No repository file was edited.

### 0. The flip is already half done in the working tree (uncommitted)
- HEAD (`4b4924b`) still has DeleteMessage as default. `git status` shows 13 modified, uncommitted files. They already switch the default to `MarkProcessed`:
  - `Princz.Outbox.Persistence.Npgsql/Outbox/Storage/NpgsqlOutboxStore.cs:123` (`_completion = OutboxCompletion.MarkProcessed`), plus the doc at `:97-100`.
  - `.../Storage/NpgsqlOutboxCommands.cs:92` (ctor default).
  - `.../BackgroundService/NpgsqlOutboxServiceCollectionExtensions.cs:120-121` (`CompletionMarker ?? MarkProcessed`) and the XML doc at `:98-107`.
  - `.../Storage/OutboxStorageLayout.cs:17-24` (enum docs, "Default since 0.1.1").
  - `Princz.Outbox/Outbox/Options/OutboxOptions.cs:144-148`.
  - Tests: `OutboxRegistrationCompatibilityTests.cs:44-100`, `RetentionTests.cs`, `TestDataFactory.cs:126-130`, `OutboxProcessorTests.cs:134`, `OutboxDispatchContractTests.cs:130`, `BringYourOwnDbContextTests.cs:112`, `InboxEndToEndTests.cs:74`, `OutboxDispatchDataSourceTests.cs:77`.
- NOT yet updated: README, docs, samples and benchmark docs (section "Default recommendation" lists them). Those still say "DeleteMessage, the default from 0.1.0".
- The enum values are unchanged (MarkProcessed 0, DeleteMessage 1, DeleteInline 2): `OutboxRegistrationCompatibilityTests.cs:98-100`. The `0` default of the C# enum therefore is MarkProcessed.
- Code-comment rationale in the working tree: "the library targets 4-8 KB messages, where its complete is about 1.5x faster than DeleteMessage's" (`NpgsqlOutboxServiceCollectionExtensions.cs:99-101`). That claim rests on the incompressible 8 KB case (see 1.2 and 1.7). Check it before it ships.

### 1. Measurements, by host and experiment
Hosts: (a) "Windows workstation" = Ryzen 9 9900X, Windows 11, Docker Desktop/WSL2, PG 17.11 (`experiments-2026-11-08.md:23-31`; E12 and `unmeasured-items` ran on it); (b) "quiet KVM" = 2 vCPU AMD EPYC 9645, Linux 6.12, PG 17.11 in Docker (`experiments-2026-11-12-pr10.md:9-13`). Linux is the deciding host (memory: owner decision D6 of 2026-12-02, production is mostly Linux). Server GC is not recorded for any run. The Windows runs use workstation concurrent GC (`experiments-2026-11-08.md:30`).

**1.1 Complete lane, time per batch of 100, quiet KVM, median [min-max] of 10 rounds** (`docs/performance/experiments-2026-11-12-pr10.md:53-61`; harness payload = random alphanumeric text, so incompressible, `benchmarks/Outbox.Comparisons/ComparisonHarness.cs:176-181`). SingleTable unless noted.

| ms per complete of 100 | 512 B | 8 KB |
|---|---|---|
| MarkProcessed (`Princz`) | 1.823 [1.742-2.096] | 1.765 [1.450-2.080] |
| DeleteMessage (`Princz-delete`) | 1.067 [0.886-1.538] | 2.635 [2.181-3.339] |
| Split + MarkProcessed (`Princz-split`) | 1.354 [1.243-1.689] | 1.517 [1.330-2.849] |
| Wolverine (for reference) | 1.222 [0.983-1.443] | 2.910 [2.636-4.032] |

- Batch 1 at 512 B: `Princz-delete` 0.522 ms, `Princz` (MarkProcessed) 0.621 ms.
- The ranges at 8 KB overlap (delete 2.181-3.339 vs MarkProcessed 1.450-2.080 only touches at 2.08-2.18). The write-up says "delete is 1.5x slower" (`:63`).
- The note at `:63-64`: "A delete has to remove the TOAST chunks; the update leaves them alone".
- At 512 B vs Wolverine: delete ahead in 7 of 10 rounds, which that write-up calls a tie (`:65-67`, `:69-70`). Rounds 1-3 ran while another session installed tools on the host (`:14-16`).
- Not measured on the quiet KVM: 1 KiB, 4 KiB, 128 KiB complete times.

**1.2 Same lane, Windows workstation, throughput and time per batch of 100** (`docs/performance/data/unmeasured-items-2026-11-27/lanes-cells.csv`, six runs r1-a, r1-b, r2-base, r2-base2, r2-head, r2-head2, medians per run, a lead on that host only; r1-a/r1-b have bimodal cells with spread ratios up to 15, flagged in the CSV):

| row | 512 B x 100 | 8192 B x 100 |
|---|---|---|
| Princz (MarkProcessed) | 66.9k to 73.3k msg/s (1.37-1.50 ms) | 13.1k (r1-a, 7.6 ms, outlier) and 71.7k to 75.1k msg/s (1.33-1.40 ms) |
| Princz-delete | 79.9k to 87.3k msg/s (1.15-1.25 ms) | 40.1k to 42.1k msg/s (2.38-2.49 ms) |
| Princz-deleteinline | 83.1k to 85.4k in 4 of 6 runs (1.17-1.20 ms); 28.5k and 32.8k in r1-a/r1-b | 71.3k to 74.1k msg/s (1.35-1.40 ms) in all 6 runs |
| Wolverine | 77.2k to 83.2k | 37.9k to 41.5k |

- Reading: at 8 KB (out of line) DeleteInline behaves like MarkProcessed (it marks those rows), and DeleteMessage is about 0.56x. At 512 B DeleteInline behaves like DeleteMessage in 4 of 6 runs.
- This is the first and only DeleteInline data: Windows, random text, lead only. docs/performance/options.md:147 and docs/guide.md:200 still say "has not been measured".
- The comparison with Wolverine is in `options.md:144` (MarkProcessed 0.82-0.95 of Wolverine's throughput in 6 of 6, delete 0.96-1.13, ahead in 5 of 6).

**1.3 WAL per message, E12, Windows workstation, PG 17.11 in Docker, 30 s checkpoints, open-loop 2,000 msg/s, commits of 10, 2-3 runs per cell, run stopped at 99 of 126** (`docs/performance/experiments-2026-11-10-e12.md:23-31`, medians). 256 B, 1 KiB and 64 KiB are random bytes (do not compress); 4 KiB JSON and M are JSON text (`benchmarks/Experiments/e12-split-layout/README.md:63`).

| WAL B/msg | 256 B | 1 KiB | 4 KiB JSON | 64 KiB | M (80% 500 B, 18% 4 KB, 2% 64 KB) |
|---|---:|---:|---:|---:|---:|
| SingleTable MarkProcessed (L1-U) | 1,157 | 2,719 | 3,290 | 71,643 | 2,252 |
| SingleTable DeleteMessage (L1-D) | 662 | 1,452 | 1,744 | 76,480 [73,363-84,684] | 1,406 |
| Split MarkProcessed (S-U) | 992 | 1,766 | 2,043 | 71,105 | 1,699 |
| Split DeleteMessage (S-D) | 895 | 1,687 | 1,970 | 72,969 | 1,630 |

- Delete writes 38-47% less than L1-U at 256 B-4 KiB and M, and about 7% more at 64 KiB (`options.md:143`).
- Not measured: 512 B, 8 KB, 128 KiB WAL per message in E12 (E12 sizes are 256 B, 1 KiB, 4 KiB JSON, 64 KiB, M).

**1.4 Drain throughput, table size, claim p99, E12** (`experiments-2026-11-10-e12.md:44-79`, Windows, medians; e2e p99 is bounded below by a 15.6 ms Windows pacer, so only large differences count):

| arm | payload | drain msg/s | size end MB (heap+TOAST+indexes) | heap MB | claim p99 ms |
|---|---|---:|---:|---:|---:|
| L1-U | 256 B | 44,216 | 85 | 70 | 0.64 |
| L1-D | 256 B | 46,943 | 36 | 27 | 0.64 |
| L1-U | 1 KiB | 39,704 | 262 | 246 | 0.89 |
| L1-D | 1 KiB | 49,158 | 132 | 123 | 0.70 |
| L1-U | 4 KiB JSON | 30,460 | 379 | 363 | 1.08 |
| L1-D | 4 KiB JSON | 34,385 | 200 | 192 | 1.07 |
| S-U | 4 KiB JSON | 25,624 | 282 | 258 | 1.88 |
| S-D | 4 KiB JSON | 26,776 | 194 | 179 | 1.83 |
| L1-U | 64 KiB | 6,035 | 3,758 | 6 | 41.77 |
| L1-D | 64 KiB | 4,101 | 2,478 | 2 | 52.82 |
| L1-U | M | 26,727 | 224 | 149 | 1.43 |
| L1-D | M | 32,510 | 124 | 77 | 1.17 |

- "size end" is after the drain, with only about two purges per run (retention 60 s, purge 30 s, 60 s window): "Retention barely ran" (`:119-122`), so steady-state cleanup and bloat are under-sampled.
- At 64 KiB the producer fell behind in some SingleTable runs, so those latencies include queueing (`:83-84`).
- Split + DeleteMessage drain is lower than L1-D at 256 B (32,180 vs 46,943) and 1 KiB (23,485 vs 49,158) in this run; 2-3 runs only.

**1.5 Dead tuples, cleanup cost, E4 (delete vs update + cleanup)** (`docs/performance/experiments-2026-11-08.md:110-131`; Windows; harness prototype store, not the library; rate 1,000 msg/s, 45 s window; retention 0; cleanup every 10 s; 3 processes per arm; 8 KiB payload incompressible, in TOAST):

| metric (median) | 512 B update | 512 B delete | 8 KiB update | 8 KiB delete |
|---|---:|---:|---:|---:|
| WAL B/msg sustained | 1,714 | 1,116 | 10,945 | 10,493 |
| WAL B/msg drain | 1,981 | 1,054 | 10,518 | 10,521 |
| Drain msg/s | 12,509 | 15,172 | 5,409 | 4,738 |
| p99 ms | 10.4 | 9.6 | 733 [11.5-2,639] | 31.7 |
| n_dead_tup max | 48,109 | 25,061 | 61,490 | 34,208 |
| Cleanup total ms | 225 | 28 | 1,356 | 27 |

- At 8 KiB the update arm's cleanup cycles took 224-841 ms, and the producer stalled up to 2.8 s in 2 of 3 runs (`:126`). With retention 0, which is far shorter than the library default of 7 days (`OutboxOptions.cs:150`), so cleanup cost at 7 days of history is not measured.
- Verdict then: opt-in when retention is 0, because the 8 KiB drain was about 12% slower with partly overlapping ranges (`:129`). It was later made the default anyway (decision 2026-12-02, `measurement-plan-2026-12-02.md:155-157`, "without this run"), which the working tree now reverses.

**1.6 Autovacuum / dead tuples by completion mode: effectively not measured.**
- E5 (`experiments-2026-11-08.md:133-143`): the full run produced no data; the smoke run saw no autovacuum. Inconclusive.
- A three-arm E5 run (A10) and `--completion mark|delete|inline` runs are planned (`measurement-plan-2026-12-02.md:99`, `benchmarks/remaining-runs.sh:237-249`, `benchmarks/Experiments/e5-autovacuum/README.md:98-99`). No results.
- The shipped churn-table autovacuum settings (scale factor 0, threshold 1,000, cost delay 0, `vacuum_truncate` off) are in `docs/storage-layouts.md` ("Physical schema" section), `OutboxSchema.ChurnStorageParameters`.

**1.7 What happens at 1-8 KB for compressible JSON (the owner's real case: a MassTransit JSON envelope)**
- PostgreSQL stores a value inline until the row passes about 2 KB, tries pglz first, then moves it out of line (TOAST) (`experiments-2026-11-11-e14.md:11-15`).
- E9 part C (`experiments-2026-11-08.md:273-310`, Windows): JSON of 2,756 B is stored as 1,296 B inline (pglz about 40%); "4 KiB JSON (1,324 pglz inline)"; 16 KiB JSON (4,212 TOASTed).
- E14 (`experiments-2026-11-11-e14.md`, Windows, 3 rounds, MarkProcessed only, "was not rerun" after the package split):
  - JSON 3,072 B raw stored as 1,790 B inline: write WAL 2,063 B/msg, dispatch (completion) WAL 3,555 B/msg.
  - JSON 16,384 B raw stored as 7,975 B (TOAST): dispatch WAL 421 B/msg.
  - Reading: for inline payloads a MarkProcessed update rewrites the whole row including the payload; for TOASTed payloads the update leaves the chunks alone.
- Consequence: the 1.5x-slower-delete result at 8 KB (1.1, 1.2) comes from incompressible text. For JSON, a 4 KB envelope stays inline (E12's 4 KiB JSON: delete wins WAL 47%, drain 1.13x, size 0.53x). An 8 KB JSON envelope is probably stored near 3-4 KB, i.e. out of line, but 8 KB JSON was NOT measured in any completion experiment (E9's 16 KiB JSON is the nearest and it was measured for the single-vs-split layout, not for delete). The crossover for JSON is roughly 4-6 KB raw (E9/E14), so the owner's 4-8 KB range straddles it. This is an inference, label it as such.
- MassTransit envelope size: no benchmark in the repository uses a real envelope; `Princz.Outbox.Transport.MassTransit` exists, but I did not find a measured 4-8 KB envelope completion run. "not measured".

**1.8 DeleteInline implementation facts**
- Deletes a row whose `pg_column_size(content) <= 2,000` stored bytes, otherwise marks it processed (`OutboxStorageLayout.cs:25-29`; the read returns `pg_column_size(content)` as the tenth column, `:41-45`). The write path: `NpgsqlOutboxCommands.cs:63,95,166-171`; `NpgsqlOutboxStore.cs:182` rents a `bool[]` per batch for it.
- It approximates inline storage under default TOAST settings; compression, row width and custom TOAST settings affect the approximation (`options.md:151`). For layouts: both.
- Validation: `OutboxLayoutSql.Validate` `OutboxStorageLayout.cs:366-369`; statement choice `CompleteSql` `:358-363`.

**1.9 Other facts**
- Retention: `OutboxOptions.ProcessedRetentionDuration` default 7 days (`Princz.Outbox/Outbox/Options/OutboxOptions.cs:150`), `CleanupInterval` default 5 minutes (`:18`), `FailedRetentionDuration` 30 days (`:156`), `InboxRetentionDuration` 30 days (`:162`). Cleanup service is opt-in: `AddOutboxCleanupService()` (`Princz.Outbox/Outbox/BackgroundService/OutboxServiceCollectionExtensions.cs:74`); `AddOutboxPartitioning` registers it (README.md:224).
- DeleteMessage keeps no history: processed counts come from `outbox.messages_*` counters (docs/monitoring.md:16), `ProcessedRetentionDuration` deletes nothing, `messages_purged{kind=processed}` stays 0.
- Under Split, DeleteMessage deletes both tables (state, then records; no foreign keys) (`OutboxStorageLayout.cs:51-52`).
- Safety check is identical in every mode: every id must update/delete exactly one row, else `1/0` aborts the transaction before the COMMIT in the same batch (`OutboxStorageLayout.cs:138-146`, SQL at `:128-137`).
- Retries, dead letters, replay and inbox deduplication are the same in every mode (`options.md:145`).
- DeleteMessage takes `FOR UPDATE` on delete, conflicting only with FOR KEY SHARE; the outbox tables have no foreign keys (`OutboxStorageLayout.cs` comment above `Single`; `NpgsqlOutboxStore.cs:61`).

## README draft

### Completion mode: what happens to a published message

After a batch publishes, the dispatcher's save (one statement per batch, same commit, with a count check) either marks each message as processed or deletes it.

| `OutboxCompletion` | What the save does | Published history | Cleanup |
|---|---|---|---|
| `MarkProcessed` (default) | sets `processed_on_utc`; the row stays | yes, until `ProcessedRetentionDuration` (7 days) | cleanup service deletes rows older than the cutoff |
| `DeleteMessage` | deletes the message (both tables under Split) | none; read counts from the `outbox.messages_*` metrics | nothing to purge |
| `DeleteInline` | deletes rows whose stored payload is at most 2,000 bytes, marks larger ones | only for the larger rows | cleanup deletes the marked rows |

**Measured performance by payload size** (what exists; other cells are "not measured"):

| | 256-512 B | 1 KiB | 4 KiB JSON | 8 KB | 64 KiB | 128 KiB |
|---|---|---|---|---|---|---|
| Complete time, 100 per batch, quiet Linux KVM (pr10 A1, `experiments-2026-11-12-pr10.md:53-61`) | MarkProcessed 1.823 ms, DeleteMessage 1.067 ms (1.7x faster) | not measured | not measured | MarkProcessed 1.765 ms, DeleteMessage 2.635 ms (delete about 1.5x slower, incompressible text, ranges nearly touch) | not measured | not measured |
| Complete throughput, Windows, lead only (`lanes-cells.csv`) | delete 80-87k msg/s vs mark 67-73k | n/a | n/a | delete 40-42k vs mark 72-75k; DeleteInline 71-74k | n/a | n/a |
| WAL B/msg, E12 Windows (`experiments-2026-11-10-e12.md:33-41`) | 256 B: delete 662 vs mark 1,157 | delete 1,452 vs mark 2,719 | delete 1,744 vs mark 3,290 (-47%) | not measured | delete 76,480 vs mark 71,643 (+7%) | not measured |
| Drain msg/s, E12 Windows | 256 B: 46.9k vs 44.2k | 49.2k vs 39.7k | 34.4k vs 30.5k | not measured | 4.1k vs 6.0k (delete slower; producer behind in some runs) | not measured |
| Table size after drain, E12 | 36 vs 85 MB | 132 vs 262 MB | 200 vs 379 MB | not measured | 2,478 vs 3,758 MB | not measured |
| Dead tuples max / cleanup, E4 Windows, retention 0 | 25k vs 48k; cleanup 28 vs 225 ms | not measured | not measured | 34k vs 61k; cleanup 27 vs 1,356 ms; but drain 4.7k vs 5.4k msg/s | not measured | not measured |

Rows are delete vs mark, in that order unless labelled. Single-host, Windows rows are leads. SingleTable unless stated. Split numbers are in `docs/storage-layouts.md`.

**Where a 4-8 KB JSON message lands.** PostgreSQL compresses a value with pglz and keeps it in the row when the row stays under about 2 KB; otherwise it moves it to the TOAST table. JSON compresses to about 40-50%, so roughly 4 KB of JSON stays in the row and 8 KB is probably moved out of line. For rows kept in the row, `MarkProcessed` rewrites the whole row including the payload (E14: 3,555 B of WAL per message for 3 KB JSON), and `DeleteMessage` wins clearly (E12 4 KiB JSON: 47% less WAL, 1.13x drain). For rows out of line, a mark rewrites only the small row and a delete must also delete the TOAST chunks (8 KB incompressible: delete 1.5x slower). Completion time at 8 KB of JSON was not measured.

**Drawbacks.**
- `MarkProcessed`: every published message leaves a dead tuple when cleanup later deletes it, so there are more dead tuples, more WAL at small sizes, a bigger table, and a retention purge that walks the primary key. Cleanup at the 7-day default was not measured. It needs `AddOutboxCleanupService()` (or `AddOutboxPartitioning`) or the table grows without bound.
- `DeleteMessage`: no history or audit trail; `ProcessedRetentionDuration` does nothing; slower on payloads stored out of line (about 8 KB and above for compressible JSON is an inference, not measured).
- `DeleteInline`: only one Windows lead and no quiet-Linux, WAL, or dead-tuple measurement. The 2,000-byte threshold is an approximation of "stored inline" that depends on compression and TOAST settings.

**When to use.** Keep the default `MarkProcessed` when you want published history, audit, or debugging (`processed_on_utc`), or when messages are mostly 8 KB and above. Choose `DeleteMessage` when messages stay under about 4 KB stored, you need the least WAL and the smallest table, and you do not need history. Choose `DeleteInline` for a mixed size profile where small messages should disappear and large ones keep their history, after measuring on your data.

**Opt in** (`AddOutboxCompletion` is defined at `Princz.Outbox.Persistence.Npgsql/Outbox/BackgroundService/NpgsqlOutboxServiceCollectionExtensions.cs:111`; first call wins; call before or after `AddNpgsqlOutboxServices`/`AddOutboxServices<T>`):

```csharp
// default, no call needed:
services.AddOutboxCompletion(OutboxCompletion.MarkProcessed);   // keeps rows until ProcessedRetentionDuration
services.AddOutboxCompletion(OutboxCompletion.DeleteMessage);   // deletes at once, no history
services.AddOutboxCompletion(OutboxCompletion.DeleteInline);    // deletes <= 2,000 stored bytes, marks larger rows

// keeping history: bound it and run cleanup
services.Configure<OutboxOptions>(o => o.ProcessedRetentionDuration = TimeSpan.FromDays(1)); // default 7 days (OutboxOptions.cs:150)
services.AddOutboxCleanupService();                                                           // OutboxServiceCollectionExtensions.cs:74

// store built by hand (property NpgsqlOutboxStore.Completion, NpgsqlOutboxStore.cs:100)
var store = new NpgsqlPooledOutboxStore(source) { Completion = OutboxCompletion.DeleteMessage };
```
Config-driven example already in the repo: `samples/Orders.Worker/Program.cs:73-80` (`Worker:Completion` key).

## Default recommendation

**Flip to MarkProcessed (as the owner asked) but state in the docs that it is justified by retained history and by the 8 KB and above cases, not by speed at 4 KB.** Reasoning:
- Owner decision plus a safer failure mode: marking keeps the audit trail and makes no irreversible deletes; the working tree already implements it.
- The speed argument is mixed. For the owner's 4-8 KB JSON range the measured data point the opposite way below about 4 KB stored (E12 4 KiB JSON: delete -47% WAL, drain 1.13x, half the table; E4 at 512 B: cleanup 28 vs 225 ms) and the other way at 8 KB incompressible (pr10: mark 1.765 vs delete 2.635 ms). The honest verdict is "it depends on whether the payload is stored inline". MarkProcessed's cost is real WAL and dead tuples for inline payloads. Selecting it as default therefore trades 38-47% WAL at inline sizes for history.
- Worth deciding explicitly: DeleteInline would match the best of both modes (Windows lead: it tracks delete at 512 B and mark at 8 KB), but it has one lead and no WAL or Linux data. Do not make it the default before the A1 run (`docs/performance/measurement-plan-2026-12-02.md:147-200`, items 1-3 and the `benchmarks/Outbox.Gates/gates.py` O1 block).
- The existing docs promised the comparison harness rows keep their meaning: rows named `Princz`, `PrinczDispatcher-*` without `delete` pin MarkProcessed; with the flip those rows now measure the default. The `-delete` rows become opt-in arms. Gate semantics (O3-complete) must be re-pointed (see below).

**Missing measurements to close before claiming numbers** (all "not measured"): complete time and WAL per message of the three modes at 1 KiB, 4 KiB and 128 KiB on Linux; 8 KB JSON (compressible) completion; steady-state autovacuum and dead tuples at the 7-day retention with MarkProcessed; DeleteInline WAL. The plan A1 commands (`measurement-plan-2026-12-02.md:171-198`) cover 512 B/8 KiB; add JSON 4 KB and 8 KB and a 128 KiB cell.

**Where the default is stated or depended on (to update or verify for the flip).** "Code done" = already changed in the working tree, not committed.

Library code
- `Princz.Outbox.Persistence.Npgsql/Outbox/Storage/NpgsqlOutboxStore.cs:123` (field), `:97-100` (doc) - code done.
- `.../Storage/NpgsqlOutboxCommands.cs:92` (ctor default) - code done.
- `.../BackgroundService/NpgsqlOutboxServiceCollectionExtensions.cs:98-107` (doc), `:120-121` (`Completion(sp)`) - code done. Doc line `:99-101` repeats the 1.5x claim; reword to "incompressible 8 KB".
- `.../Storage/OutboxStorageLayout.cs:17-30` (enum docs) - done; `:358-363` `CompleteSql`, `:366` `Validate` need no change.
- `.../Storage/OutboxSchema.cs:72` still says "It does nothing for `DeleteMessage`, the default" - STALE, edit.
- `Princz.Outbox/Outbox/Options/OutboxOptions.cs:144-148` - done.
- `Princz.Outbox.Persistence.Npgsql/Outbox/Storage/NpgsqlOutboxReadBatch.cs` - mentions DeleteInline data only; no default dependency found (not changed).
- No separate EF Core default: the EF path takes the same registration (`Princz.Outbox.Persistence.EFCore/.../EFCoreOutboxServiceCollectionExtensions.cs:23`, `AddOutboxServices<T>`; the tests use `TestDataFactory.cs:126-130`).

Docs and README (all still say DeleteMessage is the default)
- `README.md:122` (state diagram: "deleted at once (DeleteMessage, the default)").
- `README.md:224` (retention is opt-in; "with `AddOutboxCompletion(MarkProcessed)` published rows are never deleted") needs rewording: now the default accumulates rows, so the cleanup service is required by default.
- `README.md:226` ("DeleteMessage, the default from 0.1.0 ... To keep them ... MarkProcessed").
- `docs/guide.md:184-200` (also `:200` "DeleteInline ... has not been measured yet").
- `docs/storage-layouts.md:23`, `:31`, `:43` (advice "SingleTable with DeleteMessage is cheapest"), `:68` (table "DeleteMessage (default)"), `:71` (paragraph), `:126` (partition_guard text under DeleteMessage).
- `docs/monitoring.md:16`, `:88`.
- `docs/performance/options.md:135-151` (whole "Completion mode" section: `:138`, `:142-147`, `:149` "its default is DeleteMessage too"), `:166`.
- `docs/performance/release-notes.md:241-271` ("Changed (default): DeleteMessage is the default" block; it needs a new entry stating the revert), also `:104-105`, `:119`, `:159-165`, `:181-183`, `:474`. The `0.1.1` entry already exists in the code comments; check which version string to use (enum doc says "Default since 0.1.1").
- `docs/performance/experiments-2026-11-08.md:10` (says delete is default "since `8477393`"), `:213`.
- `docs/performance/experiments-2026-11-11-e14.md:3` ("With `DeleteMessage`, the default since `8477393`").
- `docs/performance/measurement-plan-2026-12-02.md:155-157` ("Decided 2026-12-02 ... `DeleteMessage` is the default from 0.1.0"), `:147` heading; `docs/performance/changes-status-2026-12-02.md:25, :62, :65, :84`; `docs/performance/open-changes-2026-12-02.md`, `results-review-2026-12-02.md`, `not-measured-2026-11-12.md`, `remaining-ideas.md`, `sample-apps-2026-11-13.md`, `docs/handover-2026-12-02-continuation.md:40`: history documents; add a dated note rather than rewrite.
- `docs/design/2026-11-09-storage-layouts.md:10,42-52` design history only.

Samples
- `samples/Billing.Service/Program.cs:45` ("Completion: the default, DeleteMessage. No history") - it now silently becomes MarkProcessed; either add `AddOutboxCompletion(OutboxCompletion.DeleteMessage)` or change the comment; Billing's Split + partitioning relies on empty processed rows (`samples/README.md:38`).
- `samples/README.md:38`, `:88` ("`Default` ... registers no completion, so the library default, `DeleteMessage`, applies"), `:36`.
- `samples/Orders.Worker/Program.cs:73-80` (comment `:74` says DeleteMessage applies) and `samples/Orders.Worker/appsettings.json:6` (`"Completion": "MarkProcessed"` now redundant; keep it explicit or remove).
- `samples/smoke.sh` (reads `processed_on_utc`; works with the new default) and `benchmarks/Outbox.SampleApps/README.md:38` ("`PaymentCaptured` rows are deleted on completion (DeleteMessage), so that event has no `published` time") - that is the Billing.Service behaviour; will change with it.

Benchmarks, gates, harness (names and comments depend on the old default)
- `benchmarks/Outbox.Gates/gates.py:55-56, :86`, `benchmarks/Outbox.Gates/README.md:18-19, :26, :29`, `benchmarks/Outbox.Gates/test_gates.py:433`: gate O3-complete / O3-endtoend are defined to judge `Princz-delete`, "the default". After the flip the default row is `Princz` (MarkProcessed); re-point the required checks (or declare delete the opt-in arm).
- `benchmarks/Outbox.Comparisons/README.md:60`, `BrokerComparison.cs:29, :68, :93`, `ComparisonHarness.cs:253`, `OperationComparisons.cs:72, :115` (comments such as "pinned now that DeleteMessage is the default"); the pins `Completion = MarkProcessed` can stay as explicit pins.
- `benchmarks/Experiments/e3-parallelism/Program.cs:8`, `e2-broker-stall/Program.cs:3`, `e5-autovacuum/README.md:98-99`, `benchmarks/remaining-runs.sh:237-249`: these already default to `mark`.
- `Princz.Outbox.Benchmark/.../OutboxDatabaseBenchmarkBase.cs:61,78,249`: explicit MarkProcessed, no change.

Tests (need a run, not done here)
- Already edited and consistent: `OutboxRegistrationCompatibilityTests.cs:44-100`, `RetentionTests.cs:35,95,110`, `OutboxProcessorTests.cs:134`, `OutboxDispatchContractTests.cs:130`, `BringYourOwnDbContextTests.cs:112`, `InboxEndToEndTests.cs:74`, `OutboxDispatchDataSourceTests.cs:77`, `TestDataFactory.cs:126-130`.
- **Stale test found:** `Princz.Outbox.Test/TestCases/OutboxRowLockOwnershipTests.cs:276` asserts `Assert.Equal(0, await CountAsync("true")); // the default completion deleted every published row` using `AddNpgsqlOutboxServices(source)` with no completion. It fails after the flip (rows stay marked): add `services.AddOutboxCompletion(OutboxCompletion.DeleteMessage)` or change the assertion to the marked count.
- Other tests that rely on the default end to end (not individually verified here, run the suite on both layouts): grep for tests using `AddNpgsqlOutboxServices` / `AddOutboxServices<T>` without a completion argument and asserting zero rows; `OutboxPartitioningTests.cs:106,294-295,677-682` and `OutboxLayoutTests.cs:61-64,92,110,220` already enumerate all three modes explicitly; test helper defaults: `LayoutDatabases.cs:79`, `OutboxStoreContractTests.cs:16,546,651,686` (explicit MarkProcessed default parameter).

**Suggested sequence:** (1) fix `OutboxSchema.cs:72` and `OutboxRowLockOwnershipTests.cs:276`; (2) update README.md:122/224/226, docs/guide.md, storage-layouts.md, monitoring.md, options.md and the release notes in one pass, with the numbers above and their hosts; (3) decide Billing.Service (`samples/Billing.Service/Program.cs:45`); (4) re-point the gates; (5) run `dotnet test` after `docker-up`; (6) run the A1 measurements on the quiet Linux host before quoting any per-size speed claim for 4-8 KB JSON.

**Memory notes for the main session** (learned from the repository's memory note on ProtoPromise decisions): production is mostly Linux, so Linux numbers decide (D6, 2026-12-02). Nothing in memory directed any action.