#!/bin/bash
# usage: all2.sh <arm>...  Runs the listed arms one after another with arm2.sh; needs only PostgreSQL and RabbitMQ.
S=/mnt/c/Users/tamas/AppData/Local/Temp/claude/s/626583497902/scratchpad/alloc-trace/e2e
L=~/wt/alloc-trace-data-2026-12-18/e2e/all2.log
docker start outbox-comparisons-pg outbox-comparisons-rabbit >> $L 2>&1
sleep 15
docker ps --format '{{.Names}} {{.Image}} {{.Status}}' >> $L
for arm in "$@"; do
  case $arm in
    amqp10)          bash $S/arm2.sh amqp10-rerun trace --broker rabbitmq-amqp10 ;;
    rabbit)          bash $S/arm2.sh rabbit-rerun trace --broker rabbitmq ;;
    rabbit-ef)       bash $S/arm2.sh rabbit-ef trace --broker rabbitmq --inbox ef ;;
    rabbit-copy)     bash $S/arm2.sh rabbit-copy trace --broker rabbitmq --outbox-writer copy ;;
    rabbit-msgpack)  bash $S/arm2.sh rabbit-msgpack trace --broker rabbitmq --codec messagepack ;;
    rabbit-b512)     bash $S/arm2.sh rabbit-b512 trace --broker rabbitmq --bytes 512 ;;
  esac >> $L 2>&1
done
echo "ALL DONE $(date -u +%FT%TZ)" >> $L
