# Handover 2026-11-22: ProtoPromise runs on a cloud VM and the noise investigation

What was run for the ProtoPromise evaluation on a shared cloud VM, what it showed, why this host cannot decide time,
and what would. The evaluation itself is
[performance/protopromise-evaluation-2026-11-22.md](performance/protopromise-evaluation-2026-11-22.md); its section
"Cloud VM, three rounds of P01 to P06" holds the full tables. The run guide is
[performance/protopromise-benchmarks-guide.md](performance/protopromise-benchmarks-guide.md).

## Host

Shared cloud VM under KVM: Intel Xeon 2.10 GHz, 4 logical cores (one thread per core), 15 GB, Linux 6.18, .NET 10.0.15,
BenchmarkDotNet 0.15.8, workstation concurrent GC. No cpufreq control and no PMU exposed to the guest (no
`arch_perfmon`), so neither the frequency nor hardware counters are available. Host class `shared`.

## 1. Three rounds of P01 to P06 (a lead)

`MICRO_FILTER='Princz.Outbox.Benchmark.Micro.P0*' OUTBOX_MICRO_ROUNDS=3 bash ci/micro-measure.sh`, no processor mask:
243 cases in 29.6 minutes, no failure, no arm tripped its outcome check. `micro.py` reads every row "not measured"
(5 rounds needed) and suggests a 61.6% threshold for this host (twice the worst A/A median gain, 30.8%).

Allocation (deterministic, the same in every round):

- P01: the promise arms remove the pool miss, 133 B per message at 16 in flight and 147 B at 64, pending.
- P03: the two publisher layers go from 280 B to 0 B; 210 B remain with only the inner layer a promise.
- P05: 410 B to 144 B per delivery at 16 deliveries; nothing changes at 1.
- With one call in flight nothing is saved in any item.
- P04 did not show the cross-thread penalty it was written for: `Control` allocates the same as in P01 on this host.
  The 24-core workstation is not measured.

Time, per-round ratios against the A/A spread:

- No arm that stands for an adoption (`PromiseFlowingContext`, `PromiseAsValueTask`) reads beyond the A/A spread.
- Leaning slower, to watch in a quiet run: `PromiseFlowingContext` in P04 at 1 in flight (1.23 to 1.31 against A/A 1.03
  to 1.09) and in P05 at 16 deliveries (1.10 to 1.40 against 0.87 to 0.97).
- P02 confirmed in direction: 3.3 to 3.9 times slower, 5.9 to 7.3 times with the token conversion (86 B).
- P06 is the strongest time lead: ProtoPromise's `AsyncLock` at 0.59 to 0.65 of DotNext's lock uncontended and 0.33
  to 0.60 with 15 waiters, every round, no extra allocation; still not beyond the host's worst A/A ratio (0.63).
  `SemaphoreSlim` is also ahead but allocates 1,321 B per queue of 15.

## 2. Noise investigation

Short probes of `Control` arms only, the micro schedule (6 warm-up, 12 measured iterations of 250 ms). Raw output was
kept outside the repository and is not committed.

| Probe | Result |
| --- | --- |
| Steal and iowait during a run (`/proc/stat`) | steal 0.2 to 0.5%, nothing else busy on the VM |
| P04 and P06 `Control` unpinned, then the benchmark pinned to cores 2 and 3 (`--affinity 12`) with every other process moved to cores 0 and 1 | in-process CV 3.6 to 9.6% unpinned, 9.1 to 12.8% pinned: no reduction |
| P01 and P06 `Control`, 3 launches per case | launch medians of the same code 13 to 44% apart, in-process CV 10 to 18% |
| The same with `DOTNET_TieredPGO=0` | launch medians 18 to 48% apart: not the PGO |
| The same case an hour apart | P01 `InFlight` 16 pending `Control` about 130 ns in the three-round run, 123 to 172 ns in the probe |

Conclusion: the noise is the physical host under the VM (neighbours, memory bandwidth, frequency), seen as process-to-
process speed modes and drift over time. Nothing inside the guest removes it: not pinning, not more launches, not the
JIT settings. Only allocation and gaps of several times (P02) can be read on this kind of host.

## 3. What would reduce the noise, best first

1. **Count instructions instead of time on a host that exposes the PMU**: BenchmarkDotNet's hardware counters on the
   Windows workstation (ETW, administrator), or `perf stat -e instructions` on bare-metal Linux. Instructions retired
   barely move with host noise and answer "does the promise path do less work", beside the exact allocation figures.
2. **Interleave `Control` and the candidate in one process** (A, B, A, B iterations), which cancels the speed mode of
   the process and the drift. It needs a change to the micro harness, since BenchmarkDotNet gives every case its own
   process. `PromiseFlowingContext` would still need its own process (the switch is process-wide and one-way); whether
   `Control` can run after the switch without being affected is not checked.
3. **A quiet host**, as the guide says: the CI runner, a dedicated Linux host with isolated cores, or the workstation
   prepared by `benchmarks/Outbox.Micro/windows-host.md`.
4. **More rounds on this host** narrow the median only: about ten rounds might show 20% or more, enough for P02 and
   perhaps P06, not for P01, P03 and P04.

## Found on the way, not changed

- BenchmarkDotNet's default build timeout (120 s) is too short for this solution on a cold build with analyzers: the
  first probe failed with "Build Error" and no error line. `ci/micro-measure.sh` passes `--buildTimeout 600`; the
  guide's dry-run and server-GC commands do not.
- P02 and P06 have no A/A arm (`ControlAgain`). P06 needs one most, because its lead is the one time result of interest. (Added since; the workstation run and the reserved-cores run in the evaluation doc have it.)

## Not run, not checked

- Ten rounds on a quiet host, the server-GC repeat of P01 and P04, the 24-core workstation.
- Instruction counts: this VM has no PMU.
- Whether awaiting ProtoPromise's `AsyncLock` from a BCL `async` method needs the flowing-context switch.

## Next steps (the owner's choice)

- Add `ControlAgain` to P06 (and P02), then either build the in-process interleaved A/B (point 2 above) or add an
  instruction-count job for the workstation (point 1).
- Run the guide's ten rounds on a quiet host.
