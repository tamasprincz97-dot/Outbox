# Second-pass reanalysis (null)

Lane B stall rule for sections 2 and 3: **s2c**.

## 1. Lane B disturbances, screen failures and WAL sync

Screen failures per arm at the final rate (rounds + A/A, final attempts). The reference arm cannot fail at the final rate by construction (a failure steps the rate down), so its cell is not a failure rate:

| Transport | Rate | n10-bcl | n10-shared | n10-shared#2 | n11-bcl | n11-shared |
| --- | --- | --- | --- | --- | --- | --- |
| dekaf | 1500 | 0/7 | 0/7 (ref.) | 0/7 (ref.) | 0/7 | 0/7 |
| nats | 3000 | 0/7 | 0/7 (ref.) | 0/7 (ref.) | 0/7 | 0/7 |

All lane B runs (every rate, phase and attempt): 92, failed the screen 6.

### The rules side by side

| Rule | Flagged | Flagged but pass the screen | Of them A/A runs |
| --- | --- | --- | --- |
| s2c | 18 | 12 | 0 |
| screen | 6 | 0 | 0 |
| p99 | 11 | 5 | 0 |
| wal | 10 | 4 | 0 |

Producer-commit p99 splits the runs with an empty gap: 74 runs at or below 19.9 ms, 18 at or above 20.4 ms; 6 runs dropped offers.

| Run | Transport | Rate | Phase | Arm | Screen | p99 ms | Prod.-commit p99 | Dropped | 1st/2nd half p99 | Sched. lag p99 | ms/WAL sync |
| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |
| 0039 | nats | 3000 | round1 | n10-bcl | pass | 51.3 | 50.4 | 0 | 43.4 / 56.4 | 4.4 | 1.53 |
| 0040 | nats | 3000 | round1 | n11-bcl | pass | 64.9 | 52.9 | 0 | 66.9 / 61.2 | 4.4 | 2.94 |
| 0041 | nats | 3000 | round1 | n10-shared | FAIL | 110.2 | 1944.9 | 11980 | 107.2 / 103.2 | 4.4 | 13.71 |
| 0042 | nats | 3000 | round1 | n11-shared | FAIL | 116.3 | 1779.2 | 12060 | 112.8 / 125.3 | 4.3 | 13.15 |
| 0048 | nats | 3000 | round2 | n10-shared | pass | 18.7 | 24.4 | 0 | 13.7 / 22.9 | 4.4 | 0.81 |
| 0050 | nats | 3000 | round2 | n11-shared | pass | 14.0 | 20.4 | 0 | 14.9 / 12.9 | 4.4 | 0.81 |
| 0052 | nats | 3000 | round2 | n10-shared | pass | 40.8 | 52.4 | 0 | 15.4 / 47.0 | 4.4 | 0.98 |
| 0059 | nats | 3000 | round3 | n11-bcl | pass | 12.8 | 20.4 | 0 | 12.4 / 13.1 | 4.4 | 0.80 |
| 0061 | nats | 3000 | round4 | n10-shared | pass | 13.3 | 21.2 | 0 | 14.1 / 12.2 | 4.4 | 0.81 |
| 0063 | nats | 3000 | round4 | n11-shared | pass | 45.2 | 77.2 | 0 | 13.8 / 50.7 | 4.4 | 1.01 |
| 0070 | nats | 3000 | round5 | n10-shared#2 | pass | 18.5 | 34.0 | 0 | 17.6 / 19.5 | 4.4 | 0.81 |
| 0071 | nats | 3000 | round5 | n10-bcl | pass | 15.6 | 24.7 | 0 | 15.7 / 15.5 | 4.4 | 0.81 |
| 0072 | nats | 3000 | round5 | n10-shared | pass | 13.6 | 20.7 | 0 | 14.1 / 13.0 | 4.4 | 0.81 |
| 0074 | nats | 3000 | round5 | n10-bcl | pass | 58.6 | 69.6 | 0 | 51.5 / 62.0 | 4.3 | 1.88 |
| 0132 | dekaf | 1500 | round2 | n11-bcl | FAIL | 52.5 | 1216.4 | 1150 | 28.8 / 58.6 | 4.4 | 1.69 |
| 0140 | dekaf | 1500 | round3 | n11-bcl | FAIL | 55.5 | 1234.1 | 1190 | 28.2 / 70.2 | 4.4 | 1.45 |
| 0150 | dekaf | 1500 | round5 | n11-shared | FAIL | 58.1 | 1261.1 | 1200 | 34.3 / 64.2 | 4.4 | 1.41 |
| 0159 | dekaf | 1500 | round7 | n10-shared#2 | FAIL | 56.7 | 1253.0 | 1210 | 11.4 / 78.9 | 3.9 | 1.24 |

ms/WAL sync median: passing 0.77 (max 2.94, run 0040), failed 1.57, session 0.79.

| Threshold | Failures flagged | Passing runs flagged | Flagged among p99 <= 15 ms |
| --- | --- | --- | --- |
| > 1.0 ms | 6/6 | 4/86 | 0/78 |
| > 1.3 x session median (1.03 ms) | 6/6 | 3/86 | 0/78 |

### Disturbance episodes (rule s2c: consecutive disturbed runs in sequence order)

| # | Transport | Runs | Length | Max prod.-commit p99 | Escalates | Arms |
| --- | --- | --- | --- | --- | --- | --- |
| 1 | dekaf | 0132-0132 | 1 | 1216.4 | - | n11-bcl |
| 2 | dekaf | 0140-0140 | 1 | 1234.1 | - | n11-bcl |
| 3 | dekaf | 0150-0150 | 1 | 1261.1 | - | n11-shared |
| 4 | dekaf | 0159-0159 | 1 | 1253.0 | - | n10-shared#2 |
| 5 | nats | 0039-0042 | 4 | 1944.9 | yes | n10-bcl, n11-bcl, n10-shared, n11-shared |
| 6 | nats | 0048-0048 | 1 | 24.4 | - | n10-shared |
| 7 | nats | 0050-0050 | 1 | 20.4 | - | n11-shared |
| 8 | nats | 0052-0052 | 1 | 52.4 | - | n10-shared |
| 9 | nats | 0059-0059 | 1 | 20.4 | - | n11-bcl |
| 10 | nats | 0061-0061 | 1 | 21.2 | - | n10-shared |
| 11 | nats | 0063-0063 | 1 | 77.2 | - | n11-shared |
| 12 | nats | 0070-0072 | 3 | 34.0 | no | n10-shared#2, n10-bcl, n10-shared |
| 13 | nats | 0074-0074 | 1 | 69.6 | - | n10-bcl |

| Transport | Runs | Disturbed | Runs test: runs (expected) | p (clustering, exact) | P(disturbed \| previous disturbed) | Base rate |
| --- | --- | --- | --- | --- | --- | --- |
| dekaf | 42 | 4 | 9 (8.2) | 1.0000 | 0.00 | 0.10 |
| nats | 50 | 14 | 19 (21.2) | 0.2817 | 0.36 | 0.28 |
| all | 92 | 18 | - | - | 0.28 | 0.20 |

## 2. Paired effects (arm - against), all pairs vs undisturbed pairs (rule: s2c)

Columns per block: HL | exact interval (level) | signed-rank p | signs | min..max | n. Exact intervals are Walsh intervals for the HL estimate (95.3% at n = 7); "n too small" below a 90% achieved level. Dropped = run ids removed by the rule. Rel. = median of undisturbed arm/against - 1. Lane A is never filtered.

### C1: n11-shared - n11-bcl

| Transport | Metric | All: HL | exact interval (level) | signed-rank p | signs | min..max | n | Undisturbed: HL | exact interval (level) | signed-rank p | signs | min..max | n | Dropped | Rel. |
| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |
| dekaf | A alloc B/msg (primary) | -0.1 | [-0.5, +0.2] 95.3% | 0.578 | 3+/4- | -0.7..+0.4 | 7 | (not filtered) | | | | | | - | - |
| dekaf | A CPU us/msg | +0.6 | [-1.4, +1.7] 95.3% | 0.578 | 5+/2- | -3.5..+2.3 | 7 | (not filtered) | | | | | | - | - |
| dekaf | A throughput msg/s | +294.8 | [-279.2, +762.3] 95.3% | 0.297 | 5+/2- | -607.0..+934.7 | 7 | (not filtered) | | | | | | - | - |
| dekaf | B p99 ms | -0.3 | [-0.5, +0.0] 95.3% | 0.109 | 2+/5- | -0.6..+0.2 | 7 | -0.3 | [-0.5, +0.0] 95.3% | 0.109 | 2+/5- | -0.6..+0.2 | 7 | - | -2.9% |
| dekaf | B gen0 | +0.0 | [+0.0, +0.0] 95.3% | 1.000 | 0+/0- | +0.0..+0.0 | 7 | +0.0 | [+0.0, +0.0] 95.3% | 1.000 | 0+/0- | +0.0..+0.0 | 7 | - | +0.0% |
| dekaf | B GC pause ms | +0.4 | [+0.1, +0.7] 95.3% | 0.016 | 7+/0- | +0.0..+0.9 | 7 | +0.4 | [+0.1, +0.7] 95.3% | 0.016 | 7+/0- | +0.0..+0.9 | 7 | - | +1.4% |
| dekaf | B CPU us/msg (whole process) | -1.4 | [-14.2, +13.2] 95.3% | 0.812 | 3+/4- | -14.8..+25.6 | 7 | -1.4 | [-14.2, +13.2] 95.3% | 0.812 | 3+/4- | -14.8..+25.6 | 7 | - | -0.3% |
| dekaf | B alloc B/msg (whole process, info) | -3.1 | [-25.3, +32.4] 95.3% | 0.938 | 2+/5- | -26.3..+35.1 | 7 | -3.1 | [-25.3, +32.4] 95.3% | 0.938 | 2+/5- | -26.3..+35.1 | 7 | - | -0.0% |
| nats | A alloc B/msg (primary) | +1.2 | [-15.1, +28.5] 95.3% | 0.812 | 4+/3- | -28.5..+28.5 | 7 | (not filtered) | | | | | | - | - |
| nats | A CPU us/msg | -0.7 | [-6.2, +3.5] 95.3% | 0.812 | 4+/3- | -8.0..+4.3 | 7 | (not filtered) | | | | | | - | - |
| nats | A throughput msg/s | -490.5 | [-4744.6, +2088.7] 95.3% | 0.688 | 3+/4- | -8545.3..+4050.1 | 7 | (not filtered) | | | | | | - | - |
| nats | B p99 ms | +0.3 | [-0.1, +1.8] 95.3% | 0.297 | 5+/2- | -0.3..+3.1 | 7 | +0.3 | [-0.1, +1.8] 95.3% | 0.297 | 5+/2- | -0.3..+3.1 | 7 | - | +0.9% |
| nats | B gen0 | +0.0 | [-1.0, +1.0] 95.3% | 1.000 | 2+/3- | -1.0..+1.0 | 7 | +0.0 | [-1.0, +1.0] 95.3% | 1.000 | 2+/3- | -1.0..+1.0 | 7 | - | +0.0% |
| nats | B GC pause ms | -1.0 | [-3.3, +0.3] 95.3% | 0.109 | 1+/6- | -5.3..+1.0 | 7 | -1.0 | [-3.3, +0.3] 95.3% | 0.109 | 1+/6- | -5.3..+1.0 | 7 | - | -1.1% |
| nats | B CPU us/msg (whole process) | -9.1 | [-27.4, +11.7] 95.3% | 0.375 | 3+/4- | -29.8..+19.7 | 7 | -9.1 | [-27.4, +11.7] 95.3% | 0.375 | 3+/4- | -29.8..+19.7 | 7 | - | -2.1% |
| nats | B alloc B/msg (whole process, info) | -37.4 | [-119.8, +90.2] 95.3% | 0.469 | 2+/5- | -134.7..+95.4 | 7 | -37.4 | [-119.8, +90.2] 95.3% | 0.469 | 2+/5- | -134.7..+95.4 | 7 | - | -0.1% |

### C2: n11-shared - n10-shared

| Transport | Metric | All: HL | exact interval (level) | signed-rank p | signs | min..max | n | Undisturbed: HL | exact interval (level) | signed-rank p | signs | min..max | n | Dropped | Rel. |
| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |
| dekaf | A alloc B/msg (primary) | -0.2 | [-0.4, +0.1] 95.3% | 0.156 | 1+/6- | -0.5..+0.4 | 7 | (not filtered) | | | | | | - | - |
| dekaf | A CPU us/msg | -0.4 | [-1.1, +1.5] 95.3% | 0.578 | 3+/4- | -1.3..+3.0 | 7 | (not filtered) | | | | | | - | - |
| dekaf | A throughput msg/s | -149.1 | [-516.7, +314.3] 95.3% | 0.812 | 4+/3- | -587.2..+553.7 | 7 | (not filtered) | | | | | | - | - |
| dekaf | B p99 ms | -0.3 | [-1.5, +0.1] 95.3% | 0.156 | 2+/5- | -2.5..+0.3 | 7 | -0.3 | [-1.5, +0.1] 95.3% | 0.156 | 2+/5- | -2.5..+0.3 | 7 | - | -2.5% |
| dekaf | B gen0 | +0.0 | [+0.0, +0.0] 95.3% | 1.000 | 0+/0- | +0.0..+0.0 | 7 | +0.0 | [+0.0, +0.0] 95.3% | 1.000 | 0+/0- | +0.0..+0.0 | 7 | - | +0.0% |
| dekaf | B GC pause ms | +0.7 | [-0.1, +1.6] 95.3% | 0.094 | 5+/1- | -0.1..+2.2 | 7 | +0.7 | [-0.1, +1.6] 95.3% | 0.094 | 5+/1- | -0.1..+2.2 | 7 | - | +2.0% |
| dekaf | B CPU us/msg (whole process) | -1.9 | [-6.9, +1.6] 95.3% | 0.156 | 1+/6- | -10.6..+3.5 | 7 | -1.9 | [-6.9, +1.6] 95.3% | 0.156 | 1+/6- | -10.6..+3.5 | 7 | - | -0.1% |
| dekaf | B alloc B/msg (whole process, info) | +22.3 | [+13.2, +34.0] 95.3% | 0.016 | 7+/0- | +7.8..+41.7 | 7 | +22.3 | [+13.2, +34.0] 95.3% | 0.016 | 7+/0- | +7.8..+41.7 | 7 | - | +0.1% |
| nats | A alloc B/msg (primary) | -0.8 | [-58.2, +43.1] 95.3% | 1.000 | 3+/4- | -69.0..+70.5 | 7 | (not filtered) | | | | | | - | - |
| nats | A CPU us/msg | +0.4 | [-5.7, +6.7] 95.3% | 0.938 | 3+/4- | -7.8..+8.6 | 7 | (not filtered) | | | | | | - | - |
| nats | A throughput msg/s | -582.4 | [-6243.4, +4696.5] 95.3% | 0.688 | 2+/5- | -11330.9..+9556.2 | 7 | (not filtered) | | | | | | - | - |
| nats | B p99 ms | +0.4 | [-0.7, +2.0] 95.3% | 0.578 | 5+/2- | -1.8..+3.4 | 7 | +0.4 | [-0.7, +2.0] 95.3% | 0.578 | 5+/2- | -1.8..+3.4 | 7 | - | +4.4% |
| nats | B gen0 | +0.0 | [-1.0, +1.0] 95.3% | 1.000 | 1+/2- | -2.0..+2.0 | 7 | +0.0 | [-1.0, +1.0] 95.3% | 1.000 | 1+/2- | -2.0..+2.0 | 7 | - | +0.0% |
| nats | B GC pause ms | -0.6 | [-4.2, +3.2] 95.3% | 0.688 | 4+/3- | -4.9..+3.6 | 7 | -0.6 | [-4.2, +3.2] 95.3% | 0.688 | 4+/3- | -4.9..+3.6 | 7 | - | +2.0% |
| nats | B CPU us/msg (whole process) | -3.3 | [-15.1, +12.9] 95.3% | 0.578 | 2+/5- | -23.1..+15.6 | 7 | -3.3 | [-15.1, +12.9] 95.3% | 0.578 | 2+/5- | -23.1..+15.6 | 7 | - | -0.4% |
| nats | B alloc B/msg (whole process, info) | -10.2 | [-84.6, +47.5] 95.3% | 0.469 | 2+/5- | -122.0..+48.1 | 7 | -10.2 | [-84.6, +47.5] 95.3% | 0.469 | 2+/5- | -122.0..+48.1 | 7 | - | -0.0% |

### C3: ra-keep - n11-shared

not applicable: ra-keep has no rounds in this session

### C4: ra-all - n11-shared

not applicable: ra-all has no rounds in this session

### C5: ra-keep-pubra - ra-keep

not applicable: ra-keep-pubra has no rounds in this session

### ra-all - ra-keep-pubra: ra-all - ra-keep-pubra

not applicable: ra-all has no rounds in this session

## 2b. Arm-effects model for lane B (undisturbed final-rate rounds, rule s2c)

Least squares of value on arm (cell means), pooled-SD t interval (95%); "+ round" adds round terms. Rank-sum p is the exact two-sided Wilcoxon rank-sum of the two arms' undisturbed values. Adjusted columns subtract slope x (difference in mean commits per message), with the slope fitted on undisturbed runs and on all final-rate rounds; for cross-runtime contrasts (n11 - n10, C2) commits per message is a mediator, so read the unadjusted value. "+ wal" adds msPerWalSync as a covariate.

### dekaf alloc B/msg

n per arm: n10-bcl 7, n10-shared 7, n11-bcl 7, n11-shared 7, ra-all 0, ra-keep 0, ra-keep-pubra 0, n10-shared#2 7. Residual SD 16.5 (df 30); with round terms 16.1 (df 24); residual lag-1 autocorrelation in sequence order +0.26; commits-per-message slope: undisturbed 2,603, all runs 2,603.

| Contrast | Estimate [95% CI] | + round | Rank-sum p | Adj. (undist. slope) | Adj. (all-run slope) | + wal | n |
| --- | --- | --- | --- | --- | --- | --- | --- |
| C1 n11-shared - n11-bcl | -1.3 [-19.3, +16.7] | -1.3 [-19.1, +16.4] | 0.8048 | -2.7 | -2.7 | -0.4 [-18.4, +17.5] | 7/7 |
| C2 n11-shared - n10-shared | +22.8 [+4.8, +40.8] | +22.8 [+5.1, +40.6] | 0.0111 | +21.4 (mediator) | +21.4 (mediator) | +23.0 [+5.1, +40.8] | 7/7 |
| C3 | no data | | | | | | |
| C4 | no data | | | | | | |
| C5 | no data | | | | | | |
| ra-all - ra-keep-pubra | no data | | | | | | |
| n11-bcl - n10-bcl | +20.3 [+2.3, +38.3] | +20.3 [+2.6, +38.1] | 0.0973 | +20.2 (mediator) | +20.2 (mediator) | +23.2 [+4.7, +41.8] | 7/7 |

### nats alloc B/msg

n per arm: n10-bcl 7, n10-shared 7, n11-bcl 7, n11-shared 7, ra-all 0, ra-keep 0, ra-keep-pubra 0, n10-shared#2 7. Residual SD 59.2 (df 30); with round terms 58.9 (df 24); residual lag-1 autocorrelation in sequence order -0.20; commits-per-message slope: undisturbed 1,978, all runs 1,978.

| Contrast | Estimate [95% CI] | + round | Rank-sum p | Adj. (undist. slope) | Adj. (all-run slope) | + wal | n |
| --- | --- | --- | --- | --- | --- | --- | --- |
| C1 n11-shared - n11-bcl | -31.8 [-96.4, +32.9] | -31.8 [-96.8, +33.2] | 0.5350 | -4.9 | -4.9 | -30.6 [-96.4, +35.2] | 7/7 |
| C2 n11-shared - n10-shared | -18.1 [-82.7, +46.6] | -18.1 [-83.1, +46.9] | 0.5350 | -3.5 (mediator) | -3.5 (mediator) | -16.9 [-82.7, +48.9] | 7/7 |
| C3 | no data | | | | | | |
| C4 | no data | | | | | | |
| C5 | no data | | | | | | |
| ra-all - ra-keep-pubra | no data | | | | | | |
| n11-bcl - n10-bcl | +10.3 [-54.3, +75.0] | +10.3 [-54.7, +75.3] | 0.8048 | -0.2 (mediator) | -0.2 (mediator) | +9.4 [-56.4, +75.1] | 7/7 |

### dekaf CPU us/msg

n per arm: n10-bcl 7, n10-shared 7, n11-bcl 7, n11-shared 7, ra-all 0, ra-keep 0, ra-keep-pubra 0, n10-shared#2 7. Residual SD 6.3 (df 30); with round terms 6.7 (df 24); residual lag-1 autocorrelation in sequence order -0.05; commits-per-message slope: undisturbed -175, all runs -175.

| Contrast | Estimate [95% CI] | + round | Rank-sum p | Adj. (undist. slope) | Adj. (all-run slope) | + wal | n |
| --- | --- | --- | --- | --- | --- | --- | --- |
| C1 n11-shared - n11-bcl | -0.2 [-7.0, +6.7] | -0.2 [-7.6, +7.2] | 0.4557 | -0.1 | -0.1 | +0.1 [-6.8, +7.0] | 7/7 |
| C2 n11-shared - n10-shared | -2.5 [-9.4, +4.3] | -2.5 [-9.9, +4.9] | 0.4557 | -2.4 (mediator) | -2.4 (mediator) | -2.5 [-9.4, +4.4] | 7/7 |
| C3 | no data | | | | | | |
| C4 | no data | | | | | | |
| C5 | no data | | | | | | |
| ra-all - ra-keep-pubra | no data | | | | | | |
| n11-bcl - n10-bcl | -4.2 [-11.1, +2.6] | -4.2 [-11.6, +3.2] | 0.9015 | -4.2 (mediator) | -4.2 (mediator) | -3.4 [-10.6, +3.7] | 7/7 |

### nats CPU us/msg

n per arm: n10-bcl 7, n10-shared 7, n11-bcl 7, n11-shared 7, ra-all 0, ra-keep 0, ra-keep-pubra 0, n10-shared#2 7. Residual SD 13.2 (df 30); with round terms 13.3 (df 24); residual lag-1 autocorrelation in sequence order -0.15; commits-per-message slope: undisturbed 342, all runs 342.

| Contrast | Estimate [95% CI] | + round | Rank-sum p | Adj. (undist. slope) | Adj. (all-run slope) | + wal | n |
| --- | --- | --- | --- | --- | --- | --- | --- |
| C1 n11-shared - n11-bcl | -9.0 [-23.4, +5.4] | -9.0 [-23.7, +5.6] | 0.2593 | -4.4 | -4.4 | -9.0 [-23.7, +5.7] | 7/7 |
| C2 n11-shared - n10-shared | -2.8 [-17.2, +11.6] | -2.8 [-17.5, +11.8] | 0.8048 | -0.3 (mediator) | -0.3 (mediator) | -2.8 [-17.5, +11.9] | 7/7 |
| C3 | no data | | | | | | |
| C4 | no data | | | | | | |
| C5 | no data | | | | | | |
| ra-all - ra-keep-pubra | no data | | | | | | |
| n11-bcl - n10-bcl | -1.1 [-15.4, +13.3] | -1.1 [-15.7, +13.6] | 0.9015 | -2.9 (mediator) | -2.9 (mediator) | -1.1 [-15.7, +13.6] | 7/7 |

## 3. Undisturbed lane B medians (final rate, rounds, rule: s2c)

| Transport | Arm | n | alloc B/msg | CPU us/msg | p99 ms | commits/msg | inbox mean group |
| --- | --- | --- | --- | --- | --- | --- | --- |
| dekaf | n10-bcl | 7 | 29,164 | 687.0 | 10.56 | 0.668 | 7.79 |
| dekaf | n10-shared | 7 | 29,157 | 684.9 | 10.89 | 0.667 | 7.80 |
| dekaf | n10-shared#2 | 7 | 29,180 | 683.5 | 10.72 | 0.667 | 7.81 |
| dekaf | n11-bcl | 7 | 29,180 | 686.8 | 10.77 | 0.668 | 7.79 |
| dekaf | n11-shared | 7 | 29,178 | 684.5 | 10.44 | 0.667 | 7.80 |
| nats | n10-bcl | 7 | 34,922 | 816.4 | 13.26 | 1.058 | 2.92 |
| nats | n10-shared | 7 | 34,942 | 809.4 | 12.29 | 1.060 | 2.91 |
| nats | n10-shared#2 | 7 | 34,989 | 820.5 | 12.47 | 1.069 | 2.88 |
| nats | n11-bcl | 7 | 34,934 | 820.5 | 12.93 | 1.064 | 2.89 |
| nats | n11-shared | 7 | 34,928 | 806.3 | 12.74 | 1.053 | 2.94 |

## 4. Lane A CPU us/msg per round, .NET 10 vs .NET 11

### dekaf

| Arm | r1 | r2 | r3 | r4 | r5 | r6 | r7 |
| --- | --- | --- | --- | --- | --- | --- | --- |
| n10-bcl | 60.4 | 60.3 | 59.7 | 61.8 | 61.0 | 62.2 | 59.1 |
| n10-shared | 64.2 | 60.5 | 60.4 | 59.6 | 61.7 | 60.6 | 63.2 |
| n11-bcl | 63.8 | 59.7 | 63.4 | 60.2 | 60.2 | 60.2 | 60.6 |
| n11-shared | 63.1 | 60.8 | 60.0 | 62.6 | 60.8 | 60.8 | 61.9 |

| Pair | HL | exact interval (level) | signed-rank p | signs | min..max | n |
| --- | --- | --- | --- | --- | --- | --- |
| n11-bcl - n10-bcl | +0.5 | [-1.6, +3.3] 95.3% | 0.812 | 3+/4- | -2.1..+3.8 | 7 |
| n11-shared - n10-shared | -0.4 | [-1.1, +1.5] 95.3% | 0.578 | 3+/4- | -1.3..+3.0 | 7 |

### nats

| Arm | r1 | r2 | r3 | r4 | r5 | r6 | r7 |
| --- | --- | --- | --- | --- | --- | --- | --- |
| n10-bcl | 77.5 | 81.3 | 79.4 | 80.2 | 81.0 | 78.7 | 72.7 |
| n10-shared | 75.5 | 72.0 | 84.3 | 80.0 | 83.7 | 80.9 | 80.9 |
| n11-bcl | 78.7 | 80.1 | 82.6 | 80.9 | 86.1 | 80.0 | 78.1 |
| n11-shared | 82.2 | 80.6 | 76.5 | 80.0 | 78.0 | 84.3 | 78.3 |

| Pair | HL | exact interval (level) | signed-rank p | signs | min..max | n |
| --- | --- | --- | --- | --- | --- | --- |
| n11-bcl - n10-bcl | +2.1 | [-0.1, +5.1] 95.3% | 0.078 | 6+/1- | -1.3..+5.4 | 7 |
| n11-shared - n10-shared | +0.4 | [-5.7, +6.7] 95.3% | 0.938 | 3+/4- | -7.8..+8.6 | 7 |

## 4b. Lane A batch-1 rows, per-sample CPU and outlier samples

Batch-1 rows: one message per dispatch (allocation and CPU per dispatch, round trip = mean ms per dispatch), median of the run's five samples, paired by round. matrix.py's summary drops these rows.

### Batch 1: alloc B/dispatch

| Contrast | Transport | HL | exact interval (level) | signed-rank p | signs | min..max | n | Rel. median |
| --- | --- | --- | --- | --- | --- | --- | --- | --- |
| C1 n11-shared - n11-bcl | dekaf | -7 | [-36, +21] 95.3% | 0.547 | 4+/3- | -41..+21 | 7 | +0.1% |
| C1 n11-shared - n11-bcl | nats | +11 | [+5, +29] 95.3% | 0.031 | 6+/0- | +0..+46 | 7 | +0.1% |
| C2 n11-shared - n10-shared | dekaf | -11 | [-80, +20] 95.3% | 0.375 | 1+/3- | -118..+41 | 7 | +0.0% |
| C2 n11-shared - n10-shared | nats | +11 | [+0, +31] 95.3% | 0.078 | 6+/1- | -10..+31 | 7 | +0.1% |
| n11-bcl - n10-bcl | dekaf | +5 | [-40, +41] 95.3% | 0.625 | 4+/1- | -80..+72 | 7 | +0.1% |
| n11-bcl - n10-bcl | nats | -13 | [-25, +0] 95.3% | 0.062 | 0+/5- | -31..+0 | 7 | -0.1% |

### Batch 1: round trip ms

| Contrast | Transport | HL | exact interval (level) | signed-rank p | signs | min..max | n | Rel. median |
| --- | --- | --- | --- | --- | --- | --- | --- | --- |
| C1 n11-shared - n11-bcl | dekaf | -0.0044 | [-0.0250, +0.0058] 95.3% | 0.578 | 3+/4- | -0.0283..+0.0074 | 7 | -0.9% |
| C1 n11-shared - n11-bcl | nats | -0.0032 | [-0.0109, +0.0051] 95.3% | 0.375 | 3+/4- | -0.0111..+0.0079 | 7 | -0.7% |
| C2 n11-shared - n10-shared | dekaf | -0.0203 | [-0.0862, +0.0061] 95.3% | 0.156 | 2+/5- | -0.1516..+0.0062 | 7 | -3.9% |
| C2 n11-shared - n10-shared | nats | -0.0057 | [-0.0193, +0.0047] 95.3% | 0.297 | 2+/5- | -0.0206..+0.0096 | 7 | -0.8% |
| n11-bcl - n10-bcl | dekaf | -0.0048 | [-0.1040, +0.0211] 95.3% | 0.812 | 4+/3- | -0.1974..+0.0219 | 7 | +0.2% |
| n11-bcl - n10-bcl | nats | +0.0008 | [-0.0144, +0.0169] 95.3% | 0.938 | 3+/4- | -0.0249..+0.0261 | 7 | -0.2% |

### Batch 1: CPU us/dispatch

| Contrast | Transport | HL | exact interval (level) | signed-rank p | signs | min..max | n | Rel. median |
| --- | --- | --- | --- | --- | --- | --- | --- | --- |
| C1 n11-shared - n11-bcl | dekaf | +6.9 | [-8.2, +19.0] 95.3% | 0.219 | 4+/3- | -12.7..+19.2 | 7 | +3.1% |
| C1 n11-shared - n11-bcl | nats | -1.9 | [-12.4, +7.4] 95.3% | 0.938 | 4+/3- | -14.8..+7.6 | 7 | +0.6% |
| C2 n11-shared - n10-shared | dekaf | -6.2 | [-90.5, +15.4] 95.3% | 0.578 | 3+/4- | -163.4..+19.4 | 7 | -0.1% |
| C2 n11-shared - n10-shared | nats | -9.1 | [-22.9, +2.4] 95.3% | 0.156 | 2+/5- | -23.4..+4.9 | 7 | -1.8% |
| n11-bcl - n10-bcl | dekaf | -12.9 | [-149.2, +6.4] 95.3% | 0.219 | 3+/4- | -278.4..+9.5 | 7 | -3.0% |
| n11-bcl - n10-bcl | nats | +13.3 | [-0.1, +27.8] 95.3% | 0.078 | 6+/1- | -12.8..+29.9 | 7 | +3.3% |

### Lane A CPU per run under three statistics (batch 100, us/msg)

Burst = a sample above 1.2 x the run's minimum sample. Statistics: median of the five samples (the summary), minimum, and median of the non-burst samples.

| Transport | Runs | Runs with a burst | Bursts by sample index | Burst size (median, us/msg) | Run seconds (min..max) | Shortest runs (median CPU us/msg) |
| --- | --- | --- | --- | --- | --- | --- |
| dekaf | 36 | 34 | 1: 2, 2: 31, 3: 4, 4: 3 | +38.8 | 9..23 | 0099 n11-shared (60.0), 0101 n10-shared (60.4), 0102 n10-bcl (59.7), 0115 n10-shared#2 (60.2), 0116 n11-bcl (60.2), 0117 n11-shared (60.8), 0118 n11-bcl (60.6) |
| nats | 36 | 27 | 1: 2, 2: 20, 3: 7, 4: 1 | +40.1 | 7..17 | 0030 n11-bcl (80.0) |

| Pair | Transport | Statistic | HL | exact interval (level) | signed-rank p | signs | min..max | n |
| --- | --- | --- | --- | --- | --- | --- | --- | --- |
| n11-bcl - n10-bcl | dekaf | median | +0.53 | [-1.58, +3.33] 95.3% | 0.812 | 3+/4- | -2.06..+3.75 | 7 |
| n11-bcl - n10-bcl | dekaf | min | +0.08 | [-1.10, +1.42] 95.3% | 0.938 | 4+/3- | -1.39..+2.16 | 7 |
| n11-bcl - n10-bcl | dekaf | non-burst median | -0.09 | [-1.22, +1.90] 95.3% | 1.000 | 3+/4- | -1.61..+3.55 | 7 |
| n11-bcl - n10-bcl | nats | median | +2.15 | [-0.07, +5.08] 95.3% | 0.078 | 6+/1- | -1.26..+5.45 | 7 |
| n11-bcl - n10-bcl | nats | min | +2.60 | [+0.07, +4.97] 95.3% | 0.047 | 6+/1- | -0.58..+5.84 | 7 |
| n11-bcl - n10-bcl | nats | non-burst median | +3.99 | [+1.34, +6.42] 95.3% | 0.016 | 7+/0- | +0.49..+7.13 | 7 |
| n11-shared - n10-shared | dekaf | median | -0.42 | [-1.14, +1.54] 95.3% | 0.578 | 3+/4- | -1.32..+2.97 | 7 |
| n11-shared - n10-shared | dekaf | min | +0.41 | [-0.71, +1.77] 95.3% | 0.469 | 5+/2- | -0.97..+2.85 | 7 |
| n11-shared - n10-shared | dekaf | non-burst median | +0.62 | [-0.83, +2.18] 95.3% | 0.375 | 4+/3- | -1.38..+3.04 | 7 |
| n11-shared - n10-shared | nats | median | +0.40 | [-5.70, +6.68] 95.3% | 0.938 | 3+/4- | -7.80..+8.61 | 7 |
| n11-shared - n10-shared | nats | min | -1.38 | [-7.00, +6.25] 95.3% | 0.812 | 3+/4- | -9.63..+11.66 | 7 |
| n11-shared - n10-shared | nats | non-burst median | -1.05 | [-8.11, +6.27] 95.3% | 0.688 | 3+/4- | -11.42..+9.48 | 7 |
| ra-keep - n11-shared | - | - | not applicable: ra-keep has no lane A rounds | | | | | |
| ra-keep-pubra - ra-keep | - | - | not applicable: ra-keep-pubra has no lane A rounds | | | | | |

### ~1 MiB outlier samples (> 200 B/msg above the run median)

16 of 360 batch-100 samples. The run summary is the median of five samples, so one outlier per run does not move it.

| Run | Sample | Above median (B/msg) |
| --- | --- | --- |
| 0002 | 1 | +489.4 |
| 0002 | 2 | +481.4 |
| 0003 | 1 | +535.6 |
| 0012 | 2 | +546.2 |
| 0014 | 3 | +539.8 |
| 0018 | 0 | +516.6 |
| 0025 | 1 | +1071.8 |
| 0029 | 3 | +519.8 |
| 0030 | 3 | +1075.6 |
| 0035 | 0 | +524.2 |
| 0036 | 4 | +522.3 |
| 0087 | 2 | +533.7 |
| 0102 | 2 | +534.1 |
| 0105 | 2 | +534.0 |
| 0117 | 3 | +533.7 |
| 0122 | 1 | +533.0 |

## 4c. Lane C launch-to-launch spread over identical-code pairs

not applicable: no lane C results in this session

## 5. Step-down events (matrix.log)

| Time | Transport | From | To | Trigger | Run | p99 ms | Prod.-commit p99 | ms/WAL sync |
| --- | --- | --- | --- | --- | --- | --- | --- | --- |
| - | not applicable: no step-down in matrix.log | | | | | | | |

