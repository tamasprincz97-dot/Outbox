#!/usr/bin/env bash
# The whole pending quiet-host benchmark programme in one run, for WSL2 Ubuntu on a quiet Windows machine (or a native
# Linux host). Production runs Linux with server GC, so these numbers decide time; the cloud VM cannot.
# What runs, how long, and what to send back: docs/performance/quiet-host-run-2026-12-09.md, or `--help` / `--list`.
#
#   bash benchmarks/run-quiet-host.sh --list               stages, steps, durations, what is not available yet
#   bash benchmarks/run-quiet-host.sh --dry-run            every command, nothing runs
#   bash benchmarks/run-quiet-host.sh --smoke              every stage at its smallest size (about 40 minutes)
#   bash benchmarks/run-quiet-host.sh --short              the key benchmarks only (about 4.5 hours, an estimate; see
#                                                          docs/performance/key-benchmarks-2026-12-10.md)
#   bash benchmarks/run-quiet-host.sh                      the whole programme (about 17 hours)
#   bash benchmarks/run-quiet-host.sh --resume             continue the newest run under ~/quiet-host-runs
#
# This script only calls the existing harnesses: benchmarks/net11-runtime-async/{matrix,hostprobe,analyze,reanalyze,
# verify_arms}.py, benchmarks/Outbox.Micro/micro.py, benchmarks/Outbox.Gates/host.sh, BenchmarkDotNet through
# Princz.Outbox.Benchmark with the schedule of ci/micro-measure.sh, and benchmarks/compose.yml.
# shellcheck disable=SC2317  # the step functions run through run_step and the trap handler, which shellcheck cannot follow
set -euo pipefail

repo="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$repo"
here=benchmarks/net11-runtime-async
compose=benchmarks/compose.yml
snapshot=docs/performance/data/net11-runtime-async-2026-12-09
py=python3

# ---------- options ----------
out=""
resume=0
dry=0
smoke=0
short=0
force=0
install_sdks=0
only=""
skip=""
host_class=dedicated
seed=""
micro_rounds=10
probe_seconds=60
min_free_gb=40

# ---------- the programme ----------
# step|stage number|stage name|estimate|what it does
steps_table() {
  cat << 'EOF'
preflight|0|preflight|2 min|WSL, SDKs 10 and 11, Docker, python3, disk, git state, host info, harness tests, 60 s quietness probe
micro-p08-wks|1|micro|10 min|P08 notifier wake (AsyncWakeEvent vs channel), 10 rounds, workstation GC, A/A arm ControlAgain
micro-p08-srv|1|micro|10 min|P08 again with server GC (DOTNET_gcServer=1)
micro-p09-wks|1|micro|20 min|P09 LinkedPool vs BoxPool vs Lock+Stack at Threads 1, 2, 4 and 8, workstation GC, A/A arm
micro-p09-srv|1|micro|20 min|P09 again with server GC
micro-n26-wks|1|micro|65 min|N26 send lock: DotNext, SemaphoreSlim, Own (arm C), PooledFifo, MutexSlim, MutexSlimDirect; workstation GC
micro-n26-srv|1|micro|65 min|N26 again with server GC
micro-deadlinewait-wks|1|micro|10 min|B12 DeadlineWait micro N29 (WaitAsync+ContinueWith, its A/A copy, DeadlineWait, plain-await floor), workstation GC
micro-deadlinewait-srv|1|micro|10 min|N29 again with server GC
micro-n30-wks|1|micro|20 min|N30 notifier arms: old channel, DotNext AsyncAutoResetEvent, AsyncWakeEvent; pending and suspended wakes, 1 and 4 lanes, workstation GC, A/A arm
micro-n30-srv|1|micro|20 min|N30 again with server GC
matrix-main|2|matrix|4 h|lanes A, B, C, all transports, the seven arms plus n10-shared#2 in every round (the guide's design)
matrix-null|2|matrix|1 h 45 min|null session, lanes A and B: every arm label runs the reference (false-positive rate of the rule)
matrix-f1-rollforward|2|matrix|1 h 15 min|F1/N1 step 1: roll-forward arms (n10 DLLs on .NET 11), lanes A and B, NATS and Dekaf
matrix-f1-tier-on|2|matrix|1 h|F1/N1 step 2: lane A, NATS and Dekaf, 10 s minimum warm-up, tiering as shipped
matrix-f1-pgo-off|2|matrix|1 h|the same with DOTNET_TieredPGO=0
matrix-f1-tier-off|2|matrix|1 h|the same with DOTNET_TieredCompilation=0
matrix-servergc|2|matrix|1 h 45 min|lanes A and B, all transports, the seven arms, server GC (DOTNET_gcServer=1)
laneb-notifier|3|laneb|40 min|lane B, n10-shared and its A/A copy, all transports: AsyncWakeEvent wake latency, DeadlineWait B/msg, BoxPool contention
analysis|4|analysis|5 min|verify_arms.py (strict), analyze.py --out, reanalyze.py --clean s2c per session; micro.py report per micro run
package|5|package|5 min|MANIFEST.md and a tar.gz of the results (binaries left out) beside the results folder
EOF
}

stage_names="preflight micro matrix laneb analysis package"
# --short: the key benchmarks of docs/performance/key-benchmarks-2026-12-10.md, reduced in micro_filters and matrix_args.
# Estimate (sessions scaled from the full-size estimates): preflight 2 min, micro-p09-srv 15 min, matrix-main 25 min,
# matrix-null 40 min, matrix-f1-rollforward 45 min, matrix-f1-tier-on 1 h, matrix-servergc 1 h 5 min, analysis and
# package 10 min: about 4.5 hours.
short_steps="preflight micro-p09-srv matrix-main matrix-null matrix-f1-rollforward matrix-f1-tier-on matrix-servergc analysis package"
in_short() { [ "$short" = 0 ] || case " $short_steps " in *" $1 "*) return 0 ;; *) return 1 ;; esac; }
all_steps() { steps_table | cut -d'|' -f1; }
step_field() { steps_table | awk -F'|' -v s="$1" -v f="$2" '$1 == s { print $f }'; }

# Items the docs want on the quiet host for which no harness exists in this checkout yet: listed, never invented.
has_class() { grep -rqsE "class [A-Za-z0-9_]*$1" --include='*.cs' Princz.Outbox.Benchmark/Benchmarks 2> /dev/null; }
deadlinewait_class() {  # the class the *DeadlineWait* filter of the micro-deadlinewait steps selects (N29_DeadlineWait)
  grep -rhosE "class [A-Za-z0-9_]*DeadlineWait[A-Za-z0-9_]*" --include='*.cs' Princz.Outbox.Benchmark/Benchmarks 2> /dev/null \
    | sed 's/^class //' | sort -u | tr '\n' ' ' | sed 's/ $//'
}
availability() {
  if has_class 'DeadlineWait[A-Za-z0-9_]*'; then
    echo "B12 DeadlineWait micro: available ($(deadlinewait_class), steps micro-deadlinewait-*)"
  else
    echo "B12 DeadlineWait micro: not available yet (no DeadlineWait benchmark class); steps micro-deadlinewait-* skip themselves"
  fi
  if has_class 'RuntimeAsyncWindowBenchmarks' && grep -q RuntimeAsyncWindow "$here/matrix.py"; then
    echo "B18 RuntimeAsyncWindowBenchmarks: available, runs in matrix-main lane C"
  else
    echo "B18 RuntimeAsyncWindowBenchmarks (D2's cause): not available yet (no class, or not in matrix.py's lane C filter)"
  fi
  echo "B23 task-like PooledValueTask probe: not available yet (an SDK 11 compile probe, not a timing item)"
  echo "N26 A/A arm: not available (N26 has no ControlAgain; micro.py judges it informational)"
  echo "Not in this programme, also waiting for a quiet Linux host: bash benchmarks/remaining-runs.sh o1|capacity"
}

usage() {
  cat << EOF
Usage: bash benchmarks/run-quiet-host.sh [options]

Runs the pending quiet-host benchmark programme (stages 0-5) and collects every result under one folder, then packs it.

Recommended (from the repository root, in WSL2 Ubuntu, clone under \$HOME, Docker Desktop quit, nothing else running):
  bash benchmarks/run-quiet-host.sh --dry-run        # read what will run
  bash benchmarks/run-quiet-host.sh --smoke          # prove the wiring, about 40 minutes, results in ~/quiet-host-runs/<time>-smoke
  bash benchmarks/run-quiet-host.sh --short          # the key benchmarks only, about 4.5 hours (an estimate)
  bash benchmarks/run-quiet-host.sh                  # the real run, about 17 hours; Ctrl-C stops cleanly
  bash benchmarks/run-quiet-host.sh --resume         # after a stop, a crash or a reboot: continues where it stopped
Over two nights: --skip matrix (about 5 hours), then --resume (about 12 hours), from the same checkout: --resume checks
all completed measurements against the current commit and uncommitted state (sources.tsv).
Then send back the .tar.gz the last line names. Keep the WSL window open all night: a closed window stops the run like
a Ctrl-C (closing the last one can stop the whole distro); --resume continues it.

Options:
  --out DIR          results folder (default ~/quiet-host-runs/<YYYYmmdd-HHMM>, -smoke or -short appended with --smoke or
                     --short); never inside the repository
  --resume           skip measuring steps already done in --out (default: the newest folder under ~/quiet-host-runs); an
                     interrupted matrix step continues inside its session, an interrupted micro step starts again;
                     preflight, analysis and package always run again; --smoke, --short, --micro-rounds, --host-class,
                     --seed and --probe-seconds come from the run's options.env unless given again. Measuring requires
                     the same source as all done measurements, including ones excluded by --only or --skip
  --only LIST        run only these steps; LIST is comma-separated stage numbers (0-5), stage names
                     ($stage_names) or step names (see --list)
  --skip LIST        leave these out (same tokens)
  --dry-run          print every command and change nothing
  --smoke            every stage at its smallest size: 1 micro round of a short schedule with two arms per item (N26:
                     Control and both MutexSlim arms), one matrix lane A session at one transport and arm, one lane B
                     run per other session
  --short            the key benchmarks only (docs/performance/key-benchmarks-2026-12-10.md), about 4.5 hours (an
                     estimate): $short_steps;
                     P09 at Threads 1, 4 and 8, server GC; smaller matrix sessions (see --dry-run); the other steps are
                     skipped and logged; --only and --skip narrow it further; not with --smoke
  --force           continue past a refusal of the preflight (noisy host, other dotnet processes, nested worktree, little
                     disk, repository on /mnt, Docker Desktop); the reason is written into preflight.txt
  --install-sdks     install the missing .NET SDKs (channel 10.0 and 11.0.100) into ~/.dotnet with dotnet-install.sh
  --host-class C     micro.py --host-class (default dedicated: the tuned WSL2 distro counts as the Linux host since 2026-12-06)
  --seed N           matrix.py --seed for new sessions (default: matrix.py draws one and stores it in session.json)
  --micro-rounds N   OUTBOX_MICRO_ROUNDS for the micro steps (default 10; micro.py judges 9 of 10)
  --probe-seconds N  length of the preflight quietness probe (default 60; 5 with --smoke)
  --list             stages, steps, durations and the items not available yet
  -h, --help         this text

Stages and estimated durations on a 20-processor WSL2 host (the 2026-12-09 matrix session took 3 h 40 min):
$(steps_table | awk -F'|' '{ printf "  %-24s %-2s %-9s %-12s\n", $1, $2, $3, $4 }')
  total about 17 hours; the matrix stage alone about 12 hours. --short: about 4.5 hours (an estimate).

To stop after the current run of a matrix step: touch <out>/2-matrix/<step>/STOP, then --resume later.
EOF
}

list_steps() {
  echo "step                     stage            estimate      what"
  steps_table | awk -F'|' '{ printf "%-24s %s %-14s %-13s %s\n", $1, $2, $3, $4, $5 }'
  echo
  echo "--short (about 4.5 hours, an estimate; reduced sizes in --short --dry-run): $short_steps"
  echo
  availability
}

given=" "  # the options named on this command line (a resumed run takes the others from its options.env)
while [ $# -gt 0 ]; do
  case $1 in --smoke|--host-class|--micro-rounds|--seed|--probe-seconds) given+="$1 " ;; esac
  case $1 in
    --out) out=${2:?--out needs a folder}; shift ;;
    --resume) resume=1 ;;
    --only) only=${2:?--only needs a list}; shift ;;
    --skip) skip=${2:?--skip needs a list}; shift ;;
    --dry-run) dry=1 ;;
    --smoke) smoke=1 ;;
    --short) short=1 ;;
    --force) force=1 ;;
    --install-sdks) install_sdks=1 ;;
    --host-class) host_class=${2:?--host-class needs shared, dedicated or bare-metal}; shift ;;
    --seed) seed=${2:?--seed needs a number}; shift ;;
    --micro-rounds) micro_rounds=${2:?--micro-rounds needs a number}; shift ;;
    --probe-seconds) probe_seconds=${2:?--probe-seconds needs a number}; shift ;;
    --list) list_steps; exit 0 ;;
    -h|--help) usage; exit 0 ;;
    *) echo "unknown option $1 (see --help)" >&2; exit 2 ;;
  esac
  shift
done

if [ "$smoke" = 1 ] && [ "$short" = 1 ]; then echo "--short and --smoke are two sizes; choose one" >&2; exit 2; fi
[[ "$micro_rounds" =~ ^[1-9][0-9]*$ ]] || { echo "--micro-rounds must be a positive whole number" >&2; exit 2; }
[[ "$probe_seconds" =~ ^[1-9][0-9]*$ ]] || { echo "--probe-seconds must be a positive whole number" >&2; exit 2; }
[ -z "$seed" ] || [[ "$seed" =~ ^[0-9]+$ ]] || { echo "--seed must be a whole number" >&2; exit 2; }
case $host_class in shared|dedicated|bare-metal) ;; *) echo "--host-class must be shared, dedicated or bare-metal" >&2; exit 2 ;; esac

# Every token of --only/--skip must name something, so a typo does not silently run (or skip) everything.
check_tokens() {
  local token
  for token in ${1//,/ }; do
    case " 0 1 2 3 4 5 $stage_names $(all_steps | tr '\n' ' ') " in
      *" $token "*) ;;
      *) echo "unknown stage or step '$token' (see --list)" >&2; exit 2 ;;
    esac
  done
}
check_tokens "$only"
check_tokens "$skip"

matches() {  # matches STEP LIST: the step is named by LIST (step, stage number or stage name)
  local token
  for token in ${2//,/ }; do
    if [ "$token" = "$1" ] || [ "$token" = "$(step_field "$1" 2)" ] || [ "$token" = "$(step_field "$1" 3)" ]; then return 0; fi
  done
  return 1
}
selected() {
  if [ -n "$only" ] && ! matches "$1" "$only"; then return 1; fi
  if [ -n "$skip" ] && matches "$1" "$skip"; then return 1; fi
  return 0
}

# ---------- the results folder ----------
runs_root=$HOME/quiet-host-runs
if [ -z "$out" ]; then
  if [ "$resume" = 1 ]; then
    out=$(find "$runs_root" -mindepth 1 -maxdepth 1 -type d 2> /dev/null | sort | tail -1)
    [ -n "$out" ] || { echo "--resume: no run under $runs_root; give --out" >&2; exit 2; }
  else
    out=$runs_root/$(date +%Y%m%d-%H%M)
    [ "$smoke" = 1 ] && out=$out-smoke
    [ "$short" = 1 ] && out=$out-short
  fi
fi
mkdir_p() { if [ "$dry" = 0 ]; then mkdir -p "$@"; fi; }
case $out in
  *[[:space:]]*) echo "--out '$out' contains white space; BenchmarkDotNet and the arm builds take it apart. Choose a path without" >&2
                 exit 2 ;;
esac
out_parent=$(dirname "$out")
mkdir_p "$out_parent"
if [ -d "$out_parent" ]; then out=$(cd "$out_parent" && pwd)/$(basename "$out"); fi
case "$out/" in
  "$repo"/*) echo "--out $out lies inside the repository: results never go into the checkout (or its committed snapshot)" >&2; exit 2 ;;
  /mnt/*) echo "--out $out is on the Windows file system (9P, slow, and the fsync probes would measure it); use a folder under \$HOME" >&2
          exit 2 ;;
esac
status_file=$out/status.tsv
options_file=$out/options.env
if [ "$resume" = 0 ] && [ -e "$status_file" ]; then
  echo "$out already holds a run (status.tsv); continue it with --resume, or choose another --out" >&2; exit 2
fi
if [ "$resume" = 1 ] && [ ! -e "$status_file" ] && [ "$dry" = 0 ]; then
  echo "--resume: $out has no status.tsv; nothing to resume" >&2; exit 2
fi
# A resumed run keeps the sizes it started with: a --smoke folder resumed without --smoke would otherwise get full-size
# micro runs, and matrix.py refuses a session whose options changed.
if [ "$resume" = 1 ] && [ -e "$options_file" ]; then
  stored() { sed -n "s/^$1=//p" "$options_file" | tail -1; }
  if [ "$(stored smoke)" = 1 ] && [ "$smoke" = 0 ]; then echo "resuming a --smoke run: --smoke applies"; smoke=1; fi
  if [ "$(stored smoke)" = 0 ] && [ "$smoke" = 1 ]; then
    echo "--resume --smoke: $out is a full run; resume it without --smoke" >&2; exit 2
  fi
  if [ "$(stored short)" = 1 ] && [ "$short" = 0 ]; then echo "resuming a --short run: --short applies"; short=1; fi
  if [ "$(stored short)" != 1 ] && [ "$short" = 1 ]; then
    echo "--resume --short: $out is not a --short run; resume it without --short" >&2; exit 2
  fi
  case $given in *" --micro-rounds "*) ;; *) micro_rounds=$(stored micro_rounds) ;; esac
  case $given in *" --host-class "*) ;; *) host_class=$(stored host_class) ;; esac
  case $given in *" --seed "*) ;; *) seed=$(stored seed) ;; esac
  case $given in *" --probe-seconds "*) ;; *) probe_seconds=$(stored probe_seconds) ;; esac
fi
mkdir_p "$out/logs"
if [ "$dry" = 0 ] && [ ! -e "$options_file" ]; then
  printf 'smoke=%s\nshort=%s\nmicro_rounds=%s\nhost_class=%s\nseed=%s\nprobe_seconds=%s\n' \
    "$smoke" "$short" "$micro_rounds" "$host_class" "$seed" "$probe_seconds" > "$options_file"
fi
if [ "$smoke" = 1 ] && [ "$probe_seconds" = 60 ]; then probe_seconds=5; fi
if [ "$smoke" = 1 ]; then min_free_gb=5; fi

# ---------- helpers ----------
# The SDK resolution matrix.py uses: ~/.dotnet first when it holds a muxer. Then only ~/.dotnet counts: that muxer does
# not see an SDK or runtime installed elsewhere (apt's /usr/lib/dotnet), so both majors must be in ~/.dotnet.
use_home_dotnet() { export PATH="$HOME/.dotnet:$HOME/.dotnet/tools:$PATH" DOTNET_ROOT="$HOME/.dotnet"; }
if [ -x "$HOME/.dotnet/dotnet" ]; then use_home_dotnet; fi
export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1
# No MSBuild node or compiler server may outlive a build: matrix.py refuses to start while any dotnet process runs.
export MSBUILDDISABLENODEREUSE=1 DOTNET_CLI_USE_MSBUILD_SERVER=0 UseSharedCompilation=false

say() { echo "$(date '+%F %T') $*"; }
mark() {
  say "$*"
  if [ "$dry" = 0 ]; then echo "$(date '+%F %T') $*" >> "$out/timeline.txt"; fi
}
# x runs a command, or with --dry-run prints it (shell-quoted, so it can be pasted).
x() {
  if [ "$dry" = 1 ]; then
    printf '  $'; printf ' %q' "$@"; printf '\n'
  else
    "$@"
  fi
}
warn() { echo "WARNING: $*"; warnings+=("$*"); }
refuse() {
  if [ "$force" = 1 ]; then warn "(forced past) $*"; else echo "REFUSED: $* (--force continues anyway)" >&2; refused=1; fi
}

status_of() {
  if [ -e "$status_file" ]; then awk -F'\t' -v s="$1" '$1 == s { st = $2 } END { print st }' "$status_file"; fi
}
set_status() {  # set_status STEP STATE STARTED ENDED SECONDS EXIT
  [ "$dry" = 1 ] && return 0
  local tmp=$status_file.tmp
  { [ -e "$status_file" ] && awk -F'\t' -v s="$1" '$1 != s' "$status_file"; printf '%s\t%s\t%s\t%s\t%s\t%s\n' "$@"; } > "$tmp" || true
  mv "$tmp" "$status_file"
}

# The source identity of each step: commit and dirty-tree digest as matrix.py's source_state computes them (git status
# with untracked files, git diff HEAD --binary and the untracked files' contents), so a step is bound to the checkout
# that built and measured it. sources.tsv: step, commit, dirty digest, time; the last line of a step counts.
sources_file=$out/sources.tsv
source_identity() {
  "$py" -B -c 'import sys; sys.path.insert(0, sys.argv[1]); import matrix
s = matrix.source_state(sys.argv[2]); print(s["commit"] or "unknown", s["dirtyDigest"] or "unknown")' "$here" "$repo"
}
source_of() {  # source_of STEP: "<commit> <dirty digest>" the step was last started from, or nothing
  if [ -e "$sources_file" ]; then awk -F'\t' -v s="$1" '$1 == s { id = $2 " " $3 } END { print id }' "$sources_file"; fi
}
set_source() {  # set_source STEP
  [ "$dry" = 1 ] && return 0
  printf '%s\t%s\t%s\t%s\n' "$1" "${source_id% *}" "${source_id#* }" "$(date '+%F %T')" >> "$sources_file"
}
short_source() { [ -z "$1" ] || awk '{ printf "%s dirty %s", substr($1, 1, 12), substr($2, 1, 12) }' <<< "$1"; }
# Filters choose what to run, not which earlier measurements share the folder. Reporting alone can inspect old results.
check_resume_sources() {
  [ "$resume" = 1 ] || return 0
  local step recorded differ="" unknown="" measuring=0
  for step in $(all_steps); do
    case $step in preflight|analysis|package) continue ;; esac
    if selected "$step" && in_short "$step"; then measuring=1; break; fi
  done
  [ "$measuring" = 1 ] && [ -f "$status_file" ] || return 0
  while read -r step; do
    case $step in preflight|analysis|package) continue ;; esac
    recorded=$(source_of "$step")
    if [ -z "$recorded" ]; then unknown+=" $step"
    elif [ "$recorded" != "$source_id" ]; then differ+="  $step: $(short_source "$recorded")"$'\n'; fi
  done < <(awk -F'\t' '$2 == "done" { print $1 }' "$status_file")
  [ -z "$unknown" ] || warn "done step(s) without a recorded source (a run from before sources.tsv):$unknown"
  if [ -n "$differ" ]; then
    echo "--resume: these done steps were measured from another source than this checkout ($(short_source "$source_id")):" >&2
    printf '%s' "$differ" >&2
    echo "check out that commit with the same uncommitted state, or start a new --out; one run folder holds one source" >&2
    exit 2
  fi
}

services_started=0
# Before every `down -v`: the containers' logs and final state (a broker that died or was OOM-killed mid-session leaves
# its cause here, not in the removed container), into logs/containers-<step, or the time outside a step>.log.
save_container_logs() {
  [ "$dry" = 1 ] && return 0
  local service
  {
    echo "== $(date '+%F %T') before down -v"
    docker compose -f "$compose" logs --no-color || true
    for service in pg rabbit kafka nats; do
      docker inspect -f "outbox-comparisons-$service status {{.State.Status}} exit {{.State.ExitCode}} OOMKilled {{.State.OOMKilled}} started {{.State.StartedAt}} finished {{.State.FinishedAt}}" \
        "outbox-comparisons-$service" || true
    done
  } >> "$out/logs/containers-${current_step:-$(date +%Y%m%d-%H%M%S)}.log" 2>&1 || true
}
services_up() {
  # Fresh containers with their ports published, as benchmarks/remaining-runs.sh does; WAL timing on, as in the
  # 2026-12-09 session (lane B reads msPerWalSync).
  save_container_logs
  x env PG_TRACK_WAL_IO_TIMING=on docker compose -f "$compose" down -v
  services_started=1
  x env PG_TRACK_WAL_IO_TIMING=on docker compose -f "$compose" up -d --wait pg rabbit kafka nats
  if [ "$dry" = 0 ]; then
    local service
    for service in pg rabbit kafka nats; do
      docker ps --filter "name=outbox-comparisons-$service" --format '{{.Ports}}' | grep -q -- '->' \
        || { echo "$service has no published port" >&2; return 1; }
    done
  fi
}
services_down() {
  save_container_logs
  x docker compose -f "$compose" down -v
  services_started=0
}
build_servers_down() {
  if [ "$dry" = 1 ]; then x dotnet build-server shutdown; else dotnet build-server shutdown > /dev/null 2>&1 || true; fi
}

current_step=""
current_started=""
on_interrupt() {
  # SIGHUP (the terminal window closed) gets the same cleanup; with no terminal left an echo can fail, so no -e here.
  trap - INT TERM HUP
  set +e
  echo
  say "interrupted${current_step:+ in step $current_step}; cleaning up"
  if [ -n "$current_step" ]; then
    set_status "$current_step" interrupted "$current_started" "$(date '+%F %T')" "" 130
    mark "$current_step interrupted"
  fi
  # The step ran in a subshell, so ask Docker rather than a flag whether the benchmark containers are up.
  if [ "$dry" = 0 ] && docker ps -q --filter name=outbox-comparisons- 2> /dev/null | grep -q .; then
    say "stopping the benchmark containers"; save_container_logs; docker compose -f "$compose" down -v > /dev/null 2>&1 || true
  fi
  if [ "$dry" = 0 ]; then dotnet build-server shutdown > /dev/null 2>&1 || true; fi
  # hostprobe.py stops on SIGINT/SIGTERM within its 50 ms sleep slices (a 5 s alarm as watchdog); a sampler of this run
  # that outlived its step anyway would keep fsyncing in the background, so it is killed.
  if [ "$dry" = 0 ]; then pkill -KILL -f "hostprobe.py --out $out/" 2> /dev/null || true; fi
  say "stopped; continue with: bash benchmarks/run-quiet-host.sh --out $out --resume"
  exit 130
}
trap on_interrupt INT TERM HUP

commit=$(git rev-parse --short HEAD 2> /dev/null || echo unknown)
dirty=""
if [ -n "$(git status --porcelain --untracked-files=no 2> /dev/null)" ]; then dirty="+dirty"; fi
source_id=$(source_identity 2> /dev/null || echo "unknown unknown")

# ---------- stage 0: preflight ----------
warnings=()
refused=0

sdk_major_present() { dotnet --list-sdks 2> /dev/null | grep -q "^$1\."; }
runtime_major_present() { dotnet --list-runtimes 2> /dev/null | grep -q "^Microsoft.NETCore.App $1\."; }

host_info() {
  echo "== date"; date -Is
  echo "== git"; git log -1 --format='%H %s'; git rev-parse --abbrev-ref HEAD; git status --short
  echo "== kernel"; uname -a; cat /proc/sys/kernel/osrelease
  echo "== os"; cat /etc/os-release 2> /dev/null || true
  echo "== cpu"; nproc; lscpu 2> /dev/null || grep -m1 'model name' /proc/cpuinfo
  echo "== memory"; free -g 2> /dev/null || true
  echo "== disk ($out)"; df -h "$out"
  echo "== clock source"; cat /sys/devices/system/clocksource/clocksource0/current_clocksource 2> /dev/null || true
  if [ -n "$(win_exe wsl.exe)" ]; then echo "== wsl --version"; win_run wsl.exe --version || true; fi
  if [ -n "$(win_exe cmd.exe)" ]; then
    local profile
    profile=$(win_run cmd.exe /c 'echo %USERPROFILE%' || true)
    if [ -n "$profile" ] && command -v wslpath > /dev/null && [ -f "$(wslpath "$profile")/.wslconfig" ]; then
      echo "== .wslconfig"; cat "$(wslpath "$profile")/.wslconfig"
    fi
  fi
  if [ -n "$(win_exe powercfg.exe)" ]; then echo "== Windows power plan"; win_run powercfg.exe /getactivescheme || true; fi
  echo "== dotnet"; command -v dotnet; dotnet --list-sdks; dotnet --list-runtimes
  echo "== docker"; docker version --format '{{.Server.Version}} {{.Server.Os}}/{{.Server.Arch}}' 2> /dev/null || echo "not running"
  docker compose version 2> /dev/null || true
  echo "== python"; "$py" --version
}

install_sdks_now() {
  # Into ~/.dotnet, and checked against ~/.dotnet only: once it exists it is the muxer of every build and run, and an SDK
  # elsewhere (apt) stays invisible to it.
  local installer=$out/tools/dotnet-install.sh home_sdks=""
  if [ -x "$HOME/.dotnet/dotnet" ]; then home_sdks=$("$HOME/.dotnet/dotnet" --list-sdks 2> /dev/null || true); fi
  x mkdir -p "$out/tools"
  x curl -fsSL https://dot.net/v1/dotnet-install.sh -o "$installer"
  if ! grep -q '^10\.' <<< "$home_sdks"; then x bash "$installer" --channel 10.0 --install-dir "$HOME/.dotnet"; fi
  if ! grep -q '^11\.' <<< "$home_sdks"; then x bash "$installer" --version 11.0.100 --install-dir "$HOME/.dotnet"; fi
  use_home_dotnet
}

# WSL with [interop] appendWindowsPath=false (setup-wsl.sh sets it) has no Windows programs on PATH; they are still at
# their Windows path. Prints nothing when interop is off or the program is missing.
win_exe() {
  if command -v "$1" > /dev/null 2>&1; then command -v "$1"
  elif [ -x "/mnt/c/Windows/System32/$1" ]; then echo "/mnt/c/Windows/System32/$1"; fi
}
# Runs a Windows program from /mnt/c (a Linux working directory makes it warn about UNC paths); CRs removed.
win_run() { local exe; exe=$(win_exe "$1") || true; [ -n "$exe" ] || return 1; shift; (cd /mnt/c 2> /dev/null && "$exe" "$@" 2> /dev/null | tr -d '\r\000'); }

step_preflight() {
  local dir=$out/0-preflight
  if [ "$dry" = 1 ]; then
    echo "  checks: WSL (/proc/sys/kernel/osrelease), repository not on /mnt, no git worktree inside the checkout,"
    echo "          dotnet --list-sdks has 10.x and 11.x and --list-runtimes has 10.x and 11.x (else hint or --install-sdks),"
    echo "          docker info and docker compose on Docker Engine (refuses Docker Desktop, also when it runs on Windows),"
    echo "          compose images present (else pulled), python3, ${min_free_gb} GB free,"
    echo "          no other dotnet process (pgrep -af dotnet, exited ones ignored), nproc >= 9 for P09 Threads=8"
    [ "$install_sdks" = 1 ] && install_sdks_now
    x mkdir -p "$dir"
    x bash benchmarks/Outbox.Gates/host.sh check
    x "$py" -B -m unittest discover -s "$here"
    x "$py" -B -m unittest discover -s benchmarks/Outbox.Micro
    x timeout -k 10 $((probe_seconds + 60)) "$py" -B "$here/hostprobe.py" --out "$dir/hostprobe.csv" --probe-dir "$dir" \
      --duration "$probe_seconds"
    x "$py" -B "$here/hostprobe.py" --summarize "$dir/hostprobe.csv"
    echo "  refuses (unless --force) when steal max > 1% (benchmark-rules.md) or CPU pressure some avg10 > 1 (host.sh)"
    return 0
  fi
  if [ -e "$dir" ]; then mv "$dir" "$dir-$(date -r "$dir" +%Y%m%d-%H%M%S)"; fi  # an earlier sitting's preflight stays
  mkdir -p "$dir"
  warnings=(); refused=0

  if grep -qi microsoft /proc/sys/kernel/osrelease 2> /dev/null; then echo "WSL: yes ($(cat /proc/sys/kernel/osrelease))"
  else warn "not WSL ($(uname -r)); fine on a native Linux host"; fi
  case "$repo/" in /mnt/*) refuse "the repository is on the Windows file system ($repo); clone it under \$HOME (setup-wsl.sh)" ;; esac
  case $repo in *[[:space:]]*) refuse "the repository path contains white space ($repo); BenchmarkDotNet's generated builds may break" ;; esac
  if git worktree list --porcelain | sed -n 's/^worktree //p' | grep -v "^$repo\$" | grep -q "^$repo/"; then
    refuse "a git worktree lies inside this checkout; BenchmarkDotNet would find two projects with one name (benchmark-rules.md)"
  fi

  if [ "$install_sdks" = 1 ] && { ! sdk_major_present 10 || ! sdk_major_present 11; }; then install_sdks_now; fi
  local major
  for major in 10 11; do
    if ! sdk_major_present "$major"; then
      echo "missing: .NET SDK $major for $(command -v dotnet || echo 'dotnet (none on PATH)'). Rerun with --install-sdks, or:" \
        "curl -fsSL https://dot.net/v1/dotnet-install.sh -o /tmp/dotnet-install.sh &&" \
        "bash /tmp/dotnet-install.sh $([ "$major" = 10 ] && echo '--channel 10.0' || echo '--version 11.0.100') --install-dir ~/.dotnet" \
        "(once ~/.dotnet exists, both SDKs must be in it: its dotnet does not see apt's /usr/lib/dotnet)" >&2
      refused=1
    fi
    runtime_major_present "$major" || { echo "missing: Microsoft.NETCore.App $major runtime (comes with SDK $major)" >&2; refused=1; }
  done
  echo "dotnet: $(command -v dotnet), default SDK $(dotnet --version 2> /dev/null || echo none)"

  if ! docker info > /dev/null 2>&1; then
    echo "Docker is not running. In WSL with Docker Engine (setup-wsl.sh): sudo systemctl start docker. Quit Docker Desktop" \
      "on Windows: its VM takes cores at will." >&2
    refused=1
  elif ! docker compose version > /dev/null 2>&1; then
    echo "docker compose (the plugin) is missing: sudo apt-get install docker-compose-plugin" >&2; refused=1
  else
    # The containers must run on Docker Engine inside this distro (setup-wsl.sh). Docker Desktop runs them in its own
    # utility VM next to this one, with its own CPU use, and was the setup of the noisy 2026-12-06 sessions.
    local engine
    engine=$(docker info --format '{{.OperatingSystem}}' 2> /dev/null || true)
    if [[ "$engine" == *"Docker Desktop"* ]] || readlink -f "$(command -v docker)" | grep -q '^/mnt/'; then
      refuse "docker is Docker Desktop ($engine); install Docker Engine in this distro (setup-wsl.sh) and quit Docker Desktop"
    fi
    if win_run tasklist.exe /FI "IMAGENAME eq Docker Desktop.exe" /NH | grep -qi 'Docker Desktop.exe'; then
      refuse "Docker Desktop is running on Windows; quit it (tray icon, Quit Docker Desktop): its VM takes cores at will"
    fi
    local image
    for image in $(docker compose -f "$compose" config --images); do
      docker image inspect "$image" > /dev/null 2>&1 || { echo "pulling $image"; docker pull -q "$image" || refused=1; }
    done
  fi
  command -v "$py" > /dev/null || { echo "python3 is missing" >&2; refused=1; }
  local need
  for need in timeout pgrep tar git; do command -v "$need" > /dev/null || { echo "$need is missing" >&2; refused=1; }; done

  local free_gb
  free_gb=$(df -Pk "$out" | awk 'NR == 2 { print int($4 / 1048576) }')
  echo "free disk under $out: ${free_gb} GB (want ${min_free_gb})"
  [ "$free_gb" -ge "$min_free_gb" ] || refuse "only ${free_gb} GB free under $out; the programme writes about 30 GB (arm builds, lane B reports)"
  local cores
  cores=$(nproc)
  # micro.py's CONTENDED rule: a case of N threads needs N + 1 cores, else it is reported oversubscribed and not judged.
  [ "$cores" -ge 9 ] || warn "nproc is $cores: micro.py marks P09 Threads=8 oversubscribed below 9 cores (Threads=4 below 5)"
  # Build servers left by an earlier build are this script's to stop; any other dotnet process is the owner's to close.
  dotnet build-server shutdown > /dev/null 2>&1 || true
  local others
  others=$(pgrep -af dotnet || true)
  # matrix.py's rule: an exited, unreaped process ("[dotnet] <defunct>") does not count. pgrep runs first, so the filter's
  # own command line is not in its output.
  others=$(printf '%s\n' "$others" | "$py" -B -c 'import sys; sys.path.insert(0, sys.argv[1]); import matrix
print("\n".join(matrix.live_dotnet(sys.stdin.read())))' "$here")
  [ -z "$others" ] || refuse "other dotnet processes run (matrix.py refuses them too; close them, e.g. an IDE in WSL):
$others"

  host_info > "$dir/host-info.txt" 2>&1 || true
  git rev-parse HEAD > "$dir/commit.txt"; git status --short > "$dir/git-status.txt"
  [ -z "$dirty" ] || warn "the working tree has uncommitted changes (git-status.txt); the commit is recorded as $commit$dirty"
  bash benchmarks/Outbox.Gates/host.sh check > "$dir/host-check.txt" 2>&1 || true
  if [ -n "$(win_exe powercfg.exe)" ]; then
    echo "Windows power plan: $(win_run powercfg.exe /getactivescheme || echo unknown)"
    echo "  hint: High performance or Ultimate performance, plugged in, no sleep (powercfg /setactive SCHEME_MIN)"
  fi
  echo "CPU governor: $(cat /sys/devices/system/cpu/cpu0/cpufreq/scaling_governor 2> /dev/null || echo 'not exposed (WSL hides it; the Windows power plan applies)')"

  echo "harness unit tests (matrix, verifier, analysis, statistics; micro.py):"
  if "$py" -B -m unittest discover -s "$here" > "$dir/unittest.txt" 2>&1; then grep -E '^(Ran |OK)' "$dir/unittest.txt" | tr '\n' ' '; echo
  else tail -20 "$dir/unittest.txt"; refuse "the harness's unit tests fail ($dir/unittest.txt)"; fi
  if "$py" -B -m unittest discover -s benchmarks/Outbox.Micro > "$dir/unittest-micro.txt" 2>&1; then
    grep -E '^(Ran |OK)' "$dir/unittest-micro.txt" | tr '\n' ' '; echo
  else tail -20 "$dir/unittest-micro.txt"; refuse "micro.py's unit tests fail ($dir/unittest-micro.txt)"; fi

  echo "quietness probe, $probe_seconds s (hostprobe.py: steal, I/O pressure, an independent fsync probe)"
  # In the background, under timeout: on a Ctrl-C this step's shell returns from `wait` at once and the trap kills the
  # sampler; timeout ends it should it outlive its duration.
  timeout -k 10 $((probe_seconds + 60)) "$py" -B "$here/hostprobe.py" --out "$dir/hostprobe.csv" --probe-dir "$dir" \
    --duration "$probe_seconds" &
  wait "$!"
  "$py" -B "$here/hostprobe.py" --summarize "$dir/hostprobe.csv" > "$dir/hostprobe-summary.json"
  cat /proc/pressure/cpu > "$dir/cpu-pressure.txt" 2> /dev/null || echo "not exposed" > "$dir/cpu-pressure.txt"
  local verdict
  verdict=$("$py" -B - "$dir/hostprobe-summary.json" "$dir/cpu-pressure.txt" << 'EOF'
import json, sys
s = json.load(open(sys.argv[1])) or {}
cpu = None
for line in open(sys.argv[2]):
    if line.startswith("some "):
        cpu = float(dict(p.split("=") for p in line.split()[1:])["avg10"])
steal, p50, fmax, io = s.get("stealMaxPct"), s.get("fsyncP50MedianMs"), s.get("fsyncMaxMs"), s.get("ioSomeAvg10Max")
print(f"INFO steal max {steal} %, CPU pressure some avg10 {cpu}, I/O pressure some avg10 max {io}, fsync p50 {p50} ms, max {fmax} ms")
if steal is not None and steal > 1: print(f"NOISY steal max {steal:.2f} % > 1 % (benchmark-rules.md: the host counts as shared)")
if cpu is not None and cpu > 1: print(f"NOISY CPU pressure some avg10 {cpu} > 1: runnable threads are waiting (host.sh)")
if p50 is not None and p50 > 2.4: print(f"WARN fsync p50 {p50} ms is in the 2026-12-09 excursion range (2.4-11.7 ms against a 0.78 ms median)")
EOF
)
  echo "$verdict"
  local line
  while IFS= read -r line; do
    case $line in NOISY*) refuse "host is noisy: ${line#NOISY }" ;; WARN*) warn "${line#WARN }" ;; esac
  done <<< "$verdict"

  {
    echo "Preflight $(date -Is) for $out"
    echo "commit $commit$dirty, host class $host_class, smoke $smoke, short $short, force $force"
    echo "$verdict"
    for line in "${warnings[@]}"; do echo "WARNING: $line"; done
    echo "details: host-info.txt, host-check.txt, hostprobe.csv, hostprobe-summary.json, unittest.txt, unittest-micro.txt"
  } > "$dir/preflight.txt"
  cp "$dir/preflight.txt" "$out/preflight.txt"
  if [ "$refused" = 1 ]; then echo "preflight refused; see above" >&2; return 1; fi
  echo "preflight passed with ${#warnings[@]} warning(s)"
}

# ---------- stage 1: micro (BenchmarkDotNet, the schedule of ci/micro-measure.sh) ----------
micro_filters() {  # micro_filters ITEM: the --filter patterns of an item (two arms each with --smoke)
  if [ "$smoke" = 1 ]; then
    case $1 in
      p08) echo '*.P08_*.Control *.P08_*.WakeEvent' ;;
      p09) echo '*.P09_*.Control *.P09_*.LinkedPool' ;;
      n26) echo '*.N26_*.Control *.N26_*.MutexSlim *.N26_*.MutexSlimDirect' ;;
      deadlinewait) echo '*DeadlineWait*.Control *DeadlineWait*.DeadlineWait' ;;
      n30) echo '*.N30_*.Control *.N30_*.WakeEvent' ;;
    esac
  elif [ "$short" = 1 ] && [ "$1" = p09 ]; then
    # Threads 1, 4 and 8, every arm; the globs match the full case name "...P09_IntrusivePool.Control(Threads: 1, ...)",
    # with ? for the space (the filters are split on white space).
    echo '*.P09_*(Threads:?1,* *.P09_*(Threads:?4,* *.P09_*(Threads:?8,*'
  else
    case $1 in
      p08) echo '*.P08_*' ;; p09) echo '*.P09_*' ;; n26) echo '*.N26_*' ;; deadlinewait) echo '*DeadlineWait*' ;;
      n30) echo '*.N30_*' ;;
    esac
  fi
}

step_micro() {  # step_micro ITEM GC(wks|srv)
  local item=$1 gc=$2 dir=$out/1-micro/$1-$2
  if [ "$item" = deadlinewait ] && ! has_class 'DeadlineWait[A-Za-z0-9_]*'; then
    echo "B12 DeadlineWait micro: not available yet (no DeadlineWait benchmark class in Princz.Outbox.Benchmark); skipped"
    return 10
  fi
  local rounds=$micro_rounds warmup=8 iterations=16 iteration_time=200
  if [ "$smoke" = 1 ]; then rounds=1 warmup=1 iterations=3 iteration_time=50; fi
  local -a filters gcargs=() affinity=()
  read -r -a filters <<< "$(micro_filters "$item")"
  [ "$gc" = srv ] && gcargs=(--envVars DOTNET_gcServer:1)
  [ -n "${MICRO_AFFINITY:-}" ] && affinity=(--affinity "$MICRO_AFFINITY")
  if [ "$dry" = 0 ] && [ -e "$dir" ]; then mv "$dir" "$dir.partial-$(date +%H%M%S)"; fi
  x mkdir -p "$dir"
  if [ "$services_started" = 1 ] || { [ "$dry" = 0 ] && docker ps -q --filter name=outbox-comparisons- | grep -q .; }; then
    services_down  # idle brokers still take CPU
  fi
  x dotnet build Princz.Outbox.Benchmark -c Release -p:RunAnalyzers=false -v minimal
  build_servers_down
  if [ "$dry" = 1 ]; then x bash benchmarks/Outbox.Gates/host.sh check
  else bash benchmarks/Outbox.Gates/host.sh check > "$dir/host-check.txt" 2>&1 || true
       env | grep -E '^(DOTNET|COMPlus)_' > "$dir/environment.txt" || true; fi
  echo "item $item, GC $gc, $rounds round(s), filter ${filters[*]}"
  local filter_args=()
  local f
  for f in "${filters[@]}"; do filter_args+=("$f"); done
  # One launch per case and round; the rounds are the repetitions (ci/micro-measure.sh, the adoption doc section 5 and the
  # LinkedPool brief use exactly this schedule).
  if [ "$dry" = 1 ]; then
    x env OUTBOX_MICRO_ROUNDS="$rounds" dotnet run -c Release --no-build --project Princz.Outbox.Benchmark -- \
      --filter "${filter_args[@]}" --launchCount 1 --warmupCount "$warmup" --iterationCount "$iterations" \
      --iterationTime "$iteration_time" --noOverheadEvaluation --buildTimeout 600 "${gcargs[@]}" "${affinity[@]}" \
      --artifacts "$dir"
  else
    OUTBOX_MICRO_ROUNDS="$rounds" dotnet run -c Release --no-build --project Princz.Outbox.Benchmark -- \
      --filter "${filter_args[@]}" --launchCount 1 --warmupCount "$warmup" --iterationCount "$iterations" \
      --iterationTime "$iteration_time" --noOverheadEvaluation --buildTimeout 600 "${gcargs[@]}" "${affinity[@]}" \
      --artifacts "$dir" > "$dir/bdn.log" 2>&1 || { tail -30 "$dir/bdn.log"; echo "BenchmarkDotNet failed; see $dir/bdn.log" >&2; return 1; }
    tail -5 "$dir/bdn.log"
    ls "$dir"/results/*-report-full.json > /dev/null 2>&1 || { echo "no BenchmarkDotNet report in $dir/results" >&2; return 1; }
  fi
  build_servers_down
}

# ---------- stages 2 and 3: matrix.py sessions ----------
f1_arms=n10-shared,n10-shared@11,n11-shared,n10-bcl,n10-bcl@11,n11-bcl

step_matrix() {  # step_matrix SESSION_DIR ARGS... (matrix.py options; resuming is matrix.py's: same --out, same options)
  local dir=$1; shift
  local -a args=("$@") seedargs=()
  [ -n "$seed" ] && seedargs=(--seed "$seed")
  x mkdir -p "$dir"
  services_up
  build_servers_down
  # matrix.py's own preflight refuses while another dotnet process runs; it ignores exited, unreaped ones ("[dotnet]
  # <defunct>", as build nodes leave right after the arm builds), so no retry is needed here.
  local rc=0
  if [ "$dry" = 1 ]; then
    x "$py" -B "$here/matrix.py" --out "$dir" --src "$repo" --commit "$commit$dirty" "${seedargs[@]}" "${args[@]}"
  else
    "$py" -B "$here/matrix.py" --out "$dir" --src "$repo" --commit "$commit$dirty" "${seedargs[@]}" "${args[@]}" \
      2> "$dir/matrix-stderr.last" || rc=$?
    cat "$dir/matrix-stderr.last" >&2; cat "$dir/matrix-stderr.last" >> "$dir/matrix-stderr.txt"
  fi
  build_servers_down
  services_down
  if [ "$rc" = 3 ]; then echo "matrix.py found $dir/STOP and stopped after its current run" >&2; return 3; fi
  return "$rc"
}

matrix_args() {  # matrix_args STEP: matrix.py options of a stage 2 or 3 step (smaller with --smoke)
  if [ "$smoke" = 1 ]; then
    case $1 in
      matrix-main) echo "--lanes A --transports amqp10 --arms n10-shared" ;;
      matrix-null) echo "--soak 1 --transports amqp10 --null-session" ;;
      matrix-f1-rollforward) echo "--soak 1 --transports nats --arms n10-shared,n10-shared@11" ;;
      matrix-f1-tier-on) echo "--soak 1 --transports nats --arms n10-shared,n10-shared@11 --env OUTBOX_COMPARISON_MIN_WARMUP_SECONDS=10" ;;
      matrix-f1-pgo-off) echo "--soak 1 --transports nats --arms n10-shared,n10-shared@11 --env OUTBOX_COMPARISON_MIN_WARMUP_SECONDS=10 --env DOTNET_TieredPGO=0" ;;
      matrix-f1-tier-off) echo "--soak 1 --transports nats --arms n10-shared,n10-shared@11 --env OUTBOX_COMPARISON_MIN_WARMUP_SECONDS=10 --env DOTNET_TieredCompilation=0" ;;
      matrix-servergc) echo "--soak 1 --transports amqp10 --arms n10-shared --env DOTNET_gcServer=1" ;;
      laneb-notifier) echo "--soak 1 --transports amqp10 --arms n10-shared" ;;
    esac
    return 0
  fi
  if [ "$short" = 1 ]; then  # matrix.py adds n10-shared#2 to every --arms list
    case $1 in
      matrix-main) echo "--lanes A,B --transports amqp10 --arms n10-bcl,n10-shared,n11-bcl,n11-shared" ;;
      matrix-null) echo "--lanes A,B --transports nats,dekaf --null-session --arms n10-bcl,n10-shared,n11-bcl,n11-shared" ;;
      matrix-f1-rollforward) echo "--lanes A --transports nats,dekaf --arms $f1_arms" ;;
      matrix-f1-tier-on) echo "--lanes A --transports nats,dekaf --arms $f1_arms --env OUTBOX_COMPARISON_MIN_WARMUP_SECONDS=10" ;;
      matrix-servergc) echo "--lanes A,B --arms n10-bcl,n10-shared,n11-bcl,n11-shared --env DOTNET_gcServer=1" ;;
    esac
    return 0
  fi
  case $1 in
    matrix-main) echo "--lanes A,B,C" ;;
    matrix-null) echo "--lanes A,B --null-session" ;;
    matrix-f1-rollforward) echo "--lanes A,B --transports nats,dekaf --arms $f1_arms" ;;
    matrix-f1-tier-on) echo "--lanes A --transports nats,dekaf --arms $f1_arms --env OUTBOX_COMPARISON_MIN_WARMUP_SECONDS=10" ;;
    matrix-f1-pgo-off) echo "--lanes A --transports nats,dekaf --arms $f1_arms --env OUTBOX_COMPARISON_MIN_WARMUP_SECONDS=10 --env DOTNET_TieredPGO=0" ;;
    matrix-f1-tier-off) echo "--lanes A --transports nats,dekaf --arms $f1_arms --env OUTBOX_COMPARISON_MIN_WARMUP_SECONDS=10 --env DOTNET_TieredCompilation=0" ;;
    matrix-servergc) echo "--lanes A,B --env DOTNET_gcServer=1" ;;
    laneb-notifier) echo "--lanes B --transports amqp10,dekaf,nats --arms n10-shared" ;;
  esac
}

step_matrix_named() {
  local name=$1 dir
  case $name in laneb-*) dir=$out/3-laneb/${name#laneb-} ;; *) dir=$out/2-matrix/${name#matrix-} ;; esac
  local -a args
  read -r -a args <<< "$(matrix_args "$name")"
  step_matrix "$dir" "${args[@]}"
}

# ---------- stage 4: analysis ----------
step_analysis() {
  local dir=$out/4-analysis
  x mkdir -p "$dir"
  local -a sessions=()
  local s
  if [ "$dry" = 1 ]; then
    for s in main null f1-rollforward f1-tier-on f1-pgo-off f1-tier-off servergc; do
      in_short "matrix-$s" && sessions+=("$out/2-matrix/$s")
    done
    in_short laneb-notifier && sessions+=("$out/3-laneb/notifier")
  else
    for s in "$out"/2-matrix/*/ "$out"/3-laneb/*/; do [ -e "$s/runs.jsonl" ] && sessions+=("${s%/}"); done
  fi
  if [ "${#sessions[@]}" = 0 ] && [ "$smoke" = 1 ]; then
    echo "no matrix session in $out; analysing the committed snapshot $snapshot instead (read only, output to $dir)"
    sessions=("$repo/$snapshot")
  fi
  local failed=0 name verdict
  local -a withheld=()
  for s in "${sessions[@]}"; do
    name=$(basename "$s")
    case $s in "$out"/3-laneb/*) name=laneb-$name ;; esac
    x mkdir -p "$dir/$name"
    echo "== $s"
    if [ "$dry" = 1 ]; then
      x "$py" -B "$here/verify_arms.py" "$s"
      x "$py" -B "$here/analyze.py" "$s" --out "$dir/$name/analyze-exact.md"
      x "$py" -B "$here/reanalyze.py" "$s" --clean s2c
      continue
    fi
    # Strict: verify_arms.py reads each session's shape from its session.json and matrix.log (the B13 schedules, arm
    # subsets, n10-shared#2, the roll-forward arms, null and soak sessions), so any mismatch fails the step.
    verdict=$dir/$name/analyze-exact.md
    if "$py" -B "$here/verify_arms.py" "$s" > "$dir/$name/verify-arms.txt" 2>&1; then
      echo "verify_arms: $(tail -1 "$dir/$name/verify-arms.txt")"
      rm -f "$dir/$name/analyze-exact.UNVERIFIED.md"
    else
      echo "verify_arms FAILED: $dir/$name/verify-arms.txt"; grep -E 'MISMATCH|^    |FAILED|Error' "$dir/$name/verify-arms.txt" | head -20
      failed=1
      # No verdict from a session that fails verification: analyze.py's report is kept for diagnosis only, under a name
      # and a first line that say so, and an analyze-exact.md of an earlier sitting is removed.
      verdict=$dir/$name/analyze-exact.UNVERIFIED.md
      rm -f "$dir/$name/analyze-exact.md"
      withheld+=("$name")
    fi
    if "$py" -B "$here/analyze.py" "$s" --out "$verdict" > /dev/null 2> "$dir/$name/analyze.err"; then
      if [ "$verdict" = "$dir/$name/analyze-exact.md" ]; then echo "analyze.py: $verdict"
      else
        { echo "> **NOT A VALID VERDICT.** verify_arms.py failed on this session (verify-arms.txt beside this file), so every"
          echo "> verdict below is withheld. This report is kept for diagnosis only."
          echo; cat "$verdict"; } > "$verdict.tmp" && mv "$verdict.tmp" "$verdict"
        echo "analyze.py: verdict WITHHELD (verify_arms failed); diagnostic report only: $verdict"
      fi
    else
      echo "analyze.py failed: $dir/$name/analyze.err"; tail -5 "$dir/$name/analyze.err"; failed=1
    fi
    # A section that does not apply to a session prints "not applicable: <reason>" and exits 0; a section that raises is
    # written as such, its traceback goes to reanalyze.err and the exit is 1, which fails the step (a harness bug).
    if "$py" -B "$here/reanalyze.py" "$s" --clean s2c > "$dir/$name/reanalyze-s2c.md" 2> "$dir/$name/reanalyze.err"; then
      echo "reanalyze.py: $dir/$name/reanalyze-s2c.md"
    else
      echo "reanalyze.py failed: $dir/$name/reanalyze-s2c.md, $dir/$name/reanalyze.err"; tail -5 "$dir/$name/reanalyze.err"
      failed=1
    fi
  done

  # Stage 3's questions in one table: lane B n10-shared allocation, p99, CPU and BoxPool contention per transport, beside
  # the 2026-12-09 snapshot (before AsyncWakeEvent and DeadlineWait). Allocation is a result on any host; time is not.
  if [ -e "$out/3-laneb/notifier/runs.jsonl" ] || { [ "$dry" = 1 ] && in_short laneb-notifier; }; then
    if [ "$dry" = 1 ]; then echo "  (inline python) lane B n10-shared summary of 3-laneb/notifier against $snapshot"
    else "$py" -B - "$out/3-laneb/notifier/runs.jsonl" "$repo/$snapshot/runs.jsonl" > "$dir/laneb-notifier-summary.md" << 'EOF' || failed=1
import json, statistics, sys
def rows(path):
    out = {}
    for line in open(path):
        e = json.loads(line)
        if e.get("lane") != "B" or not e.get("final") or e.get("status") != "complete": continue
        if not str(e.get("arm", "")).startswith("n10-shared") or e.get("phase") == "warmup": continue
        out.setdefault((e["transport"], e.get("rate")), []).append(e.get("summary") or {})
    return out
def med(xs): xs = [x for x in xs if x is not None]; return round(statistics.median(xs), 1) if xs else None
def scopes(ss): return sorted({s.get("measurementScope") or "load+drain+verification" for s in ss})
def pools(ss):
    rented = sum(p.get("rented", 0) for s in ss for p in s.get("pools") or [])
    contended = sum(p.get("contended", 0) for s in ss for p in s.get("pools") or [])
    return f"{contended}/{rented}" + (f" ({100 * contended / rented:.3f}%)" if rented else "")
new, old = rows(sys.argv[1]), rows(sys.argv[2])
print("# Lane B, n10-shared: this run against the 2026-12-09 snapshot\n")
print("Medians of complete, final, non-warm-up runs per transport and offered rate. Process windows must match for")
print("an allocation delta. p99 and CPU from another host are leads only. The snapshot predates AsyncWakeEvent and DeadlineWait.\n")
print("| Transport | Rate | Runs (now / then) | Process scope now / then | B/msg now | B/msg then | Δ B/msg | p99 ms now | p99 ms then | CPU µs/msg now | then | BoxPool contended/rented now |")
print("|---|---:|---|---|---:|---:|---:|---:|---:|---:|---:|---|")
for t in sorted(set(new) | set(old), key=lambda k: (k[0], k[1] or 0)):
    n, o = new.get(t, []), old.get(t, [])
    sn, so = scopes(n), scopes(o)
    an = med([s.get("allocBytesPerMsg") for s in n]) if len(sn) == 1 else None
    ao = med([s.get("allocBytesPerMsg") for s in o]) if len(so) == 1 else None
    d = round(an - ao, 1) if sn == so and an is not None and ao is not None else "n/a"
    cn = med([s.get("cpuMicrosecondsPerMsg") for s in n]) if len(sn) == 1 else None
    co = med([s.get("cpuMicrosecondsPerMsg") for s in o]) if len(so) == 1 else None
    print(f"| {t[0]} | {t[1]} | {len(n)} / {len(o)} | {', '.join(sn) or '-'} / {', '.join(so) or '-'} | "
          f"{an} | {ao} | {d} | {med([s.get('p99') for s in n])} | {med([s.get('p99') for s in o])} | "
          f"{cn} | {co} | {pools(n) if len(sn) == 1 else '-'} |")
EOF
      echo "lane B notifier summary: $dir/laneb-notifier-summary.md"
    fi
  fi

  # micro.py judges every item of its ITEMS table, so a run that holds only some items exits 2 by design (as in
  # protopromise-desktop.sh); only another exit code is a failure.
  local m code
  for m in "$out"/1-micro/*/; do
    m=${m%/}
    [ -d "$m/results" ] || continue
    name=$(basename "$m")
    case $name in *.partial-*) continue ;; esac  # an interrupted attempt, kept for the record
    if [ "$dry" = 1 ]; then x "$py" -B benchmarks/Outbox.Micro/micro.py report "$m" "$dir/micro-$name.md" --host-class "$host_class"; continue; fi
    code=0
    "$py" -B benchmarks/Outbox.Micro/micro.py report "$m" "$dir/micro-$name.md" --host-class "$host_class" \
      > "$dir/micro-$name.log" 2>&1 || code=$?
    if [ "$code" = 0 ] || [ "$code" = 2 ]; then echo "micro.py report: $dir/micro-$name.md (exit $code)"
    else echo "micro.py report failed for $name (exit $code): $dir/micro-$name.log"; failed=1; fi
  done
  if [ "${#withheld[@]}" -gt 0 ]; then
    echo "verdicts WITHHELD (verify_arms failed): ${withheld[*]}; their analyze-exact.UNVERIFIED.md is not a verdict"
  fi
  if [ "$dry" = 1 ] && ! compgen -G "$out/1-micro/*/results" > /dev/null; then
    x "$py" -B benchmarks/Outbox.Micro/micro.py report "$out/1-micro/<item>-<gc>" "$dir/micro-<item>-<gc>.md" --host-class "$host_class"
  fi
  return "$failed"
}

# ---------- stage 5: package ----------
step_package() {
  local archive=$out.tar.gz
  if [ "$dry" = 1 ]; then
    echo "  write $out/MANIFEST.md (commit, SDKs, host, step status and timings, options)"
    x tar -czf "$archive" -C "$(dirname "$out")" --exclude='*/arms/*/bin' --exclude='*/arms/*/obj' --exclude='*/tools' "$(basename "$out")"
    x sha256sum "$archive"
    return 0
  fi
  {
    echo "# Quiet-host run $(basename "$out")"
    echo
    echo "- Script (the packaging checkout): benchmarks/run-quiet-host.sh, commit $(git rev-parse HEAD)$dirty ($(git rev-parse --abbrev-ref HEAD)), source $(short_source "$source_id")"
    local sources=0
    if [ -e "$sources_file" ]; then
      sources=$(awk -F'\t' '$1 != "analysis" && $1 != "package" { id[$1] = $2 " " $3 } END { for (s in id) print id[s] }' "$sources_file" | sort -u | wc -l)
    fi
    echo "- Measured from $sources distinct source(s) (commit and dirty-tree digest; column Source, sources.tsv)$([ "$sources" -gt 1 ] && echo ' - WARNING: the steps come from different checkouts')"
    echo "- Written: $(date -Is); smoke: $smoke; short: $short; forced: $force; host class: $host_class; micro rounds: $([ "$smoke" = 1 ] && echo 1 || echo "$micro_rounds")"
    echo "- Host: $(uname -sr), $(nproc) logical processors, $(grep -m1 'model name' /proc/cpuinfo | cut -d: -f2- | sed 's/^ //')"
    echo "- WSL: $(grep -qi microsoft /proc/sys/kernel/osrelease && echo yes || echo no)"
    echo "- dotnet: default SDK $(dotnet --version 2> /dev/null); SDKs: $(dotnet --list-sdks 2> /dev/null | cut -d' ' -f1 | tr '\n' ' ')"
    echo "- Runtimes: $(dotnet --list-runtimes 2> /dev/null | awk '$1 == "Microsoft.NETCore.App" { printf "%s ", $2 }')"
    echo "- Docker: $(docker version --format '{{.Server.Version}}' 2> /dev/null || echo 'not running')"
    echo
    echo "## Steps"
    echo
    echo "| Step | State | Started | Ended | Seconds | Exit | Source |"
    echo "|---|---|---|---|---:|---:|---|"
    local step recorded
    for step in $(all_steps); do
      if [ -e "$status_file" ] && grep -q "^$step	" "$status_file"; then
        recorded=$(short_source "$(source_of "$step")")
        awk -F'\t' -v s="$step" -v src="${recorded:-not recorded}" \
          '$1 == s { printf "| %s | %s | %s | %s | %s | %s | %s |\n", $1, $2, $3, $4, $5, $6, src }' "$status_file"
      else
        echo "| $step | not run | | | | | |"
      fi
    done
    echo
    echo "## Pending items: available or not yet"
    echo
    availability | sed 's/^/- /'
    echo
    echo "## Layout"
    echo
    echo "- 0-preflight/: preflight.txt, host-info.txt, host-check.txt, hostprobe.csv and its summary, unittest.txt, unittest-micro.txt"
    echo "- 1-micro/<item>-<wks|srv>/: BenchmarkDotNet artifacts (results/*-report-full.json), bdn.log, host-check.txt"
    echo "- 2-matrix/<session>/, 3-laneb/notifier/: matrix.py sessions (session.json, runs.jsonl, matrix.log, laneA/B/C, arms/*/arm-check-*.json);"
    echo "  the arm builds (arms/*/bin, arms/*/obj) are left out of the archive"
    echo "- 4-analysis/: verify_arms, analyze.py (exact rule) and reanalyze.py (s2c) per session, micro.py reports, the lane B notifier table"
    echo "- logs/<step>.log, status.tsv, sources.tsv (each step's commit and dirty-tree digest), timeline.txt"
    echo "- 4-analysis/<session>/analyze-exact.UNVERIFIED.md in place of analyze-exact.md: verify_arms failed, so it is no verdict"
  } > "$out/MANIFEST.md"
  du -sh --exclude='*/arms/*/bin' --exclude='*/arms/*/obj' "$out" 2> /dev/null | awk '{ print "results without binaries: " $1 }'
  tar -czf "$archive.tmp" -C "$(dirname "$out")" --exclude='*/arms/*/bin' --exclude='*/arms/*/obj' --exclude='*/tools' "$(basename "$out")"
  mv "$archive.tmp" "$archive"
  sha256sum "$archive" | tee "$archive.sha256"
  ls -lh "$archive"
}

# ---------- the runner ----------
any_failed=0
run_step() {
  local step=$1; shift
  selected "$step" || return 0
  if ! in_short "$step"; then mark "skip $step (not in --short)"; return 0; fi
  # Preflight (a fresh quietness check for every sitting), analysis and package (they must see every result) always run.
  case $step in
    preflight|analysis|package) ;;
    *) if [ "$resume" = 1 ] && [ "$(status_of "$step")" = "done" ]; then
         local from; from=$(short_source "$(source_of "$step")")
         mark "skip $step (done, from ${from:-a source not recorded})"; return 0
       fi ;;
  esac
  local log=$out/logs/$step.log started rc=0 t0
  started=$(date '+%F %T'); t0=$(date +%s)
  current_step=$step current_started=$started
  if [ "$dry" = 1 ]; then
    echo "== [$step] $(step_field "$step" 5) (estimate $(step_field "$step" 4))"
    "$@" || rc=$?
    current_step=""
    return 0
  fi
  mark "$step start"
  set_status "$step" running "$started" "" "" ""
  set_source "$step"
  set +e
  ( set -euo pipefail; "$@" ) 2>&1 | tee -a "$log"
  rc=${PIPESTATUS[0]}
  set -e
  local seconds=$(( $(date +%s) - t0 ))
  current_step=""
  if [ "$rc" = 10 ]; then
    set_status "$step" not-available "$started" "$(date '+%F %T')" "$seconds" 0
    mark "$step: not available in this checkout, skipped"
  elif [ "$rc" = 0 ]; then
    set_status "$step" "done" "$started" "$(date '+%F %T')" "$seconds" 0
    mark "$step done in $((seconds / 60)) min"
  else
    set_status "$step" failed "$started" "$(date '+%F %T')" "$seconds" "$rc"
    mark "$step FAILED (exit $rc) after $((seconds / 60)) min; see $log"
    any_failed=1
    if [ "$step" = preflight ]; then say "preflight refused; nothing measured. Fix the cause or rerun with --force."; exit 1; fi
    if [ "$rc" = 3 ]; then say "stopped by a STOP file; continue with --out $out --resume"; exit 3; fi
  fi
}

if [ "$dry" = 1 ]; then
  echo "DRY RUN: nothing is executed. Results folder: $out (commit $commit$dirty, smoke $smoke, short $short)"
else
  mark "run-quiet-host start: out $out, commit $commit$dirty, source $(short_source "$source_id"), smoke $smoke, short $short, resume $resume, only '${only}', skip '${skip}'"
  echo "$0 --out $out${only:+ --only $only}${skip:+ --skip $skip}$([ "$smoke" = 1 ] && echo ' --smoke')$([ "$short" = 1 ] && echo ' --short')" >> "$out/invocations.txt"
fi
if ! selected preflight && [ "$resume" = 0 ] && [ "$dry" = 0 ]; then
  warn "preflight not selected: the quietness probe did not run in this invocation"
fi

check_resume_sources
run_step preflight step_preflight
for item in p08 p09 n26 deadlinewait n30; do
  for gc in wks srv; do run_step "micro-$item-$gc" step_micro "$item" "$gc"; done
done
for step in matrix-main matrix-null matrix-f1-rollforward matrix-f1-tier-on matrix-f1-pgo-off matrix-f1-tier-off matrix-servergc laneb-notifier; do
  run_step "$step" step_matrix_named "$step"
done
run_step analysis step_analysis
run_step package step_package

if [ "$dry" = 1 ]; then echo "DRY RUN done."; exit 0; fi
mark "run-quiet-host end, any failed: $any_failed"
if [ -e "$out.tar.gz" ]; then say "send back: $out.tar.gz"; fi
exit "$any_failed"
