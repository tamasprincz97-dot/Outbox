# Optional Zstandard dictionary encoding

Reference this package explicitly; the package ID is `Princz.Outbox.Compression.Zstd` (depends on `ZstdSharp.Port`). Applications that do not reference it do not get the dependency. It is published with the other Princz.Outbox packages, at the same version, and requires the Princz.Outbox packages it depends on at exactly that version.

`ZstdDictionaryOutboxSerializer` wraps a serializer that writes plain content and compresses every payload with Zstandard level 3 and a trained dictionary. It supports four payload formats:

| Inner serializer | Stored format | content-type |
| --- | --- | --- |
| `new MemoryPackOutboxSerializer()` | `MemoryPack` (3) | `application/x-memorypack` |
| `new MessagePackOutboxSerializer()` | `MessagePack` (2) | `application/x-msgpack` |
| `new MessagePackOutboxSerializer(resolver: MessagePackOutboxResolver.Native)` | `MessagePackNative` (5) | `application/x-msgpack-native` |
| `new SystemTextJsonOutboxSerializer(options)` | `Json` (1) | `application/json` |

A message with a `[Message]` name, which `Princz.Messaging` sends and receives, needs the JSON one inside. MassTransit and Wolverine wire formats refuse compressed rows.

Rows store `content_encoding = 2` (`OutboxContentEncoding.ZstdDictionary`) and the direct RabbitMQ publisher sends `content-encoding: x-zstd-dictionary`. The inner serializer must not compress (leave MessagePack's `useLz4` off). Rows of any other encoding, for example plain rows written before zstd was enabled, are passed to the inner serializer unchanged.

```csharp
var current = File.ReadAllBytes("outbox-v2.zdict");
var previous = File.ReadAllBytes("outbox-v1.zdict");
var serializer = new ZstdDictionaryOutboxSerializer(new MemoryPackOutboxSerializer(), current, [previous]);
services.AddSingleton<IOutboxSerializer>(serializer);
// or: services.AddZstdDictionaryOutboxSerializer(new MemoryPackOutboxSerializer(), current, [previous]);
```

## Dictionaries

Every zstd frame header carries the id of the dictionary that compressed it. New rows always use the current dictionary; a read picks the dictionary by the frame's id from the current and previous dictionaries. A frame whose id is not registered fails with `InvalidDataException` naming the id. A dictionary without an id (raw content, not trained) is rejected at construction, as are two dictionaries with the same id.

- Train offline on real payloads: a few thousand plain payloads of the production event mix, serialized with the same inner serializer. `ZstdOutboxDictionaries.Train(serializer, events)` serializes and trains; `ZstdOutboxDictionaries.Train(samples)` trains on bytes you already have, for example the `content` of plain rows. The default maximum size is 110 KiB; about a tenth to a hundredth of the sample bytes works well.
- Ship the dictionary file with the application and version it (`outbox-v1.zdict`, `outbox-v2.zdict`). Never change a file in place.
- To rotate: make the new file current and keep the old one as previous, in every producer, dispatcher and consumer, until no row or message in flight uses it (after retention and the broker's queues have drained). Deploy readers with the new dictionary registered before any writer makes it current.
- Consumers need the same dictionaries: a direct RabbitMQ consumer decodes by the headers (`OutboxContentTypes.TryGetFormat(contentType)`, `OutboxContentTypes.TryGetEncoding(contentEncoding)`, then `serializer.DeserializeMemory(body, type, format, encoding)`). With `MassTransitOutboxPublisher` the dispatcher decodes the row and MassTransit sends its normal envelope, so consumers need nothing.

`Compressor` and `Decompressor` are not thread-safe; the serializer rents them from pools (one per dictionary for decompressors), so one instance serves every thread. A frame that declares more than `maxDecompressedBytes` (default 16 MiB) is rejected.
