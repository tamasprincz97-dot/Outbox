# ProtoPromise P01 to P06 on the Windows desktop, 2026-12-02 (runs 1 and 2)

Ryzen 9 9900X, Windows 11, commit `8c195a3` (`commit.txt`), started with `benchmarks/protopromise-desktop.sh` from an
administrator Git Bash, Docker Desktop quit and `wsl --shutdown` run. `timeline.txt` has the start and end of each run.
Runs 3 (ten timed rounds) and 4 (Ultra profiles) were still running when these files were committed.

- `1-interleaved/`: run 1, the interleaved pass in time-only mode, three launches, with `interleaved-report.md`.
- `2-etw/`: run 2, BenchmarkDotNet with ETW counters (`InstructionRetired`, `TotalCycles`, `BranchMispredictions`),
  three rounds, affinity mask 81920. The counts are in `results/*-report-full.json`; `micro-report.md` reads time and
  allocation only. The `.etl` traces (14 GB) are left out.

Nothing was run with a host-load record (`windows-host.ps1 record`).

## What they show (a lead, not a decision)

The instruction counts are steady: the A/A arm reads 0.98 to 1.03 in every round. Ratios are arm / `Control`.

| Item | Instructions | Time, run 2 | Time, run 1 |
| --- | --- | --- | --- |
| P06 ProtoPromiseAsyncLock | 0.45 to 0.50 | 0.49 to 0.53 | 0.53 to 0.56 |
| P02 ProtoTokenOnly / CancelationSourceToBcl | 2.5 / 5.2 | 4.0 / 7.5 | 4.1 / 10.8 |
| P01 AsyncPromise, not pending | 0.88 | 0.89 to 1.2 | 0.97 to 0.99 |
| P01 AsyncPromise, pending, InFlight 16 and 64 | 0.67 to 0.68 | 0.76 to 0.87 | 0.73 to 0.94 |
| P01 AsyncPromise, pending, InFlight 1 | 0.77 | 0.97 to 1.01 | 0.99 to 1.02 |
| P01 PromiseAsValueTask, pending | 0.88 to 1.02 | 0.97 to 1.40 | 1.18 to 1.39 |
| P03 PromiseLayers | 0.74 to 0.79 | 0.86 to 1.04 | 0.30 to 0.36 |
| P04 AsyncPromise | 0.78 to 0.89 | 0.90 to 1.02 | 0.37 to 1.00 |
| P05 PromiseAsValueTask | 0.92 to 0.99 | 1.06 to 1.17 | unreadable (A/A 0.74 to 1.20) |
| PromiseFlowingContext (P03, P05) | 0.91 to 1.09 | 1.05 to 1.25 | 1.09 to 1.20 |

- The promise arms retire fewer instructions on this host too, so the desktop does not do more work than the Linux VM;
  it turns less of the saving into time. Time follows where `Control` allocates (P01 at InFlight 16 and 64).
- P03 and P04 disagree between the runs. In the interleaved process `Control` of P03 reads 309 ns per operation, in
  BenchmarkDotNet 152 ns: the allocating arms seem to pay about twice their cost when every arm shares one process,
  probably in garbage collection. Not checked. Until it is, read run 1 only for arms that allocate as `Control` does.
- P06 and P02 agree with every earlier host.
