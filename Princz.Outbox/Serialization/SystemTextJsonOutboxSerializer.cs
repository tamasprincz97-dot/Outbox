using System.Buffers;
using CommunityToolkit.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.ObjectPool;

namespace Princz.Outbox.Serialization
{
    public sealed class SystemTextJsonOutboxSerializer(JsonSerializerOptions jsonSerializerOptions) : IOutboxSerializer
    {
        public const string ContentType = OutboxContentTypes.Json;
        public OutboxContentFormat Format => OutboxContentFormat.Json;


        private static readonly JsonWriterOptions DefaultWriterOptions = new()
        {
            Indented = false,
            SkipValidation = true
        };
        private static readonly ObjectPool<Utf8JsonWriter> Writers = new DefaultObjectPool<Utf8JsonWriter>(new WriterPolicy());

        public object? Deserialize(ReadOnlySpan<byte> data, Type type, OutboxContentFormat format, OutboxContentEncoding encoding)
        {
            if (format != OutboxContentFormat.Json || encoding != OutboxContentEncoding.None)
                ThrowHelper.ThrowInvalidDataException($"The JSON serializer cannot read content stored as {format}/{encoding}.");
            return JsonSerializer.Deserialize(data, type, jsonSerializerOptions);
        }

        public OutboxSerializedContent Serialize<T>(T outboxMessagePayload)
        {
            return new(JsonSerializer.SerializeToUtf8Bytes(outboxMessagePayload, jsonSerializerOptions), OutboxContentEncoding.None);
        }

        public OutboxContentEncoding Serialize<T>(T outboxMessagePayload, IBufferWriter<byte> bufferWriter)
        {
            var jsonWriter = Writers.Get();
            try
            {
                jsonWriter.Reset(bufferWriter);
                JsonSerializer.Serialize(jsonWriter, outboxMessagePayload, jsonSerializerOptions);
            }
            finally
            {
                Writers.Return(jsonWriter);
            }
            return OutboxContentEncoding.None;
        }

        public OutboxSerializedContent Serialize(object message, Type type)
        {
            return new(JsonSerializer.SerializeToUtf8Bytes(message, type, jsonSerializerOptions), OutboxContentEncoding.None);
        }

        private sealed class WriterPolicy : PooledObjectPolicy<Utf8JsonWriter>
        {
            public override Utf8JsonWriter Create() => new(ParkingBuffer.Instance, DefaultWriterOptions);

            public override bool Return(Utf8JsonWriter writer)
            {
                // Release the caller's destination and discard any partial converter state.
                try
                {
                    writer.Reset(ParkingBuffer.Instance);
                    return true;
                }
                catch (ObjectDisposedException)
                {
                    return false;
                }
            }
        }

        private sealed class ParkingBuffer : IBufferWriter<byte>
        {
            public static readonly ParkingBuffer Instance = new();
            public void Advance(int count) => ThrowHelper.ThrowInvalidOperationException("The parked JSON writer cannot be written to.");
            public Memory<byte> GetMemory(int sizeHint = 0) => ThrowHelper.ThrowInvalidOperationException<Memory<byte>>("The parked JSON writer cannot be written to.");
            public Span<byte> GetSpan(int sizeHint = 0)
            {
                ThrowHelper.ThrowInvalidOperationException("The parked JSON writer cannot be written to.");
                return default;
            }
        }
    }
}
