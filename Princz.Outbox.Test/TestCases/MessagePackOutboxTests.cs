using System.Buffers;
using System.Text.Json;
using MessagePack;
using Princz.Outbox.Outbox.Interface;
using Princz.Outbox.Serialization;
using Princz.Outbox.Serialization.MessagePack;
using Xunit;

namespace Princz.Outbox.Test.TestCases;

public class MessagePackOutboxTests
{
    [MessagePackObject]
    public sealed class Event : IOutboxEvent
    {
        [Key(0)] public Guid OutboxMessageId { get; set; }
        [Key(1)] public string Text { get; set; } = "";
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

    [Fact]
    public void ExistingJsonAndNewMessagePackRows_CanBeReadTogether()
    {
        var json = new SystemTextJsonOutboxSerializer(new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var serializer = new MessagePackOutboxSerializer(legacySerializer: json);
        var message = new Event { OutboxMessageId = Guid.NewGuid(), Text = "existing" };
        foreach (var bytes in new[] { json.Serialize(message), serializer.Serialize(message) })
            Assert.Equal(message.Text, Assert.IsType<Event>(serializer.DeserializeMemory(bytes, typeof(Event))).Text);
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
    }
}
