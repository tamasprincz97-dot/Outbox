# Codec comparison

Arms and what they measure (2026-12-02; before this date the `-lz4` arms skipped LZ4 below 1,024 serialized bytes, and from 21d0b89 `contractless-lz4-pooled` measured plain MessagePack):

| Arm | Serializer | Encoding |
| --- | --- | --- |
| `messagepack`, `contractless` | `MessagePackOutboxSerializer(useLz4: false)`, indexed or contractless DTO | plain |
| `messagepack-lz4`, `contractless-lz4` | `useLz4: true, lz4MinBytes: 0`, MessagePack's default scratch pool | LZ4 at every size |
| `contractless-lz4-pooled` | `AddRabbitMqOutboxSerializer(useLz4: true, lz4MinBytes: 0)`: the RabbitMQ defaults' shared-array-pool scratch | LZ4 at every size |
| `rabbitmq-default` | `AddRabbitMqOutboxSerializer()`, exactly the library default | plain |
| `rabbitmq-lz4` | `AddRabbitMqOutboxSerializer(useLz4: true)`, default `lz4MinBytes` 1,024 | plain below 1,024 serialized bytes, LZ4 from there |

`contractless-lz4` is the paired control for `contractless-lz4-pooled`: they differ only in the scratch pool. Each process checks the encoding its arm wrote and fails if it differs from the table; results record it as `encoding`. Later runs record whole-process live managed bytes after collection, with codec/output buffers still rooted. This is a retention tradeoff measure, not an attribution of exact pool bytes or peak memory. Use `--minimum-ms 1000` for longer CPU phases; short phase timings are diagnostic and cannot be added to predict round-trip time.

This compares warmed generic `IBufferWriter<byte>` producer serialization and runtime-type `ReadOnlyMemory<byte>` consumer decoding. JSON uses the production reusable writer, with separate reflection and generated-context controls. MemoryPack and indexed MessagePack use the same attributed DTO. Contractless MessagePack uses an ordinary unannotated DTO with the same property values. This distinction matters: MemoryPack requires generated formatters; an ordinary existing event cannot silently switch to that format.

Every case verifies the complete decoded GUID, number and text. The runner defaults to reference JSON bodies of 512 B, 1, 2, 4, 8, 12 and 16 KiB, using repeated `x` or deterministic base64url text. All codecs get the same event, and reports include both reference JSON bytes and the actual encoded body bytes. Use `--json-bytes` to select a subset or `--chars 512,8192,131072` to reproduce the historical text-length grid. The `json-generated` arm uses Outbox's startup context registration API. MessagePack bodies carry no envelope. The encoding travels beside the body as `content_encoding` does for stored rows. `micro` reuses a pooled destination and reports encoding, decoding and round-trip time/allocation separately. Each phase runs for at least 200 ms after 250 ms of encode/decode warmup, and preserves its actual operation count.

`broker` includes serialization, production `RabbitMqOutboxPublisher`, four shared confirmation-enabled channels, bounded 32-publisher concurrency and consumer decoding. Every delivery verifies all decoded fields, unique header identity, content type, `content_encoding` (the publisher receives the encoding the serializer returned) and persistence; the first delivery of each phase also verifies exact wire bytes. Keeping that extra wire comparison outside the remaining deliveries avoids favoring compression through benchmark verification work. It uses a dedicated durable classic queue, persistent mandatory sends, awaited confirmations and consumer acknowledgements. The queue is deleted after the run. Database work is excluded. Broker allocation includes identity and receipt bookkeeping and the RabbitMQ client, so it is not a serializer-only allocation figure. All worker buffers remain owned until their awaited publish completes.

```sh
source /workspace/.outbox-environment/activate.sh
dotnet build benchmarks/Outbox.CodecComparison -c Release -m:1 -nodeReuse:false -p:RunAnalyzers=false -p:UseSharedCompilation=false
python3 benchmarks/Outbox.CodecComparison/run-comparison.py \
  --binary benchmarks/Outbox.CodecComparison/bin/Release/net10.0/Outbox.CodecComparison.dll \
  --mode micro --samples 3 --json-bytes 512,2048,4096,8192,16384 \
  --codecs json,json-generated,messagepack,messagepack-lz4 --output artifacts/codec-streaming/micro
python3 benchmarks/Outbox.CodecComparison/run-comparison.py \
  --binary benchmarks/Outbox.CodecComparison/bin/Release/net10.0/Outbox.CodecComparison.dll \
  --mode broker --samples 3 --json-bytes 4096,8192 --concurrency 16 \
  --codecs json,json-generated,messagepack,messagepack-lz4 --output artifacts/codec-streaming/broker
```

Set `OUTBOX_COMPARISON_AMQP` for a dedicated benchmark broker (default: existing local test endpoint on port 55672). Run builds/tests separately from measurements. The runner shuffles every repetition, uses a fresh process per cell, hashes source/binaries and records all samples, medians and ranges. The measurements describe this workload and machine; no format wins universally across serialization CPU, compressibility, payload size and compatibility.
