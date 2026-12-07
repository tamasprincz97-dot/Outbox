using System.Buffers;
using System.Text.Json;
using MessagePack;
using MessagePack.Resolvers;
using Microsoft.Extensions.DependencyInjection;
using Princz.Outbox.Serialization.MessagePack;
using Xunit;
using Princz.Outbox.Serialization.MemoryPack;

namespace Princz.Outbox.Test.TestCases;

public class MessagePackOutboxTests
{
    public sealed class PlainEvent : IOutboxEvent
    {
        public Guid OutboxMessageId { get; set; }
        public string Text { get; set; } = "";
        public int Count { get; set; }
    }

    [MessagePackObject]
    public sealed class Event : IOutboxEvent
    {
        [Key(0)] public Guid OutboxMessageId { get; set; }
        [Key(1)] public string Text { get; set; } = "";
    }

    private const OutboxContentFormat MessagePack = OutboxContentFormat.MessagePack;

    /// <summary>Every serialize overload of <paramref name="serializer"/> for <paramref name="message"/>.</summary>
    private static OutboxSerializedContent[] AllOverloads<T>(IOutboxSerializer serializer, T message)
    {
        var buffer = new ArrayBufferWriter<byte>();
        var encoding = serializer.Serialize(message, buffer);
        var runtimeBuffer = new ArrayBufferWriter<byte>();
        var runtimeEncoding = serializer.Serialize(message!, typeof(T), runtimeBuffer);
        return [serializer.Serialize(message), serializer.Serialize(message!, typeof(T)), new(buffer.WrittenSpan.ToArray(), encoding),
            new(runtimeBuffer.WrittenSpan.ToArray(), runtimeEncoding)];
    }

    [Fact]
    public async Task RabbitMqDefault_SupportsPlainPocosAndJsonRowsAcrossSerializationOverloads()
    {
        var services = new ServiceCollection();
        services.AddRabbitMqOutboxSerializer();
        await using var provider = services.BuildServiceProvider();
        var serializer = provider.GetRequiredService<IOutboxSerializer>();
        Assert.IsType<MessagePackOutboxSerializer>(serializer);
        Assert.Equal(MessagePack, serializer.Format);
        var message = new PlainEvent { OutboxMessageId = OutboxMessageIds.New(), Text = new string('x', 8192), Count = 42 };
        var legacy = new SystemTextJsonOutboxSerializer(new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var rows = AllOverloads(serializer, message).Select(row => (row.Content, MessagePack, row.Encoding))
            .Append((legacy.Serialize(message).Content, OutboxContentFormat.Json, OutboxContentEncoding.None));
        foreach (var (bytes, format, encoding) in rows)
        {
            // Plain by default: compression is opt-in.
            Assert.Equal(OutboxContentEncoding.None, encoding);
            var result = Assert.IsType<PlainEvent>(serializer.DeserializeMemory(bytes, typeof(PlainEvent), format, encoding));
            Assert.Equal(message.OutboxMessageId, result.OutboxMessageId);
            Assert.Equal(message.Text, result.Text);
            Assert.Equal(message.Count, result.Count);
            Assert.IsType<PlainEvent>(serializer.Deserialize(bytes, typeof(PlainEvent), format, encoding));
        }
        Assert.Equal(OutboxContentTypes.MessagePack, serializer.GetContentType(MessagePack));
        Assert.Equal(SystemTextJsonOutboxSerializer.ContentType, serializer.GetContentType(OutboxContentFormat.Json));
    }

    [Fact]
    public void SerializerRegistrations_ThrowWhenAnotherSerializerIsRegistered()
    {
        // A second serializer was ignored before, so the writers stored the first one's format without a word.
        var services = new ServiceCollection();
        services.AddSystemTextJsonSerializer(new JsonSerializerOptions());
        Assert.Throws<InvalidOperationException>(() => services.AddRabbitMqOutboxSerializer());
        Assert.Throws<InvalidOperationException>(() => services.AddMessagePackOutboxSerializer());
        Assert.Throws<InvalidOperationException>(() => services.AddSystemTextJsonSerializer(new JsonSerializerOptions()));
        Assert.Throws<InvalidOperationException>(() => services.AddMemoryPackSerializer());
        Assert.IsType<SystemTextJsonOutboxSerializer>(Assert.Single(services).ImplementationInstance);

        // The same registration again changes nothing, and a keyed serializer, which the outbox never resolves, blocks none.
        Assert.Single(new ServiceCollection().AddMemoryPackSerializer().AddMemoryPackSerializer());
        var keyed = new ServiceCollection().AddKeyedSingleton<IOutboxSerializer>("archive", new SystemTextJsonOutboxSerializer(new()));
        keyed.AddRabbitMqOutboxSerializer();
        Assert.Equal(2, keyed.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RabbitMqPooledDefault_CrossReadsExistingLargeCompressedRows(bool entropy)
    {
        var bytes = new byte[98304];
        new Random(417).NextBytes(bytes);
        var message = new PlainEvent { OutboxMessageId = OutboxMessageIds.New(), Count = 42,
            Text = entropy ? Convert.ToBase64String(bytes) : new string('x', 131072) };
        var original = new MessagePackOutboxSerializer(useLz4: true, options: ContractlessStandardResolver.Options);
        var pooled = MessagePackOutboxSerializer.CreateRabbitMqDefault(useLz4: true);
        foreach (var writer in new[] { original, pooled })
        {
            foreach (var reader in new[] { original, pooled })
        {
            var (content, encoding) = writer.Serialize(message);
            Assert.Equal(OutboxContentEncoding.MessagePackLz4BlockArray, encoding);
            var decoded = Assert.IsType<PlainEvent>(reader.DeserializeMemory(content, typeof(PlainEvent), MessagePack, encoding));
            Assert.Equal(message.OutboxMessageId, decoded.OutboxMessageId);
            Assert.Equal(message.Count, decoded.Count);
            Assert.Equal(message.Text, decoded.Text);
        }
        }
    }

    [Fact]
    public async Task RabbitMqPooledDefault_KeepsConcurrentLargeMessagesIndependent()
    {
        var serializer = MessagePackOutboxSerializer.CreateRabbitMqDefault();
        await Parallel.ForAsync(0, 64, new ParallelOptions { MaxDegreeOfParallelism = 16 }, async (i, _) =>
        {
            var message = new PlainEvent { OutboxMessageId = OutboxMessageIds.New(), Count = i, Text = new string((char)('a' + i % 26), 131072) };
            var writer = new ArrayBufferWriter<byte>();
            var encoding = serializer.Serialize(message, writer);
            await Task.Yield();
            var decoded = Assert.IsType<PlainEvent>(serializer.DeserializeMemory(writer.WrittenMemory, typeof(PlainEvent), MessagePack, encoding));
            Assert.Equal(message.OutboxMessageId, decoded.OutboxMessageId);
            Assert.Equal(message.Count, decoded.Count);
            Assert.Equal(message.Text, decoded.Text);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NewRows_RoundTripThroughBothCompressionConfigurations(bool compressed)
    {
        var message = new Event { OutboxMessageId = OutboxMessageIds.New(), Text = new string('x', 8192) };
        var writer = new MessagePackOutboxSerializer(compressed);
        var reader = new MessagePackOutboxSerializer(!compressed);
        foreach (var (bytes, encoding) in AllOverloads(writer, message))
        {
            var result = Assert.IsType<Event>(reader.DeserializeMemory(bytes, typeof(Event), MessagePack, encoding));
            Assert.Equal(message.OutboxMessageId, result.OutboxMessageId);
            Assert.Equal(message.Text, result.Text);
            Assert.IsType<Event>(reader.Deserialize(bytes, typeof(Event), MessagePack, encoding));
        }
    }

    [Theory]
    [InlineData(true, 16, OutboxContentEncoding.None)]
    [InlineData(true, 8192, OutboxContentEncoding.MessagePackLz4BlockArray)]
    [InlineData(false, 8192, OutboxContentEncoding.None)]
    public void Lz4_IsChosenPerPayloadBySize(bool useLz4, int textLength, OutboxContentEncoding expected)
    {
        var serializer = MessagePackOutboxSerializer.CreateRabbitMqDefault(useLz4);
        var reader = MessagePackOutboxSerializer.CreateRabbitMqDefault(!useLz4);
        var message = new PlainEvent { OutboxMessageId = OutboxMessageIds.New(), Text = new string('x', textLength), Count = 7 };
        foreach (var (bytes, encoding) in AllOverloads(serializer, message))
        {
            Assert.Equal(expected, encoding);
            Assert.False(bytes.AsSpan().StartsWith("PBOXMPK"u8), "Rows carry no in-body header.");
            var decoded = Assert.IsType<PlainEvent>(reader.DeserializeMemory(bytes, typeof(PlainEvent), MessagePack, encoding));
            Assert.Equal(message.Text, decoded.Text);
            Assert.Equal(message.Count, decoded.Count);
        }
    }

    [Theory]
    [InlineData(16)]
    [InlineData(8192)]
    public void NewRows_ArePlainMessagePack_ThatAnyMessagePackReaderDecodes(int textLength)
    {
        var serializer = MessagePackOutboxSerializer.CreateRabbitMqDefault(useLz4: true);
        var message = new PlainEvent { OutboxMessageId = OutboxMessageIds.New(), Text = new string('y', textLength), Count = 3 };
        var (bytes, encoding) = serializer.Serialize(message);
        // A stock reader: the encoding column tells it to decompress, nothing in the body is outbox-specific.
        var options = ContractlessStandardResolver.Options.WithCompression(encoding == OutboxContentEncoding.MessagePackLz4BlockArray
            ? MessagePackCompression.Lz4BlockArray : MessagePackCompression.None);
        var decoded = MessagePackSerializer.Deserialize<PlainEvent>(bytes, options);
        Assert.Equal(message.Text, decoded.Text);
        Assert.Equal(message.Count, decoded.Count);
    }

    [Fact]
    public void Lz4Threshold_IsConfigurable()
    {
        var message = new PlainEvent { OutboxMessageId = OutboxMessageIds.New(), Text = new string('x', 200) };
        Assert.Equal(OutboxContentEncoding.None, MessagePackOutboxSerializer.CreateRabbitMqDefault(useLz4: true).Serialize(message).Encoding);
        Assert.Equal(OutboxContentEncoding.MessagePackLz4BlockArray,
            MessagePackOutboxSerializer.CreateRabbitMqDefault(useLz4: true, lz4MinBytes: 100).Serialize(message).Encoding);
        Assert.Throws<ArgumentOutOfRangeException>(() => new MessagePackOutboxSerializer(lz4MinBytes: -1));
    }

    [Fact]
    public void JsonAndMessagePackRows_CanBeReadTogether_ByTheirStoredFormat()
    {
        var json = new SystemTextJsonOutboxSerializer(new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var serializer = new MessagePackOutboxSerializer(legacySerializer: json);
        var message = new Event { OutboxMessageId = OutboxMessageIds.New(), Text = "existing" };
        var legacyJson = json.Serialize(message).Content;
        var row = serializer.Serialize(message);
        Assert.Equal(message.Text, Assert.IsType<Event>(serializer.DeserializeMemory(legacyJson, typeof(Event), OutboxContentFormat.Json, OutboxContentEncoding.None)).Text);
        Assert.Equal(message.Text, Assert.IsType<Event>(serializer.DeserializeMemory(row.Content, typeof(Event), MessagePack, row.Encoding)).Text);
        Assert.Equal(MessagePackOutboxSerializer.ContentType, serializer.GetContentType(MessagePack));
    }

    [Fact]
    public void UnknownEncodingOrForeignFormat_IsRejectedWithoutLegacyFallback()
    {
        var serializer = new MessagePackOutboxSerializer(legacySerializer: new SystemTextJsonOutboxSerializer(new()));
        var bytes = serializer.Serialize(new Event()).Content;
        Assert.Throws<InvalidDataException>(() => serializer.DeserializeMemory(bytes, typeof(Event), MessagePack, (OutboxContentEncoding)7));
        Assert.Throws<InvalidDataException>(() => new MessagePackOutboxSerializer().DeserializeMemory("{}"u8.ToArray(), typeof(Event), OutboxContentFormat.Json, OutboxContentEncoding.None));
        Assert.Equal("application/octet-stream", new MessagePackOutboxSerializer().GetContentType((OutboxContentFormat)1000));
    }

    [Fact]
    public void BuiltInSerializers_RejectOtherFormats()
    {
        var json = new SystemTextJsonOutboxSerializer(new());
        var memoryPack = new MemoryPackOutboxSerializer();
        Assert.Equal(OutboxContentFormat.Json, json.Format);
        Assert.Equal(OutboxContentFormat.MemoryPack, memoryPack.Format);
        Assert.Throws<InvalidDataException>(() => json.Deserialize("{}"u8, typeof(Event), MessagePack, OutboxContentEncoding.None));
        Assert.Throws<InvalidDataException>(() => json.Deserialize("{}"u8, typeof(Event), OutboxContentFormat.Json, OutboxContentEncoding.MessagePackLz4BlockArray));
        Assert.Throws<InvalidDataException>(() => memoryPack.Deserialize([1], typeof(Event), OutboxContentFormat.Json, OutboxContentEncoding.None));
        Assert.Equal(OutboxContentTypes.MemoryPack, ((IOutboxSerializer)memoryPack).GetContentType(OutboxContentFormat.MemoryPack));
        Assert.Equal(OutboxContentTypes.Json, ((IOutboxSerializer)json).GetContentType(OutboxContentFormat.Json));
        Assert.Equal(OutboxContentTypes.MessagePack, ((IOutboxSerializer)json).GetContentType(MessagePack));
        Assert.Equal(OutboxContentTypes.OctetStream, ((IOutboxSerializer)json).GetContentType((OutboxContentFormat)1000));
        // No Unknown format any more: 0 is not a value a writer can store.
        Assert.False(Enum.IsDefined((OutboxContentFormat)0));
    }
}
