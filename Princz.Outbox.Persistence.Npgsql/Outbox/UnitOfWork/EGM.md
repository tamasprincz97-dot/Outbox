# UnitOfWork

## Overview

This directory groups the producer side of the outbox in this package: the units of work that save messages in the same
transaction as the business writes. It contains no source files of its own. There is one implementation, written directly
on Npgsql. The EF Core unit of work is in the `Princz.Outbox.Persistence.EFCore` project and shares the lifetime state
machine defined below this directory.

## Subdirectories & Boundaries

- Npgsql: [./Npgsql/EGM.md](./Npgsql/EGM.md) - The public unit-of-work provider, the Array, Batch and Copy writers, and the
  rules for commit, disposal and notification, and `NpgsqlOutboxWriter` for events in a transaction the application owns. Its own subdirectory, [Pooling](./Npgsql/Pooling/EGM.md), holds the pooled
  write buffers.
