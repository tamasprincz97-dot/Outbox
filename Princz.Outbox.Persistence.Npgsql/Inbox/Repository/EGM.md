# Repository

## Overview

This directory groups the implementations of `IInboxRepository` in this package. It contains no source files of its own.
There is one implementation, written directly on Npgsql. The EF Core implementation is in the
`Princz.Outbox.Persistence.EFCore` project and reuses the insert commands defined below this directory.

## Subdirectories & Boundaries

- Npgsql: [./Npgsql/EGM.md](./Npgsql/EGM.md) - The internal repository that opens a connection and a transaction per claim
  and returns a processing session, together with the pooled marker inserts and the lock-wait handling that every inbox
  entry point shares.
