# Second-pass reanalysis (main)

Lane B stall rule for sections 2 and 3: **s2c**.

## 1. Lane B disturbances, screen failures and WAL sync

Screen failures per arm at the final rate (rounds + A/A, final attempts). The reference arm cannot fail at the final rate by construction (a failure steps the rate down), so its cell is not a failure rate:

| Transport | Rate | n10-bcl | n10-shared | n10-shared#2 | n11-bcl | n11-shared |
| --- | --- | --- | --- | --- | --- | --- |
| amqp10 | 3000 | 0/7 | 0/7 (ref.) | 0/7 (ref.) | 0/7 | 0/7 |

All lane B runs (every rate, phase and attempt): 49, failed the screen 1.

### The rules side by side

| Rule | Flagged | Flagged but pass the screen | Of them A/A runs |
| --- | --- | --- | --- |
| s2c | 14 | 13 | 0 |
| screen | 1 | 0 | 0 |
| p99 | 8 | 7 | 0 |
| wal | 4 | 3 | 0 |

Producer-commit p99 splits the runs with an empty gap: 35 runs at or below 19.2 ms, 14 at or above 20.2 ms; 1 runs dropped offers.

| Run | Transport | Rate | Phase | Arm | Screen | p99 ms | Prod.-commit p99 | Dropped | 1st/2nd half p99 | Sched. lag p99 | ms/WAL sync |
| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |
| 0045 | amqp10 | 3000 | round2 | n11-bcl | pass | 25.9 | 56.8 | 0 | 17.9 / 30.0 | 4.4 | 0.80 |
| 0046 | amqp10 | 3000 | round2 | n10-shared | pass | 31.0 | 66.4 | 0 | 35.7 / 26.7 | 7.2 | 0.81 |
| 0048 | amqp10 | 3000 | round2 | n11-bcl | pass | 20.3 | 41.7 | 0 | 22.5 / 18.4 | 4.4 | 0.80 |
| 0052 | amqp10 | 3000 | round3 | n10-shared#2 | pass | 36.9 | 37.5 | 0 | 20.8 / 40.2 | 4.4 | 1.07 |
| 0057 | amqp10 | 3000 | round4 | n10-shared#2 | pass | 18.5 | 36.4 | 0 | 14.7 / 20.6 | 4.4 | 0.80 |
| 0058 | amqp10 | 3000 | round4 | n11-bcl | pass | 17.1 | 22.7 | 0 | 17.2 / 17.0 | 4.4 | 0.80 |
| 0062 | amqp10 | 3000 | round4 | n10-shared#2 | pass | 45.1 | 39.7 | 0 | 47.7 / 42.7 | 4.4 | 1.54 |
| 0065 | amqp10 | 3000 | round5 | n11-bcl | pass | 14.6 | 21.4 | 0 | 15.2 / 13.4 | 4.4 | 0.80 |
| 0066 | amqp10 | 3000 | round5 | n10-shared | FAIL | 88.6 | 967.2 | 5920 | 88.3 / 98.8 | 4.4 | 3.89 |
| 0070 | amqp10 | 3000 | round5 | n11-bcl | pass | 19.0 | 37.4 | 0 | 18.1 / 19.8 | 6.5 | 0.82 |
| 0071 | amqp10 | 3000 | round5 | n10-shared | pass | 25.3 | 69.8 | 0 | 22.4 / 29.0 | 4.4 | 0.80 |
| 0072 | amqp10 | 3000 | round5 | n11-bcl | pass | 13.9 | 20.2 | 0 | 14.4 / 13.5 | 4.3 | 0.80 |
| 0082 | amqp10 | 3000 | round7 | n10-shared | pass | 48.3 | 41.7 | 0 | 50.7 / 46.7 | 4.4 | 1.58 |
| 0083 | amqp10 | 3000 | round7 | n11-shared | pass | 35.6 | 28.3 | 0 | 13.5 / 37.3 | 4.4 | 0.99 |

ms/WAL sync median: passing 0.80 (max 1.58, run 0082), failed 3.89, session 0.80.

| Threshold | Failures flagged | Passing runs flagged | Flagged among p99 <= 15 ms |
| --- | --- | --- | --- |
| > 1.0 ms | 1/1 | 3/48 | 0/33 |
| > 1.3 x session median (1.03 ms) | 1/1 | 3/48 | 0/33 |

### Disturbance episodes (rule s2c: consecutive disturbed runs in sequence order)

| # | Transport | Runs | Length | Max prod.-commit p99 | Escalates | Arms |
| --- | --- | --- | --- | --- | --- | --- |
| 1 | amqp10 | 0045-0046 | 2 | 66.4 | yes | n11-bcl, n10-shared |
| 2 | amqp10 | 0048-0048 | 1 | 41.7 | - | n11-bcl |
| 3 | amqp10 | 0052-0052 | 1 | 37.5 | - | n10-shared#2 |
| 4 | amqp10 | 0057-0058 | 2 | 36.4 | no | n10-shared#2, n11-bcl |
| 5 | amqp10 | 0062-0062 | 1 | 39.7 | - | n10-shared#2 |
| 6 | amqp10 | 0065-0066 | 2 | 967.2 | yes | n11-bcl, n10-shared |
| 7 | amqp10 | 0070-0072 | 3 | 69.8 | no | n11-bcl, n10-shared, n11-bcl |
| 8 | amqp10 | 0082-0083 | 2 | 41.7 | no | n10-shared, n11-shared |

| Transport | Runs | Disturbed | Runs test: runs (expected) | p (clustering, exact) | P(disturbed \| previous disturbed) | Base rate |
| --- | --- | --- | --- | --- | --- | --- |
| amqp10 | 49 | 14 | 17 (21.0) | 0.1125 | 0.43 | 0.29 |
| all | 49 | 14 | - | - | 0.43 | 0.29 |

## 2. Paired effects (arm - against), all pairs vs undisturbed pairs (rule: s2c)

Columns per block: HL | exact interval (level) | signed-rank p | signs | min..max | n. Exact intervals are Walsh intervals for the HL estimate (95.3% at n = 7); "n too small" below a 90% achieved level. Dropped = run ids removed by the rule. Rel. = median of undisturbed arm/against - 1. Lane A is never filtered.

### C1: n11-shared - n11-bcl

| Transport | Metric | All: HL | exact interval (level) | signed-rank p | signs | min..max | n | Undisturbed: HL | exact interval (level) | signed-rank p | signs | min..max | n | Dropped | Rel. |
| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |
| amqp10 | A alloc B/msg (primary) | -271.4 | [-276.7, -266.1] 95.3% | 0.016 | 0+/7- | -278.0..-266.0 | 7 | (not filtered) | | | | | | - | - |
| amqp10 | A CPU us/msg | -1.1 | [-10.0, +2.7] 95.3% | 0.469 | 2+/5- | -16.4..+5.5 | 7 | (not filtered) | | | | | | - | - |
| amqp10 | A throughput msg/s | +74.0 | [-299.2, +537.8] 95.3% | 0.812 | 3+/4- | -474.7..+653.1 | 7 | (not filtered) | | | | | | - | - |
| amqp10 | B p99 ms | +0.4 | [-0.8, +0.9] 96.9% | 0.312 | 5+/1- | -0.8..+0.9 | 6 | +0.4 | [-0.8, +0.9] 96.9% | 0.312 | 5+/1- | -0.8..+0.9 | 6 | - | +3.2% |
| amqp10 | B gen0 | -1.0 | [-2.0, +0.0] 96.9% | 0.062 | 0+/5- | -2.0..+0.0 | 6 | -1.0 | [-2.0, +0.0] 96.9% | 0.062 | 0+/5- | -2.0..+0.0 | 6 | - | -2.4% |
| amqp10 | B GC pause ms | -1.9 | [-5.1, +1.3] 96.9% | 0.094 | 1+/5- | -5.1..+1.3 | 6 | -1.9 | [-5.1, +1.3] 96.9% | 0.094 | 1+/5- | -5.1..+1.3 | 6 | - | -4.6% |
| amqp10 | B CPU us/msg (whole process) | -2.0 | [-45.9, +18.0] 96.9% | 0.844 | 3+/3- | -45.9..+18.0 | 6 | -2.0 | [-45.9, +18.0] 96.9% | 0.844 | 3+/3- | -45.9..+18.0 | 6 | - | -0.3% |
| amqp10 | B alloc B/msg (whole process, info) | -374.2 | [-417.2, -318.5] 96.9% | 0.031 | 0+/6- | -417.2..-318.5 | 6 | -374.2 | [-417.2, -318.5] 96.9% | 0.031 | 0+/6- | -417.2..-318.5 | 6 | - | -1.2% |

### C2: n11-shared - n10-shared

| Transport | Metric | All: HL | exact interval (level) | signed-rank p | signs | min..max | n | Undisturbed: HL | exact interval (level) | signed-rank p | signs | min..max | n | Dropped | Rel. |
| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |
| amqp10 | A alloc B/msg (primary) | +4.7 | [-0.9, +9.4] 95.3% | 0.156 | 5+/2- | -5.3..+10.2 | 7 | (not filtered) | | | | | | - | - |
| amqp10 | A CPU us/msg | +2.3 | [-5.8, +4.1] 95.3% | 0.297 | 6+/1- | -13.3..+5.1 | 7 | (not filtered) | | | | | | - | - |
| amqp10 | A throughput msg/s | -22.6 | [-247.3, +198.1] 95.3% | 0.938 | 4+/3- | -362.1..+199.2 | 7 | (not filtered) | | | | | | - | - |
| amqp10 | B p99 ms | +0.0 | [-1.4, +1.2] 95.3% | 1.000 | 3+/4- | -2.3..+1.9 | 7 | +0.0 | [-1.4, +1.2] 95.3% | 1.000 | 3+/4- | -2.3..+1.9 | 7 | - | -0.7% |
| amqp10 | B gen0 | -0.5 | [-1.0, +0.0] 95.3% | 0.125 | 0+/4- | -1.0..+0.0 | 7 | -0.5 | [-1.0, +0.0] 95.3% | 0.125 | 0+/4- | -1.0..+0.0 | 7 | - | -2.4% |
| amqp10 | B GC pause ms | -1.1 | [-3.1, +0.2] 95.3% | 0.219 | 2+/5- | -4.0..+0.5 | 7 | -1.1 | [-3.1, +0.2] 95.3% | 0.219 | 2+/5- | -4.0..+0.5 | 7 | - | -1.1% |
| amqp10 | B CPU us/msg (whole process) | +31.0 | [+3.7, +35.0] 95.3% | 0.047 | 6+/1- | -23.3..+37.9 | 7 | +31.0 | [+3.7, +35.0] 95.3% | 0.047 | 6+/1- | -23.3..+37.9 | 7 | - | +4.4% |
| amqp10 | B alloc B/msg (whole process, info) | -332.0 | [-381.3, -278.4] 95.3% | 0.016 | 0+/7- | -408.9..-258.8 | 7 | -332.0 | [-381.3, -278.4] 95.3% | 0.016 | 0+/7- | -408.9..-258.8 | 7 | - | -1.1% |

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

### amqp10 alloc B/msg

n per arm: n10-bcl 7, n10-shared 7, n11-bcl 6, n11-shared 7, ra-all 0, ra-keep 0, ra-keep-pubra 0, n10-shared#2 7. Residual SD 40.7 (df 29); with round terms 36.9 (df 23); residual lag-1 autocorrelation in sequence order +0.21; commits-per-message slope: undisturbed 1,738, all runs 1,738.

| Contrast | Estimate [95% CI] | + round | Rank-sum p | Adj. (undist. slope) | Adj. (all-run slope) | + wal | n |
| --- | --- | --- | --- | --- | --- | --- | --- |
| C1 n11-shared - n11-bcl | -370.6 [-416.9, -324.2] | -369.6 [-412.5, -326.8] | 0.0012 | -361.4 | -361.4 | -369.6 [-409.1, -330.1] | 7/6 |
| C2 n11-shared - n10-shared | -331.1 [-375.6, -286.6] | -331.1 [-371.9, -290.3] | 0.0006 | -489.2 (mediator) | -489.2 (mediator) | -325.1 [-363.2, -286.9] | 7/7 |
| C3 | no data | | | | | | |
| C4 | no data | | | | | | |
| C5 | no data | | | | | | |
| ra-all - ra-keep-pubra | no data | | | | | | |
| n11-bcl - n10-bcl | -284.8 [-331.2, -238.5] | -285.7 [-328.6, -242.9] | 0.0012 | -461.0 (mediator) | -461.0 (mediator) | -280.5 [-320.1, -240.9] | 6/7 |

### amqp10 CPU us/msg

n per arm: n10-bcl 7, n10-shared 7, n11-bcl 6, n11-shared 7, ra-all 0, ra-keep 0, ra-keep-pubra 0, n10-shared#2 7. Residual SD 11.8 (df 29); with round terms 12.5 (df 23); residual lag-1 autocorrelation in sequence order +0.02; commits-per-message slope: undisturbed 246, all runs 246.

| Contrast | Estimate [95% CI] | + round | Rank-sum p | Adj. (undist. slope) | Adj. (all-run slope) | + wal | n |
| --- | --- | --- | --- | --- | --- | --- | --- |
| C1 n11-shared - n11-bcl | -3.4 [-16.8, +10.1] | -3.2 [-17.7, +11.3] | 0.8357 | -2.0 | -2.0 | -3.4 [-17.1, +10.4] | 7/6 |
| C2 n11-shared - n10-shared | +22.5 [+9.6, +35.5] | +22.5 [+8.7, +36.3] | 0.0175 | +0.1 (mediator) | +0.1 (mediator) | +22.5 [+9.3, +35.8] | 7/7 |
| C3 | no data | | | | | | |
| C4 | no data | | | | | | |
| C5 | no data | | | | | | |
| ra-all - ra-keep-pubra | no data | | | | | | |
| n11-bcl - n10-bcl | +35.5 [+22.0, +49.0] | +35.4 [+20.9, +49.9] | 0.0012 | +10.5 (mediator) | +10.5 (mediator) | +35.5 [+21.7, +49.3] | 6/7 |

## 3. Undisturbed lane B medians (final rate, rounds, rule: s2c)

| Transport | Arm | n | alloc B/msg | CPU us/msg | p99 ms | commits/msg | inbox mean group |
| --- | --- | --- | --- | --- | --- | --- | --- |
| amqp10 | n10-bcl | 7 | 32,243 | 712.9 | 13.62 | 1.350 | 2.04 |
| amqp10 | n10-shared | 7 | 31,899 | 720.5 | 14.18 | 1.354 | 2.03 |
| amqp10 | n10-shared#2 | 7 | 31,879 | 707.8 | 13.89 | 1.356 | 2.02 |
| amqp10 | n11-bcl | 6 | 31,953 | 745.6 | 14.00 | 1.453 | 1.84 |
| amqp10 | n11-shared | 7 | 31,579 | 749.5 | 14.30 | 1.445 | 1.85 |

## 4. Lane A CPU us/msg per round, .NET 10 vs .NET 11

### amqp10

| Arm | r1 | r2 | r3 | r4 | r5 | r6 | r7 |
| --- | --- | --- | --- | --- | --- | --- | --- |
| n10-bcl | 88.9 | 88.7 | 84.9 | 89.7 | 89.3 | 88.4 | 90.5 |
| n10-shared | 87.0 | 89.4 | 88.2 | 89.5 | 88.4 | 86.5 | 89.5 |
| n11-bcl | 91.4 | 91.3 | 91.2 | 91.1 | 91.5 | 98.2 | 89.1 |
| n11-shared | 90.1 | 92.7 | 91.1 | 90.6 | 75.1 | 88.2 | 94.5 |

| Pair | HL | exact interval (level) | signed-rank p | signs | min..max | n |
| --- | --- | --- | --- | --- | --- | --- |
| n11-bcl - n10-bcl | +2.6 | [+0.4, +6.3] 95.3% | 0.031 | 6+/1- | -1.4..+9.8 | 7 |
| n11-shared - n10-shared | +2.3 | [-5.8, +4.1] 95.3% | 0.297 | 6+/1- | -13.3..+5.1 | 7 |

## 4b. Lane A batch-1 rows, per-sample CPU and outlier samples

Batch-1 rows: one message per dispatch (allocation and CPU per dispatch, round trip = mean ms per dispatch), median of the run's five samples, paired by round. matrix.py's summary drops these rows.

### Batch 1: alloc B/dispatch

| Contrast | Transport | HL | exact interval (level) | signed-rank p | signs | min..max | n | Rel. median |
| --- | --- | --- | --- | --- | --- | --- | --- | --- |
| C1 n11-shared - n11-bcl | amqp10 | -8 | [-80, +48] 95.3% | 0.812 | 3+/4- | -127..+86 | 7 | -0.0% |
| C2 n11-shared - n10-shared | amqp10 | -94 | [-121, -61] 95.3% | 0.016 | 0+/7- | -125..-39 | 7 | -0.7% |
| n11-bcl - n10-bcl | amqp10 | -106 | [-121, -13] 95.3% | 0.016 | 0+/7- | -128..-11 | 7 | -0.9% |

### Batch 1: round trip ms

| Contrast | Transport | HL | exact interval (level) | signed-rank p | signs | min..max | n | Rel. median |
| --- | --- | --- | --- | --- | --- | --- | --- | --- |
| C1 n11-shared - n11-bcl | amqp10 | +0.0055 | [-0.0152, +0.0344] 95.3% | 0.578 | 4+/3- | -0.0172..+0.0552 | 7 | +1.9% |
| C2 n11-shared - n10-shared | amqp10 | +0.0072 | [-0.0050, +0.0338] 95.3% | 0.297 | 4+/3- | -0.0061..+0.0563 | 7 | +1.3% |
| n11-bcl - n10-bcl | amqp10 | +0.0016 | [-0.0055, +0.0198] 95.3% | 0.469 | 5+/2- | -0.0122..+0.0364 | 7 | +0.3% |

### Batch 1: CPU us/dispatch

| Contrast | Transport | HL | exact interval (level) | signed-rank p | signs | min..max | n | Rel. median |
| --- | --- | --- | --- | --- | --- | --- | --- | --- |
| C1 n11-shared - n11-bcl | amqp10 | +16.5 | [-44.1, +70.4] 95.3% | 0.297 | 5+/2- | -103.9..+119.5 | 7 | +4.5% |
| C2 n11-shared - n10-shared | amqp10 | +47.8 | [-13.7, +64.7] 95.3% | 0.219 | 6+/1- | -66.4..+73.6 | 7 | +15.9% |
| n11-bcl - n10-bcl | amqp10 | +44.9 | [-9.3, +55.5] 95.3% | 0.297 | 6+/1- | -62.7..+61.4 | 7 | +13.4% |

### Lane A CPU per run under three statistics (batch 100, us/msg)

Burst = a sample above 1.2 x the run's minimum sample. Statistics: median of the five samples (the summary), minimum, and median of the non-burst samples.

| Transport | Runs | Runs with a burst | Bursts by sample index | Burst size (median, us/msg) | Run seconds (min..max) | Shortest runs (median CPU us/msg) |
| --- | --- | --- | --- | --- | --- | --- |
| amqp10 | 36 | 36 | 2: 30, 3: 6 | +38.0 | 7..10 | 0008 n11-shared (92.7) |

| Pair | Transport | Statistic | HL | exact interval (level) | signed-rank p | signs | min..max | n |
| --- | --- | --- | --- | --- | --- | --- | --- | --- |
| n11-bcl - n10-bcl | amqp10 | median | +2.59 | [+0.35, +6.26] 95.3% | 0.031 | 6+/1- | -1.40..+9.78 | 7 |
| n11-bcl - n10-bcl | amqp10 | min | +2.58 | [+0.23, +7.89] 95.3% | 0.047 | 6+/1- | -0.65..+9.48 | 7 |
| n11-bcl - n10-bcl | amqp10 | non-burst median | +2.73 | [+0.70, +6.23] 95.3% | 0.031 | 6+/1- | -0.26..+9.36 | 7 |
| n11-shared - n10-shared | amqp10 | median | +2.34 | [-5.82, +4.13] 95.3% | 0.297 | 6+/1- | -13.28..+5.07 | 7 |
| n11-shared - n10-shared | amqp10 | min | +1.40 | [-5.58, +3.37] 95.3% | 0.375 | 5+/2- | -12.48..+4.19 | 7 |
| n11-shared - n10-shared | amqp10 | non-burst median | +1.90 | [-5.97, +2.93] 95.3% | 0.297 | 6+/1- | -13.42..+2.97 | 7 |
| ra-keep - n11-shared | - | - | not applicable: ra-keep has no lane A rounds | | | | | |
| ra-keep-pubra - ra-keep | - | - | not applicable: ra-keep-pubra has no lane A rounds | | | | | |

### ~1 MiB outlier samples (> 200 B/msg above the run median)

6 of 180 batch-100 samples. The run summary is the median of five samples, so one outlier per run does not move it.

| Run | Sample | Above median (B/msg) |
| --- | --- | --- |
| 0006 | 2 | +527.0 |
| 0010 | 0 | +532.2 |
| 0017 | 0 | +539.6 |
| 0025 | 4 | +526.4 |
| 0027 | 1 | +551.2 |
| 0033 | 1 | +522.2 |

## 4c. Lane C launch-to-launch spread over identical-code pairs

not applicable: no lane C results in this session

## 5. Step-down events (matrix.log)

| Time | Transport | From | To | Trigger | Run | p99 ms | Prod.-commit p99 | ms/WAL sync |
| --- | --- | --- | --- | --- | --- | --- | --- | --- |
| - | not applicable: no step-down in matrix.log | | | | | | | |

