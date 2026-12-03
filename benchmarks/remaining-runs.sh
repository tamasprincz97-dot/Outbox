#!/usr/bin/env bash
# The runs that are still owed after the workstation run of 2026-11-27, one block at a time, on the owner's Windows desktop
# (Git Bash). The steps and their order: docs/performance/measurement-plan-2026-12-02.md, section 4 (the Windows guide
# that used to be cited here is on the owner's desktop only, in no ref). Each block checks the shell it needs:
#   unpinned  a plain Git Bash: the BenchmarkDotNet host stays off the reserved cores, and MICRO_AFFINITY pins the
#             measured processes (micro, bdn, protopromise; Docker stopped)
#   pinned    a Git Bash started from cmd with `start /affinity 555000` and the path to git-bash.exe: it and every
#             process it starts run on one logical processor of each core of the second CCD, while the brokers' VM stays
#             on the first
#   linux     the quiet Linux host (docs/performance/measurement-plan-2026-12-02.md): gates.py reads /proc/stat, and a
#             time gate is decided only there
#
#   bash benchmarks/remaining-runs.sh prepare|smoke|micro|bdn|protopromise|aa|e16|zerocopy|e17|stall
#   bash benchmarks/remaining-runs.sh e2stall|e3batch|e5pin|u12        (Windows, pinned: counts and allocation)
#   bash benchmarks/remaining-runs.sh o1|capacity                      (Linux: time gates)
#
# The last six blocks are the measurement plan of 2026-12-02; each names its item there. Their base builds come from
# worktrees under $HOME, outside this checkout.
#
# Results go to $RESULTS (default ~/results/remaining), one folder per block, and every block appends its start and end
# to $RESULTS/timeline.txt, so a gap in wall-clock time (as in R2 of 2026-11-27) shows where it happened.
set -euo pipefail

block=${1:?usage: remaining-runs.sh prepare|smoke|micro|bdn|protopromise|aa|e16|zerocopy|e17|stall|e2stall|e3batch|e5pin|u12|o1|capacity}
results=${RESULTS:-$HOME/results/remaining}
compose=benchmarks/compose.yml
build=(-c Release -p:RunAnalyzers=false -v minimal)
# One logical processor on each of physical cores 6 to 11 (logical 12, 14, ..., 22): the reserved second CCD.
pinned_mask=5591040
# The micro benchmarks' measured processes: logical 14 and 16, two of those cores (benchmarks/Outbox.Micro/windows-host.md).
micro_mask=81920
micro_base=6c89de58addd0efd2371798043db7cecc3b31193
# main before E2 (the lane change), the base of the plan's stall items; and the commit before the phase deadline (U12).
plan_base=88d7bf1459b2009512ba2565a6ec575131a99aaf
u12_base=d7bc78eab673d41b4b692c254d23be8135aa8508
py=$(command -v python || command -v python3)
mkdir -p "$results"

affinity() { powershell.exe -NoProfile -Command '[Diagnostics.Process]::GetCurrentProcess().ProcessorAffinity' | tr -d '\r'; }

need() {
  local current; current=$(affinity)
  if [ "$1" = pinned ] && [ "$current" != "$pinned_mask" ]; then
    echo "block $block needs the pinned shell (affinity $pinned_mask), this one has $current; start one with start /affinity 555000 (see this script's header)" >&2; exit 2
  fi
  if [ "$1" = unpinned ] && [ "$current" = "$pinned_mask" ]; then
    echo "block $block needs a plain shell: here the BenchmarkDotNet host would share the measured cores" >&2; exit 2
  fi
}

linux_only() {
  [ "$(uname -s)" = Linux ] || { echo "block $block runs on the quiet Linux host: gates.py reads /proc/stat" >&2; exit 2; }
}

# A detached worktree of a base commit under $HOME, made once. A shallow clone lacks old commits: fetch them first.
base_tree() {
  local commit=$1 tree=$HOME/outbox-base-${1:0:7}
  git cat-file -e "$commit^{commit}" 2> /dev/null \
    || { echo "commit ${commit:0:7} is not in this clone; run git fetch --unshallow origin first" >&2; exit 2; }
  [ -d "$tree" ] || git worktree add --detach "$tree" "$commit" > /dev/null
  echo "$tree"
}

mark() { echo "$(date '+%F %T') $block $1" | tee -a "$results/timeline.txt"; }

# What the host is doing before a block measures. host.sh check reads /proc and /sys, which Git Bash on Windows does not
# have, so there it only reminds: PowerShell is not called from here.
host_check() {
  case $(uname -s) in
    MINGW*|MSYS*|CYGWIN*)
      echo "Windows: run 'powershell -File benchmarks/Outbox.Micro/windows-host.ps1 check' now and 'windows-host.ps1 record $results/host-$block.csv' beside block $block" ;;
    *) bash benchmarks/Outbox.Gates/host.sh check | tee "$results/host-$block.txt" ;;
  esac
}

# Only the containers a block needs, fresh, and each with its port published: Windows can reserve the port range that
# holds 55432 (WinNAT), and Docker then starts the container without the mapping and says nothing.
services() {
  docker compose -f "$compose" down -v
  docker compose -f "$compose" up -d --wait "$@"
  for service in "$@"; do
    docker ps --filter "name=outbox-comparisons-$service" --format '{{.Ports}}' | grep -q -- '->' \
      || { echo "$service has no published port; check netsh interface ipv4 show excludedportrange protocol=tcp" >&2; exit 2; }
  done
}

no_docker() {
  if docker info > /dev/null 2>&1; then
    echo "Docker is running. Quit Docker Desktop and run wsl --shutdown first: its VM takes cores at will." >&2; exit 2
  fi
}

# BenchmarkDotNet finds two projects with one name when a worktree sits inside this folder.
if git worktree list --porcelain | sed -n 's/^worktree //p' | grep -v "^$(git rev-parse --show-toplevel)\$" | grep -q "^$(git rev-parse --show-toplevel)/"; then
  echo "a git worktree lies inside this checkout; run from a checkout outside it (measurement plan, section 2.1)" >&2; exit 2
fi

mark start
# Every block starts with the host check (one block per invocation).
host_check
case $block in
  prepare)
    need unpinned
    git rev-parse HEAD > "$results/commit.txt"
    git status --short | tee "$results/status.txt"
    for project in Princz.Outbox.Benchmark benchmarks/Outbox.Comparisons benchmarks/Outbox.Gates \
                   benchmarks/Experiments/e16-body-owner benchmarks/Experiments/e17-kafka-clients; do
      dotnet build "$project" "${build[@]}"
    done
    ;;
  smoke)
    need pinned
    services pg rabbit kafka
    out=$results/smoke; mkdir -p "$out"
    gates=benchmarks/Outbox.Gates/bin/Release/net10.0/Outbox.Gates.dll
    dotnet $gates stall --stall every --rate 5000 --every 10000 --out "$out/refused.json" && echo "expected a refusal" >&2 || echo "refused (expected)"
    dotnet $gates stall --stall every --rate 2500 --every 10000 --out "$out/every.json"
    dotnet run -c Release --no-build --project benchmarks/Experiments/e17-kafka-clients -- --sizes 512 --paths batch --lanes 1 --rounds 1 > "$out/e17.txt"
    left=$(MSYS_NO_PATHCONV=1 docker exec outbox-comparisons-kafka /opt/kafka/bin/kafka-topics.sh --bootstrap-server localhost:39092 --list | grep -c outbox-e17 || true)
    echo "E17 topics left on the broker: $left (want 0)"
    OUTBOX_COMPARISON_PUBLISHERS='RabbitMQ.Client-confirmed-raw-p16,RabbitMQ.Client-confirmed-raw-zerocopy-p16' OUTBOX_COMPARISON_PAYLOADS=1048576 \
      dotnet run --project benchmarks/Outbox.Comparisons -c Release -p:RunAnalyzers=false --no-build -- --publishers --samples 1 --iterations 3 --output "$out/zerocopy"
    ;;
  micro)
    # U4's fix (N24 LargeBetween) with the dispatcher session before the audit and now, ten interleaved rounds.
    need unpinned; no_docker
    [ ! -e results ] || { echo "move ./results aside first: ci/micro-measure.sh writes there" >&2; exit 2; }
    [ -d "$HOME/outbox-micro-base" ] && git worktree remove --force "$HOME/outbox-micro-base"
    MICRO_FILTER='Princz.Outbox.Benchmark.Micro.N24*' MICRO_BASE_COMMIT=$micro_base OUTBOX_MICRO_ROUNDS=10 MICRO_MAX_ROUNDS=10 MICRO_AFFINITY=$micro_mask \
      bash ci/micro-measure.sh
    git worktree remove --force "$HOME/outbox-micro-base"
    mv results "$results/micro-n24"
    "$py" benchmarks/Outbox.Micro/micro.py report "$results/micro-n24/micro" "$results/micro-n24/report.md" --host-class shared \
      --session "$results/micro-n24/session" || true
    ;;
  protopromise)
    # D11, optional: P01, P03, P04 and P06 on the tuned desktop, ten rounds (about two hours).
    need unpinned; no_docker
    [ ! -e results ] || { echo "move ./results aside first: ci/micro-measure.sh writes there" >&2; exit 2; }
    MICRO_FILTER='Princz.Outbox.Benchmark.Micro.P0*' OUTBOX_MICRO_ROUNDS=10 MICRO_MAX_ROUNDS=10 MICRO_AFFINITY=$micro_mask bash ci/micro-measure.sh
    mv results "$results/protopromise"
    "$py" benchmarks/Outbox.Micro/micro.py report "$results/protopromise/micro" "$results/protopromise/report.md" --host-class shared || true
    ;;
  bdn)
    # U12 (the batch's time limits, in isolation: its base commit predates the package split) and U13 (the AMQP type
    # string). Ten launches each, so a time difference has to hold in every launch to count.
    need unpinned; no_docker
    dotnet run -c Release --no-build --project Princz.Outbox.Benchmark -- --filter '*BatchTimeLimitBenchmark*' '*AmqpTypeNameBenchmark*' \
      --launchCount 10 --memory --affinity $micro_mask --artifacts "$results/bdn" > "$results/bdn.log" 2>&1
    ;;
  aa)
    # R1 again (U1): the same build twice. Its floor says which lanes' throughput can be read on this host at all.
    need pinned
    services pg rabbit kafka nats
    bash benchmarks/Outbox.Comparisons/run-ci.sh "$results/aa-a" || echo "a lane of aa-a failed: $(cat "$results/aa-a/failed-lanes.txt")"
    bash benchmarks/Outbox.Comparisons/run-ci.sh "$results/aa-b" || echo "a lane of aa-b failed: $(cat "$results/aa-b/failed-lanes.txt")"
    "$py" benchmarks/Outbox.Comparisons/compare_results.py --baseline "$results/aa-a" "$results/aa-b" "$results/aa-report.md" || true
    ;;
  e16)
    # U7, the gate of ZeroCopyBody: twenty rounds, twice (two processes), so a launch of its own shows as such.
    need pinned
    services rabbit
    for n in 1 2; do
      dotnet run -c Release --no-build --project benchmarks/Experiments/e16-body-owner -- --amqp amqp://compare:compare@localhost:55672/ \
        --rounds 20 > "$results/e16-$n.txt"
    done
    ;;
  zerocopy)
    # U7 at the sizes where E16 showed a gain, and the 1 MiB slab fix: the four RabbitMQ rows, twice.
    need pinned
    services rabbit
    for n in 1 2; do
      OUTBOX_COMPARISON_PUBLISHERS='RabbitMQ.Client-confirmed-raw-p16,RabbitMQ.Client-confirmed-raw-zerocopy-p16,RabbitMQ.Client-confirmed-raw-batch-p16,RabbitMQ.Client-confirmed-raw-zerocopy-batch-p16' \
      OUTBOX_COMPARISON_PAYLOADS=262144,1048576 \
        dotnet run --project benchmarks/Outbox.Comparisons -c Release -p:RunAnalyzers=false --no-build -- --publishers --samples 5 --iterations 20 \
        --output "$results/zerocopy-$n"
    done
    ;;
  e17)
    # U9, the Dekaf batch flush: R7 of docs/performance/unmeasured-items-benchmark-guide.md, on a fresh broker.
    need pinned
    services kafka
    dotnet run -c Release --no-build --project benchmarks/Experiments/e17-kafka-clients -- --paths batch,window --lanes 1,4 --rounds 10 > "$results/e17-plain.txt"
    services kafka
    dotnet run -c Release --no-build --project benchmarks/Experiments/e17-kafka-clients -- --paths batch,window --lanes 1,4 --rounds 10 --slow-neighbour > "$results/e17-slow.txt"
    ;;
  stall)
    # The stall arm's own noise at the README's settings: ten runs of one build, the A/A that changes to the stall
    # behaviour are judged against. E2 is made (9da333c; measured against 88d7bf1 in
    # docs/performance/session-handoff-2026-12-02.md section 4), so on a checkout that has it this is the noise of the
    # E2 build; E3 has no change to compare yet.
    need pinned
    services pg
    mkdir -p "$results/stall"
    gates=benchmarks/Outbox.Gates/bin/Release/net10.0/Outbox.Gates.dll
    dotnet $gates stall --stall every --out "$results/stall/capacity.json"
    for n in $(seq 1 10); do
      dotnet $gates stall --stall every --rate 2500 --every 10000 --out "$results/stall/every-$n.json" || echo "run $n: exit $?"
    done
    for n in 1 2 3; do dotnet $gates stall --stall first --out "$results/stall/first-$n.json" || echo "first $n: exit $?"; done
    ;;
  e2stall)
    # Plan B9: a broker stall longer than PublishBatchTimeout (docker pause for 60 s against 30 s), ConcurrentBatches 1 and
    # 4, this build and main before E2, five repetitions each. Counts decide (retries, outages, transactions held open);
    # the times are leads on this host. E2 starts and pauses its own RabbitMQ.
    need pinned
    services pg
    base=$(base_tree "$plan_base")
    for side in head base; do
      tree=$PWD; [ "$side" = base ] && tree=$base
      dotnet build "$tree/benchmarks/Experiments/e2-broker-stall" "${build[@]}"
      dotnet run -c Release --no-build --project "$tree/benchmarks/Experiments/e2-broker-stall" -- --reps 5 --stalls 60 --cbs 1,4 \
        --output "$results/e2stall-$side" || echo "e2 $side: exit $?"
    done
    ;;
  e3batch)
    # Plan A3: duplicates after a broker stall on the batch path (OutboxOptions.BatchPublish), against the per-message path
    # and main before E2, five repetitions at PublishParallelism 16 and 64. --budget-minutes 60 keeps E3 from stopping
    # after four repetitions, which gates.py would report as not measured.
    need pinned
    services pg
    base=$(base_tree "$plan_base")
    out=$results/e3batch; mkdir -p "$out"
    e3=bin/e3-parallelism/release/e3-parallelism.dll
    dotnet build benchmarks/Experiments/e3-parallelism "${build[@]}" --artifacts-path "$out/build-head"
    dotnet build "$base/benchmarks/Experiments/e3-parallelism" "${build[@]}" --artifacts-path "$out/build-base"
    common=(--arms 16,64 --reps 5 --budget-minutes 60)
    dotnet "$out/build-base/$e3" "${common[@]}" --output "$out/base"
    dotnet "$out/build-head/$e3" "${common[@]}" --output "$out/head"
    dotnet "$out/build-head/$e3" "${common[@]}" --batch-publish --output "$out/head-batch"
    "$py" benchmarks/Outbox.Gates/gates.py experiments "$out/report.md" --e3-base "$out/base" --e3 "$out/head" \
      --e3-batch "$out/head-batch" || echo "a build has fewer than five runs at a parallelism: see $out/report.md"
    ;;
  e5pin)
    # Plan B11: autovacuum while one session holds its transaction open for PublishBatchTimeout + 30 s (60 s), as a hung
    # lane does, with the shipped autovacuum settings; then the same without the pin. Each with MarkProcessed and with
    # DeleteMessage (--completion mark|delete), and each with the unbounded and the after-last claim (--claim, plan A11):
    # eight sets, about 4 hours. Compare within one completion mode, not across. E5 starts its own PostgreSQL per
    # process, so the compose containers go.
    need pinned
    docker compose -f "$compose" down -v
    dotnet build benchmarks/Experiments/e5-autovacuum "${build[@]}"
    for completion in mark delete; do
      for claim in unbounded after-last; do
        for pin in 60 0; do
          dotnet run -c Release --no-build --project benchmarks/Experiments/e5-autovacuum -- --arms shipped --processes 6 \
            --duration 240 --pin-seconds "$pin" --completion "$completion" --claim "$claim"
          latest=$(ls -td benchmarks/Experiments/e5-autovacuum/results/*/ | head -1)
          cp -r "$latest" "$results/e5pin-$completion-$claim-$pin"
        done
      done
    done
    ;;
  u12)
    # Plan C4: the reused phase deadline (f7613c2) against the commit before it, the process lane, ten rounds with the
    # order turning. The lowest allocation per batch of the Princz row on each side decides.
    need pinned
    services pg rabbit
    base=$(base_tree "$u12_base")
    out=$results/u12; mkdir -p "$out"
    dll=bin/Outbox.Comparisons/release/Outbox.Comparisons.dll
    dotnet build benchmarks/Outbox.Comparisons "${build[@]}" --artifacts-path "$out/build-head"
    dotnet build "$base/benchmarks/Outbox.Comparisons" "${build[@]}" --artifacts-path "$out/build-base"
    for n in $(seq 1 10); do
      sides="head base"; [ $((n % 2)) = 0 ] && sides="base head"
      for side in $sides; do
        dotnet "$out/build-$side/$dll" --process --samples 1 --iterations 40 --output "$out/round-$n/$side/process"
      done
    done
    ;;
  o1)
    # Plan A1 and A8: gates O1 (DeleteInline past Wolverine) and R3 (Read Buffer Size 64 KiB), the storage step of
    # gates.py, ten rounds. The storage step measures this build only; run still wants a base harness, so it gets the same.
    linux_only
    services pg rabbit
    out=$results/o1; mkdir -p "$out"
    bash benchmarks/Outbox.Gates/host.sh check > "$out/host-before.txt" 2>&1 || true
    dotnet build benchmarks/Outbox.Comparisons "${build[@]}" --artifacts-path "$out/build-comparisons"
    dotnet build benchmarks/Outbox.Tuning "${build[@]}" --artifacts-path "$out/build-tuning"
    cmp=$out/build-comparisons/bin/Outbox.Comparisons/release/Outbox.Comparisons.dll
    "$py" benchmarks/Outbox.Gates/gates.py run "$out/gates" --rounds 10 --steps storage --head-comparisons "$cmp" \
      --base-comparisons "$cmp" --head-tuning "$out/build-tuning/bin/Outbox.Tuning/release/Outbox.Tuning.dll" --read-split 500
    bash benchmarks/Outbox.Gates/host.sh check > "$out/host-after.txt" 2>&1 || true
    # Exit 2 is expected: the O3 producer, endtoend and inbox items have no rounds here. Read the O1 and R3 lines.
    "$py" benchmarks/Outbox.Gates/gates.py report "$out/gates" "$out/report.md" --host-class "${HOST_CLASS:-dedicated}" || true
    ;;
  capacity)
    # Plan B10: the stall arm's capacity without a stall, this build against main before E2, ten pairs, the order
    # turning with the pair. The head/base ratio per pair decides.
    linux_only
    services pg
    base=$(base_tree "$plan_base")
    out=$results/capacity; mkdir -p "$out"
    dll=bin/Outbox.Gates/release/Outbox.Gates.dll
    dotnet build benchmarks/Outbox.Gates "${build[@]}" --artifacts-path "$out/build-head"
    dotnet build benchmarks/Outbox.Gates "${build[@]}" -p:OutboxLibraryRoot="$base/" --artifacts-path "$out/build-base"
    for n in $(seq 1 10); do
      sides="head base"; [ $((n % 2)) = 0 ] && sides="base head"
      for side in $sides; do
        dotnet "$out/build-$side/$dll" stall --stall every --out "$out/$side-$n.json" || echo "$side $n: exit $?"
      done
    done
    "$py" - "$out" << 'EOF' || true
import json, statistics, sys
from pathlib import Path
root = Path(sys.argv[1])
rate = lambda side, n: json.loads((root / f"{side}-{n}.json").read_text())["capacityRate"]
ratios = [rate("head", n) / rate("base", n) for n in range(1, 11)]
print("head/base capacity per pair:", ", ".join(f"{r:.3f}" for r in ratios), f"| median {statistics.median(ratios):.3f}",
      f"| head behind in {sum(r < 1 for r in ratios)} of 10")
EOF
    ;;
  *) echo "unknown block $block" >&2; exit 2 ;;
esac
mark end
