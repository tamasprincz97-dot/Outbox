#!/usr/bin/env bash
# End-to-end check of the samples. Starts PostgreSQL and RabbitMQ (compose.yml) unless SMOKE_REUSE_SERVICES=true, builds
# Samples.sln unless SMOKE_NO_BUILD=true, and runs the four apps. Then, each against its own orders:
#   1. SMOKE_ORDERS orders (interceptor, bound overload) get one shipment and one pending payment each;
#   2. a bulk request (interceptor, bound overload) ships every order in it;
#   3. a cancellation (explicit EF unit of work, routed by type id) cancels its shipment, with the order's version;
#   4. a payment capture (Npgsql unit of work, Split layout, zstd MemoryPack, MassTransit publisher) marks the shipment paid,
#      the shipping handler publishes ShipmentReleased in the same transaction, and the billing outbox keeps no row
#      (DeleteMessage). Then a payment and a cancellation of one order meet at the shipment's row, in both orders: a shipment
#      that was cancelled first is not released;
#   5. a "flaky" order fails its first two publishes, is retried and ships;
#   6. a "poison" order is rejected into the dead letters, does not ship, and ships once replayed;
#   7. one message is published a second time (its outbox row is marked unprocessed again, as after a crash between
#      publish and save) and the inbox skips it;
#   8. the rows carry the traceparent and the correlation id, and the metrics counted the publishes.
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
billing=http://127.0.0.1:5081
end=$((SECONDS + timeout_s))
pids=()

mkdir -p "$logs"
logs=$(cd "$logs" && pwd)
cleanup() {
  local status=$?
  for pid in "${pids[@]}" ${lock_pid:-}; do kill "$pid" 2> /dev/null || true; done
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
    --health-cmd "pg_isready -U postgres" --health-interval 2s --health-retries 30 postgres:17.11-alpine \
    postgres -c wal_level=logical -c max_replication_slots=4 -c max_wal_senders=4 > /dev/null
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

step "starting the billing service"
start Samples.Billing.Service Billing.Service
wait_until "the billing service" http "$billing/health"
wait_until "the billing service's bus" grep -q "Bus started" "$logs/Samples.Billing.Service.log"

step "starting the API"
start Samples.Orders.Api Orders.Api
wait_until "the API" http "$api/health"

step "starting the worker"
start Samples.Orders.Worker Orders.Worker

place() { # place <customer> <total>: prints the new order's id
  local response id
  response=$(http -X POST "$api/orders" -H 'Content-Type: application/json' -d "{\"customer\":\"$1\",\"total\":$2}")
  id=$(sed -nE 's/.*"id":"([0-9a-f-]{36})".*/\1/p' <<< "$response")
  [ -n "$id" ] || fail "POST /orders returned no id: $response"
  echo "$id"
}
quoted() { local list; list=$(printf "'%s'," "$@"); echo "${list%,}"; }
count() { sql "$1" "$2"; }
equals() { [ "$(sql "$1" "$2")" = "$3" ]; }
# No sample app reads this queue, so its depth only grows. Compare it with an earlier depth: a reused broker has old messages.
released_depth() { docker exec outbox-sample-rabbitmq rabbitmqctl -q list_queues name messages | awk '$1 == "sample.notifications.shipment-released" { n = $2 } END { print n + 0 }'; }
released_since() { [ "$(($(released_depth) - $1))" = "$2" ]; }
# Holds the row lock of one shipment in a psql session, so that the handlers queue behind it in the order they arrive.
lock_shipment() {
  local answer
  coproc LOCK { docker exec -i outbox-sample-postgres psql -U postgres -d shipping -qtA; }
  lock_pid=$LOCK_PID
  echo "BEGIN; SELECT 'locked' FROM shipments WHERE order_id = '$1' FOR UPDATE;" >&"${LOCK[1]}"
  read -r -t 10 answer <&"${LOCK[0]}" && [ "$answer" = locked ] || fail "could not lock the shipment of $1"
}
unlock_shipment() { echo "COMMIT; \\q" >&"${LOCK[1]}"; wait "$lock_pid" || true; lock_pid=; }
waiting() { equals shipping "SELECT count(*) FROM pg_stat_activity WHERE datname = 'shipping' AND wait_event_type = 'Lock'" "$1"; }
cancel() { http -X POST "$api/orders/$1/cancel" -H 'Content-Type: application/json' -d '{"reason":"changed my mind"}' > /dev/null; }
capture() { http -X POST "$billing/payments/$1/capture" > /dev/null; }

# 1. Orders through the interceptor.
step "1. placing $orders orders"
ids=()
for i in $(seq 1 "$orders"); do ids+=("$(place "customer-$i" "$i.50")"); done
http "$api/orders/${ids[0]}" > /dev/null || fail "GET /orders/${ids[0]} did not find the order"
order_list=$(quoted "${ids[@]}")
wait_until "$orders shipments" equals shipping "SELECT count(*) FROM shipments WHERE order_id IN ($order_list)" "$orders"
message_list=$(sql shipping "SELECT string_agg(quote_literal(message_id::text), ',') FROM shipments WHERE order_id IN ($order_list)")
wait_until "the worker to mark $orders outbox rows processed" \
  equals orders "SELECT count(*) FROM outbox.outbox_messages WHERE id IN ($message_list) AND processed_on_utc IS NOT NULL" "$orders"
[ "$(count shipping "SELECT count(*) FROM outbox.inbox_messages WHERE message_id IN ($message_list)")" = "$orders" ] \
  || fail "expected $orders inbox markers in shipping"
wait_until "$orders pending payments" equals billing "SELECT count(*) FROM payments WHERE order_id IN ($order_list) AND status = 'pending'" "$orders"
[ "$(count billing "SELECT count(*) FROM outbox.inbox_messages WHERE message_id IN ($message_list)")" = "$orders" ] \
  || fail "expected $orders inbox markers in billing"
step "   $orders orders shipped and billed, one inbox marker each in both consumers"

# 2. Bulk: three orders and their events in one SaveChanges.
step "2. placing three orders in one request"
bulk=$(http -X POST "$api/orders/bulk" -H 'Content-Type: application/json' \
  -d '[{"customer":"bulk-1","total":1},{"customer":"bulk-2","total":2},{"customer":"bulk-3","total":3}]')
mapfile -t bulk_ids < <(grep -oE '[0-9a-f]{8}-[0-9a-f-]{27}' <<< "$bulk")
[ "${#bulk_ids[@]}" = 3 ] || fail "POST /orders/bulk returned $bulk"
wait_until "the bulk orders' shipments" equals shipping "SELECT count(*) FROM shipments WHERE order_id IN ($(quoted "${bulk_ids[@]}"))" 3

# 3. Cancellation through an explicit EF unit of work; RoutingKeyForType sends it to order.cancelled.
cancelled=${ids[1]}
step "3. cancelling order $cancelled"
cancel "$cancelled"
wait_until "the shipment of $cancelled to be cancelled" \
  equals shipping "SELECT status || '/' || order_version FROM shipments WHERE order_id = '$cancelled'" "cancelled/2"

# 4. Payment capture on the Npgsql path; MassTransitOutboxPublisher delivers PaymentCaptured in MassTransit's envelope.
paid=${ids[2]}
step "4. capturing the payment of order $paid"
released_before=$(released_depth)
capture "$paid"
wait_until "the shipment of $paid to be paid" equals shipping "SELECT paid_at IS NOT NULL FROM shipments WHERE order_id = '$paid'" t
[ "$(count billing "SELECT status FROM payments WHERE order_id = '$paid'")" = captured ] || fail "payment of $paid not captured"
wait_until "the event of the shipping handler to be published" \
  equals shipping "SELECT count(*) FROM outbox.outbox_messages WHERE correlation_id = '$paid' AND processed_on_utc IS NOT NULL" 1
wait_until "ShipmentReleased to reach its queue" released_since "$released_before" 1

# The same two messages for one shipment, on two endpoints at the same time. Each order is forced through the row lock.
race() { # race <first> <second> <releases expected>
  local order markers
  order=$(place "race-$1" 7)
  wait_until "the shipment of $order" equals shipping "SELECT count(*) FROM shipments WHERE order_id = '$order'" 1
  wait_until "the pending payment of $order" equals billing "SELECT count(*) FROM payments WHERE order_id = '$order' AND status = 'pending'" 1
  markers=$(count shipping "SELECT count(*) FROM outbox.inbox_messages")
  lock_shipment "$order"
  "$1" "$order"; wait_until "$1 to wait for the shipment" waiting 1
  "$2" "$order"; wait_until "$2 to wait for the shipment" waiting 2
  unlock_shipment
  wait_until "both messages of $order" equals shipping "SELECT count(*) FROM outbox.inbox_messages" "$((markers + 2))"
  equals shipping "SELECT status || '/' || order_version || '/' || (paid_at IS NOT NULL) FROM shipments WHERE order_id = '$order'" cancelled/2/true \
    || fail "$1 before $2: the shipment should be cancelled and paid"
  equals shipping "SELECT count(*) FROM outbox.outbox_messages WHERE correlation_id = '$order'" "$3" \
    || fail "$1 before $2: expected $3 ShipmentReleased for $order"
}
step "   a cancellation, then the payment: nothing is released"
race cancel capture 0
step "   the payment, then a cancellation: released once"
race capture cancel 1
wait_until "exactly the two released shipments in the queue" released_since "$released_before" 2
wait_until "the billing outbox to delete its published rows" \
  equals billing "SELECT count(*) FROM outbox.outbox_message_records" 0
[ "$(count billing "SELECT count(*) FROM pg_inherits WHERE inhparent = 'outbox.outbox_message_records'::regclass")" -gt 0 ] \
  || fail "the billing outbox is not partitioned"

# 5. Two failed publishes (Failed, RetryAfter 1 s), then success on the third attempt.
step "5. placing a flaky order"
flaky=$(place flaky-1 5)
wait_until "the flaky order to ship" equals shipping "SELECT count(*) FROM shipments WHERE order_id = '$flaky'" 1
[ "$(count orders "SELECT retry_count FROM outbox.outbox_messages WHERE correlation_id = '$flaky'")" = 2 ] \
  || fail "the flaky order's message was not retried twice"

# 6. Rejected: dead-lettered at once; replay resends it with its id and content.
step "6. placing a poison order"
poison=$(place poison-1 6)
dead_listed() { http "$api/admin/outbox/dead-letters" | grep -q "$poison_message"; }
poison_message=""
find_poison() { poison_message=$(sql orders "SELECT id FROM outbox.outbox_messages WHERE correlation_id = '$poison' AND failed_permanently_on_utc IS NOT NULL"); [ -n "$poison_message" ]; }
wait_until "the poison message to be dead-lettered" find_poison
dead_listed || fail "GET /admin/outbox/dead-letters does not list $poison_message"
[ "$(count shipping "SELECT count(*) FROM shipments WHERE order_id = '$poison'")" = 0 ] || fail "the poison order shipped before its replay"
http -X POST "$api/admin/outbox/dead-letters/$poison_message/replay" > /dev/null
wait_until "the replayed poison order to ship" equals shipping "SELECT count(*) FROM shipments WHERE order_id = '$poison'" 1

# 7. At-least-once: the dispatcher publishes a message again when its outcome was not saved. Simulate that for one row.
message=$(sql shipping "SELECT message_id FROM shipments WHERE order_id = '${ids[0]}'")
step "7. publishing message $message a second time"
sql orders "UPDATE outbox.outbox_messages SET processed_on_utc = NULL WHERE id = '$message'" > /dev/null
skipped() { grep -q "messageId: $message was already processed, skipping" "$logs/Samples.Shipping.Consumer.log"; }
wait_until "the inbox to skip $message" skipped
wait_until "the worker to save the second publish" equals orders "SELECT processed_on_utc IS NOT NULL FROM outbox.outbox_messages WHERE id = '$message'" t
[ "$(count shipping "SELECT count(*) FROM shipments WHERE order_id IN ($order_list)")" = "$orders" ] || fail "the duplicate created a shipment"
[ "$(count shipping "SELECT count(*) FROM outbox.inbox_messages WHERE message_id = '$message'")" = 1 ] || fail "expected one inbox marker for $message"

# 8. Tracing, correlation and metrics.
step "8. checking traceparent, correlation id and metrics"
[ "$(count orders "SELECT count(*) FROM outbox.outbox_messages WHERE id IN ($message_list) AND traceparent IS NOT NULL")" = "$orders" ] \
  || fail "rows written inside a request should store its traceparent"
[ "$(count orders "SELECT correlation_id FROM outbox.outbox_messages WHERE id = '$message'")" = "${ids[0]}" ] \
  || fail "the correlation id should be the order id"
http "$billing/metrics" | grep -q '"outbox.messages_published":[1-9]' || fail "billing's metrics counted no publish"

# Expected failures are left out: EF's query against the missing migrations history on the first MigrateAsync (its
# category is not matched), the injected ones (the message names the sample's rule) and a PaymentCaptured that came
# before its shipment (MassTransit retries it). A log entry is its level line plus the indented message line.
unexpected=$(awk '/^(fail|crit): (Princz|MassTransit|Samples)/ { head = FILENAME ": " $0; next }
  head != "" { if ($0 !~ /the sample.s (flaky rule|reject list)|No shipment for order/) print head " " $0; head = "" }
  /R-FAULT/ { print FILENAME ": " $0 }' "$logs"/*.log)
[ -z "$unexpected" ] || fail "an app logged a failure: $unexpected"

step "PASS: every scenario above"
