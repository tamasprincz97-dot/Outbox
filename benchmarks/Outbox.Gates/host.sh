#!/usr/bin/env bash
# What the benchmark host is doing to the measurement, and the bare-metal settings that quiet it.
#   host.sh check     prints steal time, CPU pressure, governor, turbo, SMT and isolated cores; changes nothing
#   host.sh tune      bare metal only, as root: performance governor, turbo off, SMT off
#   host.sh restore   undoes tune: schedutil (or ondemand) governor, turbo on, SMT on
# Reserved cores are a boot setting, not something a script can switch: add `isolcpus=2-7 nohz_full=2-7 rcu_nocbs=2-7`
# to the kernel command line, then give the harness those cores with GATES_HARNESS_CPUS=2-7 (gates.py pins with taskset)
# and the containers the others with `docker update --cpuset-cpus 0-1 <container>`.
set -euo pipefail

cpufreq=/sys/devices/system/cpu
show() { if [ -r "$2" ]; then echo "$1: $(cat "$2")"; else echo "$1: not exposed (a virtual machine hides it)"; fi; }

check() {
  echo "== CPU"; nproc; grep -m1 'model name' /proc/cpuinfo || true
  echo "== Steal (st, last column) over five seconds: above 1 means a neighbour takes CPU time from this machine"
  vmstat 1 5 || true
  if command -v mpstat > /dev/null; then mpstat -P ALL 1 1; fi
  echo "== CPU pressure (some avg10 above 1 means runnable threads are waiting)"
  cat /proc/pressure/cpu 2> /dev/null || echo "not exposed"
  echo "== Frequency and topology"
  show "governor (want performance)" "$cpufreq/cpu0/cpufreq/scaling_governor"
  show "intel no_turbo (want 1)" "$cpufreq/intel_pstate/no_turbo"
  show "cpufreq boost (want 0)" "$cpufreq/cpufreq/boost"
  show "SMT (want off)" "$cpufreq/smt/control"
  show "isolated cores" "$cpufreq/isolated"
  show "nohz_full cores" "$cpufreq/nohz_full"
  # Latchkey runners are KVM guests without a virtual PMU: no "cpu" event source, so this says "not available" there.
  echo "== Instruction counter (perf stat -e instructions:u)"
  if [ -d /sys/bus/event_source/devices/cpu ]; then echo "hardware PMU: exposed"; else echo "hardware PMU: not exposed"; fi
  echo "perf_event_paranoid: $(cat /proc/sys/kernel/perf_event_paranoid 2> /dev/null || echo 'not exposed')"
  counted=""
  if command -v perf > /dev/null; then counted=$(perf stat -e instructions:u -- true 2>&1 || true); fi
  # Without a PMU perf still prints the event, as "<not supported>" or "<not counted>".
  if grep -q 'instructions' <<< "$counted" && ! grep -q '<not' <<< "$counted"; then echo "available"; else echo "not available"; fi
  echo "== Pinning"
  echo "harness CPUs: ${GATES_HARNESS_CPUS:-any}; services CPUs: ${GATES_SERVICES_CPUS:-any}"
}

set_all() { for file in $1; do [ -w "$file" ] && echo "$2" > "$file"; done; return 0; }

tune() {
  [ "$(id -u)" = 0 ] || { echo "tune needs root" >&2; exit 1; }
  set_all "$cpufreq/cpu*/cpufreq/scaling_governor" performance
  set_all "$cpufreq/intel_pstate/no_turbo" 1
  set_all "$cpufreq/cpufreq/boost" 0
  set_all "$cpufreq/smt/control" off
  check
}

restore() {
  [ "$(id -u)" = 0 ] || { echo "restore needs root" >&2; exit 1; }
  set_all "$cpufreq/smt/control" on
  set_all "$cpufreq/cpufreq/boost" 1
  set_all "$cpufreq/intel_pstate/no_turbo" 0
  governor=schedutil; grep -qw schedutil "$cpufreq/cpu0/cpufreq/scaling_available_governors" 2> /dev/null || governor=ondemand
  set_all "$cpufreq/cpu*/cpufreq/scaling_governor" "$governor"
}

case "${1:-check}" in
  check) check ;;
  tune) tune ;;
  restore) restore ;;
  *) echo "usage: host.sh check|tune|restore" >&2; exit 1 ;;
esac
