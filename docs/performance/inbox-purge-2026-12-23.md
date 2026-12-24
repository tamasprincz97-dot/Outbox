# An inbox purge that resumes where the last batch ended, 2026-12-23

**Verdict: adopted on 2026-12-24 by the owner's decision, although two of the rules below failed.** The change is correct and
keeps a pass at a constant time while dead entries collect, which is what it is for. On a freshly vacuumed table with half its
rows expired it was only 2.2% faster, and the rule asked for 5%. With 90% expired it was faster in 4 of 5 rounds, and the rule
asked for 5 of 5. The rules were not changed after the run.

`PurgeAsync` deletes expired inbox markers in batches of 1,000. Each batch starts at the beginning and walks over the
entries that earlier batches deleted, until a vacuum removes them. With the change each batch starts at the last deleted
`processed_on_utc`, as the outbox purge already does with the id.

## Rules, fixed before the runs

Written and committed (`5a2cfcfb`) before the first full-size run of
[E25](../../benchmarks/Experiments/e25-inbox-purge-aged/Program.cs). "Previous" is the old statement, "Store" is
`NpgsqlOutboxStore.PurgeAsync` with the change. Five rounds per scenario, the order alternates, and all arms start from
clones of one loaded database. The tolerances are a proposal: a pass runs every five minutes, so a small pass may cost a few
milliseconds more, but live claims may not.

| Question | Scenario | Keep the change only if |
|---|---|---|
| Is it correct? | Tests in both layouts, and the counts of every run | No expired marker survives the next pass, no retained marker is deleted |
| Does it help large passes? | `half`, `large` | Faster in 5 of 5 rounds, and the median is at least 5% lower, in both |
| Does it hold for equal and unordered times? | `ties` | The median is at most 5% higher |
| Does a pass stay constant without a vacuum? | `aged` | The last pass of Store takes at most 15% longer than its first |
| What does a small pass cost? | `small` | The median is at most 25% or 10 ms higher, whichever is more |
| Do live claims suffer? | `live` | The claim p50 is at most 10% and the p95 at most 25% above the higher of Previous and Control (medians over the rounds), and no claimed marker is missing |
| Does it write more WAL? | All | At most 5% more WAL per deleted row |

The claim percentiles cover only the claims that were due while the pass ran; the others measure an idle table. "Control" runs the
same code as Previous, so the two show the noise. If their p50 medians differ by more than 10%, the host disturbed the run:
repeat it instead of judging it. The p95 has the wider limit because it varies by about 9% between undisturbed rounds, the p50
by about 1%.

The rule for live claims was changed once, after trial runs with at most 700,000 rows and before any full-size run. It was "the
claim p99 at most 10% higher than with Previous" over all claims of the window. In a trial two arms with identical code
differed by 9.6% on that figure, so it could not decide. The p99 is still reported, and a slowdown of the p99 alone would not
fail the new rule.

Autovacuum is off for the inbox table in every scenario, because it would hit random arms. `aged` analyzes the table between
the passes, as production does, which leaves the dead entries in place. `seqScans` counts the sequential scans of
the table. The previous statement uses them in `large`, where 90% of the rows are expired, so `large` compares
against a sequential scan and not against a walk over dead index entries. WAL is the WAL of the purge statement alone.

If a rule on correctness, large passes or live claims fails, the change is not adopted. If only the small pass or the WAL
rule fails, the owner decides. The host is a shared WSL2 machine, so by the [benchmark rules](benchmark-rules.md) times are
leads; counts, buffers and WAL are results.

## Results

One session of [E25](../../benchmarks/Experiments/e25-inbox-purge-aged/run.sh) at `5a2cfcfb`, SingleTable layout, medians of
five rounds in ms. [All 100 rows](data/inbox-purge-2026-12-23/single.jsonl). The inbox table and the statement are the same in
the Split layout, so it was not timed.

| Scenario | Previous | Store | Change | Store faster | Rule |
|---|---:|---:|---:|---:|---|
| `half`, 500,000 of 1,000,000 expired | 1,211 | 1,184 | -2.2% | 4 of 5 | **Failed** |
| `large`, 900,000 of 1,000,000 expired | 2,374 | 2,128 | -10.4% | 4 of 5 | **Failed** (needs 5 of 5) |
| `ties`, 5,000 rows per time, random order | 4,497 | 1,582 | -64.8% | 5 of 5 | Passed |
| `small`, 10,000 expired | 27.1 | 29.8 | +2.7 ms | 0 of 5 | Passed |

In `large` the lost round is the first one, in which something disturbed the host: both arms took about twice as long
(4,540 and 6,135 ms). The other four rounds were 2,109 to 2,128 ms against 2,356 to 2,395 ms. The rule has no exception for
that, and `half` fails without it.

**Four passes of 300,000 rows without a vacuum in between (`aged`)**

| Pass | Dead rows before it | Previous | Store | Change | Buffers per row, Previous / Store |
|---:|---:|---:|---:|---:|---:|
| 1 | 0 | 702 | 712 | +1.5% | 3.45 / 4.03 |
| 2 | 300,000 | 774 | 723 | -6.6% | 4.27 / 4.04 |
| 3 | 600,000 | 857 | 725 | -15.4% | 5.10 / 4.05 |
| 4 | 900,000 | 955 | 727 | -23.9% | 5.92 / 4.05 |

From pass 2 on, Store was faster in every round. Its last pass took 2.0% longer than its first (limit 15%), that of Previous
36.2% longer. The first pass of both arms also reads a cold cache.

**Claims that were due while the pass ran (`live`), ms**

| Arm | Pass | p50 | p95 | p99 | max |
|---|---:|---:|---:|---:|---:|
| None | | 1.31 | 1.58 | 2.67 | 5.91 |
| Previous | 1,595 | 1.56 | 3.17 | 4.33 | 6.95 |
| Control (same code as Previous) | 1,618 | 1.56 | 3.18 | 4.35 | 6.20 |
| Store | 1,558 | 1.57 | 3.29 | 4.61 | 8.03 |

Passed: p50 and p95 are within their limits, and no claimed marker was missing. The p99 of Store was 6% above Control. The host
disturbed the first two rounds, which the medians absorb: in round 1 the p50 of all purge arms was above 4 ms, in round 2
that of Control and Store was about 27 ms.

**WAL.** 1.2 to 1.3% less per deleted row on the first pass of a table in time order, the same on later passes, 2.8% more in
`ties`. The limit was 5%. No statement wrote temporary blocks.

**Correctness.** Every run deleted the expected rows and kept the rest. The full suite passed in both
layouts (1,792 tests each). The new tests in `RetentionTests` cover equal times
across batches, a row that commits behind the position, a locked row, two purges at once and a canceled batch, in both
layouts. A stress run of the statement on PostgreSQL 13 to 18, with three cleaners, inserts, updates and vacuums at once,
lost no row, deleted none twice and removed none that should stay.

## What the numbers say

- **The gain grows with the dead entries, not with the size of a pass.** A pass right after a vacuum has little to
  skip, and Store reads 0.3 to 1.0 more buffers per row there, probably to return the deleted times (not isolated). After
  300,000 dead rows it is ahead.
- `half` and `large` start on a vacuumed table, so the two rules that failed measure the case in which the change helps
  least. That was a weakness of the rules and is no reason to change them after the run.
- [Idea 14](https://github.com/tamasprincz97-dot/Outbox/blob/31d6e7057087bd48a974d9400466d38f7dad3a4b/docs/performance/performance-ideas-2026-12-22.md#14-the-inbox-purge-at-the-target-rate),
  written before this work, asked only that a later pass takes at most 15% longer than the first. `aged` meets that limit,
  on a smaller table and with four passes of 300 batches instead of three of 500.
- The previous statement scans the whole table in `large` and `ties`, because the planner expects to find 1,000 expired rows
  sooner that way. The ordered statement used the index in every run.

## Not measured

A quiet host, a second session, a table of production size, purges next to autovacuum, and the end-to-end latency of a
consumer. One case is known in which the new statement is slower for a whole pass: a prepared statement whose plan was
cached on a tiny analyzed table that then grew to 100,000 expired rows without another `ANALYZE` (1.2 to 1.9 s against
0.33 to 0.36 s).
