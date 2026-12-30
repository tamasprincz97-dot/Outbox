using System.Buffers;
using System.Text.Json;
using MassTransit;
using MassTransit.Testing;
using MemoryPack;
using MessagePack;
using Microsoft.Extensions.DependencyInjection;
using Princz.Outbox.Serialization.MessagePack;
using Princz.Outbox.Test.TestUtils;
using RabbitMQ.Client;
using Xunit;
using Princz.Outbox.Compression.Zstd;
using Princz.Outbox.Serialization.MemoryPack;
using Princz.Outbox.Transport.MassTransit;
using Princz.Outbox.Transport.RabbitMq;

namespace Princz.Outbox.Test.TestCases;

// The shape of benchmarks/Experiments/Shared/SyntheticOrderEvent.cs, cut down: ids, decimals, times, nested records, a map.
[MemoryPackable, MessagePackObject]
public sealed partial record FormatOrderPlaced : IOutboxEvent
{
    [Key(0)] public Guid OutboxMessageId { get; init; }
    [Key(1)] public Guid OrderId { get; init; }
    [Key(2)] public string OrderNumber { get; init; } = "";
    [Key(3)] public DateTime PlacedAtUtc { get; init; }
    [Key(4)] public DateTimeOffset PromisedAt { get; init; }
    [Key(5)] public string Currency { get; init; } = "";
    [Key(6)] public FormatAddress ShippingAddress { get; init; } = new();
    [Key(7)] public FormatOrderLine[] Lines { get; init; } = [];
    [Key(8)] public decimal Total { get; init; }
    [Key(9)] public string? CustomerNote { get; init; }
    [Key(10)] public Dictionary<string, string> Metadata { get; init; } = [];
}

[MemoryPackable, MessagePackObject]
public sealed partial record FormatAddress
{
    [Key(0)] public string Name { get; init; } = "";
    [Key(1)] public string Street { get; init; } = "";
    [Key(2)] public string City { get; init; } = "";
    [Key(3)] public string PostalCode { get; init; } = "";
    [Key(4)] public string CountryCode { get; init; } = "";
}

[MemoryPackable, MessagePackObject]
public sealed partial record FormatOrderLine
{
    [Key(0)] public Guid ProductId { get; init; }
    [Key(1)] public string Sku { get; init; } = "";
    [Key(2)] public string ProductName { get; init; } = "";
    [Key(3)] public int Quantity { get; init; }
    [Key(4)] public decimal UnitPrice { get; init; }
    [Key(5)] public decimal TaxRate { get; init; }
}

public static class PayloadFormats
{
    public const int TypeId = 9301;
    private static readonly string[] Cities = ["Budapest", "Vienna", "Prague", "Warsaw", "Berlin", "Zagreb"];
    private static readonly string[] Products = ["Espresso machine", "Grinder", "Milk jug", "Tamper", "Descaler", "Filter basket"];
    private static readonly JsonSerializerOptions CompareJson = new(JsonSerializerDefaults.Web);

    static PayloadFormats() => MessageTypeHelper.Add(TypeId, typeof(FormatOrderPlaced));

    /// <summary>Registers <see cref="FormatOrderPlaced"/> under <see cref="TypeId"/>.</summary>
    public static void EnsureRegistered() { }

    public static FormatOrderPlaced Order(int seed)
    {
        var random = new Random(seed);
        var lines = Enumerable.Range(0, 1 + random.Next(4)).Select(i => new FormatOrderLine
        {
            ProductId = new Guid(random.Next(), 1, 2, 3, 4, 5, 6, 7, 8, 9, (byte)i),
            Sku = $"SKU-{random.Next(100000):D6}",
            ProductName = Products[random.Next(Products.Length)],
            Quantity = 1 + random.Next(5),
            UnitPrice = random.Next(100, 100000) / 100m,
            TaxRate = 0.27m,
        }).ToArray();
        return new FormatOrderPlaced
        {
            OutboxMessageId = OutboxMessageIds.New(),
            OrderId = Guid.CreateVersion7(),
            OrderNumber = $"ORD-{seed:D8}",
            PlacedAtUtc = new DateTime(2026, 11, 10, 8, 0, 0, DateTimeKind.Utc).AddSeconds(seed),
            PromisedAt = new DateTimeOffset(2026, 11, 14, 12, 0, 0, TimeSpan.FromHours(1)).AddMinutes(seed),
            Currency = random.Next(2) == 0 ? "HUF" : "EUR",
            ShippingAddress = new FormatAddress
            {
                Name = $"Customer {random.Next(10000)}", Street = $"{random.Next(1, 200)} Main street",
                City = Cities[random.Next(Cities.Length)], PostalCode = $"{random.Next(1000, 9999)}", CountryCode = "HU",
            },
            Lines = lines,
            Total = lines.Sum(line => line.UnitPrice * line.Quantity),
            CustomerNote = random.Next(3) == 0 ? null : "Please ring the bell twice, the dog is friendly.",
            Metadata = new() { ["channel"] = random.Next(2) == 0 ? "web" : "mobile", ["campaign"] = $"c{random.Next(20)}" },
        };
    }

    /// <summary>Structural equality: records hold arrays and dictionaries, so record Equals compares references.</summary>
    public static void AssertSame(FormatOrderPlaced expected, object? actual) =>
        Assert.Equal(JsonSerializer.Serialize(expected, CompareJson), JsonSerializer.Serialize(Assert.IsType<FormatOrderPlaced>(actual), CompareJson));

    public static IOutboxSerializer MessagePackStandard() => new MessagePackOutboxSerializer();
    public static IOutboxSerializer MessagePackNative() => new MessagePackOutboxSerializer(resolver: MessagePackOutboxResolver.Native);

    // Trained once per inner serializer on orders disjoint from the ones the tests send.
    private static readonly Lazy<byte[]> MemoryPackDictionary = new(() => Train(new MemoryPackOutboxSerializer(), 100_000));
    public static readonly Lazy<byte[]> StandardDictionary = new(() => Train(MessagePackStandard(), 100_000));
    private static readonly Lazy<byte[]> NativeDictionary = new(() => Train(MessagePackNative(), 100_000));
    public static readonly Lazy<byte[]> OtherDictionary = new(() => Train(MessagePackStandard(), 200_000));

    private static byte[] Train(IOutboxSerializer serializer, int offset) =>
        ZstdOutboxDictionaries.Train(serializer, Enumerable.Range(offset, 1000).Select(Order), maxBytes: 16 * 1024);

    /// <summary>The five supported payload formats (plus native MessagePack without zstd).</summary>
    public static IOutboxSerializer Create(string name) => name switch
    {
        "MemoryPack" => new MemoryPackOutboxSerializer(),
        "MessagePack" => MessagePackStandard(),
        "MessagePackNative" => MessagePackNative(),
        "MemoryPack+Zstd" => new ZstdDictionaryOutboxSerializer(new MemoryPackOutboxSerializer(), MemoryPackDictionary.Value),
        "MessagePack+Zstd" => new ZstdDictionaryOutboxSerializer(MessagePackStandard(), StandardDictionary.Value),
        "MessagePackNative+Zstd" => new ZstdDictionaryOutboxSerializer(MessagePackNative(), NativeDictionary.Value),
        _ => throw new ArgumentOutOfRangeException(nameof(name), name, null),
    };
}

public sealed class PayloadFormatTests
{
    /// <summary>(serializer, stored format, stored encoding, content-type, content-encoding)</summary>
    public static readonly (string Name, OutboxContentFormat Format, OutboxContentEncoding Encoding, string ContentType, string? ContentEncoding)[] All =
    [
        ("MemoryPack", OutboxContentFormat.MemoryPack, OutboxContentEncoding.None, OutboxContentTypes.MemoryPack, null),
        ("MessagePack", OutboxContentFormat.MessagePack, OutboxContentEncoding.None, OutboxContentTypes.MessagePack, null),
        ("MessagePackNative", OutboxContentFormat.MessagePackNative, OutboxContentEncoding.None, OutboxContentTypes.MessagePackNative, null),
        ("MemoryPack+Zstd", OutboxContentFormat.MemoryPack, OutboxContentEncoding.ZstdDictionary, OutboxContentTypes.MemoryPack, OutboxContentTypes.ZstdDictionaryEncoding),
        ("MessagePack+Zstd", OutboxContentFormat.MessagePack, OutboxContentEncoding.ZstdDictionary, OutboxContentTypes.MessagePack, OutboxContentTypes.ZstdDictionaryEncoding),
        ("MessagePackNative+Zstd", OutboxContentFormat.MessagePackNative, OutboxContentEncoding.ZstdDictionary, OutboxContentTypes.MessagePackNative, OutboxContentTypes.ZstdDictionaryEncoding),
    ];

    public static TheoryData<string> Formats => new(All.Select(format => format.Name));

    [Theory]
    [MemberData(nameof(Formats))]
    public void EveryFormat_RoundTripsThroughEverySerializeOverload_AndMapsItsHeaders(string name)
    {
        var (_, format, encoding, contentType, contentEncoding) = All.Single(f => f.Name == name);
        var serializer = PayloadFormats.Create(name);
        Assert.Equal(format, serializer.Format);
        Assert.Equal(contentType, serializer.GetContentType(format));
        Assert.Equal(contentEncoding, OutboxContentTypes.ContentEncoding(encoding));
        // A consumer of the direct publisher maps the headers back to the stored format and encoding.
        Assert.True(OutboxContentTypes.TryGetFormat(contentType, out var parsedFormat));
        Assert.Equal(format, parsedFormat);
        Assert.True(OutboxContentTypes.TryGetEncoding(contentEncoding, out var parsedEncoding));
        Assert.Equal(encoding, parsedEncoding);

        var order = PayloadFormats.Order(7);
        var buffer = new ArrayBufferWriter<byte>();
        var written = serializer.Serialize(order, buffer);
        var runtimeBuffer = new ArrayBufferWriter<byte>();
        var runtimeWritten = serializer.Serialize(order, typeof(FormatOrderPlaced), runtimeBuffer);
        var byRuntimeType = serializer.Serialize(order, typeof(FormatOrderPlaced));
        // Both runtime-type overloads write the same bytes.
        var array = byRuntimeType.Content.AsSpan();
        var writer = runtimeBuffer.WrittenSpan;
        if (!array.SequenceEqual(writer))
        {
            // Capture the shape of the mismatch before another serialization. Never print the payload.
            static string Describe(ReadOnlySpan<byte> bytes) =>
                $"{bytes.Length} bytes, {bytes.Length - 1 - bytes.LastIndexOfAnyExcept((byte)0)} trailing zeros";

            Assert.Fail($"{name} runtime-type overloads first differ at zero-based offset {array.CommonPrefixLength(writer)}. " +
                $"Returned array ({Describe(array)}), buffer writer ({Describe(writer)}). " +
                $"Generic writer matches array={buffer.WrittenSpan.SequenceEqual(array)}, " +
                $"matches runtime writer={buffer.WrittenSpan.SequenceEqual(writer)}. " +
                $".NET {Environment.Version}, MemoryPack {typeof(MemoryPackSerializer).Assembly.GetName().Version}, " +
                $"Npgsql {typeof(Npgsql.NpgsqlConnection).Assembly.GetName().Version}.");
        }
        foreach (var (bytes, rowEncoding) in new OutboxSerializedContent[]
                 { serializer.Serialize(order), byRuntimeType, new(buffer.WrittenSpan.ToArray(), written), new(runtimeBuffer.WrittenSpan.ToArray(), runtimeWritten) })
        {
            Assert.Equal(encoding, rowEncoding);
            PayloadFormats.AssertSame(order, serializer.Deserialize(bytes, typeof(FormatOrderPlaced), format, rowEncoding));
            PayloadFormats.AssertSame(order, serializer.DeserializeMemory(bytes, typeof(FormatOrderPlaced), format, rowEncoding));
        }
    }

    [Fact]
    public void ZstdDictionary_ShrinksTheRow_AndStampsTheDictionaryIdInTheFrame()
    {
        var inner = PayloadFormats.MessagePackStandard();
        var zstd = (ZstdDictionaryOutboxSerializer)PayloadFormats.Create("MessagePack+Zstd");
        var order = PayloadFormats.Order(11);
        var compressed = zstd.Serialize(order).Content;
        Assert.True(compressed.Length < inner.Serialize(order).Content.Length);
        Assert.NotEqual(0u, zstd.CurrentDictionaryId);
        Assert.Equal(zstd.CurrentDictionaryId, ZstdOutboxDictionaries.FrameDictionaryId(compressed));
        // Rows of another encoding go to the inner serializer, so plain rows written before zstd was enabled still read.
        PayloadFormats.AssertSame(order, zstd.Deserialize(inner.Serialize(order).Content, typeof(FormatOrderPlaced), OutboxContentFormat.MessagePack, OutboxContentEncoding.None));
    }

    [Fact]
    public void UnknownDictionaryId_FailsClearly_AndAPreviousDictionaryStillReads()
    {
        var old = (ZstdDictionaryOutboxSerializer)PayloadFormats.Create("MessagePack+Zstd");
        var order = PayloadFormats.Order(13);
        var row = old.Serialize(order).Content;

        var rotatedWithoutOld = new ZstdDictionaryOutboxSerializer(PayloadFormats.MessagePackStandard(), PayloadFormats.OtherDictionary.Value);
        Assert.NotEqual(old.CurrentDictionaryId, rotatedWithoutOld.CurrentDictionaryId);
        var error = Assert.Throws<InvalidDataException>(() =>
            rotatedWithoutOld.Deserialize(row, typeof(FormatOrderPlaced), OutboxContentFormat.MessagePack, OutboxContentEncoding.ZstdDictionary));
        Assert.Contains(old.CurrentDictionaryId.ToString(System.Globalization.CultureInfo.InvariantCulture), error.Message, StringComparison.Ordinal);

        // After a rotation the old dictionary stays registered: old rows read, new rows use the new id.
        var rotated = new ZstdDictionaryOutboxSerializer(PayloadFormats.MessagePackStandard(), PayloadFormats.OtherDictionary.Value,
            [PayloadFormats.StandardDictionary.Value]);
        PayloadFormats.AssertSame(order, rotated.Deserialize(row, typeof(FormatOrderPlaced), OutboxContentFormat.MessagePack, OutboxContentEncoding.ZstdDictionary));
        Assert.Equal(rotated.CurrentDictionaryId, ZstdOutboxDictionaries.FrameDictionaryId(rotated.Serialize(order).Content));

        // Not a zstd frame at all: no dictionary id.
        Assert.Throws<InvalidDataException>(() =>
            rotated.Deserialize([1, 2, 3, 4, 5, 6], typeof(FormatOrderPlaced), OutboxContentFormat.MessagePack, OutboxContentEncoding.ZstdDictionary));
        // A dictionary without an id (raw content) is refused up front.
        Assert.Throws<ArgumentException>(() => new ZstdDictionaryOutboxSerializer(PayloadFormats.MessagePackStandard(), new byte[64]));
    }

    [Fact]
    public void InnerSerializerThatCompresses_IsRejected()
    {
        var zstd = new ZstdDictionaryOutboxSerializer(new MessagePackOutboxSerializer(useLz4: true, lz4MinBytes: 0), PayloadFormats.OtherDictionary.Value);
        Assert.Throws<InvalidOperationException>(() => zstd.Serialize(PayloadFormats.Order(1)));
    }

    [Fact]
    public void NativeAndStandardMessagePack_AreDistinctFormats_ThatOneSerializerReadsBoth()
    {
        var standard = PayloadFormats.MessagePackStandard();
        var native = PayloadFormats.MessagePackNative();
        var order = PayloadFormats.Order(17);
        var nativeRow = native.Serialize(order).Content;
        var standardRow = standard.Serialize(order).Content;
        Assert.False(nativeRow.AsSpan().SequenceEqual(standardRow));
        PayloadFormats.AssertSame(order, standard.Deserialize(nativeRow, typeof(FormatOrderPlaced), OutboxContentFormat.MessagePackNative, OutboxContentEncoding.None));
        PayloadFormats.AssertSame(order, native.Deserialize(standardRow, typeof(FormatOrderPlaced), OutboxContentFormat.MessagePack, OutboxContentEncoding.None));
    }

    [Fact]
    public void UnknownHeaders_AreNotMapped()
    {
        Assert.False(OutboxContentTypes.TryGetFormat("application/vnd.example", out _));
        Assert.False(OutboxContentTypes.TryGetFormat(null, out _));
        Assert.False(OutboxContentTypes.TryGetEncoding("gzip", out _));
        Assert.True(OutboxContentTypes.TryGetEncoding(null, out var none));
        Assert.Equal(OutboxContentEncoding.None, none);
    }

    [Fact]
    public async Task MassTransitPublisher_DecodesZstdRows_SoConsumersReceiveTheEvent()
    {
        PayloadFormats.EnsureRegistered();
        var services = new ServiceCollection();
        services.AddMassTransitTestHarness(c => c.SetTestTimeouts(TimeSpan.FromSeconds(10)));
        await using var provider = services.BuildServiceProvider();
        var harness = provider.GetRequiredService<ITestHarness>();
        await harness.Start();
        try
        {
            foreach (var name in new[] { "MemoryPack+Zstd", "MessagePack+Zstd", "MessagePackNative+Zstd" })
            {
                var serializer = PayloadFormats.Create(name);
                var order = PayloadFormats.Order(name.Length);
                var (content, encoding) = serializer.Serialize(order);
                var result = await new MassTransitOutboxPublisher(harness.Bus, serializer).PublishAsync(
                    new OutboxStoredMessage(order.OutboxMessageId, PayloadFormats.TypeId, content, 0, serializer.Format, encoding));
                Assert.Equal(OutboxPublishStatus.Published, result.Status);
                var published = harness.Published.Select<FormatOrderPlaced>().Single(m => m.Context.Message.OrderId == order.OrderId);
                PayloadFormats.AssertSame(order, published.Context.Message);
            }
        }
        finally { await harness.Stop(); }
    }
}

public sealed class PayloadFormatRabbitMqTests(RabbitMqPublisherFixture fixture) : IClassFixture<RabbitMqPublisherFixture>
{
    [Fact]
    public async Task EveryFormat_PublishesWithItsHeaders_AndTheConsumerDecodesByThem()
    {
        await using var connection = await new ConnectionFactory { Uri = new Uri(fixture.ConnectionString) }.CreateConnectionAsync();
        await using var reader = await connection.CreateChannelAsync();
        var queue = await reader.QueueDeclareAsync("", durable: false, exclusive: true, autoDelete: true);
        await using var publisher = await RabbitMqOutboxPublisher.CreateAsync(connection, new RabbitMqOutboxPublisherOptions { RoutingKey = queue.QueueName });
        foreach (var (name, _, _, contentType, contentEncoding) in PayloadFormatTests.All)
        {
            var serializer = PayloadFormats.Create(name);
            var order = PayloadFormats.Order(contentType.Length + name.Length);
            var (content, encoding) = serializer.Serialize(order);
            Assert.Equal(OutboxPublishStatus.Published,
                (await publisher.PublishAsync(new OutboxStoredMessage(order.OutboxMessageId, PayloadFormats.TypeId, content, 0, serializer.Format, encoding))).Status);

            var delivered = await reader.BasicGetAsync(queue.QueueName, autoAck: true);
            Assert.NotNull(delivered);
            Assert.Equal(contentType, delivered.BasicProperties.ContentType);
            Assert.Equal(contentEncoding, delivered.BasicProperties.ContentEncoding);
            Assert.Equal(content, delivered.Body.ToArray());
            // The consumer knows only the headers: they say how to decode the body.
            Assert.True(OutboxContentTypes.TryGetFormat(delivered.BasicProperties.ContentType, out var format));
            Assert.True(OutboxContentTypes.TryGetEncoding(delivered.BasicProperties.ContentEncoding, out var bodyEncoding));
            PayloadFormats.AssertSame(order, PayloadFormats.Create(name).DeserializeMemory(delivered.Body, typeof(FormatOrderPlaced), format, bodyEncoding));
        }
    }
}
