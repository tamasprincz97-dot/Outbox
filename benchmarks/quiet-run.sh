#!/usr/bin/env bash
# One unattended session of every measurement today's code can make, for a quiet Linux machine (or the tuned WSL2 distro).
#
#   bash benchmarks/quiet-run.sh            the full run, under four hours (see --plan); checks first that the machine is quiet
#   bash benchmarks/quiet-run.sh --smoke    every phase with tiny sizes, in some minutes, to prove that all of it works
#   bash benchmarks/quiet-run.sh --plan     prints the phases, the counts and the calculated duration, and measures nothing
#   bash benchmarks/quiet-run.sh --step4 [--smoke | --plan]
#                                           the pairs with and without the outbox and their controls instead of phases 3 to 6
#   bash benchmarks/quiet-run.sh --hang [--smoke | --plan]
#                                           the ten-minute and >15-minute single-queue hangs on both table layouts (step 6.6)
#
# Results go to $RESULTS, by default $HOME/results/quiet-<UTC time>. Every raw report is kept, a failed run is recorded and
# the rest goes on, and an interruption keeps what is finished. summary.md is written at the end, also after an error or
# Ctrl+C, and its path is printed. The script starts its own PostgreSQL 17.11 and a RabbitMQ 4.4 cluster of three nodes
# (benchmarks/quiet-run.compose.yml, project outbox-quiet-run, containers qr-*, ports 26432 and 26672) and removes only
# those at the end. It never stops anything it did not start.
#
# Only one session runs at a time on a Docker daemon, whatever the user, home or WSL distro: a lock file in ~/.cache keeps
# out a second session of the same home, and a container qr-lock, created and never started, holds the names on the
# daemon. qr-lock and the services carry the session's random token as label outbox-quiet-run.token, and the lock file
# keeps the token too. Containers with these names and another token belong to somebody else: the script refuses to start
# and touches nothing. Those with the token of the lock file are an earlier session of this home that did not finish, and go.
#
# On WSL2, turn off sleep on the Windows side, keep the terminal open and close heavy Windows programs before you leave it:
# the script cannot hold Windows awake, and its quiet check sees only the load inside WSL.
#
# Phases: 1 facts and pg_test_fsync, 2 counter checks, 3 checkpoint pilot (Q22), 4 first one control run with the old
# event ids, then the sparse and steady cells (Q21) in turns, with two sparse runs that poll every 1 s, then a short
# classic-queue pair, 5 capacity at 3,000/s, 6 frameworks (benchmarks/Outbox.Comparisons built against Wolverine 6.59.1
# and 7.4.3). The analysis is in benchmarks/quiet_run.py. Step 7 of the plan adds its arms here later.
#
# With --step4 (Q22, Q23): 1 and 2 as above, then 3 the checkpoint pilot and a direct run of the same length, 4 the controls
# (the same build against itself, a planted delay of 35 ms, a producer that stands still for 1.5 s), 5 the series of pairs in
# the sparse and the steady cell, a short one on classic queues and the edge runs (a poll of 1 s, and pairs with the EF Core
# inbox, both without a verdict), 6 the allocation pairs, 7 capacity, 8 the soak with
# cleanup. A pair is void only for foreign database activity, CPU steal of 1% or more, or a harness error. A void pair is run
# again at the end of its group, at most three times in a group. A full session ends before the pairs when the pilot does not
# hold, and before the series when a control does not pass, because the series would then prove nothing. With --smoke the
# verdicts are informative and stop nothing.
#
# Exit codes:
#   0    everything planned ran and passed
#   2    wrong arguments, a missing tool, Docker does not answer, or RESULTS already holds files
#   3    another session holds the lock or the names on the Docker daemon, or the machine is not quiet (full run)
#   4    the services did not start or were not ready in time
#   5    the build of Outbox.EndToEnd failed
#   6    the session ran to its end, but a run (also one that hit its time limit, exit 124 or 137), a reset, pg_test_fsync, the
#        settings query, the counter check, the summary or the removal of the services failed
#   7    --step4: the checkpoint pilot did not hold, so the pairs were not started (Q22)
#   8    --step4 or --hang without --smoke: a verdict failed or is undecided, also when a run failed too; or a control did not
#        pass, so the series was not started. summary.md names the verdicts
#   130  interrupted
#
# A framework process may take three times its calculated time plus 5 minutes; then it is ended, recorded with exit 124
# (137 when it had to be killed), and the session goes on. QR_WAIT_SECONDS and QR_FW_LIMIT_SECONDS replace the waits for the services and that limit,
# for the tests only.
set -uo pipefail

mode=full; step4=0; hang=0
usage() { echo "usage: quiet-run.sh [--step4 | --hang] [--smoke | --plan]" >&2; exit 2; }
for argument in "$@"; do
  case "$argument" in
    "") ;;
    --step4) [ "$hang" = 0 ] || usage; step4=1 ;;
    --hang) [ "$step4" = 0 ] || usage; hang=1 ;;
    --smoke | --plan) [ "$mode" = full ] || usage; mode=${argument#--} ;;
    *) usage ;;
  esac
done

repo="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
bench="$repo/benchmarks"
[ -x "$HOME/.dotnet/dotnet" ] && export PATH="$HOME/.dotnet:$PATH" DOTNET_ROOT="${DOTNET_ROOT:-$HOME/.dotnet}"
export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1
# As in a service on ASP.NET Core and in check-reports.py. A console program gets the workstation GC without it.
export DOTNET_gcServer=1
project=outbox-quiet-run
compose=(docker compose -p "$project" -f "$bench/quiet-run.compose.yml")
pg_port=${QR_PG_PORT:-26432}
amqp_port=${QR_AMQP_PORT:-26672}
amqp_r3_port=${QR_AMQP_R3_PORT:-26674}
export QR_PG_PORT=$pg_port QR_AMQP_PORT=$amqp_port QR_AMQP_R3_PORT=$amqp_r3_port
artifacts=${QR_ARTIFACTS:-$HOME/.cache/outbox-quiet-run}
max_busy=${QR_MAX_BUSY_PERCENT:-5}
shared_host=${QR_SHARED_HOST:-0}
if [ "$shared_host" != 0 ] && [ "$hang" != 1 ]; then
  echo "QR_SHARED_HOST is only supported with --hang." >&2
  exit 2
fi
token_label=outbox-quiet-run.token
lock_image=postgres:17.11-alpine # the session pulls it anyway

# Sizes. A full run follows Q21 and Q22; a smoke run only proves that each phase works.
if [ "$mode" = smoke ]; then
  checkpoint_timeout=30s; warmup=${QR_WARMUP:-200}; fsync_seconds=1; quiet_seconds=5
  pilot_rate=50; pilot_seconds=75
  sparse_runs=1; poll1_runs=1; sparse_seconds=10; steady_runs=2; steady_rate=100; steady_seconds=10
  classic_sparse_seconds=10; classic_steady_seconds=10; control_rate=10; control_seconds=15
  capacity_runs=1; capacity_seconds=5
  fw_rounds=2; fw_samples=1; fw_producer_iterations=2; fw_broker_iterations=2; fw_payloads=512; fw_batches=1
  same_pairs=2; series_pairs=2; classic_pairs=1; edge_poll1_runs=1; ef_pairs=1; memory_pairs=1; memory_seconds=5; planted_seconds=10; stall_seconds=6
  soak_seconds=30; soak_rows=3000; soak_cleanup_ms=5000
  hang_rate=${QR_HANG_RATE:-50}; hang_after=5; hang_short_seconds=20; hang_long_seconds=25; hang_post=10; hang_share=10; hang_drain=120; hang_rows=1
else
  checkpoint_timeout=5min; warmup=${QR_WARMUP:-10000}; fsync_seconds=5; quiet_seconds=60
  # The pilot must hold one whole checkpoint: after the CHECKPOINT before the run the next one starts at 5 min and, with a
  # completion target of 0.9, ends at about 9.5 min.
  pilot_rate=500; pilot_seconds=720
  # Q21 asks for the poll of 1 s too, in the sparse cell only: two runs of the same length, in turns with the sparse runs.
  sparse_runs=5; poll1_runs=2; sparse_seconds=300; steady_runs=5; steady_rate=500; steady_seconds=120
  classic_sparse_seconds=300; classic_steady_seconds=120; control_rate=500; control_seconds=120
  capacity_runs=3; capacity_seconds=60
  # Six rounds, so each build goes first three times; five samples a cell (benchmark-rules.md).
  fw_rounds=6; fw_samples=5; fw_producer_iterations=200; fw_broker_iterations=30; fw_payloads=512,8192; fw_batches=1,100
  # Step 4 (Q22): eight pairs of the same build and ten of the series, in both cells; two on classic queues; the allocation
  # pairs are steady runs of 60 s. The soak's cleanup runs every 5 min, the library's default.
  same_pairs=8; series_pairs=10; classic_pairs=2; edge_poll1_runs=2; ef_pairs=2; memory_pairs=10; memory_seconds=60; planted_seconds=300; stall_seconds=30
  soak_seconds=1800; soak_rows=900000; soak_cleanup_ms=300000
  hang_rate=${QR_HANG_RATE:-500}; hang_after=10; hang_short_seconds=600; hang_long_seconds=960; hang_post=30; hang_share=10; hang_drain=600; hang_rows=0
fi
capacity_rate=3000
fw_producer_rows=PrinczArray,CAP,MassTransit,Wolverine-native-publish,Wolverine-native-publish-batched,Wolverine-native-store-batch
fw_control_rows=PrinczDispatcher-p16
fw_broker_rows=MassTransit,Wolverine-native,Wolverine-native-confirmed,Wolverine-native-pass
builds=("w6:6.59.1" "w7:7.4.3")

# The calculated duration. Each end-to-end run is its window plus about 60 s (warm-up, database, drain, checks). A framework
# process is 5 s of start, 2 s a row, a warm-up of 6 s a cell (the harness takes 2 to 10 s), and samples times iterations
# times the time of one write, taken from the medians of earlier runs on the workstation: producer 2 ms + 0.025 ms an
# event + 0.02 ms an event and KB (batch 100: 5.5 ms at 512 B, 21 ms at 8 KB); broker 8 ms + 1.3 ms an event.
fw_write_us() { # lane payload batch
  if [ "$1" = producer ]; then echo $((2000 + $3 * 25 + $3 * $2 / 50)); else echo $((8000 + $3 * 1300)); fi
}
fw_process_seconds() { # lane rows iterations
  local per_row=2000000 p b
  for p in ${fw_payloads//,/ }; do
    for b in ${fw_batches//,/ }; do per_row=$((per_row + 6000000 + fw_samples * $3 * $(fw_write_us "$1" "$p" "$b"))); done
  done
  echo $((5 + $2 * per_row / 1000000))
}
count_rows() { tr ',' '\n' <<< "$1" | wc -l; }
e2e_runs=$((1 + 1 + sparse_runs + poll1_runs + steady_runs + 2 + capacity_runs))
e2e_seconds=$((pilot_seconds + control_seconds + (sparse_runs + poll1_runs) * sparse_seconds + steady_runs * steady_seconds
  + classic_sparse_seconds + classic_steady_seconds + capacity_runs * capacity_seconds + 60 * e2e_runs))
fw_round_seconds=$(( $(fw_process_seconds producer "$(count_rows "$fw_producer_rows")" "$fw_producer_iterations")
  + $(fw_process_seconds broker "$(count_rows "$fw_control_rows")" "$fw_broker_iterations")
  + $(fw_process_seconds broker "$(count_rows "$fw_broker_rows")" "$fw_broker_iterations") ))
fw_seconds=$((fw_rounds * ${#builds[@]} * fw_round_seconds))
setup_seconds=$([ "$mode" = smoke ] && echo 240 || echo 600)
if [ "$step4" = 1 ]; then
  fw_seconds=0
  e2e_runs=$((2 + 4 * same_pairs + 2 + 1 + 4 * series_pairs + 4 * (classic_pairs + ef_pairs) + edge_poll1_runs + 2 * memory_pairs + capacity_runs + 1))
  # The soak stores its old rows first, at 1,500 rows a second and 60 s more (--seed-lead-seconds of the harness).
  e2e_seconds=$((2 * pilot_seconds + 2 * (same_pairs + series_pairs) * (sparse_seconds + steady_seconds) + 2 * planted_seconds
    + stall_seconds + 2 * (classic_pairs + ef_pairs) * (classic_sparse_seconds + classic_steady_seconds) + edge_poll1_runs * sparse_seconds + 2 * memory_pairs * memory_seconds
    + capacity_runs * capacity_seconds + soak_seconds + 60 + soak_rows / 1500 + 60 * e2e_runs))
elif [ "$hang" = 1 ]; then
  fw_seconds=0
  e2e_runs=4
  e2e_seconds=$((2 * (hang_after + hang_short_seconds + hang_post + 120) + 2 * (hang_after + hang_long_seconds + hang_post + 180)))
fi
total=$((setup_seconds + e2e_seconds + fw_seconds))
label=$mode; [ "$step4" = 1 ] && label="step4 $mode"; [ "$hang" = 1 ] && label="hang $mode"

print_hang_plan() {
  cat <<EOF
Mode: $label. Results: ${RESULTS:-\$HOME/results/quiet-<UTC time>}
Services: PostgreSQL 17.11 (postgresql.conf, checkpoint_timeout $checkpoint_timeout) on 127.0.0.1:$pg_port, RabbitMQ 4.4
  cluster r1 r2 r3 on one machine, healthy quorum queue led on r1 (127.0.0.1:$amqp_port), hanging 2-member quorum queue led on
  r3 (127.0.0.1:$amqp_r3_port). Isolation on (--destination-timeout-ms 1000), $hang_rate/s total ($hang_share% hanging), both layouts.
1 facts: as in the run without --hang, pg_test_fsync -s $fsync_seconds
2 counters: Outbox.EndToEnd --check-counters, --check-event-ids and --check-allocations
3 ten-minute hang (single and split): qr-r3 killed after ${hang_after} s, held down for ${hang_short_seconds} s under load, then
  restarted until the consumer settles the last event. Checks the 100 ms limit (p99, commit to handler) for the healthy
  destination over the whole hang on a quiet host, and reports the oldest healthy message of the first 10 s.
4 over-15-minute hang (single and split): qr-r3 killed after ${hang_after} s, held down for ${hang_long_seconds} s (> 15 minutes,
  reaching the second round of 1 hour) under load, then restarted until the consumer commits and settles the last event.
In all runs: no event lost, no attempt spent by the pause, no dead letter, no healthy destination paused; duplicates counted.
End-to-end runs: $e2e_runs. A shared machine decides correctness and leaves the 100 ms verdict to a quiet machine.
Calculated duration: about $((total / 60)) minutes (setup $((setup_seconds / 60)), end to end $((e2e_seconds / 60))).
EOF
}

print_step4_plan() {
  cat <<EOF
Mode: $label. Results: ${RESULTS:-\$HOME/results/quiet-<UTC time>}
Services: PostgreSQL 17.11 (postgresql.conf, checkpoint_timeout $checkpoint_timeout) on 127.0.0.1:$pg_port, RabbitMQ 4.4
  cluster r1 r2 r3 on one machine, reached through r1 on 127.0.0.1:$amqp_port.
1 facts: as in the run without --step4, pg_test_fsync -s $fsync_seconds
2 counters: Outbox.EndToEnd --check-counters, --check-event-ids and --check-allocations
3 pilot: ${pilot_rate}/s for ${pilot_seconds} s in windows of 60 s. A full session ends here (exit 7) unless a whole checkpoint ran and
  the limits held. Then a direct run of the same length: the longer pair, published and not counted
4 controls: the same build against itself, $([ "$same_pairs" = 8 ] && echo eight || echo "$same_pairs") pairs in the sparse and in the steady cell; one sparse pair with a planted
  delay of 35 ms, ${planted_seconds} s; one run at 500/s whose producer stands still for 1.5 s, ${stall_seconds} s. A full session
  ends here (exit 8) unless all of them pass
5 series: $([ "$series_pairs" = 10 ] && echo ten || echo "$series_pairs") pairs, direct and full, in the sparse (10/s, ${sparse_seconds} s) and in the steady cell (${steady_rate}/s, ${steady_seconds} s),
  the order alternating; then $classic_pairs pair(s) in each cell on classic queues, $edge_poll1_runs sparse run(s) with a poll of 1 s, and
  $ef_pairs pair(s) in each cell whose full arm has the EF Core inbox, all without a verdict
6 allocation pairs: $memory_pairs, steady, ${memory_seconds} s, with a fixed number of GC heaps
7 capacity: ${capacity_rate}/s, 5 events per commit, ${capacity_seconds} s x $capacity_runs
8 soak: ${steady_rate}/s for ${soak_seconds} s with cleanup every $((soak_cleanup_ms / 1000)) s and $soak_rows old messages and inbox markers whose age runs out in it
End-to-end runs: $e2e_runs, with the CHECKPOINT, the steal readings and --separate-connection 1 of every run of this script. A void
  pair is run again, at most three times in a group; the duration below does not contain that.
Calculated duration: about $((total / 60)) minutes (setup $((setup_seconds / 60)), end to end $((e2e_seconds / 60))). It assumes 60 s beside each window.
Not in it: the broker outages (Outbox.FrameworkComparison, command outage), the other edge runs and the second soak with other vacuum settings (guide of steps 3 to 8).
EOF
}

print_plan() {
  if [ "$step4" = 1 ]; then print_step4_plan; return; fi
  if [ "$hang" = 1 ]; then print_hang_plan; return; fi
  cat <<EOF
Mode: $mode. Results: ${RESULTS:-\$HOME/results/quiet-<UTC time>}
Services: PostgreSQL 17.11 (postgresql.conf, checkpoint_timeout $checkpoint_timeout) on 127.0.0.1:$pg_port, RabbitMQ 4.4
  cluster r1 r2 r3 on one machine, reached through r1 on 127.0.0.1:$amqp_port. Everything is built before the first run.
1 facts: commit, CPU, memory, kernel, WSL, clock source, Docker, file systems, PostgreSQL settings; pg_test_fsync -s $fsync_seconds
2 counters: Outbox.EndToEnd --check-counters, --check-event-ids and --check-allocations
3 pilot: ${pilot_rate}/s, 1 event per commit, 8 KB, quorum queue, poll 5 s, ${pilot_seconds} s, warm-up $warmup; 60 s windows
4 cells: first the control with the old ids (--event-ids upfront): ${control_rate}/s for ${control_seconds} s;
  then in turns sparse 10/s for ${sparse_seconds} s x $sparse_runs (poll 5 s), sparse-poll1 the same with poll 1 s x $poll1_runs,
  and steady ${steady_rate}/s for ${steady_seconds} s x $steady_runs (poll 5 s);
  last the classic queue: one sparse (${classic_sparse_seconds} s) and one steady (${classic_steady_seconds} s)
5 capacity: ${capacity_rate}/s, 5 events per commit, ${capacity_seconds} s x $capacity_runs
6 frameworks: $fw_rounds round(s), each build in turns (w6 = Wolverine 6.59.1, w7 = 7.4.3, order alternating), separate
  processes for the producer lane ($fw_producer_rows), this library's broker row ($fw_control_rows)
  and the other broker rows ($fw_broker_rows); payloads $fw_payloads, batches $fw_batches,
  $fw_samples sample(s) of $fw_producer_iterations (producer) and $fw_broker_iterations (broker) iterations
End-to-end runs: $e2e_runs. A CHECKPOINT and a steal reading come before each run, a steal reading after it, and a look
  for containers of others and build processes before and after it. Every end-to-end run uses --separate-connection 1:
  the consumers of a real application do not share the publisher's connection, and the broker blocks a whole connection.
  Figures from before 2026-12-28 used one shared connection.
A sampler writes the cpu line of /proc/stat every 10 s to stat-samples.tsv; a 10 s interval with steal of 1% or more
  marks the run in it as disturbed. A full run stops when the load stays above ${max_busy}% for ten minutes after the build.
Calculated duration: about $((total / 60)) minutes (setup $((setup_seconds / 60)), end to end $((e2e_seconds / 60)), frameworks $((fw_seconds / 60)),
  of which one round of both builds about $((2 * fw_round_seconds / 60))).
On WSL2: turn off sleep on the Windows side, keep the terminal open and close heavy Windows programs. The script cannot hold
  Windows awake, and its quiet check sees only the load inside WSL.
EOF
}

if [ "$mode" = plan ]; then print_plan; exit 0; fi

# One session of this home at a time. Opened for reading and writing, so the token of the last session stays in it.
mkdir -p "$HOME/.cache"
lock="$HOME/.cache/outbox-quiet-run.lock"
exec 9<> "$lock"
flock -n 9 || { echo "Another quiet run is active (it holds $lock). Nothing was touched." >&2; exit 3; }
old_token=$(head -1 "$lock")
exec 8>&1 # the terminal; messages go there also while a step's output goes to its log

for tool in docker dotnet python3 git flock timeout; do command -v "$tool" > /dev/null || { echo "$tool is missing" >&2; exit 2; }; done
if ! timeout 60 docker info > /dev/null 2>&1; then
  echo "Docker does not answer (docker info failed or took more than 60 s). Start Docker and try again. Nothing was touched." >&2
  exit 2
fi

# Containers with the names of this script, with their tokens. Names belong to the daemon, not to this home.
name_owners() {
  timeout 60 docker ps -a --format "{{.Names}}\t{{.Label \"$token_label\"}}" | awk -F'\t' '$1 ~ /^qr-(lock|pg|r1|r2|r3)$/'
}
owners=$(name_owners) || { echo "docker ps failed, so the names of the services cannot be checked. Nothing was touched." >&2; exit 2; }
if [ -n "$owners" ]; then
  names=$(cut -f1 <<< "$owners" | tr '\n' ' ')
  if [ -z "$old_token" ] || awk -F'\t' -v t="$old_token" '$2 != t { found = 1 } END { exit !found }' <<< "$owners"; then
    printf 'Containers with the names of this script belong to another session (another user, home or WSL distro on this\n' >&2
    printf 'Docker daemon, or an older version of this script): %s\nNothing was touched. If that session is gone, remove them with:\n' "$names" >&2
    printf '  docker rm -f -v %s&& docker compose -p %s -f %s down -v --remove-orphans\n' "$names" "$project" "$bench/quiet-run.compose.yml" >&2
    exit 3
  fi
  # shellcheck disable=SC2086 # one name a word
  # -v: qr-lock's image declares a volume, so even the container that never started has an anonymous one.
  timeout 120 docker rm -f -v $names > /dev/null || { echo "The leftovers of an earlier session of this home ($names) could not be removed." >&2; exit 3; }
fi

stamp=$(date -u +%Y%m%dT%H%M%SZ)
results=$(realpath -m "${RESULTS:-$HOME/results/quiet-$stamp}")
if [ -e "$results" ] && [ -n "$(ls -A "$results" 2> /dev/null)" ]; then
  echo "$results already holds files. Choose another RESULTS." >&2; exit 2
fi
logging=0
say() {
  local line
  line="[$(date -u +%H:%M:%S)] $*"
  echo "$line" >&8
  if [ "$logging" = 1 ]; then echo "$line" >> "$results/session.log"; fi
  return 0
}
warnings=()
owns_daemon=0
unexpected=0
commit=$(git -C "$repo" rev-parse HEAD)
dirty=$([ -n "$(git -C "$repo" status --porcelain)" ] && echo true || echo false)

# CPU busy share of all CPUs over $1 seconds, from /proc/stat.
busy_percent() {
  local a b
  read -ra a < /proc/stat; sleep "$1"; read -ra b < /proc/stat
  local total=0 idle=0 i
  for i in 1 2 3 4 5 6 7 8; do total=$((total + b[i] - a[i])); done
  idle=$((b[4] - a[4] + b[5] - a[5]))
  echo $(( total > 0 ? 100 * (total - idle) / total : 0 ))
}

# Fails when docker ps fails: that checked nothing, so it must not read as "no containers of others".
foreign_containers() {
  local names
  names=$(timeout 60 docker ps --format '{{.Names}}') || return 1
  grep -Ev '^qr-(pg|r1|r2|r3)$' <<< "$names" || true
}
# The harness processes too: none of this script's own runs when this is called, so one found is a leftover (after kill -9
# of a session) or somebody else's run.
build_processes() {
  pgrep -af 'dotnet' | grep -E ' (build|test|msbuild)( |$)|MSBuild\.dll|testhost|vstest|VBCSCompiler|Outbox\.(EndToEnd|Comparisons)\.dll' \
    | grep -v "^$$ " || true
}
# What else ran on the machine around a run ($1: before or after), for the notes of that run.
disturbance() {
  local found
  if ! found=$(foreign_containers); then printf 'docker ps failed %s;' "$1"
  elif [ -n "$found" ]; then printf 'containers of others %s: %s;' "$1" "$(tr '\n' ' ' <<< "$found")"; fi
  found=$(build_processes); [ -z "$found" ] || printf '%s build processes %s;' "$(wc -l <<< "$found")" "$1"
}

# Runs before the results folder is filled, so a refused start leaves nothing behind.
quiet_check() {
  local problems=() found busy
  if ! found=$(foreign_containers); then problems+=("docker ps failed, so containers of others could not be checked")
  elif [ -n "$found" ]; then problems+=("$(wc -l <<< "$found") containers of others are running: $(head -5 <<< "$found" | tr '\n' ' ')"); fi
  found=$(build_processes)
  [ -n "$found" ] && problems+=("$(wc -l <<< "$found") dotnet build, test or harness processes are running (process ids $(cut -d' ' -f1 <<< "$found" | tr '\n' ' ')), for example: $(head -2 <<< "$found" | cut -c1-120 | tr '\n' ';')")
  say "checking for ${quiet_seconds} s that the machine is quiet"
  busy=$(busy_percent "$quiet_seconds")
  [ "$busy" -gt "$max_busy" ] && problems+=("the CPUs were ${busy}% busy over ${quiet_seconds} s (limit ${max_busy}%, QR_MAX_BUSY_PERCENT)")
  quiet_note="quiet check: CPUs ${busy}% busy over ${quiet_seconds} s"
  if [ "$shared_host" = 1 ]; then
    warnings+=("shared host (QR_SHARED_HOST=1): correctness is judged here, 100 ms limit left to a quiet machine")
  fi
  if [ ${#problems[@]} -gt 0 ]; then
    if [ "$mode" = full ] && [ "$shared_host" != 1 ]; then
      printf 'The machine is not quiet, so the full run does not start:\n' >&2
      printf '  - %s\n' "${problems[@]}" >&2
      printf 'Nothing was stopped and no results were written. Wait until they are gone, or run --smoke to check that everything works.\n' >&2
      printf 'An idle build server (VBCSCompiler, MSBuild node) of your own ends with: dotnet build-server shutdown\n' >&2
      exit 3
    fi
    warnings+=("${problems[@]}")
  fi
}

print_plan
quiet_check
mkdir -p "$results/facts" "$results/e2e" "$results/frameworks" "$results/build"
logging=1
print_plan > "$results/plan.txt"
say "mode $label, results in $results"
say "$quiet_note"
for w in "${warnings[@]+"${warnings[@]}"}"; do say "warning: $w"; done
runs="$results/runs.tsv"
printf 'phase\tname\tbuild\tlane\texit\tstarted\tended\tstat_before\tstat_after\treport\tlog\trows\tversion\tpayloads\tbatches\tsamples\tnotes\n' > "$runs"
last_message=""
fail() { last_message=$2; say "$2"; exit "$1"; }

# The time and the cpu line of /proc/stat every 10 s, for the steal of each 10 s interval. It ends with the session, also
# when the session is killed.
( while kill -0 $$ 2> /dev/null; do printf '%s\t%s\n' "$(date -u +%FT%TZ)" "$(head -1 /proc/stat)"; sleep 10; done ) \
  >> "$results/stat-samples.tsv" 2> /dev/null < /dev/null 8>&- 9>&- &
sampler=$!

record() { # phase name build lane exit started ended stat_before stat_after report log rows version payloads batches samples notes
  local IFS=$'\t' values=("${@//$'\t'/ }"); echo "${values[*]}" >> "$runs"
  [ "$5" = 0 ] || unexpected=1
}

# Phases 2 to 6 run twice: first with planning=1, which only writes the name of each run to planned.txt, so the summary of
# an unfinished session can list what did not take place; then for real.
planning=0
phase() { [ "$planning" = 1 ] || { stop_if_interrupted; say "$*"; }; }
planned() { [ "$planning" = 1 ] && echo "$1" >> "$results/planned.txt"; }

counters() {
  planned counters && return 0
  local start code
  start=$(date -u +%FT%TZ)
  run_child dotnet "$e2e_dll" --check-counters > "$results/e2e/counters.log" 2>&1 \
    && run_child dotnet "$e2e_dll" --check-event-ids >> "$results/e2e/counters.log" 2>&1 \
    && DOTNET_GCDynamicAdaptationMode=0 run_child dotnet "$e2e_dll" --check-allocations >> "$results/e2e/counters.log" 2>&1
  code=$?
  # A step cut short by Ctrl+C took place: it is recorded with exit 130, so the summary does not call it missing.
  record counters counters "" "" "$code" "$start" "$(date -u +%FT%TZ)" "" "" "" e2e/counters.log "" "" "" "" "" ""
  stop_if_interrupted
}

# One end-to-end run: a CHECKPOINT, then the harness. A failure is recorded and the session goes on. $poll_ms is 5000 and
# $inbox npgsql unless the caller sets it, and $run_limit the window plus 600 s.
e2e() { # phase name rate seconds events_per_commit queue extra...
  local phase=$1 name=$2 rate=$3 seconds=$4 batch=$5 queue=$6; shift 6
  planned "$name" && return 0
  stop_if_interrupted
  local stem="$results/e2e/$name" before after code start notes
  local shape=(--producers 8 --consumers 8 --inbox-batch 1)
  [ "$batch" -gt 1 ] && shape=(--producers 8 --consumers 8 --inbox-batch 4 --concurrent-batches 4)
  notes=$(disturbance before)
  if ! run_child pg_sql CHECKPOINT > /dev/null; then
    stop_if_interrupted
    notes+="CHECKPOINT before the run failed;"; say "warning: CHECKPOINT before $name failed, so the run counts as disturbed"
  fi
  say "$phase: $name, ${rate}/s for ${seconds} s, $batch per commit, $queue queue, poll ${poll_ms:-5000} ms"
  before=$(head -1 /proc/stat); start=$(date -u +%FT%TZ)
  OUTBOX_COMPARISON_CONNECTION=$e2e_connection run_child dotnet "$e2e_dll" --broker rabbitmq --rabbit-queue "$queue" \
    --separate-connection 1 --codec json --bytes 8192 --inbox "${inbox:-npgsql}" --poll-ms "${poll_ms:-5000}" --offered-rate "$rate" \
    --messages $((rate * seconds)) --warmup "$warmup" --producer-batch "$batch" "${shape[@]}" --producer-queue 256 \
    --p99-budget-ms 100 --durable-p99-budget-ms 100 --run-timeout-seconds "${run_limit:-$((seconds + 600))}" --drain-timeout-seconds "${drain_limit:-120}" \
    "$@" --output "$stem.json" > "$stem.log" 2>&1
  code=$?; after=$(head -1 /proc/stat)
  [ "$interrupted" = 1 ] || notes+=$(disturbance after)
  record "$phase" "$name" "" "" "$code" "$start" "$(date -u +%FT%TZ)" "$before" "$after" "e2e/$name.json" "e2e/$name.log" "" "" "" "" "" "$notes"
  stop_if_interrupted
  [ "$code" = 0 ] || say "$name failed with exit $code; see e2e/$name.log"
}

# --foreground keeps timeout in the group of the step, so an interruption reaches the command (see run_child).
rabbit() { timeout --foreground -k 5 120 docker exec qr-r1 rabbitmqctl -q "$@"; }
# Every step must succeed, or the next build would meet the schema, statistics or queues of the one before.
reset_comparison() {
  pg_sql 'DROP DATABASE IF EXISTS outbox_compare WITH (FORCE)' > /dev/null || return 1
  pg_sql 'CREATE DATABASE outbox_compare' > /dev/null || return 1
  # A missing vhost is fine: it is deleted only when it is there. A list that failed is a failed reset: add_vhost on the
  # old vhost succeeds and keeps its queues.
  local vhosts
  vhosts=$(rabbit -s list_vhosts) || return 1
  if grep -qx / <<< "$vhosts"; then rabbit delete_vhost / > /dev/null || return 1; fi
  rabbit add_vhost / > /dev/null && rabbit set_permissions -p / compare ".*" ".*" ".*" > /dev/null
}
framework() { # round build version lane rows args...
  local round=$1 build=$2 version=$3 lane=$4 rows=$5; shift 5
  local name="r$round-$build-$lane" dll="$artifacts/cmp-$version/bin/Outbox.Comparisons/release/Outbox.Comparisons.dll"
  planned "$name" && return 0
  stop_if_interrupted
  local before after code start notes
  if [[ " $failed_builds " == *" $build "* ]]; then
    # Never the DLL of an earlier build: the figures would come from old code under the new commit.
    record frameworks "$name" "$build" "$lane" build-failed "" "" "" "" "frameworks/$name" "build/comparisons-$build.log" \
      "$rows" "$version" "$fw_payloads" "$fw_batches" "$fw_samples" ""
    say "$name not run: its build failed"
    return 0
  fi
  if ! run_child reset_comparison > "$results/frameworks/$name.reset.log" 2>&1; then
    stop_if_interrupted
    record frameworks "$name" "$build" "$lane" reset-failed "" "" "" "" "frameworks/$name" "frameworks/$name.reset.log" \
      "$rows" "$version" "$fw_payloads" "$fw_batches" "$fw_samples" ""
    say "$name not run: resetting the comparison database or vhost failed; see frameworks/$name.reset.log"
    return 0
  fi
  # A process that hangs must not stop the unattended session: three times its calculated time plus 5 minutes, then exit 124.
  local iterations=$fw_broker_iterations limit
  [ "$lane" = producer ] && iterations=$fw_producer_iterations
  limit=${QR_FW_LIMIT_SECONDS:-$((3 * $(fw_process_seconds "${lane%-control}" "$(count_rows "$rows")" "$iterations") + 300))}
  say "frameworks: $name (time limit $limit s)"
  notes=$(disturbance before)
  before=$(head -1 /proc/stat); start=$(date -u +%FT%TZ)
  OUTBOX_COMPARISON_CONNECTION=$cmp_connection OUTBOX_COMPARISON_LIBRARIES=$rows \
    OUTBOX_COMPARISON_PRODUCER_PAYLOADS=$fw_payloads OUTBOX_COMPARISON_PRODUCER_BATCH_SIZES=$fw_batches \
    OUTBOX_COMPARISON_BROKER_PAYLOADS=$fw_payloads OUTBOX_COMPARISON_BROKER_BATCH_SIZES=$fw_batches \
    run_child timeout --foreground -k 10 "$limit" dotnet "$dll" --samples "$fw_samples" "$@" --output "$results/frameworks/$name" \
    > "$results/frameworks/$name.log" 2>&1
  code=$?; after=$(head -1 /proc/stat)
  [ "$interrupted" = 1 ] || notes+=$(disturbance after)
  record frameworks "$name" "$build" "$lane" "$code" "$start" "$(date -u +%FT%TZ)" "$before" "$after" "frameworks/$name" \
    "frameworks/$name.log" "$rows" "$version" "$fw_payloads" "$fw_batches" "$fw_samples" "$notes"
  stop_if_interrupted
  [ "$code" = 0 ] || say "$name failed with exit $code; see frameworks/$name.log"
}

# One pair: both arms with the same load, the first arm first in odd pairs. quiet_run.py reads the names.
pair() { # group number "arm arm" phase rate seconds events_per_commit queue [extra options of arm b]
  local group=$1 number=$2 phase=$4 load=("${@:5:4}") planted=("${@:9}") order arm options
  read -ra order <<< "$3"
  [ $((number % 2)) = 0 ] && order=("${order[1]}" "${order[0]}")
  for arm in "${order[@]}"; do
    options=()
    [ "$arm" = direct ] && options=(--path direct)
    [ "$arm" = b ] && options=("${planted[@]+"${planted[@]}"}")
    # The direct path has no inbox, and the harness wants the default there.
    inbox=$([ "$arm" = direct ] || echo "${inbox:-}") e2e "$phase" "$(printf '%s-p%02d-%s' "$group" "$number" "$arm")" "${load[@]}" "${options[@]+"${options[@]}"}"
  done
}
# Both cells in turns, then the void pairs again. quiet_run.py says which, and stops at three in a group.
both_cells() { # group pairs "arm arm" queue sparse_seconds steady_seconds
  local group=$1 count=$2 arms=$3 queue=$4 i
  for i in $(seq 1 "$count"); do
    pair "$group-sparse" "$i" "$arms" sparse 10 "$5" 1 "$queue"
    pair "$group-steady" "$i" "$arms" steady "$steady_rate" "$6" 1 "$queue"
  done
  again "$group-sparse" "$count" "$arms" sparse 10 "$5" 1 "$queue"
  again "$group-steady" "$count" "$arms" steady "$steady_rate" "$6" 1 "$queue"
}
again() { # group pairs "arm arm" and the load, as pair
  [ "$planning" = 1 ] && return 0
  local group=$1 count=$2 numbers number; shift 2
  while numbers=$(python3 "$bench/quiet_run.py" replacements "$results" "$group" "$count") && [ -n "$numbers" ]; do
    for number in $numbers; do say "$group: a pair is void, pair $number replaces it"; pair "$group" "$number" "$@"; done
  done
}
pilot_holds() {
  [ "$planning" = 1 ] && return 0
  timeout 60 docker logs qr-pg > "$results/pg.log" 2>&1
  local verdict
  verdict=$(python3 "$bench/quiet_run.py" pilot "$results")
  say "pilot: $verdict"
  [ "$verdict" = holds ] || [ "$mode" = smoke ] \
    || fail 7 "the checkpoint pilot did not hold ($verdict), so the pairs were not started; Q22 asks the owner first"
}
controls_hold() {
  [ "$planning" = 1 ] && return 0
  local open
  open=$(python3 "$bench/quiet_run.py" controls "$results") || open="they could not be judged"
  say "controls: ${open:-passed}"
  [ -z "$open" ] || [ "$mode" = smoke ] \
    || fail 8 "the controls did not pass ($open), so the series was not started: its pairs would prove nothing"
}

run_step4_phases() {
  phase "phase 3: checkpoint pilot and its direct run"
  e2e pilot pilot "$pilot_rate" "$pilot_seconds" 1 quorum
  pilot_holds
  e2e pilot-direct pilot-direct "$pilot_rate" "$pilot_seconds" 1 quorum --path direct

  phase "phase 4: controls"
  both_cells same "$same_pairs" "a b" quorum "$sparse_seconds" "$steady_seconds"
  # At 10/s only: at 500/s a sleep of 35 ms needs more producers than the harness has here (Q22).
  pair planted-sparse 1 "a b" sparse 10 "$planted_seconds" 1 quorum --plant-delay-ms 35
  again planted-sparse 1 "a b" sparse 10 "$planted_seconds" 1 quorum --plant-delay-ms 35
  e2e planted planted-stall 500 "$stall_seconds" 1 quorum --plant-stall-ms 1500
  controls_hold

  phase "phase 5: series"
  both_cells series "$series_pairs" "direct full" quorum "$sparse_seconds" "$steady_seconds"
  both_cells classic "$classic_pairs" "direct full" classic "$classic_sparse_seconds" "$classic_steady_seconds"
  local i
  for i in $(seq 1 "$edge_poll1_runs"); do poll_ms=1000 e2e sparse "sparse-poll1-$i" 10 "$sparse_seconds" 1 quorum; done
  inbox=ef both_cells ef "$ef_pairs" "direct full" quorum "$classic_sparse_seconds" "$classic_steady_seconds"

  phase "phase 6: allocation pairs"
  # .NET 10 can count allocated bytes wrongly when the garbage collector changes its number of heaps, so these runs fix it.
  export DOTNET_GCDynamicAdaptationMode=0
  local memory=(memory "$steady_rate" "$memory_seconds" 1 quorum)
  for i in $(seq 1 "$memory_pairs"); do pair memory-steady "$i" "direct full" "${memory[@]}"; done
  again memory-steady "$memory_pairs" "direct full" "${memory[@]}"
  unset DOTNET_GCDynamicAdaptationMode

  phase "phase 7: capacity"
  for i in $(seq 1 "$capacity_runs"); do e2e capacity "capacity-$i" "$capacity_rate" "$capacity_seconds" 5 quorum; done

  phase "phase 8: soak"
  run_limit=$((soak_seconds + 3600)) e2e soak soak "$steady_rate" "$soak_seconds" 1 quorum --cleanup 1 \
    --cleanup-interval-ms "$soak_cleanup_ms" --seed-rows "$soak_rows" --result-rows 0
}

hang_case() { # name hang_seconds layout
  local name=$1 hang_seconds=$2 layout=$3
  local window=$((hang_after + hang_seconds + hang_post))
  if [ "$planning" = 0 ]; then
    # Ensure qr-r3 is up, rejoined into the 3-node cluster, and accepting logins before declaring the next 2-member queue on it.
    run_child docker start qr-r3 > /dev/null 2>&1 || true
    wait_until 180 cluster_formed || say "warning: RabbitMQ cluster did not reach 3 nodes before $name"
    wait_until 120 run_child timeout --foreground -k 5 10 docker exec qr-r3 rabbitmqctl -q authenticate_user compare compare > /dev/null 2>&1 \
      || say "warning: RabbitMQ node qr-r3 login was not ready before $name"
  fi
  run_limit=$((window + hang_drain + 300)) drain_limit=$hang_drain e2e hang "$name" "$hang_rate" "$window" 1 quorum \
    --outbox-layout "$layout" --destination-timeout-ms 1000 --hang-share-percent "$hang_share" \
    --hang-after-seconds "$hang_after" --hang-duration-seconds "$hang_seconds" --hang-node qr-r3 \
    --result-rows "$hang_rows"
}

run_hang_phases() {
  phase "phase 3: ten-minute hang on both table layouts"
  hang_case hang-10m-single "$hang_short_seconds" single
  hang_case hang-10m-split "$hang_short_seconds" split

  phase "phase 4: over-15-minute hang on both table layouts"
  hang_case hang-16m-single "$hang_long_seconds" single
  hang_case hang-16m-split "$hang_long_seconds" split
}

run_phases() {
  phase "phase 2: counter checks"
  counters
  if [ "$step4" = 1 ]; then run_step4_phases; return; fi
  if [ "$hang" = 1 ]; then run_hang_phases; return; fi

  phase "phase 3: checkpoint pilot"
  e2e pilot pilot "$pilot_rate" "$pilot_seconds" 1 quorum

  # The control with the old ids first, then the cells in turns, then the classic pair.
  phase "phase 4: sparse and steady cells"
  e2e control control-upfront-ids "$control_rate" "$control_seconds" 1 quorum --event-ids upfront
  local i round entry order b v
  for i in $(seq 1 $((sparse_runs > steady_runs ? sparse_runs : steady_runs))); do
    [ "$i" -le "$sparse_runs" ] && e2e sparse "sparse-$i" 10 "$sparse_seconds" 1 quorum
    [ "$i" -le "$poll1_runs" ] && poll_ms=1000 e2e sparse "sparse-poll1-$i" 10 "$sparse_seconds" 1 quorum
    [ "$i" -le "$steady_runs" ] && e2e steady "steady-$i" "$steady_rate" "$steady_seconds" 1 quorum
  done
  e2e sparse sparse-classic 10 "$classic_sparse_seconds" 1 classic
  e2e steady steady-classic "$steady_rate" "$classic_steady_seconds" 1 classic

  phase "phase 5: capacity"
  for i in $(seq 1 "$capacity_runs"); do e2e capacity "capacity-$i" "$capacity_rate" "$capacity_seconds" 5 quorum; done

  phase "phase 6: frameworks"
  for round in $(seq 1 "$fw_rounds"); do
    order=("${builds[@]}")
    [ $((round % 2)) = 0 ] && order=("${builds[1]}" "${builds[0]}")
    for entry in "${order[@]}"; do
      b=${entry%%:*} v=${entry#*:}
      framework "$round" "$b" "$v" producer "$fw_producer_rows" --iterations "$fw_producer_iterations"
      framework "$round" "$b" "$v" broker-control "$fw_control_rows" --broker --iterations "$fw_broker_iterations"
      framework "$round" "$b" "$v" broker "$fw_broker_rows" --broker --iterations "$fw_broker_iterations"
    done
  done
}

planning=1; run_phases; planning=0

write_session() {
  MODE=$label STARTED=$stamp COMMIT=$commit DIRTY=$dirty WARN="$(printf '%s\n' "${warnings[@]+"${warnings[@]}"}")" \
  MACHINE="$(machine_line)" WAL="$(pg_show wal_sync_method)" MAXWAL="$(pg_show max_wal_size)" \
  CPT="$(pg_show checkpoint_timeout)" CPC="$(pg_show checkpoint_completion_target)" \
  END="${1:-}" INTERRUPTED="$interrupted" LAST="$last_message" \
  python3 - "$results/session.json" <<'PY'
import json, os, sys
e = os.environ
session = dict(mode=e['MODE'], started=e['STARTED'], commit=e['COMMIT'], dirty=e['DIRTY'] == 'true', machine=e['MACHINE'],
               walSyncMethod=e['WAL'] or 'fdatasync', maxWalSize=e['MAXWAL'], checkpointTimeout=e['CPT'],
               checkpointCompletionTarget=e['CPC'], quietWarnings=[w for w in e['WARN'].splitlines() if w])
if e['END']:
    session.update(exitCode=int(e['END']), interrupted=e['INTERRUPTED'] == '1', lastMessage=e['LAST'])
json.dump(session, open(sys.argv[1], 'w'), indent=2)
PY
}

machine_line() {
  local cpu mem kernel wsl
  cpu=$(lscpu 2> /dev/null | sed -n 's/^Model name:[[:space:]]*//p' | head -1)
  mem=$(awk '/MemTotal/ { printf "%.0f GB", $2 / 1048576 }' /proc/meminfo)
  kernel=$(uname -r)
  wsl=$(grep -qi microsoft /proc/sys/kernel/osrelease && echo "WSL2 ${WSL_DISTRO_NAME:-}" || echo "not WSL")
  echo "${cpu:-unknown CPU}, $(nproc) CPUs, $mem, kernel $kernel, $wsl, $(hostname)"
}

pg_sql() { timeout --foreground -k 5 "${2:-600}" docker exec qr-pg psql -U postgres -d postgres -Atq -c "$1" 2> /dev/null; } # sql [seconds]
pg_show() { pg_sql "SHOW $1" 30 || true; }

# A signal ends the running step at once: the step runs in the background in a process group of its own, so the trap runs
# while the script waits for it, and the whole group (dotnet and its children) gets SIGTERM, then SIGKILL after 10 s.
# A plain timeout would leave that group for one of its own, so every timeout inside a step uses --foreground.
interrupted=0
child=0
on_signal() {
  interrupted=1
  say "interrupted; ending the current step, then writing the summary and removing the services"
  if [ "$child" != 0 ]; then kill -TERM -- "-$child" 2> /dev/null; fi
}
run_child() {
  [ "$interrupted" = 0 ] || return 130
  # Job control gives the background job a process group of its own; it also works for shell functions.
  set -m
  "$@" < /dev/null 8>&- 9>&- &
  child=$!
  set +m
  # A signal between the fork and the line above found no child to end.
  [ "$interrupted" = 0 ] || kill -TERM -- "-$child" 2> /dev/null
  local code _
  wait "$child"; code=$?
  if [ "$interrupted" = 1 ]; then
    for _ in $(seq 1 20); do kill -0 -- "-$child" 2> /dev/null || break; sleep 0.5; done
    if kill -KILL -- "-$child" 2> /dev/null; then say "the step did not end on SIGTERM and was killed"; fi
    wait "$child" 2> /dev/null
    code=130
  fi
  # What is left in the group is an orphan, for example a child of a command that timeout --foreground ended.
  kill -KILL -- "-$child" 2> /dev/null
  child=0
  return "$code"
}
stop_if_interrupted() { [ "$interrupted" = 0 ] || exit 130; }

finish() {
  local status=$? rc
  # A second Ctrl+C must not cut the removal of the services short; every step below has a time limit instead.
  trap '' INT TERM HUP
  trap - EXIT
  [ "$interrupted" = 1 ] && status=130
  [ "$status" = 0 ] && [ "$unexpected" = 1 ] && status=6
  if [ "$owns_daemon" = 1 ]; then
    timeout 60 docker logs qr-pg > "$results/pg.log" 2>&1 || true
    for node in r1 r2 r3; do timeout 60 docker logs "qr-$node" > "$results/rabbit-$node.log" 2>&1 || true; done
  fi
  # One last sample, so that the end of the last run lies in an interval too.
  kill "$sampler" 2> /dev/null
  printf '%s\t%s\n' "$(date -u +%FT%TZ)" "$(head -1 /proc/stat)" >> "$results/stat-samples.tsv"
  write_session "$status" 2> /dev/null || true
  python3 "$bench/quiet_run.py" summary "$results" > /dev/null 2>> "$results/session.log"
  rc=$?
  if [ "$rc" = 3 ]; then
    say "some runs ended with exit 0 but left a missing or damaged file; summary.md lists them"
  elif [ "$rc" = 4 ]; then
    say "a verdict failed or is undecided; summary.md names them under Failed or disturbed"
    # A session that stopped early keeps the code of its reason.
    case "$status" in 0 | 6) status=8 ;; esac
  elif [ "$rc" != 0 ]; then
    say "the summary could not be written; see session.log"
  fi
  [ "$rc" = 0 ] || [ "$status" != 0 ] || status=6
  # Only a session that holds qr-lock may remove the services: the names could belong to another session.
  if [ "$owns_daemon" = 1 ]; then
    say "removing the services of project $project"
    # timeout runs the command in a process group of its own, so a Ctrl+C on the terminal does not reach it.
    if timeout -k 10 300 "${compose[@]}" down -v --remove-orphans > "$results/compose-down.log" 2>&1 \
        && timeout -k 10 60 docker rm -f -v qr-lock >> "$results/compose-down.log" 2>&1; then
      :
    else
      say "removing the services failed (see compose-down.log). Remove the rest with:"
      say "  docker compose -p $project -f $bench/quiet-run.compose.yml down -v --remove-orphans && docker rm -f -v qr-lock"
      [ "$status" != 0 ] || status=6
    fi
  fi
  # The status can change after session.json was written (summary, removal); the file keeps the final one. The server is
  # gone by now, so only exitCode is replaced.
  python3 - "$results/session.json" "$status" 2> /dev/null <<'PY' || true
import json, sys
session = json.load(open(sys.argv[1]))
session['exitCode'] = int(sys.argv[2])
json.dump(session, open(sys.argv[1], 'w'), indent=2)
PY
  say "exit $status"
  echo "Summary: $results/summary.md" >&8
  exit "$status"
}
trap finish EXIT
trap on_signal INT TERM HUP

# Take the names on the Docker daemon. docker create fails when the name is taken, so of two sessions only one gets it.
token=$(od -An -N16 -tx1 /dev/urandom | tr -d ' \n')
printf '%s\n' "$token" > "$lock"
export QR_TOKEN=$token
if ! run_child docker create --name qr-lock --label "$token_label=$token" "$lock_image" > "$results/lock.log" 2>&1; then
  # Ctrl+C can come after the daemon made it, and the daemon can finish it shortly after its client ended, so ask for a few
  # seconds. The random token says whether it is ours; another session's never matches.
  end=$((SECONDS + 4))
  while :; do
    if name_owners 2> /dev/null | awk -F'\t' -v t="$token" '$1 == "qr-lock" && $2 == t { found = 1 } END { exit !found }'; then
      owns_daemon=1; break
    fi
    [ "$interrupted" = 1 ] && [ $SECONDS -lt $end ] || break
    sleep 0.5
  done
  stop_if_interrupted
  fail 3 "the Docker lock qr-lock could not be created: $(tail -1 "$results/lock.log"). Another session may have just started; nothing was touched"
fi
owns_daemon=1
stop_if_interrupted
# With qr-lock held the project is ours: a leftover volume of an earlier session goes.
run_child "${compose[@]}" down -v --remove-orphans > /dev/null 2>&1
stop_if_interrupted
say "starting PostgreSQL and the three RabbitMQ nodes"
export QR_CHECKPOINT_TIMEOUT=$checkpoint_timeout
if ! run_child "${compose[@]}" up -d > "$results/compose-up.log" 2>&1; then
  stop_if_interrupted
  fail 4 "the services did not start: $(grep -v '^[[:space:]]*$' "$results/compose-up.log" | tail -1). Other ports can be chosen with QR_PG_PORT and QR_AMQP_PORT; see compose-up.log"
fi
# Tries the rest of the line until it succeeds or $1 seconds have passed. The limit holds in time, not in attempts, so
# each attempt has a short time limit of its own.
wait_until() {
  local end=$((SECONDS + ${QR_WAIT_SECONDS:-$1})); shift
  while ! "$@"; do
    stop_if_interrupted
    [ "$SECONDS" -lt "$end" ] || return 1
    sleep 2
  done
}
wait_until 180 run_child pg_sql 'SELECT 1' 10 > /dev/null
ready=$?
stop_if_interrupted
[ "$ready" = 0 ] || fail 4 "PostgreSQL did not answer within 3 minutes; see compose-up.log and pg.log"
cluster_nodes() {
  timeout --foreground -k 5 10 docker exec qr-r1 rabbitmqctl -q cluster_status --formatter json 2> /dev/null \
    | python3 -c 'import json, sys; print(len(json.load(sys.stdin).get("running_nodes", [])))' 2> /dev/null || echo 0
}
cluster_formed() { [ "$(cluster_nodes)" = 3 ]; }
wait_until 180 cluster_formed
stop_if_interrupted
if ! cluster_formed; then
  # Peer discovery can leave a node alone when all start at once; join it by hand.
  for node in r2 r3; do
    run_child timeout --foreground -k 5 120 docker exec "qr-$node" sh -c 'rabbitmqctl -q stop_app && rabbitmqctl -q reset && rabbitmqctl -q join_cluster rabbit@r1 && rabbitmqctl -q start_app' \
      >> "$results/compose-up.log" 2>&1
    stop_if_interrupted
  done
fi
cluster_formed || fail 4 "RabbitMQ did not form a cluster of three nodes; see compose-up.log"
login() { timeout --foreground -k 5 10 docker exec qr-r1 rabbitmqctl -q authenticate_user compare compare; }
wait_until 120 run_child login > /dev/null 2>&1
ready=$?
stop_if_interrupted
[ "$ready" = 0 ] || fail 4 "the RabbitMQ user compare could not log in within 2 minutes; see rabbit-r1.log"
export OUTBOX_COMPARISON_AMQP="amqp://compare:compare@127.0.0.1:$amqp_port/"
export OUTBOX_COMPARISON_HANG_AMQP="amqp://compare:compare@127.0.0.1:$amqp_r3_port/"
export OUTBOX_COMPARISON_RABBITMQ="rabbitmq://127.0.0.1:$amqp_port/"
export OUTBOX_BENCHMARK_SOURCE_COMMIT=$commit
e2e_connection="Host=127.0.0.1;Port=$pg_port;Username=postgres;Password=outbox_compare"
cmp_connection="$e2e_connection;Database=outbox_compare"

# --disable-build-servers leaves no build server behind, so there is none of this script's own to shut down.
stop_if_interrupted
say "building (no build servers are started)"
build() {
  local name=$1; shift
  if run_child dotnet build "$@" -c Release --nologo --disable-build-servers -p:RunAnalyzers=false > "$results/build/$name.log" 2>&1; then
    say "built $name"
  else
    stop_if_interrupted
    say "the build $name failed; see build/$name.log"; return 1
  fi
}
build e2e "$bench/Outbox.EndToEnd" --artifacts-path "$artifacts/e2e" || fail 5 "the build of Outbox.EndToEnd failed; see build/e2e.log"
e2e_dll="$artifacts/e2e/bin/Outbox.EndToEnd/release/Outbox.EndToEnd.dll"
failed_builds=""
[ "$step4" = 1 ] || [ "$hang" = 1 ] && builds=() # no framework phase
for entry in "${builds[@]+"${builds[@]}"}"; do
  if ! build "comparisons-${entry%%:*}" "$bench/Outbox.Comparisons" -p:WolverineVersion="${entry#*:}" \
      --artifacts-path "$artifacts/cmp-${entry#*:}"; then
    failed_builds+=" ${entry%%:*}"
    unexpected=1
    warnings+=("the comparisons build ${entry%%:*} failed, so its rows are recorded as failed and not run")
  fi
done
# Up to 10 minutes in a full run, which stops when the machine stays busy; a smoke or shared-host run does not wait.
for _ in $(seq 1 "$([ "$mode" = smoke ] || [ "$shared_host" = 1 ] && echo 1 || echo 60)"); do
  stop_if_interrupted
  busy=$(busy_percent 10)
  stop_if_interrupted
  [ "$busy" -le "$max_busy" ] && break
  say "waiting for the load to fall: ${busy}% busy"
done
if [ "$busy" -gt "$max_busy" ]; then
  [ "$mode" = full ] && [ "$shared_host" != 1 ] && fail 3 "the load stayed at ${busy}% (limit ${max_busy}%) for ten minutes after the build, so the full run stops"
  warnings+=("the load stayed at ${busy}% after the build")
fi

# ---- 1. facts. preflight.txt is the name benchmark-rules.md asks to keep with the results.
stop_if_interrupted
say "phase 1: facts and pg_test_fsync"
{
  echo "commit $commit"; git -C "$repo" status --short; echo
  echo "== machine"; machine_line; lscpu; echo; free -b; echo; uname -a; cat /proc/version
  echo "WSL_DISTRO_NAME=${WSL_DISTRO_NAME:-}"; echo "clock source: $(cat /sys/devices/system/clocksource/clocksource0/current_clocksource 2> /dev/null)"
  echo "/proc/pressure:"; for f in cpu io memory; do echo "$f: $(head -1 /proc/pressure/$f 2> /dev/null)"; done
  echo; echo "== docker"; timeout 60 docker version; timeout 60 docker info 2> /dev/null | grep -E 'Storage Driver|Docker Root Dir|Cgroup|Kernel Version|Operating System|CPUs|Total Memory'
  echo; echo "== file systems"
  echo "results: $(findmnt -n -o SOURCE,FSTYPE,OPTIONS -T "$results")"
  echo "repository: $(findmnt -n -o SOURCE,FSTYPE,OPTIONS -T "$repo")"
  root=$(timeout 60 docker info -f '{{.DockerRootDir}}' 2> /dev/null); echo "docker root $root: $(findmnt -n -o SOURCE,FSTYPE,OPTIONS -T "$root" 2> /dev/null)"
  echo "PostgreSQL data volume: $(timeout 60 docker volume inspect -f '{{.Mountpoint}}' "${project}_pgdata" 2> /dev/null)"
  timeout 60 docker exec qr-pg sh -c 'stat -c "device %d: %n" "$PGDATA" "$PGDATA/pg_wal"; df -hT "$PGDATA/pg_wal"'
  echo; echo "== dotnet"; dotnet --info | head -20
  echo; echo "== RabbitMQ"; rabbit version; rabbit cluster_status
} > "$results/preflight.txt" 2>&1
pg_sql "SELECT name || ' = ' || setting || coalesce(' ' || unit, '') FROM pg_settings WHERE name IN ('server_version', 'wal_sync_method',
  'max_wal_size', 'min_wal_size', 'checkpoint_timeout', 'checkpoint_completion_target', 'shared_buffers', 'synchronous_commit',
  'fsync', 'full_page_writes', 'wal_compression', 'log_checkpoints', 'track_wal_io_timing', 'wal_buffers') ORDER BY name" 60 \
  > "$results/facts/postgres-settings.txt"
code=$?
# Both facts are planned, so a failure counts (exit 6) and is listed under Failed or disturbed.
record facts postgres-settings "" "" "$code" "" "" "" "" "facts/postgres-settings.txt" "facts/postgres-settings.txt" "" "" "" "" "" ""
[ "$code" = 0 ] || say "warning: the PostgreSQL settings query failed, so facts/postgres-settings.txt is empty"
stop_if_interrupted
# The test file lies in the data directory, on the same device as pg_wal (preflight.txt shows both device numbers).
run_child timeout --foreground -k 5 600 docker exec -u postgres qr-pg sh -c "pg_test_fsync -s $fsync_seconds -f \"\$PGDATA/qr-fsync.tmp\"; status=\$?; rm -f \"\$PGDATA/qr-fsync.tmp\"; exit \$status" \
  > "$results/facts/pg_test_fsync.txt" 2>&1
code=$?
record facts pg_test_fsync "" "" "$code" "" "" "" "" "facts/pg_test_fsync.txt" "facts/pg_test_fsync.txt" "" "" "" "" "" ""
[ "$code" = 0 ] || say "warning: pg_test_fsync failed; see facts/pg_test_fsync.txt"
stop_if_interrupted
say "pg_test_fsync, $(pg_show wal_sync_method): $(python3 "$bench/quiet_run.py" fsync-line "$results/facts/pg_test_fsync.txt" "$(pg_show wal_sync_method)")"
write_session

run_phases
say "all phases done"
