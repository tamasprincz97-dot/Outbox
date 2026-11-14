using System.Buffers;
using CommunityToolkit.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.ObjectPool;

namespace Princz.Outbox
{
    public sealed class SystemTextJsonOutboxSerializer(JsonSerializerOptions jsonSerializerOptions) : IOutboxSerializer
    {
        public const string ContentType = OutboxContentTypes.Json;
        public OutboxContentFormat Format => OutboxContentFormat.Json;


        private readonly JsonSerializerOptions _options = jsonSerializerOptions;

        // The writer's options win over the serializer options for escaping and indentation, so they come from them: the buffer
        // path then writes the same bytes as SerializeToUtf8Bytes. One pool per instance, because each has its own options.
        private readonly ObjectPool<Utf8JsonWriter> _writers = new DefaultObjectPool<Utf8JsonWriter>(new WriterPolicy(new JsonWriterOptions
        {
            Encoder = jsonSerializerOptions.Encoder,
            Indented = jsonSerializerOptions.WriteIndented,
            IndentCharacter = jsonSerializerOptions.IndentCharacter,
            IndentSize = jsonSerializerOptions.IndentSize,
            NewLine = jsonSerializerOptions.NewLine,
            MaxDepth = jsonSerializerOptions.MaxDepth,
            SkipValidation = true,
        }));

        public object? Deserialize(ReadOnlySpan<byte> data, Type type, OutboxContentFormat format, OutboxContentEncoding encoding)
        {
            if (format != OutboxContentFormat.Json || encoding != OutboxContentEncoding.None)
                ThrowHelper.ThrowInvalidDataException($"The JSON serializer cannot read content stored as {format}/{encoding}.");
            return JsonSerializer.Deserialize(data, type, _options);
        }

        public OutboxSerializedContent Serialize<T>(T outboxMessagePayload)
        {
            return new(JsonSerializer.SerializeToUtf8Bytes(outboxMessagePayload, _options), OutboxContentEncoding.None);
        }

        public OutboxContentEncoding Serialize<T>(T outboxMessagePayload, IBufferWriter<byte> bufferWriter)
        {
            var jsonWriter = _writers.Get();
            try
            {
                jsonWriter.Reset(bufferWriter);
                JsonSerializer.Serialize(jsonWriter, outboxMessagePayload, _options);
            }
            finally
            {
                _writers.Return(jsonWriter);
            }
            return OutboxContentEncoding.None;
        }

        public OutboxSerializedContent Serialize(object message, Type type)
        {
            return new(JsonSerializer.SerializeToUtf8Bytes(message, type, _options), OutboxContentEncoding.None);
        }

        public OutboxContentEncoding Serialize(object message, Type type, IBufferWriter<byte> bufferWriter)
        {
            var jsonWriter = _writers.Get();
            try
            {
                jsonWriter.Reset(bufferWriter);
                JsonSerializer.Serialize(jsonWriter, message, type, _options);
            }
            finally
            {
                _writers.Return(jsonWriter);
            }
            return OutboxContentEncoding.None;
        }

        private sealed class WriterPolicy(JsonWriterOptions options) : PooledObjectPolicy<Utf8JsonWriter>
        {
            public override Utf8JsonWriter Create() => new(ParkingBuffer.Instance, options);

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
