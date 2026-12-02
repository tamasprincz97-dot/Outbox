#!/usr/bin/env bash
# Hardware counters of the micro items, arms interleaved in one process (Benchmarks/Micro/CounterRunner.cs), into
# ./results/counters. First checks that the host exposes a CPU PMU to perf_event_open: a VM without one (no
# /sys/bus/event_source/devices/cpu*) cannot count instructions, and then this prints why and writes nothing else.
# COUNTERS_FILTER is the class-name prefix (default P0, the ProtoPromise items), COUNTERS_LAUNCHES the processes per
# mode (default 3), COUNTERS_BLOCKS the blocks per case (default 40).
set -uo pipefail

out=results/counters
mkdir -p "$out"
{
  echo "kernel: $(uname -r)"
  echo "cpu: $(grep -m1 'model name' /proc/cpuinfo | cut -d: -f2- | sed 's/^ //')"
  echo "logical cores: $(nproc)"
  echo "perf_event_paranoid: $(cat /proc/sys/kernel/perf_event_paranoid 2>/dev/null || echo missing)"
  echo "event sources: $(ls /sys/bus/event_source/devices 2>/dev/null | tr '\n' ' ')"
  echo "hypervisor flag: $(grep -qw hypervisor /proc/cpuinfo && echo yes || echo no)"
  echo "arch_perfmon flag: $(grep -qw arch_perfmon /proc/cpuinfo && echo yes || echo no)"
} | tee "$out/host.txt"

if ! ls -d /sys/bus/event_source/devices/cpu* > /dev/null 2>&1; then
  echo "pmu=absent: this runner exposes no CPU PMU, so instructions cannot be counted here." | tee -a "$out/host.txt"
  exit 0
fi
echo "pmu=present" | tee -a "$out/host.txt"

dotnet build Princz.Outbox.Benchmark -c Release -p:RunAnalyzers=false -v minimal || exit 1
dll=$(find Princz.Outbox.Benchmark/bin/Release -name Princz.Outbox.Benchmark.dll | head -1)
filter=${COUNTERS_FILTER:-P0}
blocks=${COUNTERS_BLOCKS:-40}
status=0
for launch in $(seq 1 "${COUNTERS_LAUNCHES:-3}"); do
  dotnet "$dll" counters --filter "$filter" --blocks "$blocks" > "$out/counters-normal-$launch.csv" 2> "$out/counters-normal-$launch.log" || status=1
  dotnet "$dll" counters --filter "$filter" --blocks "$blocks" --flowing > "$out/counters-flowing-$launch.csv" 2> "$out/counters-flowing-$launch.log" || status=1
done
python3 benchmarks/Outbox.Micro/counters.py report "$out"/counters-*.csv "$out/counters-report.md" || status=1
cat "$out/counters-report.md"
exit "$status"
