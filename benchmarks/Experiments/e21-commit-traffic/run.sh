#!/usr/bin/env bash
# A model of the commits that 3,000 events/s cause on one disk, without the library and without a broker: 4 producers make
# 600 transactions/s with five 8 KB rows each, beside inbox transactions in groups of 2 or 8.
#   run.sh arms [seconds] [rounds]     Do inbox commits lengthen the producer's transaction? Default 3 s, 3 rounds: 70 s.
#   run.sh fixed [microseconds] [seconds] [rounds]   The same arms with the data in memory, where every WAL sync takes
#                                      the given time and nothing else. Default 1000, 3 s, 3 rounds: 70 s. x86-64 only.
#   run.sh lz4 [microseconds] [seconds] [rounds]     The same server, inbox groups of 2 and 8 KB of JSON order lines, with
#                                      the payload column on pglz and on lz4. Default 1000, 3 s, 5 rounds: 65 s.
#   run.sh series [seconds] [checkpoint-at] [postgres options]   Producers only, one line per 5 s. Default 40 s: 90 s.
# It needs Linux, Docker and a host without other work. It starts its own PostgreSQL container and removes it.
set -euo pipefail
mode=${1:-arms}
name=outbox-e21-$$
tmp=$(mktemp)
trap 'docker rm -fv "$name" >/dev/null 2>&1 || true; rm -f "$tmp" "$tmp.wal" "$tmp.disk" "$tmp.tx" "$tmp.o" "$tmp.so"' EXIT
extra=(); storage=()
case $mode in
    series) seconds=${2:-40}; checkpoint=${3:-0}; extra=("${@:4}") ;;
    arms) seconds=${2:-3}; rounds=${3:-3} ;;
    fixed | lz4)
        seconds=${3:-3}; rounds=${4:-$([ "$mode" = lz4 ] && echo 5 || echo 3)}
        # fdatasync() that sleeps for NS nanoseconds, continues after a signal, and reports success. PostgreSQL syncs its
        # WAL with it. Data files use fsync(), which costs nothing in memory. Assembly, because `as` and `ld` are enough.
        as --defsym NS=$((${2:-1000} * 1000)) -o "$tmp.o" <<'ASM'
        .globl fdatasync
        .type fdatasync, @function
fdatasync:
        push $NS
        push $0
1:      mov $35, %eax           # nanosleep(rsp, rsp): the kernel writes the rest of the time back
        mov %rsp, %rdi
        mov %rsp, %rsi
        syscall
        cmp $-4, %rax           # EINTR
        je 1b
        add $16, %rsp
        xor %eax, %eax
        ret
        .section .note.GNU-stack, "", @progbits
ASM
        ld -shared -o "$tmp.so" "$tmp.o"; chmod 644 "$tmp.so"
        storage=(--tmpfs /var/lib/postgresql/data:size=6g -v "$tmp.so:/delay.so:ro" -e LD_PRELOAD=/delay.so) ;;
    *) echo "unknown mode $mode" >&2; exit 2 ;;
esac
docker run -d --name "$name" "${storage[@]}" -e POSTGRES_PASSWORD=probe postgres:17.11-alpine -c shared_buffers=1GB -c max_wal_size=8GB \
    -c min_wal_size=4GB -c checkpoint_timeout=30min -c track_wal_io_timing=on -c autovacuum=off "${extra[@]}" >/dev/null
until docker exec "$name" pg_isready -h 127.0.0.1 -U postgres >/dev/null 2>&1; do sleep 0.3; done
docker cp -q "$(dirname "$0")/../../Outbox.EndToEnd/order-lines.txt" "$name:/tmp/lines"
docker exec "$name" chmod 644 /tmp/lines
docker exec -i "$name" sh -c 'cat >/tmp/model.sh' <<'MODEL'
mode=$1; T=$2; R=$3; cd /tmp; export PGUSER=postgres
psql -Xq >/dev/null <<'SQL'
CREATE TABLE body AS SELECT n, decode((SELECT string_agg(md5(n::text || i::text), '') FROM generate_series(1, 512) i), 'hex') AS b
FROM generate_series(1, 64) n;
CREATE UNIQUE INDEX ON body (n);
CREATE TABLE orders (id bigserial PRIMARY KEY, a int);
CREATE TABLE outbox (id uuid PRIMARY KEY, content bytea NOT NULL);
CREATE TABLE inbox (processed_on_utc timestamptz NOT NULL DEFAULT clock_timestamp(), message_id uuid, consumer_id int,
    PRIMARY KEY (message_id, consumer_id));
CREATE INDEX ON inbox (processed_on_utc);
CREATE TABLE shipments (id bigserial PRIMARY KEY, message_id uuid);
-- Fill about 2 GB of WAL once, so that the measured part finds recycled segments.
SELECT count(pg_logical_emit_message(false, 'fill', repeat('x', 1000000))) FROM generate_series(1, 2000);
CHECKPOINT;
SQL
# The JSON is kept uncompressed here, because an insert would copy an already compressed value as it is.
[ "$mode" != lz4 ] || psql -Xq -c 'TRUNCATE body' -c 'ALTER TABLE body ALTER b SET STORAGE EXTERNAL' -c "INSERT INTO body
    SELECT n, convert_to('{\"order\":' || n || ',\"lines\":\"' || pg_read_file('/tmp/lines') || '\"}', 'UTF8') FROM generate_series(1, 64) n"
cat >producer.sql <<'SQL'
\set n random(1, 59)
BEGIN;
INSERT INTO orders (a) SELECT 1 FROM generate_series(1, 5);
INSERT INTO outbox SELECT gen_random_uuid(), b FROM body WHERE n BETWEEN :n AND :n + 4;
COMMIT;
SQL
cat >inbox.sql <<'SQL'
BEGIN;
WITH claim AS (INSERT INTO inbox (message_id, consumer_id) SELECT gen_random_uuid(), 7 FROM generate_series(1, :g)
    ON CONFLICT DO NOTHING RETURNING message_id) INSERT INTO shipments (message_id) SELECT message_id FROM claim;
COMMIT;
SQL
producers() { PGOPTIONS=$1 pgbench -n -M prepared -c 4 -j 2 -R 600 -T "$T" -l --log-prefix=tx -f producer.sql >/dev/null 2>&1; }
if [ "$mode" = series ]; then producers ''; exit; fi
wal() { psql -XAtF' ' -c "SELECT wal_sync, wal_sync_time, pg_current_xact_id()::text FROM pg_stat_wal"; }
rank() { awk -v c="$1" '{ print $c }' x | sort -n | awk -v n="$count" -v p="$2" 'NR == int(n * p) + 1'; }
arm() { # name, inbox transactions/s, group, options of the inbox, options of both
    before=$(wal); rm -f tx.*
    [ "$2" = 0 ] || PGOPTIONS="$4 $5" pgbench -n -M prepared -c 8 -j 2 -R "$2" -T "$T" -D g="$3" -f inbox.sql >/dev/null 2>&1 &
    producers "$5"; wait; sleep 1.1 # sessions publish their WAL counters within a second
    cat tx.* | awk '{ print $3 - $7, $3 }' >x; count=$(wc -l <x)
    echo "$r $1 $before $(wal) $(rank 1 .5) $(rank 1 .99) $(rank 2 .99)" | awk -v T="$T" '{ d = $6 - $3
        printf "%5d  %-12s %7.0f %8.2f %13.2f %7.2f %7.1f %20.1f\n", $1, $2, d / T, ($7 - $4) / d, ($8 - $5) / d, $9 / 1000, $10 / 1000, $11 / 1000 }'
}
echo 'round  arm          syncs/s  ms/sync  commits/sync  tx p50  tx p99  offer to commit p99'
r=1
while [ "$mode" = lz4 ] && [ "$r" -le "$R" ]; do
    for method in $([ $((r % 2)) = 0 ] && echo 'lz4 pglz' || echo 'pglz lz4'); do
        psql -Xqc "ALTER TABLE outbox ALTER content SET COMPRESSION $method"; arm "json-$method" 1500 2 '' ''
    done
    r=$((r + 1))
done
while [ "$r" -le "$R" ]; do
    i=0
    while [ "$i" -lt 5 ]; do
        case $(((i * 2 + r * 3) % 5)) in
            0) arm no-inbox 0 0 '' '' ;;
            1) arm groups-of-2 1500 2 '' '' ;;
            2) arm groups-of-8 375 8 '' '' ;;
            3) arm 2-async 1500 2 '-c synchronous_commit=off' '' ;;
            4) arm 2-delay300 1500 2 '' '-c commit_delay=300 -c commit_siblings=1' ;;
        esac
        i=$((i + 1))
    done
    psql -Xqc CHECKPOINT; r=$((r + 1))
done
[ "$mode" != lz4 ] || psql -XAtc "SELECT 'stored bytes per row, ' || pg_column_compression(content) || ': ' ||
    round(avg(pg_column_size(content))) FROM outbox GROUP BY pg_column_compression(content)"
MODEL
if [ "$mode" != series ]; then docker exec "$name" sh /tmp/model.sh "$mode" "$seconds" "$rounds"; exit; fi

device=$(findmnt -no SOURCE -T "$(docker info -f '{{.DockerRootDir}}')" | sed 's/\[.*//; s,^/dev/,,')
docker exec "$name" sh /tmp/model.sh series "$seconds" 1 &
until docker exec "$name" sh -c 'ls /tmp/tx.* >/dev/null 2>&1'; do sleep 0.2; done
docker exec -i "$name" psql -U postgres -XAtqF' ' >"$tmp.wal" <<SQL &
SELECT extract(epoch FROM clock_timestamp())::int, wal_sync, wal_sync_time FROM pg_stat_wal \watch i=1 c=$seconds
SQL
for i in $(seq "$seconds"); do
    if [ "$i" = "$checkpoint" ]; then docker exec "$name" psql -U postgres -Xqc CHECKPOINT & fi
    echo "$(date +%s) $(awk -v d="$device" '$3 == d { print $10, $19, $20 }' /proc/diskstats) $(awk '/^Dirty:/ { print $2 }' /proc/meminfo)"
    sleep 1
done >"$tmp.disk"
wait
docker exec "$name" sh -c 'cat /tmp/tx.*' >"$tmp.tx"
docker logs "$name" 2>&1 | grep -o 'checkpoint complete.*total=[0-9.]* s' | tail -n +2 || true
python3 - "$tmp" <<'PY'
import sys, collections
read = lambda n, k: [r for r in ([float(v) for v in l.split()] for l in open(f'{sys.argv[1]}.{n}')) if len(r) >= k]
tx = collections.defaultdict(list)
for r in read('tx', 7): tx[int(r[4])].append((r[2] - r[6]) / 1000)
step = lambda rows: {int(b[0]): [y - x for x, y in zip(a[1:], b[1:])] + b[-1:] for a, b in zip(rows, rows[1:])}
wal, disk, first, buckets = step(read('wal', 3)), step(read('disk', 5)), min(tx), collections.defaultdict(list)
for t in sorted(tx):
    if t in wal and t in disk: buckets[(t - first) // 5 * 5].append((tx[t], wal[t], disk[t]))
print('second  tx mean  tx max  syncs/s  ms/sync  ms/device flush  MB/s  peak MB/s  dirty MB')
for start, b in buckets.items():
    all_tx = [v for x in b for v in x[0]]; syncs = sum(x[1][0] for x in b); flushes = sum(x[2][1] for x in b)
    print(f"{start:6d} {sum(all_tx) / len(all_tx):8.2f} {max(all_tx):7.1f} {syncs / len(b):8.0f} {sum(x[1][1] for x in b) / max(1, syncs):8.2f}"
          f" {sum(x[2][2] for x in b) / max(1, flushes):16.2f} {sum(x[2][0] for x in b) / 2048 / len(b):5.0f}"
          f" {max(x[2][0] for x in b) / 2048:10.0f} {b[-1][2][4] / 1024:9.0f}")
PY
