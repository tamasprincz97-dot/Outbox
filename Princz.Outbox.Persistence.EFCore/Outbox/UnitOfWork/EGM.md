# Outbox Unit of Work

## Overview
This directory groups the unit-of-work writers of the EF Core package. It has no direct source files. The only
implementation is in the `EFCore` subdirectory. The interfaces `IOutboxUnitOfWork` and `IOutboxUnitOfWorkProvider` are
declared in the Princz.Outbox.Abstractions project.

## Subdirectories & Boundaries
- EFCore: [./EFCore/EGM.md](./EFCore/EGM.md) - The public unit of work and its provider. A unit owns a `DbContext` and
  a transaction, buffers outbox messages for one array insert on the context's connection, and saves, inserts and
  commits once.
