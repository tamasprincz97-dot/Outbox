# E6: per-message end-to-end latency with an open-loop producer

Spec: `docs/reviews/2026-11-08-research-corpus-vs-code.md`, section 3, first row.

Uses the same disposable PostgreSQL 17 / RabbitMQ 4 containers as `benchmarks/Outbox.Tuning` (see its README; override with
`OUTBOX_COMPARISON_CONNECTION` and `OUTBOX_COMPARISON_AMQP`). It truncates `outbox.outbox_messages`.

```bash
dotnet run -c Release --project benchmarks/Experiments/e6-open-loop-latency
```

Output: `results/<utc-stamp>/results.md`, `summary.csv`, `environment.json`, `raw/*.csv` (per message), `raw/*.json` and `raw/*.log` (per process).

Flow (about 11 minutes with defaults):
1. Capacity: 3 fresh processes, each running 64 closed-loop single-message producers flat out for 5 s warm-up + 15 s; capacity is the median receive rate.
2. Arms `closed-group`, `open-50`, `open-90`, `open-110`; 3 rounds, each running every arm once in seeded random order, each in a fresh process: 5 s warm-up + 30 s measured, then drain.

Options: `--rounds 3 --rates 50,90,110 --warmup 5 --duration 30 --capacity-seconds 15 --concurrency 64 --payload 512 --drain-timeout 60 --max-messages 3000000 --results <dir>`.
