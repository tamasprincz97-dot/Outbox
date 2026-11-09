# Incremental Npgsql reading comparison

This standalone benchmark compares the then-current `NpgsqlOutboxStore.ClaimAsync` (since removed)
with a benchmark-only `IAsyncEnumerable<OutboxLeasedMessage>` reader. It does not
replace the production store or change the public storage contract.

The modes are:

* `batch`: the production single-statement claim returns a complete owned batch;
  the reader and connection close before publication starts.
* `paired-full`: commit a thin ID claim first, then run a token/ID-fenced payload
  SELECT and retain its complete owned batch before publishing. This controls for
  the extra query and metadata projection in the incremental design.
* `incremental`: use the identical committed ID claim and payload SELECT, then
  yield one owned pooled payload and await its publication before advancing. The
  iterator returns that buffer on the next advance or disposal.

The two-phase design establishes committed ownership before external publication.
Yielding directly from the production `UPDATE ... RETURNING` result would publish
before the client knows that implicit transaction committed. `ReadAsync` operates
on Npgsql's result stream; it does not add a SQL round trip per row.

Run in a disposable database whose name starts with `outbox_streaming`. The
benchmark applies actual library migrations and requires durable PostgreSQL
settings. It truncates the outbox message table in that database. Specify
`OUTBOX_STREAMING_CONNECTION` and optionally `OUTBOX_STREAMING_AMQP`; defaults use
the dedicated local benchmark services on ports 55432 and 55672.

```sh
dotnet build benchmarks/Outbox.StreamingComparison -c Release -m:1 -nodeReuse:false -p:RunAnalyzers=false -p:UseSharedCompilation=false
dotnet benchmarks/Outbox.StreamingComparison/bin/Release/net10.0/Outbox.Tuning.dll --mode incremental --publisher noop --batch 100 --bytes 8192 --iterations 20 --warmups 10 --output artifacts/streaming/incremental.json
dotnet benchmarks/Outbox.StreamingComparison/bin/Release/net10.0/Outbox.Tuning.dll --mode incremental --publisher rabbitmq --batch 100 --bytes 8192 --iterations 20 --warmups 10 --output artifacts/streaming/incremental-rabbit.json
```

Use `--check-only` for correctness only. All modes execute checks for committed
ownership observable on another connection, complete identity/metadata/payload
matches, fences, early disposal, cancellation, injected publication failure,
release of claims whose payloads were never read, and pool reuse. The RabbitMQ
case additionally checks every received ID and every payload byte, with a durable
classic queue, persistent mandatory confirmed publication and manual consumer
acknowledgment. It uses one sequential publication lane in every mode. Production
parallel publication is a separate workload.

The `noop` publisher awaits an already completed `ValueTask` and isolates reading
cost. RabbitMQ measurement includes actual publication, confirmations, batched
database completion and receipt of all consumer acknowledgments. Consumer
allocations are part of process-wide allocation counters. Payloads are fixed
deterministic random byte arrays, seeded outside counters; no serialization or
compression is measured here.

Record at least three fresh-process repetitions with shuffled mode order. Compare
both the runtime-default pool retention and
`DOTNET_SYSTEM_BUFFERS_SHAREDARRAYPOOL_MAXARRAYSPERPARTITION=256` in fresh child
processes. Full-batch pool churn can otherwise dominate an apparent iterator
allocation advantage. The program records the setting and hashes its assemblies.

`maxOwnedPayloadBytes` measures actual lengths of simultaneously owned rented
payload arrays, including pool bucket rounding. It excludes descriptor arrays,
the preallocated completion-ID buffer shared by all modes, Npgsql's buffers and
retained idle pool arrays. Process memory snapshots include those effects. The
database read scope runs from before pool acquisition through reader/connection
disposal; incremental mode includes broker backpressure in this scope. It is not
an exact trace of server connection activity.

Each cycle has a 30-second cancellation timeout and a two-minute claim lease.
The iterator checks a conservative monotonic lease deadline before yielding and
the caller checks before each publish. These checks cannot protect a publication
already in flight across lease expiry. No lease-renewal loop is implemented in
this benchmark. The token/ID fence is checked when the payload SELECT runs; an
already open result may contain a row whose lease expires afterward. These are
reasons to keep this experiment benchmark-only while evaluating its memory and
connection-lifetime tradeoffs. Production adoption would require renewal and
bounded backpressure for the complete claimed set.
