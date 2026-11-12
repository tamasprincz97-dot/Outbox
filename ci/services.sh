#!/usr/bin/env bash
# Starts the disposable PostgreSQL and (unless "postgres" is passed) RabbitMQ the comparison and gate harnesses expect,
# on 127.0.0.1:55432 and 127.0.0.1:55672, and waits until both report healthy.
# Latchkey CI service containers cannot take health checks or a loopback-only port, and reset-ci.sh needs the
# containers by name, so they are started here. Names: outbox-postgres, outbox-rabbitmq.
# With GATES_PIN=true both containers run on their own cores (ci/gates-cpus.sh), away from the harness.
set -euo pipefail

pin=()
if [ "${GATES_PIN:-false}" = true ]; then
  eval "$(bash ci/gates-cpus.sh)"
  if [ -n "${GATES_SERVICES_CPUS:-}" ]; then
    pin=(--cpuset-cpus "$GATES_SERVICES_CPUS")
    echo "PostgreSQL and RabbitMQ on CPUs $GATES_SERVICES_CPUS"
  fi
fi

docker run -d --name outbox-postgres "${pin[@]}" \
  -e POSTGRES_PASSWORD=outbox_compare -e POSTGRES_DB=outbox_compare \
  -p 127.0.0.1:55432:5432 \
  --health-cmd "pg_isready -U postgres" --health-interval 5s --health-timeout 5s --health-retries 20 \
  postgres:17.11-alpine > /dev/null
containers=(outbox-postgres)
if [ "${1:-all}" != postgres ]; then
  docker run -d --name outbox-rabbitmq "${pin[@]}" \
    -e RABBITMQ_DEFAULT_USER=compare -e RABBITMQ_DEFAULT_PASS=compare \
    -p 127.0.0.1:55672:5672 \
    --health-cmd "rabbitmq-diagnostics -q ping" --health-interval 5s --health-timeout 10s --health-retries 20 \
    rabbitmq:4.4-alpine > /dev/null
  containers+=(outbox-rabbitmq)
fi

for container in "${containers[@]}"; do
  for _ in $(seq 1 120); do
    status=$(docker inspect --format '{{.State.Health.Status}}' "$container")
    [ "$status" = healthy ] && break
    [ "$status" = unhealthy ] && { docker logs --tail 50 "$container"; exit 1; }
    sleep 2
  done
  [ "$status" = healthy ] || { echo "$container did not become healthy" >&2; docker logs --tail 50 "$container"; exit 1; }
  echo "$container healthy"
done
