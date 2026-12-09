# Actual-library PostgreSQL comparisons

This executable measures released implementations, rather than hand-written SQL versions of the competitors. It is deliberately isolated from the solution and central package management. The results are local observations and are not an across-machine or full-framework performance guarantee.

The producer lane executes serialization, a database transaction, each library's real storage operation, commit, and disposal. It uses batches of 1 and 100 messages with exactly 512 and 8192 bytes of compact application JSON. MassTransit additionally builds its real transport envelope, outbox state and scoped publishing pipeline. The `Wolverine` row uses its public caller-transaction storage API with hand-built envelopes. The `Wolverine-native-*` rows use its real routing and serializer, listed in [How the comparison stands](#how-the-comparison-stands). These are useful producer boundaries with different native envelopes, not identical database schemas or identical functionality.

The broker lane, whose saved `results` directories predate this, now starts its clock after saving and adds actual PostgreSQL retrieval/claim where a row does one, RabbitMQ publishing, native durable completion and delivery to a real consumer. MassTransit runs its native EF bus outbox delivery service. `PrinczDispatcher-*` and `Wolverine-native-*` run their real dispatchers and senders against one raw queue and one raw consumer. `Princz`, `EricksonLopez`, `SlimMessageBus` and `Wolverine` are explicit single-dispatcher adapters around their real storage APIs and a shared MassTransit RabbitMQ publisher. Those adapter rows do not rank the native SlimMessageBus, Wolverine or EricksonLopez background dispatchers. The `Wolverine` adapter row uses its official `ServerlessWithOutbox` ownership mode, and `LoadOutgoingAsync` is not an atomic multiprocess claim.

## Storage contract change

The library retired its lease contract (claim token, lease duration, separate complete/retry/renew/release calls). A Princz dispatcher now reads with `FOR UPDATE SKIP LOCKED` in an open transaction, holds those row locks while it publishes, and `IOutboxReadBatch.SaveAsync` saves the outcomes and commits. The `Princz` read/complete rows therefore time `ReadBatchAsync` (no commit) and `SaveAsync` (the only commit). These rows went with the old contract:

- `PrinczAfterCommit`, `PrinczAfterCommitOneTrip`, `PrinczDispatcher-p64-aftercommit`: the publish-after-commit writer and its committed-batch queue were removed.
- `Princz-single`, `PrinczDispatcher-p64-single`: `NpgsqlSingleDispatcherOutboxStore` was removed.
- `Princz-delete`, `PrinczDispatcher-p64-delete`: the measurement-only `ExperimentalStores.cs` store wrapped the old complete call, so the rows were dropped. They are back under the same names on the library's own `OutboxCompletion.DeleteMessage`; lease-era results under those names are a different store.
- `PrinczCommandPool`: `CommandPoolOutboxStore` no longer implements dispatch. The `CommandPool` producer row stays.
- `--crash` no longer runs the two single-dispatcher rounds.

Lease-era results remain in `results/` for history; they are not comparable with rows measured on the new contract, and the removed rows have no current counterpart.

The CI report lists the former single-dispatcher rows under **Retired lease-based benchmark rows** when they appear only in the baseline. Other missing Princz cells still produce warnings, and matching cells still go through the allocation gate.

## Run

Use a dedicated, disposable PostgreSQL database. The harness truncates its own outbox schemas (`outbox`, `erickson`, `slim`, `wolverine`, `masstransit`) between samples. Do not point it at an application database. SQL durability is enabled; the producer lane refuses `synchronous_commit=off` or `fsync=off`. Rows named `*-asynccommit` open a second data source with `synchronous_commit=off` for dispatch writes only, and save on the durable one.

`docker compose -f benchmarks/compose.yml up -d` starts PostgreSQL with the settings of `benchmarks/postgresql.conf` (1 GB of shared buffers, checkpoints by time), RabbitMQ, a one-node Kafka (KRaft) on `127.0.0.1:39092` and NATS with JetStream on `127.0.0.1:44222`. Use it on a benchmark host. The plain commands start PostgreSQL with its defaults. The publisher lane needs the three brokers. A full end-to-end run needs the brokers and PostgreSQL.

```powershell
docker run -d --name outbox-comparisons-pg -e POSTGRES_PASSWORD=outbox_compare -e POSTGRES_DB=outbox_compare -p 127.0.0.1:55432:5432 postgres:17-alpine
docker run -d --name outbox-comparisons-rabbit -e RABBITMQ_DEFAULT_USER=compare -e RABBITMQ_DEFAULT_PASS=compare -p 127.0.0.1:55672:5672 rabbitmq:4-alpine
docker compose -f benchmarks/compose.yml up -d kafka nats

dotnet run --project benchmarks/Outbox.Comparisons -c Release --artifacts-path "$env:TEMP/outbox-comparison-agent-artifacts" -p:RunAnalyzers=false -- --samples 5 --iterations 40 --output benchmarks/Outbox.Comparisons/results/producer

dotnet run --project benchmarks/Outbox.Comparisons -c Release --artifacts-path "$env:TEMP/outbox-comparison-agent-artifacts" -p:RunAnalyzers=false -- --broker --samples 5 --iterations 20 --output benchmarks/Outbox.Comparisons/results/broker
```

If the broker rows fail with "Broker unreachable", check that the port was bound (`docker port outbox-comparisons-rabbit`). Windows can reserve a port range that includes 55672 (`netsh interface ipv4 show excludedportrange protocol=tcp`), and Docker then starts the container with no binding. Map a free port instead, for example `-p 127.0.0.1:45672:5672`, and set `OUTBOX_COMPARISON_RABBITMQ=rabbitmq://localhost:45672/` and `OUTBOX_COMPARISON_AMQP=amqp://compare:compare@localhost:45672/`.

The default local connection is visible in the source. Override it with `OUTBOX_COMPARISON_CONNECTION`. `OUTBOX_COMPARISON_KAFKA` is the Kafka bootstrap address (default `127.0.0.1:39092`) and `OUTBOX_COMPARISON_NATS` the NATS URL (default `nats://127.0.0.1:44222`). Each Kafka row creates its own one-partition topic and deletes it afterwards, and each NATS row its own file-storage stream, so neither needs a reset between runs. `OUTBOX_COMPARISON_RABBITMQ` changes the broker address for MassTransit and `OUTBOX_COMPARISON_AMQP` (an `amqp://` URI) for the raw publisher, raw consumer and Wolverine host; the disposable broker uses the explicit benchmark-only `compare` user. The `Wolverine-native-*` rows of the producer lane hold a connection to that broker and send nothing, so a producer run that selects them needs it running.

`OUTBOX_COMPARISON_LIBRARIES` selects a comma-separated subset of rows by exact name in the producer, read/complete (`--storage`), broker and inbox lanes, and a name the lane does not have is an error:

- Producer: `Princz`, `PrinczArray`, `PrinczCopy`, `PrinczOneTrip`, `PrinczArrayOneTrip`, `EricksonLopez`, `SlimMessageBus`, `CAP`, `Wolverine`, `MassTransit`, `Wolverine-native-publish`, `Wolverine-native-publish-batched`, `Wolverine-native-store-batch`.
- Read and complete: `Princz`, `Princz-plainsource`, `Princz-asynccommit`, `Princz-delete`, `Princz-deleteinline`, `Princz-split`, `Princz-readbuffer`, `EricksonLopez`, `SlimMessageBus`, `Wolverine`, `Wolverine-asynccommit`, `MassTransit`. MassTransit is reported as `MassTransit-replica`.
- Broker: `PrinczDispatcher-p4`, `PrinczDispatcher-p16`, `PrinczDispatcher-p16-deleteinline`, `PrinczDispatcher-p16-batch`, `PrinczDispatcher-p64`, `PrinczDispatcher-p64-batch`, `PrinczDispatcher-p64-asynccommit`, `PrinczDispatcher-p64-delete`, `PrinczDispatcher-p16-delete`, `PrinczDispatcher-kafka-p16`, `PrinczDispatcher-kafka-p16-batch`, `PrinczDispatcher-kafka-linger0-p16`, `PrinczDispatcher-kafka-linger0-p16-batch`, `PrinczDispatcher-kafkadekaf-p16`, `PrinczDispatcher-kafkadekaf-p16-batch` (the Dekaf publisher, linger 0 ms: pair each with the `-kafka-linger0` row of the same shape), `PrinczDispatcher-nats-p16`, `PrinczDispatcher-nats-p16-batch`, `Princz`, `EricksonLopez`, `SlimMessageBus`, `Wolverine`, `MassTransit`, `Wolverine-native`, `Wolverine-native-asynccommit`, `Wolverine-native-confirmed`, `Wolverine-native-pass`.
- Inbox (`--inbox`): `Princz-repository`, `Princz-ef-repository`, `EricksonLopez-checker`, `Wolverine-store`, `Princz-consumer-inmemory`, `MassTransit-consumer-inmemory`.

Each producer and broker row is initialized, measured and disposed independently, so a different library's idle dispatcher or started host does not poll or allocate during its measurements. The producer, broker and publisher lanes warm up with 50 operations per cell, past the 30 calls after which tiered compilation promotes a method. The read/complete and inbox lanes keep every row initialized and run the rows of each sample in an order shuffled with a fixed seed, so no row always runs first while the code the rows share tiers up.

The consumers of the broker and publisher lanes read each delivery's id and compare its data with a `Utf8JsonReader`, and the harness reads deliveries without a cancellation token. Each row keeps one token source, armed for each operation, as a worker keeps one stopping token. Checks inside a clock build their message only when they fail. So B/op shows the library and the broker client, not the receiver or the harness.

### First message-size benchmarks

Run the four anchor cases below before sweeping payloads or changing durability, channel count, or replication. Start them sequentially against the disposable services to keep broker and database load from one case out of another. The legacy CI commands keep their existing payloads and batch sizes.

| Case | Scope and first comparison |
|---|---|
| RabbitMQ, 8 KiB JSON at parallelism 16 | Confirmed raw publishes from already-serialized JSON and arrival at a consumer. The benchmark uses the real dispatcher over an in-memory store. |
| Kafka, 4 KiB MessagePack at parallelism 16 | Confirmed publishing and full consumer decode through the same Kafka endpoint, measured with plain MessagePack and JSON. Both encode the same logical event. The MessagePack body is 4,096 bytes and the JSON control reports its own serialized size. |
| PostgreSQL claim through RabbitMQ, 8 KiB JSON at parallelism 16 | A structured JSON event with PostgreSQL PGLZ versus PostgreSQL LZ4 column compression. PostgreSQL returns plain JSON and that is what RabbitMQ sends. The dispatch clock includes claim, read and database-side decompression, publish confirmation, outbox completion and delivery. A separate clock measures the durable save. |
| PostgreSQL insert, 4 KiB MessagePack | Batch, Array and binary COPY with the production writer and serializer paths. Measures serialization, insert and durable commit. Every writer has a JSON control with the same logical event. |

The focused producer and database-to-RabbitMQ modes create and drop their own uniquely named PostgreSQL databases, so the benchmark user needs permission to create databases. Both require `fsync=on` and `synchronous_commit=on`. The RabbitMQ runs use fresh queues and the Kafka run uses a fresh topic per codec. The compression comparison reports how many rows actually used PGLZ or LZ4 in `footprint.json`. PostgreSQL 17 and later also report how many rows were externally TOASTed.

```powershell
docker compose -f benchmarks/compose.yml up -d pg rabbit kafka
dotnet build benchmarks/Outbox.Comparisons -c Release
$cmp = "benchmarks/Outbox.Comparisons/bin/Release/net10.0/Outbox.Comparisons.dll"
$out = "artifacts/first-message-size-benchmarks"

$env:OUTBOX_COMPARISON_PUBLISHERS = "RabbitMQ.Client-confirmed-raw-p16"
$env:OUTBOX_COMPARISON_PAYLOADS = "8192"
$env:OUTBOX_COMPARISON_PUBLISHER_BATCH_SIZES = "100"
dotnet $cmp --publishers --samples 3 --iterations 30 --output "$out/rabbit-8k"

$env:OUTBOX_COMPARISON_PAYLOADS = "4096"
dotnet $cmp --publisher-messagepack --samples 3 --iterations 30 --output "$out/kafka-4k"

$env:OUTBOX_COMPARISON_SERIALIZATION_BATCH_SIZES = "100"
dotnet $cmp --db-rabbitmq-lz4 --samples 3 --iterations 20 --output "$out/db-rabbit-lz4"

$env:OUTBOX_COMPARISON_PRODUCER_BATCH_SIZES = "1,100"
dotnet $cmp --producer-messagepack --samples 3 --iterations 30 --output "$out/db-insert-4k"
```

Once an anchor shows a material difference, rerun the corresponding pair at 512, 1,024, 1,536, 2,000, 2,048, 4,096, 8,192 and 16,384 bytes. Sizes are comma-separated in `OUTBOX_COMPARISON_PRODUCER_PAYLOADS`, `OUTBOX_COMPARISON_BROKER_PAYLOADS`, `OUTBOX_COMPARISON_SERIALIZATION_PAYLOADS` or `OUTBOX_COMPARISON_PAYLOADS` for the publisher. The producer, broker, serialization and publisher lanes accept batch sizes through their corresponding `OUTBOX_COMPARISON_*_BATCH_SIZES` variables. For the inbox comparison, set `OUTBOX_COMPARISON_INBOX_PAYLOAD_BYTES` to one size per run. In matched codec runs, `PayloadBytes` labels the MessagePack target size and `SerializedPayloadBytes` gives the actual size for the row.

### Data sources (decision O-2)

The Princz rows that read and complete through a store, `Princz`, `Princz-asynccommit`, `Princz-delete`, `Princz-deleteinline`, `Princz-split` and `Princz-readbuffer` in read/complete and every `PrinczDispatcher-*` row, run that store on the dispatch data source the repository README documents ("Faster dispatch commits"): `UseOutboxDispatchSettings(1, OutboxDispatchConnections.Pooled)`, so No Reset On Close and a warm pool of its own, plus `synchronous_commit=off` for `-asynccommit`. Their saving before the clock, the resets and the checks stay on the shared plain source, which `docs/performance/options.md` says never to share with a No Reset On Close source. The Wolverine rows keep their default source. `Princz-plainsource` is the store on the shared plain source, the setup every Princz row had before, as the control for this choice. `Princz-readbuffer` adds `Read Buffer Size=65536` to the dispatch source, so an 8 KB payload fits one read buffer; compare it with `Princz` in the 8 KB read cells. The adapter rows of `endtoend` (`Princz`, `EricksonLopez`, `SlimMessageBus` and `Wolverine` over the MassTransit publisher) stay on the shared source.

The `PrinczDispatcher-p4`, `-p16` and `-p64` rows run the defaults: the dispatcher publishes message by message through its own in-flight window. The `-batch` rows turn on `OutboxOptions.BatchPublish`, so each batch goes to the RabbitMQ publisher's batch path (`IOutboxBatchPublisher`): one channel, sends back to back, confirmations read together. Compare a row with its `-batch` twin to price the batch path in one run. The `PrinczDispatcher-kafka-*` and `-nats-*` rows run the same dispatcher at `-p16` over `KafkaOutboxPublisher` and `NatsOutboxPublisher`; their broker and consumer start with the row and stop after it, so no Kafka or NATS consumer polls while another row is measured.

Every Princz row without `delete` in its name pins `OutboxCompletion.MarkProcessed`, the library default since 0.1.1 (`DeleteMessage` was the default in 0.1.0 only). The pin keeps each cell and every base-against-head comparison measuring what its name says, so `Princz` and `PrinczDispatcher-p16` measure the default. `Princz-delete`, `PrinczDispatcher-p16-delete` and `PrinczDispatcher-p64-delete` measure the opt-in `AddOutboxCompletion(OutboxCompletion.DeleteMessage)`, which is faster at 512 B and about 1.5x slower at 8 KB. `PrinczDispatcher-p16` is the end-to-end row with every shipped default: `PublishParallelism` 16, four channels, message by message, `MarkProcessed`. `benchmarks/Outbox.Gates` requires it and `Princz` for `O3-endtoend` and `O3-complete`; the `delete` rows are supporting checks there.

The read/complete lane (`--storage`) runs payloads of 512 and 8192 bytes. `OUTBOX_COMPARISON_STORAGE_PAYLOADS` (comma-separated byte counts, 1 to 4,194,304, validated as the publisher lane's `OUTBOX_COMPARISON_PAYLOADS`) replaces them, for example `512,2048,8192,65536` for measurement plan A1; the lanes' `environment.json` records the sizes. `benchmarks/Outbox.Gates` judges only 512 and 8192 bytes, so leave the variable unset for a gate run.

`Princz-deleteinline` and `PrinczDispatcher-p16-deleteinline` use the opt-in completion mode. It deletes rows up to 2,000 stored payload bytes and keeps larger rows until retention. The paired completion checks for this mode are separate from the default-row results.

The publisher lane (`--publishers`) takes `OUTBOX_COMPARISON_PUBLISHERS`, a comma-separated list of row-name beginnings (`Confluent.Kafka,Dekaf` runs the two Kafka clients alone, and then only Kafka has to be up); unset, every row runs. Each row runs the real `OutboxDispatcher` over an in-memory store, so it measures the dispatcher's own publish path with no database. Its rows are `MassTransit-confirmed-envelope-p4`, `RabbitMQ.Client-confirmed-raw-p4`, `-p16`, `-p64` (message by message through the dispatcher's in-flight window, that many unconfirmed) and `RabbitMQ.Client-confirmed-raw-batch-p16` (`OutboxOptions.BatchPublish`: one `PublishBatchAsync` per batch of more than one, at most 16 unconfirmed; a batch of one takes the single call), `RabbitMQ.Client-confirmed-raw-zerocopy-p16` and `RabbitMQ.Client-confirmed-raw-zerocopy-batch-p16` (`RabbitMqOutboxPublisherOptions.ZeroCopyBody`: the client sends each body from the batch's memory; the control of each is the row of the same name without `-zerocopy`, which runs just before it), `RabbitMQ.AMQP.Client-confirmed-raw-p16` and `-p64` (`RabbitMqAmqp10OutboxPublisher`: the same queue and the same AMQP 0.9.1 consumer as the `RabbitMQ.Client` rows, published over AMQP 1.0 on one sender link, each message awaiting the broker's outcome; compare them with `RabbitMQ.Client-confirmed-raw-p16` and `-p64`), `RabbitMQ.Client-confirmed-layers-p16` and `-promise-p16` (the ProtoPromise pair, below), then the same shapes for the two newer publishers:

- `Confluent.Kafka-confirmed-raw-p16`, `-batch-p16`, `-p64`: `KafkaOutboxPublisher` at its defaults (acks=all, idempotence, librdkafka's `linger.ms` of 5 ms).
- `Confluent.Kafka-confirmed-raw-linger0-p16`, `-linger0-batch-p16`: `linger.ms` 0, which prices the 5 ms a batch otherwise waits before it is sent.
- `Confluent.Kafka-confirmed-raw-fsync-batch-p16`: a topic with `flush.messages=1` for measuring the cost of waiting for a Kafka disk flush.
- `Dekaf-confirmed-raw-p16`, `-batch-p16`, `-p64`: `KafkaDekafOutboxPublisher` (`Princz.Outbox.Transport.KafkaDekaf`) at its defaults (acks=all, idempotence, Dekaf's linger of 0 ms), on the same kind of topic and with the same Confluent consumer, so only the producing client differs. Compare them with the `Confluent.Kafka-*-linger0-*` rows.
- `Dekaf-confirmed-raw-linger5-p16`, `-linger5-batch-p16`: a linger of 5 ms, librdkafka's default. Compare them with the plain `Confluent.Kafka-confirmed-raw-p16` and `-batch-p16`.
- `Dekaf-confirmed-raw-linger5-fsync-batch-p16`: the pair of the Confluent `-fsync` row, with the same linger of 5 ms.
- `NATS.JetStream-confirmed-raw-p4`, `-p16`, `-batch-p16`, `-p64`: `NatsOutboxPublisher`, a JetStream PubAck per message on one connection.

Each publisher sample in `samples.json` splits its in-window CPU into `UserCpuMicrosecondsPerOperation` and `KernelCpuMicrosecondsPerOperation` (their sum is `CpuMicrosecondsPerOperation`), and carries a `Sample` object read at the sample's edges, outside the allocation windows: wall time, user and kernel CPU, JIT time and methods compiled, collections per generation, GC pause, thread-pool work items, the thread-pool size and lock contentions. A sample with `JitMethods` and `Gen2` both zero is free of tiering and full collections. `OUTBOX_COMPARISON_MIN_WARMUP_SECONDS` (2 to 600) raises the minimum warm-up of every cell; when it is set, a cell's warm-up also waits for a second in which the JIT compiled no method, and its cap becomes the minimum plus 10 s. Unset, the warm-up is unchanged (2 s, then stable throughput, 10 s cap). The publisher lane's `Publish` helper is a pooled state machine in every runtime-async arm (`[RuntimeAsyncMethodGeneration(false)]`), so the arms differ only in the library's lowering inside the measured window; `arm.json` lists the host's builder-attributed methods under `host`, apart from the library's `pooled`.

### The ProtoPromise pair (decision D4)

`RabbitMQ.Client-confirmed-layers-p16` and `RabbitMQ.Client-confirmed-promise-p16` are the end-to-end run that decision D4 of
[the ProtoPromise results](../../docs/performance/protopromise-results-2026-12-02.md) asks for: internal `async Promise`
against the library's pooled `async ValueTask`, on Linux. Both use `LayeredRabbitMqPublisher.cs`, a copy of the RabbitMQ
publisher's per-message slow path that sends every message through two async layers: the publisher's layer awaits the
channel's, which takes the same `SemaphoreSlim(1, 1)` send lock as `RabbitMqConfirmedChannel`, reads the
sequence number, arms a reusable confirm waiter, hands the frames to the client, releases the lock and awaits the confirm
(micro item P03). The two rows differ only there:

- `-layers`: both layers are `async ValueTask` with `PoolingAsyncValueTaskMethodBuilder`, as the library writes them. The
  control.
- `-promise`: both layers are `async Promise` (ProtoPromise, the version in `Directory.Packages.props`), and the publisher
  hands its promise to the dispatcher through `AsValueTask()`, because `IOutboxPublisher` keeps `ValueTask` (D3). The row
  turns on `Promise.Config.AsyncFlowExecutionContextEnabled` before it starts, as the `PromiseFlowingContext` arms of P01
  and P03 do; the library would need it for `Activity.Current` and logger scopes. Nothing else of `Promise.Config` is
  changed.

Everything else is shared: the real `OutboxDispatcher` over the in-memory store, the connection, queue and consumer of the
`RabbitMQ.Client-confirmed-raw-*` rows, four confirmed channels (publisher confirms on, the client's tracking off), 16 in
flight, the payloads. The dispatcher's own per-message method (`PublishAtAsync`) runs at batch size 1 in both rows
unchanged; at batch size 100 its window holds the publisher's `ValueTask` and has no per-message method. The copy has no
wire formats, alone republish, channel replacement, disposal count, or the `traceparent` header and `Headers` the shipped
`ConfirmWaiter.Arm` sets, which both rows would carry alike.

These rows are not the shipped publisher. `RabbitMqOutboxPublisher` first tries a synchronous send
(`RabbitMqConfirmedChannel.TrySend`) and, when nothing had to wait, hands the confirm waiter itself to the dispatcher, so
its usual message runs neither layer. The pair measures the layered path forced for every message, which is the only
place a promise can change anything; `RabbitMQ.Client-confirmed-raw-p16` shows where the shipped code stands.

The flowing switch is process-wide and one-way, so run each row in its own process. In one process `-promise` runs after
`-layers` and the other RabbitMQ rows: a selection in which another RabbitMQ or MassTransit row would run after
`-promise` fails before any broker work, and a non-promise RabbitMQ row fails if the switch is already on. The Kafka and
NATS rows, which run no promise code, may still follow it. `environment.json` records the ProtoPromise version, which of its dlls loaded
(`Release` in a Release build; the package's Debug dll records causality traces and is much slower) and the switch's
state at the end of the run.

On a quiet Linux host (section 5 of
[the measurement plan](../../docs/performance/measurement-plan-2026-12-02.md), or the reserved-cores recipe of
[the evaluation](../../docs/performance/protopromise-evaluation-2026-11-22.md)), ten rounds, one row per process, the
order of the two arms alternating, `--samples 5 --iterations 20` per process as the lane's other paired runs use, a second
`-layers` process per round as the A/A, and the shipped row as the reference. About 40 minutes, estimated from the
warm-ups (2 to 10 s per cell, six cells per process); not timed on such a host.

```bash
docker compose -f benchmarks/compose.yml down -v && docker compose -f benchmarks/compose.yml up -d --wait rabbit
dotnet build benchmarks/Outbox.Comparisons -c Release --artifacts-path artifacts/comparisons -p:RunAnalyzers=false
CMP=artifacts/comparisons/bin/Outbox.Comparisons/release/Outbox.Comparisons.dll
R=$HOME/results/d4-$(date +%Y%m%d-%H%M)
for round in $(seq 1 10); do
  arms="layers promise layers-again raw"
  [ $((round % 2)) -eq 0 ] && arms="promise layers raw layers-again"
  for arm in $arms; do
    OUTBOX_COMPARISON_PUBLISHERS="RabbitMQ.Client-confirmed-${arm%-again}-p16" \
      dotnet $CMP --publishers --samples 5 --iterations 20 --output "$R/round-$round/$arm"
  done
done
```

Each process writes `samples.json` and `environment.json` to `$R/round-<n>/<arm>/`. D4's rule: `-promise` beats `-layers`
in messages per second or bytes per message by more than the spread between `-layers` and `-layers-again`. The repository's
paired-round rule for a dedicated host (`benchmarks/Outbox.Gates/README.md`) is the median of the per-round ratios at least
3% and the promise ahead in 9 of 10 rounds, per cell. No script reads these folders yet. The D8 Ultra profiles belong to
the same host and session.

The `-layers-again` arm is this pair's A/A floor. The floor of the whole comparison on the same host is
`bash benchmarks/remaining-runs.sh aa` (`run-ci.sh` twice with the same build, then `compare_results.py`); run it in the
same session, before or after the rounds, so both floors describe the host the rounds ran on.

Decision D9 removes the ProtoPromise package once D1 and D4 are settled. That removal also covers this project: the
`ProtoPromise` `PackageReference` in `Outbox.Comparisons.csproj`, the promise path of `LayeredRabbitMqPublisher.cs`,
the `Route.Promise` row in `PublisherComparison.cs` and its `protoPromise` block in `environment.json`. `-layers` can stay
as the record of D4's control.

The publisher lane's payloads are 512, 8192 and 51200 bytes. `OUTBOX_COMPARISON_PAYLOADS` (comma-separated byte counts, 1 to 4,194,304) replaces them, for example `262144,1048576` for the `-zerocopy` rows against their controls; sizes above 51,200 B are meant for the RabbitMQ rows and are not part of the CI allocation gate.

Each broker uses one node. Default Kafka and JetStream rows acknowledge without waiting for an fsync. RabbitMQ classic queues can confirm after a write or after the consumer takes the message, without requiring an fsync. The Kafka `-fsync` publisher row varies Kafka's own flush policy. These runs measure confirmation and arrival in the configured topology and establish no cross-broker crash-durability equivalence. [RabbitMQ storage and confirms](https://www.rabbitmq.com/blog/2025/01/17/how-are-the-messages-stored)

Every completed run writes raw per-operation latencies, sample throughput, p95 and process-wide managed allocated bytes per transaction. Producer runs also write a median summary and environment/correctness metadata. Row count, rollback/no-commit and all stored payload checks are outside timed producer samples. Broker delivery identity, duplicate and payload assertions are outside measured operation timing; receiving and waiting for durable completion are part of the measurement. No GC mode changes or forced collections are used in the measured loops.

## Optional user CommandPool candidate

The separate `CommandPool` producer adapter compiles only when `CommandPoolFeed` is explicitly supplied. Current builds default to source `56d4cfdbc9554ef19c27e9a13d076186c349fd16`, packaged locally as `NpgsqlCommandPool.0.1.0-outbox.56d4cfd`, matching the optional storage integration. Historical results below used source `9979822ccca00f96dbf79918b2f375252cea71d7` and package `0.1.0-outbox.9979822`; reproduce that pin with `-p:CommandPoolVersion=0.1.0-outbox.9979822`. These local evaluation packages are not published on NuGet.org. The normal project has no dependency on them.

```powershell
$env:OUTBOX_COMPARISON_LIBRARIES='Princz,PrinczArray,CommandPool'
dotnet run --project benchmarks/Outbox.Comparisons -c Release --artifacts-path "$env:TEMP/outbox-comparison-agent-artifacts" -p:RunAnalyzers=false -p:CommandPoolFeed=C:/path/to/pinned-main/packages -- --samples 5 --iterations 40 --output benchmarks/Outbox.Comparisons/results/commandpool
```

The slot contains one prepared UNNEST command, retained typed lists and one retained open connection, with a shared retention budget of one. The callback creates and commits or rolls back a real transaction. Broken-connection retries are disabled for writes. This retained connection and prepared statement are additional client/server resources and must be considered alongside allocation measurements. The comparison is an integration candidate using that actual pool, not a claim that the existing library automatically uses this outbox schema.
## Retained-memory diagnostic

Run exactly one selected producer per fresh process. Use a different output directory for each library and repetition:

```powershell
$env:OUTBOX_COMPARISON_LIBRARIES='Princz'
dotnet run --project benchmarks/Outbox.Comparisons -c Release --no-build --artifacts-path "$env:TEMP/outbox-comparison-agent-artifacts" -- --retained --iterations 40 --output benchmarks/Outbox.Comparisons/results/retained/Princz-1
```

This separate diagnostic takes full-collection managed-heap snapshots before initialization and after warming all four producer scenarios. Collections occur outside throughput/latency runs. The warm heap includes the live adapter and runtime, serializer, driver and global-pool caches. Process private memory and working set are recorded as host observations; they are not an exact attribution of native bytes to the library. Raw `retained-memory.json` files distinguish this diagnostic from allocated B/op.

## Important measurement limits

- Allocation uses `GC.GetTotalAllocatedBytes(true)` over sequential async operations, including runtime/driver allocations on all threads. It is not retained heap, native memory, process working set, or PostgreSQL/RabbitMQ memory.
- Medians are over independent samples; raw latency arrays and minimum/maximum sample throughput remain available. The host and Docker VM were shared and had measurable throughput variation.
- The schemas retain their native envelopes, indexes, state and PostgreSQL types. Erickson stores JSONB; the compact JSON byte length describes the application input, not identical persisted bytes. Its schema is the upstream 3.0.0 initial table/default partition, trigger and indexes, with an isolated schema name and non-concurrent initial index creation. Monthly partition management is outside this workload.
- `PrinczArray` is the library's default writer (`OutboxWriterMode.Array`, one reusable typed UNNEST insert), so it is the producer row to read as Princz. The row named `Princz` is the Batch writer (`OutboxWriterMode.Batch`), and `PrinczCopy` writes through binary COPY inside the same explicit transaction. The names stay as they were, so base-commit comparisons line up.
- Princz buffers inserts until commit, so disposing a non-committed unit verifies that pending work creates no rows. The other adapters execute an insert and dispose/roll back the transaction. `Wolverine-native-store-batch` takes no caller transaction, so it has no such check. Neither check is a crash-injection test: see [Crash test](#crash-test).
- `CAP` (DotNetCore.CAP 10.0.2) is a producer-lane row only: its storage call (`IDataStorage.StoreMessageAsync`) on the caller's transaction, with the headers its publisher writes. CAP is not started, because its publisher sends from memory right after the commit, which the other producer rows do not do; its delivery is not measured. Its only results are from 2026-11-11: [docs/performance/comparison-2026-11-11.md](../../docs/performance/comparison-2026-11-11.md).
- MassTransit 8.5.12 matches this repository. Wolverine 6.59.1 is pinned for repeatability. Newer stable versions observed on 2026-10-31 were MassTransit 9.2.5 and Wolverine 6.60.0; those versions are not measured here.

See the comparison review for source provenance, adopted contracts, results and the publication-readiness judgment.

## CI

The Latchkey CI workflow `.latchkey/workflows/benchmarks.yml` runs on pull requests that touch the library or this harness, on pushes to `main` that do, weekly and by hand. Latchkey CI does not filter on `paths:`, so its `decide` job (`ci/comparison-decide.sh`) skips the measurement for other changes. `ci/services.sh comparison` starts the PostgreSQL, RabbitMQ, Kafka and NATS containers; the gates job starts only the first two. `run-ci.sh` measures these lanes, each compared across libraries:

| Lane | Operation | Libraries |
| --- | --- | --- |
| `producer` | Saving messages in a transaction | Princz variants, Erickson, Slim, Wolverine, MassTransit, three `Wolverine-native-*` writes |
| `read` | Reading pending rows from the database | Princz, Erickson, Slim, Wolverine, MassTransit replica, `Princz-asynccommit`, `Wolverine-asynccommit`, `Princz-delete` (`OutboxCompletion.DeleteMessage`, the opt-in), `Princz-deleteinline` (`OutboxCompletion.DeleteInline`), `Princz-split` (`OutboxStorageLayout.Split`), `Princz-plainsource` (the store on the shared source, the control for the dispatch source), `Princz-readbuffer` (a 64 KiB read buffer) |
| `complete` | Marking read rows done, or deleting them | Same as `read`. `Princz` marks rows processed (`MarkProcessed`, the default; pinned), which is faster than deleting at 8 KB and slower at 512 B; Erickson, Wolverine and MassTransit delete, so `Princz-delete` is the row that does the same work as they do |
| `process` | Per-message work between reading and publishing, no I/O | Princz at its default parallelism, Erickson, Slim replica, Wolverine, MassTransit |
| `publishers` | Confirmed publishing of stored bytes through the dispatcher, no database | Princz's direct RabbitMQ, MassTransit, Kafka and NATS publishers |
| `endtoend` | Saved rows to publish, complete and consumer arrival, with a read where the row does one | Princz's real dispatcher at parallelism 4, 16 and 64, with the batch path, with async commit and with delete on complete, on the dispatch data source, over Kafka and NATS at parallelism 16, the adapters described above, MassTransit's delivery service, and four `Wolverine-native*` rows |
| `inbox-first`, `inbox-duplicate` | A first delivery and a rejected duplicate | Princz (Npgsql repository, EF Core repository and the consumer), Erickson, Wolverine, MassTransit; SlimMessageBus has no inbox |

These lanes do not measure identical work. Each lane's `environment.json` states its limits, such as claimed versus unclaimed reads, updates versus deletes, confirmed versus unconfirmed publishes, and which MassTransit and Slim rows replay internal steps through public types. Compare the two inbox consumer rows with each other, and the four direct storage rows with each other. `Princz-ef-repository` is the EF Core integration's inbox (`AddInboxServices<OutboxDbContext>`): the same insert as `Princz-repository` in an EF Core transaction, plus `SaveChangesAsync` before the commit; both keep one scope and one context for the run.

## How the comparison stands

The row named `Wolverine` in `endtoend` used to be the only Wolverine row. It is the same adapter as the Erickson and Slim rows: `LoadOutgoingAsync`, a shared sequential MassTransit publisher, then `DeleteOutgoingAsync`. That is not how Wolverine sends, so a ratio against it says nothing about Wolverine's sender. It keeps its name so base-commit comparisons still line up. Use these rows instead:

| Question | Row to compare with `PrinczDispatcher-*` | What still differs |
| --- | --- | --- |
| Same steps with confirms: read, confirmed publish, complete | `Wolverine-native-pass` | One on-demand pass, sent one at a time, and it runs the pass's other steps. It takes no per-row lock, where Princz holds row locks in its open transaction, so the guarantee between competing dispatchers differs. This is the fair row for a polling dispatcher. |
| How fast a message leaves when the process that saved it stays up | `Wolverine-native` | No read and no confirms, so a broker crash can lose a sent message. Any lead here is partly guarantee given up. |
| A hot path with Wolverine's own confirmed mode | `Wolverine-native-confirmed` | No read. Under `ServerlessWithOutbox`, whose flush is a different code path and which also removes local queues and node agents. |
| What giving up dispatch fsyncs buys | `*-asynccommit` against the same row without it | Both sides then forget recent dispatch writes on a crash. `--crash` measures how many. |
| Saving alongside business data, through its real publish API | `Princz*` against `Wolverine-native-publish` and `Wolverine-native-publish-batched` in `producer` | The batched one needs publishes to happen before the transaction is enlisted. |
| Fastest save it offers, without a business transaction | `Wolverine-native-store-batch` | Not an outbox save: it commits alone. Compare it with `PrinczCopy` only for write cost. |

Facts behind this table, read from JasperFx/wolverine at tag `V6.59.1` and JasperFx at `V2.96.2`:

- `RabbitMqSender.SendAsync` awaits `BasicPublishAsync`. `ConnectionMonitor.CreateChannelAsync` turns on confirms and tracking only if `ConfigureChannelCreation` asks or the mode is `ServerlessWithOutbox`. `WolverineRabbitMqChannelOptions` defaults both to false.
- `RabbitMqSender` is not a `BatchedSender`, so `MessageBatchSize` does not apply. `DurableSendingAgent` sends through `RetryBlock.PostAsync`, which runs the send and then the delete inline, one envelope at a time, so a flush returns after its deletes. The delete coalescer batches only concurrent callers, and a single flush has none. Publish and delete are therefore one at a time per flush. `ServerlessWithOutbox` flushes and passes publish one at a time and delete together.
- `MessageContext.PublishAsync` on an enlisted context runs one insert per envelope. Publishing before enlisting and then enlisting writes them through `StoreOutgoingAsync(DbTransaction, Envelope[])`, one round trip of one command holding one insert statement per row. `IMessageOutbox.StoreOutgoingAsync(IReadOnlyList<Envelope>, int)` is the only UNNEST path, and it opens its own connection.
- `RecoverOutgoingMessagesCommand` loads rows with no lock and only then reassigns them, and these commands can overlap. Polling every 10, 50 and 100 ms sent duplicates here, though the source shows the race and not that it was the cause. Slower polling narrows it without closing it. No row measures this background agent, because each operation starts just after a poll, so its latency is the polling interval and subtracting that interval leaves nothing. Use `Wolverine-native-pass`.

The CI report shows no ratio against another library: the rows do not give the same guarantees (the adapters publish one message at a time, MassTransit pays a 10 ms poll delay, and in `read` two adapters write a lease while Princz commits nothing). It reports `read+complete` as one rate instead, because the libraries split that work between the two calls differently. Treat any older "vs others" figure as non-comparable.

### What counts as overtaken (decision O-3)

Some Wolverine rows lead because they give up a guarantee Princz keeps. They are recorded here as by design, not as targets:

- every `*-asynccommit` row: the commit does not wait for the WAL flush, so a PostgreSQL crash can forget recent dispatch writes;
- `Wolverine-native-store-batch` in `producer`: it commits on its own connection, so it is not an outbox save alongside business data;
- `endtoend` at batch 1 against `Wolverine-native`, `Wolverine-native-asynccommit` and `Wolverine-native-confirmed`: the process that saved the rows sends them without reading or claiming them, and `Wolverine-native` also without confirms. Only an in-memory handoff would match that, and it was removed because its P95 was worse.

The targets are `Wolverine` (in `producer`, `read` and `complete`), `Wolverine-store` (inbox), `Wolverine-native-pass` (`endtoend`), and `Wolverine-native-publish` and `Wolverine-native-publish-batched` (`producer`). `benchmarks/Outbox.Gates` judges each target against the default Princz row, round by round: `PrinczArray` in `producer`, `Princz` in `read`, `Princz` (`MarkProcessed`, the default) in `complete`, `PrinczDispatcher-p16` (the shipped defaults) in `endtoend` and `Princz-repository` in the inbox lanes. The `DeleteMessage` rows `Princz-delete` (complete) and `PrinczDispatcher-p16-delete` are supporting checks there. This report does not.

`PrinczDispatcher-*` rows are called directly, so they have no wake-up delay. `*OneTrip` rows set `OutboxOptions.CommitWithInsert`, whose cost is described in [the options page](../../docs/performance/options.md).

## Serialization and compression

```bash
dotnet Outbox.Comparisons.dll --serialization --samples 3 --iterations 20 --output artifacts/serialization
```

This is not in `run-ci.sh`. It saves and dispatches one structured event in each storage format and writes each format's size and decode rate to `footprint.json`. Compare within one run, and read the spread of the `json`, `json-column-lz4` and `json-column-uncompressed` rows at 512 B as the noise floor, because they store identical bytes there. It leaves the column at PostgreSQL's defaults when it finishes.

## Crash test

```bash
dotnet Outbox.Comparisons.dll --crash --postgres-container outbox-comparisons-pg --rounds 5 --output artifacts/crash
```

This is not in `run-ci.sh`, because it kills its database. `--postgres-container` must name the container behind `OUTBOX_COMPARISON_CONNECTION`, and the run checks that `pg_postmaster_start_time` changed after each kill. Each round runs three times: dispatch at `synchronous_commit=on` with a saver, at `off` with a saver, and at `off` with no saver, which is the backlog drain async commit is meant for:

1. Seed 40,000 rows durably.
2. Run, where the row has one, a durable saver through real units of work, recording each id only after `CommitAsync` returned, and a real `OutboxDispatcher` at its defaults with a no-op publisher, recording each id handed to it and each confirmed id once `IOutboxReadBatch.SaveAsync`, the commit, has returned.
3. After 10,000 acknowledged completions, `docker kill -s KILL` the container, `docker start` it and wait until it accepts connections and has left recovery.
4. Count acknowledged saves missing, rows handed to the publisher that are gone, and acknowledged completions forgotten (`processed_on_utc` null).

`crash.json` holds per-round numbers and a summary and is rewritten after every round. The run fails if an acknowledged save or a handed row is missing, or if `synchronous_commit=on` forgot a completion, after writing that round. Forgotten completions under `off` are the expected cost: those messages are published again.

Every wait is bounded. The counts have limits, also in `crash.json`: killing the processes spares the operating system, so what PostgreSQL wrote without an fsync survives, and a power loss could lose more. The durable saver's commits also flush earlier async commits, so the rounds with a saver are a floor; read the no-saver rounds for the cost. A no-op publisher runs dispatch faster than a real broker would, so a real dispatcher forgets fewer completions per crash.

On a pull request the base commit is measured first on the same runner, and `compare_results.py` compares the two runs:

- **Invalid run:** a lane that did not finish fails the job.
- **Allocations:** a rise in this repository's allocations past the limits at the top of `compare_results.py` fails the job, if it reproduces when both commits are measured again. Each cell on either side uses its lowest sample. Where the base commit's two lowest samples are further apart than the limit, nothing confirms its lowest, and the rise is a warning: the 8 KB read cells allocate by how many payload reads wait for the socket.
- **Broken base:** if the base commit cannot be measured, the job fails unless a commit message of the pull request carries the marker `[benchmark-base-broken]` (Latchkey CI cannot read labels).
- **Accepted allocation increase:** with the marker `[benchmark-allocation-accepted]` in a commit message of the pull request (under GitHub Actions, a commit after the measured base commit), `ci/comparison-report.sh` passes `--allocation-accepted`: allocation regressions are reported as warnings and the job passes (no recheck runs). An incomplete or invalid run still fails.
- **Throughput:** this is reported beside the base commit's value and never fails the job or warns. Four local runs of identical code moved it too far for any useful rule, so measure repeat runs on GitHub's runners before adding one.

Pushes to `main` and the weekly run report without comparing. The job log and the `comparison-results` artifact on the run page (kept 7 days) hold the report and raw samples. The retained-memory and CommandPool lanes do not run in CI.

To run the same steps locally against the containers above:

```bash
bash benchmarks/Outbox.Comparisons/run-ci.sh artifacts/comparison-results
```

```bash
python3 benchmarks/Outbox.Comparisons/compare_results.py artifacts/comparison-results artifacts/comparison-results/report.md
```

## Frozen final run and publisher replacement

After production tests finish, run all lanes sequentially from one Release build:

```powershell
./scripts/Build-CommandPoolPackage.ps1
./benchmarks/Outbox.Comparisons/run-final-comparisons.ps1 -CommandPoolFeed "$PWD/artifacts/local-packages"
```

The runner saves source/assembly hashes, five producer samples of 40 operations,
three fresh-process retained-memory observations per producer, five broker samples
of 20 operations, and a separate publisher-only replacement comparison. The producer
and optional adapter dependencies resolve Npgsql 10.0.3 through their package graph;
the default library/test graph pins 10.0.0. No other tests or benchmarks should run
concurrently. It uses only the dedicated databases and broker above. It selects rows by name, so it does not measure the `Wolverine-native*` or `*-asynccommit` rows.

Run just the publisher comparison with `--publishers --samples 5 --iterations 20`.
It measures already stored compact JSON through confirmed publication and consumer
arrival, with concurrency four, 512/8192/51200-byte input and batches 1/100. The direct
RabbitMQ route uses a raw JSON receiver; the MassTransit route uses its normal
envelope and consumer pipeline. PostgreSQL and initial serialization are excluded.
Managed allocation includes producer and consumer. This is a transport-contract
replacement measurement, not an identical-wire benchmark. Override the direct URI
with `OUTBOX_COMPARISON_AMQP` (an `amqp://` URI); the MT route uses the RabbitMQ setting
above. The runner's `publishers-final` results retain all five samples and validation.

The saved publisher results were refreshed after the independent review's closed
channel recovery fix, without rerunning unchanged writer/store lanes:

```powershell
./benchmarks/Outbox.Comparisons/run-publisher-comparison.ps1 -CommandPoolFeed "$PWD/artifacts/local-packages"
```

That runner records its own source and assembly hashes under `publishers-final`.
Producer/broker manifests identify the earlier verified writer/storage build. The
later production change affects only direct publisher recovery; those two lanes use
the normal MassTransit publisher and unchanged writer/store source.

