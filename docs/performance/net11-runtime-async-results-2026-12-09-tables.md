# .NET 11 runtime-async results (/home/tamas/net11-runs/2026-12-09)

Rule: a metric moves when |median paired effect| > noise and at least 6 of 7 paired effects share its sign. Lane B CPU and allocation cover the whole process, so the publishers' share is diluted (detection floor).

- Lane A amqp10: rate 3000, rounds per arm n10-bcl 7, n10-shared 7, n11-bcl 7, n11-shared 7, ra-all 7, ra-keep 7, ra-keep-pubra 7
- Lane A dekaf: rate 1500, rounds per arm n10-bcl 7, n10-shared 7, n11-bcl 7, n11-shared 7, ra-all 7, ra-keep 7, ra-keep-pubra 7
- Lane A nats: rate 3000, rounds per arm n10-bcl 7, n10-shared 7, n11-bcl 7, n11-shared 7, ra-all 7, ra-keep 7, ra-keep-pubra 7
- Lane B amqp10: rate 2500, rounds per arm n10-bcl 7, n10-shared 7, n11-bcl 7, n11-shared 7, ra-all 7, ra-keep 7, ra-keep-pubra 7
- Lane B dekaf: rate 1000, rounds per arm n10-bcl 7, n10-shared 7, n11-bcl 7, n11-shared 7, ra-all 7, ra-keep 7, ra-keep-pubra 7
- Lane B nats: rate 3000, rounds per arm n10-bcl 7, n10-shared 7, n11-bcl 7, n11-shared 7, ra-all 7, ra-keep 7, ra-keep-pubra 7

## C1: n11-shared against n11-bcl (Q1: Stage 1 on .NET 11 without runtime async)

| Transport | Metric | Median effect | Noise | Agree | Rel. | Verdict |
| --- | --- | --- | --- | --- | --- | --- |
| amqp10 | A alloc B/msg (primary) | -262.24 | 4.75 | 7/7 | -2.3% | improves |
| amqp10 | A CPU us/msg | +0.56 | 7.14 | 4/7 | +0.6% | no move |
| amqp10 | A throughput msg/s | -38.59 | 1037.00 | 4/7 | -0.2% | no move |
| amqp10 | B p99 ms | +21.63 | 75.20 | 6/7 | +40.7% | no move |
| amqp10 | B gen0 | -1.00 | 17.00 | 5/7 | -2.4% | no move |
| amqp10 | B GC pause ms | -0.76 | 12.85 | 4/7 | -1.9% | no move |
| amqp10 | B CPU us/msg (whole process) | -70.94 | 167.12 | 5/7 | -11.2% | no move |
| amqp10 | B screen failures | +0.00 | 1.00 | 0/7 | - | no move |
| amqp10 | B alloc B/msg (whole process, info) | -753.81 | 1314.18 | 6/7 | -2.3% | no move |
| dekaf | A alloc B/msg (primary) | -201.46 | 13.49 | 7/7 | -2.2% | improves |
| dekaf | A CPU us/msg | -1.54 | 2.45 | 5/7 | -2.6% | no move |
| dekaf | A throughput msg/s | -788.36 | 2683.90 | 5/7 | -5.3% | no move |
| dekaf | B p99 ms | +0.07 | 33.70 | 4/7 | +0.8% | no move |
| dekaf | B gen0 | -1.00 | 0.50 | 6/7 | -2.7% | improves |
| dekaf | B GC pause ms | -0.62 | 3.25 | 5/7 | -2.3% | no move |
| dekaf | B CPU us/msg (whole process) | -6.47 | 54.01 | 5/7 | -0.9% | no move |
| dekaf | B screen failures | +0.00 | 0.00 | 0/7 | - | no move |
| dekaf | B alloc B/msg (whole process, info) | -415.50 | 173.65 | 7/7 | -1.4% | improves |
| nats | A alloc B/msg (primary) | -114.05 | 24.27 | 7/7 | -0.9% | improves |
| nats | A CPU us/msg | +3.33 | 25.92 | 5/7 | +3.9% | no move |
| nats | A throughput msg/s | +943.94 | 2199.09 | 4/7 | +4.9% | no move |
| nats | B p99 ms | -0.73 | 530.30 | 5/7 | -7.0% | no move |
| nats | B gen0 | -1.00 | 3.50 | 5/7 | -2.1% | no move |
| nats | B GC pause ms | -2.41 | 6.57 | 5/7 | -4.6% | no move |
| nats | B CPU us/msg (whole process) | +0.95 | 155.19 | 4/7 | +0.1% | no move |
| nats | B screen failures | +0.00 | 0.50 | 0/7 | -100.0% | no move |
| nats | B alloc B/msg (whole process, info) | -263.43 | 540.30 | 6/7 | -0.7% | no move |

## C2: n11-shared against n10-shared (What the .NET 11 runtime alone changes)

| Transport | Metric | Median effect | Noise | Agree | Rel. | Verdict |
| --- | --- | --- | --- | --- | --- | --- |
| amqp10 | A alloc B/msg (primary) | -4.00 | 8.34 | 5/7 | -0.0% | no move |
| amqp10 | A CPU us/msg | +3.25 | 7.14 | 5/7 | +3.7% | no move |
| amqp10 | A throughput msg/s | +96.93 | 518.04 | 4/7 | +0.4% | no move |
| amqp10 | B p99 ms | +27.91 | 40.90 | 6/7 | +57.0% | no move |
| amqp10 | B gen0 | +0.00 | 6.50 | 0/7 | +0.0% | no move |
| amqp10 | B GC pause ms | +1.90 | 5.26 | 4/7 | +5.1% | no move |
| amqp10 | B CPU us/msg (whole process) | -120.57 | 135.63 | 5/7 | -17.4% | no move |
| amqp10 | B screen failures | +0.00 | 0.50 | 0/7 | - | no move |
| amqp10 | B alloc B/msg (whole process, info) | -1115.24 | 771.44 | 7/7 | -3.5% | improves |
| dekaf | A alloc B/msg (primary) | +1.86 | 4.10 | 6/7 | +0.0% | no move |
| dekaf | A CPU us/msg | -2.49 | 1.46 | 7/7 | -4.0% | improves |
| dekaf | A throughput msg/s | -1107.64 | 824.04 | 7/7 | -7.3% | REGRESSES |
| dekaf | B p99 ms | +0.87 | 33.70 | 7/7 | +10.2% | no move |
| dekaf | B gen0 | +0.00 | 0.50 | 0/7 | +0.0% | no move |
| dekaf | B GC pause ms | -1.05 | 3.25 | 5/7 | -3.4% | no move |
| dekaf | B CPU us/msg (whole process) | -23.06 | 54.01 | 7/7 | -3.1% | no move |
| dekaf | B screen failures | +0.00 | 0.00 | 0/7 | - | no move |
| dekaf | B alloc B/msg (whole process, info) | -140.01 | 173.65 | 7/7 | -0.5% | no move |
| nats | A alloc B/msg (primary) | +26.32 | 21.01 | 6/7 | +0.2% | REGRESSES |
| nats | A CPU us/msg | +10.47 | 25.92 | 7/7 | +12.9% | no move |
| nats | A throughput msg/s | -1544.80 | 2110.95 | 6/7 | -7.3% | no move |
| nats | B p99 ms | +0.70 | 12.72 | 6/7 | +7.9% | no move |
| nats | B gen0 | +0.00 | 1.00 | 0/7 | +0.0% | no move |
| nats | B GC pause ms | +3.75 | 5.80 | 5/7 | +8.2% | no move |
| nats | B CPU us/msg (whole process) | +76.51 | 75.95 | 5/7 | +9.2% | no move |
| nats | B screen failures | +0.00 | 0.00 | 0/7 | - | no move |
| nats | B alloc B/msg (whole process, info) | -171.81 | 397.28 | 7/7 | -0.5% | no move |

## C3: ra-keep against n11-shared (Cost of turning runtime async on with pools kept)

| Transport | Metric | Median effect | Noise | Agree | Rel. | Verdict |
| --- | --- | --- | --- | --- | --- | --- |
| amqp10 | A alloc B/msg (primary) | -1.39 | 7.38 | 4/7 | -0.0% | no move |
| amqp10 | A CPU us/msg | -0.20 | 7.14 | 4/7 | -0.2% | no move |
| amqp10 | A throughput msg/s | +86.08 | 518.04 | 6/7 | +0.4% | no move |
| amqp10 | B p99 ms | -32.05 | 40.90 | 5/7 | -80.0% | no move |
| amqp10 | B gen0 | +0.00 | 6.50 | 0/7 | +0.0% | no move |
| amqp10 | B GC pause ms | -1.08 | 5.26 | 4/7 | -3.0% | no move |
| amqp10 | B CPU us/msg (whole process) | +129.31 | 180.28 | 5/7 | +21.3% | no move |
| amqp10 | B screen failures | +0.00 | 0.50 | 0/7 | -100.0% | no move |
| amqp10 | B alloc B/msg (whole process, info) | +1216.14 | 771.44 | 6/7 | +3.9% | REGRESSES |
| dekaf | A alloc B/msg (primary) | +0.02 | 0.51 | 5/7 | +0.0% | no move |
| dekaf | A CPU us/msg | +0.16 | 2.57 | 4/7 | +0.3% | no move |
| dekaf | A throughput msg/s | -201.57 | 859.26 | 4/7 | -1.4% | no move |
| dekaf | B p99 ms | +0.28 | 70.86 | 4/7 | +3.3% | no move |
| dekaf | B gen0 | +0.00 | 2.50 | 0/7 | +0.0% | no move |
| dekaf | B GC pause ms | +0.14 | 3.25 | 4/7 | +0.5% | no move |
| dekaf | B CPU us/msg (whole process) | +3.93 | 102.47 | 4/7 | +0.5% | no move |
| dekaf | B screen failures | +0.00 | 0.50 | 0/7 | - | no move |
| dekaf | B alloc B/msg (whole process, info) | -11.85 | 329.94 | 4/7 | -0.0% | no move |
| nats | A alloc B/msg (primary) | +4.33 | 39.02 | 4/7 | +0.0% | no move |
| nats | A CPU us/msg | +0.36 | 25.92 | 4/7 | +0.4% | no move |
| nats | A throughput msg/s | +177.06 | 2548.26 | 4/7 | +0.9% | no move |
| nats | B p99 ms | +0.54 | 603.44 | 4/7 | +5.5% | no move |
| nats | B gen0 | +1.00 | 6.50 | 4/7 | +2.1% | no move |
| nats | B GC pause ms | +2.08 | 5.80 | 4/7 | +4.1% | no move |
| nats | B CPU us/msg (whole process) | +9.05 | 139.70 | 4/7 | +1.0% | no move |
| nats | B screen failures | +0.00 | 0.50 | 0/7 | - | no move |
| nats | B alloc B/msg (whole process, info) | +92.31 | 522.18 | 6/7 | +0.3% | no move |

## C4: ra-all against n11-shared (Cost of the plain switch (all pools lost))

| Transport | Metric | Median effect | Noise | Agree | Rel. | Verdict |
| --- | --- | --- | --- | --- | --- | --- |
| amqp10 | A alloc B/msg (primary) | +538.85 | 5.11 | 7/7 | +4.9% | REGRESSES |
| amqp10 | A CPU us/msg | +3.72 | 7.14 | 5/7 | +4.1% | no move |
| amqp10 | A throughput msg/s | -64.16 | 663.09 | 4/7 | -0.3% | no move |
| amqp10 | B p99 ms | -30.56 | 40.90 | 5/7 | -76.3% | no move |
| amqp10 | B gen0 | +2.00 | 6.50 | 7/7 | +5.0% | no move |
| amqp10 | B GC pause ms | -3.26 | 5.26 | 5/7 | -8.1% | no move |
| amqp10 | B CPU us/msg (whole process) | +117.74 | 180.28 | 5/7 | +20.5% | no move |
| amqp10 | B screen failures | +0.00 | 0.50 | 0/7 | -100.0% | no move |
| amqp10 | B alloc B/msg (whole process, info) | +2009.75 | 771.44 | 7/7 | +6.5% | REGRESSES |
| dekaf | A alloc B/msg (primary) | +556.61 | 3.94 | 7/7 | +6.1% | REGRESSES |
| dekaf | A CPU us/msg | +1.43 | 2.29 | 5/7 | +2.4% | no move |
| dekaf | A throughput msg/s | +57.30 | 859.26 | 4/7 | +0.4% | no move |
| dekaf | B p99 ms | +18.72 | 70.34 | 4/7 | +36.4% | no move |
| dekaf | B gen0 | +1.00 | 2.50 | 5/7 | +2.8% | no move |
| dekaf | B GC pause ms | +0.77 | 3.25 | 4/7 | +3.0% | no move |
| dekaf | B CPU us/msg (whole process) | -32.34 | 86.47 | 5/7 | -4.7% | no move |
| dekaf | B screen failures | +0.00 | 0.50 | 0/7 | - | no move |
| dekaf | B alloc B/msg (whole process, info) | +730.49 | 304.88 | 7/7 | +2.5% | REGRESSES |
| nats | A alloc B/msg (primary) | +406.37 | 39.02 | 7/7 | +3.4% | REGRESSES |
| nats | A CPU us/msg | -1.31 | 25.92 | 4/7 | -1.4% | no move |
| nats | A throughput msg/s | -1071.21 | 2110.95 | 4/7 | -5.2% | no move |
| nats | B p99 ms | -0.00 | 16.11 | 4/7 | -0.0% | no move |
| nats | B gen0 | +1.00 | 1.00 | 5/7 | +2.1% | no move |
| nats | B GC pause ms | -3.01 | 5.80 | 6/7 | -6.1% | no move |
| nats | B CPU us/msg (whole process) | -9.02 | 78.74 | 5/7 | -1.0% | no move |
| nats | B screen failures | +0.00 | 0.00 | 0/7 | - | no move |
| nats | B alloc B/msg (whole process, info) | +708.51 | 500.96 | 6/7 | +2.0% | REGRESSES |

## C5: ra-keep-pubra against ra-keep (Q2: shared pool against runtime async on the publishers)

| Transport | Metric | Median effect | Noise | Agree | Rel. | Verdict |
| --- | --- | --- | --- | --- | --- | --- |
| amqp10 | A alloc B/msg (primary) | +535.05 | 7.58 | 7/7 | +4.8% | REGRESSES |
| amqp10 | A CPU us/msg | +0.74 | 4.09 | 6/7 | +0.8% | no move |
| amqp10 | A throughput msg/s | -250.29 | 665.78 | 5/7 | -1.1% | no move |
| amqp10 | B p99 ms | +6.24 | 67.79 | 7/7 | +83.9% | no move |
| amqp10 | B gen0 | +1.00 | 13.00 | 4/7 | +2.4% | no move |
| amqp10 | B GC pause ms | +2.38 | 6.58 | 6/7 | +6.1% | no move |
| amqp10 | B CPU us/msg (whole process) | -3.47 | 202.07 | 4/7 | -0.4% | no move |
| amqp10 | B screen failures | +0.00 | 1.00 | 0/7 | - | no move |
| amqp10 | B alloc B/msg (whole process, info) | +397.36 | 1577.86 | 5/7 | +1.2% | no move |
| dekaf | A alloc B/msg (primary) | +516.53 | 4.78 | 7/7 | +5.7% | REGRESSES |
| dekaf | A CPU us/msg | +0.84 | 2.66 | 5/7 | +1.4% | no move |
| dekaf | A throughput msg/s | +102.19 | 1419.34 | 4/7 | +0.7% | no move |
| dekaf | B p99 ms | -0.00 | 70.86 | 4/7 | -0.0% | no move |
| dekaf | B gen0 | +1.00 | 2.50 | 6/7 | +2.8% | no move |
| dekaf | B GC pause ms | +0.18 | 3.65 | 5/7 | +0.7% | no move |
| dekaf | B CPU us/msg (whole process) | +5.06 | 102.47 | 4/7 | +0.7% | no move |
| dekaf | B screen failures | +0.00 | 0.50 | 0/7 | -100.0% | no move |
| dekaf | B alloc B/msg (whole process, info) | +551.99 | 329.94 | 7/7 | +1.9% | REGRESSES |
| nats | A alloc B/msg (primary) | +410.27 | 27.65 | 7/7 | +3.4% | REGRESSES |
| nats | A CPU us/msg | -1.06 | 44.00 | 4/7 | -1.1% | no move |
| nats | A throughput msg/s | -446.23 | 2548.26 | 5/7 | -2.3% | no move |
| nats | B p99 ms | -0.75 | 603.44 | 6/7 | -7.3% | no move |
| nats | B gen0 | +0.00 | 6.50 | 0/7 | +0.0% | no move |
| nats | B GC pause ms | -0.52 | 4.35 | 5/7 | -1.0% | no move |
| nats | B CPU us/msg (whole process) | -5.55 | 139.70 | 4/7 | -0.6% | no move |
| nats | B screen failures | +0.00 | 0.50 | 0/7 | -100.0% | no move |
| nats | B alloc B/msg (whole process, info) | +461.59 | 522.18 | 7/7 | +1.3% | no move |

## Q1: does Stage 1 still pay on .NET 11 without runtime async (C1)

- amqp10: **adopt**; median saving 262.2 B/msg (rule >= 50), noise 4.7, 7/7 pairs save
- dekaf: **adopt**; median saving 201.5 B/msg (rule >= 50), noise 13.5, 7/7 pairs save
- nats: **adopt**; median saving 114.0 B/msg (rule >= 50), noise 24.3, 7/7 pairs save

## Q2: shared pool against runtime async on the publishers (C5)

- amqp10: **worse**; A alloc <= +25 B/msg in 0/7 pairs: no; A CPU median +0.8% (<= +3%): ok; B CPU median -0.4% (<= +3%): ok; B p99 median +83.9% (<= +10%): no; regresses: A alloc B/msg (primary)
- dekaf: **worse**; A alloc <= +25 B/msg in 0/7 pairs: no; A CPU median +1.4% (<= +3%): ok; B CPU median +0.7% (<= +3%): ok; B p99 median -0.0% (<= +10%): ok; regresses: A alloc B/msg (primary)
- nats: **worse**; A alloc <= +25 B/msg in 0/7 pairs: no; A CPU median -1.1% (<= +3%): ok; B CPU median -0.6% (<= +3%): ok; B p99 median -7.3% (<= +10%): ok; regresses: A alloc B/msg (primary)

Pool code at a .NET 11 move: **stays**: the publishers keep the pool with [RuntimeAsyncMethodGeneration(false)].

## Lane C (explains, decides nothing)

| Case | n10-bcl | n10-shared | n11-bcl | n11-shared | ra-all | ra-keep | ra-keep-pubra |
| --- | --- | --- | --- | --- | --- | --- | --- |
| P01_PublishStateMachine.ControlGeneric(InFlight=1&Pending=False&Round=1) | 19.7 ns, 0 B | 20.0 ns, 0 B | 20.1 ns, 0 B | 19.6 ns, 0 B | 15.6 ns, 0 B | 15.4 ns, 0 B | 15.3 ns, 0 B |
| P01_PublishStateMachine.ControlGeneric(InFlight=1&Pending=True&Round=1) | 50.7 ns, 0 B | 52.4 ns, 0 B | 56.7 ns, 0 B | 55.2 ns, 0 B | 74.8 ns, 272 B | 54.1 ns, 0 B | 54.1 ns, 0 B |
| P01_PublishStateMachine.ControlGeneric(InFlight=16&Pending=False&Round=1) | 14.7 ns, 0 B | 14.9 ns, 0 B | 16.1 ns, 0 B | 15.6 ns, 0 B | 15.9 ns, 0 B | 15.6 ns, 0 B | 15.6 ns, 0 B |
| P01_PublishStateMachine.ControlGeneric(InFlight=16&Pending=True&Round=1) | 61.8 ns, 140 B | 62.6 ns, 140 B | 64.5 ns, 140 B | 62.3 ns, 140 B | 78.6 ns, 340 B | 61.5 ns, 140 B | 61.8 ns, 140 B |
| P01_PublishStateMachine.ControlGeneric(InFlight=64&Pending=False&Round=1) | 15.1 ns, 0 B | 15.2 ns, 0 B | 16.4 ns, 0 B | 16.0 ns, 0 B | 16.0 ns, 0 B | 15.7 ns, 0 B | 15.6 ns, 0 B |
| P01_PublishStateMachine.ControlGeneric(InFlight=64&Pending=True&Round=1) | 61.8 ns, 155 B | 62.1 ns, 155 B | 67.2 ns, 155 B | 65.8 ns, 155 B | 80.7 ns, 343 B | 63.4 ns, 155 B | 63.6 ns, 155 B |
| P01_PublishStateMachine.SharedPoolGeneric(InFlight=1&Pending=False&Round=1) | 19.1 ns, 0 B | 20.4 ns, 0 B | 19.9 ns, 0 B | 19.7 ns, 0 B | 15.6 ns, 0 B | 15.4 ns, 0 B | 15.3 ns, 0 B |
| P01_PublishStateMachine.SharedPoolGeneric(InFlight=1&Pending=True&Round=1) | 66.4 ns, 0 B | 65.9 ns, 0 B | 66.9 ns, 0 B | 66.6 ns, 0 B | 74.3 ns, 272 B | 66.0 ns, 0 B | 65.7 ns, 0 B |
| P01_PublishStateMachine.SharedPoolGeneric(InFlight=16&Pending=False&Round=1) | 14.8 ns, 0 B | 14.7 ns, 0 B | 16.4 ns, 0 B | 16.0 ns, 0 B | 15.9 ns, 0 B | 15.5 ns, 0 B | 15.4 ns, 0 B |
| P01_PublishStateMachine.SharedPoolGeneric(InFlight=16&Pending=True&Round=1) | 63.9 ns, 0 B | 63.7 ns, 0 B | 68.5 ns, 0 B | 68.2 ns, 0 B | 79.7 ns, 340 B | 67.6 ns, 0 B | 67.7 ns, 0 B |
| P01_PublishStateMachine.SharedPoolGeneric(InFlight=64&Pending=False&Round=1) | 14.9 ns, 0 B | 15.0 ns, 0 B | 16.2 ns, 0 B | 16.0 ns, 0 B | 16.0 ns, 0 B | 15.5 ns, 0 B | 15.4 ns, 0 B |
| P01_PublishStateMachine.SharedPoolGeneric(InFlight=64&Pending=True&Round=1) | 62.7 ns, 0 B | 63.1 ns, 0 B | 67.1 ns, 0 B | 66.1 ns, 0 B | 78.7 ns, 343 B | 66.9 ns, 0 B | 67.5 ns, 0 B |
| P04_CrossThreadCompletion.ControlGeneric(InFlight=1&Round=1) | 271.4 ns, 0 B | 327.7 ns, 0 B | 289.1 ns, 0 B | 297.9 ns, 0 B | 375.2 ns, 344 B | 300.4 ns, 0 B | 302.9 ns, 0 B |
| P04_CrossThreadCompletion.ControlGeneric(InFlight=16&Round=1) | 90.3 ns, 140 B | 108.4 ns, 140 B | 89.9 ns, 140 B | 86.1 ns, 140 B | 110.2 ns, 344 B | 89.7 ns, 140 B | 87.3 ns, 140 B |
| P04_CrossThreadCompletion.SharedPoolGeneric(InFlight=1&Round=1) | 336.6 ns, 0 B | 328.8 ns, 0 B | 282.8 ns, 0 B | 325.9 ns, 0 B | 394.2 ns, 344 B | 354.0 ns, 0 B | 291.8 ns, 0 B |
| P04_CrossThreadCompletion.SharedPoolGeneric(InFlight=16&Round=1) | 94.9 ns, 0 B | 94.4 ns, 0 B | 96.9 ns, 0 B | 96.8 ns, 0 B | 109.3 ns, 344 B | 98.4 ns, 0 B | 96.9 ns, 0 B |
| P07_ResumeCost.Control(InFlight=1&Source=AsyncSource&Round=1) | 598.4 ns, 0 B | 614.7 ns, 0 B | 509.3 ns, 0 B | 490.9 ns, 0 B | 311.9 ns, 265 B | 383.0 ns, 1 B | 395.8 ns, 1 B |
| P07_ResumeCost.Control(InFlight=1&Source=AsyncTask&Round=1) | 620.0 ns, 120 B | 586.3 ns, 120 B | 583.1 ns, 120 B | 569.7 ns, 120 B | 332.8 ns, 456 B | 434.9 ns, 121 B | 459.4 ns, 121 B |
| P07_ResumeCost.Control(InFlight=1&Source=Inline&Round=1) | 53.5 ns, 0 B | 53.2 ns, 0 B | 55.4 ns, 0 B | 54.4 ns, 0 B | 75.5 ns, 264 B | 54.5 ns, 0 B | 54.7 ns, 0 B |
| P07_ResumeCost.Control(InFlight=16&Source=AsyncSource&Round=1) | 436.0 ns, 175 B | 438.6 ns, 175 B | 373.2 ns, 175 B | 354.2 ns, 175 B | 441.2 ns, 332 B | 368.5 ns, 176 B | 360.2 ns, 176 B |
| P07_ResumeCost.Control(InFlight=16&Source=AsyncTask&Round=1) | 586.9 ns, 295 B | 588.5 ns, 295 B | 475.4 ns, 296 B | 457.1 ns, 296 B | 509.5 ns, 456 B | 458.1 ns, 296 B | 431.1 ns, 296 B |
| P07_ResumeCost.Control(InFlight=16&Source=Inline&Round=1) | 64.1 ns, 175 B | 64.3 ns, 175 B | 66.2 ns, 175 B | 65.1 ns, 175 B | 78.3 ns, 332 B | 63.7 ns, 175 B | 62.6 ns, 175 B |
| P07_ResumeCost.SharedPoolBox(InFlight=1&Source=AsyncSource&Round=1) | 557.9 ns, 32 B | 574.7 ns, 32 B | 584.1 ns, 32 B | 578.8 ns, 32 B | 308.4 ns, 265 B | 420.4 ns, 32 B | 450.5 ns, 32 B |
| P07_ResumeCost.SharedPoolBox(InFlight=1&Source=AsyncTask&Round=1) | 560.9 ns, 160 B | 553.1 ns, 160 B | 658.1 ns, 160 B | 659.7 ns, 160 B | 336.7 ns, 456 B | 462.3 ns, 160 B | 483.1 ns, 160 B |
| P07_ResumeCost.SharedPoolBox(InFlight=1&Source=Inline&Round=1) | 65.5 ns, 0 B | 67.6 ns, 0 B | 66.3 ns, 0 B | 64.8 ns, 0 B | 76.0 ns, 264 B | 68.1 ns, 0 B | 66.8 ns, 0 B |
| P07_ResumeCost.SharedPoolBox(InFlight=16&Source=AsyncSource&Round=1) | 481.4 ns, 32 B | 479.5 ns, 32 B | 407.6 ns, 32 B | 393.1 ns, 32 B | 443.8 ns, 332 B | 426.3 ns, 32 B | 377.7 ns, 32 B |
| P07_ResumeCost.SharedPoolBox(InFlight=16&Source=AsyncTask&Round=1) | 605.0 ns, 160 B | 609.6 ns, 160 B | 486.5 ns, 160 B | 476.6 ns, 160 B | 511.5 ns, 456 B | 488.5 ns, 160 B | 455.6 ns, 160 B |
| P07_ResumeCost.SharedPoolBox(InFlight=16&Source=Inline&Round=1) | 63.9 ns, 0 B | 63.8 ns, 0 B | 66.8 ns, 0 B | 66.2 ns, 0 B | 78.6 ns, 332 B | 66.9 ns, 0 B | 68.0 ns, 0 B |
| P07_ResumeCost.SourceOnly(InFlight=1&Source=AsyncSource&Round=1) | 19.2 ns, 0 B | 20.5 ns, 0 B | 18.1 ns, 0 B | 18.2 ns, 0 B | 16.4 ns, 0 B | 16.4 ns, 0 B | 16.3 ns, 0 B |
| P07_ResumeCost.SourceOnly(InFlight=1&Source=AsyncTask&Round=1) | 29.9 ns, 120 B | 29.7 ns, 120 B | 31.5 ns, 120 B | 27.6 ns, 120 B | 26.9 ns, 120 B | 26.8 ns, 120 B | 26.4 ns, 120 B |
| P07_ResumeCost.SourceOnly(InFlight=1&Source=Inline&Round=1) | 19.2 ns, 0 B | 18.7 ns, 0 B | 18.6 ns, 0 B | 18.0 ns, 0 B | 16.3 ns, 0 B | 16.3 ns, 0 B | 16.2 ns, 0 B |
| P07_ResumeCost.SourceOnly(InFlight=16&Source=AsyncSource&Round=1) | 14.8 ns, 0 B | 15.7 ns, 0 B | 16.0 ns, 0 B | 15.7 ns, 0 B | 17.1 ns, 0 B | 17.1 ns, 0 B | 17.4 ns, 0 B |
| P07_ResumeCost.SourceOnly(InFlight=16&Source=AsyncTask&Round=1) | 33.7 ns, 120 B | 34.4 ns, 120 B | 32.8 ns, 120 B | 30.3 ns, 120 B | 28.0 ns, 120 B | 28.0 ns, 120 B | 27.8 ns, 120 B |
| P07_ResumeCost.SourceOnly(InFlight=16&Source=Inline&Round=1) | 14.9 ns, 0 B | 15.6 ns, 0 B | 15.8 ns, 0 B | 15.8 ns, 0 B | 17.1 ns, 0 B | 17.1 ns, 0 B | 17.0 ns, 0 B |
| RuntimeAsyncBenchmarks.M1_Bcl(Round=1) | 4.5 ns, 0 B | 4.6 ns, 0 B | 4.4 ns, 0 B | 4.3 ns, 0 B | 1.5 ns, 0 B | 3.9 ns, 0 B | 1.5 ns, 0 B |
| RuntimeAsyncBenchmarks.M1_Plain(Round=1) | 4.4 ns, 0 B | 4.5 ns, 0 B | 4.3 ns, 0 B | 4.3 ns, 0 B | 1.5 ns, 0 B | 1.5 ns, 0 B | 1.5 ns, 0 B |
| RuntimeAsyncBenchmarks.M1_Shared(Round=1) | 4.2 ns, 0 B | 4.3 ns, 0 B | 4.1 ns, 0 B | 4.1 ns, 0 B | 1.5 ns, 0 B | 3.5 ns, 0 B | 1.5 ns, 0 B |
| RuntimeAsyncBenchmarks.M2_Bcl(Round=1) | 132.1 ns, 0 B | 134.3 ns, 0 B | 109.3 ns, 0 B | 104.6 ns, 0 B | 83.1 ns, 64 B | 148.9 ns, 1 B | 81.5 ns, 64 B |
| RuntimeAsyncBenchmarks.M2_Plain(Round=1) | 128.4 ns, 120 B | 128.7 ns, 120 B | 113.1 ns, 120 B | 110.6 ns, 120 B | 82.0 ns, 64 B | 84.4 ns, 64 B | 82.7 ns, 64 B |
| RuntimeAsyncBenchmarks.M2_Shared(Round=1) | 137.6 ns, 0 B | 141.5 ns, 0 B | 138.0 ns, 0 B | 134.9 ns, 0 B | 83.0 ns, 64 B | 144.9 ns, 0 B | 82.5 ns, 64 B |
| RuntimeAsyncBenchmarks.M3x2_Bcl(Round=1) | 225.2 ns, 1 B | 226.2 ns, 1 B | 200.5 ns, 1 B | 193.7 ns, 1 B | 116.7 ns, 192 B | 251.2 ns, 1 B | 117.3 ns, 192 B |
| RuntimeAsyncBenchmarks.M3x2_Plain(Round=1) | 312.7 ns, 360 B | 313.3 ns, 360 B | 300.0 ns, 360 B | 287.3 ns, 360 B | 117.5 ns, 192 B | 120.3 ns, 192 B | 117.4 ns, 192 B |
| RuntimeAsyncBenchmarks.M3x2_Shared(Round=1) | 231.8 ns, 0 B | 231.2 ns, 0 B | 214.2 ns, 0 B | 217.6 ns, 0 B | 116.8 ns, 192 B | 251.1 ns, 0 B | 116.5 ns, 192 B |
| RuntimeAsyncBenchmarks.M3x4_Bcl(Round=1) | 344.7 ns, 241 B | 354.3 ns, 241 B | 339.8 ns, 241 B | 318.6 ns, 241 B | 152.5 ns, 320 B | 384.5 ns, 241 B | 151.5 ns, 320 B |
| RuntimeAsyncBenchmarks.M3x4_Plain(Round=1) | 512.5 ns, 600 B | 531.5 ns, 600 B | 509.1 ns, 600 B | 497.5 ns, 600 B | 151.8 ns, 320 B | 157.6 ns, 320 B | 152.4 ns, 320 B |
| RuntimeAsyncBenchmarks.M3x4_Shared(Round=1) | 365.9 ns, 0 B | 370.7 ns, 0 B | 382.9 ns, 0 B | 373.3 ns, 0 B | 151.5 ns, 320 B | 405.6 ns, 0 B | 152.1 ns, 320 B |
| RuntimeAsyncBenchmarks.M4_Bcl(Round=1) | 109.8 ns, 105 B | 116.0 ns, 105 B | 115.9 ns, 105 B | 117.6 ns, 105 B | 164.1 ns, 260 B | 116.3 ns, 105 B | 168.8 ns, 260 B |
| RuntimeAsyncBenchmarks.M4_Plain(Round=1) | 151.9 ns, 120 B | 153.4 ns, 120 B | 144.0 ns, 120 B | 141.7 ns, 120 B | 166.2 ns, 260 B | 171.1 ns, 260 B | 167.2 ns, 260 B |
| RuntimeAsyncBenchmarks.M4_Shared(Round=1) | 105.7 ns, 0 B | 101.5 ns, 0 B | 112.7 ns, 0 B | 110.1 ns, 0 B | 165.0 ns, 260 B | 109.9 ns, 0 B | 169.0 ns, 260 B |
| RuntimeAsyncBenchmarks.M5_Bcl(Round=1) | 2,418.3 ns, 816 B | 2,422.6 ns, 816 B | 2,021.9 ns, 816 B | 2,051.6 ns, 816 B | 1,824.2 ns, 456 B | 3,036.3 ns, 841 B | 1,794.4 ns, 456 B |
| RuntimeAsyncBenchmarks.M5_Plain(Round=1) | 2,492.7 ns, 1128 B | 2,494.2 ns, 1128 B | 2,090.6 ns, 1128 B | 2,097.7 ns, 1128 B | 1,835.2 ns, 456 B | 1,835.3 ns, 456 B | 1,794.5 ns, 456 B |
| RuntimeAsyncBenchmarks.M5_Shared(Round=1) | 2,440.3 ns, 816 B | 2,447.8 ns, 816 B | 2,037.9 ns, 816 B | 2,074.1 ns, 816 B | 1,834.1 ns, 456 B | 3,039.3 ns, 840 B | 1,801.7 ns, 456 B |
| RuntimeAsyncBenchmarks.M6_Bcl(Round=1) | 159.1 ns, 184 B | 165.5 ns, 184 B | 147.8 ns, 184 B | 154.8 ns, 184 B | 128.5 ns, 249 B | 190.0 ns, 185 B | 126.3 ns, 249 B |
| RuntimeAsyncBenchmarks.M6_Plain(Round=1) | 168.1 ns, 304 B | 172.1 ns, 304 B | 157.9 ns, 304 B | 158.5 ns, 304 B | 129.1 ns, 249 B | 130.6 ns, 249 B | 125.3 ns, 249 B |
| RuntimeAsyncBenchmarks.M6_Shared(Round=1) | 161.6 ns, 184 B | 172.8 ns, 184 B | 156.1 ns, 184 B | 165.0 ns, 184 B | 127.7 ns, 249 B | 203.3 ns, 185 B | 126.7 ns, 249 B |
