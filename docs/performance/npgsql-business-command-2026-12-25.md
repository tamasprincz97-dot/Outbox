# One business statement sent with the outbox insert, 2026-12-25

`NpgsqlArrayOutboxUnitOfWork.CommitAsync(command, expectedRows, ct)` needs two round trips where a statement on
`unit.Connection` followed by `CommitAsync(ct)` needs three. It was faster in every round of every case and allocates about
2 KB more per commit.

## How it was measured

[Experiment e26](../../benchmarks/Experiments/e26-ef-unit/Program.cs), PostgreSQL 17.11 in a local container limited to two CPUs,
.NET 10, Workstation GC, one connection. Each commit runs one prepared `UPDATE` of one row and stores events of 2 KB JSON. Six
rounds with alternating order; each value is the median over the rounds of the p50 of 300 commits, after 300 commits to warm up.
"+1 ms" adds 0.5 ms in each direction. The host is a shared WSL2 machine, so by the [benchmark rules](benchmark-rules.md) times are
leads. Round trips and allocated bytes are counts.

The rule was set before the run: two round trips instead of three, and a lower p50 in at least 5 of 6 rounds in all four cases.

## Result

| Events | Network | Three round trips | Two round trips | Difference per round, median (range) | Faster in |
|---:|---|---:|---:|---:|---:|
| 1 | loopback | 1.65 ms | 1.48 ms | -0.18 ms (-0.29 to -0.15) | 6 of 6 |
| 5 | loopback | 1.76 ms | 1.56 ms | -0.20 ms (-0.22 to -0.15) | 6 of 6 |
| 1 | +1 ms | 5.47 ms | 4.00 ms | -1.47 ms (-1.49 to -1.46) | 6 of 6 |
| 5 | +1 ms | 5.57 ms | 4.06 ms | -1.50 ms (-1.53 to -1.49) | 6 of 6 |

The rule is met. A commit allocates 5.1 KB instead of 3.1 KB, because the batch, its insert command and the seven parameters are
built for each commit. They are not pooled.

The run has one saver on one connection. It does not show the effect on the highest event rate, or with many savers.

## Raw data

[Loopback](data/npgsql-business-command-2026-12-25/loopback.jsonl) · [+1 ms](data/npgsql-business-command-2026-12-25/plus1ms.jsonl).
`npgsql` has three round trips and `npgsql-one` two.
