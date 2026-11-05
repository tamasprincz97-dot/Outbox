# Optional CommandPool storage adapter

> **Unsupported for dispatch since the row-lock change.** Dispatch now keeps one transaction open from reading a batch
> until its outcomes commit, so the store must hand that transaction's connection to the save. `PreparedCommandPool`
> scopes each slot and its connection to one callback, so it cannot do that, and recreating persisted claims to fit it
> would bring back the engine that change removed. This project therefore builds only against the frozen lease-contract
> library described in `benchmarks/LeasedBaseline.props`, to keep its recorded comparisons reproducible.

`CommandPoolOutboxStore` implements `IOutboxStore` with the real `NpgsqlCommandPool`
runtime. It is an optional project outside the default solution. Building and testing
the default Outbox solution does not require the private package or an authenticated
GitHub checkout.

The adapter pins CommandPool source commit
`56d4cfdbc9554ef19c27e9a13d076186c349fd16` from
[`tamasprincz97-dot/CommandPool`](https://github.com/tamasprincz97-dot/CommandPool/tree/56d4cfdbc9554ef19c27e9a13d076186c349fd16).
That source declares version `0.1.0`; the local build uses
`0.1.0-outbox.56d4cfd` to distinguish it from older artifacts with the same upstream
version. On 2026-10-31, the NuGet.org flat-container lookup for `NpgsqlCommandPool`
returned HTTP 404. The package is not tracked in this repository. The reproducible
`scripts/Build-CommandPoolPackage.ps1` bootstrap writes it to the ignored
`artifacts/local-packages` directory without switching the CommandPool checkout's branch.

## Build the pinned private dependency

Use an authenticated checkout of CommandPool. The existing local checkout may be on
a review branch; these commands archive the exact commit without switching branches
or editing that checkout. Run from the Outbox repository root in PowerShell:

```powershell
$commandPoolCheckout = '../CommandPool'
$commandPoolCommit = '56d4cfdbc9554ef19c27e9a13d076186c349fd16'
$commandPoolVersion = '0.1.0-outbox.56d4cfd'
$bootstrapRoot = Join-Path $env:TEMP ('outbox-commandpool-' + [guid]::NewGuid().ToString('N'))
$snapshot = Join-Path $bootstrapRoot 'source'
$archive = Join-Path $bootstrapRoot 'source.zip'
$feed = Join-Path $bootstrapRoot 'packages'

New-Item -ItemType Directory -Path $bootstrapRoot | Out-Null
git -C $commandPoolCheckout fetch origin $commandPoolCommit
if ($LASTEXITCODE -ne 0) { throw 'Could not fetch the pinned CommandPool commit.' }
git -C $commandPoolCheckout archive --format=zip "--output=$archive" $commandPoolCommit
if ($LASTEXITCODE -ne 0) { throw 'Could not archive the pinned CommandPool commit.' }
Expand-Archive -LiteralPath $archive -DestinationPath $snapshot

dotnet pack "$snapshot/src/NpgsqlCommandPool/NpgsqlCommandPool.csproj" `
    -c Release "-p:Version=$commandPoolVersion" `
    "-p:RepositoryCommit=$commandPoolCommit" "-p:SourceRevisionId=$commandPoolCommit" `
    -p:RepositoryUrl=https://github.com/tamasprincz97-dot/CommandPool `
    --output $feed
if ($LASTEXITCODE -ne 0) { throw 'CommandPool packaging failed.' }

$adapterTests = 'integrations/Princz.Outbox.CommandPool/tests/Princz.Outbox.CommandPool.Tests.csproj'
dotnet restore $adapterTests --source $feed --source https://api.nuget.org/v3/index.json
if ($LASTEXITCODE -ne 0) { throw 'Optional adapter restore failed.' }
dotnet test $adapterTests --no-restore -c Release -p:RunAnalyzers=false
```

The runtime package includes its source generator. Its declared dependencies are
Npgsql `10.0.3` and Microsoft.Extensions.Hosting.Abstractions `10.0.5`, targeting .NET 10.
For later builds, pass `-p:CommandPoolFeed=<the packages directory>` or use an explicit
`dotnet restore --source <feed> --source https://api.nuget.org/v3/index.json` first.
Do not add a machine-specific private-feed path to the main repository's NuGet sources.

The current pinned commit declares an MIT package license and includes third-party notices. Historical measurements used the older pin; those results do not describe this version. Package publication remains separate from building the local evaluation package.

## Use the adapter

Add a project reference to `Princz.Outbox.CommandPool.csproj`, restore from the local
feed, and register it for the dispatcher through `IOutboxStore`:

```csharp
using Princz.Outbox.Outbox.BackgroundService;
using Princz.Outbox.Outbox.Storage;

services.AddSingleton<IOutboxStore>(sp => new CommandPoolOutboxStore(
    sp.GetRequiredService<NpgsqlDataSource>(),
    new CommandPoolOutboxStoreOptions
    {
        MaxRetainedPerCommand = 1,
        MinRetainedPerCommand = 0,
        IdleTimeout = TimeSpan.FromMinutes(1),
        MaxRetainedBatchCapacity = 1024
    }));
services.AddOutboxDispatcher();
```

Register the selected store before `AddOutboxDispatcher`; configure the serializer,
message publisher and normal outbox options through the application's existing setup.
The producer UoW can continue using its existing EF or Npgsql registration.

The host owns the data source and disposes the adapter before disposing it. Direct
construction supports either `using` or `await using`. `WarmUpAsync` opens the
configured minimum slots; with the default zero minimum it performs no eager opens.
Set a positive minimum only when startup preparation is desired and the shared budget
has capacity for it. `RetainedConnectionCount` reports currently idle prepared slots
belonging to this adapter, not active calls or total server connections.

## Transaction and memory boundaries

- Claim, completion, retry and renewal reuse the exact SQL constants from
  `NpgsqlOutboxStore`. Claims atomically acquire ownership and read their rows in one
  autocommitted statement. Outcome writes preserve claim-token checks and return
  actual affected counts. Dead-letter inspection and replay delegate to the regular
  store.
- Every pool is bound to one `NpgsqlDataSource`. Slots keep prepared connections open
  while retained. By default all CommandPool users of that data source share its
  quarter-of-maximum-pool-size retention budget, and each adapter command retains at
  most one slot. A one-connection data source retains zero slots. An explicit shared
  `RetentionBudget` must leave at least one connection for business work. Active calls
  still consume additional connections; this is an idle-retention bound, not a bound
  on application concurrency or PostgreSQL sessions.
- Each claim uses `SequentialAccess` and copies content into the normal
  `OutboxMessageBatch` ArrayPool buffers. Its reader is fully consumed and disposed
  before the slot returns. The batch owns those buffers until its disposal. The
  adapter does not use CommandPool's whole-row `QueryAsync` buffering for payloads.
- Broker publication occurs after `ClaimAsync` returns. No pool callback awaits a
  broker operation or consumer handler. A retained idle slot has no active SQL
  transaction.
- Batch lists are cleared on both success and failure. A list grown beyond
  `MaxRetainedBatchCapacity` shrinks after the call. CommandPool also clears reference
  parameter values on return. Retained slots therefore do not keep the last claim
  token, error strings or caller payload buffers alive.
- Broken-connection replay is fixed at zero. A connection can fail after PostgreSQL
  commits but before the caller sees success; silently retrying that claim could lease
  more rows. Normal outbox lease recovery handles such ambiguity.
- Execution uses public Npgsql APIs. BorrowedWire, write coalescing and experimental
  bulk merge are not used.
- Producer UoWs and inbox processing sessions continue using their existing business
  connection and transaction. CommandPool has no public API to attach a prepared pool
  to a caller-owned transaction. Redirecting those writes through independently owned
  connections would break atomicity.

## Validation and comparison

Focused tests run against real Testcontainers PostgreSQL. They cover committed claims,
256 KiB incompressible payload ownership, concurrent disjoint claims, stale-owner
guards, retry/dead-letter/replay, pre-canceled and database-blocked cancellation,
separate data sources, one-connection headroom, and idempotent disposal.

Six initial tests were observed failing against the unimplemented adapter. The
implemented adapter and public batch ownership contract passed all ten cases. These are correctness results. Throughput,
allocation and retained-memory comparisons must identify this adapter separately from
the default store: keeping prepared connections open changes the retention baseline.
The optional adapter is not selected as the default by these tests, and no blanket
performance improvement is claimed.

