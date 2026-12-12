# .NET 11 runtime-async results (f1-tier-on)

Rule (exact): a metric moves when the exact signed-rank p <= 0.05 and |HL| > max(floor / 2, minimum effect); floor = 1.4826 x MAD of within-arm deviations over all arms; minimum 25 B/msg, 2% CPU, 3% throughput, 2 ms p99. Lane B runs disturbed under rule **s2c** are dropped (rounds and A/A). Intervals are exact Walsh intervals with their achieved level. Lane B CPU and allocation cover the whole process.

- Lane A dekaf: rate 1500, rounds per arm n10-bcl 7, n10-bcl@11 7, n10-shared 7, n10-shared#2 7, n10-shared@11 7, n11-bcl 7, n11-shared 7
- Lane A nats: rate 3000, rounds per arm n10-bcl 7, n10-bcl@11 7, n10-shared 7, n10-shared#2 7, n10-shared@11 7, n11-bcl 7, n11-shared 7

## C1: n11-shared against n11-bcl (Q1: Stage 1 on .NET 11 without runtime async)

| Transport | Metric | HL | Exact interval (level) | Signed-rank p | Signs | min..max | Floor | Min. effect | n | Dropped runs | Rel. | Verdict |
| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |
| amqp10 | A alloc B/msg (primary) | - | - | - | - | - | - | - | - | - | - | no data |
| amqp10 | A CPU us/msg | - | - | - | - | - | - | - | - | - | - | no data |
| amqp10 | A throughput msg/s | - | - | - | - | - | - | - | - | - | - | no data |
| amqp10 | B p99 ms | - | - | - | - | - | - | - | - | - | - | no data |
| amqp10 | B gen0 | - | - | - | - | - | - | - | - | - | - | no data |
| amqp10 | B GC pause ms | - | - | - | - | - | - | - | - | - | - | no data |
| amqp10 | B CPU us/msg (whole process) | - | - | - | - | - | - | - | - | - | - | no data |
| amqp10 | B screen failures | - | - | - | - | - | - | - | - | - | - | no data |
| amqp10 | B alloc B/msg (whole process, info) | - | - | - | - | - | - | - | - | - | - | no data |
| dekaf | A alloc B/msg (primary) | -195.62 | [-202.73, -189.89] 95.3% | 0.016 | 0+/7- | -207.92..-188.51 | 0.53 | 25.00 | 7 | - | -2.1% | improves |
| dekaf | A CPU us/msg | +0.55 | [-0.84, +1.91] 95.3% | 0.297 | 5+/2- | -2.14..+3.10 | 1.15 | 1.15 | 7 | - | +1.0% | no move |
| dekaf | A throughput msg/s | -204.43 | [-2547.81, +104.97] 95.3% | 0.219 | 2+/5- | -4758.76..+193.09 | 243.54 | 432.04 | 7 | - | -1.0% | no move |
| dekaf | B p99 ms | - | - | - | - | - | - | - | - | - | - | no data |
| dekaf | B gen0 | - | - | - | - | - | - | - | - | - | - | no data |
| dekaf | B GC pause ms | - | - | - | - | - | - | - | - | - | - | no data |
| dekaf | B CPU us/msg (whole process) | - | - | - | - | - | - | - | - | - | - | no data |
| dekaf | B screen failures | - | - | - | - | - | - | - | - | - | - | no data |
| dekaf | B alloc B/msg (whole process, info) | - | - | - | - | - | - | - | - | - | - | no data |
| nats | A alloc B/msg (primary) | -101.08 | [-135.34, -84.06] 95.3% | 0.016 | 0+/7- | -165.30..-78.14 | 9.31 | 25.00 | 7 | - | -0.8% | improves |
| nats | A CPU us/msg | -1.37 | [-5.06, +0.50] 95.3% | 0.219 | 2+/5- | -8.70..+1.61 | 1.46 | 1.79 | 7 | - | -1.5% | no move |
| nats | A throughput msg/s | +53.82 | [-1898.21, +4803.89] 95.3% | 1.000 | 4+/3- | -3004.78..+9083.19 | 994.47 | 548.76 | 7 | - | +2.4% | no move |
| nats | B p99 ms | - | - | - | - | - | - | - | - | - | - | no data |
| nats | B gen0 | - | - | - | - | - | - | - | - | - | - | no data |
| nats | B GC pause ms | - | - | - | - | - | - | - | - | - | - | no data |
| nats | B CPU us/msg (whole process) | - | - | - | - | - | - | - | - | - | - | no data |
| nats | B screen failures | - | - | - | - | - | - | - | - | - | - | no data |
| nats | B alloc B/msg (whole process, info) | - | - | - | - | - | - | - | - | - | - | no data |

## C2: n11-shared against n10-shared (What the .NET 11 runtime alone changes)

| Transport | Metric | HL | Exact interval (level) | Signed-rank p | Signs | min..max | Floor | Min. effect | n | Dropped runs | Rel. | Verdict |
| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |
| amqp10 | A alloc B/msg (primary) | - | - | - | - | - | - | - | - | - | - | no data |
| amqp10 | A CPU us/msg | - | - | - | - | - | - | - | - | - | - | no data |
| amqp10 | A throughput msg/s | - | - | - | - | - | - | - | - | - | - | no data |
| amqp10 | B p99 ms | - | - | - | - | - | - | - | - | - | - | no data |
| amqp10 | B gen0 | - | - | - | - | - | - | - | - | - | - | no data |
| amqp10 | B GC pause ms | - | - | - | - | - | - | - | - | - | - | no data |
| amqp10 | B CPU us/msg (whole process) | - | - | - | - | - | - | - | - | - | - | no data |
| amqp10 | B screen failures | - | - | - | - | - | - | - | - | - | - | no data |
| amqp10 | B alloc B/msg (whole process, info) | - | - | - | - | - | - | - | - | - | - | no data |
| dekaf | A alloc B/msg (primary) | +2.17 | [+1.70, +2.60] 95.3% | 0.016 | 7+/0- | +1.38..+2.70 | 0.53 | 25.00 | 7 | - | +0.0% | no move |
| dekaf | A CPU us/msg | -3.14 | [-4.47, -1.43] 95.3% | 0.016 | 0+/7- | -4.71..-0.75 | 1.15 | 1.24 | 7 | - | -6.6% | improves |
| dekaf | A throughput msg/s | -1008.39 | [-2895.08, -575.93] 95.3% | 0.016 | 0+/7- | -4685.88..-512.95 | 243.54 | 448.06 | 7 | - | -6.9% | REGRESSES |
| dekaf | B p99 ms | - | - | - | - | - | - | - | - | - | - | no data |
| dekaf | B gen0 | - | - | - | - | - | - | - | - | - | - | no data |
| dekaf | B GC pause ms | - | - | - | - | - | - | - | - | - | - | no data |
| dekaf | B CPU us/msg (whole process) | - | - | - | - | - | - | - | - | - | - | no data |
| dekaf | B screen failures | - | - | - | - | - | - | - | - | - | - | no data |
| dekaf | B alloc B/msg (whole process, info) | - | - | - | - | - | - | - | - | - | - | no data |
| nats | A alloc B/msg (primary) | +22.05 | [+6.69, +34.90] 95.3% | 0.031 | 6+/1- | -4.49..+39.05 | 9.31 | 25.00 | 7 | - | +0.1% | no move |
| nats | A CPU us/msg | +9.17 | [+4.80, +20.82] 95.3% | 0.016 | 7+/0- | +3.60..+29.39 | 1.46 | 1.58 | 7 | - | +12.9% | REGRESSES |
| nats | A throughput msg/s | -1153.14 | [-3754.93, +1448.64] 95.3% | 0.375 | 2+/5- | -5227.69..+2939.99 | 994.47 | 553.00 | 7 | - | -10.2% | no move |
| nats | B p99 ms | - | - | - | - | - | - | - | - | - | - | no data |
| nats | B gen0 | - | - | - | - | - | - | - | - | - | - | no data |
| nats | B GC pause ms | - | - | - | - | - | - | - | - | - | - | no data |
| nats | B CPU us/msg (whole process) | - | - | - | - | - | - | - | - | - | - | no data |
| nats | B screen failures | - | - | - | - | - | - | - | - | - | - | no data |
| nats | B alloc B/msg (whole process, info) | - | - | - | - | - | - | - | - | - | - | no data |

## C3: ra-keep against n11-shared (Cost of turning runtime async on with pools kept)

| Transport | Metric | HL | Exact interval (level) | Signed-rank p | Signs | min..max | Floor | Min. effect | n | Dropped runs | Rel. | Verdict |
| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |
| amqp10 | A alloc B/msg (primary) | - | - | - | - | - | - | - | - | - | - | no data |
| amqp10 | A CPU us/msg | - | - | - | - | - | - | - | - | - | - | no data |
| amqp10 | A throughput msg/s | - | - | - | - | - | - | - | - | - | - | no data |
| amqp10 | B p99 ms | - | - | - | - | - | - | - | - | - | - | no data |
| amqp10 | B gen0 | - | - | - | - | - | - | - | - | - | - | no data |
| amqp10 | B GC pause ms | - | - | - | - | - | - | - | - | - | - | no data |
| amqp10 | B CPU us/msg (whole process) | - | - | - | - | - | - | - | - | - | - | no data |
| amqp10 | B screen failures | - | - | - | - | - | - | - | - | - | - | no data |
| amqp10 | B alloc B/msg (whole process, info) | - | - | - | - | - | - | - | - | - | - | no data |
| dekaf | A alloc B/msg (primary) | - | - | - | - | - | - | - | - | - | - | no data |
| dekaf | A CPU us/msg | - | - | - | - | - | - | - | - | - | - | no data |
| dekaf | A throughput msg/s | - | - | - | - | - | - | - | - | - | - | no data |
| dekaf | B p99 ms | - | - | - | - | - | - | - | - | - | - | no data |
| dekaf | B gen0 | - | - | - | - | - | - | - | - | - | - | no data |
| dekaf | B GC pause ms | - | - | - | - | - | - | - | - | - | - | no data |
| dekaf | B CPU us/msg (whole process) | - | - | - | - | - | - | - | - | - | - | no data |
| dekaf | B screen failures | - | - | - | - | - | - | - | - | - | - | no data |
| dekaf | B alloc B/msg (whole process, info) | - | - | - | - | - | - | - | - | - | - | no data |
| nats | A alloc B/msg (primary) | - | - | - | - | - | - | - | - | - | - | no data |
| nats | A CPU us/msg | - | - | - | - | - | - | - | - | - | - | no data |
| nats | A throughput msg/s | - | - | - | - | - | - | - | - | - | - | no data |
| nats | B p99 ms | - | - | - | - | - | - | - | - | - | - | no data |
| nats | B gen0 | - | - | - | - | - | - | - | - | - | - | no data |
| nats | B GC pause ms | - | - | - | - | - | - | - | - | - | - | no data |
| nats | B CPU us/msg (whole process) | - | - | - | - | - | - | - | - | - | - | no data |
| nats | B screen failures | - | - | - | - | - | - | - | - | - | - | no data |
| nats | B alloc B/msg (whole process, info) | - | - | - | - | - | - | - | - | - | - | no data |

## C4: ra-all against n11-shared (Cost of the plain switch (all pools lost))

| Transport | Metric | HL | Exact interval (level) | Signed-rank p | Signs | min..max | Floor | Min. effect | n | Dropped runs | Rel. | Verdict |
| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |
| amqp10 | A alloc B/msg (primary) | - | - | - | - | - | - | - | - | - | - | no data |
| amqp10 | A CPU us/msg | - | - | - | - | - | - | - | - | - | - | no data |
| amqp10 | A throughput msg/s | - | - | - | - | - | - | - | - | - | - | no data |
| amqp10 | B p99 ms | - | - | - | - | - | - | - | - | - | - | no data |
| amqp10 | B gen0 | - | - | - | - | - | - | - | - | - | - | no data |
| amqp10 | B GC pause ms | - | - | - | - | - | - | - | - | - | - | no data |
| amqp10 | B CPU us/msg (whole process) | - | - | - | - | - | - | - | - | - | - | no data |
| amqp10 | B screen failures | - | - | - | - | - | - | - | - | - | - | no data |
| amqp10 | B alloc B/msg (whole process, info) | - | - | - | - | - | - | - | - | - | - | no data |
| dekaf | A alloc B/msg (primary) | - | - | - | - | - | - | - | - | - | - | no data |
| dekaf | A CPU us/msg | - | - | - | - | - | - | - | - | - | - | no data |
| dekaf | A throughput msg/s | - | - | - | - | - | - | - | - | - | - | no data |
| dekaf | B p99 ms | - | - | - | - | - | - | - | - | - | - | no data |
| dekaf | B gen0 | - | - | - | - | - | - | - | - | - | - | no data |
| dekaf | B GC pause ms | - | - | - | - | - | - | - | - | - | - | no data |
| dekaf | B CPU us/msg (whole process) | - | - | - | - | - | - | - | - | - | - | no data |
| dekaf | B screen failures | - | - | - | - | - | - | - | - | - | - | no data |
| dekaf | B alloc B/msg (whole process, info) | - | - | - | - | - | - | - | - | - | - | no data |
| nats | A alloc B/msg (primary) | - | - | - | - | - | - | - | - | - | - | no data |
| nats | A CPU us/msg | - | - | - | - | - | - | - | - | - | - | no data |
| nats | A throughput msg/s | - | - | - | - | - | - | - | - | - | - | no data |
| nats | B p99 ms | - | - | - | - | - | - | - | - | - | - | no data |
| nats | B gen0 | - | - | - | - | - | - | - | - | - | - | no data |
| nats | B GC pause ms | - | - | - | - | - | - | - | - | - | - | no data |
| nats | B CPU us/msg (whole process) | - | - | - | - | - | - | - | - | - | - | no data |
| nats | B screen failures | - | - | - | - | - | - | - | - | - | - | no data |
| nats | B alloc B/msg (whole process, info) | - | - | - | - | - | - | - | - | - | - | no data |

## C5: ra-keep-pubra against ra-keep (Q2: shared pool against runtime async on the publishers)

| Transport | Metric | HL | Exact interval (level) | Signed-rank p | Signs | min..max | Floor | Min. effect | n | Dropped runs | Rel. | Verdict |
| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |
| amqp10 | A alloc B/msg (primary) | - | - | - | - | - | - | - | - | - | - | no data |
| amqp10 | A CPU us/msg | - | - | - | - | - | - | - | - | - | - | no data |
| amqp10 | A throughput msg/s | - | - | - | - | - | - | - | - | - | - | no data |
| amqp10 | B p99 ms | - | - | - | - | - | - | - | - | - | - | no data |
| amqp10 | B gen0 | - | - | - | - | - | - | - | - | - | - | no data |
| amqp10 | B GC pause ms | - | - | - | - | - | - | - | - | - | - | no data |
| amqp10 | B CPU us/msg (whole process) | - | - | - | - | - | - | - | - | - | - | no data |
| amqp10 | B screen failures | - | - | - | - | - | - | - | - | - | - | no data |
| amqp10 | B alloc B/msg (whole process, info) | - | - | - | - | - | - | - | - | - | - | no data |
| dekaf | A alloc B/msg (primary) | - | - | - | - | - | - | - | - | - | - | no data |
| dekaf | A CPU us/msg | - | - | - | - | - | - | - | - | - | - | no data |
| dekaf | A throughput msg/s | - | - | - | - | - | - | - | - | - | - | no data |
| dekaf | B p99 ms | - | - | - | - | - | - | - | - | - | - | no data |
| dekaf | B gen0 | - | - | - | - | - | - | - | - | - | - | no data |
| dekaf | B GC pause ms | - | - | - | - | - | - | - | - | - | - | no data |
| dekaf | B CPU us/msg (whole process) | - | - | - | - | - | - | - | - | - | - | no data |
| dekaf | B screen failures | - | - | - | - | - | - | - | - | - | - | no data |
| dekaf | B alloc B/msg (whole process, info) | - | - | - | - | - | - | - | - | - | - | no data |
| nats | A alloc B/msg (primary) | - | - | - | - | - | - | - | - | - | - | no data |
| nats | A CPU us/msg | - | - | - | - | - | - | - | - | - | - | no data |
| nats | A throughput msg/s | - | - | - | - | - | - | - | - | - | - | no data |
| nats | B p99 ms | - | - | - | - | - | - | - | - | - | - | no data |
| nats | B gen0 | - | - | - | - | - | - | - | - | - | - | no data |
| nats | B GC pause ms | - | - | - | - | - | - | - | - | - | - | no data |
| nats | B CPU us/msg (whole process) | - | - | - | - | - | - | - | - | - | - | no data |
| nats | B screen failures | - | - | - | - | - | - | - | - | - | - | no data |
| nats | B alloc B/msg (whole process, info) | - | - | - | - | - | - | - | - | - | - | no data |

## Q1: does Stage 1 still pay on .NET 11 without runtime async (C1)

- amqp10: **no data**; 
- dekaf: **adopt**; HL saving 195.6 B/msg (rule >= 50), noise 25.0, 7/7 pairs save; signed-rank p 0.016
- nats: **adopt**; HL saving 101.1 B/msg (rule >= 50), noise 25.0, 7/7 pairs save; signed-rank p 0.016

## Q2: shared pool against runtime async on the publishers (C5)

- amqp10: **undecided**; a metric has no data
- dekaf: **undecided**; a metric has no data
- nats: **undecided**; a metric has no data

Pool code at a .NET 11 move: **stays**: the publishers keep the pool with [RuntimeAsyncMethodGeneration(false)].

## Multiplicity

12 cells, 12 with enough pairs for p <= 0.05, 5 move. At p <= 0.05 alone about 0.6 false positives would be expected among the testable cells; the minimum-effect gate carries the rest of the control.

## A/A pairs (diagnostic only)

| Lane | Transport | Arm | Metric | A/A 1 | A/A 2 | Abs. difference | Disturbed |
| --- | --- | --- | --- | --- | --- | --- | --- |
