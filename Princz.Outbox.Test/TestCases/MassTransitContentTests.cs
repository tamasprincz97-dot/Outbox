using System.Diagnostics.Metrics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using MassTransit;
using MassTransit.Serialization;
using MassTransit.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Princz.Outbox.Test.TestUtils;
using Xunit;

namespace Princz.Outbox.Test.TestCases;

public sealed record NativeOrder(int Number);

/// <summary>
/// <see cref="SystemTextJsonOutboxSerializer.CreateMassTransit"/> and <see cref="MassTransitWireFormat.NativeContent"/> against
/// MassTransit itself: the same JSON, the same correlation id, the same envelope fields.
/// </summary>
public sealed class MassTransitContentTests
{
    public interface IPart { decimal Price { get; } }
    public sealed record Part(decimal Price, string Name, IPart? Inner) : IPart;
    public enum Tier { Basic, Gold }
    public sealed record Line(decimal Amount, decimal? Discount, int Count);

    public sealed record RichOrder
    {
        public Guid OrderId { get; init; } = Guid.Parse("11111111-2222-3333-4444-555555555555");
        public decimal Total { get; init; } = 1234.50m;
        public decimal? NoTotal { get; init; }
        public decimal Large { get; init; } = decimal.MaxValue;
        public double Weight { get; init; } = 2.75;
        public float Ratio { get; init; } = 0.1f;
        public long Sequence { get; init; } = 9007199254740993L;
        public Tier Tier { get; init; } = Tier.Gold;
        public DateTime PlacedAt { get; init; } = new(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        public DateTimeOffset PromisedAt { get; init; } = new(2020, 1, 3, 10, 0, 0, TimeSpan.FromHours(2));
        public TimeSpan Window { get; init; } = TimeSpan.FromMinutes(90);
        public string Name { get; init; } = "Kov\u00e1cs <\"&'> \u0151";
        public string? Nothing { get; init; }
        public byte[] Bytes { get; init; } = [1, 2, 3];
        public List<Line> Lines { get; init; } = [new(10.10m, null, 2), new(0.99m, 0.10m, 1)];
        public Dictionary<string, decimal> Taxes { get; init; } = new() { ["Vat"] = 270.00m, ["eco"] = 0.5m };
        public decimal[] Prices { get; init; } = [1.0m, 2m];
    }

    public sealed record InterfaceOrder(IPart Main, List<IPart> Parts, IReadOnlyDictionary<string, IPart> Named, IPart? None);

    private static string Ours(object message, SystemTextJsonOutboxSerializer? serializer = null) =>
        Encoding.UTF8.GetString((serializer ?? SystemTextJsonOutboxSerializer.CreateMassTransit()).Serialize(message).Content);

    [Fact]
    public void TheJson_IsMassTransits()
    {
        var message = new RichOrder();
        using var ours = JsonDocument.Parse(Ours(message));
        using var native = JsonDocument.Parse(JsonSerializer.SerializeToUtf8Bytes(message, new JsonSerializerOptions(SystemTextJsonMessageSerializer.Options) { WriteIndented = false }));

        static IEnumerable<(string, string)> Members(JsonDocument json) => json.RootElement.EnumerateObject().Select(static p => (p.Name, p.Value.GetRawText())).Order();
        Assert.Equal(Members(native), Members(ours));
        var text = Ours(message);
        Assert.Contains("\"total\":\"1234.50\"", text);
        Assert.Contains("\"amount\":\"10.10\"", text);
        Assert.Contains("\"prices\":[\"1.0\",\"2\"]", text);
        Assert.Contains("\"tier\":1", text);
        Assert.Contains("\"weight\":2.75", text);
        Assert.Contains("\u0151", text);
    }

    [Fact]
    public void AMemberOfAnInterfaceType_IsWrittenWithEveryMemberOfItsObject()
    {
        var part = new Part(1.50m, "outer", new Part(2m, "inner", null));

        var text = Ours(new InterfaceOrder(part, [part], new Dictionary<string, IPart> { ["a"] = part }, null));

        const string json = """{"price":"1.50","name":"outer","inner":{"price":"2","name":"inner","inner":null}}""";
        Assert.Equal("{\"main\":" + json + ",\"parts\":[" + json + "],\"named\":{\"a\":" + json + "},\"none\":null}", text);
    }

    [JsonPolymorphic]
    [JsonDerivedType(typeof(Circle), "circle")]
    public interface IShape;
    public sealed record Circle(decimal Radius) : IShape;
    public sealed record Drawing(IShape Shape);

    [Fact]
    public void SettingsOfTheCaller_Stay()
    {
        var options = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower, Converters = { new JsonStringEnumConverter() } };
        var text = Ours(new RichOrder(), SystemTextJsonOutboxSerializer.CreateMassTransit(options));

        Assert.Contains("\"order_id\"", text);
        Assert.Contains("\"tier\":\"Gold\"", text);
        Assert.Single(options.Converters);
        Assert.Equal("""{"shape":{"$type":"circle","radius":"1.5"}}""", Ours(new Drawing(new Circle(1.5m))));
    }

    [Fact]
    public void ItsOwnJson_ReadsBack_WithDecimalsAsTextOrAsNumbers()
    {
        var serializer = SystemTextJsonOutboxSerializer.CreateMassTransit();
        Assert.Equal(new Line(1.5m, null, 2), JsonSerializer.Deserialize<Line>("""{"amount":"1.5","count":2}""", serializer.Options));
        Assert.Equal(new Line(1.5m, 3m, 2), JsonSerializer.Deserialize<Line>("""{"amount":1.5,"discount":3,"count":2}""", serializer.Options));
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<Line>("""{"amount":"1,5 x"}""", serializer.Options));
    }

    // ------------------------------------------------------------------ correlation id

    private static readonly Guid A = Guid.Parse("aaaaaaaa-0000-4000-8000-000000000001"), B = Guid.Parse("aaaaaaaa-0000-4000-8000-000000000002");

    public sealed record ByInterface(Guid CorrelationId, Guid EventId) : CorrelatedBy<Guid>;
    public sealed class Hidden : CorrelatedBy<Guid>
    {
        Guid CorrelatedBy<Guid>.CorrelationId => A;
        public Guid EventId { get; init; } = B;
    }
    public sealed record ByText(string CorrelationId, Guid EventId) : CorrelatedBy<string>;
    public sealed record ByCorrelation(Guid EventId, Guid CorrelationId);
    public sealed record ByEvent(Guid CommandId, Guid EventId);
    public sealed record ByCommand(Guid CommandId);
    public sealed record ByNullable(Guid? CorrelationId, Guid EventId);
    public sealed record ByOther(Guid OrderId);
    public class OtherCase { public Guid correlationID { get; init; } = A; }

    private static readonly object[] Correlated =
    [
        new ByInterface(A, B), new Hidden(), new ByText("x", B), new ByCorrelation(B, A), new ByEvent(B, A), new ByCommand(A), new ByNullable(A, B),
        // The property is chosen for the type, so no other name is tried for these three.
        new ByNullable(null, B), new ByNullable(Guid.Empty, B), new ByCorrelation(B, Guid.Empty), new ByOther(A), new OtherCase(),
    ];

    [Fact]
    public async Task TheCorrelationId_IsTheOneMassTransitGives()
    {
        await using var provider = new ServiceCollection().AddMassTransitTestHarness().BuildServiceProvider(true);
        var harness = provider.GetRequiredService<ITestHarness>();
        await harness.Start();
        var serializer = SystemTextJsonOutboxSerializer.CreateMassTransit();
        foreach (var message in Correlated)
        {
            Guid? native = null;
            await harness.Bus.Publish(message, Pipe.Execute<PublishContext>(context => native = context.CorrelationId));
            Assert.True(native == OutboxEventId.CorrelationOf(message, serializer), $"{message}: MassTransit {native}, outbox {OutboxEventId.CorrelationOf(message, serializer)}");
            Assert.Null(OutboxEventId.CorrelationOf(message, new SystemTextJsonOutboxSerializer(new())));
        }
        await harness.Stop();
    }

    public sealed record Both(Guid? CorrelationId) : IOutboxCorrelated;

    [Fact]
    public void ARuleOfTheApplication_ComesBeforeMassTransits_AndAnExplicitIdBeforeAll()
    {
        var serializer = SystemTextJsonOutboxSerializer.CreateMassTransit().CorrelateBy<ByOther>(m => m.OrderId).CorrelateBy<ByCommand>(_ => null);

        Assert.Equal(A, OutboxEventId.CorrelationOf(new ByOther(A), serializer));
        Assert.Null(OutboxEventId.CorrelationOf(new ByCommand(A), serializer));
        Assert.Equal(B, OutboxEventId.CorrelationOf(new ByOther(A), serializer, new() { CorrelationId = B }));
        Assert.Equal(A, OutboxEventId.CorrelationOf(new Both(A), serializer));
        Assert.Throws<InvalidOperationException>(() => new SystemTextJsonOutboxSerializer(new()).CorrelateBy<ByOther>(m => m.OrderId));
    }

    // ------------------------------------------------------------------ wire format

    private const int TypeId = 9977;

    static MassTransitContentTests() => MessageTypeHelper.Add(TypeId, typeof(NativeOrder));

    private static readonly Uri Host = new("rabbitmq://broker/orders/");

    private static OutboxStoredMessage Row(Guid? correlationId = null) => new(OutboxMessageIds.New(new(2026, 11, 17, 10, 0, 0, TimeSpan.Zero)), TypeId,
        "{\"number\":1}"u8.ToArray(), 0, OutboxContentFormat.Json, OutboxContentEncoding.None, default, correlationId);

    private static OutboxAmqpWireFormat Resolve(Action<MassTransitWireFormat> configure)
    {
        Assert.Equal(OutboxWireResolution.Format, new OutboxWireFormats().MassTransit<NativeOrder>(configure).ResolveAmqp(TypeId, out var format));
        return format!;
    }

    private static string Write(OutboxAmqpWireFormat format, in OutboxStoredMessage row)
    {
        var bytes = new byte[format.Envelope!.GetLength(row)];
        format.Envelope.Write(row, bytes);
        return Encoding.UTF8.GetString(bytes);
    }

    [Fact]
    public void NativeContent_AddsTheConversationAndTheAddresses_AndTheMessageIdStartsAConversation()
    {
        var format = Resolve(m => m.Publish().NativeContent(Host, "order service"));
        var row = Row(A);
        const string exchange = "Princz.Outbox.Test.TestCases:NativeOrder";
        const string addresses = "\"sourceAddress\":\"rabbitmq://broker/orders/order%20service\",\"destinationAddress\":\"rabbitmq://broker/orders/" + exchange + "\"";

        var urns = JsonSerializer.Serialize(format.Envelope!.Urns);
        string Rest(string headers) => $$""","messageType":{{urns}},"message":{"number":1},"sentTime":"2026-11-17T10:00:00.0000000Z"{{headers}}}""";
        Assert.Equal($$"""{"messageId":"{{row.Id}}","correlationId":"{{A}}","conversationId":"{{row.Id}}",{{addresses}}""" + Rest(""), Write(format, row));

        var outside = Guid.NewGuid();
        var full = row.WithMetadata($$$"""{"v":2,"messageId":"{{{outside}}}","conversationId":"{{{B}}}","initiatorId":"{{{A}}}","headers":{"a":1.0,"b":"\u0151"}}""");
        Assert.Equal($$"""{"messageId":"{{outside}}","correlationId":"{{A}}","conversationId":"{{B}}","initiatorId":"{{A}}",{{addresses}}"""
            + Rest(""","headers":{"a":1.0,"b":"\u0151"}"""), Write(format, full));
        Assert.Contains($"\"conversationId\":\"{outside}\"", Write(format, row.WithOutsideId(outside)));
    }

    // Without the setting a row without the new values keeps its bytes (the golden test in OutboxWireFormatsTests), and one with
    // them loses nothing.
    [Fact]
    public void WithoutNativeContent_StoredValuesAreStillSent()
    {
        var format = Resolve(m => m.Publish());
        Assert.DoesNotContain("conversationId", Write(format, Row()));
        var text = Write(format, Row().WithMetadata($$$"""{"v":2,"conversationId":"{{{B}}}","headers":{"a":true}}"""));
        Assert.Contains($"\"conversationId\":\"{B}\",\"messageType\"", text);
        Assert.EndsWith(""","headers":{"a":true}}""", text);
        Assert.DoesNotContain("Address", text);
    }

    [Fact]
    public void RawJson_CarriesTheSameValuesAsHeaders()
    {
        var headers = Resolve(m => m.Publish().RawJson().NativeContent(Host, "orders-api")).Headers.ToDictionary(h => h.Name);
        Assert.Equal(["ConversationId", "CorrelationId", "MT-Activity-Id", "MT-Host-Info", "MT-InitiatorId", "MT-MessageType", "MT-Source-Address", "MessageId"],
            headers.Keys.Order(StringComparer.Ordinal));
        Assert.Equal("{}", headers["MT-Host-Info"].Constant);
        Assert.Equal("rabbitmq://broker/orders/orders-api", headers["MT-Source-Address"].Constant);
        Assert.Equal(OutboxWireValue.ConversationId, headers["ConversationId"].Value);
    }

    [Theory]
    [InlineData("http://broker/orders")]
    [InlineData("rabbitmq://user:secret@broker/orders")]
    [InlineData("rabbitmq://broker/orders?heartbeat=5")]
    [InlineData("/orders")]
    public void AHostAddressThatIsNone_IsRefused_WithoutRepeatingAPassword(string address)
    {
        var error = Assert.Throws<ArgumentException>(() => Resolve(m => m.Publish().NativeContent(new Uri(address, UriKind.RelativeOrAbsolute), "orders")));
        Assert.DoesNotContain("secret", error.Message);
    }

    [Fact]
    public void NativeContent_NeedsARabbitMqDestination() =>
        Assert.Contains("destination", Assert.Throws<ArgumentException>(() => Resolve(m => m.NativeContent(Host, "orders"))).Message);

    [Fact]
    public async Task TheStart_FailsForATypeWhoseSerializerIsNotNative()
    {
        async Task StartAsync(IOutboxSerializer? serializer)
        {
            var services = new ServiceCollection();
            if (serializer is not null) services.AddSingleton(serializer);
            await using var provider = services
                .AddOutboxWireFormats(new OutboxWireFormats().MassTransit<NativeOrder>(m => m.Publish().NativeContent(Host, "orders"))).BuildServiceProvider();
            foreach (var service in provider.GetServices<IHostedService>()) await service.StartAsync(default);
        }

        await StartAsync(SystemTextJsonOutboxSerializer.CreateMassTransit());
        // A host that only dispatches has no serializer.
        await StartAsync(null);
        Assert.Contains("CreateMassTransit", (await Assert.ThrowsAsync<InvalidOperationException>(() => StartAsync(new SystemTextJsonOutboxSerializer(new())))).Message);
    }

    // A message without anything to store, outside a consumer: the check for a consumed message is free.
    [Fact]
    public void MetadataOf_AnOrdinaryMessage_AllocatesNothing()
    {
        var serializer = SystemTextJsonOutboxSerializer.CreateMassTransit();
        var message = new NativeOrder(1);
        OutboxEventId.MetadataOf(message, serializer);
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 1000; i++) OutboxEventId.MetadataOf(message, serializer);
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }
}
