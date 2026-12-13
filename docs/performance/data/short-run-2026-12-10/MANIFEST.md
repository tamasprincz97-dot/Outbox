# Quiet-host run 20261210-2341-short

- Script: benchmarks/run-quiet-host.sh, commit 159cd63f1822acd2fadb49a2ee983d92480e6177+dirty (ccr-695e1db2-i5wajc)
- Written: 2026-12-11T03:17:48+01:00; smoke: 0; short: 1; forced: 0; host class: dedicated; micro rounds: 10
- Host: Linux 6.18.33.1-microsoft-standard-WSL2, 20 logical processors, AMD Ryzen 9 9900X 12-Core Processor
- WSL: yes
- dotnet: default SDK 11.0.100; SDKs: 10.0.404 11.0.100 
- Runtimes: 10.0.15 11.0.0 
- Docker: 29.10.1

## Steps

| Step | State | Started | Ended | Seconds | Exit |
|---|---|---|---|---:|---:|
| preflight | done | 2026-12-10 23:41:17 | 2026-12-10 23:42:33 | 76 | 0 |
| micro-p08-wks | not run | | | | |
| micro-p08-srv | not run | | | | |
| micro-p09-wks | not run | | | | |
| micro-p09-srv | done | 2026-12-10 23:42:33 | 2026-12-10 23:54:37 | 724 | 0 |
| micro-n26-wks | not run | | | | |
| micro-n26-srv | not run | | | | |
| micro-deadlinewait-wks | not run | | | | |
| micro-deadlinewait-srv | not run | | | | |
| matrix-main | done | 2026-12-10 23:54:37 | 2026-12-11 00:17:00 | 1343 | 0 |
| matrix-null | done | 2026-12-11 00:17:00 | 2026-12-11 01:04:05 | 2825 | 0 |
| matrix-f1-rollforward | done | 2026-12-11 01:04:05 | 2026-12-11 01:22:07 | 1082 | 0 |
| matrix-f1-tier-on | done | 2026-12-11 01:22:07 | 2026-12-11 02:15:19 | 3192 | 0 |
| matrix-f1-pgo-off | not run | | | | |
| matrix-f1-tier-off | not run | | | | |
| matrix-servergc | done | 2026-12-11 02:15:19 | 2026-12-11 03:16:42 | 3683 | 0 |
| laneb-notifier | not run | | | | |
| analysis | failed | 2026-12-11 03:16:42 | 2026-12-11 03:17:48 | 66 | 1 |
| package | running | 2026-12-11 03:17:48 |  |  |  |

## Pending items: available or not yet

- B12 DeadlineWait micro: available (N29_DeadlineWait, steps micro-deadlinewait-*)
- B18 RuntimeAsyncWindowBenchmarks (D2's cause): not available yet (no class, or not in matrix.py's lane C filter)
- B23 task-like PooledValueTask probe: not available yet (an SDK 11 compile probe, not a timing item)
- N26 A/A arm: not available (N26 has no ControlAgain; micro.py judges it informational)
- Not in this programme, also waiting for a quiet Linux host: bash benchmarks/remaining-runs.sh o1|capacity

## Layout

- 0-preflight/: preflight.txt, host-info.txt, host-check.txt, hostprobe.csv and its summary, unittest.txt, unittest-micro.txt
- 1-micro/<item>-<wks|srv>/: BenchmarkDotNet artifacts (results/*-report-full.json), bdn.log, host-check.txt
- 2-matrix/<session>/, 3-laneb/notifier/: matrix.py sessions (session.json, runs.jsonl, matrix.log, laneA/B/C, arms/*/arm-check-*.json);
  the arm builds (arms/*/bin, arms/*/obj) are left out of the archive
- 4-analysis/: verify_arms, analyze.py (exact rule) and reanalyze.py (s2c) per session, micro.py reports, the lane B notifier table
- logs/<step>.log, status.tsv, timeline.txt
