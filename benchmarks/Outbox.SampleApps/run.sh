#!/usr/bin/env bash
# Measures the sample apps as deployed: fresh PostgreSQL and RabbitMQ (samples/compose.yml, outbox-sample-* containers),
# the four apps from their Release builds with logging at Warning, then the load phases of Program.cs. Stops the apps
# with SIGTERM so each writes its library histograms (SAMPLE_TELEMETRY_RAW), and writes results/<stamp>/results.md.
# Arguments go to the generator, e.g. `run.sh --rounds 5 --duration 30 --rates 20,50,100,200`.
# NO_BUILD=true skips the builds. The services are deleted at the end (docker compose down -v).
set -euo pipefail

here=$(cd "$(dirname "$0")" && pwd)
root=$(cd "$here/../.." && pwd)
samples=$root/samples
run=$here/results/$(date -u +%Y%m%d-%H%M%S)
mkdir -p "$run"
pids=()

stop_apps() {
  for pid in "${pids[@]}"; do kill -TERM "$pid" 2> /dev/null || true; done
  for pid in "${pids[@]}"; do
    for _ in $(seq 1 60); do kill -0 "$pid" 2> /dev/null || break; sleep 0.5; done
    kill -KILL "$pid" 2> /dev/null || true
  done
  pids=()
}
cleanup() {
  local status=$?
  stop_apps
  docker compose -f "$samples/compose.yml" down -v > /dev/null 2>&1 || true
  exit "$status"
}
trap cleanup EXIT

wait_for() { # wait_for <what> <command...>
  local what=$1; shift
  for _ in $(seq 1 120); do "$@" > /dev/null 2>&1 && return 0; sleep 1; done
  echo "timed out waiting for $what" >&2; exit 1
}
start() { # start <name> <project dir> <assembly>
  local dir=$samples/$2/bin/Release/net10.0
  (cd "$dir" && exec env Logging__LogLevel__Default=Warning Logging__LogLevel__MassTransit=Information \
      Logging__LogLevel__Princz.Outbox.Transport.MassTransit=Warning SAMPLE_TELEMETRY_RAW="$run/telemetry-$1.csv" \
      dotnet "$3.dll") > "$run/$1.log" 2>&1 &
  pids+=($!)
  list+=("$1=$!")
}

if [ "${NO_BUILD:-false}" != true ]; then
  dotnet build "$samples/Samples.sln" -c Release -nologo -v q > "$run/build.log" 2>&1 || { tail -30 "$run/build.log"; exit 1; }
  dotnet build "$here" -c Release -nologo -v q >> "$run/build.log" 2>&1 || { tail -30 "$run/build.log"; exit 1; }
fi

docker compose -f "$samples/compose.yml" down -v > /dev/null 2>&1 || true
docker compose -f "$samples/compose.yml" up -d --wait --wait-timeout 120 > /dev/null

# The order of samples/smoke.sh: consumers first, so the first measured phase does not include their startup.
list=()
start shipping Shipping.Consumer Samples.Shipping.Consumer
wait_for "the shipping bus" grep -q "Bus started" "$run/shipping.log"
start billing Billing.Service Samples.Billing.Service
wait_for "billing" curl -fsS http://127.0.0.1:5081/health
wait_for "the billing bus" grep -q "Bus started" "$run/billing.log"
start api Orders.Api Samples.Orders.Api
wait_for "the API" curl -fsS http://127.0.0.1:5080/health
start worker Orders.Worker Samples.Orders.Worker
sleep 3

status=0
SAMPLE_PIDS=$(IFS=,; echo "${list[*]}") SAMPLE_COMMIT=$(git -C "$root" rev-parse --short HEAD) \
  dotnet "$here/bin/Release/net10.0/Outbox.SampleApps.dll" --run "$run" "$@" || status=$?
stop_apps
dotnet "$here/bin/Release/net10.0/Outbox.SampleApps.dll" report --run "$run"
grep -h -E "fail:|crit:|Unhandled" "$run"/{api,worker,billing,shipping}.log | sort | uniq -c | sort -rn | head -20 > "$run/app-errors.txt" || true
echo "results: $run/results.md (generator exit $status)"
exit "$status"
