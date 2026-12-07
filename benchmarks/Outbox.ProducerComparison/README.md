# Producer database comparison

This standalone .NET 10 harness compares producer transactions against the actual
migrated outbox schema. It does not publish or claim messages. Each transaction
serializes its messages, updates one business row, inserts outbox rows and commits
them atomically. Use a disposable database: the harness truncates outbox rows and
resets its `public.outbox_producer_*` business tables before each cell/check.

| Writer | Implementation |
|---|---|
| `array` | Actual core `NpgsqlOutboxUnitOfWorkProvider` with `OutboxWriterMode.Array` |
| `copy` | Actual core provider with binary `OutboxWriterMode.Copy` |
| `two-trip-array` | Benchmark-only array adapter, INSERT in one NpgsqlBatch followed by transaction.CommitAsync |
| `one-trip-array` | Same benchmark adapter, with INSERT and SQL COMMIT in one NpgsqlBatch |

The paired adapters directly reuse the actual compiled internal
`NpgsqlArrayWriteBuffer`, its pooling policy, and `OutboxWriterLifetime` through
the existing `Outbox.Tuning` friend-assembly boundary. They do not copy those
helpers, change production code, or claim to be a production writer option.
Their batch command construction differs from the production array writer;
compare the paired adapters to isolate the insertion/commit change. The business
UPDATE and transaction setup remain part of every case. A one-trip insertion and
commit does not make the entire transaction a single round trip. COPY's buffered
per-field WriteAsync calls are not separate round trips; completing COPY still
requires the existing transaction commit.

## Run

Activate the configured .NET SDK and set `OUTBOX_PRODUCER_CONNECTION` to a
PostgreSQL database whose name starts with `outbox_producer`. The actual library
migrations are applied and `fsync=on` / `synchronous_commit=on` are required. The
worker data source has MaxPoolSize15; the observer has MaxPoolSize1, for a total
configured maximum16. Automatic preparation and multiplexing are disabled for
all four producer cases.

```bash
dotnet build benchmarks/Outbox.ProducerComparison -c Release

dotnet benchmarks/Outbox.ProducerComparison/bin/Release/net10.0/Outbox.Tuning.dll \
  --check --output artifacts/producer-comparison/checks.json

dotnet benchmarks/Outbox.ProducerComparison/bin/Release/net10.0/Outbox.Tuning.dll \
  --writer copy --batch 100 --chars 8192 --warmups 5 --iterations 20 \
  --output artifacts/producer-comparison/copy-b100-c8192.json
```

`--writer` accepts the four names in the table. Suggested batch sizes are
1/16/100/1000 and text lengths512/8192/131072. `--random` uses seeded base64 text
instead of repeated `x`; this helps distinguish transfer costs from PostgreSQL
TOAST compression. Actual serialized bytes, not input characters, determine the
16MiB transaction cap. Oversized cells produce an explicit skipped result.
Run every measured cell in a fresh process, interleave matched writers across
samples, and keep all builds, correctness tests and other measurements out of
its timing window. The executable is named `Outbox.Tuning.dll` only to use the
existing friend boundary; this project has its own build/output directory and
must not be referenced together with the original tuning executable.

Use `--bytes 512` through `--bytes 16384` to size the complete serialized JSON body, including JSON fields and the message ID. It is an alternative to `--chars`. For example, `--writer array --batch 100 --bytes 4096 --random` uses a seeded event with exactly 4 KiB of JSON. The result records the actual size as `wireBytesPerMessage`.

## Validation and measurement boundaries

`--check` covers each writer's successful business/outbox commit with exact
bytes/IDs, disposal rollback, duplicate insert failure, deferred business-FK
commit failure, pre-cancellation, an already-aborted transaction, actual
lock-blocked in-flight cancellation, and an empty outbox with a business commit.
The cancellation check observes its target backend waiting on the lock before
cancelling; it does not simulate a lost COMMIT reply, process crash, power loss,
network partition or automatic retry of an uncertain transaction.

Each cell truncates once, then appends all warmup and measured transactions.
Prebuilt event objects/text and deterministic message IDs are reused/prepared
outside counters; serialization itself is timed. Warm rows are verified once
before the measured block. Full exact-ID/JSON-byte verification for every row
and the final business update count run after the block. No large payload
verification allocations occur between timed operations.

Every operation times UoW creation, JSON serialization, the real business UPDATE,
insertion, commit and disposal. Allocation uses all-thread managed bytes around
that operation; driver/runtime background work may contribute. CPU is client
process CPU, not PostgreSQL CPU. WAL is a server-global LSN delta spanning the
measured loop, with reset/verification outside it; background WAL can contribute.
Throughput uses summed timed-operation durations and excludes verification
pauses, so it is not sustained-arrival throughput. Raw operation latencies and
P50/P95/P99 are retained, but short cell samples do not establish reliable
production tail latency. Whole-process retained memory/RSS includes runtime,
JSON metadata and buffer/provider pools; it is not an exact pool attribution.

Every output records schema/durability evidence, actual core/harness binary
hashes and runtime/driver versions. Source/dependency/image provenance and
randomized sample order should also be archived by the orchestrating runner.
Raw results and generated binaries belong under ignored `artifacts/`.
