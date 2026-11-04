# 1.2.0-preview.1

Local preview only; no package is published by this change.

- Explicit `OutboxWriterMode` selection exposes the existing prepared, array and COPY producers. Existing registration flags/defaults and original constructor/method signatures remain available.
- `INpgsqlOutboxUnitOfWork` exposes the unit's active connection and transaction so factory-created producers can share business writes. Commit/disposal still belong to the unit.
- Opt-in publish-after-commit reuses owned bytes after the durable business commit. Bounded local capacity falls back to polling; process loss recovers through persisted lease expiry. Shutdown does not flush this cache.
- Opt-in overlapping batches use independent scopes and leases, with bounded total publishing and exclusive poison-message isolation. Single-dispatcher mode requires one batch.
- Optional versioned MessagePack/LZ4 project reads explicitly configured legacy formats. Direct RabbitMQ consumers need the new decoder before enabling writes; MassTransit continues sending its normal envelope.
- Experimental synchronous pooled payload reads remain disabled by default. Failure scratch buffers are rented only when required. Claim, completion and committed-queue age histograms are added.
- Optional CommandPool integration pins upstream `56d4cfd` and permits an explicit version override for comparison. It remains separate from business-transaction producers and the default solution.
- PR regression CI builds the solution and runs database, Redis and RabbitMQ tests with disposable containers. Test fixtures pin PostgreSQL 17/Redis 7 alpine images and run collections sequentially to bound test resource use.

No schema migration or change to the delivery guarantee is included. Duplicate delivery and reordering remain possible. Defaults for batch size, publish concurrency, polling, serialization and writer mode are unchanged. Prototype options should be tested against production latency, broker topology and crash recovery before rollout.
