# Outbox Runtime

## Overview
This directory groups the runtime of the outbox. It has no source files of its own. The subdirectories contain the
workers that dispatch stored messages, the service that deletes old rows, the options that configure both, and the
helpers for batch memory and wire text that the stores and transports share.

The contracts that this code consumes, such as `IOutboxStore` and `IOutboxPublisher`, are in
[Princz.Outbox.Abstractions/Outbox](../../Princz.Outbox.Abstractions/Outbox/EGM.md). Their implementations are in the
Persistence and Transport packages. No SQL and no broker client code belongs here.

## Subdirectories & Boundaries
- BackgroundService: [./BackgroundService/EGM.md](./BackgroundService/EGM.md) - The dispatcher, the pipeline, the fresh
  and retry workers, the in-process notifier and the dependency injection entry points. It owns the retry policy and the
  rules for broker outages.
- Cleanup: [./Cleanup/EGM.md](./Cleanup/EGM.md) - The hosted service that purges old outbox and inbox rows through
  `IOutboxRetention` and, with partitioned tables, drives partition maintenance.
- Options: [./Options/EGM.md](./Options/EGM.md) - `OutboxOptions` with the defaults and limits of every setting, and its
  validator.
- Storage: [./Storage/EGM.md](./Storage/EGM.md) - `OutboxMessageBatch` with its pooled payload memory and holds, and the
  text helpers for stored errors and transport headers.
