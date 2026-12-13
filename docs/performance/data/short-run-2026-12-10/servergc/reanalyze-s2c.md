# Second-pass reanalysis (servergc)

Lane B stall rule for sections 2 and 3: **s2c**.

## 1. Lane B disturbances, screen failures and WAL sync

Screen failures per arm at the final rate (rounds + A/A, final attempts). The reference arm cannot fail at the final rate by construction (a failure steps the rate down), so its cell is not a failure rate:

| Transport | Rate | n10-bcl | n10-shared | n10-shared#2 | n11-bcl | n11-shared |
| --- | --- | --- | --- | --- | --- | --- |
| amqp10 | 3000 | 0/7 | 0/7 (ref.) | 0/7 (ref.) | 0/7 | 0/7 |
| dekaf | 1500 | 0/7 | 0/7 (ref.) | 0/7 (ref.) | 0/7 | 0/7 |
| nats | 3000 | 0/7 | 0/7 (ref.) | 0/7 (ref.) | 0/7 | 0/7 |

All lane B runs (every rate, phase and attempt): 124, failed the screen 3.

### The rules side by side

| Rule | Flagged | Flagged but pass the screen | Of them A/A runs |
| --- | --- | --- | --- |
| s2c | 14 | 11 | 0 |
| screen | 3 | 0 | 0 |
| p99 | 10 | 7 | 0 |
| wal | 9 | 6 | 0 |

Producer-commit p99 splits the runs with an empty gap: 110 runs at or below 19.6 ms, 14 at or above 20.1 ms; 3 runs dropped offers.

| Run | Transport | Rate | Phase | Arm | Screen | p99 ms | Prod.-commit p99 | Dropped | 1st/2nd half p99 | Sched. lag p99 | ms/WAL sync |
| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |
| 0046 | amqp10 | 3000 | round2 | n11-shared | pass | 59.9 | 38.2 | 0 | 16.1 / 65.4 | 4.4 | 1.03 |
| 0053 | amqp10 | 3000 | round3 | n10-bcl | pass | 14.7 | 20.1 | 0 | 15.7 / 13.6 | 4.4 | 0.80 |
| 0055 | amqp10 | 3000 | round4 | n10-bcl | pass | 52.1 | 41.9 | 0 | 15.8 / 56.2 | 4.4 | 1.07 |
| 0067 | amqp10 | 3000 | round6 | n10-shared | pass | 65.3 | 51.0 | 0 | 55.1 / 69.9 | 4.4 | 1.76 |
| 0113 | dekaf | 1500 | warmup0 | n10-shared | pass | 15.6 | 21.4 | 0 | 17.9 / 12.9 | 4.3 | 0.76 |
| 0114 | dekaf | 1500 | warmup0 | n10-shared | FAIL | 120.8 | 1940.0 | 2560 | 91.6 / 196.3 | 4.3 | 6.72 |
| 0128 | dekaf | 1500 | round3 | n11-bcl | pass | 15.4 | 24.1 | 0 | 10.8 / 23.7 | 4.4 | 0.82 |
| 0140 | dekaf | 1500 | round5 | n11-shared | FAIL | 58.9 | 1211.7 | 1160 | 16.6 / 70.2 | 4.4 | 1.30 |
| 0149 | dekaf | 1500 | round6 | n10-shared#2 | FAIL | 88.7 | 1250.1 | 1180 | 11.5 / 100.1 | 4.3 | 1.18 |
| 0192 | nats | 3000 | warmup0 | n10-shared | pass | 22.3 | 26.8 | 0 | 10.7 / 29.6 | 4.5 | 0.83 |
| 0201 | nats | 3000 | round2 | n10-shared#2 | pass | 36.9 | 29.7 | 0 | 38.5 / 35.9 | 4.4 | 1.32 |
| 0209 | nats | 3000 | round3 | n11-shared | pass | 29.1 | 28.4 | 0 | 11.6 / 34.3 | 4.4 | 0.97 |
| 0213 | nats | 3000 | round4 | n11-shared | pass | 37.9 | 29.7 | 0 | 37.6 / 38.3 | 4.4 | 1.41 |
| 0228 | nats | 3000 | round7 | n10-shared | pass | 36.9 | 36.0 | 0 | 31.6 / 41.5 | 4.4 | 1.18 |

ms/WAL sync median: passing 0.78 (max 1.76, run 0067), failed 1.30, session 0.78.

| Threshold | Failures flagged | Passing runs flagged | Flagged among p99 <= 15 ms |
| --- | --- | --- | --- |
| > 1.0 ms | 3/3 | 6/121 | 0/100 |
| > 1.3 x session median (1.01 ms) | 3/3 | 6/121 | 0/100 |

### Disturbance episodes (rule s2c: consecutive disturbed runs in sequence order)

| # | Transport | Runs | Length | Max prod.-commit p99 | Escalates | Arms |
| --- | --- | --- | --- | --- | --- | --- |
| 1 | amqp10 | 0046-0046 | 1 | 38.2 | - | n11-shared |
| 2 | amqp10 | 0053-0053 | 1 | 20.1 | - | n10-bcl |
| 3 | amqp10 | 0055-0055 | 1 | 41.9 | - | n10-bcl |
| 4 | amqp10 | 0067-0067 | 1 | 51.0 | - | n10-shared |
| 5 | dekaf | 0113-0114 | 2 | 1940.0 | yes | n10-shared, n10-shared |
| 6 | dekaf | 0128-0128 | 1 | 24.1 | - | n11-bcl |
| 7 | dekaf | 0140-0140 | 1 | 1211.7 | - | n11-shared |
| 8 | dekaf | 0149-0149 | 1 | 1250.1 | - | n10-shared#2 |
| 9 | nats | 0192-0192 | 1 | 26.8 | - | n10-shared |
| 10 | nats | 0201-0201 | 1 | 29.7 | - | n10-shared#2 |
| 11 | nats | 0209-0209 | 1 | 28.4 | - | n11-shared |
| 12 | nats | 0213-0213 | 1 | 29.7 | - | n11-shared |
| 13 | nats | 0228-0228 | 1 | 36.0 | - | n10-shared |

| Transport | Runs | Disturbed | Runs test: runs (expected) | p (clustering, exact) | P(disturbed \| previous disturbed) | Base rate |
| --- | --- | --- | --- | --- | --- | --- |
| amqp10 | 40 | 4 | 9 (8.2) | 1.0000 | 0.00 | 0.10 |
| dekaf | 43 | 5 | 8 (9.8) | 0.1274 | 0.20 | 0.12 |
| nats | 41 | 5 | 10 (9.8) | 0.5668 | 0.00 | 0.12 |
| all | 124 | 14 | - | - | 0.07 | 0.11 |

## 2. Paired effects (arm - against), all pairs vs undisturbed pairs (rule: s2c)

Columns per block: HL | exact interval (level) | signed-rank p | signs | min..max | n. Exact intervals are Walsh intervals for the HL estimate (95.3% at n = 7); "n too small" below a 90% achieved level. Dropped = run ids removed by the rule. Rel. = median of undisturbed arm/against - 1. Lane A is never filtered.

### C1: n11-shared - n11-bcl

| Transport | Metric | All: HL | exact interval (level) | signed-rank p | signs | min..max | n | Undisturbed: HL | exact interval (level) | signed-rank p | signs | min..max | n | Dropped | Rel. |
| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |
| amqp10 | A alloc B/msg (primary) | -272.5 | [-279.5, -266.2] 95.3% | 0.016 | 0+/7- | -281.4..-263.5 | 7 | (not filtered) | | | | | | - | - |
| amqp10 | A CPU us/msg | -0.5 | [-3.5, +1.3] 95.3% | 0.469 | 3+/4- | -5.6..+1.8 | 7 | (not filtered) | | | | | | - | - |
| amqp10 | A throughput msg/s | -85.7 | [-413.2, +241.1] 95.3% | 0.297 | 2+/5- | -590.9..+553.6 | 7 | (not filtered) | | | | | | - | - |
| amqp10 | B p99 ms | -0.1 | [-0.3, +0.6] 95.3% | 0.688 | 3+/4- | -0.4..+1.2 | 7 | -0.1 | [-0.3, +0.6] 95.3% | 0.688 | 3+/4- | -0.4..+1.2 | 7 | - | -0.5% |
| amqp10 | B gen0 | +0.8 | [-4.0, +6.0] 95.3% | 0.891 | 4+/3- | -6.0..+7.0 | 7 | +0.8 | [-4.0, +6.0] 95.3% | 0.891 | 4+/3- | -6.0..+7.0 | 7 | - | +1.0% |
| amqp10 | B GC pause ms | -2.1 | [-5.6, +1.1] 95.3% | 0.219 | 2+/5- | -7.0..+2.7 | 7 | -2.1 | [-5.6, +1.1] 95.3% | 0.219 | 2+/5- | -7.0..+2.7 | 7 | - | -1.5% |
| amqp10 | B CPU us/msg (whole process) | -6.4 | [-17.0, +5.3] 95.3% | 0.297 | 2+/5- | -25.6..+12.4 | 7 | -6.4 | [-17.0, +5.3] 95.3% | 0.297 | 2+/5- | -25.6..+12.4 | 7 | - | -0.8% |
| amqp10 | B alloc B/msg (whole process, info) | -374.9 | [-395.0, -353.6] 95.3% | 0.016 | 0+/7- | -401.3..-341.5 | 7 | -374.9 | [-395.0, -353.6] 95.3% | 0.016 | 0+/7- | -401.3..-341.5 | 7 | - | -1.2% |
| dekaf | A alloc B/msg (primary) | -200.6 | [-209.6, -188.6] 95.3% | 0.016 | 0+/7- | -210.2..-181.8 | 7 | (not filtered) | | | | | | - | - |
| dekaf | A CPU us/msg | -1.0 | [-3.3, +0.7] 95.3% | 0.297 | 3+/4- | -4.6..+1.2 | 7 | (not filtered) | | | | | | - | - |
| dekaf | A throughput msg/s | +467.3 | [-14.3, +1213.2] 95.3% | 0.078 | 6+/1- | -96.2..+1494.2 | 7 | (not filtered) | | | | | | - | - |
| dekaf | B p99 ms | +0.2 | [-0.1, +0.7] 95.3% | 0.219 | 5+/2- | -0.3..+1.0 | 7 | +0.2 | [-0.1, +0.7] 95.3% | 0.219 | 5+/2- | -0.3..+1.0 | 7 | - | +1.4% |
| dekaf | B gen0 | +7.0 | [+4.0, +13.5] 95.3% | 0.016 | 7+/0- | +2.0..+20.0 | 7 | +7.0 | [+4.0, +13.5] 95.3% | 0.016 | 7+/0- | +2.0..+20.0 | 7 | - | +5.0% |
| dekaf | B GC pause ms | +2.2 | [+0.9, +7.1] 95.3% | 0.016 | 7+/0- | +0.3..+11.9 | 7 | +2.2 | [+0.9, +7.1] 95.3% | 0.016 | 7+/0- | +0.3..+11.9 | 7 | - | +2.1% |
| dekaf | B CPU us/msg (whole process) | -4.1 | [-14.1, +9.0] 95.3% | 0.688 | 2+/5- | -18.9..+19.8 | 7 | -4.1 | [-14.1, +9.0] 95.3% | 0.688 | 2+/5- | -18.9..+19.8 | 7 | - | -0.8% |
| dekaf | B alloc B/msg (whole process, info) | -426.8 | [-433.0, -408.4] 95.3% | 0.016 | 0+/7- | -433.6..-397.8 | 7 | -426.8 | [-433.0, -408.4] 95.3% | 0.016 | 0+/7- | -433.6..-397.8 | 7 | - | -1.4% |
| nats | A alloc B/msg (primary) | -115.4 | [-154.3, -88.7] 95.3% | 0.016 | 0+/7- | -156.7..-83.3 | 7 | (not filtered) | | | | | | - | - |
| nats | A CPU us/msg | +11.0 | [-26.3, +32.4] 95.3% | 0.578 | 4+/3- | -49.8..+39.5 | 7 | (not filtered) | | | | | | - | - |
| nats | A throughput msg/s | -352.1 | [-1603.2, +1538.4] 95.3% | 0.812 | 3+/4- | -2234.4..+2199.4 | 7 | (not filtered) | | | | | | - | - |
| nats | B p99 ms | +0.1 | [-0.3, +0.3] 95.3% | 0.812 | 4+/3- | -0.3..+0.5 | 7 | +0.1 | [-0.3, +0.3] 95.3% | 0.812 | 4+/3- | -0.3..+0.5 | 7 | - | +0.6% |
| nats | B gen0 | -1.0 | [-4.0, +1.0] 95.3% | 0.438 | 2+/4- | -4.0..+2.0 | 7 | -1.0 | [-4.0, +1.0] 95.3% | 0.438 | 2+/4- | -4.0..+2.0 | 7 | - | -1.5% |
| nats | B GC pause ms | -1.8 | [-4.2, +1.2] 95.3% | 0.219 | 2+/5- | -5.4..+3.1 | 7 | -1.8 | [-4.2, +1.2] 95.3% | 0.219 | 2+/5- | -5.4..+3.1 | 7 | - | -4.5% |
| nats | B CPU us/msg (whole process) | -2.6 | [-13.9, +8.9] 95.3% | 0.578 | 3+/4- | -15.0..+10.5 | 7 | -2.6 | [-13.9, +8.9] 95.3% | 0.578 | 3+/4- | -15.0..+10.5 | 7 | - | -0.7% |
| nats | B alloc B/msg (whole process, info) | -277.5 | [-308.4, -240.2] 95.3% | 0.016 | 0+/7- | -323.8..-221.5 | 7 | -277.5 | [-308.4, -240.2] 95.3% | 0.016 | 0+/7- | -323.8..-221.5 | 7 | - | -0.8% |

### C2: n11-shared - n10-shared

| Transport | Metric | All: HL | exact interval (level) | signed-rank p | signs | min..max | n | Undisturbed: HL | exact interval (level) | signed-rank p | signs | min..max | n | Dropped | Rel. |
| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |
| amqp10 | A alloc B/msg (primary) | -2.4 | [-5.4, +2.0] 95.3% | 0.156 | 2+/5- | -6.5..+4.0 | 7 | (not filtered) | | | | | | - | - |
| amqp10 | A CPU us/msg | +3.5 | [+1.3, +5.1] 95.3% | 0.031 | 6+/1- | -0.0..+5.9 | 7 | (not filtered) | | | | | | - | - |
| amqp10 | A throughput msg/s | -215.0 | [-645.1, +53.1] 95.3% | 0.109 | 2+/5- | -952.9..+207.6 | 7 | (not filtered) | | | | | | - | - |
| amqp10 | B p99 ms | -0.1 | [-0.8, +0.7] 95.3% | 0.938 | 3+/4- | -1.3..+1.3 | 7 | -0.1 | [-0.8, +0.7] 95.3% | 0.938 | 3+/4- | -1.3..+1.3 | 7 | - | -1.3% |
| amqp10 | B gen0 | -1.0 | [-7.0, +5.0] 95.3% | 0.688 | 3+/4- | -8.0..+6.0 | 7 | -1.0 | [-7.0, +5.0] 95.3% | 0.688 | 3+/4- | -8.0..+6.0 | 7 | - | -2.1% |
| amqp10 | B GC pause ms | -2.1 | [-5.5, +1.6] 95.3% | 0.219 | 2+/5- | -7.0..+3.7 | 7 | -2.1 | [-5.5, +1.6] 95.3% | 0.219 | 2+/5- | -7.0..+3.7 | 7 | - | -4.3% |
| amqp10 | B CPU us/msg (whole process) | +36.8 | [+4.4, +54.4] 95.3% | 0.031 | 6+/1- | -1.3..+55.8 | 7 | +36.8 | [+4.4, +54.4] 95.3% | 0.031 | 6+/1- | -1.3..+55.8 | 7 | - | +6.0% |
| amqp10 | B alloc B/msg (whole process, info) | -331.5 | [-403.7, -282.4] 95.3% | 0.016 | 0+/7- | -418.2..-253.4 | 7 | -331.5 | [-403.7, -282.4] 95.3% | 0.016 | 0+/7- | -418.2..-253.4 | 7 | - | -1.0% |
| dekaf | A alloc B/msg (primary) | +1.7 | [+1.4, +2.1] 95.3% | 0.016 | 7+/0- | +1.2..+2.1 | 7 | (not filtered) | | | | | | - | - |
| dekaf | A CPU us/msg | -2.6 | [-4.6, -0.6] 95.3% | 0.031 | 1+/6- | -5.1..+0.4 | 7 | (not filtered) | | | | | | - | - |
| dekaf | A throughput msg/s | -209.4 | [-641.0, +328.4] 95.3% | 0.375 | 3+/4- | -964.1..+533.2 | 7 | (not filtered) | | | | | | - | - |
| dekaf | B p99 ms | +0.2 | [-0.5, +0.7] 95.3% | 0.688 | 5+/2- | -0.7..+1.1 | 7 | +0.2 | [-0.5, +0.7] 95.3% | 0.688 | 5+/2- | -0.7..+1.1 | 7 | - | +1.6% |
| dekaf | B gen0 | +9.5 | [+6.0, +17.0] 95.3% | 0.016 | 7+/0- | +5.0..+24.0 | 7 | +9.5 | [+6.0, +17.0] 95.3% | 0.016 | 7+/0- | +5.0..+24.0 | 7 | - | +6.6% |
| dekaf | B GC pause ms | +2.8 | [-0.7, +7.1] 95.3% | 0.109 | 5+/2- | -2.3..+7.7 | 7 | +2.8 | [-0.7, +7.1] 95.3% | 0.109 | 5+/2- | -2.3..+7.7 | 7 | - | +3.2% |
| dekaf | B CPU us/msg (whole process) | -13.6 | [-26.6, -8.3] 95.3% | 0.016 | 0+/7- | -38.4..-4.7 | 7 | -13.6 | [-26.6, -8.3] 95.3% | 0.016 | 0+/7- | -38.4..-4.7 | 7 | - | -1.8% |
| dekaf | B alloc B/msg (whole process, info) | -91.4 | [-113.2, -77.3] 95.3% | 0.016 | 0+/7- | -131.0..-68.4 | 7 | -91.4 | [-113.2, -77.3] 95.3% | 0.016 | 0+/7- | -131.0..-68.4 | 7 | - | -0.3% |
| nats | A alloc B/msg (primary) | +14.2 | [-9.3, +39.3] 95.3% | 0.156 | 6+/1- | -26.9..+41.6 | 7 | (not filtered) | | | | | | - | - |
| nats | A CPU us/msg | +23.2 | [+3.0, +48.5] 95.3% | 0.031 | 6+/1- | -3.7..+51.6 | 7 | (not filtered) | | | | | | - | - |
| nats | A throughput msg/s | -1230.2 | [-2552.8, +662.9] 95.3% | 0.156 | 1+/6- | -2802.8..+2079.4 | 7 | (not filtered) | | | | | | - | - |
| nats | B p99 ms | +1.0 | [+0.3, +1.4] 95.3% | 0.031 | 6+/1- | -0.1..+1.5 | 7 | +1.0 | [+0.3, +1.4] 95.3% | 0.031 | 6+/1- | -0.1..+1.5 | 7 | - | +12.3% |
| nats | B gen0 | +5.5 | [+3.0, +9.0] 95.3% | 0.016 | 7+/0- | +2.0..+11.0 | 7 | +5.5 | [+3.0, +9.0] 95.3% | 0.016 | 7+/0- | +2.0..+11.0 | 7 | - | +8.8% |
| nats | B GC pause ms | +3.6 | [+2.5, +7.1] 95.3% | 0.016 | 7+/0- | +2.5..+9.2 | 7 | +3.6 | [+2.5, +7.1] 95.3% | 0.016 | 7+/0- | +2.5..+9.2 | 7 | - | +5.1% |
| nats | B CPU us/msg (whole process) | +77.5 | [+65.6, +88.1] 95.3% | 0.016 | 7+/0- | +57.1..+95.9 | 7 | +77.5 | [+65.6, +88.1] 95.3% | 0.016 | 7+/0- | +57.1..+95.9 | 7 | - | +9.4% |
| nats | B alloc B/msg (whole process, info) | -149.7 | [-198.0, -114.1] 95.3% | 0.016 | 0+/7- | -227.7..-106.0 | 7 | -149.7 | [-198.0, -114.1] 95.3% | 0.016 | 0+/7- | -227.7..-106.0 | 7 | - | -0.4% |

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

n per arm: n10-bcl 7, n10-shared 7, n11-bcl 7, n11-shared 7, ra-all 0, ra-keep 0, ra-keep-pubra 0, n10-shared#2 7. Residual SD 44.6 (df 30); with round terms 35.3 (df 24); residual lag-1 autocorrelation in sequence order +0.27; commits-per-message slope: undisturbed 2,068, all runs 2,068.

| Contrast | Estimate [95% CI] | + round | Rank-sum p | Adj. (undist. slope) | Adj. (all-run slope) | + wal | n |
| --- | --- | --- | --- | --- | --- | --- | --- |
| C1 n11-shared - n11-bcl | -374.2 [-423.0, -325.5] | -374.2 [-413.2, -335.3] | 0.0006 | -361.2 | -361.2 | -374.9 [-424.1, -325.7] | 7/7 |
| C2 n11-shared - n10-shared | -335.2 [-383.9, -286.5] | -335.2 [-374.1, -296.3] | 0.0006 | -534.6 (mediator) | -534.6 (mediator) | -340.9 [-392.4, -289.4] | 7/7 |
| C3 | no data | | | | | | |
| C4 | no data | | | | | | |
| C5 | no data | | | | | | |
| ra-all - ra-keep-pubra | no data | | | | | | |
| n11-bcl - n10-bcl | -340.7 [-389.5, -292.0] | -340.7 [-379.7, -301.8] | 0.0006 | -522.5 (mediator) | -522.5 (mediator) | -345.5 [-396.2, -294.7] | 7/7 |

### dekaf alloc B/msg

n per arm: n10-bcl 7, n10-shared 7, n11-bcl 7, n11-shared 7, ra-all 0, ra-keep 0, ra-keep-pubra 0, n10-shared#2 6. Residual SD 1427.4 (df 29); with round terms 1432.6 (df 23); residual lag-1 autocorrelation in sequence order -0.00; commits-per-message slope: undisturbed -288,940, all runs -288,940.

| Contrast | Estimate [95% CI] | + round | Rank-sum p | Adj. (undist. slope) | Adj. (all-run slope) | + wal | n |
| --- | --- | --- | --- | --- | --- | --- | --- |
| C1 n11-shared - n11-bcl | -422.2 [-1982.6, +1138.3] | -422.2 [-2006.2, +1161.9] | 0.0006 | -748.3 | -748.3 | -452.2 [-2036.6, +1132.2] | 7/7 |
| C2 n11-shared - n10-shared | -93.3 [-1653.7, +1467.1] | -93.3 [-1677.4, +1490.7] | 0.0006 | -122.2 (mediator) | -122.2 (mediator) | +12.5 [-1611.2, +1636.3] | 7/7 |
| C3 | no data | | | | | | |
| C4 | no data | | | | | | |
| C5 | no data | | | | | | |
| ra-all - ra-keep-pubra | no data | | | | | | |
| n11-bcl - n10-bcl | +1113.6 [-446.8, +2674.0] | +1113.6 [-470.4, +2697.7] | 0.0262 | +1309.7 (mediator) | +1309.7 (mediator) | +1138.8 [-444.5, +2722.2] | 7/7 |

### nats alloc B/msg

n per arm: n10-bcl 7, n10-shared 7, n11-bcl 7, n11-shared 7, ra-all 0, ra-keep 0, ra-keep-pubra 0, n10-shared#2 7. Residual SD 38.5 (df 30); with round terms 36.1 (df 24); residual lag-1 autocorrelation in sequence order +0.09; commits-per-message slope: undisturbed 2,254, all runs 2,254.

| Contrast | Estimate [95% CI] | + round | Rank-sum p | Adj. (undist. slope) | Adj. (all-run slope) | + wal | n |
| --- | --- | --- | --- | --- | --- | --- | --- |
| C1 n11-shared - n11-bcl | -277.1 [-319.1, -235.0] | -277.1 [-316.9, -237.3] | 0.0006 | -277.5 | -277.5 | -277.5 [-319.4, -235.5] | 7/7 |
| C2 n11-shared - n10-shared | -152.4 [-194.4, -110.4] | -152.4 [-192.2, -112.6] | 0.0006 | -497.0 (mediator) | -497.0 (mediator) | -162.4 [-208.4, -116.4] | 7/7 |
| C3 | no data | | | | | | |
| C4 | no data | | | | | | |
| C5 | no data | | | | | | |
| ra-all - ra-keep-pubra | no data | | | | | | |
| n11-bcl - n10-bcl | -115.2 [-157.2, -73.2] | -115.2 [-155.0, -75.4] | 0.0006 | -492.2 (mediator) | -492.2 (mediator) | -122.7 [-167.0, -78.4] | 7/7 |

### amqp10 CPU us/msg

n per arm: n10-bcl 7, n10-shared 7, n11-bcl 7, n11-shared 7, ra-all 0, ra-keep 0, ra-keep-pubra 0, n10-shared#2 7. Residual SD 16.1 (df 30); with round terms 14.4 (df 24); residual lag-1 autocorrelation in sequence order -0.05; commits-per-message slope: undisturbed 529, all runs 529.

| Contrast | Estimate [95% CI] | + round | Rank-sum p | Adj. (undist. slope) | Adj. (all-run slope) | + wal | n |
| --- | --- | --- | --- | --- | --- | --- | --- |
| C1 n11-shared - n11-bcl | -6.4 [-24.0, +11.3] | -6.4 [-22.2, +9.5] | 0.7104 | -3.0 | -3.0 | -6.8 [-24.2, +10.6] | 7/7 |
| C2 n11-shared - n10-shared | +34.2 [+16.6, +51.8] | +34.2 [+18.3, +50.1] | 0.0070 | -16.8 (mediator) | -16.8 (mediator) | +30.6 [+12.3, +48.8] | 7/7 |
| C3 | no data | | | | | | |
| C4 | no data | | | | | | |
| C5 | no data | | | | | | |
| ra-all - ra-keep-pubra | no data | | | | | | |
| n11-bcl - n10-bcl | +36.3 [+18.6, +53.9] | +36.3 [+20.4, +52.1] | 0.0023 | -10.2 (mediator) | -10.2 (mediator) | +33.2 [+15.3, +51.2] | 7/7 |

### dekaf CPU us/msg

n per arm: n10-bcl 7, n10-shared 7, n11-bcl 7, n11-shared 7, ra-all 0, ra-keep 0, ra-keep-pubra 0, n10-shared#2 6. Residual SD 7.7 (df 29); with round terms 7.3 (df 23); residual lag-1 autocorrelation in sequence order -0.06; commits-per-message slope: undisturbed -1,605, all runs -1,605.

| Contrast | Estimate [95% CI] | + round | Rank-sum p | Adj. (undist. slope) | Adj. (all-run slope) | + wal | n |
| --- | --- | --- | --- | --- | --- | --- | --- |
| C1 n11-shared - n11-bcl | -2.6 [-11.0, +5.8] | -2.6 [-10.6, +5.5] | 0.4557 | -4.4 | -4.4 | -2.8 [-11.3, +5.7] | 7/7 |
| C2 n11-shared - n10-shared | -16.3 [-24.8, -7.9] | -16.3 [-24.4, -8.3] | 0.0006 | -16.5 (mediator) | -16.5 (mediator) | -15.6 [-24.4, -6.9] | 7/7 |
| C3 | no data | | | | | | |
| C4 | no data | | | | | | |
| C5 | no data | | | | | | |
| ra-all - ra-keep-pubra | no data | | | | | | |
| n11-bcl - n10-bcl | -8.0 [-16.4, +0.5] | -8.0 [-16.0, +0.1] | 0.0728 | -6.9 (mediator) | -6.9 (mediator) | -7.8 [-16.3, +0.7] | 7/7 |

### nats CPU us/msg

n per arm: n10-bcl 7, n10-shared 7, n11-bcl 7, n11-shared 7, ra-all 0, ra-keep 0, ra-keep-pubra 0, n10-shared#2 7. Residual SD 9.6 (df 30); with round terms 9.7 (df 24); residual lag-1 autocorrelation in sequence order -0.12; commits-per-message slope: undisturbed 215, all runs 215.

| Contrast | Estimate [95% CI] | + round | Rank-sum p | Adj. (undist. slope) | Adj. (all-run slope) | + wal | n |
| --- | --- | --- | --- | --- | --- | --- | --- |
| C1 n11-shared - n11-bcl | -3.0 [-13.5, +7.4] | -3.0 [-13.8, +7.7] | 0.5350 | -3.1 | -3.1 | -3.3 [-12.5, +5.9] | 7/7 |
| C2 n11-shared - n10-shared | +76.5 [+66.0, +87.0] | +76.5 [+65.7, +87.2] | 0.0006 | +43.6 (mediator) | +43.6 (mediator) | +70.1 [+60.0, +80.2] | 7/7 |
| C3 | no data | | | | | | |
| C4 | no data | | | | | | |
| C5 | no data | | | | | | |
| ra-all - ra-keep-pubra | no data | | | | | | |
| n11-bcl - n10-bcl | +81.7 [+71.2, +92.2] | +81.7 [+71.0, +92.4] | 0.0006 | +45.7 (mediator) | +45.7 (mediator) | +76.9 [+67.2, +86.6] | 7/7 |

## 3. Undisturbed lane B medians (final rate, rounds, rule: s2c)

| Transport | Arm | n | alloc B/msg | CPU us/msg | p99 ms | commits/msg | inbox mean group |
| --- | --- | --- | --- | --- | --- | --- | --- |
| amqp10 | n10-bcl | 7 | 32,247 | 715.1 | 14.11 | 1.348 | 2.03 |
| amqp10 | n10-shared | 7 | 31,881 | 704.8 | 14.61 | 1.334 | 2.06 |
| amqp10 | n10-shared#2 | 7 | 31,894 | 714.4 | 14.59 | 1.342 | 2.04 |
| amqp10 | n11-bcl | 7 | 31,924 | 751.1 | 14.27 | 1.439 | 1.86 |
| amqp10 | n11-shared | 7 | 31,558 | 749.9 | 14.68 | 1.432 | 1.87 |
| dekaf | n10-bcl | 7 | 29,565 | 686.1 | 10.87 | 0.666 | 7.82 |
| dekaf | n10-shared | 7 | 29,169 | 691.0 | 10.90 | 0.666 | 7.83 |
| dekaf | n10-shared#2 | 6 | 29,178 | 688.9 | 10.79 | 0.665 | 7.87 |
| dekaf | n11-bcl | 7 | 29,497 | 681.1 | 10.76 | 0.667 | 7.82 |
| dekaf | n11-shared | 7 | 29,080 | 675.3 | 10.93 | 0.666 | 7.84 |
| nats | n10-bcl | 7 | 35,277 | 823.0 | 9.39 | 1.105 | 2.75 |
| nats | n10-shared | 7 | 35,035 | 832.5 | 9.24 | 1.116 | 2.71 |
| nats | n10-shared#2 | 7 | 35,046 | 828.0 | 9.18 | 1.107 | 2.75 |
| nats | n11-bcl | 7 | 35,161 | 909.6 | 10.26 | 1.271 | 2.24 |
| nats | n11-shared | 7 | 34,899 | 909.7 | 10.28 | 1.277 | 2.23 |

## 4. Lane A CPU us/msg per round, .NET 10 vs .NET 11

### amqp10

| Arm | r1 | r2 | r3 | r4 | r5 | r6 | r7 |
| --- | --- | --- | --- | --- | --- | --- | --- |
| n10-bcl | 88.1 | 87.9 | 88.1 | 90.5 | 87.9 | 90.1 | 89.2 |
| n10-shared | 91.1 | 86.1 | 88.7 | 88.9 | 87.2 | 87.9 | 86.0 |
| n11-bcl | 90.3 | 93.7 | 93.4 | 92.0 | 93.0 | 92.5 | 91.2 |
| n11-shared | 91.1 | 88.1 | 94.6 | 93.8 | 91.6 | 90.5 | 90.3 |

| Pair | HL | exact interval (level) | signed-rank p | signs | min..max | n |
| --- | --- | --- | --- | --- | --- | --- |
| n11-bcl - n10-bcl | +3.6 | [+1.9, +5.5] 95.3% | 0.016 | 7+/0- | +1.5..+5.9 | 7 |
| n11-shared - n10-shared | +3.5 | [+1.3, +5.1] 95.3% | 0.031 | 6+/1- | -0.0..+5.9 | 7 |

### dekaf

| Arm | r1 | r2 | r3 | r4 | r5 | r6 | r7 |
| --- | --- | --- | --- | --- | --- | --- | --- |
| n10-bcl | 59.9 | 59.6 | 60.3 | 58.8 | 61.6 | 61.7 | 59.5 |
| n10-shared | 62.1 | 61.0 | 61.3 | 61.4 | 59.0 | 59.5 | 59.7 |
| n11-bcl | 58.4 | 59.3 | 62.4 | 58.8 | 58.2 | 57.8 | 59.1 |
| n11-shared | 57.5 | 59.4 | 57.8 | 56.3 | 59.4 | 58.4 | 57.1 |

| Pair | HL | exact interval (level) | signed-rank p | signs | min..max | n |
| --- | --- | --- | --- | --- | --- | --- |
| n11-bcl - n10-bcl | -0.9 | [-3.4, +0.9] 95.3% | 0.219 | 2+/5- | -3.9..+2.1 | 7 |
| n11-shared - n10-shared | -2.6 | [-4.6, -0.6] 95.3% | 0.031 | 1+/6- | -5.1..+0.4 | 7 |

### nats

| Arm | r1 | r2 | r3 | r4 | r5 | r6 | r7 |
| --- | --- | --- | --- | --- | --- | --- | --- |
| n10-bcl | 80.8 | 84.4 | 75.1 | 84.7 | 81.9 | 82.8 | 82.5 |
| n10-shared | 74.7 | 86.0 | 78.3 | 79.8 | 79.0 | 80.9 | 81.1 |
| n11-bcl | 84.2 | 86.1 | 138.0 | 89.3 | 95.8 | 90.7 | 93.1 |
| n11-shared | 89.4 | 82.3 | 88.1 | 114.6 | 127.5 | 88.0 | 132.6 |

| Pair | HL | exact interval (level) | signed-rank p | signs | min..max | n |
| --- | --- | --- | --- | --- | --- | --- |
| n11-bcl - n10-bcl | +8.3 | [+3.2, +36.7] 95.3% | 0.016 | 7+/0- | +1.7..+62.8 | 7 |
| n11-shared - n10-shared | +23.2 | [+3.0, +48.5] 95.3% | 0.031 | 6+/1- | -3.7..+51.6 | 7 |

## 4b. Lane A batch-1 rows, per-sample CPU and outlier samples

Batch-1 rows: one message per dispatch (allocation and CPU per dispatch, round trip = mean ms per dispatch), median of the run's five samples, paired by round. matrix.py's summary drops these rows.

### Batch 1: alloc B/dispatch

| Contrast | Transport | HL | exact interval (level) | signed-rank p | signs | min..max | n | Rel. median |
| --- | --- | --- | --- | --- | --- | --- | --- | --- |
| C1 n11-shared - n11-bcl | amqp10 | -3 | [-24, +29] 95.3% | 1.000 | 2+/4- | -37..+58 | 7 | -0.0% |
| C1 n11-shared - n11-bcl | dekaf | -30 | [-159, +36] 95.3% | 0.375 | 3+/4- | -164..+70 | 7 | -0.1% |
| C1 n11-shared - n11-bcl | nats | -20 | [-85, +2] 95.3% | 0.109 | 2+/5- | -100..+8 | 7 | -0.1% |
| C2 n11-shared - n10-shared | amqp10 | -109 | [-140, -77] 95.3% | 0.016 | 0+/7- | -158..-57 | 7 | -0.9% |
| C2 n11-shared - n10-shared | dekaf | +78 | [-14, +134] 95.3% | 0.078 | 5+/2- | -19..+149 | 7 | +1.0% |
| C2 n11-shared - n10-shared | nats | -12 | [-48, +30] 95.3% | 0.688 | 3+/3- | -50..+50 | 7 | +0.0% |
| n11-bcl - n10-bcl | amqp10 | -116 | [-138, -96] 95.3% | 0.016 | 0+/7- | -138..-92 | 7 | -1.0% |
| n11-bcl - n10-bcl | dekaf | +105 | [+32, +163] 95.3% | 0.031 | 6+/0- | +0..+171 | 7 | +1.1% |
| n11-bcl - n10-bcl | nats | +17 | [+0, +42] 95.3% | 0.047 | 6+/1- | -6..+58 | 7 | +0.1% |

### Batch 1: round trip ms

| Contrast | Transport | HL | exact interval (level) | signed-rank p | signs | min..max | n | Rel. median |
| --- | --- | --- | --- | --- | --- | --- | --- | --- |
| C1 n11-shared - n11-bcl | amqp10 | +0.0020 | [-0.0079, +0.0119] 95.3% | 0.688 | 4+/3- | -0.0141..+0.0191 | 7 | +0.5% |
| C1 n11-shared - n11-bcl | dekaf | -0.0067 | [-0.0174, +0.0006] 95.3% | 0.078 | 1+/6- | -0.0174..+0.0024 | 7 | -0.6% |
| C1 n11-shared - n11-bcl | nats | +0.0103 | [-0.0060, +0.0469] 95.3% | 0.156 | 6+/1- | -0.0148..+0.0793 | 7 | +1.9% |
| C2 n11-shared - n10-shared | amqp10 | +0.0108 | [-0.0005, +0.0131] 95.3% | 0.078 | 5+/2- | -0.0007..+0.0140 | 7 | +2.7% |
| C2 n11-shared - n10-shared | dekaf | +0.0032 | [-0.0158, +0.0178] 95.3% | 0.688 | 4+/3- | -0.0303..+0.0280 | 7 | +0.7% |
| C2 n11-shared - n10-shared | nats | +0.0692 | [+0.0550, +0.0835] 95.3% | 0.016 | 7+/0- | +0.0430..+0.0937 | 7 | +15.0% |
| n11-bcl - n10-bcl | amqp10 | +0.0084 | [+0.0028, +0.0160] 95.3% | 0.016 | 7+/0- | +0.0001..+0.0217 | 7 | +1.7% |
| n11-bcl - n10-bcl | dekaf | +0.0114 | [-0.0080, +0.0243] 95.3% | 0.156 | 5+/2- | -0.0096..+0.0313 | 7 | +3.2% |
| n11-bcl - n10-bcl | nats | +0.0566 | [+0.0199, +0.0657] 95.3% | 0.031 | 6+/1- | -0.0145..+0.0686 | 7 | +13.1% |

### Batch 1: CPU us/dispatch

| Contrast | Transport | HL | exact interval (level) | signed-rank p | signs | min..max | n | Rel. median |
| --- | --- | --- | --- | --- | --- | --- | --- | --- |
| C1 n11-shared - n11-bcl | amqp10 | +4.0 | [-1.6, +9.3] 95.3% | 0.109 | 5+/2- | -3.4..+12.9 | 7 | +1.2% |
| C1 n11-shared - n11-bcl | dekaf | +10.3 | [-19.0, +34.5] 95.3% | 0.297 | 5+/2- | -27.1..+41.5 | 7 | +1.9% |
| C1 n11-shared - n11-bcl | nats | +6.5 | [-49.0, +69.0] 95.3% | 0.812 | 3+/4- | -53.3..+87.4 | 7 | -3.1% |
| C2 n11-shared - n10-shared | amqp10 | +52.0 | [+35.7, +62.8] 95.3% | 0.016 | 7+/0- | +25.9..+64.6 | 7 | +15.6% |
| C2 n11-shared - n10-shared | dekaf | +42.5 | [+23.1, +67.4] 95.3% | 0.016 | 7+/0- | +18.5..+75.2 | 7 | +6.1% |
| C2 n11-shared - n10-shared | nats | +57.6 | [+27.9, +79.9] 95.3% | 0.016 | 7+/0- | +6.6..+92.1 | 7 | +13.3% |
| n11-bcl - n10-bcl | amqp10 | +46.3 | [+36.5, +72.2] 95.3% | 0.016 | 7+/0- | +33.7..+82.2 | 7 | +12.2% |
| n11-bcl - n10-bcl | dekaf | +26.6 | [+0.6, +48.5] 95.3% | 0.047 | 6+/1- | -4.8..+58.6 | 7 | +6.4% |
| n11-bcl - n10-bcl | nats | +41.9 | [+3.5, +81.6] 95.3% | 0.047 | 6+/1- | -27.6..+91.2 | 7 | +8.1% |

### Lane A CPU per run under three statistics (batch 100, us/msg)

Burst = a sample above 1.2 x the run's minimum sample. Statistics: median of the five samples (the summary), minimum, and median of the non-burst samples.

| Transport | Runs | Runs with a burst | Bursts by sample index | Burst size (median, us/msg) | Run seconds (min..max) | Shortest runs (median CPU us/msg) |
| --- | --- | --- | --- | --- | --- | --- |
| amqp10 | 36 | 35 | 2: 30, 3: 5 | +39.8 | 7..9 | 0001 n10-shared (93.4) |
| dekaf | 36 | 36 | 1: 1, 2: 33, 3: 4 | +40.0 | 9..22 | 0079 n10-bcl (59.9), 0081 n10-shared#2 (57.2), 0086 n10-bcl (59.6), 0107 n10-shared (59.5) |
| nats | 36 | 23 | 1: 1, 2: 19, 3: 3, 4: 1 | +26.4 | 5..17 | 0171 n11-bcl (138.0), 0181 n11-shared (127.5), 0188 n11-shared (132.6) |

| Pair | Transport | Statistic | HL | exact interval (level) | signed-rank p | signs | min..max | n |
| --- | --- | --- | --- | --- | --- | --- | --- | --- |
| n11-bcl - n10-bcl | amqp10 | median | +3.64 | [+1.85, +5.46] 95.3% | 0.016 | 7+/0- | +1.46..+5.90 | 7 |
| n11-bcl - n10-bcl | amqp10 | min | +1.84 | [+0.26, +3.17] 95.3% | 0.031 | 6+/1- | -0.20..+3.87 | 7 |
| n11-bcl - n10-bcl | amqp10 | non-burst median | +2.73 | [+0.86, +4.30] 95.3% | 0.031 | 6+/1- | -0.31..+4.67 | 7 |
| n11-bcl - n10-bcl | dekaf | median | -0.88 | [-3.41, +0.87] 95.3% | 0.219 | 2+/5- | -3.86..+2.09 | 7 |
| n11-bcl - n10-bcl | dekaf | min | -2.43 | [-3.58, -0.73] 95.3% | 0.031 | 1+/6- | -3.69..+0.41 | 7 |
| n11-bcl - n10-bcl | dekaf | non-burst median | -1.43 | [-3.44, -0.32] 95.3% | 0.047 | 1+/6- | -4.15..+0.36 | 7 |
| n11-bcl - n10-bcl | nats | median | +8.28 | [+3.16, +36.72] 95.3% | 0.016 | 7+/0- | +1.74..+62.81 | 7 |
| n11-bcl - n10-bcl | nats | min | +9.21 | [+3.95, +30.84] 95.3% | 0.016 | 7+/0- | +3.95..+51.36 | 7 |
| n11-bcl - n10-bcl | nats | non-burst median | +9.51 | [+3.16, +36.66] 95.3% | 0.016 | 7+/0- | +1.72..+63.11 | 7 |
| n11-shared - n10-shared | amqp10 | median | +3.48 | [+1.31, +5.10] 95.3% | 0.031 | 6+/1- | -0.05..+5.88 | 7 |
| n11-shared - n10-shared | amqp10 | min | +2.91 | [+0.97, +4.66] 95.3% | 0.031 | 6+/1- | -0.50..+5.50 | 7 |
| n11-shared - n10-shared | amqp10 | non-burst median | +3.56 | [+2.34, +4.74] 95.3% | 0.016 | 7+/0- | +1.56..+5.61 | 7 |
| n11-shared - n10-shared | dekaf | median | -2.62 | [-4.59, -0.65] 95.3% | 0.031 | 1+/6- | -5.07..+0.38 | 7 |
| n11-shared - n10-shared | dekaf | min | -2.25 | [-3.99, -1.62] 95.3% | 0.016 | 0+/7- | -4.23..-1.56 | 7 |
| n11-shared - n10-shared | dekaf | non-burst median | -2.82 | [-4.05, -2.14] 95.3% | 0.016 | 0+/7- | -5.00..-1.96 | 7 |
| n11-shared - n10-shared | nats | median | +23.16 | [+3.03, +48.51] 95.3% | 0.031 | 6+/1- | -3.72..+51.57 | 7 |
| n11-shared - n10-shared | nats | min | +22.29 | [+4.30, +43.98] 95.3% | 0.031 | 6+/1- | -1.10..+45.34 | 7 |
| n11-shared - n10-shared | nats | non-burst median | +23.21 | [+3.84, +47.46] 95.3% | 0.031 | 6+/1- | -2.35..+51.68 | 7 |
| ra-keep - n11-shared | - | - | not applicable: ra-keep has no lane A rounds | | | | | |
| ra-keep-pubra - ra-keep | - | - | not applicable: ra-keep-pubra has no lane A rounds | | | | | |

### ~1 MiB outlier samples (> 200 B/msg above the run median)

6 of 540 batch-100 samples. The run summary is the median of five samples, so one outlier per run does not move it.

| Run | Sample | Above median (B/msg) |
| --- | --- | --- |
| 0006 | 1 | +537.2 |
| 0029 | 1 | +530.9 |
| 0030 | 0 | +524.2 |
| 0079 | 4 | +526.1 |
| 0106 | 4 | +539.3 |
| 0170 | 0 | +1063.7 |

## 4c. Lane C launch-to-launch spread over identical-code pairs

not applicable: no lane C results in this session

## 5. Step-down events (matrix.log)

| Time | Transport | From | To | Trigger | Run | p99 ms | Prod.-commit p99 | ms/WAL sync |
| --- | --- | --- | --- | --- | --- | --- | --- | --- |
| - | not applicable: no step-down in matrix.log | | | | | | | |

