# .NET 11 runtime async against the Stage 1 shared pool: results (2026-12-09)

Plan: [net11-runtime-async-plan-2026-12-09.md](net11-runtime-async-plan-2026-12-09.md). Full tables from `analyze.py`:
[net11-runtime-async-results-2026-12-09-tables.md](net11-runtime-async-results-2026-12-09-tables.md). Raw data on the
WSL2 host in `~/net11-runs/2026-12-09/` (seed 2136893452). Session 10:09-13:49, 378 runs, SDK 11.0.100, runtimes
10.0.15 and 11.0.0.

> **Corrections (2026-12-09, second pass):** see [net11-runtime-async-analysis-2026-12-09.md](net11-runtime-async-analysis-2026-12-09.md) section 2. The decisions stand, but the .NET 11 runtime raises NATS CPU by about 10% (hidden by the noise rule; corrected 2026-12-09, review B9: shown for lane A's start-up window, not shown to be NATS publish work), the C2/C3 AMQP 1.0 lane B allocation verdicts are stall artefacts, most screen failures coincide with WAL fsync excursions, and the opt-outs are needed when the library is compiled with `runtime-async=on` (corrected 2026-12-09, review B9: first said "at the library's TFM bump") rather than at the .NET 12 runtime default.

## Answers

1. **Stage 1 still pays on .NET 11 without runtime async.** The shared pool saves 262 B/message on AMQP 1.0,
   201 on Dekaf and 114 on NATS against the BCL pooling builder on `net11.0`, 7 of 7 pairs each, noise 5-24 B. No guard
   rail regresses. The same saving as on .NET 10.
2. **Runtime async does not replace the pool on the publishers.** With every other pooled method kept classic,
   lowering the three publishers with runtime async costs 535 B/message (AMQP 1.0), 517 (Dekaf) and 410 (NATS) more than
   the shared pool, 7 of 7 pairs, noise 5-28 B. More than the BCL builder costs. CPU, throughput, p99 and GC show no
   detectable change. Verdict under the plan's rule: **worse** on all three transports, so the pool stays.
3. **Turning runtime async on without opt-outs drops every pool in the library.** `ra-all` against `n11-shared`: +539,
   +557 and +406 B/message in lane A, and the whole-process allocation regresses on all three. Nine allocation-budget
   unit tests fail in this build. Turning it on with every pooled method opted out (`ra-keep`) changes nothing
   measurable in lane A.
4. **The .NET 11 runtime alone** (`n11-shared` against `n10-shared`) moves little: Dekaf publisher CPU 4% lower but its
   throughput 7% lower, NATS allocation 26 B higher; the rest within noise.

## Why runtime async allocates more here (micro lane)

Runtime async is faster per await but allocates a continuation on every suspension, where the pooled builders rent a
reused box:

| Case | n11-shared (classic, pooled) | ra-keep-pubra (runtime async) |
| --- | --- | --- |
| M2: one suspension, cross-thread completion | 135 ns, 0 B | 83 ns, 64 B |
| M3: four awaited layers | 373 ns, 0 B | 152 ns, 320 B |
| M4: 16 stored `ValueTask`s | 110 ns, 0 B | 169 ns, 260 B |
| M5: exception after resume | 2,074 ns, 816 B | 1,802 ns, 456 B |

Calls from runtime-async code into classic pooled methods are slow: in `ra-keep`, M2 through the shared-pool method
takes 145 ns against 83 ns with runtime async throughout, and M3x4 406 ns against 152 ns. End to end, the publishers
await third-party clients that stay classic (except Dekaf's net11.0 asset; see Caveats), so the runtime-async frames allocate on each suspension without the
fusion gains; the end-to-end CPU difference is below the noise.

## Recommendations

- **Keep Stage 1 as merged**, on .NET 10 and on .NET 11 without runtime async.
- **Do not turn on runtime async for the library now.** No end-to-end gain was measured; the plain switch costs
  400-560 B/message.
- **Before runtime async becomes the default** (expected in .NET 12), add `[RuntimeAsyncMethodGeneration(false)]` to
  every method with `[AsyncMethodBuilder]` (every pooled method in the library: 79 at the time, 78 at HEAD; corrected
  2026-12-09, review B9), or the pools silently stop working. On .NET 10 the
  internal polyfill attribute with `false` has no effect, so this can land early. This branch has the mechanical change.

## Caveats

- The WSL2 stalls returned: 18 of 197 end-to-end runs failed the screen, spread over five arms, with lower delivered
  rate and lower CPU per message, no checkpoint in the window. The reference failed in round 1 for AMQP 1.0 and
  Dekaf, so lane B ran at 2,500 and 1,000 messages/s there (NATS stayed at 3,000). Lane B's p99 noise is therefore
  large (up to 600 ms for NATS); lane B decides nothing above, it only guards.
- Lane B CPU and allocation cover the whole process; the publishers' share is diluted.
- Third-party clients (NATS, Dekaf, RabbitMQ AMQP 1.0, Npgsql) stay classic in every arm, as in production.
  (Corrected 2026-12-09, review B9/N1: not Dekaf. Dekaf 1.29.0's `lib/net11.0` asset is compiled with runtime async, so
  the net11.0 arms load a different Dekaf build from the net10.0 arms, and a net11.0 app does too.)
- All arms were built with SDK 11.0.100, so the net10 numbers are not directly comparable with the Stage 1 gates
  (SDK 10.0.404).
- Lane C: one BenchmarkDotNet job per arm, in-process; it explains, it decides nothing.
