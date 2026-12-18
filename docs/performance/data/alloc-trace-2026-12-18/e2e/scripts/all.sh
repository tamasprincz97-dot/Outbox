#!/bin/bash
S=/mnt/c/Users/tamas/AppData/Local/Temp/claude/s/626583497902/scratchpad/alloc-trace/e2e
L=~/wt/alloc-trace-data-2026-12-18/e2e/all.log
cd ~/wt/alloc-trace-e2e-22891ae
docker start outbox-comparisons-pg outbox-comparisons-rabbit outbox-comparisons-kafka >> $L 2>&1
docker compose -f benchmarks/compose.yml up -d --pull never nats >> $L 2>&1
sleep 15
docker ps --format '{{.Names}} {{.Image}} {{.Status}}' >> $L
for arm in "$@"; do
  case $arm in
    rabbit)          bash $S/arm.sh rabbit --broker rabbitmq ;;
    amqp10)          bash $S/arm.sh amqp10 --broker rabbitmq-amqp10 ;;
    kafka)           bash $S/arm.sh kafka --broker kafka ;;
    dekaf)           bash $S/arm.sh dekaf --broker kafka-dekaf ;;
    jetstream)       bash $S/arm.sh jetstream --broker jetstream ;;
    rabbit-ef)       bash $S/arm.sh rabbit-ef --broker rabbitmq --inbox ef ;;
    rabbit-copy)     bash $S/arm.sh rabbit-copy --broker rabbitmq --outbox-writer copy ;;
    rabbit-msgpack)  bash $S/arm.sh rabbit-msgpack --broker rabbitmq --codec messagepack ;;
  esac >> $L 2>&1
done
echo "ALL DONE $(date -u +%FT%TZ)" >> $L
