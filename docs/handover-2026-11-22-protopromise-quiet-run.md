# Handover 2026-11-22: ProtoPromise items on reserved cores, ten rounds and hardware counters

The run the first cloud VM could not give: P01 to P06 on an AMD EPYC VM that exposes the PMU, with the benchmark on
cores it has to itself, as ten BenchmarkDotNet rounds plus interleaved hardware counters. The full tables and the review
of every statement are in [performance/protopromise-evaluation-2026-11-22.md](performance/protopromise-evaluation-2026-11-22.md),
section "Reserved cores, ten rounds and hardware counters". The earlier run and the noise probes are in
[handover-2026-11-22-protopromise-runs.md](handover-2026-11-22-protopromise-runs.md).

## Host and preparation

- KVM guest, AMD EPYC, 4 logical cores, Linux 6.8, .NET 10.0.14, BenchmarkDotNet 0.15.8, workstation concurrent GC.
- `systemctl set-property --runtime` put `system.slice`, `user.slice` and `init.scope` on cores 0 and 1, and every IRQ
  went there too.
- The benchmark ran in `systemd-run --scope --slice=bench.slice -p AllowedCPUs=2-3`.
- The NMI watchdog was off, and fwupd, ModemManager, udisks2 and multipathd were stopped.
- `/proc/stat` showed cores 0 and 1 98% idle and 0.00% steal over 2.3 h.
- No cpufreq control and no `isolcpus` on this VM.

## What was run

- `MICRO_FILTER='Princz.Outbox.Benchmark.Micro.P0*' OUTBOX_MICRO_ROUNDS=10 bash ci/micro-measure.sh`: 840 cases,
  1 h 49 min, none failed. Worst A/A median gain 10.1%, so the suggested threshold is 20.2%.
- `Princz.Outbox.Benchmark counters` (new, `Benchmarks/Micro/CounterRunner.cs`), three launches of 40 blocks, normal
  and `--flowing` process. P04 was rerun after its fix, also three launches.

## Findings (a lead: one host, one run)

- Allocation is the same as on the Intel VM.
- At 16 and 64 in flight and pending, every promise arm (`PromiseAsValueTask` included) is 31 to 47% faster in every
  round and does 7 to 33% fewer instructions. `PromiseFlowingContext` meets the page's "worth it" criterion on this host.
- The two "leaning slower" rows of the first VM did not hold:
  - P04 `InFlight` 1: no difference.
  - P05 at 16 deliveries: 16% faster in every round.
- P02 is confirmed: 3.1 and 8.9 times slower.
- P06 is confirmed with its new A/A arm: ProtoPromise's `AsyncLock` takes 0.47 to 0.49 of DotNext's time and 0.36 to
  0.60 of its instructions.
- The flowing switch leaves `Control`'s instruction count within -2 to +2.5% (P01, P05).

## Changes in this branch (not committed)

- `ControlAgain` in P02 and P06.
- The `counters` mode: `CounterRunner.cs` and the `Program.cs` switch.
- `benchmarks/Outbox.Micro/counters.py`.
- P04's setup now resets its completer state (`_stop`, `_requested`, `_served`). BenchmarkDotNet's single setup
  behaves the same as before.
- Docs: the guide's counter section and `--buildTimeout 600`, the release-notes line, the evaluation section.

## Not run, not checked

- The 24-core workstation, server GC, and the end-to-end dispatch with promises.
- The share of the 133 to 147 B in a whole message's allocation.
- Whether awaiting ProtoPromise's `AsyncLock` from a BCL `async` method needs the switch.
- P04's completer-thread instructions.
- P03's normal-process instruction counts are GC-affected and were not used.

## Next steps (the owner's choice)

- Decide whether the per-message time gain changes the verdict, given the one-way, process-wide switch.
- Repeat on the workstation or the CI runner to turn this lead into a finding. A five-round workstation run (time and
  allocation, no counters) already exists, and where a call suspends it reads the promise arms slower, not faster. See
  "The workstation and the reserved-cores run against each other" in the evaluation. Instruction counts on the
  workstation (`MICRO_COUNTERS`, administrator shell) are the next measurement.
