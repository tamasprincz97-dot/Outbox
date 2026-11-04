# Optional MessagePack serializer

Reference this project explicitly; the package ID is `Princz.Outbox.MessagePack`. This change does not publish a NuGet package.

Use `AddMessagePackOutboxSerializer(useLz4: true, legacySerializer: originalSerializer)` before registering another serializer. Message types need MessagePack contracts or suitable resolver options. Default decoding uses MessagePack's untrusted-data security settings.

New stored payloads begin with `PBOXMPK\0`, version byte `1`, and compression byte `0` (plain) or `1` (LZ4 block array). Both formats remain readable regardless of the current write setting. Existing unmarked rows require their original serializer as the explicit fallback. Unknown versions/compression values are rejected.

The MassTransit publisher deserializes the stored representation and sends its normal transport envelope. The direct RabbitMQ publisher sends the stored representation itself; its consumers must use the matching decoder and legacy fallback. Configure its ContentType as `MessagePackOutboxSerializer.ContentType`.

See [options and migration details](../../docs/performance/options.md). Compression is workload dependent; measure both real payloads and high-entropy data before selecting it.
