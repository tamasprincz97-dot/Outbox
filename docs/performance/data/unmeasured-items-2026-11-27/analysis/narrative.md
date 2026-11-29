# Comparison lanes, 2026-11-27 workstation runs: R1, R2, R3, R8

Analysis only: statistics, no keep/reject decisions. Host: Windows 11 workstation, AMD Ryzen 9 9900X (12 cores/24 threads), .NET 10.0.15, Docker Desktop (WSL2), workstation GC, user session active part of the time. Every time or throughput number below is a **lead**, not a finding. B/op is close to exact (process-wide `GC.GetTotalAllocatedBytes(true)` over the timed operations, so it includes the consumer, the broker client and any runtime thread that allocated during the clock).

Head = `review-round3` at `8d50e90`. Base for R2 = `outbox-base-micro` at `6c89de5`; base for R3 = `outbox-base-item5` at `df3522e` (= `aad4fe8~1`).

Files: `lanes-samples.csv` (9,215 samples), `lanes-cells.csv` (2,743 run x cell rows), `r1-aa.csv`, `r2-head-vs-base.csv`, `r3-publishers.csv`, `r8-inbox.csv` in `docs/performance/data/unmeasured-items-2026-11-27/`. Scripts: `lanes.py`, `tables.py` in the scratchpad, plus `warmup-caps.csv`, `timeline-raw.csv`, `timed-per-row.csv`, `drift-cells.csv`, `r2-families.csv`.

Method, applied mechanically to every cell (a cell is lane x row x payload x batch):

- Per run: median, min and max of the samples' msg/s and B/op. Ratios are ratios of medians.
- Noise floor per lane: the distribution of |ratio - 1| over all cells of the A/A pair (r1-b over r1-a). Lanes R1 could not cover (endtoend, inbox-first, inbox-duplicate: r1-a crashed before them) use the base2/base drift of R2 instead; the table says which.
- Label "shown: head higher/lower" only if every available pairing points the same way, the pooled median ratio differs by more than 5% (host class shared) and by more than the lane's noise p90. Otherwise "no difference shown on this host". The CSVs also carry `exceeds_aa_max`, the stricter test against the lane's A/A maximum. The same rule is applied to B/op with the B/op noise floor. "Higher" B/op is worse, "higher" msg/s is better; the label states only the direction.
- Mann-Whitney U, exact, two-sided (scipy 1.18). With 3 vs 3 samples the smallest possible p is 0.10, with 3 vs 6 it is 0.024, with 5 vs 5 it is 0.0079 and with 6 vs 6 it is 0.0022. So at alpha 0.01 nothing with n = 3 per side can reach significance, and the pooled 3+3 vs 3+3 test mixes two runs per side. p is reported, never used for a label.
- |ratio - 1| is asymmetric (0.5x counts as 0.5, 2x counts as 1.0). The fold version, max(r, 1/r), is in the R1 section for reference.

## R1. A/A of the comparison lanes (same head build twice)

**What was measured.** `run-ci.sh` with 3 samples per cell: producer (20 iterations per sample; one operation = serialize, one transaction, the library's real storage call, commit, dispose), read and complete (`--storage`, 10 iterations; read pending rows, then mark done or delete), process (40 iterations; per-message work between read and publish, no I/O, real `OutboxDispatcher` over an in-memory store), publishers (10 iterations; the real dispatcher over an in-memory store publishing already-stored bytes, timed from dispatch to every broker confirmation and every consumer arrival; input creation and identity checks are outside the clock), endtoend (10 iterations; saved rows to publish, completion and consumer arrival; the write of the rows is outside the clock), inbox-first and inbox-duplicate (20 iterations; a first delivery's marker commit, and a rejected duplicate). Producer, publishers and endtoend warm each cell up by time in head: `WarmUpAsync` repeats the operation until two consecutive whole seconds differ by at most 2% (from the second second on) or until 10 s, and prints a line when it hits the cap. Read/complete and inbox keep every row initialized and shuffle row order per sample.

r1-a crashed in the publishers lane (failure a below), so r1-a has producer, read, complete, process and 131 of 150 publisher cells; endtoend and inbox were never measured in r1-a. 289 cells are in both runs.

**A/A noise floor per lane** (|r1-b/r1-a - 1| of the cell medians, in %):

{{r1_lane}}

The same as fold, max(r, 1/r):

{{r1_fold}}

The producer and complete lanes have a p90 of 174% and 66%: on this host whole cells move by up to 7.5x between two runs of the same build (PrinczArray 8192 B x 100: 1,317 msg/s in r1-a, 9,905 in r1-b, ranges apart). The batch-of-100 8192 B producer cells and the Kafka/NATS publisher cells carry most of it. With floors like these a cell can only be labelled when its ratio is above 2.74x in producer (and a slowdown can never be labelled there, since |r - 1| is at most 1 for r < 1), above 1.66x or below 0.34x in complete, above 1.37x or below 0.63x in publishers, and above 1.29x or below 0.71x in read. Process is the quiet lane (p90 4.3%, max 9.7%, from only 10 cells).

Worst 15 cells for throughput:

{{r1_worst_msgs}}

Worst 15 cells for allocation (median B/op; the lowest-sample ratio, which `compare_results.py` gates on, is also given):

{{r1_worst_alloc}}

The read lane's Princz rows at 8192 B x 100 move by 6 to 7 KB (about 20%) between identical builds; `compare_results.py` documents why (Npgsql allocates per payload read that has to wait for the socket). Publisher B/op moves by up to 17.7% (RabbitMQ.Client-confirmed-raw-zerocopy-batch-p16 8192 B x 1: -235 B), and in bytes by up to +11.7 KB (RabbitMQ.Client-confirmed-raw-p64 51200 B x 100, +14.5%).

Cross-check with `reports/r1-aa-compare.md`: its msg/s column is r1-b's median and agrees with `b_msgs_median` here (e.g. PrinczArray 8192 B x 100 = 9,905). Its "0 regressions" covers only producer, read, complete and process: `compare_results.py` loads a lane only when its `environment.json` exists, and r1-a's publishers lane has none, so the publisher rows there have no baseline value (blank "low vs base").

**Reliability.** 3 samples per cell, 2 runs, 289 cells, no endtoend or inbox A/A. The floor is the spread of one A/A pair, so it is itself a noisy estimate; the p90 is the value used for labels. R2's base2/base and head2/head drift (below) is a second estimate and is of the same order in producer and publishers but much lower in complete (p90 5.5% against 66%) and read (6.5 to 7.3% against 29%), so the R1 floors in those two lanes are probably inflated by single bad cells in r1-a. Allocation floors are 0 to 2% in most lanes, 6.6% in publishers and 17.5% in read.

Full A/A table:

{{r1_full}}

## R2. Comparison lanes, head 8d50e90 against base 6c89de5

**What was measured.** The same `run-ci.sh` lanes as R1, interleaved base (14:23 UTC), head (14:44), base2 (15:06), head2 (15:28). r2-head crashed in publishers (failure b), so it has producer, read, complete, process and 130 of 150 publisher cells. Four pairings exist for producer, read, complete, process and publishers (head/base, head2/base2, head/base2, head2/base); endtoend and inbox have only head2/base and head2/base2, so "every pairing" means two pairings there, which agree by chance half the time. All 418 cells exist on both sides: the base commit already had every row (no "new in head" and no "base only" rows), matching the 418 cells of `reports/r2-head-vs-base-compare.md`.

**Confound.** The base harness warms up with a fixed 50 operations per cell (`BrokerComparison.WarmUpOperations = 50`); head warms up by time (up to 10 s, U1, introduced in `aad4fe8`). So head and base differ in harness as well as in library for producer, publishers and endtoend. Time-of-run and warm-up are mixed in every throughput ratio of those lanes. Read/complete, process and inbox do not use `WarmUpAsync`.

**Drift (same build, different time).** Second noise estimate:

{{drift}}

**Per-lane summary.** `ratio` is head/base of the pooled medians (base = r2-base + r2-base2 samples, head = r2-head + r2-head2 samples).

{{r2_lane}}

28 of 418 cells are labelled "shown" for throughput and 26 for allocation. As a check of the rule's false-positive rate: rows of other libraries (EricksonLopez, MassTransit, SlimMessageBus, Wolverine, CAP; 118 cells), whose library code did not change between the trees, got 3 throughput labels (2.5%: endtoend Wolverine-native 512 B x 100 1.30x, process SlimMessageBus-replica 8192 B x 100 0.87x, process Wolverine-envelope 512 B x 100 1.42x) and 2 allocation labels (1.7%: complete EricksonLopez 512 B x 100 -226 B, -6.1%; endtoend MassTransit 8192 B x 1 +14.8 KB, +5.0%). The repository's own rows (300 cells) got 25 (8.3%) and 24 (8.0%). The process lane's A/A floor (4.3%, from 10 cells) is evidently too low to hold two third-party cells at 1.42x and 0.87x.

**Every cell labelled "shown" for throughput:**

{{r2_shown_msgs}}

**Every cell labelled "shown" for allocation:**

{{r2_shown_alloc}}

**Row families** (lane x row, geometric mean of the cells' ratios per pairing, the same rule applied to the family) that are labelled "shown" for either measure (`pair_geomeans` are in the order h/b, h2/b2, h/b2, h2/b; `nan` where the pairing does not exist; the full family table is `r2-families.csv` in the scratchpad):

{{r2_fam}}

**Top 15 throughput movers, head higher:**

{{r2_top_up}}

**Top 15 throughput movers, head lower:**

{{r2_top_down}}

**Top 15 allocation movers, head lower (in %):**

{{r2_alloc_down}}

**Top 15 allocation movers, head higher (in %):**

{{r2_alloc_up}}

**Largest absolute allocation changes, head lower and head higher (bytes):**

{{r2_alloc_bytes_down}}

{{r2_alloc_bytes_up}}

**All Princz rows, allocation first** (the rows the audit changed):

{{r2_princz_alloc}}

What the numbers say, without judgment:

- Allocation, consistent in all four pairings and with ranges apart: producer `Princz` (Batch writer) 512 B x 1, 512 B x 100 and 8192 B x 1 at -641 to -644 B/op (-27 to -28%; the lowest-sample delta, which `compare_results.py` reports, is -598 to -653 B). Its 8192 B x 100 cell is not labelled because one head sample read 54,467 B (the known jitter of that cell); the lowest sample moved +8 B. `PrinczArray` 512 B x 100 is labelled -294 B (-13%) on medians, but the lowest-sample delta is -10 B: the median moved because base samples jitter, so this label rests on jitter, not on a shift of the floor. Endtoend `PrinczDispatcher-p4` batch-of-1 cells -810 to -932 B (-20 to -26%), Kafka and NATS endtoend 512 B x 100 cells -17 to -33 KB (-7 to -10%). Publisher Kafka rows at 512 B x 100 -17 to -28 KB (-8 to -12%) and AMQP 1.0 rows at 512 B x 100 -28 to -34 KB (-7 to -9%), all with ranges apart. Read `Princz-readbuffer` 8192 B x 100 -9.5 KB (-28%; lowest sample -6.9 KB), in a lane whose A/A B/op spread for that payload is 20%.
- Throughput: process `Princz` 512 B x 100 1.52x (pairings 1.49 to 1.54) and 8192 B x 100 2.19x (2.15 to 2.25), ranges apart, 6 vs 6 MWU p = 0.0022 for both; the third-party rows of that lane mostly stay within 1% (EricksonLopez, MassTransit), but two moved by 13 and 42%. The other "shown" throughput cells are Kafka, NATS and large-payload RabbitMQ publisher or endtoend cells, which are the cells with the widest A/A and drift spread (Kafka linger0 8192 B x 100 publishers: 0.08 to 0.64 across pairings).
- No producer, read (except one cell) or complete cell clears its lane's floor.

**Reliability.** 3 samples per run per cell; 6 vs 6 pooled samples where all four runs exist, 6 vs 3 for endtoend and inbox. The floors are large (above), head and base differ in warm-up rule, and the third-party control rows show a 2 to 3% false-positive rate of the rule itself. Allocation results with ranges apart in all pairings are the most trustworthy numbers of this run; throughput labels outside the process lane are leads at best.

Distribution checks (all runs): cells whose sample msg/s differ by more than 2x ("speed modes"), cells whose per-sample p50 latency differs by more than 2x, cells with a single operation above 10x its sample's p50 (latency arrays exist only in producer and endtoend), and B/op spread inside a cell:

{{flags}}

Cells flagged for latency (bimodal p50 or a >10x outlier):

{{flags_lat}}

Cells with speed modes (max/min sample msg/s > 2):

{{flags_speed}}

Allocation jitter inside one cell (top 20 by range as % of median; `sample0 - rest` is the first sample's B/op minus the median of the others):

{{alloc_jitter}}

First-sample effect on B/op per lane (sample 0 against the median of the other samples, in % of the cell median):

{{alloc_s0}}

The first sample is not systematically higher: in every lane about as many cells have sample 0 below the rest as above it, and the median effect is 0.0%. The large ranges are single spikes (Princz producer 8192 B x 100 up to 54 KB above a 1.6 KB floor; complete-lane cells that double from 768 B; publisher cells up to +450%), not a JIT warm-up pattern.

## R3. Publishers lane, focused rows, base df3522e against head

**What was measured.** The publishers lane only (operation as in R1), 5 samples x 20 iterations, rows selected by prefix: RabbitMQ.Client p16, p64, zerocopy, batch-p16; RabbitMQ.AMQP.Client; Confluent.Kafka; Dekaf; NATS.JetStream: 23 rows x 3 payloads x 2 batch sizes = 138 cells. Order: base (r3-base-1327, crashed at its 74th cell, failure c), head (r3-head-1336), base (r3-base-1355), head (r3-head-1406). R3 ran before R1 (13:27 to 14:24 local), so its noise floor comes from R1 afterwards.

**Rows the base lacked: none.** `df3522e` ran all 23 selected rows in r3-base-1355 (the guide expected it might not know some). r3-base-1327 measured 13 rows before it crashed: the 7 RabbitMQ.Client rows, the 2 AMQP 1.0 rows, and the Confluent.Kafka p16, batch-p16, p64, linger0-p16, linger0-batch-p16 rows, plus the fsync-batch-p16 row at 512 B x 1 (5 samples) and 512 B x 100 (3 samples). Dekaf and NATS rows have one base run only.

Noise floor used for R3 labels: the larger of the R1 publishers A/A p90 (36.7% msg/s, 6.6% B/op) and R3's own same-build drift p90 (base1355/base1327 27.6% and head1406/head1336 34.0% msg/s; 4.2% and 3.0% B/op), so 36.7% for msg/s and 6.6% for B/op. Up to four pairings (h1336/b1327, h1336/b1355, h1406/b1355, h1406/b1327); rows missing from r3-base-1327 have two.

Same base-versus-head warm-up confound as R2 (base: 50 operations; head: by time).

**U5, U6: `RabbitMQ.AMQP.Client-confirmed-raw-p16` and `-p64`, head against base, throughput:**

{{r3_amqp_msgs}}

**The same cells, allocation:**

{{r3_amqp_alloc}}

All 12 AMQP 1.0 cells: "no difference shown on this host" for both measures. Allocation moved by -1.3% to +3.0% (largest in bytes: p64 51200 B x 100 -18.8 KB, -0.34%; p16 8192 B x 100 -9.9 KB, -0.86%, ranges apart, pooled MWU p < 0.001; largest in %: p64 512 B x 1 +129 B, +3.0%, ranges overlap). Throughput at batch 1: pooled ratios 1.00 to 1.07 (single pairings 0.95 to 1.12); the batch-100 cells at 8192 and 51200 B swing between 0.25x and 1.13x across pairings.

**Cells labelled "shown" in R3 head against base (either measure):**

{{r3_shown}}

**U7: each `-zerocopy` row against the row of the same name without it, same head run** (ratio = zerocopy / control; the control runs just before it):

{{r3_within_zc}}

The same comparison inside the base runs, for reference (base has the `-zerocopy` rows too):

{{r3_within_base_zc}}

**U8: `Dekaf-*` against `Confluent.Kafka-*`, same head run.** Like-for-like pairs per the harness README: `Dekaf-p16` / `Dekaf-batch-p16` against `Confluent.Kafka-linger0-p16` / `-linger0-batch-p16` (both linger 0), and `Dekaf-linger5-*` against the plain Confluent rows (both linger 5 ms). `Dekaf-p64` has no linger-0 Confluent pair (no `Confluent.Kafka-linger0-p64` row exists), so its row here is against `Confluent.Kafka-p64` (linger 5 ms) and is **not** like-for-like: its 18x to 36x at batch 1 is the 5 ms linger of librdkafka against Dekaf's 0 ms.

{{r3_within_dekaf}}

Against its linger-0 pair, Dekaf shows no throughput difference on this host in any of the 12 cells (pooled ratios 0.35 to 1.04, the low ones in batch-100 8192 and 51200 B cells whose own samples span 2x to 3x). Dekaf allocates less at 512 B: -263 to -278 B/op at batch 1 (-13 to -14%), -19 KB (-9.7%) for p16 at batch 100 and -44 KB (-22.7%) for batch-p16 at batch 100; at 8192 and 51200 B the differences are -0.3% to -4.6%. The linger-5 pairs and the fsync pair differ by 3x to 35x at batch 1 (Confluent linger 5 ms: about 64 msg/s at batch 1; Dekaf linger 5 ms: about 2,200 msg/s), which says the two clients do not apply a 5 ms linger the same way to a single in-flight message; this is a property of the clients, measured here once per head run.

The same Dekaf comparisons inside base r3-base-1355 (one run):

{{r3_within_base_dekaf}}

**AMQP 1.0 rows against the AMQP 0.9.1 rows of the same parallelism, same head run** (README: "compare them with RabbitMQ.Client-confirmed-raw-p16 and -p64"):

{{r3_within_amqp}}

The AMQP 1.0 publisher allocates about one payload copy per message more than the 0.9.1 publisher (512 B x 1: 4,347 against 1,064 B/op; 8192 B x 100: 1.14 MB against 84 KB; 51200 B x 100: 5.49 MB against 95 KB). Throughput: no difference shown in 11 of 12 cells; p64 512 B x 100 is 1.88x for AMQP 1.0 (1.70 and 1.96 in the two head runs, pooled ranges apart).

Full R3 head-against-base tables:

{{r3_full_msgs}}

{{r3_full_alloc}}

**Reliability.** 5 samples per run, 10 vs 10 pooled where both runs exist (5 vs 10 for Dekaf and NATS rows and the rest of the rows the crashed base run missed). The 5 vs 5 MWU (h1406 vs b1355) has a floor of p = 0.0079, so p < 0.01 is reachable but is not used for labels. Within-run comparisons (zerocopy against control, Dekaf against Confluent) have only two head runs as pairings; the control row runs right before its partner, so time drift between them is small, but the Kafka and large-payload cells still span 2x to 3x within one run. Allocation is the reliable part: ranges and 5 samples make deltas above about 1% visible.

## R8. Inbox lane, head only

**What was measured.** `--inbox`, 5 samples x 40 iterations, rows Princz-repository (the Npgsql inbox repository directly), Princz-consumer-inmemory (`InboxProcessor` through MassTransit's `InboxConsumer<T>` on the in-memory transport), MassTransit-consumer-inmemory (MassTransit's own inbox consumer). One operation in inbox-first is a first delivery whose marker is committed with the handler's transaction; in inbox-duplicate a delivery already recorded, rejected by `INSERT ... ON CONFLICT DO NOTHING`. The payload is 468 B, batch 1. No base run was made for R8; the run-ci inbox lanes (3 samples x 20 iterations) of r1-b and r2-head2 (head) and r2-base and r2-base2 (base 6c89de5) serve as the base comparison. The inbox processor commits (`99e3632`, `6ad1c94`) are newer than 6c89de5, so this comparison does span U14. Iteration counts differ (40 against 20), which changes how fixed per-sample costs spread over operations; the head values of R8 and of run-ci agree within 1.1% in B/op, so the effect is small.

{{r8}}

**Base against head from the run-ci inbox lanes** (head = r1-b + r2-head2, base = r2-base + r2-base2, 6 vs 6 samples):

{{r8_hb}}

No allocation difference between base 6c89de5 and head in any of the six inbox cells: deltas -3 to +280 B (-0.12% to +0.64%), all ranges overlap, all MWU p >= 0.065. Throughput within 0.99x to 1.07x; inbox-duplicate Princz-repository 1.07x (MWU p = 0.015, ranges overlap) is the only cell above 5%, and the R2 rule labels it "shown: head higher" only because the inbox lanes have two pairings and a drift-based floor of 6.7%.

**Reliability.** R8: 5 samples x 40 iterations, B/op within 1.5% inside each cell. No R8 base run; base comes from 3-sample run-ci lanes.

## Failures

**a. r1-a, publishers, `NATS.JetStream-confirmed-raw-p4` 51200 B x 100.** Log (`all-without-warnings.log` line 8567): `a message was not confirmed: OutboxDispatchResult { Acquired = 100, Acknowledged = 96, Retried = 4, Released = 0, PublisherUnavailable = False }`, thrown by `PublisherComparison.Publish` inside `Program.WarmUpAsync` (ComparisonHarness.cs line 160), so during the warm-up of that cell, right after the 51200 B x 1 cell finished (last samples.json write 13:47:38 UTC = 14:47:38 local). Same cell in other runs: passed in r1-b (2,670 msg/s), r2-base (2,574), r2-base2 (2,569), r2-head2 (2,882), r3-base-1355 (2,595), r3-head-1336 (2,648), r3-head-1406 (2,614). The base tree has the row. What the outcome means in the library: `NatsOutboxPublisher` reports `Unavailable` for an ack timeout (`NatsTimeoutException`/`NatsNoReplyException`), a blocked writer, err_code 10158 (the same id still being stored) and 10077 (store refused); the dispatcher charges an `Unavailable` message as a retry only when another message of the batch was published, which is the 96 + 4 here. The harness sets no `AckTimeout`, so the publisher uses the connection's `RequestTimeout` (5 s by default per `NatsOutboxPublisherOptions`); the harness's own operation limit is 30 s and was not reached. Most likely cause: 4 PubAcks of a 100 x 51200 B batch (5 MB through a file-storage stream at parallelism 4) took longer than 5 s, a stall on the broker side or the Docker/WSL disk. Evidence for that: the outcome class, the 4-of-100 pattern, the same cell passing in 7 other runs, and the sibling failure b. Against a library bug: the dispatcher did what its contract says (retry the unconfirmed). The harness treats any unconfirmed message as fatal, also in warm-up, so one slow ack ends the whole run. The NATS container logs could not be read: Docker Desktop is not running now (`failed to connect to the docker API`), so `docker logs outbox-comparisons-nats` was not available; whether the container restarted since is unknown.

**b. r2-head, publishers, `NATS.JetStream-confirmed-raw-p4` 51200 B x 1.** Log line 12173: `OutboxDispatchResult { Acquired = 1, Acknowledged = 0, Retried = 0, Released = 1, PublisherUnavailable = True }`, again from `Publish` inside `WarmUpAsync`, at the first warm-up operations of the 51200 B x 1 cell, after the 8192 B x 100 cell (last write 15:06:29 UTC = 16:06:29 local). With a batch of one, an `Unavailable` result has no other published message, so the dispatcher releases the row and reports the publisher unavailable: the same outcome class as in a. Same cell passed in r1-a (1,244 msg/s), r1-b (1,327), r2-base (1,309), r2-base2 (1,318), r2-head2 (1,232) and all three complete R3 runs. Base has the row. Most likely cause: the same as a, a single PubAck slower than the 5 s request timeout, for a 51200 B message. Both failures are in the first NATS row (p4), at its first 51200 B cells, a few minutes after the last Kafka cell of the lane (the Dekaf fsync row at 51200 B x 100). That is consistent with a disk stall after heavy fsync traffic, but there is no direct evidence (no broker logs, no per-line timestamps in the console log).

**c. r3-base-1327, `Confluent.Kafka-confirmed-raw-fsync-batch-p16` 512 B x 100, base df3522e.** Log lines 5502 to 5505: librdkafka `REQTMOUT ... Timed out ProduceRequest in flight (after 20931ms)` at epoch 1795782932.807 = 12:35:32.8 UTC (13:35:32 local), `1/1 brokers are down` at 12:35:37.7 UTC, then `Unhandled exception. Confluent.Kafka.KafkaException: Failed while waiting for controller: Local: Timed out` from `KafkaEndpoint.DisposeAsync` (TransportEndpoints.cs line 92, the topic deletion). The produce request was sent about 12:35:11.9 UTC, 1.4 s after the last samples.json write (12:35:10.5 UTC, sample 2 of 512 B x 100). The original error of the measurement is not in the log: the exception thrown from `DisposeAsync` in the `await using` replaced it (a harness property; the actual first failure is hidden). The row was already slow in this run: 512 B x 1 at 50.5 msg/s (other runs 64 to 66, r1-b 46), and sample 2 of 512 B x 100 at 448 msg/s against 660 and 668. Same cell passed in r3-base-1355 (916 msg/s), r3-head-1336 (919), r3-head-1406 (917) and in every R1 and R2 run (917 to 923 msg/s, r1-b 724). The base tree has the row. Kafka trouble shortly before: R7 (E17, 13:14 local) logged `Failed to acquire idempotence PID ... Coordinator load in progress` at 12:14:31 UTC and ended with a Dekaf `Delivery timeout exceeded` and a Confluent `Local_MsgTimedOut`. Docker Desktop's backend log shows one IPC call at 12:35:14 UTC taking 1.09 s (the same periodic call at 16:35 took 0 s), weak evidence of a host or VM stall at that moment. Most likely cause: the single Kafka broker stopped answering (stall or restart) for at least 25 s; the next run, 1 minute later, worked. Not a library cause (the base tree's publisher was idle in a produce request); the container logs could not be read (Docker not running).

## Timeline

Lane end times from each lane's `environment.json` (`completedAtUtc`), or the last `samples.json` write where a lane crashed. Local = UTC+1. Duration = time since the previous lane's end (the first lane of a run includes the build). `read` and `complete` come from one `--storage` command, `inbox-first` and `inbox-duplicate` from one `--inbox` command.

{{timeline}}

Head runs take longer per lane than base runs: producer 5.6 to 7.6 min against 3.3 to 3.7 (the first lane includes the build), publishers 16.2 to 16.5 min in the complete head runs against 8.5. That is the time-based warm-up (at least 2 s and up to 10 s per cell, 52 cells per producer run, 150 per publisher run) against base's fixed 50 operations; base never prints a cap line because it has no cap.

**Why r2-head2 took 110 minutes.** Its endtoend lane took 87.2 min, against 12.2 min for the same build in r1-b and 8.8 to 8.9 min for base. The extra time is not in the timed operations: the sum of all timed iterations of the endtoend lane is 81 s in r2-head2, 95 s in r1-b, 83 and 91 s in base. It is not in warm-up caps either: r2-head2 endtoend hit 5 caps (at most 5 x 10 s plus the operation), r1-b 6. It is not more rows: both have the same 25 rows and 100 cells. So about 75 minutes were spent outside the clock (initialization, reset, row writes, warm-up below the cap, dispose), and the console log has no per-line timestamps to place them. Host events from the Windows System log: no sleep or hibernate events; the session went from state 1 to 3 at 16:39:54 local on HID input (during r2-head2's publishers lane) and was unlocked at 17:11:28 local (during its endtoend lane), so the user was at the machine; the Windows time service resynchronized at 17:02:51 local. Docker Desktop's backend log keeps its 30 s heartbeat through the whole window (no gap). What took the time could not be determined.

Timed seconds per lane (sum of iterations x mean ms):

{{timed}}

**Warm-up cap hits** (`Warm-up of <cell> reached its 10 s cap`), 121 in all, only in head builds (base has no time-based warm-up). Per run and lane:

{{caps_count}}

Per cell, with the runs that hit it:

{{caps_cells}}

A line with "1 operations in the last second, 0 in the one before" (endtoend MassTransit 512 B x 1 in r1-b and r2-head2) means the first warm-up operation itself took 10 s or more (the loop only checks the clock between operations): MassTransit's delivery service starts slowly. The caps are mostly on batch-100 cells at 8192 and 51200 B, i.e. where one operation takes 15 to 500 ms and second-to-second counts of 5 to 100 operations cannot settle within 2%.

All cap lines:

{{caps_full}}

## Data quality

- **Incomplete runs.** r1-a: no endtoend, inbox-first, inbox-duplicate; publishers 131 of 150 cells, no `environment.json`. r2-head: the same lanes missing; publishers 130 of 150 cells, no `environment.json`. r3-base-1327: 74 of 138 cells. `compare_results.py` skips a lane without `environment.json`, so `reports/r1-aa-compare.md` has no publisher baseline and `reports/r2-head-vs-base-compare.md` used r2-head2 alone for publishers (its recheck r2-head was ignored there), which is why its publisher "low" values can be higher than the pooled minimum in `r2-head-vs-base.csv` (e.g. Dekaf-confirmed-raw-p16 8192 B x 100: report 947,122 B, pooled minimum 943,890 B from r2-head).
- **`compare_results.py` invocations in the scripted runs failed** (`error: unrecognized arguments: .../r1-report.md` and `r2-report.md`); the two reports under `reports/` were generated afterwards with the right arguments.
- **Warm-up confound**: head warms up by time, both base trees by 50 operations (R2 and R3). Throughput differences in producer, publishers and endtoend mix library and harness.
- **Stale text**: the head build's publishers `environment.json` still says "50 warm-up operations per cell", which is no longer what the harness does.
- **Run order**: R3 ran before R1, R8 before both; the R1 noise floor is applied to runs made earlier in the day.
- **Host not idle**: the Windows session was woken and unlocked during r2-head2 (see Timeline). Docker Desktop on WSL2; one Kafka broker and one NATS server shared the host with PostgreSQL and RabbitMQ.
- **Kafka fsync rows are two-mode**: `Confluent.Kafka-confirmed-raw-fsync-batch-p16` at batch 100 reads either about 920 msg/s or 300 to 700 msg/s, by run (r1-b 51200 B: 327 median with a 293 to 926 range), and the batch-1 cells read 64 to 66 msg/s except r1-b (40 to 46) and r3-base-1327 (51). Cross-run comparisons of these rows say more about the disk than the client.
- **Container logs**: not checked; Docker Desktop was not running when this analysis ran, so `docker logs --since/--until` on `outbox-comparisons-nats` and `outbox-comparisons-kafka` could not be executed, and whether the containers were restarted since the runs is unknown.
- **No per-line timestamps** in `all.log`; failure times are reconstructed from file modification times and librdkafka's epoch stamps.
- **Not computed**: an A/A floor for endtoend and inbox (r1-a never reached them; base2/base drift is used instead); a base for R8 from an R8-style run (5 x 40); per-sample latency distributions for read, complete, process, publishers and inbox (those lanes do not write `SortedLatencyMilliseconds`, so the p50, max and bimodality columns are empty there and the "speed modes" check uses sample throughput only).
- **Payloads**: the inbox lanes record 468 B, the others 512, 8192 and 51200 B as configured. `boundary` strings are identical across runs for every cell (no cell changed its measurement boundary between base and head).
