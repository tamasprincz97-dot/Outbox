# Second-pass reanalysis (f1-tier-on)

Lane B stall rule for sections 2 and 3: **s2c**.

## 1. Lane B disturbances, screen failures and WAL sync

not applicable: no lane B runs in this session

## 2. Paired effects (arm - against), all pairs vs undisturbed pairs (rule: s2c)

Columns per block: HL | exact interval (level) | signed-rank p | signs | min..max | n. Exact intervals are Walsh intervals for the HL estimate (95.3% at n = 7); "n too small" below a 90% achieved level. Dropped = run ids removed by the rule. Rel. = median of undisturbed arm/against - 1. Lane A is never filtered.

### C1: n11-shared - n11-bcl

| Transport | Metric | All: HL | exact interval (level) | signed-rank p | signs | min..max | n | Undisturbed: HL | exact interval (level) | signed-rank p | signs | min..max | n | Dropped | Rel. |
| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |
| dekaf | A alloc B/msg (primary) | -195.6 | [-202.7, -189.9] 95.3% | 0.016 | 0+/7- | -207.9..-188.5 | 7 | (not filtered) | | | | | | - | - |
| dekaf | A CPU us/msg | +0.6 | [-0.8, +1.9] 95.3% | 0.297 | 5+/2- | -2.1..+3.1 | 7 | (not filtered) | | | | | | - | - |
| dekaf | A throughput msg/s | -204.4 | [-2547.8, +105.0] 95.3% | 0.219 | 2+/5- | -4758.8..+193.1 | 7 | (not filtered) | | | | | | - | - |
| nats | A alloc B/msg (primary) | -101.1 | [-135.3, -84.1] 95.3% | 0.016 | 0+/7- | -165.3..-78.1 | 7 | (not filtered) | | | | | | - | - |
| nats | A CPU us/msg | -1.4 | [-5.1, +0.5] 95.3% | 0.219 | 2+/5- | -8.7..+1.6 | 7 | (not filtered) | | | | | | - | - |
| nats | A throughput msg/s | +53.8 | [-1898.2, +4803.9] 95.3% | 1.000 | 4+/3- | -3004.8..+9083.2 | 7 | (not filtered) | | | | | | - | - |

### C2: n11-shared - n10-shared

| Transport | Metric | All: HL | exact interval (level) | signed-rank p | signs | min..max | n | Undisturbed: HL | exact interval (level) | signed-rank p | signs | min..max | n | Dropped | Rel. |
| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |
| dekaf | A alloc B/msg (primary) | +2.2 | [+1.7, +2.6] 95.3% | 0.016 | 7+/0- | +1.4..+2.7 | 7 | (not filtered) | | | | | | - | - |
| dekaf | A CPU us/msg | -3.1 | [-4.5, -1.4] 95.3% | 0.016 | 0+/7- | -4.7..-0.7 | 7 | (not filtered) | | | | | | - | - |
| dekaf | A throughput msg/s | -1008.4 | [-2895.1, -575.9] 95.3% | 0.016 | 0+/7- | -4685.9..-512.9 | 7 | (not filtered) | | | | | | - | - |
| nats | A alloc B/msg (primary) | +22.0 | [+6.7, +34.9] 95.3% | 0.031 | 6+/1- | -4.5..+39.1 | 7 | (not filtered) | | | | | | - | - |
| nats | A CPU us/msg | +9.2 | [+4.8, +20.8] 95.3% | 0.016 | 7+/0- | +3.6..+29.4 | 7 | (not filtered) | | | | | | - | - |
| nats | A throughput msg/s | -1153.1 | [-3754.9, +1448.6] 95.3% | 0.375 | 2+/5- | -5227.7..+2940.0 | 7 | (not filtered) | | | | | | - | - |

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

not applicable: no lane B rounds in this session

## 3. Undisturbed lane B medians (final rate, rounds, rule: s2c)

not applicable: no lane B rounds in this session

## 4. Lane A CPU us/msg per round, .NET 10 vs .NET 11

### dekaf

| Arm | r1 | r2 | r3 | r4 | r5 | r6 | r7 |
| --- | --- | --- | --- | --- | --- | --- | --- |
| n10-bcl | 60.7 | 59.3 | 61.8 | 63.1 | 59.9 | 60.0 | 61.1 |
| n10-shared | 64.4 | 61.3 | 62.8 | 62.1 | 61.7 | 62.2 | 60.4 |
| n11-bcl | 57.0 | 61.0 | 57.4 | 60.2 | 59.1 | 57.4 | 57.4 |
| n11-shared | 60.1 | 60.6 | 58.1 | 58.0 | 59.5 | 58.0 | 58.7 |

| Pair | HL | exact interval (level) | signed-rank p | signs | min..max | n |
| --- | --- | --- | --- | --- | --- | --- |
| n11-bcl - n10-bcl | -2.7 | [-4.1, -0.5] 95.3% | 0.047 | 1+/6- | -4.4..+1.7 | 7 |
| n11-shared - n10-shared | -3.1 | [-4.5, -1.4] 95.3% | 0.016 | 0+/7- | -4.7..-0.7 | 7 |

### nats

| Arm | r1 | r2 | r3 | r4 | r5 | r6 | r7 |
| --- | --- | --- | --- | --- | --- | --- | --- |
| n10-bcl | 79.3 | 78.6 | 76.6 | 75.4 | 77.3 | 80.3 | 78.7 |
| n10-shared | 79.2 | 78.5 | 80.1 | 76.9 | 83.2 | 84.5 | 75.1 |
| n11-bcl | 87.7 | 89.3 | 93.9 | 87.5 | 88.8 | 89.5 | 113.2 |
| n11-shared | 84.3 | 88.7 | 92.5 | 89.1 | 89.2 | 88.1 | 104.5 |

| Pair | HL | exact interval (level) | signed-rank p | signs | min..max | n |
| --- | --- | --- | --- | --- | --- | --- |
| n11-bcl - n10-bcl | +12.0 | [+9.2, +23.3] 95.3% | 0.016 | 7+/0- | +8.4..+34.5 | 7 |
| n11-shared - n10-shared | +9.2 | [+4.8, +20.8] 95.3% | 0.016 | 7+/0- | +3.6..+29.4 | 7 |

## 4b. Lane A batch-1 rows, per-sample CPU and outlier samples

Batch-1 rows: one message per dispatch (allocation and CPU per dispatch, round trip = mean ms per dispatch), median of the run's five samples, paired by round. matrix.py's summary drops these rows.

### Batch 1: alloc B/dispatch

| Contrast | Transport | HL | exact interval (level) | signed-rank p | signs | min..max | n | Rel. median |
| --- | --- | --- | --- | --- | --- | --- | --- | --- |
| C1 n11-shared - n11-bcl | dekaf | -96 | [-188, -1] 95.3% | 0.047 | 1+/6- | -216..+19 | 7 | -1.0% |
| C1 n11-shared - n11-bcl | nats | -66 | [-116, -16] 95.3% | 0.031 | 1+/6- | -149..+21 | 7 | -0.4% |
| C2 n11-shared - n10-shared | dekaf | +58 | [+46, +64] 95.3% | 0.016 | 7+/0- | +36..+66 | 7 | +0.7% |
| C2 n11-shared - n10-shared | nats | -9 | [-50, +24] 95.3% | 0.812 | 4+/3- | -60..+44 | 7 | +0.0% |
| n11-bcl - n10-bcl | dekaf | +118 | [+68, +216] 95.3% | 0.016 | 7+/0- | +23..+284 | 7 | +1.2% |
| n11-bcl - n10-bcl | nats | +23 | [+3, +76] 95.3% | 0.031 | 6+/1- | -13..+126 | 7 | +0.2% |

### Batch 1: round trip ms

| Contrast | Transport | HL | exact interval (level) | signed-rank p | signs | min..max | n | Rel. median |
| --- | --- | --- | --- | --- | --- | --- | --- | --- |
| C1 n11-shared - n11-bcl | dekaf | -0.0041 | [-0.0107, +0.0078] 95.3% | 0.688 | 2+/5- | -0.0154..+0.0183 | 7 | -1.1% |
| C1 n11-shared - n11-bcl | nats | -0.0049 | [-0.0122, +0.0079] 95.3% | 0.375 | 2+/5- | -0.0176..+0.0195 | 7 | -1.3% |
| C2 n11-shared - n10-shared | dekaf | +0.0059 | [-0.0090, +0.0206] 95.3% | 0.375 | 4+/3- | -0.0104..+0.0243 | 7 | +1.3% |
| C2 n11-shared - n10-shared | nats | -0.0199 | [-0.0332, -0.0053] 95.3% | 0.016 | 0+/7- | -0.0385..-0.0042 | 7 | -4.4% |
| n11-bcl - n10-bcl | dekaf | +0.0102 | [-0.0021, +0.0297] 95.3% | 0.078 | 6+/1- | -0.0094..+0.0462 | 7 | +2.0% |
| n11-bcl - n10-bcl | nats | -0.0098 | [-0.0292, +0.0116] 95.3% | 0.219 | 3+/4- | -0.0296..+0.0185 | 7 | -4.2% |

### Batch 1: CPU us/dispatch

| Contrast | Transport | HL | exact interval (level) | signed-rank p | signs | min..max | n | Rel. median |
| --- | --- | --- | --- | --- | --- | --- | --- | --- |
| C1 n11-shared - n11-bcl | dekaf | +29.8 | [+14.3, +38.9] 95.3% | 0.031 | 6+/1- | -0.9..+47.0 | 7 | +5.5% |
| C1 n11-shared - n11-bcl | nats | +5.5 | [-5.6, +16.8] 95.3% | 0.297 | 5+/2- | -7.7..+18.6 | 7 | +0.7% |
| C2 n11-shared - n10-shared | dekaf | +60.7 | [+45.3, +74.6] 95.3% | 0.016 | 7+/0- | +43.2..+78.2 | 7 | +11.9% |
| C2 n11-shared - n10-shared | nats | -15.2 | [-29.2, -3.8] 95.3% | 0.016 | 0+/7- | -30.7..-1.1 | 7 | -2.3% |
| n11-bcl - n10-bcl | dekaf | +25.7 | [+11.4, +55.3] 95.3% | 0.016 | 7+/0- | +7.1..+66.1 | 7 | +4.5% |
| n11-bcl - n10-bcl | nats | -21.7 | [-39.7, -5.1] 95.3% | 0.031 | 1+/6- | -44.1..+1.6 | 7 | -5.1% |

### Lane A CPU per run under three statistics (batch 100, us/msg)

Burst = a sample above 1.2 x the run's minimum sample. Statistics: median of the five samples (the summary), minimum, and median of the non-burst samples.

| Transport | Runs | Runs with a burst | Bursts by sample index | Burst size (median, us/msg) | Run seconds (min..max) | Shortest runs (median CPU us/msg) |
| --- | --- | --- | --- | --- | --- | --- |
| dekaf | 50 | 49 | 2: 47, 3: 3, 4: 3 | +41.9 | 22..34 | 0072 n10-bcl (61.8), 0086 n10-bcl@11 (59.7) |
| nats | 50 | 35 | 0: 1, 1: 1, 2: 32, 3: 5, 4: 4 | +21.7 | 25..67 | 0018 n10-shared (80.1) |

| Pair | Transport | Statistic | HL | exact interval (level) | signed-rank p | signs | min..max | n |
| --- | --- | --- | --- | --- | --- | --- | --- | --- |
| n11-bcl - n10-bcl | dekaf | median | -2.73 | [-4.07, -0.46] 95.3% | 0.047 | 1+/6- | -4.42..+1.73 | 7 |
| n11-bcl - n10-bcl | dekaf | min | -1.81 | [-3.24, -0.43] 95.3% | 0.031 | 1+/6- | -4.13..+0.27 | 7 |
| n11-bcl - n10-bcl | dekaf | non-burst median | -1.91 | [-3.17, -0.48] 95.3% | 0.031 | 1+/6- | -3.23..+0.41 | 7 |
| n11-bcl - n10-bcl | nats | median | +11.97 | [+9.15, +23.29] 95.3% | 0.016 | 7+/0- | +8.42..+34.46 | 7 |
| n11-bcl - n10-bcl | nats | min | +11.27 | [+8.32, +14.96] 95.3% | 0.016 | 7+/0- | +7.41..+17.46 | 7 |
| n11-bcl - n10-bcl | nats | non-burst median | +12.26 | [+9.03, +17.38] 95.3% | 0.016 | 7+/0- | +8.42..+19.92 | 7 |
| n11-shared - n10-shared | dekaf | median | -3.14 | [-4.47, -1.43] 95.3% | 0.016 | 0+/7- | -4.71..-0.75 | 7 |
| n11-shared - n10-shared | dekaf | min | -2.51 | [-4.02, -1.20] 95.3% | 0.016 | 0+/7- | -4.50..-0.23 | 7 |
| n11-shared - n10-shared | dekaf | non-burst median | -2.55 | [-4.31, -1.52] 95.3% | 0.016 | 0+/7- | -5.50..-1.04 | 7 |
| n11-shared - n10-shared | nats | median | +9.17 | [+4.80, +20.82] 95.3% | 0.016 | 7+/0- | +3.60..+29.39 | 7 |
| n11-shared - n10-shared | nats | min | +8.08 | [+4.78, +11.44] 95.3% | 0.016 | 7+/0- | +3.26..+12.36 | 7 |
| n11-shared - n10-shared | nats | non-burst median | +9.09 | [+5.77, +12.50] 95.3% | 0.016 | 7+/0- | +4.56..+13.40 | 7 |
| ra-keep - n11-shared | - | - | not applicable: ra-keep has no lane A rounds | | | | | |
| ra-keep-pubra - ra-keep | - | - | not applicable: ra-keep-pubra has no lane A rounds | | | | | |

### ~1 MiB outlier samples (> 200 B/msg above the run median)

0 of 500 batch-100 samples. The run summary is the median of five samples, so one outlier per run does not move it.

| Run | Sample | Above median (B/msg) |
| --- | --- | --- |

## 4c. Lane C launch-to-launch spread over identical-code pairs

not applicable: no lane C results in this session

## 5. Step-down events (matrix.log)

not applicable: no lane B runs in this session

