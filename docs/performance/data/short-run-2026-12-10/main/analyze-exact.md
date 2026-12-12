# .NET 11 runtime-async results (main)

Rule (exact): a metric moves when the exact signed-rank p <= 0.05 and |HL| > max(floor / 2, minimum effect); floor = 1.4826 x MAD of within-arm deviations over all arms; minimum 25 B/msg, 2% CPU, 3% throughput, 2 ms p99. Lane B runs disturbed under rule **s2c** are dropped (rounds and A/A). Intervals are exact Walsh intervals with their achieved level. Lane B CPU and allocation cover the whole process.

- Lane A amqp10: rate 3000, rounds per arm n10-bcl 7, n10-shared 7, n10-shared#2 7, n11-bcl 7, n11-shared 7
- Lane B amqp10: rate 3000, rounds per arm n10-bcl 7, n10-shared 7, n10-shared#2 7, n11-bcl 7, n11-shared 7

## C1: n11-shared against n11-bcl (Q1: Stage 1 on .NET 11 without runtime async)

| Transport | Metric | HL | Exact interval (level) | Signed-rank p | Signs | min..max | Floor | Min. effect | n | Dropped runs | Rel. | Verdict |
| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |
| amqp10 | A alloc B/msg (primary) | -271.37 | [-276.68, -266.12] 95.3% | 0.016 | 0+/7- | -278.03..-265.99 | 2.99 | 25.00 | 7 | - | -2.4% | improves |
| amqp10 | A CPU us/msg | -1.11 | [-10.02, +2.71] 95.3% | 0.469 | 2+/5- | -16.37..+5.46 | 1.58 | 1.83 | 7 | - | -0.6% | no move |
| amqp10 | A throughput msg/s | +73.99 | [-299.20, +537.81] 95.3% | 0.812 | 3+/4- | -474.70..+653.08 | 205.06 | 672.39 | 7 | - | -0.0% | no move |
| amqp10 | B p99 ms | +0.41 | [-0.79, +0.94] 96.9% | 0.312 | 5+/1- | -0.79..+0.94 | 0.72 | 2.00 | 6 | - | +3.2% | no move |
| amqp10 | B gen0 | -1.00 | [-2.00, +0.00] 96.9% | 0.062 | 0+/5- | -2.00..+0.00 | 0.00 | 0.00 | 6 | - | -2.4% | inconclusive |
| amqp10 | B GC pause ms | -1.92 | [-5.14, +1.31] 96.9% | 0.094 | 1+/5- | -5.14..+1.31 | 1.40 | 0.00 | 6 | - | -4.6% | no move |
| amqp10 | B CPU us/msg (whole process) | -2.01 | [-45.92, +18.01] 96.9% | 0.844 | 3+/3- | -45.92..+18.01 | 10.70 | 14.91 | 6 | - | -0.3% | no move |
| amqp10 | B screen failures | +0.00 | [+0.00, +0.00] 96.9% | 1.000 | 0+/0- | +0.00..+0.00 | 0.00 | 0.00 | 6 | - | - | inconclusive |
| amqp10 | B alloc B/msg (whole process, info) | -374.25 | [-417.18, -318.45] 96.9% | 0.031 | 0+/6- | -417.18..-318.45 | 41.24 | 25.00 | 6 | - | -1.2% | improves |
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

## C2: n11-shared against n10-shared (What the .NET 11 runtime alone changes)

| Transport | Metric | HL | Exact interval (level) | Signed-rank p | Signs | min..max | Floor | Min. effect | n | Dropped runs | Rel. | Verdict |
| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |
| amqp10 | A alloc B/msg (primary) | +4.69 | [-0.87, +9.35] 95.3% | 0.156 | 5+/2- | -5.31..+10.22 | 2.99 | 25.00 | 7 | - | +0.0% | no move |
| amqp10 | A CPU us/msg | +2.34 | [-5.82, +4.13] 95.3% | 0.297 | 6+/1- | -13.28..+5.07 | 1.58 | 1.77 | 7 | - | +3.3% | no move |
| amqp10 | A throughput msg/s | -22.58 | [-247.28, +198.11] 95.3% | 0.938 | 4+/3- | -362.05..+199.23 | 205.06 | 671.86 | 7 | - | +0.3% | no move |
| amqp10 | B p99 ms | +0.04 | [-1.37, +1.24] 95.3% | 1.000 | 3+/4- | -2.28..+1.86 | 0.72 | 2.00 | 7 | - | -0.7% | no move |
| amqp10 | B gen0 | -0.50 | [-1.00, +0.00] 95.3% | 0.125 | 0+/4- | -1.00..+0.00 | 0.00 | 0.00 | 7 | - | -2.4% | inconclusive |
| amqp10 | B GC pause ms | -1.12 | [-3.12, +0.20] 95.3% | 0.219 | 2+/5- | -4.03..+0.51 | 1.40 | 0.00 | 7 | - | -1.1% | no move |
| amqp10 | B CPU us/msg (whole process) | +30.99 | [+3.69, +34.96] 95.3% | 0.047 | 6+/1- | -23.27..+37.89 | 10.70 | 14.41 | 7 | - | +4.4% | REGRESSES |
| amqp10 | B screen failures | +0.00 | [+0.00, +0.00] 95.3% | 1.000 | 0+/0- | +0.00..+0.00 | 0.00 | 0.00 | 7 | - | - | inconclusive |
| amqp10 | B alloc B/msg (whole process, info) | -332.04 | [-381.31, -278.43] 95.3% | 0.016 | 0+/7- | -408.95..-258.79 | 41.24 | 25.00 | 7 | - | -1.1% | improves |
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

- amqp10: **adopt**; HL saving 271.4 B/msg (rule >= 50), noise 25.0, 7/7 pairs save; signed-rank p 0.016
- dekaf: **no data**; 
- nats: **no data**; 

## Q2: shared pool against runtime async on the publishers (C5)

- amqp10: **undecided**; a metric has no data
- dekaf: **undecided**; a metric has no data
- nats: **undecided**; a metric has no data

Pool code at a .NET 11 move: **stays**: the publishers keep the pool with [RuntimeAsyncMethodGeneration(false)].

## Multiplicity

18 cells, 14 with enough pairs for p <= 0.05, 4 move. At p <= 0.05 alone about 0.7 false positives would be expected among the testable cells; the minimum-effect gate carries the rest of the control.

## A/A pairs (diagnostic only)

| Lane | Transport | Arm | Metric | A/A 1 | A/A 2 | Abs. difference | Disturbed |
| --- | --- | --- | --- | --- | --- | --- | --- |
