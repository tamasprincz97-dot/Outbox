# Outbox tuning harness

Requires .NET 10, PostgreSQL 17 and RabbitMQ 4. Use disposable services: this harness truncates `outbox.outbox_messages`.

```bash
docker run -d --name outbox-tuning-pg -e POSTGRES_PASSWORD=outbox_compare -e POSTGRES_DB=outbox_compare -p 127.0.0.1:55432:5432 postgres:17-alpine
docker run -d --name outbox-tuning-rabbit -e RABBITMQ_DEFAULT_USER=compare -e RABBITMQ_DEFAULT_PASS=compare -p 127.0.0.1:55672:5672 rabbitmq:4-alpine
dotnet run --project benchmarks/Outbox.Tuning -c Release -- --samples 3 --iterations 20 --output artifacts/tuning
```

Override the disposable endpoints with `OUTBOX_COMPARISON_CONNECTION` and `OUTBOX_COMPARISON_AMQP`. Initial producer commits must have `synchronous_commit=on`.

Options:
- `--stage writers|dispatch|codecs|finalists|all` (default all).
- `--filter substring`, or `--only exact-name,another-name`.
- `--payloads 512,8192`: text length, not exact serialized wire size.
- `--queue-type classic|quorum`: durable queues with persistent messages and confirms. Quorum runs on this one-node broker do not model replica-network costs.
- `--random`: seeded high-entropy base64 text instead of an extremely repetitive string.
- `--samples N --iterations N`: measured operations per configuration/sample; each configuration also has ten warmups.
- `--profile`: sample active PostgreSQL wait events every 15 ms, record stored/wire footprint, and run the actual claim SQL through EXPLAIN ANALYZE/BUFFERS/WAL inside a rolled-back transaction after the timed workload. This is an instrumented run; do not use its rates as performance evidence.

For CommandPool, build the pinned package first, then build/run with `-p:CommandPoolFeed=/absolute/path/to/artifacts/local-packages`. To compare versions, also pass `-p:CommandPoolVersion=0.1.0-outbox.9979822` or `0.1.0-outbox.56d4cfd`. Both versions use the same explicit Npgsql 10.0.3 runtime in this harness. Use separate `--artifacts-path` build directories to avoid overwriting the other binary.

Example finalist run:

```bash
dotnet run --project benchmarks/Outbox.Tuning -c Release -- --stage finalists --samples 5 --iterations 40 --output artifacts/finalists
dotnet run --project benchmarks/Outbox.Tuning -c Release -- --stage finalists --only group-p32,group-memory-overlap,group-lz4,group-memory-lz4 --random --samples 5 --iterations 40 --payloads 8192 --output artifacts/high-entropy
```

Raw `samples.json` includes operation latencies, p50/p95/p99, allocation on all managed threads, client process CPU, WAL bytes, and average claim/publish/complete stage durations. The live consumer decodes the selected format and validates payload length and identity; database completed-row counts are checked too. Producer save and dispatch times are separate. `environment.json` records configuration and methodological limits.

Compare latency only with matching Batch and WorkBatches. The grouped controls process four producer transactions, allowing a fair one-versus-four-overlapping-batch comparison. Per-message throughput can be compared across batch sizes, but transaction latency is not individual-message queue latency. GC/receiver/harness allocations are included consistently. Small sample p99 estimates are weak.

Run builds/tests before measurement, never alongside it. Pin server images/digests, save source/binary/dependency hashes with the results, and avoid claiming that one local machine predicts production or sustained-load performance. Publisher confirms remain enabled for every case. The extremely repetitive payload intentionally provides an upper bound for compression; always check high-entropy payloads before recommending a codec.

All generated output belongs in git-ignored `artifacts/`, not source control.

`bash benchmarks/Outbox.Tuning/run-validation.sh artifacts/validation` builds once and runs the finalists, settings sweep and high-entropy controls sequentially. Set `CommandPoolFeed` (and optionally `CommandPoolVersion`) to include a locally built pool. Run old/new pool comparisons with the same Npgsql driver and separate build directories. `python3 benchmarks/Outbox.Tuning/summarize.py artifacts/validation/finalists` generates a compact table from completed durable runs and rejects invalidated results. Table percentiles are medians of each sample's percentile, not pooled percentiles or confidence intervals.
