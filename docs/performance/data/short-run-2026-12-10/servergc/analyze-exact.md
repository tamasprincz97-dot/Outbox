# .NET 11 runtime-async results (servergc)

Rule (exact): a metric moves when the exact signed-rank p <= 0.05 and |HL| > max(floor / 2, minimum effect); floor = 1.4826 x MAD of within-arm deviations over all arms; minimum 25 B/msg, 2% CPU, 3% throughput, 2 ms p99. Lane B runs disturbed under rule **s2c** are dropped (rounds and A/A). Intervals are exact Walsh intervals with their achieved level. Lane B CPU and allocation cover the whole process.

- Lane A amqp10: rate 3000, rounds per arm n10-bcl 7, n10-shared 7, n10-shared#2 7, n11-bcl 7, n11-shared 7
- Lane A dekaf: rate 1500, rounds per arm n10-bcl 7, n10-shared 7, n10-shared#2 7, n11-bcl 7, n11-shared 7
- Lane A nats: rate 3000, rounds per arm n10-bcl 7, n10-shared 7, n10-shared#2 7, n11-bcl 7, n11-shared 7
- Lane B amqp10: rate 3000, rounds per arm n10-bcl 7, n10-shared 7, n10-shared#2 7, n11-bcl 7, n11-shared 7
- Lane B dekaf: rate 1500, rounds per arm n10-bcl 7, n10-shared 7, n10-shared#2 7, n11-bcl 7, n11-shared 7
- Lane B nats: rate 3000, rounds per arm n10-bcl 7, n10-shared 7, n10-shared#2 7, n11-bcl 7, n11-shared 7

## C1: n11-shared against n11-bcl (Q1: Stage 1 on .NET 11 without runtime async)

| Transport | Metric | HL | Exact interval (level) | Signed-rank p | Signs | min..max | Floor | Min. effect | n | Dropped runs | Rel. | Verdict |
| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |
| amqp10 | A alloc B/msg (primary) | -272.51 | [-279.47, -266.24] 95.3% | 0.016 | 0+/7- | -281.36..-263.46 | 2.67 | 25.00 | 7 | - | -2.4% | improves |
| amqp10 | A CPU us/msg | -0.49 | [-3.50, +1.29] 95.3% | 0.469 | 3+/4- | -5.62..+1.81 | 1.32 | 1.85 | 7 | - | -1.0% | no move |
| amqp10 | A throughput msg/s | -85.67 | [-413.21, +241.10] 95.3% | 0.297 | 2+/5- | -590.88..+553.58 | 203.88 | 670.97 | 7 | - | -0.4% | no move |
| amqp10 | B p99 ms | -0.06 | [-0.34, +0.62] 95.3% | 0.688 | 3+/4- | -0.42..+1.23 | 0.93 | 2.00 | 7 | - | -0.5% | no move |
| amqp10 | B gen0 | +0.75 | [-4.00, +6.00] 95.3% | 0.891 | 4+/3- | -6.00..+7.00 | 2.97 | 0.00 | 7 | - | +1.0% | no move |
| amqp10 | B GC pause ms | -2.08 | [-5.61, +1.14] 95.3% | 0.219 | 2+/5- | -6.99..+2.70 | 2.83 | 0.00 | 7 | - | -1.5% | no move |
| amqp10 | B CPU us/msg (whole process) | -6.44 | [-16.96, +5.30] 95.3% | 0.297 | 2+/5- | -25.59..+12.43 | 9.40 | 15.02 | 7 | - | -0.8% | no move |
| amqp10 | B screen failures | +0.00 | [+0.00, +0.00] 95.3% | 1.000 | 0+/0- | +0.00..+0.00 | 0.00 | 0.00 | 7 | - | - | inconclusive |
| amqp10 | B alloc B/msg (whole process, info) | -374.86 | [-394.96, -353.64] 95.3% | 0.016 | 0+/7- | -401.35..-341.49 | 24.18 | 25.00 | 7 | - | -1.2% | improves |
| dekaf | A alloc B/msg (primary) | -200.62 | [-209.62, -188.64] 95.3% | 0.016 | 0+/7- | -210.24..-181.80 | 0.45 | 25.00 | 7 | - | -2.2% | improves |
| dekaf | A CPU us/msg | -1.00 | [-3.32, +0.66] 95.3% | 0.297 | 3+/4- | -4.58..+1.24 | 1.15 | 1.18 | 7 | - | -1.5% | no move |
| dekaf | A throughput msg/s | +467.28 | [-14.33, +1213.22] 95.3% | 0.078 | 6+/1- | -96.21..+1494.25 | 292.89 | 413.90 | 7 | - | +1.7% | no move |
| dekaf | B p99 ms | +0.24 | [-0.14, +0.72] 95.3% | 0.219 | 5+/2- | -0.32..+1.05 | 0.37 | 2.00 | 7 | - | +1.4% | no move |
| dekaf | B gen0 | +7.00 | [+4.00, +13.50] 95.3% | 0.016 | 7+/0- | +2.00..+20.00 | 5.56 | 0.00 | 7 | - | +5.0% | REGRESSES |
| dekaf | B GC pause ms | +2.19 | [+0.89, +7.11] 95.3% | 0.016 | 7+/0- | +0.32..+11.91 | 3.93 | 0.00 | 7 | - | +2.1% | REGRESSES |
| dekaf | B CPU us/msg (whole process) | -4.12 | [-14.08, +9.04] 95.3% | 0.688 | 2+/5- | -18.94..+19.83 | 4.30 | 13.62 | 7 | - | -0.8% | no move |
| dekaf | B screen failures | +0.00 | [+0.00, +0.00] 95.3% | 1.000 | 0+/0- | +0.00..+0.00 | 0.00 | 0.00 | 7 | - | - | inconclusive |
| dekaf | B alloc B/msg (whole process, info) | -426.79 | [-433.03, -408.35] 95.3% | 0.016 | 0+/7- | -433.56..-397.78 | 11.31 | 25.00 | 7 | - | -1.4% | improves |
| nats | A alloc B/msg (primary) | -115.38 | [-154.28, -88.68] 95.3% | 0.016 | 0+/7- | -156.71..-83.26 | 19.74 | 25.00 | 7 | - | -0.9% | improves |
| nats | A CPU us/msg | +11.03 | [-26.28, +32.44] 95.3% | 0.578 | 4+/3- | -49.84..+39.54 | 2.78 | 1.81 | 7 | - | +6.2% | no move |
| nats | A throughput msg/s | -352.06 | [-1603.24, +1538.38] 95.3% | 0.812 | 3+/4- | -2234.39..+2199.45 | 1470.70 | 540.84 | 7 | - | -5.1% | no move |
| nats | B p99 ms | +0.07 | [-0.32, +0.34] 95.3% | 0.812 | 4+/3- | -0.33..+0.49 | 0.30 | 2.00 | 7 | - | +0.6% | no move |
| nats | B gen0 | -1.00 | [-4.00, +1.00] 95.3% | 0.438 | 2+/4- | -4.00..+2.00 | 1.48 | 0.00 | 7 | - | -1.5% | no move |
| nats | B GC pause ms | -1.79 | [-4.22, +1.23] 95.3% | 0.219 | 2+/5- | -5.36..+3.10 | 1.10 | 0.00 | 7 | - | -4.5% | no move |
| nats | B CPU us/msg (whole process) | -2.64 | [-13.87, +8.93] 95.3% | 0.578 | 3+/4- | -14.97..+10.47 | 7.15 | 18.19 | 7 | - | -0.7% | no move |
| nats | B screen failures | +0.00 | [+0.00, +0.00] 95.3% | 1.000 | 0+/0- | +0.00..+0.00 | 0.00 | 0.00 | 7 | - | - | inconclusive |
| nats | B alloc B/msg (whole process, info) | -277.48 | [-308.44, -240.16] 95.3% | 0.016 | 0+/7- | -323.83..-221.48 | 35.74 | 25.00 | 7 | - | -0.8% | improves |

## C2: n11-shared against n10-shared (What the .NET 11 runtime alone changes)

| Transport | Metric | HL | Exact interval (level) | Signed-rank p | Signs | min..max | Floor | Min. effect | n | Dropped runs | Rel. | Verdict |
| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |
| amqp10 | A alloc B/msg (primary) | -2.44 | [-5.43, +1.98] 95.3% | 0.156 | 2+/5- | -6.47..+3.97 | 2.67 | 25.00 | 7 | - | -0.0% | no move |
| amqp10 | A CPU us/msg | +3.48 | [+1.31, +5.10] 95.3% | 0.031 | 6+/1- | -0.05..+5.88 | 1.32 | 1.76 | 7 | - | +4.9% | REGRESSES |
| amqp10 | A throughput msg/s | -215.00 | [-645.11, +53.13] 95.3% | 0.109 | 2+/5- | -952.90..+207.55 | 203.88 | 675.51 | 7 | - | -0.9% | no move |
| amqp10 | B p99 ms | -0.09 | [-0.79, +0.72] 95.3% | 0.938 | 3+/4- | -1.26..+1.31 | 0.93 | 2.00 | 7 | - | -1.3% | no move |
| amqp10 | B gen0 | -1.00 | [-7.00, +5.00] 95.3% | 0.688 | 3+/4- | -8.00..+6.00 | 2.97 | 0.00 | 7 | - | -2.1% | no move |
| amqp10 | B GC pause ms | -2.13 | [-5.53, +1.62] 95.3% | 0.219 | 2+/5- | -7.05..+3.67 | 2.83 | 0.00 | 7 | - | -4.3% | no move |
| amqp10 | B CPU us/msg (whole process) | +36.82 | [+4.44, +54.38] 95.3% | 0.031 | 6+/1- | -1.25..+55.81 | 9.40 | 14.10 | 7 | - | +6.0% | REGRESSES |
| amqp10 | B screen failures | +0.00 | [+0.00, +0.00] 95.3% | 1.000 | 0+/0- | +0.00..+0.00 | 0.00 | 0.00 | 7 | - | - | inconclusive |
| amqp10 | B alloc B/msg (whole process, info) | -331.55 | [-403.70, -282.38] 95.3% | 0.016 | 0+/7- | -418.24..-253.45 | 24.18 | 25.00 | 7 | - | -1.0% | improves |
| dekaf | A alloc B/msg (primary) | +1.72 | [+1.35, +2.05] 95.3% | 0.016 | 7+/0- | +1.16..+2.12 | 0.45 | 25.00 | 7 | - | +0.0% | no move |
| dekaf | A CPU us/msg | -2.62 | [-4.59, -0.65] 95.3% | 0.031 | 1+/6- | -5.07..+0.38 | 1.15 | 1.22 | 7 | - | -4.4% | improves |
| dekaf | A throughput msg/s | -209.39 | [-640.98, +328.36] 95.3% | 0.375 | 3+/4- | -964.14..+533.20 | 292.89 | 439.12 | 7 | - | -1.6% | no move |
| dekaf | B p99 ms | +0.19 | [-0.47, +0.73] 95.3% | 0.688 | 5+/2- | -0.69..+1.11 | 0.37 | 2.00 | 7 | - | +1.6% | no move |
| dekaf | B gen0 | +9.50 | [+6.00, +17.00] 95.3% | 0.016 | 7+/0- | +5.00..+24.00 | 5.56 | 0.00 | 7 | - | +6.6% | REGRESSES |
| dekaf | B GC pause ms | +2.82 | [-0.70, +7.11] 95.3% | 0.109 | 5+/2- | -2.27..+7.67 | 3.93 | 0.00 | 7 | - | +3.2% | no move |
| dekaf | B CPU us/msg (whole process) | -13.62 | [-26.64, -8.34] 95.3% | 0.016 | 0+/7- | -38.40..-4.65 | 4.30 | 13.82 | 7 | - | -1.8% | no move |
| dekaf | B screen failures | +0.00 | [+0.00, +0.00] 95.3% | 1.000 | 0+/0- | +0.00..+0.00 | 0.00 | 0.00 | 7 | - | - | inconclusive |
| dekaf | B alloc B/msg (whole process, info) | -91.42 | [-113.24, -77.33] 95.3% | 0.016 | 0+/7- | -130.95..-68.35 | 11.31 | 25.00 | 7 | - | -0.3% | improves |
| nats | A alloc B/msg (primary) | +14.23 | [-9.33, +39.34] 95.3% | 0.156 | 6+/1- | -26.86..+41.58 | 19.74 | 25.00 | 7 | - | +0.1% | no move |
| nats | A CPU us/msg | +23.16 | [+3.03, +48.51] 95.3% | 0.031 | 6+/1- | -3.72..+51.57 | 2.78 | 1.60 | 7 | - | +19.6% | REGRESSES |
| nats | A throughput msg/s | -1230.23 | [-2552.81, +662.95] 95.3% | 0.156 | 1+/6- | -2802.79..+2079.42 | 1470.70 | 590.54 | 7 | - | -6.2% | no move |
| nats | B p99 ms | +0.97 | [+0.29, +1.45] 95.3% | 0.031 | 6+/1- | -0.10..+1.47 | 0.30 | 2.00 | 7 | - | +12.3% | no move |
| nats | B gen0 | +5.50 | [+3.00, +9.00] 95.3% | 0.016 | 7+/0- | +2.00..+11.00 | 1.48 | 0.00 | 7 | - | +8.8% | REGRESSES |
| nats | B GC pause ms | +3.63 | [+2.51, +7.08] 95.3% | 0.016 | 7+/0- | +2.46..+9.23 | 1.10 | 0.00 | 7 | - | +5.1% | REGRESSES |
| nats | B CPU us/msg (whole process) | +77.45 | [+65.63, +88.14] 95.3% | 0.016 | 7+/0- | +57.15..+95.87 | 7.15 | 16.65 | 7 | - | +9.4% | REGRESSES |
| nats | B screen failures | +0.00 | [+0.00, +0.00] 95.3% | 1.000 | 0+/0- | +0.00..+0.00 | 0.00 | 0.00 | 7 | - | - | inconclusive |
| nats | B alloc B/msg (whole process, info) | -149.72 | [-198.01, -114.08] 95.3% | 0.016 | 0+/7- | -227.74..-105.95 | 35.74 | 25.00 | 7 | - | -0.4% | improves |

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

- amqp10: **adopt**; HL saving 272.5 B/msg (rule >= 50), noise 25.0, 7/7 pairs save; signed-rank p 0.016
- dekaf: **do not adopt**; HL saving 200.6 B/msg (rule >= 50), noise 25.0, 7/7 pairs save; signed-rank p 0.016; guard rails regress: B gen0, B GC pause ms
- nats: **adopt**; HL saving 115.4 B/msg (rule >= 50), noise 25.0, 7/7 pairs save; signed-rank p 0.016

## Q2: shared pool against runtime async on the publishers (C5)

- amqp10: **undecided**; a metric has no data
- dekaf: **undecided**; a metric has no data
- nats: **undecided**; a metric has no data

Pool code at a .NET 11 move: **stays**: the publishers keep the pool with [RuntimeAsyncMethodGeneration(false)].

## Multiplicity

54 cells, 48 with enough pairs for p <= 0.05, 19 move. At p <= 0.05 alone about 2.4 false positives would be expected among the testable cells; the minimum-effect gate carries the rest of the control.

## A/A pairs (diagnostic only)

| Lane | Transport | Arm | Metric | A/A 1 | A/A 2 | Abs. difference | Disturbed |
| --- | --- | --- | --- | --- | --- | --- | --- |
