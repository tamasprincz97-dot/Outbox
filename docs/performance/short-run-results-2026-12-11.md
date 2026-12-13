# Short-run results against the key-benchmark plan (2026-12-11)

- Run id: `20261210-2341-short` (`benchmarks/run-quiet-host.sh --out ~/quiet-host-runs/20261210-2341-short --short`)
- Commit: 159cd63 (`159cd63f1822acd2fadb49a2ee983d92480e6177`), working tree dirty (`run-quiet-host.sh` modified,
  `run-key-benchmarks.sh` and the plan untracked), branch `ccr-695e1db2-i5wajc`
- Date: 2026-12-10 23:41 to 2026-12-11 03:18 (+01:00), 3 h 37 min
- Host class: `dedicated`. WSL2 (Linux 6.18.33.1-microsoft-standard-WSL2) on AMD Ryzen 9 9900X, 20 logical processors;
  SDK 11.0.100, runtimes 10.0.15 and 11.0.0; Docker 29.10.1 (`data/short-run-2026-12-10/MANIFEST.md`)
- Raw archive: `~/quiet-host-runs/20261210-2341-short.tar.gz`, sha256
  `b173d63338b042c6a12bf116fa9c887c4c4bd0f7992feae7745f544a05fee24c` (`data/short-run-2026-12-10/archive.sha256`)
- Plan: `key-benchmarks-2026-12-10.md`, section 2 (one entry below per row). Reports: `data/short-run-2026-12-10/`.

**Verdict.** Every benchmark step of the short profile ran to completion. Stage 1 (the shared builder pool) meets the
Q1 "adopt" rule on all three transports under workstation GC and on AMQP 1.0 and NATS under server GC; the one "do not
adopt" (Dekaf, server GC) comes from zero-minimum GC guard rails and is inconclusive, not a regression finding. The
.NET 11 runtime cost (C2) is real and belongs to the runtime, not the build: running the same net10 build on runtime 11
raises NATS lane A CPU by 10.0 to 13.8 µs/msg (+11 to +17%, 7/7) and lowers Dekaf lane A throughput by 7 to 8%, while
building for net11 changes nothing measurable. The 10 s warm-up does not remove the NATS gap, so F1 is not closed by
warm-up; the JIT-quiet conditions of the closing rule also failed. The null session moved 1 of 28 testable cells
(analyze.py) and 2 of 70 over all five label pairs, under the about 5% expected, but one of the two is a lane A
throughput move, which the plan counts as a finding. P09 LinkedPool wins the micro test under server GC, but the
end-to-end contention rule fails by two orders of magnitude, so it is not wired. Lane A allocation repeats 2026-12-09
within about 10 B/msg for AMQP 1.0 and Dekaf; NATS differs by up to 17 B/msg. The analysis step's "failed" status is a
harness false alarm. No benchmark result calls for a library code change.

## Summary table

| # | Benchmark | Ran in short | Verdict | Action |
| --- | --- | --- | --- | --- |
| 1 | preflight | yes | rule met (passed, no refusal, no fsync warning) | none |
| 2 | analysis | yes | ran; "failed" is a false alarm (verify_arms counted a retried attempt) | harness fix in `verify_arms.py` |
| 3 | matrix-servergc | reduced | C1 met (AMQP 1.0, NATS); Dekaf guard trip inconclusive; C2 regressions recorded; lane B baselines recorded | Stage 1 stays; Dekaf lane B rerun with DATAS off |
| 4 | C2 (n11-shared vs n10-shared) | free (main, rollforward, tier-on, servergc) | NATS lane A CPU regresses 7/7 in every workstation F1 session and under server GC; AMQP 1.0 lane A CPU moves only under server GC | L5 stays "do not add net11.0"; document the runtime cost |
| 5 | matrix-null | reduced | 1/28 testable cells move (analyze.py), 2/70 over five pairs; one lane A throughput move: finding | trust alloc and CPU verdicts; raise the lane A throughput minimum |
| 6 | matrix-f1-tier-on | yes | closing rule not met: gap persists at 10 s; JIT not quiet | F1 stays open; next pgo-off |
| 7 | package | yes | done (manifest, archive, sha256) | none |
| 8 | matrix-f1-rollforward | reduced | gap is in the runtime contrast; build contrast shows nothing | keep `net10.0` only; the Dekaf drop is not Dekaf's net11 asset |
| 9 | micro-p09 | reduced (srv only) | micro clauses met under server GC; contention clause not met; wks not run | do not wire; keep LinkedPool for its two users |
| 10 | matrix-f1-pgo-off | no | not run | run next (tier-on left a gap) |
| 11 | matrix-main | reduced | AMQP 1.0 lane A alloc repeats 12-09 within 9.1 B/msg | none |
| 12 | C1 (n11-shared vs n11-bcl) | free | Q1 "adopt" met in 7 of 8 transport-session cells | keep the pool on the three publishers |
| 13 | micro-p08 | no | not run | none |
| 14 | N27 | no | not run | none |
| 15 | micro-n26 | no | not run | none |
| 16 | micro-deadlinewait (N29) | no | not run | none |
| 17 | laneb-notifier | no | not run (BoxPool contention read from the matrix lane B runs instead) | none |
| 18 | C3, C4, C5, F10 | no | not run | none |
| 19 | Lane C | no | not run | none |
| 20 | matrix-f1-tier-off | no | not run | none |

## Method notes

- "Exact rule" verdicts are copied from `analyze-exact.md` per session. Pairs that analyze.py does not print (the `@11`
  runtime and build contrasts, n10-shared#2 vs n10-shared, n10-shared vs n10-bcl, n11-bcl vs n10-bcl) were computed for
  this document by importing `benchmarks/net11-runtime-async/analyze.py` and calling its own `compare_exact` on the
  session's `runs.jsonl` (same pairing by round, same floor, minimum and s2c cleaning). The implementation was checked by
  reproducing the C1 and C2 rows of the null session exactly. Those figures are marked "hand" below.
- HL = Hodges-Lehmann estimate of the paired effect (arm minus against), interval = exact Walsh interval at 95.3%
  (n = 7) unless stated. Percentages are the median of the per-pair ratios unless stated.
- Paths below are relative to `docs/performance/data/short-run-2026-12-10/` unless they start with `~/` or `benchmarks/`.

## 1. preflight

- Ran: yes, 76 s (`status.tsv:1`).
- Measured: steal max 0.0%, CPU pressure `some avg10` 0.0, I/O pressure max 0.18, fsync p50 1.054 ms, max 7.213 ms;
  host class dedicated; warning that the tree is dirty (`preflight.txt:3-4`).
- Rule: refuse when steal max > 1% or CPU pressure > 1; warn when fsync p50 > 2.4 ms.
- Verdict: rule met. The fsync maximum (7.2 ms) is above the smoke's 2.3 ms; the rule does not use the maximum.
- Action: none. The dirty tree is recorded as `159cd63+dirty`.

## 2. analysis

- Ran: yes, 66 s, status "failed", exit 1 (`status.tsv:8`, `timeline.txt`).
- Measured: every report was written (`~/quiet-host-runs/20261210-2341-short/logs/analysis.log`). The only failing check is
  `verify_arms` on f1-tier-on: `A|nats|3000|round|7|n10-shared: arm.json missing` (`f1-tier-on/verify-arms.txt`). That
  key has two attempts in `2-matrix/f1-tier-on/runs.jsonl`: attempt 1 (run 0045) ended `incomplete`, exit -6,
  `final: false`, and its console log holds the NATS teardown error "stream not found" (`NatsEndpoint.DisposeAsync`,
  `benchmarks/Outbox.Comparisons/TransportEndpoints.cs:154`); attempt 2 (run 0051) completed and is the final run.
  micro.py exited 2 for P09 (`analysis.log`), which `run-quiet-host.sh:816` accepts; it did not cause the failure.
- Rule: fails on a verifier mismatch (`run-quiet-host.sh:663-768`).
- Verdict: rule triggered by a false alarm; the analysed data are complete.
- Action: harness: `verify_arms.py` should skip non-final attempts; NATS teardown should treat "stream not found" as
  deleted. No rerun of the step is needed.

## 3. matrix-servergc

- Ran: reduced as planned: lanes A and B, arms n10-bcl, n10-shared, n11-bcl, n11-shared plus n10-shared#2, all three
  transports, `DOTNET_gcServer=1`, DATAS left on; 61 min, 232 runs (`servergc/verify-arms.txt`). 7 clean pairs per cell
  except the Dekaf A/A label (6).
- C1 (exact rule, `servergc/analyze-exact.md:16-34`, Q1 at `:174-176`): lane A alloc -272.51 B/msg [-279.47, -266.24]
  (AMQP 1.0), -200.62 [-209.62, -188.64] (Dekaf), -115.38 [-154.28, -88.68] (NATS), all 7/7, p 0.016. Lane A CPU and
  throughput: no move on any transport. Lane B p99: no move. Lane B Dekaf gen0 +7.00 [+4.00, +13.50] (+5.0%) and GC pause
  +2.19 ms [+0.89, +7.11] (+2.1%), both 7/7 and flagged REGRESSES, while lane B allocation fell 426.79 B/msg (7/7). Q1:
  adopt (AMQP 1.0, NATS), do not adopt (Dekaf, guard rails gen0 and GC pause).
- Reading of the Dekaf guard trip: gen0 and GC pause have a minimum effect of 0 in analyze.py, so any 7/7 sign with a
  small HL above half the floor trips them. The null session tripped the GC-pause guard on identical builds (+0.40 ms,
  +1.4%, 7/7; `null/analyze-exact.md:173`). Under server GC with DATAS, Dekaf lane B gen0 per run is 44 to 135 for
  n10-bcl and 81 to 147 for n10-shared#2 (hand dump of `runs.jsonl`), so the gen0 budget varies by run. The two C1
  arms themselves are not bimodal (n11-bcl 125 to 143, n11-shared 138 to 147), so bimodality explains the noisy n10
  pairs, not the C1 cell directly. Verdict for this cell: inconclusive; the regression is in GC counts while allocation
  falls, which points at DATAS budget adaptation rather than the pool.
- C2 under server GC (`servergc/analyze-exact.md:44-75`): AMQP 1.0 lane A CPU +3.48 µs/msg (+4.9%, 6/7) and lane B CPU
  +36.82 (+6.0%) REGRESS; Dekaf lane A CPU -2.62 (-4.4%) improves, lane B gen0 +9.5 regresses; NATS lane A CPU +23.16
  [+3.03, +48.51] (+19.6%, 6/7), lane B CPU +77.45 [+65.63, +88.14] (+9.4%, 7/7), gen0 +5.5, GC pause +3.63 ms all
  REGRESS; NATS lane B p99 +0.97 ms (+12.3%, 6/7) is "no move" only because of the 2 ms minimum. NATS commits per message
  rise from 1.116 to 1.277 (`servergc/reanalyze-s2c.md`, section 3), so part of the lane B cost is more commits.
- Production pair n10-shared vs n10-bcl (hand, exact rule): lane A alloc -290.68 (AMQP 1.0), -236.39 (Dekaf), -127.10
  (NATS) B/msg, all 7/7, p 0.016; lane A CPU no move; Dekaf lane A throughput -545.88 msg/s (-3.6%, 1+/6-, p 0.047)
  flagged REGRESSES, which is the same size as the A/A move below and is not read as a finding.
- A/A n10-shared#2 vs n10-shared (hand): 1 of 24 testable cells moves: Dekaf lane A throughput +566.89 msg/s
  [+336.44, +791.56] (+3.9%, 7/7). Identical code, so this is a false positive of the throughput metric.
- Lane B baselines at the target rate (undisturbed medians, `servergc/reanalyze-s2c.md` section 3; AMQP 1.0 and NATS at
  3,000 msg/s offered, Dekaf at its configured 1,500; 0 screen failures in any arm):

  | Transport | Arm | alloc B/msg | CPU µs/msg | p99 ms | commits/msg |
  | --- | --- | --- | --- | --- | --- |
  | amqp10 | n10-shared | 31,881 | 704.8 | 14.61 | 1.334 |
  | amqp10 | n11-shared | 31,558 | 749.9 | 14.68 | 1.432 |
  | dekaf | n10-shared | 29,169 | 691.0 | 10.90 | 0.666 |
  | dekaf | n11-shared | 29,080 | 675.3 | 10.93 | 0.666 |
  | nats | n10-shared | 35,035 | 832.5 | 9.24 | 1.116 |
  | nats | n11-shared | 34,899 | 909.7 | 10.28 | 1.277 |

  Against workstation GC (main, AMQP 1.0 n10-shared): lane B gen0 about 97 against 41 per run and GC pause about 80 ms
  against 40 ms (hand dump), with p99 14.6 against 14.2 ms. Lane B disturbed share under s2c: 14 of 124 runs (11%).
- Rule: exact rule on C1 and C2; lane B via the reanalyze 2b model; production pair by hand.
- Verdict: C1 rule met for AMQP 1.0 and NATS; Dekaf inconclusive (guard trip with zero minimum effect, DATAS on). C2
  recorded. Baselines recorded for the 3,000 events/s plan.
- Action: none on the library: Stage 1 stays as merged. Rerun Dekaf lane B under server GC with
  `DOTNET_GCDynamicAdaptationMode=0` and give gen0 and GC pause a non-zero minimum in analyze.py before reading the
  Dekaf guard again.

## 4. C2: n11-shared vs n10-shared

- Ran: free, from matrix-main (AMQP 1.0, lanes A and B), f1-rollforward and f1-tier-on (Dekaf and NATS, lane A), and
  servergc (all, lanes A and B). 7 pairs each.
- Measured, lane A CPU µs/msg (exact rule):

  | Session | AMQP 1.0 | Dekaf | NATS |
  | --- | --- | --- | --- |
  | main (wks, 2 s warm-up) | +2.34 [-5.82, +4.13], no move (`main/analyze-exact.md:45`) | - | - |
  | f1-rollforward (wks, 2 s) | - | -2.89 [-4.79, -1.60] (-5.8%), improves (`:54`) | +23.50 [+5.89, +43.12] (+15.7%), REGRESSES (`:63`) |
  | f1-tier-on (wks, 10 s) | - | -3.14 [-4.47, -1.43] (-6.6%), improves (`:54`) | +9.17 [+4.80, +20.82] (+12.9%), REGRESSES (`:63`) |
  | servergc (srv, 2 s) | +3.48 [+1.31, +5.10] (+4.9%), REGRESSES (`:49`) | -2.62 [-4.59, -0.65] (-4.4%), improves (`:58`) | +23.16 [+3.03, +48.51] (+19.6%), REGRESSES (`:67`) |

  Lane A alloc: no move anywhere (largest +22.05 B/msg, NATS tier-on, below the 25 B minimum). Dekaf lane A throughput:
  -1008.39 msg/s (-6.9%, 0/7 up) REGRESSES in tier-on, no move in rollforward (-3.1%) and servergc (-1.6%).
  12-09 for reference: NATS +10.5 (shared) and +7.4 (BCL) µs/msg, Dekaf CPU -4.0%, throughput -7.3%.
- Rule: exact rule. Lane A CPU covers about 0.5 s per NATS run; lane B CPU across runtimes is confounded by commits per
  message.
- Verdict: rule met (regression) for NATS lane A CPU in all three sessions that have NATS; AMQP 1.0 lane A CPU moves only
  under server GC. Replicates 12-09.
- Action: none on the code. L5 stays "do not add a net11.0 target"; document the .NET 11 runtime cost for net10 library
  users on .NET 11 hosts. Cause analysis continues in rows 6, 8 and 10.

## 5. matrix-null

- Ran: reduced as planned: lanes A and B, NATS and Dekaf, five labels that all run the same n10-shared build
  (`2-matrix/null/session.json`: `nullSession: true`, one arm directory), 47 min, 164 runs.
- Measured (analyze.py, `null/analyze-exact.md:186`): 36 cells (C1 and C2 x 2 transports x 9 metrics), 28 testable,
  1 move: Dekaf lane B GC pause, C1, +0.40 ms [+0.10, +0.73] (+1.4%, 7/7, p 0.016), flagged REGRESSES because the GC
  pause minimum is 0 (`:173`). The plan's 54 cells assume three contrasts; analyze.py prints two.
- Measured (hand, all five label pairs: C1, C2, n10-shared#2 vs n10-shared, n11-bcl vs n10-bcl, n10-shared vs n10-bcl):
  90 cells, 70 testable, 2 moves (2.9%):
  - the GC-pause cell above;
  - n10-shared vs n10-bcl, NATS lane A throughput +1657.21 msg/s [+36.62, +4373.08] (+9.0% by HL, 6/7, p 0.047),
    flagged "improves".
  Lane A alloc: 0 moves (all |HL| <= 7.9 B/msg). Lane A CPU: 0 moves. Lane B p99: 0 moves (all |HL| <= 0.53 ms).
- Rule: any move in lane A alloc, CPU or throughput, or lane B p99, is a finding; other lane B cells about 5% expected.
- Verdict: the overall rate (2.9%) is within the about 5% expected. One finding: a lane A throughput move between
  identical builds. Together with the servergc A/A Dekaf throughput move (row 3) and the f1-rollforward NATS build
  contrast throughput "improves" (+3.2%, row 8), lane A throughput moves 3 times where no effect exists. The NATS lane A
  throughput floor is about 950 msg/s against a 3% minimum of about 550, and its intervals span thousands of msg/s.
  Lane A allocation and CPU verdicts show no false moves.
- Action: none on the library. Harness: raise the lane A throughput minimum (for example to the floor, or 10%) or treat
  lane A throughput as informational; give gen0 and GC pause a non-zero minimum (`analyze.py:56-57`). Single-session
  alloc and CPU verdicts can be trusted. The rate holds for workstation GC and 2 s warm-up only.

## 6. matrix-f1-tier-on

- Ran: yes, full: six f1 arms plus n10-shared#2, lane A, NATS and Dekaf, `OUTBOX_COMPARISON_MIN_WARMUP_SECONDS=10`; 53 min,
  101 runs (one retried, see row 2).
- Runtime contrast (hand, exact rule, lane A CPU µs/msg):

  | Transport | Builder | HL | Walsh interval | Signs | Rel. | 12-09 lower bound | Upper bound below it? |
  | --- | --- | --- | --- | --- | --- | --- | --- |
  | NATS | shared (n10-shared@11 - n10-shared) | +10.00 | [+6.85, +14.67] | 7+/0- | +12.5% | +4.8 | no |
  | NATS | BCL (n10-bcl@11 - n10-bcl) | +10.08 | [+8.80, +11.76] | 7+/0- | +13.0% | +5.0 | no |
  | Dekaf | shared | -3.25 | [-5.56, -1.48] | 0+/7- | -5.4% | - | (improves) |
  | Dekaf | BCL | -1.39 | [-3.51, +0.60] | 2+/5- | -2.2% | - | (no move) |

  Even the lower bounds (+6.85, +8.80) lie above the 12-09 lower bounds. Burst-robust statistics agree: C2 NATS
  (n11-shared - n10-shared) with the per-run minimum sample +8.08 [+4.78, +11.44] and non-burst median +9.09
  [+5.77, +12.50]; n11-bcl - n10-bcl +11.27 [+8.32, +14.96] and +12.26 [+9.03, +17.38] (`f1-tier-on/reanalyze-s2c.md:142-150`).
  Runtime contrast, Dekaf lane A throughput: -1039.44 msg/s (-7.4%, 0/7) shared and -1204.21 (-9.0%, 0/7) BCL, both
  REGRESS; NATS throughput no move.
- Build contrast (hand): n11-shared - n10-shared@11 and n11-bcl - n10-bcl@11: no move in any of 12 cells (NATS CPU +0.45
  [-3.87, +5.95] shared, +1.36 [-0.28, +12.87] BCL; Dekaf CPU +0.31, -0.90).
- Warm-up check (console logs of the final lane A runs): 25 "reached its 20 s cap" lines. 19 say "JIT still
  compiling": 15 on the NATS batch-1 cell (in n10-shared 2, n10-shared@11 3, n10-shared#2 3, n11-shared 3, n11-bcl 3,
  n10-bcl@11 1) and 4 on the NATS batch-100 cell (n10-shared#2 2, n10-bcl 1, n10-shared@11 1). 6 say "JIT quiet" (NATS
  batch-100 5, Dekaf batch-100 1). The decision cell is batch 100.
- JitMethods in the measured batch-100 samples: never 0 for a run. Summed over the five samples of a round run: NATS 20
  to 578, Dekaf 34 to 444, in .NET 10 and .NET 11 arms alike (n10-shared NATS 110 to 305; n10-shared@11 NATS 69 to 520).
  By sample index the JIT sits in sample 2 (median 111 methods NATS, 227 Dekaf; 1 of 49 NATS and 0 of 49 Dekaf runs
  with 0 there) and sample 0 (median 28 and 32); samples 1, 3 and 4 are 0 in most runs. The lane A CPU bursts sit in
  sample 2 as well (32 of 35 NATS bursts, 47 of 49 Dekaf; `f1-tier-on/reanalyze-s2c.md:134-135`). Median JIT time per
  sample is 0 ms (NATS) and 0.08 ms (Dekaf) against a median sample length of 114 ms and 143 ms.
- Rule: closed only if the Walsh upper bound is below +5.0 (BCL) / +4.8 (shared) µs/msg, no "20 s cap ... JIT still
  compiling" line, and sample JitMethods = 0.
- Verdict: rule not met on all three clauses. The first clause fails in the direction that matters: the NATS runtime
  cost is present after a 10 s warm-up, at the same size as with 2 s. The JIT clauses also fail, but the JIT activity is
  the same in .NET 10 and .NET 11 arms and the burst-free statistics give the same gap, so leftover tiering does not
  explain the gap.
- Action: F1 stays open as a runtime cost. Do not make 10 s the lane A warm-up default on the strength of this session
  (it did not change the answer and cost 53 against 18 min). Next: matrix-f1-pgo-off, then the N1 `perf` profile. The
  repeated sample-2 JIT burst is a harness item to explain (it appears in every run of both F1 sessions).

## 7. package

- Ran: yes, 29 s (`status.tsv:9`).
- Measured: `MANIFEST.md` written, archive `20261210-2341-short.tar.gz` with sha256 above (367 MB per the 12-11
  handover; size not re-measured here).
- Rule: none. Verdict: done. Action: none.

## 8. matrix-f1-rollforward

- Ran: reduced as planned: lane A only, NATS and Dekaf, six f1 arms plus n10-shared#2, 2 s warm-up; 18 min, 100 runs.
- Runtime contrast (hand): NATS CPU +13.78 [+6.26, +33.65] (+16.3%, 7/7) shared and +9.11 [+5.48, +33.18] (+12.4%,
  7/7) BCL, both REGRESS. Dekaf CPU -3.58 (-5.8%) shared and -2.34 (-3.8%) BCL, both improve; Dekaf throughput -1179.88
  msg/s (-7.8%, 0/7) BCL REGRESSES, shared -811.54 (-5.4%, 1/7 up) no move; NATS BCL throughput -1722.57 (-10.6%, 0/7)
  REGRESSES.
- Build contrast (hand): 11 of 12 cells no move; NATS BCL throughput +580.65 [+1.08, +1771.07] (+4.0%, 6/7, p 0.031)
  "improves", read as a throughput false positive (row 5). NATS shared CPU +4.54 [-11.39, +34.89], no move.
- Expectation (evaluator's guess): NATS gap in the runtime contrast, Dekaf in the build contrast. Measured: both in the
  runtime contrast. The `@11` arms run the net10 build, so they load Dekaf's net10 asset; the Dekaf throughput drop is
  therefore not caused by Dekaf's `lib/net11.0` runtime-async asset.
- Rule: exact rule; `@11` contrasts by hand. The BCL contrasts are not order-balanced (`matrix.py:61-63`).
- Verdict: rule met for "gap in the runtime contrast"; build contrast shows nothing.
- Action: keep `OutboxTargetFramework=net10.0`, no multi-targeting. Do not add the planned Dekaf note about its net11
  asset; if a Dekaf note is written, it describes a .NET 11 runtime effect. Same-night 2 s reference for tier-on: NATS
  CPU +13.78 / +9.11 at 2 s against +10.00 / +10.08 at 10 s.

## 9. micro-p09

- Ran: reduced: server GC only, Threads 1, 4 and 8, all four arms, 10 rounds; 12 min. BDN found 120 benchmarks
  (3 thread counts x 4 arms x 10 rounds; `1-micro/p09-srv/bdn.log:3`), so the thread filter worked. micro-p09-wks did not
  run (`timeline.txt`).
- Measured (`micro-p09-srv.md:83-88`):
  - Threads=1: LinkedPool 8.9 ns against Control 19.6 ns, faster by 54.4% (+54.3 to +54.6%), 10/10; LockStack 1.6%,
    no difference shown.
  - Threads=4: LinkedPool 135.1 ns against 335.0 ns, faster by 59.4% (+44.6 to +62.6%), 10/10; LockStack 346.2 ns,
    worse by 7.1%, ahead in 2 of 10, no difference shown.
  - Threads=8: LinkedPool 485.3 against 1,197.9 ns, faster by 59.1%, 10/10; LockStack worse by 15.8%.
  - A/A (`micro-p09-srv.md:96-98`): Threads=1 0.995 to 1.002; Threads=4 0.989 to 1.438 (median -11.1%); Threads=8
    0.837 to 1.257. Threads=4 and 8 are labelled "oversubscribed: not judged", which is the harness not passing
    `processors` (`micro.py:490`); 20 logical processors cover 5 and 9 threads. Suggested host threshold 23.6% (`:100`).
- End-to-end contention (hand, from `report.boxPools` of the final lane B round runs of main, null and servergc, shared
  pools only): in the measured window (afterFinal minus afterWarmup) 3 contended rents of about 140,000 in one arm
  (main n10-shared#2, 0.0021%) and 0 in every other arm; over the whole run including warm-up (afterFinal) 0.003% to
  0.033% (maximum servergc NATS n10-shared#2, 47 of 143,500).
- Rule (brief `linkedpool-decision-brief-2026-12-09.md:248-259`): (1) faster at Threads=4 by the micro.py rule with the
  A/A arm moving less than the gain, faster or level at Threads=1, under both GC modes; (2) LockStack beaten at
  Threads=4; (3) end-to-end `contended / rented` well above 0.024%, about 1% or more, or a lane CPU row beyond noise.
- Verdict: clause 1 met under server GC (59.4% gain against a worst A/A round of 43.8%, smallest LinkedPool round
  44.6%, so the margin is narrow; level-or-faster at Threads=1 met), not run under workstation GC; clause 2 met
  (LinkedPool 135 ns against LockStack 346 ns); clause 3 not met (0.002% measured, at most 0.033% over the whole run,
  against about 1%). Overall: not met.
- Action: do not wire LinkedPool into `BoxPool<TBox>` or the waiter pools. Keep it for `AsyncWakeEvent` and
  `DeadlineWait` and drop "delete in 0.2.0" (the delete condition, level or slower, is not met either). A workstation GC
  run cannot change the outcome because clause 3 fails; the owner can amend the brief instead of adding the step.

## 10. matrix-f1-pgo-off

- Ran: no (not in `--short`, `timeline.txt`). Plan: run as a second `--only matrix-f1-pgo-off` if tier-on still shows a
  gap. Tier-on does (row 6), so this is the next F1 step.

## 11. matrix-main

- Ran: reduced: lanes A and B, AMQP 1.0, four arms plus n10-shared#2, lane C dropped; 22 min, 85 runs. 7 clean lane B
  pairs per arm except n11-bcl (6).
- Measured: C1 lane A alloc -271.37 B/msg [-276.68, -266.12] (7/7, p 0.016; `main/analyze-exact.md:12`). 12-09 C1
  AMQP 1.0: -262.24 B/msg (median paired effect, plan rule; `net11-runtime-async-results-2026-12-09-tables.md:16`).
  Difference 9.1 B/msg. Other sessions against 12-09 (-262.24 / -201.46 / -114.05, `:16,25,34`): servergc AMQP 1.0
  -272.51 (10.3), Dekaf -192.68 / -195.62 / -200.62 (8.8 / 5.8 / 0.8), NATS -97.05 / -101.08 / -115.38 (17.0 / 13.0 /
  1.3) for rollforward / tier-on / servergc. The 12-09 figures are medians and these are HL; NATS lane A alloc has a
  floor of 9 to 20 B/msg.
  C2 lane A: no move (alloc +4.69, CPU +2.34). Lane B C2 CPU +30.99 µs/msg (+4.4%) REGRESSES (`:50`); lane B
  disturbed share 14 of 49 runs (29%; `main/reanalyze-s2c.md` section 1) against 21 of 68 (31%) on 12-09. A/A (hand):
  0 of 7 testable cells move. Production pair (hand): lane A alloc -298.15 B/msg (7/7).
- Rule: exact rule per comparison and transport; expectation "lane A alloc repeats 12-09 within about 10 B".
- Verdict: met for AMQP 1.0 in this session (9.1 B/msg). Across sessions, AMQP 1.0 and Dekaf stay within about 10 B/msg;
  NATS rollforward and tier-on differ by 13 to 17 B/msg, inside the NATS noise floor. No sign flip.
- Action: none.

## 12. C1: n11-shared vs n11-bcl

- Ran: free, from main, f1-rollforward, f1-tier-on and servergc.
- Measured, lane A alloc B/msg (all 7/7, p 0.016): AMQP 1.0 -271.37 (main), -272.51 (servergc); Dekaf -192.68
  (rollforward), -195.62 (tier-on), -200.62 (servergc); NATS -97.05, -101.08, -115.38 (`*/analyze-exact.md` C1 tables).
  Relative: -0.8% (NATS) to -2.4% (AMQP 1.0) in lane A; lane B whole process -0.3% to -1.4% where it moves. No lane A
  CPU or throughput move in any session; no lane B p99 move.
- Rule: Q1 "adopt": allocation moves down under the exact rule, HL saving >= 50 B/msg and above the noise term, no guard
  regression.
- Verdict: met in 7 of 8 transport-session cells. Not met for Dekaf under server GC (guard trip, inconclusive, see row 3).
- Action: none. The shared pool stays on the three publishers (`OutboxPublisherBuilder=Shared`).

## 13. micro-p08

- Ran: no (not in `--short`). Allocation was settled by the smoke (101 B to 3 B per wake); time on Linux stays a one-round
  smoke reading.

## 14. N27

- Ran: no. Not wired: needs a `micro_filters` case and steps (plan section 3); micro.py gives it no verdict.

## 15. micro-n26

- Ran: no (not in `--short`). It cannot close D1 toward option C without a lane row and a library build with
  `OwnSendLock`; D1 closes as option A (`SemaphoreSlim`) without it.

## 16. micro-deadlinewait (N29)

- Ran: no (not in `--short`). Shipped on allocation (201 B to 97 B per send in the smoke); time on Linux remains one smoke
  round.

## 17. laneb-notifier

- Ran: no (not in `--short`; plan: redundant with matrix-main lane B). The BoxPool contention it was meant to read is
  available from the matrix lane B reports (row 9).

## 18. C3, C4, C5, F10

- Ran: no. The runtime-async arms (ra-keep, ra-all, ra-keep-pubra) were dropped from the short profile; these rows are
  "no data" in every `analyze-exact.md`. Runtime async stays off; the 12-09 numbers stand.

## 19. Lane C

- Ran: no (dropped from matrix-main in `--short`). Explanatory only.

## 20. matrix-f1-tier-off

- Ran: no (not in `--short`). Not a production setting; only after pgo-off.

## Caveats

- Lane B disturbances. Under rule s2c, 14 of 49 lane B runs in main (29%), 18 of 92 in null (20%; Dekaf 10%, NATS 28%)
  and 14 of 124 in servergc (11%) were disturbed (`*/reanalyze-s2c.md`, section 1). The 12-11 handover attributes them
  to WSL virtual-disk (vhdx) fsync stalls on Postgres COMMIT; the reports show a failed-run median of 1.3 to 3.9 ms per WAL sync
  (maximum 13.7 ms) against a 0.8 ms session median. Retries gave 7 clean pairs in every lane B cell except main AMQP 1.0 n11-bcl and the
  servergc Dekaf A/A label (6 each). Lane B p99 and CPU remain leads until a native Linux host runs them.
- Kafka broker. The container logs hold "Unable to send a heartbeat because the RPC got timed out" lines: 15 in the null
  session (at 23:40, 23:42, 23:43, 23:46, 23:50, 23:53 and 23:58 UTC, that is 00:40 to 00:58 local), 14 in tier-on,
  10 in servergc, 2 in rollforward, 0 in main (`~/quiet-host-runs/20261210-2341-short/logs/containers-matrix-*.log`;
  container times are UTC). The four Dekaf lane B screen failures of the null session each dropped 1,150 to 1,210
  offers (`null/reanalyze-s2c.md:43-46`). This is the test setup, not the library.
- Harness false alarms. (1) `verify_arms` counted the non-final, crashed attempt 0045 of f1-tier-on (row 2); its retry
  0051 is the analysed run. (2) micro.py exits 2 because the other micro items were not run; `run-quiet-host.sh:816`
  accepts exit 2, so it did not cause the "failed" status.
- micro.py marks P09 Threads=4 and 8 A/A as "oversubscribed: not judged" because `processors` is not passed
  (`micro.py:490`); the A/A spread was read by hand.
- analyze.py has no `@11`, A/A or production-pair rows; those figures are hand-computed with analyze.py's own
  `compare_exact` (method notes). The in-round A/A table is empty in every session (phase "aa" is never written).
- servergc ran with DATAS on; all F1 sessions ran workstation GC, so the runtime vs build split exists only for
  workstation GC.
- The working tree was dirty at 159cd63; the arm builds match the arm table in every session (`*/verify-arms.txt`).
