# Diagnostics image for the experiment harnesses: the same postgres:17-alpine the timed containers run, plus three
# extensions built from source (Alpine has no packages for them):
#   pg_stat_monitor  per-minute statement stats, CPU time, latency histogram (preloaded)
#   HypoPG           hypothetical indexes and hidden real ones for EXPLAIN what-ifs (CREATE EXTENSION hypopg; no preload)
#   pg_hint_plan     /*+ IndexScan(t idx) */ comments that force a plan, to measure the one the planner did not pick
#                    (preloaded, so hints work in every session; a query without a hint comment plans as usual)
# Use it for diagnostic and soak runs, not for timed comparisons: overhead with the monitors and hooks loaded is unmeasured.
#
#   docker build -t outbox-pg-diagnostics benchmarks/Experiments/Shared/pg-diagnostics
#   docker run -d --name outbox-diagnostics-pg -p 127.0.0.1:55433:5432 \
#     -e POSTGRES_PASSWORD=outbox_compare -e POSTGRES_DB=outbox_compare outbox-pg-diagnostics
FROM postgres:17-alpine AS build
ARG PGSM_VERSION=2.4.0
ARG HYPOPG_VERSION=1.4.5
ARG HINT_PLAN_VERSION=REL17_1_7_2
# Server headers include OpenSSL and GSSAPI headers; pg_hint_plan generates its query scanner with flex.
RUN apk add --no-cache build-base git openssl-dev krb5-dev flex bison
RUN git clone --depth 1 --branch ${PGSM_VERSION} https://github.com/percona/pg_stat_monitor.git /src/pg_stat_monitor \
 && git clone --depth 1 --branch ${HYPOPG_VERSION} https://github.com/HypoPG/hypopg.git /src/hypopg \
 && git clone --depth 1 --branch ${HINT_PLAN_VERSION} https://github.com/ossc-db/pg_hint_plan.git /src/pg_hint_plan
# with_llvm=no: skip the JIT bitcode, which would need the image's clang and llvm.
RUN for ext in pg_stat_monitor hypopg pg_hint_plan; do \
      make -C /src/$ext USE_PGXS=1 with_llvm=no \
      && make -C /src/$ext USE_PGXS=1 with_llvm=no install DESTDIR=/out || exit 1; \
    done

FROM postgres:17-alpine
COPY --from=build /out/usr/local/ /usr/local/
# pg_stat_statements first: Percona's README asks for pg_stat_monitor after it when both are loaded.
# pgsm_bucket_time 60 s gives one row per statement per minute, so drift over a long run stays visible.
# Plan capture stays off: with it on, EXPLAIN over a HypoPG hypothetical index fails ("cache lookup failed for index"),
# and it records plans only for plain SELECTs anyway. Enable it per session with SET pg_stat_monitor.pgsm_enable_query_plan = on.
CMD ["postgres", \
     "-c", "shared_preload_libraries=pg_stat_statements,pg_stat_monitor,pg_hint_plan", \
     "-c", "pg_stat_monitor.pgsm_bucket_time=60", \
     "-c", "pg_stat_monitor.pgsm_max_buckets=60", \
     "-c", "pg_stat_monitor.pgsm_enable_query_plan=off", \
     "-c", "track_io_timing=on"]
