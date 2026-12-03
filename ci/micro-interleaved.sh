#!/usr/bin/env bash
# The interleaved pass: every arm of a case in one process, in shuffled blocks (Benchmarks/Micro/CounterRunner.cs), so a
# process's speed mode and the host's drift fall on every arm alike. That is what the noise investigation of 2026-11-22
# found makes time readable on a shared VM, where pinning, more launches and the JIT settings did not. With a CPU PMU it
# also counts instructions; without one it times alone. INTERLEAVED_LAUNCHES processes (default 2) show whether a
# result holds across code layouts; flowing-context arms run in a process of their own. INTERLEAVED_FILTER is a
# class-name prefix (default: every micro class); INTERLEAVED_LAUNCHES=0 skips the pass.
# Builds first; writes ./results/interleaved. A visible PMU can still refuse perf_event_open (perf_event_paranoid, a
# container's seccomp), so the runner itself opens its counters first, on no class; if that fails the pass times alone.
# Every launch runs; a failed build, case or launch then fails the script, after the CSVs and logs are written.
set -uo pipefail

locked() {
  if command -v flock > /dev/null 2>&1; then flock -o "${BENCHMARK_LOCK:-/tmp/outbox-benchmarks.lock}" "$@"; else "$@"; fi
}

locked dotnet build Princz.Outbox.Benchmark -c Release -p:RunAnalyzers=false -v minimal || exit 1
mkdir -p results/interleaved
dll=$(find Princz.Outbox.Benchmark/bin/Release -name Princz.Outbox.Benchmark.dll | head -1)
mode=--time-only
if ls -d /sys/bus/event_source/devices/cpu* > /dev/null 2>&1 \
    && dotnet "$dll" counters --filter "~probe" > /dev/null 2> results/interleaved/probe.log; then mode=; fi
echo "interleaved pass: ${mode:-with CPU counters} (perf_event_paranoid: $(cat /proc/sys/kernel/perf_event_paranoid 2>/dev/null || echo missing))" \
  | tee results/interleaved/mode.txt
status=0
for launch in $(seq 1 "${INTERLEAVED_LAUNCHES:-2}"); do
  locked dotnet "$dll" counters --filter "${INTERLEAVED_FILTER:-}" $mode > "results/interleaved/launch-$launch.csv" 2> "results/interleaved/launch-$launch.log" \
    || { status=1; echo "error: an interleaved case failed; see results/interleaved/launch-$launch.log."; }
  # Only classes with a FlowingContext arm run here (P01, P03, P04); the runner skips the rest before setting them up.
  locked dotnet "$dll" counters --filter "${INTERLEAVED_FILTER:-}" $mode --flowing > "results/interleaved/launch-$launch-flowing.csv" 2>> "results/interleaved/launch-$launch.log" \
    || { status=1; echo "error: an interleaved flowing-context case failed; see results/interleaved/launch-$launch.log."; }
done

exit "$status"
