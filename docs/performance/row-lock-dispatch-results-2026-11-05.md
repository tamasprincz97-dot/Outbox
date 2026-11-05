# Row-lock dispatch versus the lease dispatcher (2026-11-05)

Compares the production row-lock dispatcher with the frozen lease-based library at `a35dedba77f2ec10d404e8cad983e1a2833debf6` (see `benchmarks/LeasedBaseline.props`). Both used the same `Outbox.Tuning` cases, built separately into `artifacts/tuning-baseline-build` and `artifacts/tuning-new-build`. The script, raw `samples.json`, logs, binary hashes and container list are in `artifacts/rowlock-compare` (git-ignored).

## Method

- One Windows host running client, PostgreSQL 17 and RabbitMQ 4 (containers `outbox-comparisons-pg` and `outbox-comparisons-rabbit`).
- Durable producer commits, durable classic queues, persistent mandatory confirmed publishes, and a consumer that checks every payload and id.
- Three fresh-process repetitions per build and payload entropy, in alternating order. Each process ran 10 warmups and 20 measured operations per case, in shuffled case order.
- Payloads of 512 B, 8 KiB and 128 KiB, both repetitive and high-entropy (`--random`).
- `ConcurrentBatches = 1`, Array writer and JSON codec. The tables show medians of the three runs.
- Allocation covers all managed threads, including the harness and the receiver.

One baseline process (random payloads, second repetition) crashed on its 128 KiB case, so those rows have two baseline runs. The lease build's claim returned more rows than its pooled batch could hold, and `OutboxMessageBatch.Dispose` then indexed past the array. A likely cause is PostgreSQL re-running the `id IN (SELECT … LIMIT … FOR UPDATE SKIP LOCKED)` subquery inside the claim `UPDATE`; this was not confirmed. The row-lock read is a plain `SELECT … LIMIT`, so it cannot return more than the limit. Separately, `Add` now increments its count only after a successful store.

## Results

Case names follow the baseline harness: `claim-p{parallelism}-b{batch}`, where `group4` means four producer transactions are drained per operation. In the new build the same names run the row-lock dispatcher.

| payload | case | bytes | msg/s lease | msg/s row-lock | change | p95 ms lease | row-lock | alloc B/msg lease | row-lock | WAL B/msg lease | row-lock |
|---|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| repetitive | p32-b1 | 512 | 181 | 223 | +23% | 6.0 | 4.7 | 13554 | 14954 | 2063 | 1262 |
| repetitive | p32-b1 | 8192 | 195 | 239 | +23% | 5.4 | 4.4 | 27452 | 28214 | 1300 | 897 |
| repetitive | p32-b1 | 131072 | 140 | 155 | +11% | 7.7 | 7.0 | 273700 | 274420 | 4761 | 2287 |
| repetitive | p32-b100 | 512 | 5979 | 6761 | +13% | 18.1 | 16.4 | 5030 | 5022 | 2764 | 1799 |
| repetitive | p32-b100 | 8192 | 4467 | 4679 | +5% | 24.7 | 24.1 | 20246 | 20290 | 1595 | 1026 |
| repetitive | p32-b100 | 131072 | 538 | 602 | +12% | 205.8 | 180.0 | 283247 | 284594 | 5928 | 3898 |
| repetitive | p32-b100-group4 | 512 | 5902 | 6577 | +11% | 73.8 | 66.9 | 5117 | 5099 | 2796 | 1808 |
| repetitive | p32-b100-group4 | 8192 | 4566 | 4676 | +2% | 97.2 | 89.3 | 21247 | 21276 | 1639 | 1047 |
| repetitive | p32-b100-group4 | 131072 | 572 | 549 | -4% | 745.9 | 979.6 | 290849 | 293050 | 5947 | 3906 |
| repetitive | p4-b100 | 512 | 2324 | 2432 | +5% | 45.4 | 45.9 | 4781 | 4807 | 2764 | 1797 |
| repetitive | p4-b100 | 8192 | 2669 | 2695 | +1% | 39.7 | 38.8 | 20210 | 20227 | 1592 | 1024 |
| repetitive | p4-b100 | 131072 | 556 | 531 | -4% | 189.7 | 206.9 | 266661 | 266607 | 5928 | 3898 |
| random | p32-b1 | 512 | 178 | 221 | +24% | 6.1 | 4.8 | 14305 | 15370 | 2117 | 1308 |
| random | p32-b1 | 8192 | 197 | 240 | +22% | 5.3 | 4.3 | 27350 | 28023 | 10526 | 10270 |
| random | p32-b1 | 131072 | 111 | 121 | +8% | 9.7 | 9.1 | 274209 | 274636 | 152585 | 152330 |
| random | p32-b100 | 512 | 6470 | 6859 | +6% | 16.7 | 16.3 | 5110 | 5160 | 2900 | 1882 |
| random | p32-b100 | 8192 | 2868 | 3025 | +5% | 36.9 | 35.8 | 20473 | 21080 | 10628 | 10267 |
| random | p32-b100 | 131072 | 294 | 283 | -4% | 370.0 | 403.2 | 306711 | 302111 | 152789 | 152112 |
| random | p32-b100-group4 | 512 | 6172 | 6772 | +10% | 71.9 | 68.7 | 5088 | 5113 | 2928 | 1895 |
| random | p32-b100-group4 | 8192 | 2922 | 2883 | -1% | 144.9 | 151.9 | 21636 | 21669 | 10680 | 10278 |
| random | p32-b100-group4 | 131072 | 289 | 242 | -16% | 1510.4 | 1904.9 | 293577 | 295807 | 152645 | 152450 |
| random | p4-b100 | 512 | 2507 | 2439 | -3% | 46.6 | 42.6 | 4795 | 4821 | 2898 | 1880 |
| random | p4-b100 | 8192 | 2054 | 2098 | +2% | 51.7 | 51.2 | 20399 | 20426 | 10626 | 10266 |
| random | p4-b100 | 131072 | 284 | 284 | 0% | 377.7 | 400.0 | 266754 | 266747 | 152462 | 152095 |

## Reading

- **Single-message batches** are 8% to 24% faster with lower p95 at every size. One message now costs a read and one save commit, where the lease build paid a claim commit, then a completion commit.
- **WAL per message** fell by about 35% for small and repetitive payloads (about 1 KB less per message), because no claim `UPDATE` is written. For large high-entropy payloads the stored payload dominates, so the saving is under 1%.
- **Batch 100** throughput ranges from −4% to +13% at 512 B and 8 KiB. With three runs, gaps of a few percent are within noise.
- **128 KiB batches of 100** are the weak spot: −4% to −16% throughput and higher p95 in the `group4` and `p4` cases. Each batch now holds its connection and transaction while 12.8 MB of payload is published, and the sequential `group4` drain leaves no other batch to overlap that wait. This was measured only with `ConcurrentBatches = 1`; the lease build had no overlapping equivalent to pair with.
- **Managed allocation per message** is within about 3% at batch 100. At batch 1 it is up to 10% higher, because the save builds a new `NpgsqlBatch` and copies the confirmed ids. These are the remaining allocation candidates; neither pool was added before measuring.

## Not covered

Not measured: overlapping batches against an equivalent baseline, quorum queues, slow confirms, connection-pool pressure from many workers, transaction age under broker stalls, sustained load, or failover. One host cannot predict production. The correctness checks are the integration tests, not this run.
