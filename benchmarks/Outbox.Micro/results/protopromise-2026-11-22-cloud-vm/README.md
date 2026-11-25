# ProtoPromise P01 to P06 on a cloud VM, 2026-11-22 (raw results)

The raw output behind [handover-2026-11-22-protopromise-runs.md](../../../../docs/handover-2026-11-22-protopromise-runs.md)
and the section "Cloud VM, three rounds of P01 to P06" of
[protopromise-evaluation-2026-11-22.md](../../../../docs/performance/protopromise-evaluation-2026-11-22.md). A lead:
the host (shared KVM VM, 4 cores, Intel Xeon 2.10 GHz, Linux, .NET 10.0.15, BenchmarkDotNet 0.15.8) cannot decide time.

- `three-rounds/`: `MICRO_FILTER='Princz.Outbox.Benchmark.Micro.P0*' OUTBOX_MICRO_ROUNDS=3 bash ci/micro-measure.sh`.
  `micro-report.md` is `micro.py report ... --host-class shared`; the full BenchmarkDotNet JSON and GitHub reports per
  class; `environment.txt`; `micro.log.gz` is the run's log.
- `probes/`: the noise probes, `Control` arms only, the micro schedule.
  - `base`, `pinned`: P04 and P06, one launch, unpinned and then pinned (`--affinity 12`, every other process moved to
    cores 0 and 1).
  - `pgo`, `nopgo`: P01 and P06, three launches per case, default JIT and `DOTNET_TieredPGO=0`.
- `rounds.py`: prints the per-round candidate/control ratios, coefficients of variation and allocation:
  `python3 rounds.py three-rounds`.

Only the JSON and GitHub reports were kept; the HTML, CSV and AsciiDoc copies and the per-run BenchmarkDotNet logs were
left out.
