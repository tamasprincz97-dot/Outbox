# What PR #10 leaves unmeasured (2026-11-12)

The items of [the 2026-11-11 plan](../superpowers/plans/2026-11-11-overtake-remaining-lanes.md) were measured and
decided on 2026-11-12. This is the list of what those measurements did not cover, with what each would take. The
results are in [experiments-2026-11-12-pr10.md](experiments-2026-11-12-pr10.md) (one quiet host) and
[decision-gates-2026-11-12.md](decision-gates-2026-11-12.md) (five CI runs on a shared runner).

Decided: B1, E1 and A1 are kept; C1 (`OutboxOptions.BatchPublish`) and C2 (`OutboxOptions.ClaimWithSave`) are options,
off by default; A2 (`OutboxSchema.ChurnFillFactorSql`) stays an opt-in statement.

Nothing here blocks the merge. An entry matters when its condition applies to a deployment, or before a number is
published.

## By item

### B1: the dispatcher's in-flight window (kept, the default path)

| Not measured | Why it matters | How to measure |
|---|---|---|
| The fixed window (`ea2feda`) on a quiet host. The quiet-host lanes ran on `a65bb8d`, before the fix | The quiet-host numbers for the process lane and end to end are from code that could crash. CI measured the fixed window five times, on a shared runner | Ten interleaved rounds of the comparison lanes, as in the quiet-host document, on the current head |
| Allocation when publishes complete later, with a real broker. The BenchmarkDotNet session shows 1.5x the base's (20 KB to 30 KB per batch of 100); two quiet-host rounds end to end did not | No check covered it, and the micro-benchmark's publisher (`Task.Yield`) is not a broker | Allocation per batch of `PrinczDispatcher-p64` against the base commit over ten rounds (`Outbox.Comparisons --broker`) |
| Whether the gain holds in every round on a quiet machine. On the shared runner the process lane was ahead of the base in 10, 8, 8, 9 and 8 rounds of ten | The gate's "ahead in every round" was met once in five CI runs; the median gain was 7% to 35% each time | The same rounds on a dedicated runner (`BENCHMARK_RUNNER`, `BENCHMARK_HOST_CLASS`) |
| How often a broker stall charges retries, against `main`. A stall gives `PublishParallelism` duplicates, or twice that when retries are charged. Two local runs each: `main` 16 and 32, this branch 32 and 32 | If the window reaches the charged case more often, a stall costs more duplicates and retries than before | The stall comparison of the `Decision gates` workflow (label `benchmark-experiments`), which now runs E3 on the base commit and on this build. It has not run on GitHub yet |

### C1: batch publish (`OutboxOptions.BatchPublish`, off by default)

| Not measured | Why it matters | How to measure |
|---|---|---|
| Duplicates after a broker stall on the batch path, against the per-message path of the same build. Run #6 measured the batch path alone (32 at parallelism 16, up to 128 at 64) | The option's documented cost is that one closed channel interrupts up to `PublishParallelism` messages. A stall is the other case | The same stall comparison: its third arm is E3 with `--batch-publish` |
| A broker on another machine. Every run had RabbitMQ on the same host | The path saves client work per message; a network round trip may hide or enlarge that | `Outbox.Comparisons --broker` and `--publishers` against a remote broker, rows `-p16-batch`, `-p64-batch` against `-p16`, `-p64` |
| Anything since it became an option, beyond one smoke run of the four end-to-end rows and gate run #10 | The rows were renamed and the control changed from a wrapper to the option | Covered by the next comparison run; `PrinczDispatcher-p16-batch` and `-p64-batch` are in `run-ci.sh`'s broker lane |

### C2: save and next claim in one round trip (`OutboxOptions.ClaimWithSave`, off by default)

| Not measured | Why it matters | How to measure |
|---|---|---|
| A database round trip of 1 ms or more. Measured: 1.09x with one lane at 0.66 ms (quiet host), 1% to 5% at 0.76 ms (CI) | It saves one round trip per batch, so this is where it should pay. The arithmetic says about 1.5 ms for the gate's 10% | `Outbox.Tuning --stage chain` with `tc netem` or `delay_proxy.py --delay-ms` at 0.5 and 1.0 each way, or against a database on another host |
| `Outbox.Tuning --stage chain` since the control changed from the `UnchainedStore` wrapper to the option. The harness builds; the stage was not run | The arms now differ by `ClaimWithSave` alone. `OutboxChainedReadTests` covers the behaviour, not the rate | One run of the stage |

### E1: inbox duplicate returns before its rollback (kept)

| Not measured | Why it matters | How to measure |
|---|---|---|
| A burst of duplicates against the connection pool. The rollback runs in the background and holds its connection as long as before | The caller returns sooner, so it can ask for the next connection sooner than the pool frees one. `InboxDuplicateRollbackTests` covers a pool of four functionally, not under load | The inbox lane with many concurrent duplicate deliveries and a small `Maximum Pool Size`, counting waits for a connection |
| The first-delivery cost in isolation. The lane shows 326 B more on the first delivery after a duplicate, read as the duplicate's background task | Read from the lane's code, not isolated by a run | A lane variant that measures first deliveries without duplicates before them |

### A2: fillfactor on the churn table (opt-in)

| Not measured | Why it matters | How to measure |
|---|---|---|
| More than one repetition of the 660 s runs with five-minute checkpoints (fillfactor 70: 19.5% less WAL, heap 1.23x; 50: 27% less, 1.70x) | That row is the nearest to a real deployment and the only one where fillfactor pays; it is a lead | E12 with `PG_CHECKPOINT_TIMEOUT=5min`, 660 s windows, three repetitions or more per arm |
| Payloads of 4 KiB and more, profile M and fillfactor 60 at long checkpoints, the Split layout (`S-UF`) | The recommendation ("70 for rows near 1 KiB") rests on one size | The same E12 arms at those payloads and layouts |
| `wal_compression`, a shorter `autovacuum_naptime`, PostgreSQL 18 (data checksums on by default add full-page images) | Vacuum's page images are what take the saving back, and each of these changes them | E12 on a server with the setting changed |

### D1 and the read lane

| Not measured | Why it matters | How to measure |
|---|---|---|
| Whether a larger Npgsql read buffer steadies the 8 KB read cells. They allocate 7 KB to 40 KB per read on one commit, because Npgsql allocates per payload read that waits for the socket | The comparison workflow's allocation gate can only warn on those cells now | `Outbox.Comparisons --storage` for the `Princz` row with `Read Buffer Size` raised in the connection string, 20 samples, allocation spread per cell |

## Across the items

- **No dedicated or bare-metal runner.** Every CI verdict is from two shared vCPUs that also ran PostgreSQL and RabbitMQ. `host.sh tune` and `restore`, CPU pinning and the `perf stat` instruction counts were never exercised.
- **No database or broker on another machine**, except for a delay added to PostgreSQL's replies.
- **No lane has ten rounds on the settings of `benchmarks/postgresql.conf`.** The quiet-host lanes ran on a default-settings database with checkpoints forced by WAL volume.
- **The comparison rows whose code did not change moved between the builds** on the quiet host (`EricksonLopez` 1.2x faster, `Wolverine-store` 1.3x slower in the PR build). Why was not investigated.
- **The stall comparison job has not run on GitHub.** Its script has unit tests, and E3 ran locally on `main` and on this branch's default path (two repetitions each); `--batch-publish` and the workflow step itself are untested, because GitHub stopped starting jobs for this repository on 2026-11-12 at about 12:34 UTC (every job failed within seconds, before a runner was assigned).
- **The layout allocation test** (`OutboxLayoutCrossTests.SteadyStateReadAndSave_AllocatesTheSameInBothLayouts`) failed once in CI on timing (13% where 3% is allowed) and passed on the re-run. How often it fails, and whether more paired rounds steady it, is not measured.

## Not measurements, still open

- The plan's own questions: whether `DeleteMessage` may be the headline completion row, and an in-process figure for the README.
- To do, not started: removing the three time-limit sources a batch creates and the type-id string per message ([handover-2026-11-12.md](../handover-2026-11-12.md)). Both will need their measurement: allocation per batch in the process lane and per message in the publisher lane, against the base commit.
