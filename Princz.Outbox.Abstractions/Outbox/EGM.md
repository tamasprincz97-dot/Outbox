# Outbox Contracts

## Overview
This directory groups the contracts of the outbox side of the library. It has no source files of its own. The four
subdirectories follow a message from the producer to the broker: the event type, the unit of work that stores it, the
store that hands it to the dispatcher, and the publisher that sends it.

All types are public and share the namespace `Princz.Outbox`, whatever their directory. The runtime that uses these
contracts is in [Princz.Outbox/Outbox](../../Princz.Outbox/Outbox/EGM.md).

## Subdirectories & Boundaries
- Interface: [./Interface/EGM.md](./Interface/EGM.md) - `IOutboxEvent`, the base record `OutboxEvent` and the optional
  `IOutboxCorrelated`. It defines the one id that a message keeps from the outbox row to the consumer's inbox.
- UnitOfWork: [./UnitOfWork/EGM.md](./UnitOfWork/EGM.md) - `IOutboxUnitOfWork` and its provider, with which a producer
  commits events in the same transaction as its business data.
- Storage: [./Storage/EGM.md](./Storage/EGM.md) - `IOutboxStore`, `IOutboxReadBatch`, `IOutboxRetention` and
  `IOutboxContentLease`. It defines claiming, saving and purging rows, and who owns the payload memory.
- BackgroundService: [./BackgroundService/EGM.md](./BackgroundService/EGM.md) - `IOutboxPublisher`,
  `IOutboxBatchPublisher` and `IOutboxNotifier`. It defines the publish outcomes that decide whether a message is
  completed, retried or dead-lettered.
