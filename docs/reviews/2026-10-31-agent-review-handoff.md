# Agent review handoff: Outbox reliability and performance

> **Historical.** A dated snapshot; paths, commits and results are stale. Current state: [README](../../README.md) and [release notes](../performance/release-notes.md).

Prepared on 2026-10-31 for an independent agent reviewing the feature branch.

## Review target

- Repository: [tamasprincz97-dot/Outbox](https://github.com/tamasprincz97-dot/Outbox)
- Feature branch: `feature-outbox-reliability-performance`
- Base: `main` at `b910f6a764ed15735e34548843e6abf99a020807`
- Review the complete feature diff against that base. The branch commit contains
  production changes, regressions, migrations, comparison harnesses, raw evidence,
  implementation notes and this handoff.
- User scope: repair five defects, adopt useful outbox contracts, compare actual
  libraries, evaluate the user's CommandPool NuGet, direct RabbitMQ publishing and
  alternative payload buffers. Universal fastest/lowest-memory status is a target,
  not an achieved guarantee.
- No PR, merge, package publication or deployment is part of this handoff.

```powershell
git fetch origin
git switch --track origin/feature-outbox-reliability-performance
git diff --stat b910f6a764ed15735e34548843e6abf99a020807...HEAD
git diff b910f6a764ed15735e34548843e6abf99a020807...HEAD -- Princz.Outbox Princz.Outbox.Test integrations
```

If the branch already exists locally, switch to it instead of creating it again.
Prefer source review before rerunning expensive comparisons.

## Read first

1. [Implementation and validation record](2026-10-31-implementation.md)
2. [Comparison methodology, source provenance and conclusions](2026-10-31-library-comparison.md)
3. [Generated result tables](2026-10-31-library-comparison-results.md)
4. [Original review of the base commit](2026-10-31-outbox-review.md), which is historical
5. [Implementation plan](../superpowers/plans/2026-10-31-reliability-performance.md)
6. [Machine-readable validation record](2026-10-31-validation.json)

## Changes to review

| Area | Resulting contract | Main source / regressions |
| --- | --- | --- |
| Inbox transactions | Marker insert remains uncommitted through the handler. Failure/disposal rolls it back; successful enlisted business writes and marker commit together. Redis is optional and caches completed work only. | [InboxConsumer](../../Princz.Outbox/Inbox/InboxConsumer.cs), [session](../../Princz.Outbox/Inbox/Repository/IInboxProcessingSession.cs), EF/Npgsql repositories, [InboxProcessingTests](../../Princz.Outbox.Test/TestCases/InboxProcessingTests.cs) |
| Pending events | Context-bound buffers plus compatible ambient snapshots; successful ownership is consumed once across async context restoration, while failure/cancellation remains retryable. | [Interceptor](../../Princz.Outbox/EFCore/OutboxSaveChangesInterceptor.cs), [lifecycle tests](../../Princz.Outbox.Test/TestCases/OutboxInterceptorLifecycleTests.cs) |
| Worker scheduling | One notification channel receives polling and post-commit signals. Worker drains acquired backlog and has one outstanding wait. | [Worker](../../Princz.Outbox/Outbox/BackgroundService/OutboxBackgroundService.cs), notifier, [worker regressions](../../Princz.Outbox.Test/TestCases/OutboxWorkerRegressionTests.cs) |
| Schema and isolation | Narrow payload-free pending index; real fresh/upgrade migration tests; legacy queries borrow from the supplied data source instead of a global connection queue. | [Migration](../../Princz.Outbox/Migrations/20261031040721_ReliabilityAndPendingIndex.cs), [deployment SQL](../../Princz.Outbox/outbox.sql), [OutboxDbMethods](../../Princz.Outbox/Outbox/Database/OutboxDbMethods.cs), [storage regressions](../../Princz.Outbox.Test/TestCases/OutboxStorageRegressionTests.cs) |
| Store and dispatcher | Atomic claim/read, per-acquisition token, aged-claim ownership check, renewal/deadline, batched actual-count completion/retry, dead-letter/replay. Payload ownership survives all async publishers. | [IOutboxStore](../../Princz.Outbox/Outbox/Storage/IOutboxStore.cs), [Npgsql store](../../Princz.Outbox/Outbox/Storage/NpgsqlOutboxStore.cs), [batch](../../Princz.Outbox/Outbox/Storage/OutboxMessageBatch.cs), [dispatcher](../../Princz.Outbox/Outbox/BackgroundService/OutboxDispatcher.cs), store/dispatcher contract tests |
| Writer lifetimes | No additions after commit/failure/disposal; disposal waits for commit. Typed parameter holders clear references and do not carry connector-specific prepared state across connections. UNNEST/COPY are opt-in. | [Npgsql writers](../../Princz.Outbox/Outbox/UnitOfWork/Npgsql), EF writers, [writer tests](../../Princz.Outbox.Test/TestCases/OutboxWriterPerformanceContractTests.cs) |
| Optional CommandPool | Real pinned package, four bounded prepared command pools for short dispatch operations; no reader or business transaction spans broker publication. | [Integration README](../../integrations/Princz.Outbox.CommandPool/README.md), adapter and external-assembly ownership tests |
| Direct RabbitMQ | Exclusive lanes, persistent messages, mandatory routing, tracked confirms and closed-channel recreation. Caller owns connection/topology. Stored bytes must match consumer contract. | [Publisher](../../Princz.Outbox/Outbox/BackgroundService/RabbitMqOutboxPublisher.cs), [four real RabbitMQ tests](../../Princz.Outbox.Test/TestCases/RabbitMqOutboxPublisherTests.cs) |

## Highest-value review questions

1. Can a duplicate be acknowledged while the original inbox handler's marker is still
   uncommitted? Can marker and enlisted business writes diverge on failure/cancellation?
2. Do repeated saves, child execution contexts, failed saves and EF pooled context
   leases preserve pending-event ownership without retaining consumed payloads?
3. Does every normal EF/direct-Npgsql registration use the renewing dispatcher and the
   explicitly configured data source? Compatibility constructors remain available;
   do not infer their behavior from the normal DI path.
4. Can a stale acquisition publish before proving ownership, or update a later owner's
   rows? Does renewal stop before pooled memory is released? Distinguish unavoidable
   at-least-once ambiguity from an implementation ownership defect.
5. Are commands, parameters, payloads, readers, transactions and connections returned
   exactly once, including partial initialization and failed/canceled operations?
6. Can a prepared statement object from one connector leak to another? V2 intentionally
   pools parameter holders and creates connector-owned execution commands.
7. Do RabbitMQ cancellation, channel recreation and disposal preserve exclusive access
   and payload lifetime? Failed recreation must leave a usable lane for a later retry.
8. Do migrations preserve existing rows/type IDs and support large incompressible
   payloads? Bring-your-own contexts need their equivalent application migration.

## Findings already reproduced and fixed

The five original defects were the inbox crash window, duplicated async pending
events, overlapping timer waits, payload-bearing B-tree index and cross-data-source
legacy connection pool.

Independent review additionally found and drove regressions for:

- Explicit inbox data source ignored by DI when a different one was registered first.
- Slow claim transfer exhausting a lease before publication began.
- Normal EF registration still selecting the legacy processor.
- External stores unable to construct the public batch contract.
- Broker-closed RabbitMQ channels returned to the pool indefinitely. A missing
  exchange caused `404`; declaring/binding it then retrying through the same publisher
  failed with `AlreadyClosedException`. The regression now passes after lane recreation.

The final source-only follow-up found no further actionable material issue in that
channel-recovery fix. Another review should assess the complete diff independently.

## Validation and reproduction

Prerequisites: .NET 10 SDK and Docker Desktop running Linux containers. Tests use
Testcontainers PostgreSQL/Redis/RabbitMQ; do not point them at an application database.
The default solution does not depend on the private CommandPool package.

```powershell
dotnet test Princz.Outbox.sln -c Release --artifacts-path "$env:TEMP/outbox-review-tests" -p:RunAnalyzers=false
dotnet build Princz.Outbox.sln -c Release --artifacts-path "$env:TEMP/outbox-review-tests"
```

Earlier verified result: **136 main tests passed**, zero failures/skips; Release build has
zero errors. Analyzers are enabled for the build. Warnings remain, including style
recommendations on new code and existing dependency advisories for SSH.NET 2025.1.0
and the sample application's Microsoft.OpenApi 2.3.0. This is not a warning-free claim.

For the optional adapter, obtain an authenticated checkout of the private CommandPool
repository, then run:

```powershell
./scripts/Build-CommandPoolPackage.ps1 -CommandPoolCheckout 'C:/path/to/CommandPool'
dotnet test integrations/Princz.Outbox.CommandPool/tests/Princz.Outbox.CommandPool.Tests.csproj `
  -c Release --artifacts-path "$env:TEMP/outbox-review-commandpool" `
  -p:RunAnalyzers=false "-p:CommandPoolFeed=$PWD/artifacts/local-packages"
```

Earlier verified result: **10 optional adapter tests passed**, zero failures/skips. The
bootstrap pins source `9979822ccca00f96dbf79918b2f375252cea71d7`, producing local
`NpgsqlCommandPool.0.1.0-outbox.9979822.nupkg`. It does not switch or edit that source
checkout. Package binaries and build output are ignored, not included in the branch.
No global NuGet source is changed. CommandPool's current API cannot attach its fixed
prepared connections to an existing caller-owned business transaction.

> Superseded on 2026-11-02: fresh container runs passed. See the follow-up in the
> [implementation record](2026-10-31-implementation.md).

### Pre-push verification later on 2026-10-31

The fresh Release build succeeded with zero errors and 714 warnings. A fresh test
attempt encountered an unavailable Docker engine. Both application launch and
`docker desktop start --timeout 45` failed to make it available. Docker's backend
reported an inference-manager listener error at its `run/dockerInference` socket
(the file could not be accessed; listener path syntax error), before engine startup.

The optional suite reported nine container-fixture failures and one passing
non-container ownership test. The main rerun also hit Docker initialization failures;
its stalled test host was stopped. These are **not fresh passing test runs**. The
136 + 10 passing results above are the earlier verified runs of the unchanged
production/test source. Restore Docker and rerun the commands above during review.
No benchmark rerun or production source change was made during this push preparation.

## Performance evidence and limits

- Actual pinned packages: MassTransit 8.5.7, Wolverine 6.59.1, SlimMessageBus 3.5.0,
  EricksonLopez.Outbox 3.0.0. Newer MT/Wolverine versions were not measured.
- Saved evidence: 180 producer samples, 140 broker/storage samples, 60 publisher
  samples, 27 fresh-process retained-memory diagnostics and 30 short-job buffer cases.
- Allocation is managed bytes per operation, not retained heap or native/server
  memory. Warm heap includes different initialization, EF migration and shared caches.
- The CommandPool/UNNEST candidates substantially reduce allocation; Wolverine is
  faster in the 512 B batch-100 producer cell. Princz does not demonstrate lower
  retained heap than all libraries. Do not claim a universal winner or zero allocation.
- The broker/storage lane uses real storage APIs and a common sequential confirmed
  MT publisher for manual adapters; MT runs its native bus-outbox delivery. This is
  not a native-dispatcher/transport ranking of all frameworks.
- Direct RabbitMQ measurements include a simple raw JSON receiver; MT measurements
  include its normal envelope and consumer pipeline. Both wait for confirms and
  consumer arrival. Different wire contracts explain part of the result.
- Producer/broker evidence pins the earlier verified writer/storage build. The
  publisher lane was refreshed after channel-recovery repair and has separate hashes.
- `results/broker-confirmed` is explicitly **invalidated** and excluded from results.
  Earlier tuning directories predate final V2 preparation fixes; use `producer-final`,
  `broker-final` and `publishers-final` for final observations.
- Buffer experiments measure obtain/fill/release, not real signature copying or
  async publication. NativeMemory uses the platform allocator, not mimalloc. No
  production native allocator or large stack payload buffer was introduced.
- Absolute paths/machine details in raw manifests identify the measurement machine.
  Git checkout line-ending conversion can change byte hashes without changing source
  semantics. Run comparisons sequentially without tests/builds beside them.

See the [comparison harness README](../../benchmarks/Outbox.Comparisons/README.md)
for disposable containers and commands, and the [buffer README](../../benchmarks/Outbox.Buffers/README.md)
for the memory-only experiment. There is no need to rerun performance tests to begin
a correctness review.

## Compatibility and release boundaries

Delivery remains at least once. External side effects need idempotency. Parallel
publication does not establish global completion order. Redis cache retention behavior
is unchanged; the database-only inbox path avoids that dependency.

The compatibility writer remains the default. Prepared V2 can be constructed directly;
provider flags select compatibility, UNNEST or COPY. New transactional inbox behavior
requires custom repositories to implement `BeginProcessingAsync`; unsupported ones
fail explicitly. Review API compatibility/versioning before a package release.

The normal EF migration replacing the pending index can take locks on a large table.
Deployment scheduling, package publishing and a package version bump are separate
release work. The main package version remains `1.1.2` on this feature branch.

## Suggested instruction for the next agent

> Review `feature-outbox-reliability-performance` against
> `b910f6a764ed15735e34548843e6abf99a020807`. Read this handoff first. Prioritize
> transaction correctness, lease fencing, async buffer ownership, resource cleanup,
> DI data-source boundaries, migrations and RabbitMQ channel recovery. Report only
> actionable findings with severity, file/line, a concrete trigger and impact. Verify
> hypotheses against implementation/tests. Treat benchmark limitations and historical
> invalidated data as documented boundaries, not proof of current correctness or a
> universal performance claim. Start read-only; do not merge, publish or modify source
> unless separately instructed.
