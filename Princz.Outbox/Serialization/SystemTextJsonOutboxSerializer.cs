using System.Buffers;
using System.Text.Json;

namespace Princz.Outbox.Serialization
{
    public class SystemTextJsonOutboxSerializer(JsonSerializerOptions jsonSerializerOptions) : IOutboxSerializer
    {
        private static readonly JsonWriterOptions DefaultWriterOptions = new()
        {
            Indented = false,
            SkipValidation = true
        };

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
            using var jsonWriter = new Utf8JsonWriter(bufferWriter, DefaultWriterOptions);
            JsonSerializer.Serialize(jsonWriter, outboxMessagePayload, jsonSerializerOptions);
        }

        public byte[] Serialize(object message, Type type)
        {
            return JsonSerializer.SerializeToUtf8Bytes(message, type, jsonSerializerOptions);
        }
    }
}
