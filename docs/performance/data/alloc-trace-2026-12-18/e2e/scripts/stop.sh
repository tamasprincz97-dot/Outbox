#!/bin/bash
docker stop outbox-comparisons-pg outbox-comparisons-rabbit outbox-comparisons-kafka outbox-comparisons-nats
docker ps -a --format '{{.Names}} {{.Status}}' | grep outbox-
pgrep -af Outbox.EndToEnd | grep -v pgrep || echo "no harness process"
