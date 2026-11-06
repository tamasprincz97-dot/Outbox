# Implementation handoff: remove persisted claims from outbox dispatch

Status: **design only; no implementation in this document's change.**

Repository: `tamasprincz97-dot/Outbox`. Work on the branch of open PR #4, currently `codex/performance-options`. Implementation baseline: `66d16f74349006c22497c332ec9f826e3ac9cdec`.

## Objective and completion boundary

Replace persisted message claims/leases with PostgreSQL transaction-owned row locks. The normal production path must be:

```text
BEGIN READ COMMITTED
SELECT eligible rows ... FOR UPDATE SKIP LOCKED
close reader; keep the original connection and transaction
publish with existing bounded concurrency and broker confirmations
save confirmed successes and actual message failures
COMMIT
return durable outcome counts; dispose payload buffers and connection
```

Multiple workers and overlapping batches must own disjoint rows through separate transactions. Unfinished rows become available when their transaction ends. There must be no claim-token generation, claim UPDATE, lease-expiry ownership, renewal loop or explicit claim-release write in the default flow.

This is a simplification of production ownership, **not another opt-in store or another benchmark-only experiment**. Prefer one production ownership model. Do not finish by leaving the lease-based dispatcher as the default, by changing only method names, or by selecting the single-active-dispatcher advisory-lock mode.

Keep durable business/outbox saves, existing retry/dead-letter behavior, confirmed persistent mandatory RabbitMQ delivery, pooled payload ownership and at-least-once recovery. Exactly-once broker delivery is not promised.

## Current state to replace

| Area | Current behavior / relevant source |
| --- | --- |
| Default registration | Both `AddNpgsqlOutboxServices` overloads default `singleDispatcher=false`, selecting [NpgsqlOutboxStore](../../Princz.Outbox/Outbox/Storage/NpgsqlOutboxStore.cs). [Registration](../../Princz.Outbox/Outbox/BackgroundService/ServiceCollectionExtensions.cs) also wires the EF-backed dispatcher. |
| Storage contract | [IOutboxStore](../../Princz.Outbox/Outbox/Storage/IOutboxStore.cs) exposes `ClaimAsync`, token-fenced outcomes, `RenewAsync`, `ReleaseAsync` and `OutboxLeasedMessage`. |
| Dispatcher | [OutboxDispatcher](../../Princz.Outbox/Outbox/BackgroundService/OutboxDispatcher.cs) generates tokens, checks aged claims, creates renewal/cancellation state and writes outcomes through separate store calls. |
| Overlap | [OutboxPipeline](../../Princz.Outbox/Outbox/BackgroundService/OutboxPipeline.cs) creates one scope per cycle, directly constructs the dispatcher and shares a total publishing gate. Updating DI alone will miss this construction path. |
| Existing claim-free option | [NpgsqlSingleDispatcherOutboxStore](../../Princz.Outbox/Outbox/Storage/NpgsqlSingleDispatcherOutboxStore.cs) uses a session advisory lock and plain SELECT. It permits one active dispatcher per database; it is not the requested multi-worker row-lock design. |
| Starting prototype | [RowLockOutboxStore](../../benchmarks/Outbox.Tuning/RowLockOutboxStore.cs), [RowLockChecks](../../benchmarks/Outbox.Tuning/RowLockChecks.cs). Ownership is transaction-based, but this is a single-use benchmark adapter with provisional dispatcher acknowledgements and an external `CommitAsync`. Do not copy those public semantics into production. |
| Lease-dependent acceleration | `OutboxWriterMode.PublishAfterCommit`, [OutboxCommittedBatchQueue](../../Princz.Outbox/Outbox/BackgroundService/OutboxCommittedBatchQueue.cs) and Npgsql producer code insert leased rows and retain committed bytes locally. They must not silently keep writing claims after the dispatcher changes. |

The [previous row-lock evaluation](simplification-results-2026-11-04.md) found mixed performance and did not promote the prototype. The [2026-11-05 streaming experiment](rabbitmq-codecs-streaming-2026-11-05.md) still used persisted ID claims. Its streaming results are not measurements of this proposed production flow.

## Ownership API

Make the transaction lifetime explicit through an owned batch/session returned by reading. A minimal proposed contract is below; names may follow repository conventions, but keep these ownership and commit semantics:

```csharp
public interface IOutboxStore
{
    ValueTask<IOutboxReadBatch> ReadBatchAsync(int batchSize, CancellationToken ct = default);
    // Preserve dead-letter listing and replay as administration operations.
}

public interface IOutboxReadBatch : IAsyncDisposable
{
    IReadOnlyList<OutboxStoredMessage> Messages { get; }

    ValueTask<OutboxSavedOutcomes> SaveAsync(
        ReadOnlyMemory<Guid> confirmed,
        ReadOnlyMemory<OutboxRetry> failures,
        TimeSpan[] retryIntervals,
        CancellationToken ct = default);
}

// Payload memory belongs to the read batch until it is asynchronously disposed.
public readonly record struct OutboxStoredMessage(
    Guid Id, int TypeId, ReadOnlyMemory<byte> Content, int RetryCount);
public readonly record struct OutboxSavedOutcomes(int Completed, int Retried, int Released);
```

The owner retains the exact connection, transaction, acquired-row membership and pooled payloads. `SaveAsync` validates disjoint, uniquely owned IDs, applies outcomes and commits. Its result is durable only after successful commit. Rows absent from both outcome groups are unfinished and remain unchanged; their locks are released by transaction end. No separate release command is needed.

Disposal without a known successful finish rolls back and returns resources. An empty read ends its transaction and returns its connection promptly. Define behavior for double finish/disposal and accessing disposed payloads. Do not allocate one owner object per message; one owner per batch is sufficient. Reuse existing typed parameters and owned pooled buffers where practical, and measure allocations before adding pools.

Remove claim/lease APIs from the production dispatch contract and naming, including lease-specific result/telemetry fields. Retain old public forwarding names only where their semantics are honest and compatibility requires them; obsolete compatibility surface must not preserve a second persisted-claim execution engine. Document intentional public API changes for the appropriate preview/major release rather than pretending old token-fencing behavior is unchanged.

## PostgreSQL read and transaction lifecycle

Use `READ COMMITTED`, a batch-local transaction and a parameterized query equivalent to:

```sql
SELECT id, type_id, retry_count, octet_length(content), content
FROM outbox.outbox_messages
WHERE processed_on_utc IS NULL
  AND failed_permanently_on_utc IS NULL
  AND (next_retry_at IS NULL OR next_retry_at <= clock_timestamp())
ORDER BY occurred_on_utc, id
LIMIT $1
FOR UPDATE SKIP LOCKED;
```

During the schema transition, also exclude unexpired legacy leases if those rows can still exist. New reads never assign `locked_by` or `leased_until`. Read small metadata before the payload, keep asynchronous sequential reads and cancellation, and reuse the existing payload ownership machinery in [OutboxMessageBatch](../../Princz.Outbox/Outbox/Storage/OutboxMessageBatch.cs). Adapt reader ordinals carefully; the current reader expects retry count after content.

Close the result reader before outcome SQL, while retaining its connection and transaction during broker I/O. Committing or disposing the transaction immediately after SELECT would release ownership before publication and is incorrect. Never replace a broken owning connection and continue completing its old batch.

Bound the entire batch lifetime, including connection acquisition, BEGIN/payload reading, publishing/gate waits and outcome cleanup. The existing publication timeout starts after acquisition, so it does not bound transaction age on its own. Start an explicit batch deadline before opening/BEGIN, or use bounded phase budgets whose total is finite, preserving the bounded shutdown outcome grace. Account for PostgreSQL `idle_in_transaction_session_timeout` and connection-pool capacity. One active batch retains one connector; `ConcurrentBatches` and the publisher gate must remain bounded. Give EF-created dispatch contexts the same batch-owned transaction semantics without enlisting application business DbContexts or reusing a context concurrently.

`SKIP LOCKED` skips conflicting row locks, not every possible lock: table-level locks can still block, so query cancellation remains necessary. A PostgreSQL row lock can dirty tuple headers and generate WAL. Removing the claim UPDATE does not establish zero database writes or zero WAL.

## Saving outcomes and knowing commit succeeded

Preserve current classification of confirmed messages, message-specific failures, deferred work, outages and interrupted channels. Only confirmed messages become processed. Preserve error truncation, retry delays, retry exhaustion and dead-letter timestamps. An outage does not consume retries merely because messages were waiting or interrupted.

Save successes and failures in the **same owning transaction**, then finish it. Validate acquired membership and duplicate/overlapping outcome IDs before sending SQL. Check expected affected counts. Database or deferred constraint failure must not produce successful acknowledgement/retry counts.

Prefer a checked outcome batch and COMMIT in one round trip when its correctness is demonstrated. A candidate server-side count guard is:

```sql
WITH updated AS (
    UPDATE outbox.outbox_messages
    SET processed_on_utc = clock_timestamp()
    WHERE id = ANY($1) AND processed_on_utc IS NULL
    RETURNING id
)
SELECT count(*) AS affected,
       1 / CASE WHEN count(*) = $2 THEN 1 ELSE 0 END AS checked
FROM updated;
```

Here `$2` is the validated expected row count. A mismatch raises a statement error inside the transaction. Division is outside the aggregate-dependent CASE; avoid an always-constant `ELSE 1 / 0` expression that PostgreSQL can evaluate during planning. Apply equivalent checking to retry updates. This is a design candidate, not SQL validated by this documentation-only change: integration-test both branches and the exact Npgsql result-consumption behavior before adopting it.

The guard is a SELECT result: `NpgsqlBatchCommand.RecordsAffected`/the `ExecuteNonQuery` return value is not its underlying UPDATE count. Either consume the `affected` result column, or return the prevalidated expected counts only after the server-side guards and commit have both succeeded and all results have been drained. Do not reuse the prototype's post-COMMIT `RecordsAffected` comparison with this query shape.

The final batch must also reject an already-aborted, release-only transaction: PostgreSQL can interpret COMMIT in an aborted transaction as ROLLBACK. The existing prototype places `SELECT 1` before COMMIT to expose that state. Verify deferred commit failures and manual COMMIT bookkeeping with the chosen Npgsql API. Drain the command/result through known successful commit before returning durable counts.

Do not validate affected counts only after COMMIT and claim that a mismatch rolled back. If the single-round-trip form cannot enforce the required checks, initially validate outcomes and commit separately; record the extra round trip and optimize after correctness. Do not auto-replay an ambiguous finish on a new connection. A commit may have succeeded even if the client lost its response; recovery uses durable row state and may deliver again.

## Dispatcher, modes and schema changes

1. Move batch acquisition, publication, outcome finish and disposal under one explicit owned lifetime in `OutboxDispatcher`. Await all in-flight publishers before returning payload memory. Return durable dispatch results only after `SaveAsync` succeeds. Keep publication counts separate from database completion counts.
2. Remove token creation, aged-lease validation, periodic renewals, renewal timers/CTS instances and lease-release writes from that flow. Simplify cancellation without weakening the bounded attempt to save known broker successes during shutdown. On unfinishable error, roll back and release ownership.
3. Wire this path by default for both Npgsql and EF registration, and update `OutboxPipeline`'s manual dispatcher construction. Each overlapping scope owns a separate transaction. Remove the prototype's `ConcurrentBatches == 1` restriction. Do not add a singleton gate that serializes all database workers or raise total broker concurrency accidentally.
4. Remove the lease-based production dispatcher/store branches. The advisory-lock mode already avoids persisted claims, so retaining or retiring `singleDispatcher` is a separate compatibility decision, not a requirement to finish the row-lock default. Prefer retirement if it materially simplifies ownership, with explicit migration/release notes; if retained, preserve its global-single-worker semantics and keep its restrictions out of the new multi-worker row-lock path. Do not select it as a substitute for implementing that default.
5. Retire the current lease-dependent `PublishAfterCommit` mode/queue from production. If the enum/configuration must temporarily remain recognizable, reject that mode clearly at registration. Keep Compatibility/Prepared/Array/COPY durable producer modes and normal notifier wakeups. Do not replace the queue with a new cache or direct publish-before-commit shortcut in this change.
6. Remove lease-only option validation, logging and metrics from active dispatch. Introduce/readjust read, publish, outcome/commit, rollback and transaction-duration measurements. Account for `LostClaims` and `MessagesClaimed` public compatibility explicitly.
7. Preserve retention, dead-letter administration/replay, serializer choices and publisher behavior. The pooled MessagePack/LZ4 work is independent and should remain intact.
8. Inventory `IOutboxStore` implementations and all direct construction sites, including the optional CommandPool adapter. Adapt only where the actual API can retain the original transaction/connection; otherwise mark that dispatch integration unsupported for the new contract. Do not recreate claims to keep an incompatible optional adapter working. Keep frozen leased implementations only in isolated benchmark baselines if needed.

Coordinate deployment so old claiming/advisory-lock workers are stopped before enabling the new default. Do not promise arbitrary mixed-version ownership safety. Initially retain historical migration files and legacy columns for data compatibility; stop all new lease writes and handle existing leased rows deliberately. Drop obsolete mapped fields/columns in a subsequent migration once old executables can no longer run. No destructive schema cleanup is required to prove the new dispatch design.

## Incremental reading and performance scope

First make the default owned-batch row-lock path correct. Then benchmark incremental reading on **that ownership model**, with identical SQL, transaction lifetime, publication concurrency and durability. Do not repeat the recent thin-ID-claim plus second-SELECT design and label it claim-free.

If testing `IAsyncEnumerable`, define when yielded pooled memory becomes invalid, await publication before reusing its buffer, and handle cancellation/early disposal. An open reader prevents issuing outcome commands on the same connection until it is closed; account for reader draining/disposal before outcome commit. Row locks and a connection stay live across backpressure. Compare against the same row-lock query fully materialized, as well as a smaller-batch/overlap control using the existing API.

Reuse the [Tuning harness](../../benchmarks/Outbox.Tuning/README.md) and [reader benchmark](../../benchmarks/Outbox.StreamingComparison/README.md) where appropriate. Preserve historical raw results and source/binary hashes; isolate old-contract baselines so changing the production interface does not silently change their meaning.

## Required correctness checks

- Real PostgreSQL: two independent transactions read disjoint eligible rows concurrently; locked rows are skipped without waiting for ordinary row contention. Ordering and limits remain correct; processed rows, future retries and dead letters are excluded.
- While a publisher is blocked, inspect the database: no claim fields were written, another worker skips the still-locked rows, and locks remain owned regardless of the former lease duration.
- Successful finish commits only broker-confirmed IDs. Successes and retry/dead-letter outcomes persist together. Unpublished work is immediately readable after transaction end without a release UPDATE or expiry wait.
- Read failure, early disposal, pre-cancel, cancellation during acquisition/publication and blocked table-lock cancellation return buffers and leave the pool reusable. Empty reads do not retain transactions/connectors.
- Confirmed publish followed by rollback/process loss leaves the row available for redelivery. Confirmed publish followed by a successful commit does not. Consumers still require idempotency.
- Terminate the owning PostgreSQL backend during publication and during finish. The old owner cannot complete through a replacement session. Rollback/disconnect releases locks when PostgreSQL ends the transaction/session; client timeout alone does not promise instantaneous server cleanup. Already in-flight broker sends can still duplicate after ownership is lost.
- Inject ordinary SQL failures, deferred commit failures, suppressed/missing outcome updates, duplicate/unowned IDs, and an already-aborted release-only transaction. No durable acknowledgement is returned for a failed finish. Count-guard mismatch rolls back before commit.
- Exercise shutdown after some successes, publisher outages, mandatory returns/nacks, channel recovery and poison-message isolation. Preserve retry budgets and bounded publishing rather than deleting their assertions with the lease tests.
- Exercise concurrent pipeline batches and multiple instances; verify one transaction per batch, total publishing bounds, bounded transaction age and expected pool pressure. Test both Npgsql and EF registration.
- Verify business UPDATE plus outbox insertion commit/rollback atomically for all retained producer modes. Test clear rejection/migration of retired configuration.

Reuse cases from `RowLockChecks`, but replace its provisional-result assumptions. Port or replace lease-specific tests with equivalent transaction-ownership guarantees. Do not mark failing old tests skipped or weaken delivery/recovery requirements to obtain a green suite.

## Performance acceptance and handoff deliverables

Run builds/tests separately from measurements. Use at least three fresh-process repetitions, shuffled controls and the real schema, with durability enabled and persistent mandatory confirmed RabbitMQ sends. Test small, 8 KiB and 128 KiB payloads, repetitive and incompressible content, batches 1/100, overlapping workers and slow confirms. Keep process-wide consumer/harness allocation separate from serializer-only allocation claims.

Measure read/outcome/commit round trips, managed bytes per message, owned-buffer high-water, retained heap, process CPU, WAL, first-publish latency, whole-batch throughput, transaction age and connection occupancy. Include runtime-default and higher pool-retention controls where applicable. Preserve failures and outliers; the previous experiments did not establish a universal row-lock throughput gain. Report actual improvements/regressions without relaxing durability or reverting to persisted claims to improve a score.

Useful starting inventory and regression command:

```sh
rg -n 'ClaimAsync|RenewAsync|ReleaseAsync|ClaimSql|LeaseDuration|OutboxLeasedMessage|PublishAfterCommit' Princz.Outbox integrations benchmarks Princz.Outbox.Test
dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release
```

Use the environment's documented SDK/Docker setup and build affected integration/benchmark projects as their contracts change. Historical migrations, release notes and frozen benchmark baselines may legitimately retain old names; distinguish those from live production calls.

The implementing agent should deliver:

- Production default using `SELECT … FOR UPDATE SKIP LOCKED` with transaction-owned batches; no persisted-claim execution engine in the normal runtime.
- Coherent public contracts, DI/pipeline construction, cancellation, outcomes, administration and configuration migration.
- Removed obsolete runtime claim/renew/release plumbing and lease-dependent queue mode; historical schema/benchmark material identified explicitly.
- Passing required integration/regression tests, a source-pinned benchmark comparison, migration/release notes and updated setup examples.
- A concise report of remaining risks/regressions and a reviewable update on the existing PR branch, following the implementing agent's current user authorization.

Do not expand this task into new codecs, native allocators, transport replacements or speculative caches. The requested change is the ownership simplification and its measured consequences.
