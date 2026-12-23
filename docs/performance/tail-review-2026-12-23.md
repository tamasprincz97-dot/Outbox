# Which queue missed 100 ms? A second look at the disk runs, 2026-12-23

[Follow-up: implementation and measured results for ideas 23–26](pilots-2026-12-23.md).

This is an offline follow-up to the [ideas at 31d6e705](https://github.com/tamasprincz97-dot/Outbox/blob/31d6e7057087bd48a974d9400466d38f7dad3a4b/docs/performance/performance-ideas-2026-12-22.md).
The new evidence is a different analysis of [the December 7 disk session, §5](quiet-session-wsl-2026-12-07.md),
**not new trials**. No change to a default, the registered screens or the plan for C then B. Leave A parked.

## Which changes are worth pursuing?

1. **Keep the two clocks.** Four producers with the longer queue passed the original screen five times.
   Only once did the scheduled-to-handler p99 also fit 100 ms. Do not prescribe a deeper queue without a
   separate limit on wait before the producer commits.
2. **For four producers, measure lost service across all workers.** The great majority of late events were
   already late when a worker started their transaction. A sampler restricted to transactions over 50 ms
   can miss the interval that created the queue.
3. **For eight producers, look at the consumer before raising publish parallelism.** When callbacks were
   late, hundreds of earlier deliveries were usually already inside the process awaiting handler entry.
   This suggests a narrower experiment than increasing group size: change only the SQL sent for an existing group.

## What the archive says

All four arms offered 3,000/s for 60 s on disk, RabbitMQ classic, 8 KiB JSON, Npgsql, five events per
producer transaction, four dispatcher batches, eight inbox workers, groups up to four, prefetch 256.
One business insert per delivered message. Five rounds per arm, 3,600,000 offers and 3,550,170 admissions.

| Producers / queue in groups | Dropped events (sum) | Original passes | Wait for worker | Commit → handler | Scheduled → handler | Scheduled → ack | No drops and p99 ≤100 ms, handler / ack from schedule |
|---|---:|---:|---:|---:|---:|---:|---:|
| 4 / 256 | 18,760 | 1/5 | 660.3 | 55.8 | 701.8 | 710.2 | 1/5 · 1/5 |
| 4 / 2,048 | 0 | 5/5 | 347.1 | 53.6 | 375.1 | 381.6 | 1/5 · 1/5 |
| 8 / 256 | 28,995 | 1/5 | 608.7 | 534.3 | 915.3 | 928.5 | 1/5 · 1/5 |
| 16 / 256 | 2,075 | 3/5 | 10.1 | 74.2 | 92.1 | 101.4 | 3/5 · 2/5 |

Times are medians of five whole-run p99s (ms) among admitted events, including drain. Calculate each
interval on the same message, **never add percentiles**. The original `sustainableScreen` also checks both
half-window commit cohorts, rates, backlog slopes and drops. The last column is two descriptive checks, not
that screen or today's `durableScreen`. Ack means local submission, not broker confirmation. With 16 producers
round 3 had no drops, 92.1 ms to handler and 101.4 ms to ack. A handler target really does differ from settlement.

### Four producers: where was the budget gone?

With queue 2,048, 57,505 of 900,000 admitted events reached the handler over 100 ms after schedule.
Of those, 54,235 (94.3%) were already late **before their own unit of work opened**. None was late at actual offer.
Only 330 (0.57%) had an own transaction longer than 50 ms. With queue 256 the corresponding counts are
106,885 and 715 of 108,416 late admissions, plus 18,760 drops outside that cohort. These are event counts,
not independent transactions. One stalled transaction can delay many later, fast transactions. This does not
rule out WAL stalls or prove that scheduling, disk or GC caused them.

### Eight producers: where were earlier deliveries?

Of 130,371 events that took over 100 ms from commit return to handler, 124,440 (95.5%) had not even reached
the RabbitMQ delivery callback by then. But **before callback does not mean slow publishing**. At each such
message's commit time + 100 ms, count the other messages in three half-open intervals:

- pending: callback → individual handler entry, including decoding, queue, claim and earlier writes in its group;
- executing: entry → group commit observed by the application, including waiting for siblings;
- acknowledging: commit observed → ack submission recorded.

| Eight producers, round | Late callbacks | Median pending / executing / acknowledging | Deadlines with ≥192 pending | Of 60,000 regular samples with ≥192 pending |
|---|---:|---|---:|---:|
| 1 | 16,546 | 224 / 32 / 0 | 16,526 | 5,573 |
| 2 | 3,362 | 224 / 31 / 0 | 3,352 | 1,463 |
| 3 | 53,392 | 224 / 32 / 0 | 51,037 | 21,745 |
| 4 | 0 | — | 0 | 0 |
| 5 | 51,140 | 224 / 32 / 0 | 49,110 | 21,144 |

At least 192 pending (75% of prefetch) at **120,025 / 124,440** late-callback deadlines (96.5%), versus
**49,925 / 300,000** regular samples (16.6%). In the two four-producer arms, zero of 600,000 regular samples.
With 16 producers, 27,804 / 28,364 late deadlines and 9,028 / 300,000 regular samples. Round 4 with 16 had
102 high samples but no late callback: a brief full queue is not itself a failure.

These are local observations, **not broker credit**. `224 + 32` is consistent with prefetch 256 and eight
workers of four. The component medians are independent summaries. Even assigning 32 pending rows to workers
and one to decoding cannot explain 224 as active work. A shared database pause could stall both ends.
The threshold is exploratory, not a production alarm. Deadlines are message-weighted (five siblings often
share a timestamp), including drain; regular samples are time-weighted at 0.5, 1.5, …, 59,999.5 ms, excluding
drain. Their contrast is descriptive, not an effect size or a significance test. Rounds 3 and 5 dominate the
counts. This is one WSL disk session with workstation GC, not evidence that eight is intrinsically worse than 16.

## Revised experiments, in order of information gained

### 23. Separate consumer SQL from group size (refines 4, 11, 22)

**First diagnostic if this workload matters.** Hold eight producers, eight workers, cap four, no linger,
prefetch 256 and the rest of the disk profile fixed. On `31d6e705` compare only `--inbox-business-mode per-message`
and `per-group` for Npgsql. The latter already exists. A full group goes from four sequential
business statements to one set insert, keeping the library claim and the same transaction. This is neither
A's four-producer group-size question nor a reason to bypass the library with custom claim SQL.

**Avoid a false win.** In [the handler loop](https://github.com/tamasprincz97-dot/Outbox/blob/31d6e7057087bd48a974d9400466d38f7dad3a4b/benchmarks/Outbox.EndToEnd/Program.cs#L678-L700),
`per-message` enters row 4 after awaiting three writes; `per-group` marks all entries before awaiting the one
insert. A lower entry p99 alone can reflect moving that timestamp. Compare scheduled → business commit,
scheduled → settlement, drops, group histogram and time above 192 pending. Add a worker **dequeue** timestamp
before claiming, identical in both paths, to separate waiting for a worker from waiting for SQL. Keep per-row
entry as reported; do not silently change the target. Verify every business ID and marker, including replay,
and test rollback on a failing row before recommending grouping. Only applies to set-equivalent inserts.

**Proposed triage, not a new adoption gate:** four balanced diagnostic pairs (AB/BA/BA/AB), 60 s each, same
GC and disk setup. Require a reproduced backlog (≥1 s above threshold in at least two controls); otherwise
inconclusive. Require a reproduced backlog in each ordering. Follow up only if the grouped side has lower median
scheduled-to-business p99 and less high-pending time in each ordering across all pairs, without more total
drops or worse median settlement p99 in either ordering. Keep all pairs. If only
entry improves, stop. If both stall together, inspect the shared DB and runtime before raising prefetch or
publish concurrency. This comparison does not establish a default or a 0.2 ms disk gain.

### 24. Account for missing completions, not only long transactions (refines 2, 18)

The offered load is 600 producer groups/s. Four workers have **6.67 ms per group per worker** at full
utilization, including gaps outside the measured transaction. Even sustained 8 ms service with no outliers
supplies only 500 groups/s. Looking only at PostgreSQL transactions older than 50 ms would see none.

* First, reconstruct intervals by distinct `producerOperationId`, not event count. Sweep actual offers,
  starts and commit returns. Plot queued groups, active worker slots, starts and completions in 100 ms bins;
  split queue growth from drain. Do not invent actual times for dropped offers missing from the archive.
* If all slots stay occupied while the queue grows, correlate **all** active producer waits with those bins.
  Keep age >50 ms as a breakdown. In the proposed `pg_locks` join count each PID once, use granted relation
  locks in the measured database, keep unclassified samples and exclude the sampler. A producer may not
  have acquired its business-table lock yet. Report actual sampling gaps; missing samples are not idle time.
* If slots are empty while work waits, instrument worker handoff and disposal, ThreadPool delay and overlapping
  GC pauses. `InsertStartedAt` precedes opening the unit; pool checkout is inside that interval, not queue wait.
  Aggregate pause time per run cannot identify the affected requests. Compare trace-on/off overhead separately.

### 25. Bound catch-up, not admissions (new hypothesis)

A long producer queue can turn a temporary disk slowdown into a downstream burst. Before adding a limiter,
check whether excess committed events over rolling 100 ms precede sustained high pending periods, compared
with quiet intervals at the same producer count. If pending rises first, or no faster-than-offered drain
occurs, drop this explanation. Do not infer the order from the table above.

Only if the ordering repeats, try a harness-only cap on **starting overdue groups**, e.g. 750 groups/s
(25% recovery headroom) with a small burst allowance. Keep arrivals open-loop, queue bound and dropped-offer
accounting unchanged. Never sleep while holding a transaction or connection. The trade is explicit: a debt of
600 groups needs at least four seconds to drain at 150 surplus groups/s. Reject if scheduled-to-settlement
p99, drops or recovery time worsen, even if post-commit p99 looks better. Not a library retry policy.

### 26. Return one purge result per batch, not one per marker (refines 14)

Keep the proposed inclusive timestamp cursor local to a single pass. In a second data-modifying CTE use
`DELETE ... USING picked ... RETURNING i.processed_on_utc`, then
`SELECT count(*), max(processed_on_utc) FROM deleted`. Advance only from **deleted** rows. Preserve the materialized ordered pick, cutoff and
`FOR UPDATE SKIP LOCKED`; use a typed `timestamptz` lower bound. Stop on zero (null max) or a short batch.
An equal maximum is not a stop condition: more than one batch can share it. No schema change.

At 900 full batches per pass this would return about 900 result rows rather than 900,000 timestamps
**versus the proposed cursor**, not versus today's count-only command. Aggregation and materialization cost
server CPU. E22 supplied the next timestamp from the fixture, not from a real driver result. Compare current,
per-row cursor and aggregate cursor on identically loaded tables. Measure buffers per delete, temp writes,
wire bytes and whole pass time with normal plans as well as forced index scans. Keep the aggregate only if
it improves pass time over the row cursor and preserves its flat buffer cost.

Test equal timestamps across three batches, an exact-cutoff survivor, a locked oldest row, concurrent cleaners,
late commit behind the cursor and cancellation between batches. Unlock and start a **new** pass: no eligible
rows may remain. Keep both layouts and the existing per-batch transaction boundary. Do not carry a cursor
across passes to skip work permanently.

### 27. Make outage recovery end at the consumer (refines 15)

E2 can empty the outbox into a still-full RabbitMQ queue. Mark the pre-outage, outage and new cohorts by
existing IDs. Report time until all admitted outage IDs have committed business writes, time until new
traffic again meets its latency budget, and maximum queue age at each stage. A single sentinel is insufficient:
workers can commit out of order. Treat undrained runs as censored, list missing IDs and count drops separately.
Compare recovery modes only with a no-outage consumer that already sustains the offered load. Retain the old
outbox drain metric for comparison. Reject a faster outbox drain that leaves consumer recovery slower.

## Skills worth using

Available locally; no installation required. Names are for finding the guides, not evidence for the numbers.

| Skill | Specific use |
|---|---|
| `database-performance-at-scale` + `akinshin-benchmarking` | Review queue accounting and coordinated omission; separate pilots, diagnostic comparisons and decision runs. |
| `rabbitmq-publishing` (repository) | Distinguish callback, consumer ack submission and publisher confirm; check flow control before touching parallelism. |
| `dotnet-db-performance` | Review set-based inserts, number of round trips and equivalent row/transaction semantics for 23. |
| `maoni-dotnet-memory-analysis` | Attribute GC pauses to affected intervals for 24; verify actual GC mode, not only the requested environment variable. |
| `rogov-postgresql-internals` + `lahdenmaki-index-design` | Review MVCC, dead index scans and whether 26 actually bounds the index range in a real plan. |
| `designing-distributed-system-tests` | Turn replay, partial failure, cancellation, stale cursors and out-of-order recovery into explicit invariants for 23, 26 and 27. |

## Evidence and reproduction

[20-run CSV](data/tail-2026-12-23/producer.csv) · [offline reader](../../benchmarks/Outbox.EndToEnd/analyze-producer-tail.py)
· [historical load generator](https://github.com/tamasprincz97-dot/Outbox/blob/7dd6ba2/benchmarks/Outbox.EndToEnd/ProducerLoad.cs)
· [callback and acknowledgement](https://github.com/tamasprincz97-dot/Outbox/blob/7dd6ba2/benchmarks/Outbox.EndToEnd/Broker.cs).
The raw JSON is in the host archive, not checked in. From the repository root:

```bash
python3 benchmarks/Outbox.EndToEnd/analyze-producer-tail.py \
  ~/.local/share/OutboxExperiments/quiet-20261207T033124Z/results/producer > /tmp/producer-tail.csv
diff -u docs/performance/data/tail-2026-12-23/producer.csv /tmp/producer-tail.csv
```

The reader checks the profile and admission counts, then verifies both historical p99s (nearest rank) within
two 100 ns ticks. `due` is scheduled time; `wait` starts at actual offer and ends at commit return minus
`producerTransactionMs`. Commit means the client's return, not a server flush timestamp. No receipt preceded
that return in these 20 files. `cross_*` partitions scheduled-to-handler misses by the first observed boundary
over 100 ms. `waitLate` and `lateOwnTxOver50` are overlapping diagnostics, not more misses. `open*` counts
all three intervals at late-callback deadlines relative to prefetch 256. Blank medians mean no such deadlines.
`highPendingSamples` counts milliseconds sampled with at least 192 pending. Recomputing these columns on a
new workload requires reviewing its timing boundaries and changing the reader's fixed profile checks.
