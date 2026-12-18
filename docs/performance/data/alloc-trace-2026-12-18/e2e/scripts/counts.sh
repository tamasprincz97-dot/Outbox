#!/bin/bash
# Prints: utc produced(bench_producer rows) outbox_rows dispatched(processed outbox rows) inbox_rows business_rows
db=$(docker exec outbox-comparisons-pg psql -U postgres -At -c "select datname from pg_database where datname like 'outbox_e2e_%' order by oid desc limit 1")
q="select (select count(*) from bench_producer)||' '||(select count(*) from outbox.outbox_messages)||' '||(select count(*) from outbox.outbox_messages where processed_on_utc is not null)||' '||(select count(*) from outbox.inbox_messages)||' '||(select count(*) from bench_business)"
echo "$(date -u +%FT%T.%3NZ) $(docker exec outbox-comparisons-pg psql -U postgres -d $db -At -c "$q" 2>&1 | tr '\n' ' ')"
