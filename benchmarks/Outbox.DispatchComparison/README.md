# Isolated dispatch storage comparison

This executable compares real PostgreSQL claim/completion work independently of
producer serialization and broker throughput. It links the unchanged migration
helper from `Outbox.Tuning`, checks `fsync=on` and `synchronous_commit=on`, and
records the deployed production schema and migration identities.

The project deliberately sets `AssemblyName=Outbox.Tuning` to reuse the core's
existing benchmark friend access. It does not reference the original tuning
project and must use its own build/output directory. Its executable is therefore
**Outbox.Tuning.dll**. No production assembly/API change or reflection-generated
payload adapter is introduced.

## Four strategies

| Mode | Store used | Preparation |
|---|---|---|
| `core` | Actual production `NpgsqlPooledOutboxStore` | Existing explicit PrepareAsync |
| `paired-explicit` | Small benchmark `NativePrepareStore` | Explicit PrepareAsync |
| `paired-auto` | Same benchmark store | Omit explicit PrepareAsync; driver MaxAutoPrepare=16, AutoPrepareMinUsages=1 |
| `commandpool` | Actual optional `CommandPoolOutboxStore` | Retained connector-owned prepared slots |

The production store **already prepares its commands explicitly**. Setting an
auto-prepare connection option on it would not constitute an independent test of
automatic preparation. The paired controls use the exact internal core command
cache, SQL constants, owned batch and payload reader. Their claim/completion
code differs only in the explicit PrepareAsync branch. Compare the paired
explicit control with actual core before attributing a whole-store difference
to preparation. Retry, renewal, release and administration on these benchmark
controls delegate to the real core store; only the healthy claim/completion path
changes. `NativePrepareStore.cs` can also be linked into the existing tuning
harness for its separate confirmed-RabbitMQ comparison.

Store connection-pool budget is 15; the common observer/reset pool has one
connection. The total configured budget is therefore 16 in every mode.
Multiplexing is explicitly disabled. CommandPool shares retention budget four,
max one idle slot per command, minimum zero and five-minute idle timeout; actual
claim/completion warmup is required. A sequential run normally retains two
CommandPool connectors but can reuse one native physical connector. Equal
budgets do not imply equal actual sessions. Quiescent `pg_stat_activity` counts
and CommandPool's idle-slot count are recorded separately. They are not active
peak measurements. Session-local `pg_prepared_statements` is not sampled by
borrowing an arbitrary connector and claiming it represents the entire pool.

## Build and run

Use a dedicated disposable database named `outbox_dispatch` (or with that prefix).
The harness **truncates its outbox rows** at startup. Set
`OUTBOX_DISPATCH_CONNECTION` to that database. The default endpoint is the local
benchmark service on port 55432 with disposable `outbox_compare` credentials.
Build the pinned CommandPool package using the integration instructions first:

```bash
feed="$PWD/artifacts/copy-commandpool/local-packages"
output="$PWD/artifacts/copy-commandpool/build-dispatch"
dotnet build benchmarks/Outbox.DispatchComparison/Outbox.DispatchComparison.csproj \
  -c Release -p:CommandPoolFeed="$feed" -p:RunAnalyzers=false \
  --artifacts-path "$output"
app="$output/bin/Outbox.DispatchComparison/release/Outbox.Tuning.dll"
dotnet "$app" --mode core --batch 100 --chars 8192 --concurrency 4 \
  --warmups 10 --iterations 40 --sample 0 \
  --output artifacts/copy-commandpool/example-core.json
```

Each invocation is one fresh-process cell. The root runner interleaves strategies
in randomized order across independent samples; builds/tests must finish first.
Other flags:

- `--check-only`: migration/identity/payload/fencing/cancellation checks and warmup,
  with no measured observations.
- `--empty`: empty polling; `CompleteAsync` short-circuits because there are no IDs.
- `--random`: seeded base64 text instead of repeated `x` characters.
- `--concurrency 1..8`: simultaneous claim/completion lanes. Warmup uses the same
  concurrency as measurement. Batch size applies to each lane.
- `--chars`: text-character count, not wire length. Each result records wire bytes.

Cells with more than 16 MiB of seeded payload bytes are explicitly recorded as
skipped before seeding. The root runner should not interpret them as zero results.

## Measurement and checks

The same seeded rows are reset outside timing before every cycle. A measured
cycle includes claim, copying IDs into preallocated completion buffers,
completion, payload-batch disposal and the common async lane/Task.WhenAll harness.
It excludes seed/reset, observer queries, producer serialization and verification.
Full payload bytes and exact type/identity/retry metadata are checked before and
after measurements; every measured cycle verifies exact disjoint identities,
affected-row counts and final persisted state afterward. These are not broker
publishes or application business transactions.

LSN reads bracket only measured work, **after reset**; background server WAL can
still contribute. Allocation is all managed threads and includes driver, store
and common harness work. It is not exact library attribution. Each result keeps
all raw timings and per-cycle allocation/CPU/WAL observations. P50/P95/P99 cover a
small finite sample and must not be promoted to reliable production tail estimates.
The rate excludes setup/reset/verification time; use the separate RabbitMQ lane
for an application-shaped throughput comparison.

Cold validation time includes first real preparation, I/O and verification. Live
heap/RSS/private samples are process-wide; post-store-disposal and post-data-source-
disposal samples distinguish logical prepared-slot retention from native pooled
physical sessions without attributing exact memory to either component. Requested
native allocation or zero warmed command-object allocation is not a claim of zero
Npgsql protocol/reader/connection allocation.

Raw output belongs in ignored `artifacts/`, not source control. Results record
runtime, core/driver/harness/optional-package binary hashes and exact settings.
