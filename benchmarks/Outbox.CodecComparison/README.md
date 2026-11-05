# Codec comparison

`contractless-lz4-pooled` uses the actual `AddRabbitMqOutboxSerializer()` default; `contractless-lz4` retains the original MessagePack scratch pool as its paired control. Later runs record whole-process live managed bytes after collection, with codec/output buffers still rooted. This is a retention tradeoff measure, not an attribution of exact pool bytes or peak memory. Use `--minimum-ms 1000` for longer CPU phases; short phase timings are diagnostic and cannot be added to predict round-trip time.

This compares warmed generic `IBufferWriter<byte>` producer serialization and runtime-type `ReadOnlyMemory<byte>` consumer decoding. JSON uses the production reusable writer, with separate reflection and generated-context controls. MemoryPack and indexed MessagePack use the same attributed DTO. Contractless MessagePack uses an ordinary unannotated DTO with the same property values. This distinction matters: MemoryPack requires generated formatters; an ordinary existing event cannot silently switch to that format.

Every case verifies the complete decoded GUID, number and text. Payloads contain 512, 8192 or 131072 text characters, either repeated `x` or deterministic random base64. Entropy cases expose compression costs and savings. The MessagePack codecs include their production version envelope. `micro` reuses a pooled destination and reports encoding, decoding and round-trip time/allocation separately. Each phase runs for at least 200 ms after 250 ms of encode/decode warmup, and preserves its actual operation count.

`broker` includes serialization, production `RabbitMqOutboxPublisher`, four shared confirmation-enabled channels, bounded 32-publisher concurrency and consumer decoding. Every delivery verifies all decoded fields, unique header identity, content type and persistence; the first delivery of each phase also verifies exact wire bytes. Keeping that extra wire comparison outside the remaining deliveries avoids favoring compression through benchmark verification work. It uses a dedicated durable classic queue, persistent mandatory sends, awaited confirmations and consumer acknowledgements. The queue is deleted after the run. Database work is excluded. Broker allocation includes identity and receipt bookkeeping and the RabbitMQ client, so it is not a serializer-only allocation figure. All worker buffers remain owned until their awaited publish completes.

```sh
source /workspace/.outbox-environment/activate.sh
dotnet build benchmarks/Outbox.CodecComparison -c Release -m:1 -nodeReuse:false -p:RunAnalyzers=false -p:UseSharedCompilation=false
python3 benchmarks/Outbox.CodecComparison/run-comparison.py \
  --binary benchmarks/Outbox.CodecComparison/bin/Release/net10.0/Outbox.CodecComparison.dll \
  --mode micro --samples 3 --output artifacts/codec-streaming/micro
python3 benchmarks/Outbox.CodecComparison/run-comparison.py \
  --binary benchmarks/Outbox.CodecComparison/bin/Release/net10.0/Outbox.CodecComparison.dll \
  --mode broker --samples 3 --output artifacts/codec-streaming/broker
```

Set `OUTBOX_COMPARISON_AMQP` for a dedicated benchmark broker (default: existing local test endpoint on port 55672). Run builds/tests separately from measurements. The runner shuffles every repetition, uses a fresh process per cell, hashes source/binaries and records all samples, medians and ranges. The measurements describe this workload and machine; no format wins universally across serialization CPU, compressibility, payload size and compatibility.
