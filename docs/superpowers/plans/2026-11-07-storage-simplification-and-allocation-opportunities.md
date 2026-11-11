# Storage Simplification and Allocation Reduction Opportunities

**Status:** Implemented on 2026-11-07 on `perf/dispatch-allocations`, except the batch-owner object itself (E), which is still allocated per batch.

- 1 and B: the lease is a value (connection plus the owner to dispose) handed to `NpgsqlOutboxReadBatch`; no release callback or closure.
- 2: `NpgsqlCommandPool.Return` only detaches the command.
- A and C: `NpgsqlBatchBuffers` owns the outcome `NpgsqlBatch`, its four fixed statements and the completion and retry value lists. Each store pools them. Lists are cleared only after the round trip, and buffers whose save failed are dropped, not pooled.
- D: the EF registration's store is a singleton that takes a context from the singleton factory per batch, so its read-command pool is shared.
- E (partial): descriptors and payloads are pooled per store, and all payloads of a batch share one slab instead of one rented array per message. A disposed batch exposes no messages, so a stale reference cannot read the next batch's buffers.

Measured on the real stack (PostgreSQL 17, RabbitMQ 4.4, 100-message batches): read + save went from ~3 700 to ~2 600 B per batch, and the whole dispatch path from ~346 to ~235 B per message.

## Scope

Simplify the current row-lock storage implementation without changing connection ownership, transaction lifetime, payload lifetime, outcome durability or prepared SQL behavior. Reduce managed allocations only where the ownership model remains clear and measurements show a useful benefit.

This is independent of the [cross-batch publish-limiter plan](2026-11-07-remove-cross-batch-publish-limiter.md).

## Simplifications to make

### 1. Simplify `ConnectionLease` without changing its cleanup contract

The struct itself is optional, but its distinctions are required:

- A connection opened from `NpgsqlDataSource` is logically owned by the batch and must be disposed, returning it to Npgsql's pool.
- A scoped EF connection is owned by its `DbContext` and must not be disposed by the batch.
- A scoped EF connection is closed only when the store opened it; an already-open connection stays open.
- A non-empty read retains its connection and transaction until the batch is saved or disposed. An empty read releases them promptly.

Remove the redundant `owns` state if ownership can be derived from `_dataSource is not null`. A smaller lease containing only the connection and close-on-release state, or equivalent explicit fields in the batch owner, is sufficient. Do not replace this with unconditional connection disposal or closing.

While changing this handoff, remove the per-batch `Func<ValueTask>` release callback and its closure. Pass the owning store plus the value-type release state directly to `NpgsqlOutboxReadBatch`, so it can call `ReleaseAsync` without allocating a delegate/closure. This must not extend or shorten the existing connection and transaction lifetime.

### 2. Remove obsolete command-parameter reset machinery

`NpgsqlCommandPool` is now used only by `_read`. That command has one `NpgsqlParameter<int>`, whose value is overwritten before every execution and retains no reference.

Therefore:

- Remove the parameter type-switch in `Return` and the now-unused generic `Reset<T>` method.
- Remove the unreachable `List<Guid>`, `List<int>`, `List<string>`, `List<TimeSpan>` and string cleanup branches.
- Keep clearing `Transaction` and `Connection`, bounding retained commands, and handling disposal races.
- When the read command is next refactored, prefer a dedicated read-command slot with a strongly typed `NpgsqlParameter<int>` field over positional casts. Do not recreate a general operation-aware parameter resetter.

The existing parameters are already strongly typed. Changing them to `NpgsqlParameter<T>` is not new work and would not, by itself, remove the current allocations.

### 3. Keep the existing message and payload pooling

`OutboxMessageBatch` already rents its `OutboxStoredMessage[]` from `ArrayPool<OutboxStoredMessage>`, and `NpgsqlOutboxStore` rents every payload from `ArrayPool<byte>`. `new OutboxMessageBatch(batchSize)` creates the owner, not a fresh descriptor array on every batch.

Do not replace these with `stackalloc`, unmanaged descriptors or native allocation:

- descriptors and payloads outlive the read method and cross asynchronous publication/save operations;
- `OutboxStoredMessage` contains a managed reference through `ReadOnlyMemory<byte>`;
- runtime-sized stack storage risks excessive stack use;
- native allocation adds ownership complexity without a demonstrated advantage over warmed `ArrayPool` storage.

Pooling the owner itself is only a later, measurement-driven candidate.

## Allocation-reduction opportunities, in priority order

### A. Pool retry outcome values instead of allocating four arrays

**Where:** `NpgsqlOutboxReadBatch.RetryCommand`.

Every non-empty retry currently allocates `Guid[]`, `int[]`, `string[]` and `TimeSpan[]`. Introduce a bounded pooled retry-values owner containing `List<Guid>`, `List<int>`, `List<string>` and `List<TimeSpan>`, and bind those lists to the existing strongly typed parameters.

Requirements:

- Rent before constructing the retry command and return only after command execution and result consumption have finished.
- Clear every list on return, especially the error strings, and reject or shrink excessively large capacities as the existing completion-ID pool does.
- Keep `OutboxErrorText.ForStorage`, retry validation, SQL types and row-count guards unchanged.
- Do not return rented values from a `finally` that runs before an asynchronous Npgsql operation has finished.

`CompleteCommand` already uses a pooled `List<Guid>`; retry values are the missing counterpart. Pool the values first, independently of any attempt to pool driver command objects.

### B. Remove the read-batch release delegate and closure

**Where:** `NpgsqlOutboxStore.ReadBatchAsync` and `NpgsqlOutboxReadBatch`.

This is the direct release-handoff change described above. It targets an allocation on every non-empty read rather than only failed batches. It is preferable to pooling the closure because it removes the allocation and makes ownership more explicit.

### C. Evaluate reusable outcome command/parameter slots

**Where:** `NpgsqlOutboxReadBatch.CompleteCommand` and `RetryCommand`.

After pooling retry values, fresh `NpgsqlBatch`, `NpgsqlBatchCommand` and `NpgsqlParameter<T>` objects remain. If profiling still identifies them as significant, evaluate separate completion and retry slots with fixed strongly typed parameter fields.

This is not the same as pooling the read `NpgsqlCommand`:

- outcome commands belong to an `NpgsqlBatch` and must not remain attached to a disposed batch;
- preparation and connection state must not leak across batches or connectors;
- parameters must not retain IDs, error strings or payload references after execution;
- a command/slot may have only one owner at a time.

If Npgsql batch-command reuse cannot be made safe and clear, keep fresh driver commands and retain only the pooled values from opportunity A.

### D. Give the EF-scoped read path useful command reuse

**Where:** `_read` in `NpgsqlOutboxStore`.

The data-source store can reuse its pool across batches. An EF registration creates a scoped store, so its private read-command pool may be used only once before the scope is disposed. Measure this path separately. If command allocation is visible, consider injecting a shared bounded read-command pool rather than constructing a `ConcurrentQueue`-backed pool for every scoped store.

Do not share active commands, readers, transactions or connections. A shared pool may contain only detached commands with no transaction, connection or reference-valued parameter state.

### E. Consider pooling batch owner objects only after larger costs are gone

**Where:** `OutboxMessageBatch` and `NpgsqlOutboxReadBatch`.

The descriptor array and payload arrays are already pooled, but the two owner objects are allocated per batch. Pooling them could remove those remaining allocations, but it adds reset-state, double-disposal and escaped-reference risks—especially because `OutboxMessageBatch` is public and also used by application-defined stores through `CopyFrom`.

Treat this as low priority. Prefer removing allocations by construction over adding more object pools. Do not pool these owners if stale messages, payloads, connection state or disposal state can survive a reset.

## Work deliberately not recommended

- No `stackalloc` or native descriptor storage for asynchronous batches.
- No pooling of `NpgsqlDataReader`, active transactions or active connections.
- No pooling of cold administrative commands in `GetDeadLettersAsync` or `ReplayAsync` without separate evidence.
- No per-message owner objects; one owner per batch remains the boundary.
- No contiguous payload slab unless pool rent/return overhead—not steady-state managed allocation—is independently demonstrated. A slab would require one explicit payload owner and would change the current per-message return logic.

## Measurement and verification plan

1. Capture a baseline before each optimization. Report managed allocated bytes per batch and per message, retained memory, GC collections, throughput and tail latency; allocation reduction alone is not sufficient if retention or latency regresses materially.
2. Measure empty reads, one-message batches, full successful batches, mixed success/retry batches and large-payload batches. Retry-specific work must be measured with actual non-empty failures.
3. Measure both singleton `NpgsqlDataSource` storage and EF-scoped storage. Do not apply a result from one ownership mode to the other without measurement.
4. Keep the existing row-lock, rollback, outcome-count, cancellation and disposal tests green. Add focused tests for already-open EF connections, failed reads, empty reads, retry-value return after execution, pooled-value clearing and sequential reuse without cross-batch contamination.
5. Stress concurrent batches to prove that no command, parameter, list, descriptor or payload is shared while active. Force repeated disposal and failed execution paths to check for double returns and leaked pooled objects.

## Suggested implementation order

1. Remove the dead command-pool reset code and the read-batch release closure.
2. Establish the allocation baseline for the identified workloads.
3. Pool retry outcome values with bounded capacities and explicit asynchronous lifetime.
4. Re-measure before considering outcome command slots, shared EF read-command pooling or batch-owner pooling.
5. Stop when the remaining costs are dominated by Npgsql driver/database/broker work rather than clear store-owned allocations.
