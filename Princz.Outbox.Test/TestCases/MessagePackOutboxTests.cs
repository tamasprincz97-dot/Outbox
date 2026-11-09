using System.Buffers;
using System.Text.Json;
using MessagePack;
using MessagePack.Resolvers;
using Microsoft.Extensions.DependencyInjection;
using Princz.Outbox.Outbox.BackgroundService;
using Princz.Outbox.Outbox.Interface;
using Princz.Outbox.Serialization;
using Princz.Outbox.Serialization.MessagePack;
using Xunit;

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

    [Fact]
    public void RabbitMqDefault_SupportsPlainPocosAndLegacyJsonAcrossSerializationOverloads()
    {
        var services = new ServiceCollection();
        services.AddRabbitMqOutboxSerializer();
        using var provider = services.BuildServiceProvider();
        var serializer = provider.GetRequiredService<IOutboxSerializer>();
        var message = new PlainEvent { OutboxMessageId = Guid.NewGuid(), Text = new string('x', 8192), Count = 42 };
        var buffer = new ArrayBufferWriter<byte>();
        serializer.Serialize(message, buffer);
        var legacy = new SystemTextJsonOutboxSerializer(new JsonSerializerOptions(JsonSerializerDefaults.Web));
        foreach (var bytes in new[] { serializer.Serialize(message), serializer.Serialize(message, typeof(PlainEvent)), buffer.WrittenSpan.ToArray(), legacy.Serialize(message) })
        {
            var result = Assert.IsType<PlainEvent>(serializer.DeserializeMemory(bytes, typeof(PlainEvent)));
            Assert.Equal(message.OutboxMessageId, result.OutboxMessageId);
            Assert.Equal(message.Text, result.Text);
            Assert.Equal(message.Count, result.Count);
            Assert.IsType<PlainEvent>(serializer.Deserialize(bytes, typeof(PlainEvent)));
        }
        Assert.IsType<MessagePackOutboxSerializer>(serializer);
        // Plain by default: compression is opt-in.
        Assert.Equal(0, buffer.WrittenSpan[9]);
        Assert.Equal(MessagePackOutboxSerializer.ContentType, serializer.GetContentType(buffer.WrittenSpan));
        Assert.Equal(SystemTextJsonOutboxSerializer.ContentType, serializer.GetContentType(legacy.Serialize(message)));
    }

    [Fact]
    public void RabbitMqDefault_RespectsExplicitJsonAndFirstRegistrationWins()
    {
        var services = new ServiceCollection();
        services.AddSystemTextJsonSerializer(new JsonSerializerOptions());
        services.AddRabbitMqOutboxSerializer();
        services.AddRabbitMqOutboxSerializer();
        using var provider = services.BuildServiceProvider();
        Assert.IsType<SystemTextJsonOutboxSerializer>(provider.GetRequiredService<IOutboxSerializer>());
        Assert.Single(services.Where(service => service.ServiceType == typeof(IOutboxSerializer)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RabbitMqPooledDefault_CrossReadsExistingLargeCompressedRows(bool entropy)
    {
        var bytes = new byte[98304];
        new Random(417).NextBytes(bytes);
        var message = new PlainEvent { OutboxMessageId = Guid.NewGuid(), Count = 42,
            Text = entropy ? Convert.ToBase64String(bytes) : new string('x', 131072) };
        var original = new MessagePackOutboxSerializer(useLz4: true, options: ContractlessStandardResolver.Options);
        var pooled = MessagePackOutboxSerializer.CreateRabbitMqDefault(useLz4: true);
        foreach (var writer in new[] { original, pooled })
        foreach (var reader in new[] { original, pooled })
        {
            var decoded = Assert.IsType<PlainEvent>(reader.DeserializeMemory(writer.Serialize(message), typeof(PlainEvent)));
            Assert.Equal(message.OutboxMessageId, decoded.OutboxMessageId);
            Assert.Equal(message.Count, decoded.Count);
            Assert.Equal(message.Text, decoded.Text);
        }
    }

    [Fact]
    public async Task RabbitMqPooledDefault_KeepsConcurrentLargeMessagesIndependent()
    {
        var serializer = MessagePackOutboxSerializer.CreateRabbitMqDefault();
        await Parallel.ForAsync(0, 64, new ParallelOptions { MaxDegreeOfParallelism = 16 }, async (i, _) =>
        {
            var message = new PlainEvent { OutboxMessageId = Guid.NewGuid(), Count = i, Text = new string((char)('a' + i % 26), 131072) };
            var writer = new ArrayBufferWriter<byte>();
            serializer.Serialize(message, writer);
            await Task.Yield();
            var decoded = Assert.IsType<PlainEvent>(serializer.DeserializeMemory(writer.WrittenMemory, typeof(PlainEvent)));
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
        var message = new Event { OutboxMessageId = Guid.NewGuid(), Text = new string('x', 8192) };
        var writer = new MessagePackOutboxSerializer(compressed);
        var reader = new MessagePackOutboxSerializer(!compressed);
        var buffer = new ArrayBufferWriter<byte>();
        writer.Serialize(message, buffer);
        foreach (var bytes in new[] { writer.Serialize(message), writer.Serialize(message, typeof(Event)), buffer.WrittenSpan.ToArray() })
        {
            var result = Assert.IsType<Event>(reader.DeserializeMemory(bytes, typeof(Event)));
            Assert.Equal(message.OutboxMessageId, result.OutboxMessageId);
            Assert.Equal(message.Text, result.Text);
            Assert.IsType<Event>(reader.Deserialize(bytes, typeof(Event)));
        }
    }

    [Theory]
    [InlineData(true, 16, 0)]
    [InlineData(true, 8192, 1)]
    [InlineData(false, 8192, 0)]
    public void Lz4_IsChosenPerPayloadBySize(bool useLz4, int textLength, byte expectedFlag)
    {
        var serializer = MessagePackOutboxSerializer.CreateRabbitMqDefault(useLz4);
        var reader = MessagePackOutboxSerializer.CreateRabbitMqDefault(!useLz4);
        var message = new PlainEvent { OutboxMessageId = Guid.NewGuid(), Text = new string('x', textLength), Count = 7 };
        var buffer = new ArrayBufferWriter<byte>();
        serializer.Serialize(message, buffer);
        foreach (var bytes in new[] { serializer.Serialize(message), serializer.Serialize(message, typeof(PlainEvent)), buffer.WrittenSpan.ToArray() })
        {
            Assert.Equal(expectedFlag, bytes[9]);
            var decoded = Assert.IsType<PlainEvent>(reader.DeserializeMemory(bytes, typeof(PlainEvent)));
            Assert.Equal(message.Text, decoded.Text);
            Assert.Equal(message.Count, decoded.Count);
        }
    }

    [Fact]
    public void Lz4Threshold_IsConfigurable()
    {
        var message = new PlainEvent { OutboxMessageId = Guid.NewGuid(), Text = new string('x', 200) };
        Assert.Equal(0, MessagePackOutboxSerializer.CreateRabbitMqDefault(useLz4: true).Serialize(message)[9]);
        Assert.Equal(1, MessagePackOutboxSerializer.CreateRabbitMqDefault(useLz4: true, lz4MinBytes: 100).Serialize(message)[9]);
        Assert.Throws<ArgumentOutOfRangeException>(() => new MessagePackOutboxSerializer(lz4MinBytes: -1));
    }

    [Fact]
    public void ExistingJsonAndNewMessagePackRows_CanBeReadTogether()
    {
        var json = new SystemTextJsonOutboxSerializer(new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var serializer = new MessagePackOutboxSerializer(legacySerializer: json);
        var message = new Event { OutboxMessageId = Guid.NewGuid(), Text = "existing" };
        foreach (var bytes in new[] { json.Serialize(message), serializer.Serialize(message) })
            Assert.Equal(message.Text, Assert.IsType<Event>(serializer.DeserializeMemory(bytes, typeof(Event))).Text);
        Assert.Equal(SystemTextJsonOutboxSerializer.ContentType, serializer.GetContentType(json.Serialize(message)));
        Assert.Equal(MessagePackOutboxSerializer.ContentType, serializer.GetContentType(serializer.Serialize(message)));
    }

    [Fact]
    public void UnknownVersionOrCompression_IsRejectedWithoutLegacyFallback()
    {
        var serializer = new MessagePackOutboxSerializer(legacySerializer: new SystemTextJsonOutboxSerializer(new()));
        var bytes = serializer.Serialize(new Event());
        bytes[8] = 2;
        Assert.Throws<InvalidDataException>(() => serializer.DeserializeMemory(bytes, typeof(Event)));
        bytes[8] = 1;
        bytes[9] = 2;
        Assert.Throws<InvalidDataException>(() => serializer.DeserializeMemory(bytes, typeof(Event)));
        Assert.Throws<InvalidDataException>(() => serializer.DeserializeMemory(bytes.AsMemory(0, 8), typeof(Event)));
        Assert.Throws<InvalidDataException>(() => new MessagePackOutboxSerializer().DeserializeMemory("{}"u8.ToArray(), typeof(Event)));
        Assert.Equal("application/octet-stream", new MessagePackOutboxSerializer().GetContentType("{}"u8));
    }
}
