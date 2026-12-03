# Session data, 2026-12-03

This folder holds the raw results behind PR #27's later commits, copied from the session's scratch space so you can read them remotely. None of it is built or tested.

| File | What |
|---|---|
| [faster-variant-table.md](faster-variant-table.md) | **The benchmark table**: 103 measured choices, whether the faster variant shipped, and why not. There is a summary table first, then full details per row. |
| [faster-variant-table.json](faster-variant-table.json) | The same rows as JSON, with every field. |
| [research/](research/) | Nine topic reports behind README "Performance tuning": envelope 4-8 KB, compression, completion, wakeup (poll, NOTIFY, WAL), No Reset On Close, ClaimWithSave, async commit, CommitWithInsert, parallelism. |
| [research/mtenv/](research/mtenv/) | The MassTransit envelope measuring program (`mtenv.csproj.txt` is renamed so no build picks it up) and its output samples. |
| [raw/session-summary-2026-12-03.md](raw/session-summary-2026-12-03.md) | Branch state, recommendations and open tasks at the end of the session. |
| [raw/readme-tuning.md](raw/readme-tuning.md) | The README tuning section as it was first written. |
| [raw/results-review.md](raw/results-review.md), [raw/sessions-review.md](raw/sessions-review.md), [raw/report.md](raw/report.md), [raw/smoke.md](raw/smoke.md) | Review notes and the sample smoke-test report. |
| [raw/bdn/](raw/bdn/) | BenchmarkDotNet reports (N09, N26, N27, P03, P04) from the noisy cloud VM. |
| [raw/csv/](raw/csv/) | Raw harness CSV and JSON output (P02, P03 and P04 sequences, GC collect vs no-collect, smoke runs, batch sizes). |
| [raw/table-rows-partial.json](raw/table-rows-partial.json), [raw/audit-partial.json.gz](raw/audit-partial.json.gz) | Partial and intermediate workflow output that the final table was built from. |

The cloud VM is shared and noisy, so its numbers show that a harness works; they do not decide a benchmark gate.
