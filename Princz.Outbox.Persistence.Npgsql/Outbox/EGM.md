# Outbox

## Overview

This directory groups the PostgreSQL implementation of the outbox. It contains no source files of its own. A producer saves
messages through a unit of work. The dispatcher in `Princz.Outbox` then claims them through a store, publishes them, and
saves the outcomes through the same store. A notifier shortens the time between those two steps, and retention in the store
removes finished rows.

The SQL text and the table layout belong to Storage, and the other two directories depend on it. The service registrations
in BackgroundService connect the parts.

## Subdirectories & Boundaries

- BackgroundService: [./BackgroundService/EGM.md](./BackgroundService/EGM.md) - The dependency injection registrations of the
  outbox, and the two notifiers that wake a dispatcher in another process: LISTEN/NOTIFY and the write-ahead log watcher.
- Storage: [./Storage/EGM.md](./Storage/EGM.md) - The dispatch stores, every SQL statement for both table layouts, retention,
  partitioning, schema completion and the startup schema check.
- UnitOfWork: [./UnitOfWork/EGM.md](./UnitOfWork/EGM.md) - The writers that save messages in the business transaction.
