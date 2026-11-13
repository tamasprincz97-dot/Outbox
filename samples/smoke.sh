#!/usr/bin/env bash
# End-to-end check of the samples. Starts PostgreSQL and RabbitMQ (compose.yml) unless SMOKE_REUSE_SERVICES=true, builds
# Samples.sln unless SMOKE_NO_BUILD=true, runs the consumer, the API and the worker, places SMOKE_ORDERS orders and waits
# until each has exactly one shipment. Then it makes the worker publish one message a second time (its outbox row is
# marked unprocessed again, as after a crash between publish and save) and checks that the inbox skipped it.
# Stops everything on exit and fails on any error. SMOKE_TIMEOUT (seconds) is the deadline for the waits after the build;
# each HTTP request has its own 10 s limit, and compose waits up to 120 s for healthy services. App logs: SMOKE_LOGS.
# SMOKE_REUSE_SERVICES=true uses the outbox-sample-* containers that already run (compose.yml) and leaves them running;
# the checks count only the orders this run places, so rows from earlier runs do not matter.
set -euo pipefail

here=$(cd "$(dirname "$0")" && pwd)
orders=${SMOKE_ORDERS:-20}
timeout_s=${SMOKE_TIMEOUT:-300}
logs=${SMOKE_LOGS:-$here/artifacts/smoke}
api=http://127.0.0.1:5080
end=$((SECONDS + timeout_s))
pids=()

mkdir -p "$logs"
logs=$(cd "$logs" && pwd)
cleanup() {
  local status=$?
  for pid in "${pids[@]}"; do kill "$pid" 2> /dev/null || true; done
  wait 2> /dev/null || true
  if [ "$status" -ne 0 ]; then
    for log in "$logs"/*.log; do [ -f "$log" ] && { echo "--- tail of $log" >&2; tail -n 40 "$log" >&2; }; done
  fi
  if [ "${SMOKE_REUSE_SERVICES:-false}" != true ]; then services_down; fi
  exit "$status"
}
trap cleanup EXIT

# compose.yml when Docker has the compose plugin (SMOKE_COMPOSE=off skips it); otherwise the same containers by docker run.
have_compose() { [ "${SMOKE_COMPOSE:-auto}" != off ] && docker compose version > /dev/null 2>&1; }
healthy() { [ "$(docker inspect --format '{{.State.Health.Status}}' "$1")" = healthy ]; }
services_up() {
  if have_compose; then
    docker compose -f "$here/compose.yml" up -d --wait --wait-timeout 120
    return
  fi
  docker run -d --name outbox-sample-postgres -e POSTGRES_PASSWORD=sample -e POSTGRES_DB=orders -p 127.0.0.1:55442:5432 \
    --health-cmd "pg_isready -U postgres" --health-interval 2s --health-retries 30 postgres:17.11-alpine > /dev/null
  docker run -d --name outbox-sample-rabbitmq -e RABBITMQ_DEFAULT_USER=sample -e RABBITMQ_DEFAULT_PASS=sample -p 127.0.0.1:55673:5672 \
    --health-cmd "rabbitmq-diagnostics -q ping" --health-interval 5s --health-retries 30 rabbitmq:4.4-alpine > /dev/null
  for container in outbox-sample-postgres outbox-sample-rabbitmq; do
    wait_until "$container to be healthy" healthy "$container"
  done
}
services_down() {
  if have_compose; then docker compose -f "$here/compose.yml" down -v > /dev/null 2>&1 || true
  else docker rm -f -v outbox-sample-postgres outbox-sample-rabbitmq > /dev/null 2>&1 || true; fi
}
http() { curl -fsS --max-time 10 "$@"; }
fail() { echo "smoke: FAIL: $*" >&2; exit 1; }
step() { echo "smoke: $*"; }
sql() { docker exec -i outbox-sample-postgres psql -U postgres -d "$1" -tAc "$2"; }
# Polls a command until it succeeds; fails with the message once the overall deadline passes.
wait_until() {
  local what=$1; shift
  until "$@" > /dev/null 2>&1; do
    [ "$SECONDS" -lt "$end" ] || fail "timed out waiting for $what"
    for pid in "${pids[@]}"; do kill -0 "$pid" 2> /dev/null || fail "an app exited while waiting for $what"; done
    sleep 1
  done
}
# Runs an app from its build output, so it reads its own appsettings.json.
start() {
  local app=$1 dir=$here/$2/bin/Release/net10.0
  [ -f "$dir/$app.dll" ] || fail "$dir/$app.dll is missing; build Samples.sln first"
  (cd "$dir" && exec dotnet "$app.dll") > "$logs/$app.log" 2>&1 &
  pids+=($!)
}

if [ "${SMOKE_REUSE_SERVICES:-false}" != true ]; then
  step "starting PostgreSQL and RabbitMQ"
  services_up
fi
if [ "${SMOKE_NO_BUILD:-false}" != true ]; then
  step "building Samples.sln"
  dotnet build "$here/Samples.sln" -c Release -nologo -v q
fi

step "starting the consumer"
start Samples.Shipping.Consumer Shipping.Consumer
wait_until "the consumer's bus" grep -q "Bus started" "$logs/Samples.Shipping.Consumer.log"

step "starting the API"
start Samples.Orders.Api Orders.Api
wait_until "the API" http "$api/health"

step "starting the worker"
start Samples.Orders.Worker Orders.Worker

step "placing $orders orders"
ids=()
for i in $(seq 1 "$orders"); do
  response=$(http -X POST "$api/orders" -H 'Content-Type: application/json' -d "{\"customer\":\"customer-$i\",\"total\":$i.50}")
  id=$(sed -nE 's/.*"id":"([0-9a-f-]{36})".*/\1/p' <<< "$response")
  [ -n "$id" ] || fail "POST /orders returned no id: $response"
  ids+=("$id")
done
http "$api/orders/${ids[0]}" > /dev/null || fail "GET /orders/${ids[0]} did not find the order"

# Every check below is limited to this run's orders and their messages (a shipment's message_id is the outbox row id).
order_list=$(printf "'%s'," "${ids[@]}"); order_list=${order_list%,}
shipments() { sql shipping "SELECT count(*) FROM shipments WHERE order_id IN ($order_list)"; }
all_shipped() { [ "$(shipments)" = "$orders" ]; }
wait_until "$orders shipments" all_shipped
message_list=$(sql shipping "SELECT string_agg(quote_literal(message_id::text), ',') FROM shipments WHERE order_id IN ($order_list)")
all_processed() {
  [ "$(sql orders "SELECT count(*) FROM outbox.outbox_messages WHERE id IN ($message_list) AND processed_on_utc IS NOT NULL")" = "$orders" ]
}
wait_until "the worker to mark $orders outbox rows processed" all_processed
[ "$(sql shipping "SELECT count(*) FROM outbox.inbox_messages WHERE message_id IN ($message_list)")" = "$orders" ] \
  || fail "expected $orders inbox markers"
step "$orders orders shipped, one shipment and one inbox marker each"

# At-least-once: the dispatcher publishes a message again when its outcome was not saved. Simulate that for one row.
message=$(sql shipping "SELECT message_id FROM shipments WHERE order_id = '${ids[0]}'")
step "publishing message $message a second time"
sql orders "UPDATE outbox.outbox_messages SET processed_on_utc = NULL WHERE id = '$message'" > /dev/null
skipped() { grep -q "messageId: $message was already processed, skipping" "$logs/Samples.Shipping.Consumer.log"; }
wait_until "the inbox to skip $message" skipped
republished() { [ "$(sql orders "SELECT processed_on_utc IS NOT NULL FROM outbox.outbox_messages WHERE id = '$message'")" = t ]; }
wait_until "the worker to save the second publish" republished
[ "$(shipments)" = "$orders" ] || fail "the duplicate created a shipment"
[ "$(sql shipping "SELECT count(*) FROM outbox.inbox_messages WHERE message_id = '$message'")" = 1 ] || fail "expected one inbox marker for $message"
# EF logs a failed query against the missing migrations history on the first MigrateAsync; that one is expected.
if grep -qE "R-FAULT|^(fail|crit): (Princz|MassTransit|Samples)" "$logs"/*.log; then fail "an app logged a failure"; fi

step "PASS: $orders orders shipped once each; the redelivered message $message was skipped by the inbox"
