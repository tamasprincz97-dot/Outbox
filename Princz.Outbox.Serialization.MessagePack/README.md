# Optional MessagePack serializer

Reference this package explicitly; the package ID is `Princz.Outbox.Serialization.MessagePack`. It is published with the other Princz.Outbox packages, at the same version, and requires the Princz.Outbox packages it depends on at exactly that version.

For direct RabbitMQ publishing, use `AddRabbitMqOutboxSerializer()`. It writes plain MessagePack by default (LZ4 is opt-in), supports public POCOs without attributes, and reads existing JSON using `JsonSerializerDefaults.Web`. Decoding uses MessagePack's untrusted-data security settings. Pass your original serializer as `legacySerializer` if existing rows use custom JSON options or another representation.

```csharp
services.AddRabbitMqOutboxSerializer();
```

If constructing the publisher before building the host, use the equivalent factory and register the same instance for the producer:

```csharp
var serializer = MessagePackOutboxSerializer.CreateRabbitMqDefault();
services.AddSingleton<IOutboxSerializer>(serializer);
var publisher = await RabbitMqOutboxPublisher.CreateAsync(connection,
    new RabbitMqOutboxPublisherOptions
    {
        RoutingKey = "events",
        Serializer = serializer
    });
services.AddSingleton<IOutboxPublisher>(_ => publisher);
// Register the remaining outbox services, then build the host.
```

The publisher factory registration lets DI dispose it asynchronously; dispose it before the caller-owned connection. The caller also owns topology. If an application already selects its serializer through DI, pass that resolved instance to the publisher options using its existing asynchronous startup pattern. Compression is opt-in: with `useLz4: true`, LZ4 is applied per payload only when the serialized body is at least `lz4MinBytes` (default 1024). Plain is the default because high-entropy payloads measured slower compressed (8 KB: 3,207 msg/s plain against 2,438 with LZ4); turn LZ4 on for repetitive text. Register one serializer: with an `AddSystemTextJsonSerializer(...)` or `AddMemoryPackSerializer()` already registered, the helper throws; MemoryPack event types need their generated contracts.

The RabbitMQ default uses MessagePack's built-in `SequencePool` with `ArrayPool<byte>.Shared` for scratch buffers. This avoids repeated large UTF-8 and decompression-buffer allocations while retaining more reusable memory. The sequence-object cache holds up to twice the processor count; the shared runtime array pool has its own retention and trimming policy. Explicit MessagePack options keep their supplied pool. The lower-level constructor and registration retain their existing defaults.

The existing `AddMessagePackOutboxSerializer(useLz4: true, legacySerializer: originalSerializer)` keeps its original contract-based resolver and explicit legacy-fallback behavior. Message types need MessagePack contracts or suitable resolver options when using that lower-level registration.

New rows store the format and the compression in the row itself: `content_format = 2` (MessagePack) and `content_encoding = 0` (plain) or `1` (LZ4 block array). The body carries no outbox header, so any MessagePack reader decodes it (with LZ4 block-array decompression when the encoding is 1). Both columns are `NOT NULL` with no default, so every row says what it is; rows of another format (for example still pending after a serializer change) go to the `legacySerializer` fallback. Unknown encodings are rejected.

The MassTransit publisher deserializes the stored representation and sends its normal transport envelope. The direct RabbitMQ publisher sends the stored representation itself; its consumers must use the matching decoder. The publisher sets each message's headers from its row: new MessagePack rows are sent as `content-type: application/x-msgpack`, with `content-encoding: x-msgpack-lz4blockarray` when compressed. Passing `Serializer` maps custom formats (1000 and above). Omit an explicit `ContentType` override when several representations are present.

## Resolver: Standard or Native

`resolver: MessagePackOutboxResolver.Standard` (the default) writes with the options' resolver (`StandardResolver`, with its source-generated formatters, unless you pass options) and stores `content_format = 2`, `content-type: application/x-msgpack`: any MessagePack reader decodes it.

`resolver: MessagePackOutboxResolver.Native` puts `NativeGuidResolver`, `NativeDecimalResolver` and `NativeDateTimeResolver` ahead of that resolver. Guid, decimal and DateTime are written as their .NET memory layout, which is smaller and faster, but the output is .NET-only and little-endian-only: a reader in another language, or on a big-endian machine, cannot decode it. Rows store `content_format = 5` (`MessagePackNative`) and are sent as `content-type: application/x-msgpack-native`, so a reader knows which resolver to use. Every `MessagePackOutboxSerializer` reads both formats, whatever it writes.

For Zstandard with a trained dictionary over either resolver (or MemoryPack), see the [Zstd integration](../Princz.Outbox.Compression.Zstd/README.md).

See [options and migration details](../docs/performance/options.md). Compression is workload dependent; measure both real payloads and high-entropy data before selecting it.
