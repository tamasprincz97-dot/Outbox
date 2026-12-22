# EF Core Outbox

## Overview
This directory groups the outbox side of the EF Core package: the entity model, the unit-of-work writer, and the
registration that connects the Npgsql dispatch store to a `DbContext`. It has no direct source files. The other EF
writer, the `SaveChanges` interceptor, is in [../EFCore/EGM.md](../EFCore/EGM.md).

## Subdirectories & Boundaries
- BackgroundService: [./BackgroundService/EGM.md](./BackgroundService/EGM.md) - The public registration
  `AddOutboxServices<T>`, which builds the store from the layout of the context's model and adds retention and the
  dispatcher.
- Database: [./Database/EGM.md](./Database/EGM.md) - The entities, mappings, conventions and ready-made contexts for
  the single-table and split layouts.
- Storage: [./Storage/EGM.md](./Storage/EGM.md) - The internal helper that gives the Npgsql stores an unopened
  connection cloned from a `DbContext`.
- UnitOfWork: [./UnitOfWork/EGM.md](./UnitOfWork/EGM.md) - The public unit of work and provider that save outbox
  messages and business changes in one transaction.
