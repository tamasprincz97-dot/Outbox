using System.Buffers;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.DependencyInjection;
using Princz.Outbox.Serialization.MessagePack;
using Xunit;

namespace Princz.Outbox.Test.TestCases;

public class SourceGeneratedJsonTests
{
    public sealed record GeneratedEvent : OutboxEvent
    {
        public string Text { get; init; } = "";
    }
    public readonly record struct GeneratedStruct(Guid OutboxMessageId, int Quantity) : IOutboxEvent;
    public sealed record LegacyEvent(Guid OutboxMessageId, int Quantity) : IOutboxEvent;

    [Fact]
    public void ComposesClassAndStructContextsAndPreservesLegacyResolver()
    {
        var fallbackTypes = new List<Type>();
        var fallback = new DefaultJsonTypeInfoResolver();
        fallback.Modifiers.Add(info => fallbackTypes.Add(info.Type));
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web) { TypeInfoResolver = fallback };
        var services = new ServiceCollection();
        services.AddSystemTextJsonSerializer(options, EventJsonContext.Default, StructJsonContext.Default);
        using var provider = services.BuildServiceProvider();
        var serializer = provider.GetRequiredService<IOutboxSerializer>();

        AssertRoundTrip(new GeneratedEvent { OutboxMessageId = OutboxMessageIds.New(), Text = "<event>" });
        AssertRoundTrip(new GeneratedStruct(OutboxMessageIds.New(), 42));
        AssertRoundTrip(new LegacyEvent(OutboxMessageIds.New(), 7));
        Assert.DoesNotContain(typeof(GeneratedEvent), fallbackTypes);
        Assert.DoesNotContain(typeof(GeneratedStruct), fallbackTypes);
        Assert.Contains(typeof(LegacyEvent), fallbackTypes);
        Assert.Same(fallback, Assert.Single(options.TypeInfoResolverChain));

        void AssertRoundTrip<T>(T message) where T : IOutboxEvent
        {
            var oldBytes = JsonSerializer.SerializeToUtf8Bytes(message, new JsonSerializerOptions(JsonSerializerDefaults.Web));
            var row = serializer.Serialize(message);
            Assert.Equal(OutboxContentEncoding.None, row.Encoding);
            Assert.Equal(oldBytes, row.Content);
            Assert.Equal(oldBytes, serializer.Serialize(message, typeof(T)).Content);

            var buffer = new ArrayBufferWriter<byte>();
            Assert.Equal(row.Encoding, serializer.Serialize(message, buffer));
            Assert.Equal(oldBytes, buffer.WrittenSpan.ToArray());
            buffer.Clear();
            Assert.Equal(row.Encoding, serializer.Serialize(message, typeof(T), buffer));
            Assert.Equal(oldBytes, buffer.WrittenSpan.ToArray());
            Assert.Equal(message, Assert.IsType<T>(serializer.Deserialize(oldBytes, typeof(T), serializer.Format, row.Encoding)));
        }
    }

    [Fact]
    public void ReadsExistingJsonThroughTheMessagePackFallback()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var generated = SystemTextJsonOutboxSerializer.CreateSourceGenerated(options, StructJsonContext.Default);
        var reader = MessagePackOutboxSerializer.CreateRabbitMqDefault(legacySerializer: generated);
        var message = new GeneratedStruct(OutboxMessageIds.New(), 42);
        var oldBytes = JsonSerializer.SerializeToUtf8Bytes(message, options);

        var result = reader.DeserializeMemory(oldBytes, typeof(GeneratedStruct), OutboxContentFormat.Json, OutboxContentEncoding.None);
        Assert.Equal(message, Assert.IsType<GeneratedStruct>(result));

        var legacy = new LegacyEvent(OutboxMessageIds.New(), 7);
        var legacyBytes = JsonSerializer.SerializeToUtf8Bytes(legacy, options);
        var fallback = reader.DeserializeMemory(legacyBytes, typeof(LegacyEvent), OutboxContentFormat.Json, OutboxContentEncoding.None);
        Assert.Equal(legacy, Assert.IsType<LegacyEvent>(fallback));
    }
}

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(SourceGeneratedJsonTests.GeneratedEvent))]
internal partial class EventJsonContext : JsonSerializerContext;

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(SourceGeneratedJsonTests.GeneratedStruct))]
internal partial class StructJsonContext : JsonSerializerContext;
