# Experiment E12 core results (2026-11-10)

Status (2026-12-02): the `results-core/` files cited below are git-ignored since `505160d` and are not in the repository. The fillfactor verdict was revisited on 2026-11-12 with a per-record breakdown ([experiments-2026-11-12-pr10.md](experiments-2026-11-12-pr10.md)).

E12 (`benchmarks/Experiments/e12-split-layout`, rules fixed before the data in its README and design §7) compares the
`SingleTable` and `Split` layouts and their completion modes. This is the core subset of the standard profile: 42 cells,
3 interleaved reps, 60 s window. The owner stopped it after **99 of 126 runs** (rep 3 ran only for the first 15 cells, so
most Split cells have 2 runs). Raw data: `results-core/runs.csv`, `relations.csv`, `io.csv`, `environment.json`.

Setup: PostgreSQL 17.11 in Docker (`outbox-e12-pg`, design settings, no mismatches), Ryzen 9 9900X, .NET 10.0.10, Npgsql
10.0.3, git `718a260` plus 18 dirty files. Array writer, Pooled dispatch, batch 100, ConcurrentBatches 1 unless stated,
open-loop producer at 2,000 msg/s (500 msg/s at 64 KiB) in commits of 10 messages. Payload M is 80% 500 B, 18% 4 KB and
2% 64 KB of JSON; 256 B, 1 KiB and 64 KiB are random bytes.

Arms: `L1-U` / `L1-D` SingleTable with MarkProcessed / DeleteMessage, `L1-UF` L1-U with fillfactor 50, `L1-T`
L1-U with `toast_tuple_target = 128` and content `STORAGE EXTERNAL`, `S-U` / `S-D` / `S-DS` Split with MarkProcessed /
DeleteMessage / DeleteState.

Every run passed rule 1: no lost, foreign or pending messages, no unexplained duplicates, no moved-row failures.

## WAL per message (bytes, median [min-max])

| arm | 256 B | 1 KiB | 4 KiB JSON | 64 KiB | M |
|---|---:|---:|---:|---:|---:|
| L1-U | 1,157 [1,140-1,158] | 2,719 [2,702-2,730] | 3,290 [3,284-3,297] | 71,643 [71,420-71,985] | 2,252 [2,247-2,266] |
| L1-UF | 1,102 [1,091-1,104] | 2,588 [2,557-2,618] | 3,214 [3,150-3,250] | 71,462 [71,450-71,488] | 2,180 [2,164-2,201] |
| L1-D | 662 [661-663] | 1,452 [1,452-1,453] | 1,744 [1,742-1,745] | 76,480 [73,363-84,684] | 1,406 [1,405-1,408] |
| S-U | 992 [992-992] | 1,766 [1,766-1,766] | 2,043 [2,036-2,049] | 71,105 [71,047-71,162] | 1,699 [1,698-1,700] |
| S-D | 895 [894-896] | 1,687 [1,687-1,687] | 1,970 [1,969-1,970] | 72,969 [72,870-73,068] | 1,630 [1,627-1,633] |
| S-DS | 810 [809-810] | 1,585 [1,585-1,585] | 1,857 [1,857-1,858] | 70,920 [70,907-70,934] | 1,518 [1,517-1,518] |
| L1-T | | | 5,237 [5,234-5,239] | | |

## Latency, drain and size (medians)

Claim p99 is the fresh `ReadBatchAsync`; e2e p99 is commit to publish and is bounded below by the Windows
`Task.Delay(1)` pacer (~15.6 ms), so only large differences count. Size is heap + TOAST + indexes after the drain.

| arm | payload | claim p99 ms | e2e p99 ms | drain msg/s | size end MB | heap MB |
|---|---|---:|---:|---:|---:|---:|
| L1-U | 256 B | 0.64 | 2.2 | 44,216 | 85 | 70 |
| L1-UF | 256 B | 0.63 | 2.3 | 47,104 | 142 | 125 |
| L1-D | 256 B | 0.64 | 2.4 | 46,943 | 36 | 27 |
| S-U | 256 B | 0.70 | 10.1 | 44,804 | 96 | 71 |
| S-D | 256 B | 0.78 | 27.4 | 32,180 | 47 | 33 |
| S-DS | 256 B | 0.84 | 21.0 | 49,113 | 80 | 63 |
| L1-U | 1 KiB | 0.89 | 26.7 | 39,704 | 262 | 246 |
| L1-UF | 1 KiB | 0.72 | 2.2 | 41,963 | 510 | 494 |
| L1-D | 1 KiB | 0.70 | 2.1 | 49,158 | 132 | 123 |
| S-U | 1 KiB | 0.76 | 2.2 | 39,411 | 248 | 223 |
| S-D | 1 KiB | 0.80 | 2.5 | 23,485 | 163 | 148 |
| S-DS | 1 KiB | 0.77 | 2.4 | 46,130 | 232 | 214 |
| L1-U | 4 KiB JSON | 1.08 | 2.7 | 30,460 | 379 | 363 |
| L1-UF | 4 KiB JSON | 2.38 | 122.3 | 29,877 | 751 | 735 |
| L1-D | 4 KiB JSON | 1.07 | 2.6 | 34,385 | 200 | 192 |
| S-U | 4 KiB JSON | 1.88 | 70.5 | 25,624 | 282 | 258 |
| S-D | 4 KiB JSON | 1.83 | 49.7 | 26,776 | 194 | 179 |
| S-DS | 4 KiB JSON | 1.24 | 3.4 | 28,147 | 266 | 250 |
| L1-T | 4 KiB JSON | 3.08 | 194.0 | 16,573 | 1,018 | 18 |
| L1-U | 64 KiB | 41.77 | 1,261.9 | 6,035 | 3,758 | 6 |
| L1-UF | 64 KiB | 16.11 | 229.4 | 6,043 | 4,072 | 11 |
| L1-D | 64 KiB | 52.82 | 1,436.8 | 4,101 | 2,478 | 2 |
| S-U | 64 KiB | 23.34 | 570.1 | 5,816 | 4,073 | 9 |
| S-D | 64 KiB | 15.44 | 5,950.9 | 2,575 | 3,907 | 3 |
| S-DS | 64 KiB | 2.64 | 4.1 | 6,039 | 4,068 | 6 |
| L1-U | M | 1.43 | 26.4 | 26,727 | 224 | 149 |
| L1-UF | M | 1.56 | 23.0 | 27,776 | 343 | 268 |
| L1-D | M | 1.17 | 9.8 | 32,510 | 124 | 77 |
| S-U | M | 1.20 | 9.7 | 33,328 | 224 | 141 |
| S-D | M | 1.23 | 2.8 | 26,669 | 138 | 82 |
| S-DS | M | 1.28 | 13.1 | 22,261 | 208 | 133 |

At 64 KiB the producer fell behind its rate in some SingleTable runs (`producer_behind_end` up to 9,771), so those
latencies include queueing.

## Profile M with failures and more concurrent batches

| arm | cb | failures | WAL B/msg | claim p99 ms | drain msg/s |
|---|---:|---:|---:|---:|---:|
| L1-U | 1 | 5% | 2,299 [2,298-2,300] | 1.07 | 24,835 |
| S-U | 1 | 5% | 1,714 [1,713-1,715] | 1.54 | 26,957 |
| L1-U | 4 | 0% | 2,260 [2,249-2,271] | 1.07 | 81,157 |
| S-U | 4 | 0% | 1,700 [1,698-1,703] | 1.13 | 99,570 |
| S-DS | 4 | 0% | 1,517 [1,516-1,518] | 1.11 | 92,874 |
| L1-U | 8 | 0% | 2,258 [2,248-2,269] | 1.11 | 129,234 |
| S-U | 8 | 0% | 1,703 [1,697-1,708] | 1.44 | 124,129 |
| S-DS | 8 | 0% | 1,518 [1,517-1,519] | 1.25 | 124,895 |
| L1-U | 8 | 5% | 2,271 [2,262-2,281] | 1.05 | 102,300 |
| S-U | 8 | 5% | 1,715 [1,710-1,719] | 1.38 | 86,241 |
| S-DS | 8 | 5% | 1,528 [1,526-1,530] | 1.61 | 131,558 |

## Verdicts

- **SingleTable stays the default.** Rule 2 fails on its first clause: at profile M, S-U writes 1,699 B/msg against
  2,180 for L1-UF, about 22% less where 25% is required. The other clauses pass (drain 1.2x, claim p99 0.77x, size no
  larger, 256 B WAL 10% better).
- **Per size (rule 3, MarkProcessed):** Split saves 32-36% against the better SingleTable arm at 1 KiB and 4 KiB JSON
  (ratio 0.68 and 0.64: Split recommended), 10% at 256 B (0.90: SingleTable) and ~0% at 64 KiB (0.995: SingleTable,
  the TOASTed payload is written once either way). At M (0.78) it is "either".
- **DeleteMessage stays the cheapest** wherever history is not needed: L1-D writes 38-47% less than L1-U below 64 KiB.
- **DeleteState is not recommended over MarkProcessed:** S-DS saves 10.6% at M against S-U, where 15% is required.
- **fillfactor 50 is not worth documenting:** L1-UF saves 2-5% WAL (10% required) and roughly doubles the heap.
  (Noted 2026-12-02: this holds at this run's 30-second checkpoints. With checkpoints 5 minutes apart, fillfactor 70
  wrote 19.5% less WAL at 1 KiB for a heap 1.23x as large in one repetition, and is documented as an opt-in option for
  rows of that size; see [experiments-2026-11-12-pr10.md](experiments-2026-11-12-pr10.md).)
- **L1-T is rejected:** at 4 KiB JSON it writes 59% more WAL than L1-U, drains at 0.54x and ends 2.7x larger.

## Caveats

- **No WAL breakdown.** `pg_walinspect` was missing in the cell databases (SQLSTATE 58P01), so `wal_records.csv` is empty
  and the FPI and per-record columns are zero. Totals come from the LSN range and are unaffected.
- **Retention barely ran.** With 60 s processed retention, a 30 s purge period and a 60 s window, each run purged about
  twice, so steady-state cleanup and bloat are under-sampled.
- **10 messages per commit**, where a realistic producer commits 1-5; per-commit overhead is amortised more than in
  production, which favours neither layout specifically but lowers every absolute.
- 2-3 runs per cell, localhost, one host.

## Payload sizes

From `benchmarks/Outbox.PayloadCodecs/results/sizes.md`. Stored bytes of 2,000 distinct messages per set, mean (share of System.Text.Json). Zstd level 3 uses a dictionary
trained on 1,000 other messages (4.7-113 KB). Mix is 60% Small, 30% Medium, 10% Large. Only sizes were measured;
encode and decode timings were not.

| Format | Small | Medium | Large | Mix |
|---|---:|---:|---:|---:|
| System.Text.Json (reference) | 268 (100%) | 2,067 (100%) | 5,650 (100%) | 1,347 (100%) |
| MemoryPack | 122 (46%) | 1,526 (74%) | 4,435 (78%) | 975 (72%) |
| MessagePack standard | 134 (50%) | 1,216 (59%) | 3,576 (63%) | 804 (60%) |
| MessagePack native resolvers | 94 (35%) | 1,234 (60%) | 3,696 (65%) | 797 (59%) |
| MemoryPack + Zstd3 dictionary | 68 (26%) | 381 (18%) | 1,023 (18%) | 264 (20%) |
| MessagePack native + Zstd3 dictionary | 69 (26%) | 350 (17%) | 953 (17%) | 247 (18%) |
| MessagePack standard + Zstd3 dictionary | 75 (28%) | 377 (18%) | 1,051 (19%) | 269 (20%) |

With a dictionary no message of any set exceeds PostgreSQL's 2,032-byte TOAST threshold; uncompressed JSON exceeds it
for 31% of Mix, and the MessagePack and MemoryPack formats for 10%. Without a dictionary, compression does nothing for
Small messages (Zstd3 on MessagePack native: 103 B against 94 uncompressed) and roughly doubles the stored size of Mix
compared with the dictionary (497 B against 247).
