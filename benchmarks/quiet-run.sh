#!/usr/bin/env bash
# One unattended session of every measurement today's code can make, for a quiet Linux machine (or the tuned WSL2 distro).
#
#   bash benchmarks/quiet-run.sh            the full run, under four hours (see --plan); checks first that the machine is quiet
#   bash benchmarks/quiet-run.sh --smoke    every phase with tiny sizes, in some minutes, to prove that all of it works
#   bash benchmarks/quiet-run.sh --plan     prints the phases, the counts and the calculated duration, and measures nothing
#
# Results go to $RESULTS, by default $HOME/results/quiet-<UTC time>. Every raw report is kept, a failed run is recorded and
# the rest goes on, and an interruption keeps what is finished. summary.md is written at the end, also after an error or
# Ctrl+C, and its path is printed. The script starts its own PostgreSQL 17.11 and a RabbitMQ 4.4 cluster of three nodes
# (benchmarks/quiet-run.compose.yml, project outbox-quiet-run, containers qr-*, ports 26432 and 26672) and removes only
# those at the end. It never stops anything it did not start. Only one session runs at a time (a lock in ~/.cache).
#
# On WSL2, turn off sleep on the Windows side, keep the terminal open and close heavy Windows programs before you leave it:
# the script cannot hold Windows awake, and its quiet check sees only the load inside WSL.
#
# Phases: 1 facts and pg_test_fsync, 2 counter checks, 3 checkpoint pilot (Q22), 4 sparse and steady cells (Q21) with a
# short classic-queue pair and one control run with the old event ids, 5 capacity at 3,000/s, 6 frameworks
# (benchmarks/Outbox.Comparisons built against Wolverine 6.59.1 and 7.4.3). The analysis is in benchmarks/quiet_run.py.
# Steps 4 and 7 of the plan add their arms here later.
set -uo pipefail

mode=full
[ $# -le 1 ] || { echo "usage: quiet-run.sh [--smoke | --plan]" >&2; exit 2; }
case "${1:-}" in
  "") ;;
  --smoke) mode=smoke ;;
  --plan) mode=plan ;;
  *) echo "usage: quiet-run.sh [--smoke | --plan]" >&2; exit 2 ;;
esac

repo="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
bench="$repo/benchmarks"
[ -x "$HOME/.dotnet/dotnet" ] && export PATH="$HOME/.dotnet:$PATH" DOTNET_ROOT="${DOTNET_ROOT:-$HOME/.dotnet}"
export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1
project=outbox-quiet-run
compose=(docker compose -p "$project" -f "$bench/quiet-run.compose.yml")
pg_port=${QR_PG_PORT:-26432}
amqp_port=${QR_AMQP_PORT:-26672}
export QR_PG_PORT=$pg_port QR_AMQP_PORT=$amqp_port
artifacts=${QR_ARTIFACTS:-$HOME/.cache/outbox-quiet-run}
max_busy=${QR_MAX_BUSY_PERCENT:-5}

# Sizes. A full run follows Q21 and Q22; a smoke run only proves that each phase works.
if [ "$mode" = smoke ]; then
  checkpoint_timeout=30s; warmup=200; fsync_seconds=1; quiet_seconds=5
  pilot_rate=50; pilot_seconds=75
  sparse_runs=1; sparse_seconds=10; steady_runs=2; steady_rate=100; steady_seconds=10
  classic_sparse_seconds=10; classic_steady_seconds=10; control_rate=10; control_seconds=15
  capacity_runs=1; capacity_seconds=5
  fw_rounds=2; fw_samples=1; fw_producer_iterations=2; fw_broker_iterations=2; fw_payloads=512; fw_batches=1
else
  checkpoint_timeout=5min; warmup=10000; fsync_seconds=5; quiet_seconds=60
  # The pilot must hold one whole checkpoint: after the CHECKPOINT before the run the next one starts at 5 min and, with a
  # completion target of 0.9, ends at about 9.5 min.
  pilot_rate=500; pilot_seconds=720
  sparse_runs=5; sparse_seconds=300; steady_runs=5; steady_rate=500; steady_seconds=120
  classic_sparse_seconds=300; classic_steady_seconds=120; control_rate=500; control_seconds=120
  capacity_runs=3; capacity_seconds=60
  # Six rounds, so each build goes first three times; five samples a cell (benchmark-rules.md).
  fw_rounds=6; fw_samples=5; fw_producer_iterations=200; fw_broker_iterations=30; fw_payloads=512,8192; fw_batches=1,100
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
e2e_runs=$((1 + 1 + sparse_runs + steady_runs + 2 + capacity_runs))
e2e_seconds=$((pilot_seconds + control_seconds + sparse_runs * sparse_seconds + steady_runs * steady_seconds
  + classic_sparse_seconds + classic_steady_seconds + capacity_runs * capacity_seconds + 60 * e2e_runs))
fw_round_seconds=$(( $(fw_process_seconds producer "$(count_rows "$fw_producer_rows")" "$fw_producer_iterations")
  + $(fw_process_seconds broker "$(count_rows "$fw_control_rows")" "$fw_broker_iterations")
  + $(fw_process_seconds broker "$(count_rows "$fw_broker_rows")" "$fw_broker_iterations") ))
fw_seconds=$((fw_rounds * ${#builds[@]} * fw_round_seconds))
setup_seconds=$([ "$mode" = smoke ] && echo 240 || echo 600)
total=$((setup_seconds + e2e_seconds + fw_seconds))

print_plan() {
  cat <<EOF
Mode: $mode. Results: ${RESULTS:-\$HOME/results/quiet-<UTC time>}
Services: PostgreSQL 17.11 (postgresql.conf, checkpoint_timeout $checkpoint_timeout) on 127.0.0.1:$pg_port, RabbitMQ 4.4
  cluster r1 r2 r3 on one machine, reached through r1 on 127.0.0.1:$amqp_port. Everything is built before the first run.
1 facts: commit, CPU, memory, kernel, WSL, clock source, Docker, file systems, PostgreSQL settings; pg_test_fsync -s $fsync_seconds
2 counters: Outbox.EndToEnd --check-counters and --check-event-ids
3 pilot: ${pilot_rate}/s, 1 event per commit, 8 KB, quorum queue, poll 5 s, ${pilot_seconds} s, warm-up $warmup; 60 s windows
4 cells: sparse 10/s for ${sparse_seconds} s x $sparse_runs, steady ${steady_rate}/s for ${steady_seconds} s x $steady_runs, in turns;
  classic queue: one sparse (${classic_sparse_seconds} s) and one steady (${classic_steady_seconds} s);
  control with the old ids (--event-ids upfront): ${control_rate}/s for ${control_seconds} s
5 capacity: ${capacity_rate}/s, 5 events per commit, ${capacity_seconds} s x $capacity_runs
6 frameworks: $fw_rounds round(s), each build in turns (w6 = Wolverine 6.59.1, w7 = 7.4.3, order alternating), separate
  processes for the producer lane ($fw_producer_rows), this library's broker row ($fw_control_rows)
  and the other broker rows ($fw_broker_rows); payloads $fw_payloads, batches $fw_batches,
  $fw_samples sample(s) of $fw_producer_iterations (producer) and $fw_broker_iterations (broker) iterations
End-to-end runs: $e2e_runs. A CHECKPOINT and a steal reading come before each run, a steal reading after it.
Calculated duration: about $((total / 60)) minutes (setup $((setup_seconds / 60)), end to end $((e2e_seconds / 60)), frameworks $((fw_seconds / 60)),
  of which one round of both builds about $((2 * fw_round_seconds / 60))).
On WSL2: turn off sleep on the Windows side, keep the terminal open and close heavy Windows programs. The script cannot hold
  Windows awake, and its quiet check sees only the load inside WSL.
EOF
}

if [ "$mode" = plan ]; then print_plan; exit 0; fi

# One session at a time. With the lock held, a qr-* container is a leftover of an earlier session and may go.
mkdir -p "$HOME/.cache"
lock="$HOME/.cache/outbox-quiet-run.lock"
exec 9> "$lock"
flock -n 9 || { echo "Another quiet run is active (it holds $lock). Nothing was touched." >&2; exit 3; }
exec 8>&1 # the terminal; messages go there also while a step's output goes to its log

for tool in docker dotnet python3 git flock setsid; do command -v "$tool" > /dev/null || { echo "$tool is missing" >&2; exit 2; }; done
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
started_services=0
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

foreign_containers() { docker ps --format '{{.Names}}' | grep -Ev '^qr-(pg|r1|r2|r3)$' || true; }
build_processes() { pgrep -af 'dotnet' | grep -E ' (build|test|msbuild)( |$)|MSBuild\.dll|testhost|vstest|VBCSCompiler' | grep -v "^$$ " || true; }

# Runs before the results folder is filled, so a refused start leaves nothing behind.
quiet_check() {
  local problems=() found busy
  found=$(foreign_containers)
  [ -n "$found" ] && problems+=("$(wc -l <<< "$found") containers of others are running: $(head -5 <<< "$found" | tr '\n' ' ')")
  found=$(build_processes)
  [ -n "$found" ] && problems+=("$(wc -l <<< "$found") dotnet build or test processes are running, for example: $(head -2 <<< "$found" | cut -c1-120 | tr '\n' ';')")
  say "checking for ${quiet_seconds} s that the machine is quiet"
  busy=$(busy_percent "$quiet_seconds")
  [ "$busy" -gt "$max_busy" ] && problems+=("the CPUs were ${busy}% busy over ${quiet_seconds} s (limit ${max_busy}%, QR_MAX_BUSY_PERCENT)")
  quiet_note="quiet check: CPUs ${busy}% busy over ${quiet_seconds} s"
  if [ ${#problems[@]} -gt 0 ]; then
    if [ "$mode" = full ]; then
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
say "mode $mode, results in $results"
say "$quiet_note"
for w in "${warnings[@]+"${warnings[@]}"}"; do say "warning: $w"; done
runs="$results/runs.tsv"
printf 'phase\tname\tbuild\tlane\texit\tstarted\tended\tstat_before\tstat_after\treport\tlog\trows\tversion\tpayloads\tbatches\tsamples\n' > "$runs"
last_message=""
fail() { last_message=$2; say "$2"; exit "$1"; }

record() { # phase name build lane exit started ended stat_before stat_after report log rows version payloads batches samples
  local IFS=$'\t'; echo "$*" >> "$runs"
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
    && run_child dotnet "$e2e_dll" --check-event-ids >> "$results/e2e/counters.log" 2>&1
  code=$?
  record counters counters "" "" "$code" "$start" "$(date -u +%FT%TZ)" "" "" "" e2e/counters.log "" "" "" "" ""
  stop_if_interrupted
}

# One end-to-end run: a CHECKPOINT, then the harness. A failure is recorded and the session goes on.
e2e() { # phase name rate seconds events_per_commit queue extra...
  local phase=$1 name=$2 rate=$3 seconds=$4 batch=$5 queue=$6; shift 6
  planned "$name" && return 0
  stop_if_interrupted
  local stem="$results/e2e/$name" before after code start
  local shape=(--producers 8 --consumers 8 --inbox-batch 1)
  [ "$batch" -gt 1 ] && shape=(--producers 8 --consumers 8 --inbox-batch 4 --concurrent-batches 4)
  pg_sql CHECKPOINT > /dev/null || say "warning: CHECKPOINT before $name failed"
  say "$phase: $name, ${rate}/s for ${seconds} s, $batch per commit, $queue queue"
  before=$(head -1 /proc/stat); start=$(date -u +%FT%TZ)
  OUTBOX_COMPARISON_CONNECTION=$e2e_connection run_child dotnet "$e2e_dll" --broker rabbitmq --rabbit-queue "$queue" --codec json \
    --bytes 8192 --inbox npgsql --poll-ms 5000 --offered-rate "$rate" --messages $((rate * seconds)) --warmup "$warmup" \
    --producer-batch "$batch" "${shape[@]}" --producer-queue 256 --p99-budget-ms 100 --durable-p99-budget-ms 100 \
    --run-timeout-seconds $((seconds + 600)) --drain-timeout-seconds 120 "$@" --output "$stem.json" > "$stem.log" 2>&1
  code=$?; after=$(head -1 /proc/stat)
  record "$phase" "$name" "" "" "$code" "$start" "$(date -u +%FT%TZ)" "$before" "$after" "e2e/$name.json" "e2e/$name.log" "" "" "" "" ""
  [ "$code" = 0 ] || say "$name failed with exit $code; see e2e/$name.log"
  stop_if_interrupted
}

reset_comparison() {
  pg_sql 'DROP DATABASE IF EXISTS outbox_compare WITH (FORCE)' > /dev/null && pg_sql 'CREATE DATABASE outbox_compare' > /dev/null
  docker exec qr-r1 sh -c 'rabbitmqctl -q delete_vhost / ; rabbitmqctl -q add_vhost / && rabbitmqctl -q set_permissions -p / compare ".*" ".*" ".*"' > /dev/null 2>&1
}
framework() { # round build version lane rows args...
  local round=$1 build=$2 version=$3 lane=$4 rows=$5; shift 5
  local name="r$round-$build-$lane" dll="$artifacts/cmp-$version/bin/Outbox.Comparisons/release/Outbox.Comparisons.dll"
  planned "$name" && return 0
  stop_if_interrupted
  local before after code start
  if [[ " $failed_builds " == *" $build "* ]]; then
    # Never the DLL of an earlier build: the figures would come from old code under the new commit.
    record frameworks "$name" "$build" "$lane" build-failed "" "" "" "" "frameworks/$name" "build/comparisons-$build.log" \
      "$rows" "$version" "$fw_payloads" "$fw_batches" "$fw_samples"
    say "$name not run: its build failed"
    return 0
  fi
  reset_comparison || say "warning: resetting the comparison database or vhost failed before $name"
  say "frameworks: $name"
  before=$(head -1 /proc/stat); start=$(date -u +%FT%TZ)
  OUTBOX_COMPARISON_CONNECTION=$cmp_connection OUTBOX_COMPARISON_LIBRARIES=$rows \
    OUTBOX_COMPARISON_PRODUCER_PAYLOADS=$fw_payloads OUTBOX_COMPARISON_PRODUCER_BATCH_SIZES=$fw_batches \
    OUTBOX_COMPARISON_BROKER_PAYLOADS=$fw_payloads OUTBOX_COMPARISON_BROKER_BATCH_SIZES=$fw_batches \
    run_child dotnet "$dll" --samples "$fw_samples" "$@" --output "$results/frameworks/$name" > "$results/frameworks/$name.log" 2>&1
  code=$?; after=$(head -1 /proc/stat)
  record frameworks "$name" "$build" "$lane" "$code" "$start" "$(date -u +%FT%TZ)" "$before" "$after" "frameworks/$name" \
    "frameworks/$name.log" "$rows" "$version" "$fw_payloads" "$fw_batches" "$fw_samples"
  [ "$code" = 0 ] || say "$name failed with exit $code; see frameworks/$name.log"
  stop_if_interrupted
}

run_phases() {
  phase "phase 2: counter checks"
  counters

  phase "phase 3: checkpoint pilot"
  e2e pilot pilot "$pilot_rate" "$pilot_seconds" 1 quorum

  # Cells in turns, then the classic pair and the control with the old ids.
  phase "phase 4: sparse and steady cells"
  e2e control control-upfront-ids "$control_rate" "$control_seconds" 1 quorum --event-ids upfront
  local i round entry order b v
  for i in $(seq 1 $((sparse_runs > steady_runs ? sparse_runs : steady_runs))); do
    [ "$i" -le "$sparse_runs" ] && e2e sparse "sparse-$i" 10 "$sparse_seconds" 1 quorum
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
  MODE=$mode STARTED=$stamp COMMIT=$commit DIRTY=$dirty WARN="$(printf '%s\n' "${warnings[@]+"${warnings[@]}"}")" \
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

pg_sql() { docker exec qr-pg psql -U postgres -d postgres -Atq -c "$1" 2> /dev/null; }
pg_show() { pg_sql "SHOW $1" || true; }

# A signal ends the running step at once: the step runs in the background, so the trap runs while the script waits for it.
# The step gets SIGTERM, and SIGKILL if it is still there after 10 s. The step is recorded, then the session stops.
interrupted=0
child=0
on_signal() {
  interrupted=1
  say "interrupted; ending the current step, then writing the summary and removing the services"
  if [ "$child" != 0 ]; then kill -TERM "$child" 2> /dev/null; fi
}
run_child() {
  "$@" 8>&- 9>&- &
  child=$!
  local code _
  wait "$child"; code=$?
  if [ "$interrupted" = 1 ]; then
    for _ in $(seq 1 20); do kill -0 "$child" 2> /dev/null || break; sleep 0.5; done
    if kill -KILL "$child" 2> /dev/null; then say "the step did not end on SIGTERM and was killed"; fi
    wait "$child" 2> /dev/null
    code=130
  fi
  child=0
  return "$code"
}
stop_if_interrupted() { [ "$interrupted" = 0 ] || exit 130; }

finish() {
  local status=$?
  # A second Ctrl+C must not cut the removal of the services short.
  trap '' INT TERM HUP
  trap - EXIT
  [ "$interrupted" = 1 ] && [ "$status" = 0 ] && status=130
  if [ "$started_services" = 1 ]; then
    docker logs qr-pg > "$results/pg.log" 2>&1 || true
    for node in r1 r2 r3; do docker logs "qr-$node" > "$results/rabbit-$node.log" 2>&1 || true; done
  fi
  write_session "$status" 2> /dev/null || true
  python3 "$bench/quiet_run.py" summary "$results" > /dev/null 2>> "$results/session.log" \
    || echo "The summary could not be written; see session.log." >&2
  if [ "$started_services" = 1 ]; then
    say "removing the services of project $project"
    # In a session of its own, so that a Ctrl+C on the terminal does not reach it.
    if ! setsid -w "${compose[@]}" down -v --remove-orphans > "$results/compose-down.log" 2>&1; then
      say "removing the services failed (see compose-down.log). Remove the rest with:"
      say "  docker compose -p $project -f $bench/quiet-run.compose.yml down -v --remove-orphans"
    fi
  fi
  echo "Summary: $results/summary.md" >&8
  exit "$status"
}
trap finish EXIT
trap on_signal INT TERM HUP

# Services of this project only. With the lock held, a leftover is of an earlier session of this script and goes first.
"${compose[@]}" down -v --remove-orphans > /dev/null 2>&1 || true
stop_if_interrupted
say "starting PostgreSQL and the three RabbitMQ nodes"
started_services=1
if ! QR_CHECKPOINT_TIMEOUT=$checkpoint_timeout "${compose[@]}" up -d > "$results/compose-up.log" 2>&1; then
  fail 4 "the services did not start: $(grep -v '^[[:space:]]*$' "$results/compose-up.log" | tail -1). Other ports can be chosen with QR_PG_PORT and QR_AMQP_PORT; see compose-up.log"
fi
for _ in $(seq 1 90); do pg_sql 'SELECT 1' > /dev/null && break; stop_if_interrupted; sleep 2; done
cluster_nodes() {
  docker exec qr-r1 rabbitmqctl -q cluster_status --formatter json 2> /dev/null \
    | python3 -c 'import json, sys; print(len(json.load(sys.stdin).get("running_nodes", [])))' 2> /dev/null || echo 0
}
for _ in $(seq 1 90); do [ "$(cluster_nodes)" = 3 ] && break; stop_if_interrupted; sleep 2; done
if [ "$(cluster_nodes)" != 3 ]; then
  # Peer discovery can leave a node alone when all start at once; join it by hand.
  for node in r2 r3; do
    docker exec "qr-$node" sh -c 'rabbitmqctl -q stop_app && rabbitmqctl -q reset && rabbitmqctl -q join_cluster rabbit@r1 && rabbitmqctl -q start_app' \
      >> "$results/compose-up.log" 2>&1 || true
  done
fi
[ "$(cluster_nodes)" = 3 ] || fail 4 "RabbitMQ did not form a cluster of three nodes; see compose-up.log"
for _ in $(seq 1 60); do docker exec qr-r1 rabbitmqctl -q authenticate_user compare compare > /dev/null 2>&1 && break; sleep 2; done
export OUTBOX_COMPARISON_AMQP="amqp://compare:compare@127.0.0.1:$amqp_port/"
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
for entry in "${builds[@]}"; do
  if ! build "comparisons-${entry%%:*}" "$bench/Outbox.Comparisons" -p:WolverineVersion="${entry#*:}" \
      --artifacts-path "$artifacts/cmp-${entry#*:}"; then
    failed_builds+=" ${entry%%:*}"
    warnings+=("the comparisons build ${entry%%:*} failed, so its rows are recorded as failed and not run")
  fi
done
# Up to 10 minutes in a full run; a smoke run does not wait.
for _ in $(seq 1 "$([ "$mode" = smoke ] && echo 1 || echo 60)"); do
  stop_if_interrupted
  busy=$(busy_percent 10)
  [ "$busy" -le "$max_busy" ] && break
  say "waiting for the load to fall: ${busy}% busy"
done
[ "$busy" -le "$max_busy" ] || warnings+=("the load stayed at ${busy}% after the build")

# ---- 1. facts. preflight.txt is the name benchmark-rules.md asks to keep with the results.
stop_if_interrupted
say "phase 1: facts and pg_test_fsync"
{
  echo "commit $commit"; git -C "$repo" status --short; echo
  echo "== machine"; machine_line; lscpu; echo; free -b; echo; uname -a; cat /proc/version
  echo "WSL_DISTRO_NAME=${WSL_DISTRO_NAME:-}"; echo "clock source: $(cat /sys/devices/system/clocksource/clocksource0/current_clocksource 2> /dev/null)"
  echo "/proc/pressure:"; for f in cpu io memory; do echo "$f: $(head -1 /proc/pressure/$f 2> /dev/null)"; done
  echo; echo "== docker"; docker version; docker info 2> /dev/null | grep -E 'Storage Driver|Docker Root Dir|Cgroup|Kernel Version|Operating System|CPUs|Total Memory'
  echo; echo "== file systems"
  echo "results: $(findmnt -n -o SOURCE,FSTYPE,OPTIONS -T "$results")"
  echo "repository: $(findmnt -n -o SOURCE,FSTYPE,OPTIONS -T "$repo")"
  root=$(docker info -f '{{.DockerRootDir}}' 2> /dev/null); echo "docker root $root: $(findmnt -n -o SOURCE,FSTYPE,OPTIONS -T "$root" 2> /dev/null)"
  echo "PostgreSQL data volume: $(docker volume inspect -f '{{.Mountpoint}}' "${project}_pgdata" 2> /dev/null)"
  docker exec qr-pg sh -c 'stat -c "device %d: %n" "$PGDATA" "$PGDATA/pg_wal"; df -hT "$PGDATA/pg_wal"'
  echo; echo "== dotnet"; dotnet --info | head -20
  echo; echo "== RabbitMQ"; docker exec qr-r1 rabbitmqctl -q version; docker exec qr-r1 rabbitmqctl -q cluster_status
} > "$results/preflight.txt" 2>&1
pg_sql "SELECT name || ' = ' || setting || coalesce(' ' || unit, '') FROM pg_settings WHERE name IN ('server_version', 'wal_sync_method',
  'max_wal_size', 'min_wal_size', 'checkpoint_timeout', 'checkpoint_completion_target', 'shared_buffers', 'synchronous_commit',
  'fsync', 'full_page_writes', 'wal_compression', 'log_checkpoints', 'track_wal_io_timing', 'wal_buffers') ORDER BY name" \
  > "$results/facts/postgres-settings.txt"
# The test file lies in the data directory, on the same device as pg_wal (preflight.txt shows both device numbers).
run_child docker exec -u postgres qr-pg sh -c "pg_test_fsync -s $fsync_seconds -f \"\$PGDATA/qr-fsync.tmp\"; status=\$?; rm -f \"\$PGDATA/qr-fsync.tmp\"; exit \$status" \
  > "$results/facts/pg_test_fsync.txt" 2>&1 || warnings+=("pg_test_fsync failed; see facts/pg_test_fsync.txt")
stop_if_interrupted
say "pg_test_fsync, $(pg_show wal_sync_method): $(python3 "$bench/quiet_run.py" fsync-line "$results/facts/pg_test_fsync.txt" "$(pg_show wal_sync_method)")"
write_session

run_phases
say "all phases done"
