# .NET 11 runtime-async results (null)

Rule (exact): a metric moves when the exact signed-rank p <= 0.05 and |HL| > max(floor / 2, minimum effect); floor = 1.4826 x MAD of within-arm deviations over all arms; minimum 25 B/msg, 2% CPU, 3% throughput, 2 ms p99. Lane B runs disturbed under rule **s2c** are dropped (rounds and A/A). Intervals are exact Walsh intervals with their achieved level. Lane B CPU and allocation cover the whole process.

- Lane A dekaf: rate 1500, rounds per arm n10-bcl 7, n10-shared 7, n10-shared#2 7, n11-bcl 7, n11-shared 7
- Lane A nats: rate 3000, rounds per arm n10-bcl 7, n10-shared 7, n10-shared#2 7, n11-bcl 7, n11-shared 7
- Lane B dekaf: rate 1500, rounds per arm n10-bcl 7, n10-shared 7, n10-shared#2 7, n11-bcl 7, n11-shared 7
- Lane B nats: rate 3000, rounds per arm n10-bcl 7, n10-shared 7, n10-shared#2 7, n11-bcl 7, n11-shared 7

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
| dekaf | A alloc B/msg (primary) | -0.14 | [-0.49, +0.22] 95.3% | 0.578 | 3+/4- | -0.69..+0.39 | 0.28 | 25.00 | 7 | - | -0.0% | no move |
| dekaf | A CPU us/msg | +0.60 | [-1.44, +1.73] 95.3% | 0.578 | 5+/2- | -3.48..+2.34 | 0.85 | 1.20 | 7 | - | +1.0% | no move |
| dekaf | A throughput msg/s | +294.84 | [-279.16, +762.33] 95.3% | 0.297 | 5+/2- | -607.04..+934.71 | 513.41 | 442.47 | 7 | - | +3.2% | no move |
| dekaf | B p99 ms | -0.27 | [-0.53, +0.02] 95.3% | 0.109 | 2+/5- | -0.64..+0.20 | 0.17 | 2.00 | 7 | - | -2.9% | no move |
| dekaf | B gen0 | +0.00 | [+0.00, +0.00] 95.3% | 1.000 | 0+/0- | +0.00..+0.00 | 0.00 | 0.00 | 7 | - | +0.0% | inconclusive |
| dekaf | B GC pause ms | +0.40 | [+0.10, +0.73] 95.3% | 0.016 | 7+/0- | +0.04..+0.94 | 0.72 | 0.00 | 7 | - | +1.4% | REGRESSES |
| dekaf | B CPU us/msg (whole process) | -1.41 | [-14.20, +13.24] 95.3% | 0.812 | 3+/4- | -14.82..+25.62 | 3.05 | 13.74 | 7 | - | -0.3% | no move |
| dekaf | B screen failures | +0.00 | [+0.00, +0.00] 95.3% | 1.000 | 0+/0- | +0.00..+0.00 | 0.00 | 0.00 | 7 | - | - | inconclusive |
| dekaf | B alloc B/msg (whole process, info) | -3.05 | [-25.26, +32.37] 95.3% | 0.938 | 2+/5- | -26.26..+35.09 | 15.90 | 25.00 | 7 | - | -0.0% | no move |
| nats | A alloc B/msg (primary) | +1.22 | [-15.05, +28.46] 95.3% | 0.812 | 4+/3- | -28.54..+28.47 | 10.62 | 25.00 | 7 | - | +0.0% | no move |
| nats | A CPU us/msg | -0.66 | [-6.19, +3.52] 95.3% | 0.812 | 4+/3- | -8.04..+4.26 | 2.70 | 1.60 | 7 | - | +0.3% | no move |
| nats | A throughput msg/s | -490.53 | [-4744.57, +2088.66] 95.3% | 0.688 | 3+/4- | -8545.30..+4050.10 | 955.83 | 589.46 | 7 | - | -1.0% | no move |
| nats | B p99 ms | +0.34 | [-0.15, +1.78] 95.3% | 0.297 | 5+/2- | -0.29..+3.15 | 0.64 | 2.00 | 7 | - | +0.9% | no move |
| nats | B gen0 | +0.00 | [-1.00, +1.00] 95.3% | 1.000 | 2+/3- | -1.00..+1.00 | 0.00 | 0.00 | 7 | - | +0.0% | inconclusive |
| nats | B GC pause ms | -1.02 | [-3.34, +0.28] 95.3% | 0.109 | 1+/6- | -5.25..+1.03 | 1.93 | 0.00 | 7 | - | -1.1% | no move |
| nats | B CPU us/msg (whole process) | -9.06 | [-27.38, +11.73] 95.3% | 0.375 | 3+/4- | -29.76..+19.73 | 14.60 | 16.41 | 7 | - | -2.1% | no move |
| nats | B screen failures | +0.00 | [+0.00, +0.00] 95.3% | 1.000 | 0+/0- | +0.00..+0.00 | 0.00 | 0.00 | 7 | - | - | inconclusive |
| nats | B alloc B/msg (whole process, info) | -37.44 | [-119.78, +90.19] 95.3% | 0.469 | 2+/5- | -134.70..+95.36 | 58.91 | 25.00 | 7 | - | -0.1% | no move |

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
| dekaf | A alloc B/msg (primary) | -0.25 | [-0.45, +0.12] 95.3% | 0.156 | 1+/6- | -0.54..+0.44 | 0.28 | 25.00 | 7 | - | -0.0% | no move |
| dekaf | A CPU us/msg | -0.42 | [-1.14, +1.54] 95.3% | 0.578 | 3+/4- | -1.32..+2.97 | 0.85 | 1.21 | 7 | - | -0.7% | no move |
| dekaf | A throughput msg/s | -149.15 | [-516.72, +314.31] 95.3% | 0.812 | 4+/3- | -587.22..+553.67 | 513.41 | 451.37 | 7 | - | +0.4% | no move |
| dekaf | B p99 ms | -0.34 | [-1.48, +0.08] 95.3% | 0.156 | 2+/5- | -2.51..+0.33 | 0.17 | 2.00 | 7 | - | -2.5% | no move |
| dekaf | B gen0 | +0.00 | [+0.00, +0.00] 95.3% | 1.000 | 0+/0- | +0.00..+0.00 | 0.00 | 0.00 | 7 | - | +0.0% | inconclusive |
| dekaf | B GC pause ms | +0.73 | [-0.06, +1.58] 95.3% | 0.094 | 5+/1- | -0.14..+2.15 | 0.72 | 0.00 | 7 | - | +2.0% | no move |
| dekaf | B CPU us/msg (whole process) | -1.92 | [-6.95, +1.58] 95.3% | 0.156 | 1+/6- | -10.59..+3.47 | 3.05 | 13.70 | 7 | - | -0.1% | no move |
| dekaf | B screen failures | +0.00 | [+0.00, +0.00] 95.3% | 1.000 | 0+/0- | +0.00..+0.00 | 0.00 | 0.00 | 7 | - | - | inconclusive |
| dekaf | B alloc B/msg (whole process, info) | +22.30 | [+13.25, +34.05] 95.3% | 0.016 | 7+/0- | +7.82..+41.74 | 15.90 | 25.00 | 7 | - | +0.1% | no move |
| nats | A alloc B/msg (primary) | -0.78 | [-58.16, +43.13] 95.3% | 1.000 | 3+/4- | -68.99..+70.48 | 10.62 | 25.00 | 7 | - | -0.0% | no move |
| nats | A CPU us/msg | +0.40 | [-5.70, +6.68] 95.3% | 0.938 | 3+/4- | -7.80..+8.61 | 2.70 | 1.62 | 7 | - | -0.1% | no move |
| nats | A throughput msg/s | -582.36 | [-6243.41, +4696.50] 95.3% | 0.688 | 2+/5- | -11330.89..+9556.18 | 955.83 | 600.78 | 7 | - | -2.5% | no move |
| nats | B p99 ms | +0.44 | [-0.70, +1.96] 95.3% | 0.578 | 5+/2- | -1.76..+3.38 | 0.64 | 2.00 | 7 | - | +4.4% | no move |
| nats | B gen0 | +0.00 | [-1.00, +1.00] 95.3% | 1.000 | 1+/2- | -2.00..+2.00 | 0.00 | 0.00 | 7 | - | +0.0% | inconclusive |
| nats | B GC pause ms | -0.59 | [-4.22, +3.20] 95.3% | 0.688 | 4+/3- | -4.92..+3.57 | 1.93 | 0.00 | 7 | - | +2.0% | no move |
| nats | B CPU us/msg (whole process) | -3.31 | [-15.10, +12.91] 95.3% | 0.578 | 2+/5- | -23.12..+15.58 | 14.60 | 16.19 | 7 | - | -0.4% | no move |
| nats | B screen failures | +0.00 | [+0.00, +0.00] 95.3% | 1.000 | 0+/0- | +0.00..+0.00 | 0.00 | 0.00 | 7 | - | - | inconclusive |
| nats | B alloc B/msg (whole process, info) | -10.23 | [-84.62, +47.45] 95.3% | 0.469 | 2+/5- | -122.03..+48.14 | 58.91 | 25.00 | 7 | - | -0.0% | no move |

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
- dekaf: **do not adopt**; HL saving 0.1 B/msg (rule >= 50), noise 25.0, 4/7 pairs save; signed-rank p 0.578; guard rails regress: B GC pause ms
- nats: **do not adopt**; HL saving -1.2 B/msg (rule >= 50), noise 25.0, 3/7 pairs save; signed-rank p 0.812

## Q2: shared pool against runtime async on the publishers (C5)

- amqp10: **undecided**; a metric has no data
- dekaf: **undecided**; a metric has no data
- nats: **undecided**; a metric has no data

Pool code at a .NET 11 move: **stays**: the publishers keep the pool with [RuntimeAsyncMethodGeneration(false)].

## Multiplicity

36 cells, 28 with enough pairs for p <= 0.05, 1 move. At p <= 0.05 alone about 1.4 false positives would be expected among the testable cells; the minimum-effect gate carries the rest of the control.

## A/A pairs (diagnostic only)

| Lane | Transport | Arm | Metric | A/A 1 | A/A 2 | Abs. difference | Disturbed |
| --- | --- | --- | --- | --- | --- | --- | --- |
