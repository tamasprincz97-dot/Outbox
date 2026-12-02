#!/usr/bin/env bash
# Every ProtoPromise run still owed on the Windows desktop, in the order of the short path of
# docs/performance/protopromise-benchmarks-guide.md, from one start:
#   1. the interleaved pass, time only, three launches (15 to 20 minutes)
#   2. BenchmarkDotNet with ETW instruction counts, three rounds (about 45 minutes)
#   3. ten timed rounds (about 2.5 hours; SKIP_ROUNDS=1 leaves it out)
#   4. Ultra profiles of P01, P03 and P05, normal and flowing (about 30 minutes; SKIP_ULTRA=1 leaves it out)
# ULTRA_ONLY=1 runs only run 4 (it failed on 2026-12-02: Ultra on Windows needs the program as an .exe path).
#
# Start it from an ADMINISTRATOR Git Bash that is not pinned (run 2 and Ultra's counters need the rights; the runs pin
# their measured processes themselves), in the repository folder, with Docker Desktop quit and `wsl --shutdown` run:
#
#   bash benchmarks/protopromise-desktop.sh
#
# Everything lands in ~/results/protopromise-desktop-<time> (OUT overrides it), with timeline.txt and one folder per run.
# A failed run is logged and the next one still starts; the exit code is 1 if any run failed.
set -uo pipefail

cd "$(git rev-parse --show-toplevel)" || exit 2
out=${OUT:-$HOME/results/protopromise-desktop-$(date +%Y%m%d-%H%M)}
py=$(command -v python || command -v python3)
counters='InstructionRetired+TotalCycles+BranchMispredictions'
micro_mask=81920
status=0

mark() { echo "$(date '+%F %T') $1" | tee -a "$out/timeline.txt"; }
fail() { status=1; mark "FAILED: $1"; }

# Preflight: everything that would stop a run later is checked before the first one starts.
net session > /dev/null 2>&1 || { echo "start this from an administrator Git Bash (run 2 and Ultra need it)" >&2; exit 2; }
if docker info > /dev/null 2>&1; then
  echo "Docker is running. Quit Docker Desktop and run wsl --shutdown first." >&2; exit 2
fi
top=$(git rev-parse --show-toplevel)
if git worktree list --porcelain | sed -n 's/^worktree //p' | grep -v "^$top\$" | grep -q "^$top/"; then
  echo "a git worktree lies inside this checkout; BenchmarkDotNet would find two projects with one name" >&2; exit 2
fi
pmc=$(wpr -pmcsources 2>&1)
for c in InstructionRetired TotalCycles BranchMispredictions; do
  grep -q "$c" <<< "$pmc" || { echo "wpr -pmcsources does not list $c" >&2; exit 2; }
done
if [ -z "${SKIP_ULTRA:-}" ] && ! command -v ultra > /dev/null 2>&1; then
  export PATH="$PATH:$HOME/.dotnet/tools"
  command -v ultra > /dev/null 2>&1 || dotnet tool install -g Ultra || { echo "could not install Ultra; SKIP_ULTRA=1 leaves it out" >&2; exit 2; }
fi
mkdir -p "$out"
if [ -e results ]; then
  mv results "$out/results-found-before" && echo "moved the old ./results to $out/results-found-before"
fi
dotnet build Princz.Outbox.Benchmark -c Release -p:RunAnalyzers=false -v minimal || exit 1
git log -1 --format='%H %s' > "$out/commit.txt"
mark "start, output in $out"

if [ -n "${ULTRA_ONLY:-}" ]; then SKIP_ROUNDS=1; fi

# 1. The interleaved pass: every arm of a case in one process, so a process's speed mode falls on every arm alike.
if [ -z "${ULTRA_ONLY:-}" ]; then
mark "1 interleaved start"
INTERLEAVED_FILTER=P0 INTERLEAVED_LAUNCHES=3 bash ci/micro-interleaved.sh || fail "1 interleaved (see launch-N.log)"
"$py" benchmarks/Outbox.Micro/counters.py report results/interleaved/launch-*.csv results/interleaved-report.md \
  || fail "1 interleaved report"
mv results "$out/1-interleaved"
mark "1 interleaved end"

# 2. Instruction counts through ETW. Its times carry the ETW session's cost: read them only beside the counts.
mark "2 etw start"
MICRO_FILTER='Princz.Outbox.Benchmark.Micro.P0*' OUTBOX_MICRO_ROUNDS=3 MICRO_AFFINITY=$micro_mask \
  MICRO_COUNTERS=$counters bash ci/micro-measure.sh || fail "2 etw"
# micro.py exits 2 by design here: the items outside P0n count as not measured.
"$py" benchmarks/Outbox.Micro/micro.py report results/micro results/micro-report.md --host-class shared || true
mv results "$out/2-etw"
mark "2 etw end"
fi

# 3. Ten timed rounds.
if [ -z "${SKIP_ROUNDS:-}" ]; then
  mark "3 rounds start"
  RESULTS="$out/3-rounds" bash benchmarks/remaining-runs.sh protopromise || fail "3 rounds"
  [ ! -e results ] || mv results "$out/3-rounds-leftover"
  mark "3 rounds end"
fi

# 4. Ultra: where the time goes in the items the hosts disagree on. Shares, not time.
if [ -z "${SKIP_ULTRA:-}" ]; then
  mark "4 ultra start"
  mkdir -p "$out/4-ultra"
  dll=$(cygpath -w "$(cd Princz.Outbox.Benchmark/bin/Release/net10.0 && pwd)/Princz.Outbox.Benchmark.dll")
  ultra profile --pmc list > "$out/4-ultra/pmc-list.txt" 2>&1
  # Ultra on Windows wants the program as a path ending in .exe; its own log is <name>.log, so ours is .runner.log.
  dotnet_exe=$(cygpath -w "$(command -v dotnet)")
  for item in P01 P03 P05; do
    for flow in "" --flowing; do
      name=$item${flow:+-flowing}
      (cd "$out/4-ultra" && ultra profile --duration 600 --pmc InstructionRetired,TotalCycles,BranchMispredictions -o "$name" \
        -- "$dotnet_exe" "$dll" counters --filter "$item" --time-only $flow > "$name.runner.csv" 2> "$name.runner.log") \
        || { fail "4 ultra $name"; continue; }
      (cd "$out/4-ultra" && ultra report --compact --offsets "$name.json.gz" > "$name-report.txt" 2>&1) || fail "4 ultra report $name"
    done
  done
  mark "4 ultra end"
fi

mark "done, status $status"
exit "$status"
