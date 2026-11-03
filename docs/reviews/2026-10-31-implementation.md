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

## Follow-up on 2026-11-02

The Docker gap above is closed: on an environment with a working engine, unchanged branch
head `b776e4d` passed all **136** main tests. An independent read of the dispatch path then
found the defects below. Each new test was observed failing first.

| Defect | Trigger and impact | Resulting behavior |
| --- | --- | --- |
| Deadline charged messages never attempted | By calculation, publishes slower than about 1.2 s each exhaust the default 30 s deadline for a batch of 100 at parallelism 4. Unattempted rows spent retries and could dead-letter without being sent. | Only attempts in flight at the deadline spend a retry. The rest are released through the new optional `IOutboxStore.ReleaseAsync`. |
| Host stop discarded finished work | Each stop lost acknowledgements for published rows, which were sent again, and left unpublished rows leased for up to the full lease. | Outcomes are written with a 5 s grace after stop and unfinished rows are released. The dispatch still ends canceled. |
| One failed renewal aborted the batch | A single database blip canceled publishing and discarded acknowledgements. | One miss is tolerated; a second consecutive miss abandons without spending retries. |
| Lost ownership discarded acknowledgements | A renewal count below the batch size threw before recording outcomes. | Publishing stops, fenced outcome writes still run, and the loss appears in `LostClaims`. |
| Unstorable error text | A NUL, or a surrogate pair split at 4000 characters, made the retry write throw. The retry count never advanced, so the message was republished indefinitely and never dead-lettered. | `OutboxErrorText.ForStorage` sanitizes text on the store and both legacy repository paths. |

Migration `RetentionIndexes` adds `IX_outbox_messages_processed`, `IX_outbox_messages_dead_letters`
and `IX_inbox_messages_processed`. Observed once each on PostgreSQL 15.1 in Docker (4 cores),
1M outbox rows with 512 B payloads and 1M inbox rows, 5,000 expired rows at the physical end:

| Statement | Without index | With index |
| --- | --- | --- |
| First outbox retention delete of a cycle | 747 ms | 19 ms |
| Later outbox delete in the same cycle | 46 ms | 10 ms |
| Dead-letter delete, no matching rows | 458 ms | 0.7 ms |
| First inbox retention delete of a cycle | 236 ms | 5 ms |

Later deletes are cheap without an index because PostgreSQL synchronized scans resume near
the previous position, so the saving is roughly one full-table scan per table per cleanup
cycle, not a quadratic drain. Three bulk-write repetitions showed medians of 703 vs 599 ms for
20,000 inbox inserts (with vs without), and 635 vs 539 ms and 698 vs 778 ms for outbox inserts
and completions. Spread between repetitions was as large as those differences, so write overhead
is unresolved rather than shown to be zero. Each index took about 0.5 s per million rows
to build with a plain `CREATE INDEX`, which blocks writes. Plan this for large tables;
bring-your-own contexts need an equivalent application migration.

Checked and not changed: `UPDATE ... WHERE id IN (SELECT ... LIMIT n FOR UPDATE SKIP LOCKED)`
claimed exactly the limit in default and forced nested-loop plans on this version, so the claim
query stays as it was.

Not re-measured: the comparison benchmarks. Their source hashes predate these dispatcher and
store changes. The adapter's one-line `ReleaseAsync` delegation has no adapter-level test.

Validation after these changes (SDK 11.0.100-rc.3 building `net10.0`, Release): **145 main tests**
and **10 optional adapter tests** passed with zero failures or skips. The dispatcher contract tests
passed in 8 further consecutive runs. The analyzer-enabled build has zero errors and 757 warnings,
up from 715 at `b776e4d` on the same SDK; this is not a clean-warning claim.

### Broker outages

Before this change a broker outage could dead-letter messages: with default intervals the fifth
failure lands about 13 minutes after the first attempt. Against a real stopped RabbitMQ, MassTransit
8.5.7 throws nothing and hangs until its token cancels, while the direct publisher fails at once with
`AlreadyClosedException` on a closed connection.

A batch is now an outage when nothing in it succeeded and its failures are publish-deadline expiries
or `OutboxPublisherUnavailableException`. Those rows are released with no retry spent, and the worker
pauses 1, 2, 4, 8, 16 then 30 seconds between attempts. Other exceptions still spend a retry even during
an outage, and a success in the batch makes timeouts count against their messages.

One-off check against real RabbitMQ on a fixed port, with 5 messages per publisher: three dispatches
while stopped each reported an outage and released all 5. After restart, direct delivered in 0.5 s and
MassTransit in 0.8 s, with zero retries spent and nothing dead-lettered. This check is not in the suite;
`StoppedBroker_BothPublishersReportAnOutageAndSpendNoRetries` covers the stopped phase. The worker pause
and resume is tested with a scripted publisher.

Limits: if as many messages as publish lanes each hang individually while the broker is healthy, that
also looks like an outage and stalls dispatch; there is no outage time limit. `RetryIntervals` semantics
are unchanged: the fifth failure dead-letters and the 30-minute interval stays unused. Custom publishers
must throw `OutboxPublisherUnavailableException` or time out to be recognized. Each attempt during an
outage claims and releases a full batch, at most about one attempt every 30 s plus the publish deadline.

Validation with outage handling (same SDK, Release): **151 main tests** and **10 optional adapter tests**
passed with zero failures or skips. The analyzer-enabled build has zero errors and 776 warnings.

## 2026-11-03: shared channels and retry isolation

`RabbitMqOutboxPublisher` now shares `ChannelCount` channels between concurrent publishes on
RabbitMQ.Client 7.2.2, which fixes a cancellation bug in 7.2.0 that shared channels would hit
(rabbitmq-dotnet-client#1900). `OutboxProcessorMaxParalleism` alone sets how many publishes are in flight.
The default stays at 4 until it can be measured on production-like hardware.

A channel close fails everything in flight on it, so the publisher throws
`OutboxPublishInterruptedException` and the dispatcher republishes those rows one at a time after the
parallel pass. Only a failure while alone spends a retry, so a poison row still reaches the dead letters
without charging its neighbours. Republishing can produce duplicates, which at-least-once delivery allows.
Reply 404 or 403 is an outage, because the exchange is fixed per publisher: rows are released and dispatch
pauses, even after earlier confirms in the batch. A misconfigured exchange therefore stalls dispatch instead
of dead-lettering, so alert on `PublisherOutages`.

Closed channels are aborted rather than disposed. Disposing a closed autorecovering channel leaves it in the
connection's recovery list until that connection recovers or is disposed.

Limits: the official .NET guide still advises against sharing a channel between publishes, although the
client's own `ConcurrentPublishSingleChannel` test covers it. MassTransit publishes are not isolated this way.
A connection close in a batch with a success still charges the unconfirmed rows one retry, as documented above.

Real dispatcher drain on RabbitMQ.Client 7.2.2, one 4-core Docker host shared by client, broker and database,
5,000 rows of 512 B, 3 rounds, msg/s median (range). "Lanes" is the old one-publish-per-channel design, rebuilt
in the harness. Run before the failure-path review fixes, which do not touch the publish path:

| Publisher | Batch | Parallelism | Classic | Quorum |
|---|---|---|---|---|
| Lanes, 4 channels | 100 | 4 | 260 (134-273) | 103 (99-108) |
| Shared, 4 channels | 100 | 4 | 207 (146-315) | 89 (83-94) |
| Lanes, 64 channels | 100 | 64 | 784 (755-1,293) | 511 (464-669) |
| Shared, 4 channels | 100 | 64 | 1,113 (1,038-1,153) | 362 (327-772) |
| Shared, 4 channels | 1000 | 64 | 1,980 (1,675-3,221) | 739 (635-918) |

Shared channels match 64 lanes within noise while using 4 channels instead of 64. The large quorum advantage
seen in the earlier publish-only test (1,736 against 380 msg/s) did not appear in this drain. At the default
parallelism of 4 nothing changes.

