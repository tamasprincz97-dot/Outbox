#!/usr/bin/env bash
# Empties the disposable database and broker named by container: reset-ci.sh <postgres> <rabbitmq>
set -euo pipefail

docker exec "$1" psql -U postgres -d postgres -v ON_ERROR_STOP=1 -c 'DROP DATABASE IF EXISTS outbox_compare WITH (FORCE)' -c 'CREATE DATABASE outbox_compare'
docker exec "$2" rabbitmqctl -q delete_vhost /
docker exec "$2" rabbitmqctl -q add_vhost /
docker exec "$2" rabbitmqctl -q set_permissions -p / compare '.*' '.*' '.*'
