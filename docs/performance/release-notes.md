# 1.2.0-preview.2

Local preview only; no package is published by this change. This preview breaks the dispatch API.

- `NpgsqlOutboxStore` pools batch buffers: descriptors, one payload slab per batch (instead of one rented array per message), and the outcome statements with their parameter lists. A disposed read batch exposes no messages. `OutboxMessageBatch.CopyFrom` also copies into one slab. `RabbitMqOutboxPublisher` rewrites a per-waiter message-id string in place unless an activity listener watches `RabbitMQ.Client.Publisher`. Measured: ~346 → ~235 B per message on the real stack.
- `OutboxDispatcher` is a singleton and the pipeline no longer creates a DI scope per batch. The default `MassTransitOutboxPublisher` publishes through the singleton `IBus`; call `AddScopedMassTransitOutboxPublisher()` to publish through the scoped `IPublishEndpoint`, which restores a scope (and dispatcher) per batch. A custom `IOutboxStore` or `IOutboxPublisher` must now be registered as a singleton unless that method is used.
- The EF registration's `IOutboxStore` is a singleton that takes a new context from the singleton `IDbContextFactory` for every batch, so one store serves concurrent batches and its read command is reused. The read batch now holds its connection lease by value instead of through a release callback.
- `RabbitMqOutboxPublisher` correlates publisher confirms itself instead of using the client's per-message tracking: reusable waiters keyed by sequence number, one multiple-ack settling many sends, and reused `BasicProperties`. Failures keep the client's exception types (`PublishException`, `PublishReturnException`, `OperationInterruptedException`). Measured: ~1 436 → ~346 B per message on the real stack.
- `OutboxProcessorMaxParalleism` now limits each batch on its own. With `ConcurrentBatches` above one, up to `ConcurrentBatches * OutboxProcessorMaxParalleism` publishes can be in flight, and an isolated retry is isolated only from its own batch. The shared cross-batch gate (`OutboxPublishConcurrency`) is removed; under contention it allocated about 170 B per message.
- Dispatch owns rows with PostgreSQL row locks instead of persisted claims. Each batch reads with `SELECT … FOR UPDATE SKIP LOCKED`, publishes while its transaction stays open, then saves outcomes and commits in one round trip. No claim token, lease, renewal or release write remains in the runtime.
- `IOutboxStore` is now `ReadBatchAsync` plus dead-letter listing and replay. `IOutboxReadBatch.SaveAsync` validates that every outcome belongs to the batch once, checks each update's row count inside the transaction, and returns counts only after `COMMIT` succeeds. Disposal without a save rolls back. `OutboxLeasedMessage` is renamed `OutboxStoredMessage`.
- `OutboxDispatcher.DispatchAsync` and `OutboxPipeline.DispatchAsync` no longer take an instance id. `OutboxDispatchResult.LostClaims` is removed. A failed save now throws instead of reporting lost claims.
- New `OutboxOptions.BatchReadTimeout` bounds the connection wait and read; the save has a fixed 30-second limit. Removed: `LeaseDuration`, `CommittedBatchCapacity`, `MaxCommittedBatchBytes`.
- Retired: `singleDispatcher` and `OutboxWriterMode.PublishAfterCommit` throw at registration. `NpgsqlSingleDispatcherOutboxStore`, `OutboxCommittedBatchQueue` and the internal lease repositories are deleted.
- Metrics: `outbox.read_duration`, `outbox.save_duration`, `outbox.rollback_duration`, `outbox.transaction_duration` and `outbox.messages_acquired` replace the claim, completion, queue-age and lost-claim instruments.
- The CommandPool adapter cannot hand a transaction from read to save, so it is unsupported for dispatch and builds only against the frozen lease-contract library (`benchmarks/LeasedBaseline.props`), as do the dispatch and streaming comparison benchmarks.

Deployment: stop all lease-based workers before starting this version; mixed versions do not coordinate. The `DropLegacyLeaseColumns` migration drops the `locked_by` and `leased_until` columns, so apply it only after every old worker has stopped; rows an old worker was publishing are dispatched again at once. The `OutboxMessageEntity.LockedBy` and `LeasedUntil` properties are removed. Each active batch holds one connection while publishing, so size the dispatch pool for `ConcurrentBatches` and keep `idle_in_transaction_session_timeout` above `PublishBatchTimeout`.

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
