#!/usr/bin/env bash
# Starts the disposable PostgreSQL and (unless "postgres" is passed) RabbitMQ the comparison and gate harnesses expect,
# on 127.0.0.1:55432 and 127.0.0.1:55672, and waits until they report healthy. "comparison" also starts Kafka on
# 127.0.0.1:39092 and NATS JetStream on 127.0.0.1:44222 for the comparison's Kafka and NATS rows; the gates leave them out.
# Latchkey CI service containers cannot take health checks or a loopback-only port, and reset-ci.sh needs the
# containers by name, so they are started here. Names: outbox-postgres, outbox-rabbitmq, outbox-kafka, outbox-nats.
set -euo pipefail

docker run -d --name outbox-postgres \
  -e POSTGRES_PASSWORD=outbox_compare -e POSTGRES_DB=outbox_compare \
  -p 127.0.0.1:55432:5432 \
  --health-cmd "pg_isready -U postgres" --health-interval 5s --health-timeout 5s --health-retries 20 \
  postgres:17.11-alpine > /dev/null
containers=(outbox-postgres)
if [ "${1:-all}" != postgres ]; then
  docker run -d --name outbox-rabbitmq \
    -e RABBITMQ_DEFAULT_USER=compare -e RABBITMQ_DEFAULT_PASS=compare \
    -p 127.0.0.1:55672:5672 \
    --health-cmd "rabbitmq-diagnostics -q ping" --health-interval 5s --health-timeout 10s --health-retries 20 \
    rabbitmq:4.4-alpine > /dev/null
  containers+=(outbox-rabbitmq)
fi
if [ "${1:-all}" = comparison ]; then
  # One KRaft node whose listener port is the host port, so the advertised address works from the host.
  docker run -d --name outbox-kafka \
    -e CLUSTER_ID=4L6g3nShT-eMCtK--X86sw -e KAFKA_NODE_ID=1 -e KAFKA_PROCESS_ROLES=broker,controller \
    -e KAFKA_LISTENERS=PLAINTEXT://:39092,CONTROLLER://:39093 -e KAFKA_ADVERTISED_LISTENERS=PLAINTEXT://127.0.0.1:39092 \
    -e KAFKA_LISTENER_SECURITY_PROTOCOL_MAP=CONTROLLER:PLAINTEXT,PLAINTEXT:PLAINTEXT -e KAFKA_CONTROLLER_LISTENER_NAMES=CONTROLLER \
    -e KAFKA_CONTROLLER_QUORUM_VOTERS=1@localhost:39093 -e KAFKA_INTER_BROKER_LISTENER_NAME=PLAINTEXT \
    -e KAFKA_OFFSETS_TOPIC_REPLICATION_FACTOR=1 -e KAFKA_TRANSACTION_STATE_LOG_REPLICATION_FACTOR=1 \
    -e KAFKA_TRANSACTION_STATE_LOG_MIN_ISR=1 -e KAFKA_SHARE_COORDINATOR_STATE_TOPIC_REPLICATION_FACTOR=1 \
    -e KAFKA_SHARE_COORDINATOR_STATE_TOPIC_MIN_ISR=1 -e KAFKA_GROUP_INITIAL_REBALANCE_DELAY_MS=0 \
    -e "KAFKA_HEAP_OPTS=-Xms512m -Xmx512m" \
    -p 127.0.0.1:39092:39092 \
    --health-cmd "/opt/kafka/bin/kafka-topics.sh --bootstrap-server 127.0.0.1:39092 --list" \
    --health-interval 5s --health-timeout 20s --health-retries 30 \
    apache/kafka:4.4.0 > /dev/null
  docker run -d --name outbox-nats \
    -p 127.0.0.1:44222:4222 \
    --health-cmd "wget -q -O /dev/null 'http://127.0.0.1:8222/healthz?js-enabled-only=true'" \
    --health-interval 5s --health-timeout 5s --health-retries 20 \
    nats:2.15.3-alpine -js -sd /data -m 8222 > /dev/null
  containers+=(outbox-kafka outbox-nats)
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
