#!/usr/bin/env bash
# E12 (benchmarks/Experiments/e12-split-layout) on a PostgreSQL container of its own, outbox-e12-pg on 127.0.0.1:55434,
# with the design's pinned settings. PostgreSQL and the harness get separate physical cores.
#   gates-e12.sh            the preset and options from the workflow inputs (LATCHKEY_INPUT_E12_*), or from E12_* variables
# Presets (benchmarks/Outbox.Gates/README.md, "The E12 job"):
#   partitioning  the -P arms, L1-LP at ConcurrentBatches 1/4/8 and their unpartitioned controls at profile M, 30 s checkpoints
#   fillfactor    L1-U, L1-UF, L1-UF60, L1-UF70 as a grid at one payload (1k unless set), 660 s windows, 5 min checkpoints (A2)
#   fillfactor-split  S-U and S-UF the same way, at 1k and M unless set
#   custom        the standard profile narrowed by the arms and payloads inputs
#   smoke         E12 --smoke, about a minute: proves the container, the extensions and the plumbing
# Any non-empty input overrides the preset's value. Results: results/e12/<preset>-pg<major>/, results.md also in the log.
# E12_JOB_MINUTES is the job's timeout-minutes (Latchkey allows 180 at most): a run whose estimate, with 10% and
# 12 minutes of setup on top, does not fit is refused before anything starts, and E12 is stopped 12 minutes before the
# job's limit (counted from this script's start, with an allowance for the job's earlier steps and the kill grace), so the
# results are still collected and uploaded.
# Server: benchmarks/postgresql.conf (shared_buffers 1GB, as on the shared benchmark server that ran the 2026-11-12 A2 lead),
# with the design's pins on the command line. With 30 s checkpoints max_wal_size and wal_keep_size are the design's 4GB; with
# longer checkpoints they are sized to the largest payload, so checkpoints stay timed and the window's WAL is kept (8GB as
# the lead, 16GB at 16kj, 24GB / 32GB at 64k). E12_MAX_WAL_SIZE / E12_WAL_KEEP_SIZE (in GB) override. The run is refused
# when the disk under Docker has less free space than wal_keep_size plus 10 GB.
# E12_DRY_RUN=1 stops after listing the cells and the estimate; E12_PG_CPUS / E12_HARNESS_CPUS override the core split.
set -euo pipefail
BENCHMARK_LOCK="${BENCHMARK_LOCK:-/tmp/outbox-benchmarks.lock}"

input() { # name, fallback: the workflow input, else the E12_ variable, else the fallback
  local workflow="LATCHKEY_INPUT_E12_${1^^}" local_var="E12_${1^^}"
  local value="${!workflow:-${!local_var:-}}"
  printf '%s' "${value:-$2}"
}

preset=$(input preset partitioning)
grid=()
case "$preset" in
  partitioning)
    arms=L1-U,L1-UF,L1-D,S-U,S-D,L1-U-P,S-U-P,L1-D-P,S-D-P,L1-U-P25,S-U-P25,L1-U-P38,S-U-P38,L1-U-P-DL,S-U-P-DL,L1-U-DL,S-U-DL,L1-LP
    payloads=M; reps=3; window=60; warmup=20; drain=20000; checkpoint=30s ;;
  fillfactor)
    arms=L1-U,L1-UF,L1-UF60,L1-UF70
    payloads=1k; reps=3; window=660; warmup=20; drain=20000; checkpoint=5min; grid=(--grid) ;;
  fillfactor-split)
    arms=S-U,S-UF
    payloads=1k,M; reps=3; window=660; warmup=20; drain=20000; checkpoint=5min; grid=(--grid) ;;
  custom)
    arms=''; payloads=''; reps=3; window=60; warmup=20; drain=20000; checkpoint=30s ;;
  smoke)
    arms=''; payloads=''; reps=''; window=''; warmup=''; drain=''; checkpoint=30s ;;
  *) echo "Unknown E12 preset '$preset': partitioning, fillfactor, fillfactor-split, custom or smoke." >&2; exit 2 ;;
esac
arms=$(input arms "$arms"); payloads=$(input payloads "$payloads")
reps=$(input reps "$reps"); window=$(input window "$window"); warmup=$(input warmup "$warmup"); drain=$(input drain "$drain")
checkpoint=$(input checkpoint_timeout "$checkpoint")
image=$(input postgres postgres:17.11-alpine)
port="${E12_PORT:-55434}"
if [ "$checkpoint" = 30s ]; then max_wal=4; keep_wal=4
else
  case ",${payloads:-1k}," in
    *,64k,*) max_wal=24; keep_wal=32 ;;   # 500 msg/s x ~72 KB: ~36 MB/s, ~11 GB per 5 min, ~24 GB per 660 s window
    *,16kj,*) max_wal=16; keep_wal=16 ;;
    *) max_wal=8; keep_wal=8 ;;           # benchmarks/postgresql.conf: 11 minutes at 2,000 msg/s of 1 KiB
  esac
fi
max_wal="${E12_MAX_WAL_SIZE:-$max_wal}"; keep_wal="${E12_WAL_KEEP_SIZE:-$keep_wal}"
container=outbox-e12-pg

options=()
if [ "$preset" = smoke ]; then
  options+=(--smoke)
else
  [ -n "$arms" ] && options+=(--arms "$arms")
  [ -n "$payloads" ] && options+=(--payloads "$payloads")
  options+=(--reps "$reps" --window "$window" --warmup "$warmup" --drain "$drain" "${grid[@]}")
fi

# Cores: the first half of the physical cores (with their SMT siblings) for PostgreSQL, the rest for the harness.
# E12_PG_CPUS and E12_HARNESS_CPUS override; with one core both stay unpinned.
read -r pg_cpus harness_cpus < <(python3 - <<'EOF'
import collections, subprocess
cores = collections.OrderedDict()
for line in subprocess.run(["lscpu", "-p=CPU,CORE,SOCKET"], capture_output=True, text=True, check=True).stdout.splitlines():
    if line.startswith("#"): continue
    cpu, core, socket = line.split(",")
    cores.setdefault((socket, core), []).append(cpu)
groups = list(cores.values())
half = len(groups) // 2
if half == 0: print("- -")
else: print(",".join(c for g in groups[:half] for c in g), ",".join(c for g in groups[half:] for c in g))
EOF
)
pg_cpus="${E12_PG_CPUS:-$pg_cpus}"; harness_cpus="${E12_HARNESS_CPUS:-$harness_cpus}"
pin_pg=(); pin_harness=()
if [ "$pg_cpus" != - ]; then pin_pg=(--cpuset-cpus "$pg_cpus"); fi
if [ "$harness_cpus" != - ] && command -v taskset > /dev/null; then pin_harness=(taskset -c "$harness_cpus"); fi
echo "E12 preset $preset on $image, checkpoint_timeout $checkpoint, max_wal_size ${max_wal}GB, wal_keep_size ${keep_wal}GB; PostgreSQL CPUs ${pg_cpus}, harness CPUs ${harness_cpus}"
lscpu | grep -E '^(Model name|CPU\(s\)|Thread|Core|Socket)' || true
docker_root=$(docker info --format '{{.DockerRootDir}}' 2> /dev/null || true)
[ -d "$docker_root" ] || docker_root=.
df -h . "$docker_root" 2> /dev/null || df -h .

flock "$BENCHMARK_LOCK" dotnet build benchmarks/Experiments/e12-split-layout -c Release --artifacts-path artifacts/gates/e12 -v minimal
dll=artifacts/gates/e12/bin/E12.SplitLayout/release/E12.SplitLayout.dll
output="$PWD/results/e12/$preset-pg$(sed -E 's/^[^:]*:([0-9]+).*/\1/' <<< "$image")"
mkdir -p "$output"

# E12's own estimate decides whether the run fits the job. Without a job limit the run is bounded by 1.3x it plus 15 minutes.
dotnet "$dll" "${options[@]}" --output "$output" --dry-run | tee "$output/cells.txt"
estimate=$(sed -nE '1s/.*estimated ([0-9]+):([0-9]+) .*/\1 \2/p' "$output/cells.txt")
[ -n "$estimate" ] || { echo "E12 printed no estimate" >&2; exit 1; }
read -r hours minutes <<< "$estimate"
estimated=$(( 10#$hours * 60 + 10#$minutes ))
if [ -n "${E12_JOB_MINUTES:-}" ]; then
  needed=$(( estimated * 11 / 10 + 12 ))
  if [ "$needed" -gt "$E12_JOB_MINUTES" ]; then
    echo "E12 is estimated at $estimated minutes, about $needed with setup, and the job allows $E12_JOB_MINUTES; split it (fewer payloads, arms or repetitions per run)." >&2
    exit 1
  fi
fi
echo "E12 estimated at $estimated minutes."
[ "${E12_DRY_RUN:-}" = 1 ] && exit 0

free_gb=$(df -P -BG "$docker_root" | awk 'NR == 2 { sub("G", "", $4); print $4 }')
if [ -n "$free_gb" ] && [ "$free_gb" -lt $(( keep_wal + 10 )) ]; then
  echo "The disk under Docker ($docker_root) has ${free_gb} GB free; wal_keep_size ${keep_wal}GB needs $(( keep_wal + 10 )) GB. Use a smaller payload or set E12_WAL_KEEP_SIZE." >&2
  exit 1
fi

docker rm -fv "$container" > /dev/null 2>&1 || true
# The design's pins (README "Run on the timed container"); wal_keep_size keeps the window's WAL for pg_walinspect.
docker run -d --name "$container" "${pin_pg[@]}" --shm-size 2g \
  -v "$PWD/benchmarks/postgresql.conf:/etc/postgresql/postgresql.conf:ro" \
  -e POSTGRES_PASSWORD=outbox_compare -e POSTGRES_DB=outbox_compare -p "127.0.0.1:$port:5432" \
  --health-cmd "pg_isready -h 127.0.0.1 -U postgres" --health-interval 2s --health-timeout 5s --health-retries 60 \
  "$image" \
  -c config_file=/etc/postgresql/postgresql.conf \
  -c shared_preload_libraries=pg_stat_statements -c pg_stat_statements.track=all -c track_io_timing=on \
  -c checkpoint_timeout="$checkpoint" -c max_wal_size="${max_wal}GB" -c wal_keep_size="${keep_wal}GB" \
  -c wal_compression=off -c wal_level=replica > /dev/null
for _ in $(seq 1 90); do
  status=$(docker inspect --format '{{.State.Health.Status}}' "$container")
  [ "$status" = healthy ] && break
  sleep 2
done
[ "$status" = healthy ] || { docker logs --tail 50 "$container"; exit 1; }
# Over TCP: the entrypoint's temporary server during initdb listens on the socket only.
for _ in $(seq 1 30); do docker exec "$container" psql -h 127.0.0.1 -U postgres -d outbox_compare -Atc 'SELECT 1' > /dev/null 2>&1 && break; sleep 1; done
docker exec "$container" psql -h 127.0.0.1 -U postgres -d outbox_compare -Atc \
  "SELECT version(); SHOW data_checksums; SHOW checkpoint_timeout; SHOW shared_buffers; SHOW max_wal_size; SHOW wal_keep_size; SHOW shared_preload_libraries"

export OUTBOX_COMPARISON_CONNECTION="Host=127.0.0.1;Port=$port;Database=outbox_compare;Username=postgres;Password=outbox_compare"
# The bound is taken here, after the build, the pull and the health wait. SECONDS does not see the job's earlier steps
# (VM start, checkout, cache restore) nor the kill grace below; 12 minutes cover them and the collect and upload steps.
if [ -n "${E12_JOB_MINUTES:-}" ]; then bound=$(( E12_JOB_MINUTES - 12 - SECONDS / 60 ))
else bound=$(( estimated * 13 / 10 + 15 )); fi
echo "E12 stopped after $bound minutes."
status=0
flock "$BENCHMARK_LOCK" timeout --signal INT --kill-after 2m "${bound}m" \
  "${pin_harness[@]}" dotnet "$dll" "${options[@]}" --output "$output" --pg-container "$container" || status=$?
docker logs --tail 200 "$container" > "$output/postgres.log" 2>&1 || true
docker rm -fv "$container" > /dev/null 2>&1 || true

if [ -f "$output/results.md" ]; then cat "$output/results.md"; else echo "E12 wrote no results.md" >&2; fi
[ "$status" -eq 124 ] && echo "E12 ran out of its $bound minutes." >&2
exit "$status"
