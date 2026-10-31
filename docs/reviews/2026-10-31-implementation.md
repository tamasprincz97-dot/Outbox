# Outbox reliability and performance implementation record

This working tree repairs the five critical findings from the [base-commit review](2026-10-31-outbox-review.md).
The [comparison report](2026-10-31-library-comparison.md) distinguishes actual-library
measurements from implementation guarantees and allocation from retained memory.

## Five defect repairs

| Finding | Resulting behavior | Regression evidence |
| --- | --- | --- |
| Inbox marker committed before handler | `BeginProcessingAsync` owns an uncommitted insert and transaction through processing. Success commits; failure/disposal rolls back. Competing deliveries wait for the transaction outcome. | `InboxProcessingTests`: interrupted processing, handler rollback, duplicate contention, enlisted business writes, EF and Npgsql paths. |
| Ambient pending events duplicated on repeated async saves | Successful snapshots consume shared ownership once; failed/canceled saves retain pending events for retry. Explicit context buffers include EF context lease identity. | `OutboxInterceptorLifecycleTests`: repeated async saves, failure/cancellation, unrelated contexts, inherited async state, context reuse. |
| Overlapping PeriodicTimer waits stopped the worker | One periodic producer signals one coalescing notification channel. The worker waits once, drains backlog, and recovers missed signals by polling. | `OutboxWorkerRegressionTests`: repeated early wakeups, drain beyond one batch, post-commit registered-writer notification. |
| Payload included in B-tree index rejected random large messages | A narrow partial `(occurred_on_utc, id)` index excludes `content`. Fresh and upgrade migrations preserve pending rows and accept large payloads. | `OutboxStorageRegressionTests`: incompressible 8 KiB/128 KiB content, original-to-current migration, fresh migrations, explicit type IDs. |
| Static connection pool crossed data-source boundaries | Legacy queries borrow and return connections from the supplied data source per operation. New pools belong to a store/data source and clear retained reference parameters. | Two-database legacy regression plus store/writer/optional-adapter isolation tests. |

## Adopted contracts and performance work

- `IOutboxStore` and `IOutboxPublisher` separate persistence from transport. Public
  `OutboxMessageBatch.CopyFrom` supports application-defined stores with owned memory.
- Atomic CTE claim-and-read returns payloads under a unique fencing token. Readers
  are consumed and connections released before awaiting broker work.
- Batched completion and retries return actual affected counts. Lease renewal and
  `PublishBatchTimeout` bound publication; lost ownership cancels outstanding work.
- Dead-letter inspection and replay preserve original message identity/content.
  Claim, publish, retry, ownership-loss and duration metrics expose actual outcomes.
- Default EF and direct Npgsql registrations use the shared dispatcher. EF storage
  uses the connection from the configured context factory, preserving its provider
  settings instead of reconstructing a connection string.
- Producer units reject additions after commit/failure/disposal and wait for an
  outstanding commit before releasing resources. Commit signals are best effort
  after durability, so a failed notification does not invite retrying a committed write.
- V2 pools unprepared typed parameter holders, transfers parameters to connector-owned
  execution commands for prepared execution, and clears them before return. Tests
  caught cross-connector prepared-statement state reuse in the earlier candidate;
  that design was corrected before final verification.
- Optional typed UNNEST and binary COPY writers retain the original business
  transaction. Their throughput and allocation are measured separately; the
  compatibility writer remains the default.
- A source-pinned local `NpgsqlCommandPool.0.1.0-outbox.9979822.nupkg` is built by
  `scripts/Build-CommandPoolPackage.ps1`. The optional `CommandPoolOutboxStore` uses
  real prepared command pools, bounded retained connections, no ambiguous write
  replay, and callbacks that finish database reads before publication.
- `RabbitMqOutboxPublisher` sends stored bytes with exclusive channels, persistent
  messages, mandatory routing and broker confirmations. The normal MassTransit
  adapter preserves its envelope. The direct adapter requires compatible raw-byte
  consumers and caller-managed topology.

## Independent review follow-up

An independent whole-diff review found four additional material gaps. Each was
reproduced and repaired before the final suite:

1. Inbox DI could resolve a previously registered data source instead of the explicit
   argument. The factory now captures the supplied source. The two-database test
   checks both databases and caller ownership after provider disposal.
2. A slow claim transfer could consume its lease before the first renewal. Aged
   claims now renew and verify the complete owned count before any publish; fast
   claims keep the one-roundtrip path. A competing-reclaim test proves stale rows
   are not published by the delayed dispatcher.
3. Default EF registration still selected the legacy processor. It now uses the
   shared store/dispatcher, with a real EF registration and slow-publisher test
   proving renewal beyond the original lease.
4. External stores could not construct the public batch contract. The safe public
   copy factory now has a non-friend-assembly ownership regression.

The follow-up review found a fifth issue in the new direct publisher: a broker-closed
channel could be reused indefinitely. Exclusive lanes now recreate closed channels
through the caller-owned connection; failed recreation leaves a retryable empty lane.
A missing-exchange `404`, followed by declaring/binding the exchange and successfully
sending through the same publisher, was observed RED and then GREEN. All four
RabbitMQ tests passed, and the source-only review of that fix found no further
actionable material issue.

Final evidence consists of 180 producer samples, 140 broker/storage samples, 60
refreshed publisher samples, 27 fresh-process retained-memory observations, and 30
short-job buffer cases. All 36 producer correctness scenarios passed. The producer
writer/storage source hashes still match the measured source. Publisher source and
assembly hashes were refreshed separately after its channel recovery repair.

## Validation

Final main-solution run after channel recovery: **136 passed, zero failed, zero skipped**, Release .NET 10.
The optional actual-CommandPool project: **10 passed, zero failed, zero skipped**.
The real RabbitMQ cases cover concurrent 50 KiB bodies and persistent message
identity, mandatory no-route failure, pre-cancellation, repeated disposal and
caller-owned connection survival, plus recovery from a broker-closed channel. Store tests cover concurrent disjoint claims,
stale-owner writes, retries, terminal failure/replay and cancellation. The full suite
includes both original tests and new failure regressions.

The Release solution build with repository analyzers enabled succeeds with zero
errors and 714 warnings in this run. These include existing test/benchmark/sample
warnings and analyzer style recommendations on new code; this is not a clean-warning
claim. NuGet also reports high-severity advisories for the existing SSH.NET 2025.1.0
and sample application's Microsoft.OpenApi 2.3.0 dependencies. Those dependencies
were not upgraded as part of this outbox change.

Commands (PowerShell, repository root):

```powershell
dotnet test Princz.Outbox.sln -c Release --artifacts-path "$env:TEMP/outbox-root-artifacts" -p:RunAnalyzers=false
dotnet build Princz.Outbox.sln -c Release --artifacts-path "$env:TEMP/outbox-root-artifacts"
./scripts/Build-CommandPoolPackage.ps1
dotnet test integrations/Princz.Outbox.CommandPool/tests/Princz.Outbox.CommandPool.Tests.csproj `
  -c Release "-p:CommandPoolFeed=$PWD/artifacts/local-packages"
./benchmarks/Outbox.Comparisons/run-final-comparisons.ps1 -CommandPoolFeed "$PWD/artifacts/local-packages"
```

## Practical boundaries

At-least-once delivery permits duplicates after an ambiguous broker publish or
database commit. Session-aware inbox business writes can share the marker's
transaction; unrelated connections and external effects still need idempotency.
Parallel publication does not guarantee global completion order.

The compatibility repository classes and manual legacy processor constructor remain
available; the shared dispatcher guarantees describe normal DI registrations and
explicit dispatcher use. Existing custom inbox implementations must supply the new
transactional processing method. Large pending-index replacement is an operational
migration whose normal EF DDL can take locks; plan deployment for the actual table.

ArrayPool payload ownership extends through async publish completion. Stackalloc and
local inline arrays are synchronous experiments, not replacements for that lifetime.
NativeMemory experiments use the platform allocator, not mimalloc; the user's PQC
mimalloc measurements are separate supplied evidence. No production native allocator
or universal zero-allocation claim is introduced.

The implementation and evidence are prepared for the feature branch
`codex/feature-outbox-reliability-performance`; see the [agent review handoff](2026-10-31-agent-review-handoff.md)
for the base commit, review scope and reproduction steps. No package publication,
merge or deployment is included.

During later branch/push preparation on 2026-10-31, a fresh Release build again
succeeded (zero errors, 714 warnings). Fresh container-test attempts were blocked by
Docker startup failure; the earlier 136 + 10 passing results above remain the last
completed passing runs. See the handoff's pre-push verification section for the exact
environment failure and reproduction commands.
