# Second-pass reanalysis (f1-rollforward)

Lane B stall rule for sections 2 and 3: **s2c**.

## 1. Lane B disturbances, screen failures and WAL sync

not applicable: no lane B runs in this session

## 2. Paired effects (arm - against), all pairs vs undisturbed pairs (rule: s2c)

Columns per block: HL | exact interval (level) | signed-rank p | signs | min..max | n. Exact intervals are Walsh intervals for the HL estimate (95.3% at n = 7); "n too small" below a 90% achieved level. Dropped = run ids removed by the rule. Rel. = median of undisturbed arm/against - 1. Lane A is never filtered.

### C1: n11-shared - n11-bcl

| Transport | Metric | All: HL | exact interval (level) | signed-rank p | signs | min..max | n | Undisturbed: HL | exact interval (level) | signed-rank p | signs | min..max | n | Dropped | Rel. |
| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |
| dekaf | A alloc B/msg (primary) | -192.7 | [-203.1, -175.9] 95.3% | 0.016 | 0+/7- | -212.6..-159.2 | 7 | (not filtered) | | | | | | - | - |
| dekaf | A CPU us/msg | +0.4 | [-0.8, +1.2] 95.3% | 0.469 | 5+/2- | -1.6..+1.5 | 7 | (not filtered) | | | | | | - | - |
| dekaf | A throughput msg/s | +365.7 | [-1535.6, +752.1] 95.3% | 0.297 | 6+/1- | -3405.3..+1075.2 | 7 | (not filtered) | | | | | | - | - |
| nats | A alloc B/msg (primary) | -97.0 | [-119.8, -71.4] 95.3% | 0.016 | 0+/7- | -121.6..-67.6 | 7 | (not filtered) | | | | | | - | - |
| nats | A CPU us/msg | +8.6 | [-12.5, +34.8] 95.3% | 0.375 | 5+/2- | -25.9..+35.0 | 7 | (not filtered) | | | | | | - | - |
| nats | A throughput msg/s | -903.4 | [-3127.2, +992.7] 95.3% | 0.375 | 2+/5- | -3235.3..+2260.6 | 7 | (not filtered) | | | | | | - | - |

### C2: n11-shared - n10-shared

| Transport | Metric | All: HL | exact interval (level) | signed-rank p | signs | min..max | n | Undisturbed: HL | exact interval (level) | signed-rank p | signs | min..max | n | Dropped | Rel. |
| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |
| dekaf | A alloc B/msg (primary) | +2.3 | [+1.9, +2.8] 95.3% | 0.016 | 7+/0- | +1.7..+3.2 | 7 | (not filtered) | | | | | | - | - |
| dekaf | A CPU us/msg | -2.9 | [-4.8, -1.6] 95.3% | 0.016 | 0+/7- | -5.8..-1.5 | 7 | (not filtered) | | | | | | - | - |
| dekaf | A throughput msg/s | -303.4 | [-2533.0, +1522.1] 95.3% | 0.375 | 2+/5- | -4527.5..+3105.3 | 7 | (not filtered) | | | | | | - | - |
| nats | A alloc B/msg (primary) | +14.3 | [-18.1, +48.0] 95.3% | 0.375 | 4+/3- | -23.7..+66.0 | 7 | (not filtered) | | | | | | - | - |
| nats | A CPU us/msg | +23.5 | [+5.9, +43.1] 95.3% | 0.016 | 7+/0- | +1.7..+49.2 | 7 | (not filtered) | | | | | | - | - |
| nats | A throughput msg/s | -701.0 | [-2312.6, +1404.5] 95.3% | 0.375 | 2+/5- | -3467.1..+3074.6 | 7 | (not filtered) | | | | | | - | - |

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
| n10-bcl | 59.8 | 60.3 | 60.6 | 60.3 | 61.5 | 60.9 | 60.6 |
| n10-shared | 61.7 | 60.8 | 61.1 | 61.4 | 61.0 | 61.4 | 63.6 |
| n11-bcl | 58.8 | 58.0 | 57.2 | 58.8 | 57.4 | 59.2 | 57.6 |
| n11-shared | 60.2 | 58.9 | 57.2 | 59.8 | 57.5 | 57.6 | 57.8 |

| Pair | HL | exact interval (level) | signed-rank p | signs | min..max | n |
| --- | --- | --- | --- | --- | --- | --- |
| n11-bcl - n10-bcl | -2.4 | [-3.5, -1.3] 95.3% | 0.016 | 0+/7- | -4.1..-1.0 | 7 |
| n11-shared - n10-shared | -2.9 | [-4.8, -1.6] 95.3% | 0.016 | 0+/7- | -5.8..-1.5 | 7 |

### nats

| Arm | r1 | r2 | r3 | r4 | r5 | r6 | r7 |
| --- | --- | --- | --- | --- | --- | --- | --- |
| n10-bcl | 79.2 | 81.8 | 80.6 | 78.8 | 83.0 | 83.8 | 80.1 |
| n10-shared | 74.8 | 80.5 | 78.7 | 79.5 | 81.4 | 82.1 | 80.0 |
| n11-bcl | 89.2 | 92.9 | 86.8 | 91.1 | 117.3 | 84.4 | 93.7 |
| n11-shared | 124.1 | 82.3 | 121.8 | 92.0 | 91.4 | 88.3 | 115.7 |

| Pair | HL | exact interval (level) | signed-rank p | signs | min..max | n |
| --- | --- | --- | --- | --- | --- | --- |
| n11-bcl - n10-bcl | +11.1 | [+5.4, +23.3] 95.3% | 0.016 | 7+/0- | +0.6..+34.4 | 7 |
| n11-shared - n10-shared | +23.5 | [+5.9, +43.1] 95.3% | 0.016 | 7+/0- | +1.7..+49.2 | 7 |

## 4b. Lane A batch-1 rows, per-sample CPU and outlier samples

Batch-1 rows: one message per dispatch (allocation and CPU per dispatch, round trip = mean ms per dispatch), median of the run's five samples, paired by round. matrix.py's summary drops these rows.

### Batch 1: alloc B/dispatch

| Contrast | Transport | HL | exact interval (level) | signed-rank p | signs | min..max | n | Rel. median |
| --- | --- | --- | --- | --- | --- | --- | --- | --- |
| C1 n11-shared - n11-bcl | dekaf | -62 | [-100, -5] 95.3% | 0.016 | 0+/7- | -112..-5 | 7 | -0.8% |
| C1 n11-shared - n11-bcl | nats | -37 | [-72, +3] 95.3% | 0.078 | 1+/6- | -79..+22 | 7 | -0.4% |
| C2 n11-shared - n10-shared | dekaf | +72 | [+5, +113] 95.3% | 0.031 | 6+/1- | -5..+133 | 7 | +0.8% |
| C2 n11-shared - n10-shared | nats | -20 | [-31, +2] 95.3% | 0.078 | 1+/6- | -39..+20 | 7 | -0.2% |
| n11-bcl - n10-bcl | dekaf | +135 | [+55, +217] 95.3% | 0.016 | 7+/0- | +37..+227 | 7 | +1.7% |
| n11-bcl - n10-bcl | nats | +17 | [-16, +52] 95.3% | 0.219 | 4+/3- | -20..+70 | 7 | +0.2% |

### Batch 1: round trip ms

| Contrast | Transport | HL | exact interval (level) | signed-rank p | signs | min..max | n | Rel. median |
| --- | --- | --- | --- | --- | --- | --- | --- | --- |
| C1 n11-shared - n11-bcl | dekaf | -0.0032 | [-0.0107, +0.0056] 95.3% | 0.469 | 2+/5- | -0.0144..+0.0113 | 7 | -0.2% |
| C1 n11-shared - n11-bcl | nats | +0.0059 | [-0.0529, +0.0569] 95.3% | 0.812 | 4+/3- | -0.0971..+0.0934 | 7 | +1.2% |
| C2 n11-shared - n10-shared | dekaf | +0.0090 | [-0.0068, +0.0164] 95.3% | 0.109 | 5+/2- | -0.0096..+0.0165 | 7 | +2.2% |
| C2 n11-shared - n10-shared | nats | +0.0732 | [+0.0282, +0.0811] 95.3% | 0.031 | 6+/1- | -0.0144..+0.0835 | 7 | +15.8% |
| n11-bcl - n10-bcl | dekaf | +0.0092 | [-0.0026, +0.0231] 95.3% | 0.156 | 5+/2- | -0.0069..+0.0232 | 7 | +1.3% |
| n11-bcl - n10-bcl | nats | +0.0692 | [+0.0156, +0.0898] 95.3% | 0.031 | 6+/1- | -0.0263..+0.0958 | 7 | +13.6% |

### Batch 1: CPU us/dispatch

| Contrast | Transport | HL | exact interval (level) | signed-rank p | signs | min..max | n | Rel. median |
| --- | --- | --- | --- | --- | --- | --- | --- | --- |
| C1 n11-shared - n11-bcl | dekaf | -9.7 | [-24.1, +17.5] 95.3% | 0.578 | 2+/5- | -36.0..+26.3 | 7 | -1.8% |
| C1 n11-shared - n11-bcl | nats | +10.7 | [-82.9, +97.9] 95.3% | 0.938 | 4+/3- | -131.1..+117.2 | 7 | +3.0% |
| C2 n11-shared - n10-shared | dekaf | +39.1 | [+20.1, +57.9] 95.3% | 0.016 | 7+/0- | +20.1..+58.1 | 7 | +7.6% |
| C2 n11-shared - n10-shared | nats | +60.8 | [+2.0, +102.6] 95.3% | 0.047 | 6+/1- | -29.4..+113.9 | 7 | +13.8% |
| n11-bcl - n10-bcl | dekaf | +50.6 | [+37.2, +65.6] 95.3% | 0.016 | 7+/0- | +34.1..+72.4 | 7 | +8.4% |
| n11-bcl - n10-bcl | nats | +45.1 | [-20.1, +108.8] 95.3% | 0.078 | 6+/1- | -44.4..+134.8 | 7 | +11.1% |

### Lane A CPU per run under three statistics (batch 100, us/msg)

Burst = a sample above 1.2 x the run's minimum sample. Statistics: median of the five samples (the summary), minimum, and median of the non-burst samples.

| Transport | Runs | Runs with a burst | Bursts by sample index | Burst size (median, us/msg) | Run seconds (min..max) | Shortest runs (median CPU us/msg) |
| --- | --- | --- | --- | --- | --- | --- |
| dekaf | 50 | 50 | 2: 48, 3: 2, 4: 2 | +40.5 | 9..17 | 0065 n10-shared#2 (60.5), 0084 n10-bcl (61.5) |
| nats | 50 | 37 | 1: 1, 2: 34, 3: 6 | +32.1 | 5..18 | 0032 n10-bcl@11 (138.9) |

| Pair | Transport | Statistic | HL | exact interval (level) | signed-rank p | signs | min..max | n |
| --- | --- | --- | --- | --- | --- | --- | --- | --- |
| n11-bcl - n10-bcl | dekaf | median | -2.36 | [-3.54, -1.33] 95.3% | 0.016 | 0+/7- | -4.08..-1.02 | 7 |
| n11-bcl - n10-bcl | dekaf | min | -3.39 | [-4.14, -2.72] 95.3% | 0.016 | 0+/7- | -4.69..-2.11 | 7 |
| n11-bcl - n10-bcl | dekaf | non-burst median | -2.75 | [-3.66, -2.10] 95.3% | 0.016 | 0+/7- | -4.14..-2.08 | 7 |
| n11-bcl - n10-bcl | nats | median | +11.13 | [+5.36, +23.33] 95.3% | 0.016 | 7+/0- | +0.64..+34.37 | 7 |
| n11-bcl - n10-bcl | nats | min | +10.88 | [+5.16, +23.03] 95.3% | 0.016 | 7+/0- | +0.04..+34.16 | 7 |
| n11-bcl - n10-bcl | nats | non-burst median | +11.82 | [+5.18, +23.02] 95.3% | 0.031 | 6+/1- | -0.01..+33.13 | 7 |
| n11-shared - n10-shared | dekaf | median | -2.89 | [-4.79, -1.60] 95.3% | 0.016 | 0+/7- | -5.83..-1.51 | 7 |
| n11-shared - n10-shared | dekaf | min | -3.26 | [-3.92, -1.62] 95.3% | 0.016 | 0+/7- | -4.08..-0.41 | 7 |
| n11-shared - n10-shared | dekaf | non-burst median | -3.01 | [-4.44, -1.23] 95.3% | 0.016 | 0+/7- | -5.03..-0.18 | 7 |
| n11-shared - n10-shared | nats | median | +23.50 | [+5.89, +43.12] 95.3% | 0.016 | 7+/0- | +1.71..+49.23 | 7 |
| n11-shared - n10-shared | nats | min | +20.77 | [+2.62, +38.64] 95.3% | 0.016 | 7+/0- | +1.18..+42.02 | 7 |
| n11-shared - n10-shared | nats | non-burst median | +22.57 | [+3.74, +42.43] 95.3% | 0.016 | 7+/0- | +1.88..+48.64 | 7 |
| ra-keep - n11-shared | - | - | not applicable: ra-keep has no lane A rounds | | | | | |
| ra-keep-pubra - ra-keep | - | - | not applicable: ra-keep-pubra has no lane A rounds | | | | | |

### ~1 MiB outlier samples (> 200 B/msg above the run median)

8 of 500 batch-100 samples. The run summary is the median of five samples, so one outlier per run does not move it.

| Run | Sample | Above median (B/msg) |
| --- | --- | --- |
| 0014 | 3 | +514.3 |
| 0021 | 4 | +523.8 |
| 0023 | 4 | +530.3 |
| 0026 | 2 | +543.2 |
| 0030 | 0 | +527.7 |
| 0031 | 2 | +509.0 |
| 0036 | 4 | +537.2 |
| 0037 | 2 | +553.6 |

## 4c. Lane C launch-to-launch spread over identical-code pairs

not applicable: no lane C results in this session

## 5. Step-down events (matrix.log)

not applicable: no lane B runs in this session

