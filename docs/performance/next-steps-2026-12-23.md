# Outbox performance: next experiments, 2026-12-23

**Start here.** This is the operator and implementation guide for
`feature/performance-improvements-2026-12-22`. The branch contains benchmark code, tests,
compact evidence and analysis. **It does not change library behavior or defaults.** The short
runs were on a shared WSL2 host. They tell us what to investigate, not what production can sustain.

**Integrated on `perf/producer-stages-2026-12-23`.** That branch merges the feature branch into
`perf/resume-2026-12-22` (`35f24c48`) and adds the producer diagnostics of §7. Where the two differ, this copy of the
guide describes the integrated branch: one checkout now has both sets of tools. Unlike the feature branch, it contains a
library change, the EF unit-of-work change of `31d6e705` (no automatic savepoint in `CommitAsync`).

## 1. Decisions and work order

| Priority | Who / where | Next action | Deliverable or stop condition |
|---|---|---|---|
| 0 | Owner | Define the latency clock, retention requirement and typical production transaction | 2026-12-24: the clock runs from the producer's commit to the handler, and the wait before the commit gets a separate limit, not set yet. Retention is not decided. Production is an own Linux server whose disk is still to be measured with `pg_test_fsync` |
| 1 | Developer, this branch | Check the evidence offline; run the Release smoke checks on disposable services | 4 timeline tests, 10 producer stage tests, 9 harness tests; no missing effects, duplicate business writes or false passes |
| 2 | Built and measured as E25 on the local branch `perf/inbox-purge-cursor` (`9438d9df`). Two of its rules failed, so the owner decides about adoption | Was: extend the **row cursor** to an aged, partly expired inbox with concurrent work | Correctness first, then pass time, buffer visits and impact on live traffic; see §6 |
| 3 | Operator, this branch | Repeat the grouped SQL pilot with 60 s offer windows | Eight reports per session. A second independent session is needed for a timing decision; see §5 |
| 4 | Operator, this branch | The instrumentation is built: `--producer-diagnostics 1`. Run `producer-stages.sh` for 60 s per run on a disk host | Attribute completion deficits, not just individual slow calls; see §7 |
| 5 | Developer, recovery fixture | Measure outage recovery through the last consumer commit | No success on faster outbox drain alone; see §8 |
| Separate queue | Operator, `perf/resume-2026-12-22` | Run C on a quiet host; the owner dropped B on 2026-12-24. Leave A parked | Pinned harness revision and its own decision rules; see §9 |

Do not overlap work on a measurement host. Pick **one** sequence at a time. If the owner wants the
previously registered measurements first, use §9 before starting §5 or §6. No run in this branch
replaces the existing dispatcher gate or changes its threshold.

### Questions to settle before the next decision run

1. **Decided 2026-12-24:** from the producer's commit to the handler; the wait before the commit gets a separate limit,
   not set yet. Does 100 ms begin at the scheduled offer, or after the producer sees commit return? End at handler
   entry, business commit, or settlement? Record **both** scheduled-to-business-commit and
   scheduled-to-settlement, even when the product target starts later. Give producer waiting its own
   budget if excluded. Never call a dropped offer a fast response.
2. How many producer transactions actually run concurrently? How many events and business rows per
   transaction? What sizes, payload formats, broker, disk, and shared PostgreSQL traffic are normal?
   **2026-12-24:** production is an own Linux server; its disk is still to be measured with `pg_test_fsync`.
3. **Retention not decided yet (2026-12-24).** How long do replay protection and processed messages
   have to survive? What outage length and recovery time must the system tolerate? Do not shorten
   deduplication retention to make cleanup faster.
4. Can a business operation safely be retried if the client loses the commit response? Until that
   is demonstrable, do not recommend `CommitWithInsert` as a general optimization.

### Evidence map

- [EF saves and inbox controls](ef-2026-12-22.md): 80 save measurements, 36 short EF inbox runs.
  The same records occur in the other performance branch. **Do not pool them as extra samples.**
- [Which queue missed 100 ms?](tail-review-2026-12-23.md): 20 old disk runs, including the two
  latency clocks and late-callback reconstruction. The larger queue passed 5/5 original screens but
  only 1/5 scheduled-to-handler p99 checks. The two clocks answer different questions.
- [New pilots](pilots-2026-12-23.md): 8 live SQL runs, 36 live purge passes and another analysis of
  the **same 20** archived runs. The [compact data](data/pilots-2026-12-23/) is enough to check
  the tables, not to reconstruct every timestamp. Full reports are not in Git.
- [Benchmark rules](benchmark-rules.md) govern any timing claim. Shared-host wins are leads.

## 2. Choose the correct checkout

| Revision | Purpose |
|---|---|
| `3777217` | Base for this work. Not the latest `main` on 2026-12-23. |
| `f117e8f` | EF pilots, inbox controls, grouped SQL, dequeue timestamps and replay/rollback checks |
| `84b3d23` | Tail reconstruction, queue and burst analysis, unit tests |
| `7cd3df9` | E24 purge experiment, pilot evidence and measured results |
| `bd20ce81` | `main` on 2026-12-23; already includes #62 EF measurements and #63 lock-wait work |
| `31d6e705` | Separate `perf/resume-2026-12-22` branch; extended EF runner, unit-of-work change, E20–E23, previous plan |
| `35f24c48` | Merge of `92968cfe` into `31d6e705` on `perf/producer-stages-2026-12-23` |

For this guide's local commands use Bash in the repository root, not the other performance checkout.
Use a new sibling worktree if your current checkout has unrelated changes. Do not reset a dirty tree.
The producer diagnostics of §7 exist only on `perf/producer-stages-2026-12-23`, a local branch until it is pushed. To
reproduce the archived pilots at their own revision, use `origin/feature/performance-improvements-2026-12-22` instead.

```bash
git fetch origin
git worktree add --detach ../outbox-perf-pilots perf/producer-stages-2026-12-23
cd ../outbox-perf-pilots
git status --short --branch
git log -4 --oneline
```

A detached checkout is for reproduction. Create a named branch before making new changes. Do not
merge this branch over a newer harness wholesale. See §10 for integrating the unique work.

## 3. Prepare one isolated session

### Before starting the clock

Use Linux or WSL2 with a Linux filesystem, .NET 10 SDK, Python 3.10+, Bash and Docker Compose v2.
PowerShell 7.2+ is needed for the registered scripts. Work on a quiet machine with no simultaneous
build, test, tracing, vacuum experiment or broker run. Keep both WSL virtual disk **and host drive**
free space under observation. Each 60 s arm offers 180,000 events; eight raw JSON timelines alone
can exceed 1 GB. PostgreSQL also generates WAL and the broker stores messages.

```bash
# Run from the checkout root in one Bash session. Use a fresh directory, never overwrite a failed run.
set -euo pipefail
export PATH="$HOME/.dotnet:$HOME/.dotnet/tools:$PATH"
export DOTNET_gcServer=1
export OUTBOX_BENCHMARK_SOURCE_COMMIT="$(git rev-parse HEAD)"
run="$PWD/artifacts/perf-$(date -u +%Y%m%dT%H%M%SZ)"
mkdir -p artifacts
mkdir "$run"
{
  date -u; git rev-parse HEAD; git status --short; uname -a
  dotnet --info; python3 --version; docker compose version; docker ps
  df -h .; if test -d /mnt/c; then df -h /mnt/c; fi
} > "$run/environment.txt"
dotnet build benchmarks/Outbox.EndToEnd -c Release
dotnet build benchmarks/Experiments/e24-inbox-purge -c Release
(cd benchmarks/Outbox.EndToEnd && python3 -B -m unittest test_queue_timeline test_producer_stages)
```

The local environment file is **not** the quiet-host preflight. For an eligible WSL timing session,
review the [quiet session runner](../../benchmarks/Outbox.EndToEnd/run-quiet-session.ps1) first. It manages
its own Compose services, including other brokers. Use only a dedicated benchmark machine. Preview
with `pwsh -File benchmarks/Outbox.EndToEnd/run-quiet-session.ps1 -Phase Preflight -PlanOnly`, then
run without `-PlanOnly` on the intended host and keep its `preflight.txt`. Record any changes to the
service setup afterwards. A different host, disturbed session or missing evidence means diagnostic only.

### Disposable PostgreSQL and RabbitMQ

**Never point these tools at production.** They create/drop databases, write business rows and use
benchmark queues. Other suites may truncate schemas or recreate containers. Check `docker ps -a`
first. The [Compose file](../../benchmarks/compose.yml) uses fixed names and loopback ports; if they
belong to another session, stop here and arrange isolation. Do not remove someone else's containers.
On an empty, dedicated host the following uses only the repository's disposable example credentials:

```bash
export PG_CHECKPOINT_TIMEOUT=30min PG_TRACK_WAL_IO_TIMING=on
docker compose -f benchmarks/compose.yml up -d pg rabbit
docker compose -f benchmarks/compose.yml ps
docker exec outbox-comparisons-pg pg_isready -U postgres
docker exec outbox-comparisons-rabbit rabbitmq-diagnostics -q ping
docker exec outbox-comparisons-pg psql -U postgres -Atc \
  'show server_version; show fsync; show full_page_writes; show synchronous_commit; show shared_preload_libraries; show checkpoint_timeout; show track_wal_io_timing;' \
  | tee "$run/postgres.txt"
export OUTBOX_COMPARISON_CONNECTION='Host=127.0.0.1;Port=55432;Database=outbox_compare;Username=postgres;Password=outbox_compare'
export OUTBOX_COMPARISON_AMQP='amqp://compare:compare@127.0.0.1:55672/'
python3 benchmarks/Outbox.EndToEnd/check-reports.py
```

Allow the services to finish startup before the probes. Confirm `fsync`, `full_page_writes` and
`synchronous_commit` are on, `pg_stat_statements` is preloaded and the role can create databases
and extensions. The integration checks need RabbitMQ AMQP 1.0, not just 0-9-1. They include
intentional partial-drain and unreachable-broker cases. The suite itself must exit successfully.
Do not publish environment dumps, secrets, connection URIs or local raw logs without inspection.

## 4. Check the existing evidence without running a benchmark

From the repository root, with Python only. This verifies completeness and computes the principal
comparisons from the committed summaries. No database or broker required.

```bash
python3 - <<'PY'
import csv, json, statistics as st
from pathlib import Path
root = Path('docs/performance/data/pilots-2026-12-23')
sql = list(csv.DictReader((root/'sql.csv').open()))
assert {r['run'] for r in sql} == {f'r{i}-per-{m}' for i in range(1,5) for m in ['group','message']}
assert len(sql)==8 and all(r['drops']=='0' and r['durable']=='True' for r in sql)
for mode in ('per-message','per-group'):
    rows = [r for r in sql if r['mode']==mode]
    print(mode, {k:st.median(float(r[k]) for r in rows)
                 for k in ('serviceP99','businessP99','settlementP99')})
p = [json.loads(line) for line in (root/'purge.jsonl').read_text().splitlines()]
keyed = {(r['deleted'],r['forceIndex'],r['round'],r['arm']):r['ms'] for r in p}
assert len(keyed)==len(p)==36
for n in (100000,900000):
    for flag in (False,True):
        print(n,flag,{arm:round(st.median(keyed[n,flag,i,arm] for i in (1,2,3)))
                      for arm in ('Current','Rows','Aggregate')})
PY
```

Expected service medians: about **6.64 vs 5.10 ms**. Normal planner, 900k deletes:
**3,655 / 2,637 / 2,581 ms**. Medians do not show every pair; inspect the original rows too.

If you have the December 7 archive, reproduce its analysis separately. `$run` is the new directory
from §3 (or choose any new scratch directory). Missing raw data is not a zero observation.

```bash
old="$HOME/.local/share/OutboxExperiments/quiet-20261207T033124Z/results/producer"
python3 benchmarks/Outbox.EndToEnd/analyze-producer-tail.py "$old" > "$run/producer.csv"
python3 benchmarks/Outbox.EndToEnd/queue_timeline.py "$run/old-queues" \
  "$old"/r[1-5]-{producers8,producers16,control,queue2048}.json
```

Expect 20 rows plus headers in `producer.csv` and `old-queues/summary.csv`. Compare by `run`, not
line number. Legacy starts are estimates from client commit return minus duration. Legacy worker
wait and service are blank because the dequeue timestamp was not recorded. Do not fill them with zero.

## 5. Confirm the grouped SQL result (idea 23)

**Question:** with the inbox limit fixed at four, does one set-based insert for newly claimed
messages shorten the time workers are occupied and improve durable latency? This is not a test of
larger inbox groups. The SQL applies only to independent rows that can safely share a statement.

The [runner](../../benchmarks/Outbox.EndToEnd/inbox-sql-pairs.sh) is ready. Use the same shell and
services as §3. Choose 60 seconds for the follow-up; use 15 only to reproduce the pilot. Leave the
output directories absent; the scripts create them. Do not mix durations in an analysis.

```bash
bash benchmarks/Outbox.EndToEnd/inbox-sql-pairs.sh "$run/sql" 60 | tee "$run/sql-order.txt"
python3 benchmarks/Outbox.EndToEnd/queue_timeline.py "$run/queues" "$run"/sql/r*.json
cat "$run/queues/summary.csv"
```

1. Expect four pairs in M/G, G/M, G/M, M/G order. M is `per-message`, G is `per-group`.
   Each process warms 500 messages then offers 180,000 over 60 s. Four pairs need at least eight
   minutes of load, plus setup, warm-up, verification and drain. Do not count warm-up in throughput.
2. Confirm 8 complete JSON reports, no `*.incomplete.json`, `serverGc=true`, and the same CPU count,
   PostgreSQL settings and payload in both arms. Verify 3,000/s, 8 producers, 5 events/transaction,
   queue 256, 8 workers, group cap 4, prefetch 256, 4 dispatch batches and publish parallelism 16.
3. Account for all offers: admitted + dropped = offered. Check marker and business-row verification,
   replay result and zero duplicate effects. Keep failed screens, disturbed runs and the opposite
   half of every pair. A correctness failure stops the comparison; a timing miss is a result.
4. Check `sizeHistogram`: group **counts** at sizes 1:2:3:4. The weighted sum must equal admissions.
   Do not assume every group has four rows. Compare INSERT counts with actual groups and inspect
   statement scope: verification probes can add a statement outside measured traffic.
5. Pair by round. Report `workerWaitP99` (decode to dequeue), `serviceP99` (dequeue to business commit),
   `businessP99` and `settlementP99` (both from the scheduled offer). For each pair record G minus M,
   drops, pass status and `highWorkerQueueMs`. Inspect raw `durableScreenReasons` for every failure.
   Entry timestamps alone are biased: grouped SQL enters all handlers before sending the statement.
6. **Decision:** if service improves but no queue develops, report only the service result. If it
   improves while drops, durable tails or backlog worsen, do not recommend it. If both improve,
   replicate on an eligible quiet host at unchanged settings. Four pairs alone do not satisfy the
   minimum sample rule. Keep sessions separate, show paired values and ranges, and apply the
   [repository rules](benchmark-rules.md) before making a timing claim. No automatic default change.

If a run fails, preserve `rN-*.log`, `*.incomplete.json` and the successful half. Do not feed partial
reports to the analyzer. Check the first exception, row reconciliation, drain deadline, disk state
and broker health. Start a **new** session after correcting the cause; record why it was repeated.

## 6. Advance the inbox purge cursor (ideas 14 and 26)

**Status.** The aged and partly expired inbox below was built as E25 on the local branch `perf/inbox-purge-cursor`
(`docs/performance/inbox-purge-2026-12-23.md` at `9438d9df`). Open from step 4: autovacuum during the purge, and the business
and settlement p99 of a live consumer. The owner decides about adoption, because two rules failed.

### Reproduce what is implemented

[E24](../../benchmarks/Experiments/e24-inbox-purge/Program.cs) is a standalone Npgsql experiment.
It creates and drops its own database. The fixture has the inbox columns and indexes shared by
the two layouts; it is **not** the production cleanup service. Use §3 first. With 36 passes, the
large fixture may generate substantial WAL. Never run the two commands concurrently.

```bash
purge=benchmarks/Experiments/e24-inbox-purge/bin/Release/net10.0/e24-inbox-purge.dll
for eligible in 100000 900000; do
  dotnet "$purge" "$eligible" 3 > "$run/purge-$eligible.jsonl" 2> "$run/purge-$eligible.log"
  test "$(wc -l < "$run/purge-$eligible.jsonl")" -eq 18
  cat "$run/purge-$eligible.log"
done
cat "$run/purge-100000.jsonl" "$run/purge-900000.jsonl" > "$run/purge.jsonl"
```

Each log should confirm contention, cutoff, tie, cancellation and restart checks. Each size has
3 rounds × 2 planner settings × 3 SQL forms. The fixture inserts twice the eligible count, analyzes
it, prepares the command, and deletes in 1,000-row transactions. Compare complete passes, including
the empty final batch, **within** the same size, planner setting and round. `forceIndex=true` means
`enable_seqscan=off`, not proof of an index scan. A server preload error, bad batch count or leftover
expired row invalidates that run. Preserve stderr and resolve the failure before re-running.

- `Current`: the existing unordered `SKIP LOCKED` delete. No result rows, just affected counts.
- `Rows`: select in timestamp order and read every returned timestamp to update the lower bound.
- `Aggregate`: PostgreSQL returns a count and maximum timestamp per batch. 901 result rows versus
  900,000 for `Rows` is **not** a measured wire-byte reduction and says nothing about client latency.

The row cursor won 6/6 large comparisons against current. Both cursors used **more** shared buffer
visits per delete than current for the small case (4.02 vs 3.16). The aggregate beat `Rows` only 2/6
on large passes. Use `Rows` as the candidate and keep `Current` as the reference. Do not choose the
aggregate because its normal-plan median happened to be slightly lower.

### Next patch: build the missing tests before library adoption

These are **proposed extensions**, not CLI switches supported by E24 today.

1. **Age the fixture.** Vary eligible fraction independently of total rows. Test a small expired
   prefix, half expired and a large expired backlog. Retain the current 100k and 900k cases.
   Include many identical timestamps spanning several batches and out-of-order inserts. Use repeated
   insert/expire/purge cycles rather than only `TRUNCATE`. Record vacuum activity and dead tuples.
2. **Load both actual layouts.** Run the same tests against `outbox.sql` and `outbox-split.sql`.
   Exercise the real [store](../../Princz.Outbox.Persistence.Npgsql/Outbox/Storage/NpgsqlOutboxStore.cs)
   as well as the [SQL definitions](../../Princz.Outbox.Persistence.Npgsql/Outbox/Storage/OutboxStorageLayout.cs).
   Keep the outbox processed/failed cleanup paths and partition maintenance untouched.
3. **Maintain invariants.** Use a fixed strict upper cutoff, a typed inclusive lower bound and
   `FOR UPDATE SKIP LOCKED`. Advance only after a successful batch. An unchanged maximum timestamp
   is not an end condition. Never persist the cursor between passes, after cancellation or across
   processes: older skipped or late-committing rows must be eligible again. Keep one transaction per
   batch, not one long transaction per pass. Check counts across both simultaneous cleaners.
4. **Exercise live traffic.** Keep autovacuum on, admit new rows during cleanup, hold the oldest
   row locked across one pass, release it and rerun. Check exact-cutoff survivors, late commits,
   cancellation during and between commands, restart, duplicate detection and all retained IDs.
   Compare the business p99 and settlement p99 with a no-cleanup control at the same offered rate.
5. **Observe cost.** Retain per-batch durations, rows, buffer hits + reads per deleted row, temp
   writes, WAL and whole-pass time. Collect representative early/middle/last plans in a separate
   diagnostic fixture; `EXPLAIN ANALYZE` executes the delete. Verify plan selection rather than
   inferring it from a setting. If reviving the aggregate, measure transfer bytes directly.
6. **Stop rule.** Reject a candidate that loses rows, changes retention semantics, fails to catch up
   on the next pass, or degrades live durability. Require repeatable improvement on representative
   large passes, and agree the tolerated small-pass cost before looking at confirmation data. If the
   crossover depends on distribution, retain today's SQL pending a justified selection rule. Only
   then propose a separate production change with both-layout tests. This branch is not that change.

## 7. Attribute producer waiting before trying a limiter (ideas 2, 24 and 25)

Read `queues/bins.csv` from §5. `admitted`, `starts`, `commits`, `queuedEnd` and `activeEnd` count
**operations**, not messages. Five events share one operation. Bins are half-open, 100 ms long;
`drain=true` is outside the offered window. At the specified rate expect 60 operations/100 ms on
average. A burst of returns can be the consequence of a stall, not the cause of the next one.

1. Reconcile adjacent bins: queue change = admissions − starts; active change = starts − returns.
   Reconcile total returns including drain with admitted operations. Count dropped offers separately.
2. Find intervals with growing queues. `waitingFullMs / waitingMs` is the share of sampled queue
   time with all slots active; skip the ratio when waiting time is zero. In the archived eight-producer
   runs the share was 96%. That does not mean PostgreSQL was busy for 96% of wall time.
3. **Implemented:** `--producer-diagnostics 1` records the stages of each producer transaction and samples the
   server's waits every 10 ms. The outbox insert and `COMMIT` are one library call, so they are one stage. See the
   [harness README](../../benchmarks/Outbox.EndToEnd/README.md#producer-stage-diagnostics-idea-2).
4. **Next run:** `producer-stages.sh NEW_DIR` on the disk host, 60 s per run, then `producer_stages.py`.
   It puts the stages, flush progress and GC pauses into the same 100 ms bins and sums the waits per
   kind of window. The default is the control with 4 producers, which idea 2 asks for; the archived runs
   in step 2 had 8 (third argument). Look at `overhead.csv` first, and only at pairs with a similar
   `msPerWalSync`: if the arm with the option is clearly slower there or drops more offers, its times
   describe the sampler as well. The result needs at least one run that dropped offers; the short
   functional runs so far do not answer the question. Then take the old producer waits of the `growing`
   and `backlog` windows to the table in [idea
   2](performance-ideas-2026-12-22.md#2-what-slow-producer-transactions-wait-for). Do not subtract
   independent p99s.
5. The current burst test requires 100 ms clear then 100 ms continuously at or above 192 received
   deliveries awaiting handler entry. Only one archived eight-producer onset qualified; 33 returns
   preceded it, below 60. Do not add a limiter yet. If many independent future episodes consistently
   follow above-target bursts, test bounded catch-up against the same arrival schedule, total offers
   and queue cap. Count any added waiting or shedding. Never reset the scheduled timestamp.

## 8. Define the next recovery experiment (idea 27; not implemented)

Start with [the broker-stall fixture](../../benchmarks/Experiments/e2-broker-stall/Program.cs).
Before injecting an outage, require a no-outage consumer that sustains the offered load. Define outage
length, drain deadline, retry policy and how many consecutive windows count as recovered **before**
starting. Keep fixed-rate offers running through outage and recovery. Preserve the existing outbox-only
drain time for comparison.

- Identify pre-outage, outage and new cohorts by scheduled timestamps and stable message IDs. Record
  admission, producer commit return, publish outcome, receipt, consumer commit and settlement per ID.
- Report last business commit for all admitted outage IDs relative to restoration, recovery of new
  traffic to its latency budget, maximum queue age per stage, drops, duplicates and unreconciled IDs.
  A sentinel, empty outbox or broker depth of zero cannot prove that unordered workers have committed.
- Inject redelivery after consumer commit but before acknowledgement. Assert a single durable effect.
  If the drain deadline expires, report a lower bound and missing IDs, never a successful elapsed time.
- Reject apparent gains that move backlog downstream, lose offers or delay business recovery. Only
  compare catch-up policies after the measurement and failure-path tests are credible.

## 9. EF reproduction and the separate registered work

### This branch: replay the EF pilots if needed

This is optional. Repeating the short pilot is not how to settle EF latency. The
[save comparison](../../benchmarks/Experiments/e18-ef-save/compare.sh) needs Git history for
`22891ae` and `3777217`; a shallow checkout may not have them. It builds two temporary snapshots
**before** measuring the five cases. Do not start it alongside another measurement. The archived
inbox pilot used workstation GC. A Server GC rerun is a separate series, not an identical replica.

```bash
# In this checkout, using the disposable services and fresh $run from §3.
git cat-file -e '22891ae^{commit}'
git cat-file -e '3777217^{commit}'
for bytes in 512 8192; do
  bash benchmarks/Experiments/e18-ef-save/compare.sh 4 1000 "$bytes" 3777217 22891ae \
    Princz.Outbox.Persistence.EFCore/EFCore/OutboxSaveChangesInterceptor.cs plain,idle,one,two,nested \
    > "$run/save-$bytes.jsonl" 2> "$run/save-$bytes.log"
done
python3 benchmarks/Outbox.EndToEnd/ef-pairs.py "$run/ef-pairs" \
  --rounds 2 --seconds 6 --rates 500 2000 --producer-batch 100
python3 benchmarks/Outbox.EndToEnd/ef-pairs.py "$run/ef-small" \
  --rounds 2 --seconds 6 --rates 250 --producer-batch 10
```

Expect 40 records per save file, 24 in `ef-pairs/pairs.jsonl`, 12 in `ef-small/pairs.jsonl`.
Compare factories within handler, round, rate and batch size. Empty handlers still commit an inbox
marker. Raw SQL must use the inbox transaction. Allocation is whole process per admitted message;
it is not the allocation of the factory alone. Do not remove payload validation from only one arm.

### Registered run at the pinned revision: C (B dropped, A parked)

Use the [pinned plan at 31d6e705](https://github.com/tamasprincz97-dot/Outbox/blob/31d6e7057087bd48a974d9400466d38f7dad3a4b/docs/performance/performance-plan-2026-12-22.md#runs-for-a-quiet-host)
for the authoritative commands and rules. `origin/feature/performance-improvements-2026-12-22` has an older
`ef-pairs.py` without `--producers` and `--handlers`; `perf/resume-2026-12-22` and the integrated branch have them. The
following commands assume a separate checkout at that revision, a fresh shell with the disposable
service variables, and no competing runs. If using the existing WSL copy, verify it first:

```bash
cd "$HOME/wt/perf-resume-1222"
test "$(git rev-parse HEAD)" = 31d6e7057087bd48a974d9400466d38f7dad3a4b
test -z "$(git status --porcelain)"
export DOTNET_gcServer=1 OUTBOX_BENCHMARK_SOURCE_COMMIT="$(git rev-parse HEAD)"
dotnet build benchmarks/Outbox.EndToEnd -c Release
python3 benchmarks/Outbox.EndToEnd/ef-pairs.py --help
```

**C, about 28 minutes.** Use a fresh pilot directory; inspect `pairs.jsonl` before confirmation.
Find the highest rate at which both factories pass in both orders. If none qualify, stop and
report that fact; do not silently select 1,000/s. Keep the 5-event producer groups and tracked row.

```bash
python3 benchmarks/Outbox.EndToEnd/ef-pairs.py artifacts/ef-pilot \
  --rounds 2 --seconds 20 --rates 500 1000 1500 --producer-batch 5 --producers 4 --handlers tracked
```

```bash
# Set RATE only after inspecting both orders. Use another unused output directory.
python3 benchmarks/Outbox.EndToEnd/ef-pairs.py artifacts/ef-confirm \
  --rounds 6 --seconds 70 --rates "${RATE:?Set RATE to the passing pilot rate}" \
  --producer-batch 5 --producers 4 --handlers tracked
```

Recommend pooling in the README only if **both** factories pass the durable screen in all six
rounds and pooled CPU per message is lower in every pair. Include the commit-to-handler first/second
half p99s too. Pooling is still an application choice: reuse must be safe and all business writes
that must be atomic with the marker must share the inbox transaction. See the
[pooled context requirements](options.md#pooled-ef-inbox-context).

**B, about 35 minutes.** Dropped by the owner on 2026-12-24; `ClaimWithSave` stays as an option.
Was: only after C. In PowerShell 7.2+ from the other checkout, after ensuring its Compose services
can be managed without disturbing any other session:

```powershell
$env:DOTNET_gcServer = '1'
./benchmarks/Outbox.EndToEnd/run-matrix.ps1 -Profile RabbitBatching -OfferedRate 3000 -InboxWorkers 8 -InboxCap 4 -DispatcherBatches 4 -ProducerBatch 5 -CompareOption claim-with-save -Rounds 10 -WindowSeconds 60 -P99BudgetMs 100 -Seed 20261222
```

Preserve the registered one-sided Fisher exact test on screen passes (`p < 0.05` in favor of
`ClaimWithSave`). Do not use a nicer median instead. **A remains parked**: the modeled producer
effect is too small for that test. Idea 23 changes SQL at a fixed group limit; it does not revive A.
The 1,500/s dispatcher readiness and `DispatchCheck` rule remains separate until the owner changes it. On 2026-12-24
the owner kept it.

## 10. Integration, regression checks and handoff

Steps 1 to 3 are done on `perf/producer-stages-2026-12-23` for the target `perf/resume-2026-12-22`. The EF page, the
allocation page and the `ef-pairs.py` of the target were kept. Of step 4, the regression suite passed in both layouts on
Linux (1,786 tests each). Packaging and the MassTransit floor were not run.

1. Fetch both branches. Before integrating, review `git diff origin/main...HEAD --stat` (work
   introduced since the common ancestor) **and** `git diff origin/main HEAD --stat` (tree differences).
   This branch predates newer main commits. It is not a request to revert them.
2. In a separate integration worktree based on the chosen target, compare `f117e8f` with the target
   **by hunk**. Keep the target's EF unit-of-work coverage, longer EF report, extra `ef-pairs.py`
   switches, corrected transaction counters and registered phases where present. Carry forward the
   new dequeue/producer timestamps, grouped SQL where absent, rollback checks and CLI validation.
   Do not replace the target's entire EF directory or count identical evidence twice.
3. Review `84b3d23` and `7cd3df9` for the offline tools, E24, evidence and links. Merge README changes
   rather than dropping the target's docs. Bring this guide along, updating branch-specific instructions
   if the target has a different CLI. Confirm `git diff --check`, rerun §3 and test both layouts before
   proposing a library patch. Neither a green pilot nor a branch push is a full suite run.
4. From the integrated checkout, outside any measurement session, run the regression suite with Docker
   available. The [CI definition](../../.github/workflows/tests.yml) also covers packaging and the
   MassTransit floor. A feature-branch push alone does not trigger the main test job.

```bash
dotnet build Princz.Outbox.sln -c Release
for layout in SingleTable Split; do
  OUTBOX_TEST_LAYOUT="$layout" dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj \
    -c Release --no-build --blame-hang-timeout 5m --blame-hang-dump-type none \
    --logger trx --results-directory "artifacts/tests/$layout"
done
```

### Before closing any experiment

Record the following in a dated report. Link it from the harness README and keep the original
measurements unchanged. Give an explicit **adopt / reject / inconclusive** recommendation.

```text
Question, fixed primary endpoint, budget and stop rule:
Source SHA, local changes, command, order/seed, runtime/GC and processor count:
Host, storage, free space, broker/DB versions, durability, preflight and disturbances:
Warm-up, load, drain, rate, actual groups, admitted/dropped/committed/settled:
Per-pair results, medians, ranges, failed screens and reasons:
Correctness checks, duplicates, missing IDs and incomplete runs:
Decision, competing explanations, what was not measured:
Compact evidence paths, location of raw logs, next owner and blocking question:
```

Store raw reports in the unique session directory outside tracked files. Retain the command and
execution order alongside them. Inspect compact evidence for secrets and machine-specific paths.
Only stop services owned by this session; do not purge volumes or delete unrelated worktrees.
Keep library defaults unchanged unless the relevant decision rule and correctness checks pass.
