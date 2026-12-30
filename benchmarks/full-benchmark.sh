#!/usr/bin/env bash
# The full benchmark in one command: the measured session of step 4, the outage runs and the comparison with each framework, one
# after the other. It only starts the tools that do the work; their rules and results stay theirs.
#
#   bash benchmarks/full-benchmark.sh [--smoke | --plan] [part ...]
#
# Parts, in this order: step4 hang outage masstransit wolverine6 wolverine7 cap. Without an argument all but wolverine6.
#   step4        quiet-run.sh --step4, with the EF Core inbox and the poll of 1 s
#   hang         quiet-run.sh --hang, ten-minute and >15-minute single-queue hangs on both table layouts (step 6.6)
#   outage       MassTransit 8 and EF Core with this library on both sides: brokers down for an hour, then silent for 10 minutes
#   the others   framework_comparison.py session: faults, highest rates and pairs against the outbox of that framework
#
# --smoke proves in short runs that every part works, and its figures decide nothing. --plan prints the calculated durations and
# measures nothing. Results go to $RESULTS, by default ~/results/full-<UTC time>, a folder for each part. A part that fails does
# not stop the next one; the exit code is 1 when one did. Ctrl+C ends the running part and starts no other.
set -uo pipefail
mode=full parts=()
for argument in "$@"; do
  case "$argument" in
    --smoke | --plan) mode=${argument#--} ;;
    step4 | hang | outage | masstransit | wolverine6 | wolverine7 | cap) parts+=("$argument") ;;
    *) sed -n '5,7p' "$0" >&2; exit 2 ;;
  esac
done
[ ${#parts[@]} -gt 0 ] || parts=(step4 hang outage masstransit wolverine7 cap)

bench=$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)
compare=$bench/Outbox.FrameworkComparison
results=${RESULTS:-$HOME/results/full-$(date -u +%Y%m%d-%H%M%S)}
project() { case "$1" in masstransit | outage) echo MassTransit ;; cap) echo Cap ;; *) echo "W${1#w}" ;; esac; }

run() { # part
  local command=session options=()
  if [ "$1" = step4 ] || [ "$1" = hang ]; then
    [ "$mode" = full ] || options=("--$mode")
    RESULTS=$results/$1 bash "$bench/quiet-run.sh" "--$1" "${options[@]+"${options[@]}"}"
    return
  fi
  if [ "$1" = outage ]; then
    command=outage
    [ "$mode" = smoke ] && options=(--outage-seconds 20 --silent-seconds 20 --good-seconds 20 --steady-rate 50)
  else
    options=(--framework "$1")
    [ "$mode" = smoke ] && command=smoke
  fi
  [ "$mode" = plan ] && options+=(--plan)
  python3 "$compare/framework_comparison.py" "$command" --results "$results/$1" "${options[@]+"${options[@]}"}"
}

interrupted=0; trap 'interrupted=1' INT TERM
if [ "$mode" != plan ]; then
  # Everything is built before the first run, and no build server stays behind: it would void every run. quiet-run.sh builds its own.
  for name in $(for part in "${parts[@]}"; do [ "$part" = step4 ] || [ "$part" = hang ] || project "$part"; done | sort -u); do
    dotnet build -c Release "$compare/$name" -v quiet -nologo --disable-build-servers || { echo "the build of $name failed" >&2; exit 5; }
  done
  mkdir -p "$results"
fi
failed=()
for part in "${parts[@]}"; do
  [ "$interrupted" = 0 ] || break
  echo "== $part"
  run "$part"; code=$?
  [ "$code" = 0 ] || failed+=("$part (exit $code)")
done
[ "$mode" = plan ] || echo "Results: $results"
[ "$interrupted" = 0 ] || exit 130
[ ${#failed[@]} = 0 ] || { echo "Not passed: ${failed[*]}"; exit 1; }
