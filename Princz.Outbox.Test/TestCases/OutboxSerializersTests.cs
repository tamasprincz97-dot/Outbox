using System.Buffers;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Princz.Outbox.Compression.Zstd;
using Princz.Outbox.Persistence.Npgsql;
using Princz.Outbox.Serialization.MessagePack;
using Princz.Outbox.Test.ExampleServices.IntegrationEvents;
using Xunit;

namespace Princz.Outbox.Test.TestCases;

/// <summary>Per-type serializers (interop design, section 9): the composite's routing, its refusals and the array writer's shapes.</summary>
public sealed class OutboxSerializersTests
{
    public sealed record JsonEvent(Guid OutboxMessageId, string Text) : IOutboxEvent;

    private static readonly SystemTextJsonOutboxSerializer Json = new(new JsonSerializerOptions());
    private static readonly MessagePackOutboxSerializer MessagePack = MessagePackOutboxSerializer.CreateRabbitMqDefault(useLz4: false);
    private static OutboxSerializers Composite() => new(MessagePack, s => s.For<JsonEvent>(Json));

    [Fact]
    public void For_ReturnsTheTypesSerializer_OrTheDefault()
    {
        var composite = Composite();
        Assert.Same(Json, composite.For(typeof(JsonEvent)));
        Assert.Same(MessagePack, composite.For(typeof(ProductAddedEvent)));
        Assert.Equal(OutboxContentFormat.MessagePack, composite.Format);
        Assert.Same(Json, ((IOutboxSerializer)composite).For(typeof(JsonEvent)));
        Assert.Same(MessagePack, ((IOutboxSerializer)MessagePack).For(typeof(JsonEvent)));
    }

    [Fact]
    public void PlainSerialize_ThrowsForAnOverriddenType_SoNoWriterMislabelsItsRows()
    {
        var composite = Composite();
        var message = new JsonEvent(OutboxMessageIds.New(), "x");
        Assert.Throws<InvalidOperationException>(() => composite.Serialize(message));
        Assert.Throws<InvalidOperationException>(() => composite.Serialize(message, new ArrayBufferWriter<byte>()));
        Assert.Throws<InvalidOperationException>(() => composite.Serialize(message, typeof(JsonEvent)));
        Assert.Throws<InvalidOperationException>(() => composite.Serialize(message, typeof(JsonEvent), new ArrayBufferWriter<byte>()));
        // A type without its own serializer goes to the default.
        var other = new ProductAddedEvent { Name = "p" };
        Assert.Equal(MessagePack.Serialize(other).Content, composite.Serialize(other).Content);
    }

    [Fact]
    public void Deserialize_ReadsARowByItsStoredFormat_WhateverTheTypesSerializerIs()
    {
        var composite = Composite();
        // A JsonEvent row written in MessagePack before the type got its JSON serializer still reads.
        var old = new JsonEvent(OutboxMessageIds.New(), "old");
        var (content, encoding) = MessagePack.Serialize(old);
        Assert.Equal(old, composite.Deserialize(content, typeof(JsonEvent), OutboxContentFormat.MessagePack, encoding));
        var (json, jsonEncoding) = Json.Serialize(old);
        Assert.Equal(old, composite.DeserializeMemory(json, typeof(JsonEvent), OutboxContentFormat.Json, jsonEncoding));
        Assert.Throws<InvalidDataException>(() => composite.Deserialize(json, typeof(JsonEvent), OutboxContentFormat.MemoryPack, jsonEncoding));
        Assert.Equal(OutboxContentTypes.Json, composite.GetContentType(OutboxContentFormat.Json));
    }

    /// <summary>Plain and compressed JSON are one format, so the format alone does not pick the reader of an older row.</summary>
    [Fact]
    public void Deserialize_ReadsARowOfAnotherSerializerOfTheSameFormat_AfterATypeMovedFromCompressedToPlainJson()
    {
        var compressed = new ZstdDictionaryOutboxSerializer(Json, PayloadFormats.StandardDictionary.Value);
        var composite = new OutboxSerializers(compressed, s => s.For<JsonEvent>(Json));
        var old = new JsonEvent(OutboxMessageIds.New(), new string('x', 2000));
        var (content, encoding) = compressed.Serialize(old);
        Assert.Equal(OutboxContentEncoding.ZstdDictionary, encoding);

        Assert.Equal(old, composite.Deserialize(content, typeof(JsonEvent), OutboxContentFormat.Json, encoding));
        Assert.Equal(old, composite.DeserializeMemory(content, typeof(JsonEvent), OutboxContentFormat.Json, encoding));
        // A row that no serializer of the format can read is still refused.
        Assert.Throws<InvalidDataException>(() => composite.Deserialize([1, 2, 3], typeof(JsonEvent), OutboxContentFormat.Json, encoding));
        Assert.Throws<InvalidDataException>(() => composite.DeserializeMemory(new byte[] { 1, 2, 3 }, typeof(JsonEvent), OutboxContentFormat.Json, encoding));
    }

    [Fact]
    public void Builder_RefusesADuplicateType_AndANestedSelector()
    {
        Assert.Throws<ArgumentException>(() => new OutboxSerializers(MessagePack, s => s.For<JsonEvent>(Json).For<JsonEvent>(Json)));
        Assert.Throws<ArgumentException>(() => new OutboxSerializers(MessagePack, s => s.For<JsonEvent>(Composite())));
        Assert.Throws<ArgumentException>(() => new OutboxSerializers(Composite(), _ => { }));
    }

    [Fact]
    public void AddOutboxSerializers_Throws_WhenASerializerIsAlreadyRegistered()
    {
        var services = new ServiceCollection().AddSystemTextJsonSerializer(new JsonSerializerOptions());
        Assert.Throws<InvalidOperationException>(() => services.AddOutboxSerializers(MessagePack, s => s.For<JsonEvent>(Json)));

        var fresh = new ServiceCollection().AddOutboxSerializers(MessagePack, s => s.For<JsonEvent>(Json));
        using var provider = fresh.BuildServiceProvider();
        Assert.IsType<OutboxSerializers>(provider.GetRequiredService<IOutboxSerializer>());
    }

    /// <summary>A keyed serializer is the application's own; the outbox resolves only the unkeyed one, so it does not block.</summary>
    [Fact]
    public void AddOutboxSerializers_IgnoresAKeyedSerializer()
    {
        var services = new ServiceCollection().AddKeyedSingleton<IOutboxSerializer>("archive", Json);
        services.AddOutboxSerializers(MessagePack, s => s.For<JsonEvent>(Json));

        using var provider = services.BuildServiceProvider();
        Assert.IsType<OutboxSerializers>(provider.GetRequiredService<IOutboxSerializer>());
        Assert.Same(Json, provider.GetRequiredKeyedService<IOutboxSerializer>("archive"));
    }

    /// <summary>One format in a commit sends today's statement with the scalar format; mixed formats send the per-row one.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ArrayBuffer_SendsTheScalarStatement_UnlessTheRowsDifferInFormat(bool end)
    {
        foreach (var layout in new[] { OutboxLayoutSql.Single, OutboxLayoutSql.Split })
        {
            using var buffer = new NpgsqlArrayWriteBuffer(layout);
            buffer.Add(OutboxMessageIds.New(), 1, 0, 1, OutboxContentEncoding.None, OutboxContentFormat.MessagePack);
            buffer.Add(OutboxMessageIds.New(), 1, 1, 1, OutboxContentEncoding.None, OutboxContentFormat.MessagePack);
            var uniform = buffer.Bind(null!, null!, new byte[2], end);
            Assert.Equal(end ? $"{layout.InsertUnnest};\nCOMMIT" : layout.InsertUnnestPositional, uniform.CommandText);
            Assert.Equal((short)OutboxContentFormat.MessagePack, uniform.Parameters[3].Value);
            buffer.TryReset();

            buffer.Add(OutboxMessageIds.New(), 1, 0, 1, OutboxContentEncoding.None, OutboxContentFormat.MessagePack);
            buffer.Add(OutboxMessageIds.New(), 1, 1, 1, OutboxContentEncoding.None, OutboxContentFormat.Json);
            var mixed = buffer.Bind(null!, null!, new byte[2], end);
            Assert.Equal(end ? $"{layout.InsertUnnestFormats};\nCOMMIT" : layout.InsertUnnestFormatsPositional, mixed.CommandText);
            Assert.Equal(new short[] { 2, 1 }, (List<short>)mixed.Parameters[3].Value!);
            buffer.TryReset();
        }
    }

    [Fact]
    public void PerRowFormatStatements_UnnestTheFormatsLast_AndKeepNoScalarFormat()
    {
        foreach (var layout in new[] { OutboxLayoutSql.Single, OutboxLayoutSql.Split })
        {
            Assert.Contains("@formats::smallint[]) AS u(id, type_id, encoding, traceparent, metadata, correlation_id, content, format)", layout.InsertUnnestFormats, StringComparison.Ordinal);
            Assert.DoesNotContain("@format::", layout.InsertUnnestFormats, StringComparison.Ordinal);
            Assert.Contains("$7::bytea[], $4::smallint[]) AS u(id, type_id, encoding, traceparent, metadata, correlation_id, content, format)", layout.InsertUnnestFormatsPositional, StringComparison.Ordinal);
            Assert.DoesNotContain("$4::smallint,", layout.InsertUnnestFormatsPositional, StringComparison.Ordinal);
        }
    }
}
