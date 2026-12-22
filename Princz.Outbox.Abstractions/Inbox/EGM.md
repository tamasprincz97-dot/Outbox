# Inbox Contracts

## Overview
This directory groups the inbox contracts. The repository and session interfaces are in the subdirectory
[Repository](./Repository/EGM.md). The directory itself contains one type, the exception that reports a timeout while
claiming an inbox marker.

The exception is public and is in the namespace `Princz.Outbox`. Nothing in this project throws it; the Npgsql code in
Princz.Outbox.Persistence.Npgsql does, also for the EF Core repository, which uses the same insert. It lives here so
that a consumer can catch it without a reference to a persistence package.

## Interface
- `InboxClaimTimeoutException` is a sealed exception with the three usual constructors. It has no members of its own.
  [InboxClaimTimeoutException.cs:InboxClaimTimeoutException]
- Subdirectory [Repository](./Repository/EGM.md) holds `IInboxRepository` and the session interfaces that claim a
  delivery and commit it together with the handler's writes.

## Invariants
- The exception means that a configured lock-wait limit was reached while another transaction held the same marker. The
  delivery was not processed and may be retried. [InboxClaimTimeoutException.cs:InboxClaimTimeoutException]
- The Npgsql code throws it only when a lock-wait limit is configured and PostgreSQL reports that the lock is not
  available. The transaction must then be rolled back before redelivery.
  [Princz.Outbox.Persistence.Npgsql/Inbox/Repository/Npgsql/NpgsqlInboxInsert.cs:LockNotAvailable]

## Side Effects
- None

## Verification
- Run: `dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release` from the repository root. The test project
  needs Docker, because it uses Testcontainers.
- Run:
  `dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release --filter "FullyQualifiedName~InboxCallerTransactionTests"`
  from the repository root, for the tests that cover this directory.
