using System.Buffers;
using CommunityToolkit.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.ObjectPool;

namespace Princz.Outbox.Serialization
{
    public sealed class SystemTextJsonOutboxSerializer(JsonSerializerOptions jsonSerializerOptions) : IOutboxSerializer
    {
        public const string ContentType = "application/json";
        public string GetContentType(ReadOnlySpan<byte> data) => ContentType;

        private static readonly JsonWriterOptions DefaultWriterOptions = new()
        {
            Indented = false,
            SkipValidation = true
        };
        private static readonly ObjectPool<Utf8JsonWriter> Writers = new DefaultObjectPool<Utf8JsonWriter>(new WriterPolicy());

        public object? Deserialize(ReadOnlySpan<byte> data, Type type)
        {
            return JsonSerializer.Deserialize(data, type, jsonSerializerOptions);
        }

        public byte[] Serialize<T>(T outboxMessagePayload)
        {
            return JsonSerializer.SerializeToUtf8Bytes(outboxMessagePayload, jsonSerializerOptions);
        }

        public void Serialize<T>(T outboxMessagePayload, IBufferWriter<byte> bufferWriter)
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
        }

        public byte[] Serialize(object message, Type type)
        {
            return JsonSerializer.SerializeToUtf8Bytes(message, type, jsonSerializerOptions);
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
