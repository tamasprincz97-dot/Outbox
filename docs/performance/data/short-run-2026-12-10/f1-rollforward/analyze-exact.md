# .NET 11 runtime-async results (f1-rollforward)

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
| dekaf | A alloc B/msg (primary) | -192.68 | [-203.08, -175.93] 95.3% | 0.016 | 0+/7- | -212.64..-159.23 | 0.37 | 25.00 | 7 | - | -2.1% | improves |
| dekaf | A CPU us/msg | +0.44 | [-0.76, +1.20] 95.3% | 0.469 | 5+/2- | -1.57..+1.46 | 0.73 | 1.16 | 7 | - | +0.3% | no move |
| dekaf | A throughput msg/s | +365.67 | [-1535.58, +752.05] 95.3% | 0.297 | 6+/1- | -3405.28..+1075.19 | 329.82 | 435.73 | 7 | - | +2.4% | no move |
| dekaf | B p99 ms | - | - | - | - | - | - | - | - | - | - | no data |
| dekaf | B gen0 | - | - | - | - | - | - | - | - | - | - | no data |
| dekaf | B GC pause ms | - | - | - | - | - | - | - | - | - | - | no data |
| dekaf | B CPU us/msg (whole process) | - | - | - | - | - | - | - | - | - | - | no data |
| dekaf | B screen failures | - | - | - | - | - | - | - | - | - | - | no data |
| dekaf | B alloc B/msg (whole process, info) | - | - | - | - | - | - | - | - | - | - | no data |
| nats | A alloc B/msg (primary) | -97.05 | [-119.82, -71.38] 95.3% | 0.016 | 0+/7- | -121.56..-67.63 | 10.42 | 25.00 | 7 | - | -0.8% | improves |
| nats | A CPU us/msg | +8.60 | [-12.50, +34.84] 95.3% | 0.375 | 5+/2- | -25.88..+35.01 | 2.89 | 1.82 | 7 | - | +4.5% | no move |
| nats | A throughput msg/s | -903.39 | [-3127.22, +992.68] 95.3% | 0.375 | 2+/5- | -3235.28..+2260.63 | 973.53 | 564.58 | 7 | - | -4.2% | no move |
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
| dekaf | A alloc B/msg (primary) | +2.30 | [+1.89, +2.83] 95.3% | 0.016 | 7+/0- | +1.66..+3.24 | 0.37 | 25.00 | 7 | - | +0.0% | no move |
| dekaf | A CPU us/msg | -2.89 | [-4.79, -1.60] 95.3% | 0.016 | 0+/7- | -5.83..-1.51 | 0.73 | 1.23 | 7 | - | -5.8% | improves |
| dekaf | A throughput msg/s | -303.38 | [-2532.97, +1522.09] 95.3% | 0.375 | 2+/5- | -4527.49..+3105.33 | 329.82 | 460.60 | 7 | - | -3.1% | no move |
| dekaf | B p99 ms | - | - | - | - | - | - | - | - | - | - | no data |
| dekaf | B gen0 | - | - | - | - | - | - | - | - | - | - | no data |
| dekaf | B GC pause ms | - | - | - | - | - | - | - | - | - | - | no data |
| dekaf | B CPU us/msg (whole process) | - | - | - | - | - | - | - | - | - | - | no data |
| dekaf | B screen failures | - | - | - | - | - | - | - | - | - | - | no data |
| dekaf | B alloc B/msg (whole process, info) | - | - | - | - | - | - | - | - | - | - | no data |
| nats | A alloc B/msg (primary) | +14.28 | [-18.11, +47.98] 95.3% | 0.375 | 4+/3- | -23.67..+66.04 | 10.42 | 25.00 | 7 | - | +0.1% | no move |
| nats | A CPU us/msg | +23.50 | [+5.89, +43.12] 95.3% | 0.016 | 7+/0- | +1.71..+49.23 | 2.89 | 1.60 | 7 | - | +15.7% | REGRESSES |
| nats | A throughput msg/s | -701.03 | [-2312.57, +1404.54] 95.3% | 0.375 | 2+/5- | -3467.12..+3074.56 | 973.53 | 575.89 | 7 | - | -5.7% | no move |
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
- dekaf: **adopt**; HL saving 192.7 B/msg (rule >= 50), noise 25.0, 7/7 pairs save; signed-rank p 0.016
- nats: **adopt**; HL saving 97.0 B/msg (rule >= 50), noise 25.0, 7/7 pairs save; signed-rank p 0.016

## Q2: shared pool against runtime async on the publishers (C5)

- amqp10: **undecided**; a metric has no data
- dekaf: **undecided**; a metric has no data
- nats: **undecided**; a metric has no data

Pool code at a .NET 11 move: **stays**: the publishers keep the pool with [RuntimeAsyncMethodGeneration(false)].

## Multiplicity

12 cells, 12 with enough pairs for p <= 0.05, 4 move. At p <= 0.05 alone about 0.6 false positives would be expected among the testable cells; the minimum-effect gate carries the rest of the control.

## A/A pairs (diagnostic only)

| Lane | Transport | Arm | Metric | A/A 1 | A/A 2 | Abs. difference | Disturbed |
| --- | --- | --- | --- | --- | --- | --- | --- |
