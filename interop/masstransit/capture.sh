#!/usr/bin/env bash
# Records what the native MassTransit producer sends and what Princz.Outbox sends today (see README.md).
# Starts a RabbitMQ container, runs the capture on the empty broker and then again on the same, used broker, compares the
# two runs, writes recordings/ when they are equal, and removes the container. Needs docker and the .NET 10 runtime.
set -euo pipefail
here="$(cd "$(dirname "$0")" && pwd)"
image="${RABBITMQ_IMAGE:-rabbitmq:4.4-alpine}"
work="$(mktemp -d)"
user=interop
pass=interop
cid=""
consumer=""

cleanup() {
    if [ -n "$consumer" ]; then kill "$consumer" 2>/dev/null || true; fi
    if [ -n "$cid" ]; then docker rm -f "$cid" >/dev/null; fi
}
trap cleanup EXIT

dotnet build "$here/Capture/Interop.Capture.csproj" -c Release -m:4 -v q --nologo >/dev/null
capture() { dotnet "$here/Capture/bin/Release/net10.0/Interop.Capture.dll" "$@"; }
capture selfcheck >/dev/null

cid="$(docker run -d -p 127.0.0.1::5672 -e RABBITMQ_DEFAULT_USER=$user -e RABBITMQ_DEFAULT_PASS=$pass "$image")"
echo "broker container $cid"
# rabbitmqctl only after the server started: run earlier, it can leave an Erlang cookie that the server cannot read.
for _ in $(seq 120); do
    if docker logs "$cid" 2>&1 | grep -q "Server startup complete"; then break; fi
    sleep 0.5
done
if ! docker exec -u rabbitmq "$cid" rabbitmqctl -q await_startup >/dev/null 2>&1; then
    docker logs --tail 40 "$cid"
    exit 1
fi
docker exec -u rabbitmq "$cid" rabbitmqctl -q add_vhost interop >/dev/null
docker exec -u rabbitmq "$cid" rabbitmqctl -q set_permissions -p interop $user ".*" ".*" ".*" >/dev/null
export BROKER_HOST=127.0.0.1 BROKER_USER=$user BROKER_PASS=$pass
BROKER_PORT="$(docker port "$cid" 5672/tcp | head -n 1 | sed 's/.*://')"
export BROKER_PORT

dump() { # <virtual-host> <file prefix>
    docker exec -u rabbitmq "$cid" rabbitmqctl -q list_exchanges -p "$1" name type durable auto_delete internal arguments --formatter json >"$2.exchanges.json"
    docker exec -u rabbitmq "$cid" rabbitmqctl -q list_bindings -p "$1" source_name source_kind destination_name destination_kind routing_key arguments --formatter json >"$2.bindings.json"
    docker exec -u rabbitmq "$cid" rabbitmqctl -q list_queues -p "$1" name durable auto_delete exclusive messages arguments --formatter json >"$2.queues.json"
}

run_once() { # <output directory>
    local out="$1" vh name dir log jsonl
    mkdir -p "$out"
    docker exec -u rabbitmq "$cid" rabbitmqctl -q version >"$out/broker-version.txt"
    for vh in / interop; do
        if [ "$vh" = / ]; then name=default; else name="$vh"; fi
        dir="$out/$name"
        mkdir -p "$dir"
        capture declare "$vh"
        dump "$vh" "$dir/.producer"
        capture topology "$dir/.producer.exchanges.json" "$dir/.producer.bindings.json" "$dir/.producer.queues.json" "$dir/topology-producer.txt" types-only
        log="$work/consumer-$(basename "$out")-$name.log"
        jsonl="$work/consumer-$(basename "$out")-$name.jsonl"
        "$here/run-consumer.sh" "$BROKER_HOST" "$BROKER_PORT" "$vh" $user $pass "$jsonl" >"$log" 2>&1 &
        consumer=$!
        for _ in $(seq 120); do
            if grep -q '^ready$' "$log"; then break; fi
            sleep 0.5
        done
        grep -q '^ready$' "$log" || { cat "$log"; exit 1; }
        for serializer in stj newtonsoft raw; do capture native "$vh" "$serializer" "$jsonl" "$dir/native-$serializer.txt"; done
        capture library "$vh" "$jsonl" "$dir/library.txt"
        kill "$consumer"
        wait "$consumer" || true
        consumer=""
        dump "$vh" "$dir/.all"
        capture topology "$dir/.all.exchanges.json" "$dir/.all.bindings.json" "$dir/.all.queues.json" "$dir/topology.txt"
        rm "$dir"/.producer.*.json "$dir"/.all.*.json
    done
}

run_once "$work/empty"
run_once "$work/used"
if diff -r "$work/empty" "$work/used"; then
    mkdir -p "$here/recordings"
    cp -r "$work/empty/." "$here/recordings/"
    echo "the runs on the empty and on the used broker are equal; recordings written; work files in $work"
else
    echo "the runs on the empty and on the used broker differ; work files in $work"
    exit 1
fi
