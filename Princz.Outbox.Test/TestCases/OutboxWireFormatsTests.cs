using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using MassTransit;
using MassTransit.RabbitMqTransport;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Princz.Outbox.Serialization.MessagePack;
using Princz.Outbox.Test.TestUtils;
using Princz.Outbox.Test.WireContracts;
using Wolverine.Util;
using Xunit;

namespace Princz.Outbox.Test.WireContracts
{
    // Top-level types: the computed names cover plain types only.
    public interface IOrderEvent
    {
        Guid OrderId { get; }
    }

    public abstract record OrderEventBase : IOrderEvent
    {
        public Guid OrderId { get; init; }
    }

    public sealed record OrderPlaced : OrderEventBase, IOutboxEvent
    {
        public Guid OutboxMessageId { get; init; }
        public decimal Amount { get; init; }
    }

    public sealed record PlainMessage(string Text);

    [MessageUrn("custom-urn")]
    public sealed record UrnAttributed(string Text);

    [EntityName("custom-entity")]
    public record EntityAttributed(string Text);

    public sealed record DerivedFromAttributed(string Text) : EntityAttributed(Text);

    [Wolverine.Attributes.MessageIdentity("alias")]
    public sealed record IdentityAttributed(string Text);

    public sealed record Wrapper<T>(T Value);

    public static class Holder
    {
        public sealed record Nested(string Text);

        public interface INestedContract
        {
        }
    }

    public sealed record WithNestedContract(string Text) : Holder.INestedContract;

    public sealed record CacheLate(string Text);

    // Never given a type id: the start-up check must refuse a wire format for it.
    public sealed record WithoutTypeId(string Text);
}

namespace Princz.Outbox.Test.TestCases
{
    /// <summary>Wire formats without a broker (interop design, sections 2 to 4): the naming rules against the frameworks'
    /// own, the registry's merge and resolution rules, the MassTransit envelope bytes and the start-up check.</summary>
    public sealed class OutboxWireFormatsTests
    {
        // Ids of their own: MessageTypeHelper is process-wide.
        static OutboxWireFormatsTests()
        {
            MessageTypeHelper.Add(9701, typeof(OrderPlaced));
            MessageTypeHelper.Add(9702, typeof(PlainMessage));
        }

        public static TheoryData<Type> PlainTypes => [typeof(OrderPlaced), typeof(PlainMessage), typeof(IOrderEvent), typeof(OrderEventBase)];

        [Theory]
        [MemberData(nameof(PlainTypes))]
        public void Names_OfAPlainType_EqualTheFrameworksOwn(Type type)
        {
            Assert.Equal(MessageUrn.ForTypeString(type), OutboxWireNames.MassTransitUrn(type));
            Assert.Equal(type.ToMessageTypeName(), OutboxWireNames.WolverineTypeName(type));
            var entityName = (string)typeof(OutboxWireFormatsTests).GetMethod(nameof(MassTransitEntityName), System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!
                .MakeGenericMethod(type).Invoke(null, null)!;
            Assert.Equal(entityName, OutboxWireNames.MassTransitEntityName(type));
        }

        private static string MassTransitEntityName<T>() =>
            ((IEntityNameFormatter)new MessageNameFormatterEntityNameFormatter(new RabbitMqMessageNameFormatter())).FormatEntityName<T>();

        [Theory]
        [InlineData(typeof(OrderPlaced))]
        [InlineData(typeof(PlainMessage))]
        public void UrnList_EqualsWhatMassTransitsPublisherLists(Type type) =>
            Assert.Equal(MessageTypeCache.GetMessageTypeNames(type), OutboxWireNames.MassTransitUrns(type));

        [Fact]
        public void UrnList_OfOrderPlaced_HasItsBaseRecordAndInterfaces()
        {
            var urns = OutboxWireNames.MassTransitUrns(typeof(OrderPlaced));
            Assert.Equal("urn:message:Princz.Outbox.Test.WireContracts:OrderPlaced", urns[0]);
            Assert.Contains("urn:message:Princz.Outbox.Test.WireContracts:OrderEventBase", urns);
            Assert.Contains("urn:message:Princz.Outbox.Test.WireContracts:IOrderEvent", urns);
            Assert.DoesNotContain(urns, u => u.Contains("System", StringComparison.Ordinal));
        }

        public static TheoryData<Type, string> NotPlain => new()
        {
            { typeof(Holder.Nested), "is nested" },
            { typeof(Wrapper<PlainMessage>), "is generic" },
            { typeof(UrnAttributed), "[MessageUrnAttribute]" },
            { typeof(EntityAttributed), "[EntityNameAttribute]" },
            { typeof(DerivedFromAttributed), "on its base class" },
            { typeof(WithNestedContract), "is nested" },
        };

        [Theory]
        [MemberData(nameof(NotPlain))]
        public void MassTransitRegistration_OfATypeThatIsNotPlain_Throws_AndAsksForTheUrns(Type type, string reason)
        {
            var register = typeof(OutboxWireFormatsTests).GetMethod(nameof(RegisterMassTransit), System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!
                .MakeGenericMethod(type);
            var error = Assert.IsType<ArgumentException>(Assert.Throws<System.Reflection.TargetInvocationException>(() => register.Invoke(null, [null])).InnerException);
            Assert.Contains(reason, error.Message, StringComparison.Ordinal);
            Assert.Contains("Urns", error.Message, StringComparison.Ordinal);
            // With the names set, the same type registers.
            register.Invoke(null, [(Action<MassTransitWireFormat>)(m => m.Urns("urn:message:x").EntityName("x").Publish())]);
        }

        private static void RegisterMassTransit<T>(Action<MassTransitWireFormat>? configure) => new OutboxWireFormats().MassTransit<T>(configure ?? (m => m.SendToQueue("q")));

        [Fact]
        public void WolverineRegistration_OfAnAttributedType_Throws_AndAsksForTheTypeName()
        {
            var error = Assert.Throws<ArgumentException>(() => new OutboxWireFormats().Wolverine<IdentityAttributed>(w => w.SendToQueue("q")));
            Assert.Contains("[MessageIdentityAttribute]", error.Message, StringComparison.Ordinal);
            Assert.Contains("TypeName", error.Message, StringComparison.Ordinal);
            new OutboxWireFormats().Wolverine<IdentityAttributed>(w => w.TypeName("alias").SendToQueue("q"));
            // Raw JSON sends no name, so it needs none.
            new OutboxWireFormats().Wolverine<IdentityAttributed>(w => w.RawJson().SendToQueue("q"));
        }

        [Fact]
        public void KafkaOnlyMassTransitFormat_NeedsNoUrn()
        {
            var formats = new OutboxWireFormats().MassTransit<Holder.Nested>(m => m.ToTopic("stock"));
            MessageTypeHelper.Add(9703, typeof(Holder.Nested));
            Assert.Equal(OutboxWireResolution.Format, formats.ResolveHeaders(9703, OutboxWireTransport.Kafka, out var kafka));
            Assert.Equal("stock", kafka!.Destination);
            Assert.Equal(["MessageId", "CorrelationId", "ConversationId", "MT-InitiatorId", "MT-Activity-Id"], kafka.Headers.Select(h => h.Name));
            Assert.Throws<InvalidOperationException>(() => formats.Validate(OutboxWireTransport.RabbitMq));
        }

        [Fact]
        public void MassTransitEnvelope_ToAQueue_ResolvesForRabbitMq()
        {
            var formats = new OutboxWireFormats().MassTransit<OrderPlaced>(m => m.SendToQueue("order-placed").RetryMissingDestinationAfter(TimeSpan.FromMinutes(10)));
            formats.Validate(OutboxWireTransport.RabbitMq);
            Assert.Equal(OutboxWireResolution.Format, formats.ResolveAmqp(9701, out var format));
            Assert.Equal("", format!.Exchange);
            Assert.Equal("order-placed", format.RoutingKey);
            Assert.Equal("application/vnd.masstransit+json", format.ContentType);
            Assert.Null(format.TypeName);
            Assert.Equal(OutboxWireNames.MassTransitUrns(typeof(OrderPlaced)), format.Envelope!.Urns);
            Assert.Equal([new OutboxWireHeader("MT-Activity-Id", OutboxWireValue.TraceParent)], format.Headers);
            Assert.Equal(TimeSpan.FromMinutes(10), format.RetryMissingDestinationAfter);
        }

        [Fact]
        public void PublishDestinations_AreTheFrameworksTypeExchanges()
        {
            var massTransit = new OutboxWireFormats().MassTransit<OrderPlaced>(m => m.Publish());
            massTransit.ResolveAmqp(9701, out var mt);
            Assert.Equal(("Princz.Outbox.Test.WireContracts:OrderPlaced", ""), (mt!.Exchange, mt.RoutingKey));

            var wolverine = new OutboxWireFormats().Wolverine<OrderPlaced>(w => w.Publish("pfx"));
            wolverine.ResolveAmqp(9701, out var w);
            Assert.Equal("pfx-Princz.Outbox.Test.WireContracts.OrderPlaced", w!.Exchange);
            Assert.Equal("Princz.Outbox.Test.WireContracts.OrderPlaced", w.TypeName);
            Assert.Equal("application/json", w.ContentType);
            Assert.Null(w.Envelope);
        }

        [Fact]
        public void MassTransitRawJson_AndWolverineNative_MergeIntoOneMessage()
        {
            var formats = new OutboxWireFormats()
                .MassTransit<OrderPlaced>(m => m.RawJson().ToExchange("orders"))
                .Wolverine<OrderPlaced>(w => w.ToExchange("orders"));
            formats.ResolveAmqp(9701, out var format);
            Assert.Equal("orders", format!.Exchange);
            Assert.Null(format.Envelope);
            Assert.Equal("application/json", format.ContentType);
            Assert.Equal(typeof(OrderPlaced).FullName, format.TypeName);
            Assert.Equal(["MT-MessageType", "MT-Activity-Id", "ConversationId", "MT-InitiatorId", "parent-id"], format.Headers.Select(h => h.Name));
            Assert.Equal(string.Join(';', OutboxWireNames.MassTransitUrns(typeof(OrderPlaced))), format.Headers[0].Constant);
        }

        [Fact]
        public void MassTransitEnvelope_AndWolverineInterop_MergeIntoOneMessage()
        {
            var formats = new OutboxWireFormats()
                .Wolverine<OrderPlaced>(w => w.MassTransitInterop().SendToQueue("shipping"))
                .MassTransit<OrderPlaced>(m => m.SendToQueue("shipping"));
            formats.ResolveAmqp(9701, out var format);
            Assert.NotNull(format!.Envelope);
            Assert.Equal(typeof(OrderPlaced).FullName, format.TypeName);
            Assert.Equal(["MT-Activity-Id"], format.Headers.Select(h => h.Name));
            Assert.Throws<InvalidOperationException>(() => formats.Validate(OutboxWireTransport.Kafka));
        }

        [Theory]
        [InlineData("body")]
        [InlineData("destination")]
        [InlineData("content type")]
        [InlineData("RetryMissingDestinationAfter")]
        public void RegistrationsThatDisagree_Throw_AndNameTheMember(string member)
        {
            // Raw JSON on both sides gives the same body, so only the content type (application/json against as stored) differs.
            var formats = new OutboxWireFormats().MassTransit<OrderPlaced>(m =>
                (member == "content type" ? m.RawJson() : m).SendToQueue("q").RetryMissingDestinationAfter(TimeSpan.FromSeconds(1)));
            Action<WolverineWireFormat> wolverine = member switch
            {
                "body" => w => w.SendToQueue("q"),
                "destination" => w => w.MassTransitInterop().SendToQueue("other"),
                "content type" => w => w.RawJson().SendToQueue("q"),
                _ => w => w.MassTransitInterop().SendToQueue("q").RetryMissingDestinationAfter(TimeSpan.FromSeconds(2)),
            };
            var error = Assert.Throws<ArgumentException>(() => formats.Wolverine<OrderPlaced>(wolverine));
            Assert.Contains(member, error.Message, StringComparison.Ordinal);
        }

        [Fact]
        public void ASecondRegistrationOfOneFramework_Throws()
        {
            var formats = new OutboxWireFormats().Wolverine<OrderPlaced>(w => w.SendToQueue("q"));
            Assert.Throws<ArgumentException>(() => formats.Wolverine<OrderPlaced>(w => w.SendToQueue("q")));
        }

        [Theory]
        [InlineData("MassTransit")]
        [InlineData("Wolverine")]
        public void AThirdRegistration_AfterAMergedPair_Throws_AndKeepsThePair(string framework)
        {
            var formats = new OutboxWireFormats()
                .MassTransit<OrderPlaced>(m => m.RawJson().ToExchange("orders"))
                .Wolverine<OrderPlaced>(w => w.ToExchange("orders"));
            // The same arguments again, so only the framework check can refuse it.
            var error = Assert.Throws<ArgumentException>(() => _ = framework == "MassTransit"
                ? formats.MassTransit<OrderPlaced>(m => m.RawJson().ToExchange("orders"))
                : formats.Wolverine<OrderPlaced>(w => w.ToExchange("orders")));
            Assert.Contains($"already has a {framework} wire format", error.Message, StringComparison.Ordinal);
            formats.ResolveAmqp(9701, out var format);
            Assert.Equal(typeof(OrderPlaced).FullName, format!.TypeName);
            Assert.Equal(["MT-MessageType", "MT-Activity-Id", "ConversationId", "MT-InitiatorId", "parent-id"], format.Headers.Select(h => h.Name));
        }

        [Fact]
        public void KafkaOnlyRegistrations_OfBothFrameworks_MergeTheirHeaders()
        {
            var formats = new OutboxWireFormats().MassTransit<OrderPlaced>(m => m.ToTopic("orders")).Wolverine<OrderPlaced>(w => w.ToTopic("orders"));
            formats.ResolveHeaders(9701, OutboxWireTransport.Kafka, out var kafka);
            Assert.Equal(["MessageId", "CorrelationId", "ConversationId", "MT-InitiatorId", "MT-Activity-Id", "message-type", "id", "parent-id"], kafka!.Headers.Select(h => h.Name));
            Assert.Equal(typeof(OrderPlaced).FullName, kafka.TypeName);
        }

        [Fact]
        public void Validate_RefusesWhatATransportCannotSend()
        {
            Assert.Contains("NATS", Assert.Throws<InvalidOperationException>(() =>
                new OutboxWireFormats().MassTransit<OrderPlaced>().Validate(OutboxWireTransport.Nats)).Message, StringComparison.Ordinal);
            Assert.Throws<InvalidOperationException>(() =>
                new OutboxWireFormats().Wolverine<OrderPlaced>(w => w.MassTransitInterop()).Validate(OutboxWireTransport.Nats));
            // A destination of another transport is a configuration error, not a fallback to the publisher's own routing.
            Assert.Throws<InvalidOperationException>(() =>
                new OutboxWireFormats().Wolverine<OrderPlaced>(w => w.SendToQueue("q")).Validate(OutboxWireTransport.Kafka));
            Assert.Throws<InvalidOperationException>(() =>
                new OutboxWireFormats().Wolverine<OrderPlaced>(w => w.ToSubject("s")).Validate(OutboxWireTransport.RabbitMq));
            // No destination: the publisher's own, on every transport the format supports.
            var anywhere = new OutboxWireFormats().Wolverine<OrderPlaced>();
            anywhere.Validate(OutboxWireTransport.RabbitMq);
            anywhere.Validate(OutboxWireTransport.Kafka);
            anywhere.Validate(OutboxWireTransport.Nats);
            anywhere.ResolveHeaders(9701, OutboxWireTransport.Nats, out var nats);
            Assert.Null(nats!.Destination);
        }

        [Fact]
        public void Resolve_SaysNone_ForATypeWithoutAFormat_AndUnknownType_ForAnUnregisteredId()
        {
            var formats = new OutboxWireFormats().MassTransit<OrderPlaced>();
            Assert.Equal(OutboxWireResolution.None, formats.ResolveAmqp(9702, out var none));
            Assert.Null(none);
            Assert.Equal(OutboxWireResolution.UnknownType, formats.ResolveAmqp(979_999, out _));
            Assert.Equal(OutboxWireResolution.UnknownType, formats.ResolveHeaders(979_999, OutboxWireTransport.Kafka, out _));
        }

        [Fact]
        public void WireCache_NeverStoresAnUnknownType_BuildsAFormatOnce_AndRejectsARowTheFormatCannotTake()
        {
            const int lateId = 9704;
            var built = 0;
            var formats = new OutboxWireFormats().MassTransit<OrderPlaced>(m => m.SendToQueue("orders")).Wolverine<CacheLate>(w => w.SendToQueue("late"));
            var cache = new OutboxWireCache<string>(formats, format =>
            {
                built++;
                return format.RoutingKey;
            });

            // Unknown twice: an answer that was stored would stay after the id is registered.
            for (var i = 0; i < 2; i++)
            {
                Assert.False(cache.TryGet(Row("{}") with { TypeId = lateId }, out var none, out var unknown));
                Assert.Null(none);
                Assert.Equal(OutboxPublishStatus.UnknownType, unknown.Status);
            }
            MessageTypeHelper.Add(lateId, typeof(CacheLate));
            Assert.True(cache.TryGet(Row("{}") with { TypeId = lateId }, out var late, out _));
            Assert.Equal("late", late);

            // A type without a format: the publisher's own, with no row check.
            Assert.True(cache.TryGet(Row("[1]", format: OutboxContentFormat.MessagePack) with { TypeId = 9702 }, out var plain, out _));
            Assert.Null(plain);

            Assert.True(cache.TryGet(Row("{}"), out var orders, out _));
            Assert.True(cache.TryGet(Row("{}"), out _, out _));
            Assert.Equal("orders", orders);
            Assert.Equal(2, built);

            // The envelope needs an object; every format needs plain JSON.
            Assert.False(cache.TryGet(Row("[1]"), out _, out var noObject));
            Assert.Equal(OutboxPublishStatus.Rejected, noObject.Status);
            Assert.Contains("object", noObject.Error, StringComparison.Ordinal);
            Assert.True(cache.TryGet(Row("[1]") with { TypeId = lateId }, out _, out _));
            Assert.False(cache.TryGet(Row("{}", format: OutboxContentFormat.MessagePack) with { TypeId = lateId }, out _, out var binary));
            Assert.Equal(OutboxPublishStatus.Rejected, binary.Status);
        }

        [Fact]
        public void WireCache_ForHeaders_ResolvesItsOwnTransport_AndIsRefusedForARegistryTheTransportCannotSend()
        {
            var formats = new OutboxWireFormats().Wolverine<PlainMessage>(w => w.ToTopic("stock").ToSubject("stock.events"));
            var kafka = new OutboxWireCache<string>(formats, OutboxWireTransport.Kafka, format => format.Destination!);
            var nats = new OutboxWireCache<string>(formats, OutboxWireTransport.Nats, format => format.Destination!);

            Assert.True(kafka.TryGet(Row("[1]") with { TypeId = 9702 }, out var topic, out _));
            Assert.True(nats.TryGet(Row("[1]") with { TypeId = 9702 }, out var subject, out _));
            Assert.Equal("stock", topic);
            Assert.Equal("stock.events", subject);

            // Created with the publisher: a registry the transport cannot send stops it there, not on the first message.
            Assert.Throws<InvalidOperationException>(() => new OutboxWireCache<string>(formats, _ => ""));
            Assert.Throws<InvalidOperationException>(() => new OutboxWireCache<string>(new OutboxWireFormats().MassTransit<OrderPlaced>(), OutboxWireTransport.Nats, _ => ""));
            Assert.Throws<ArgumentOutOfRangeException>(() => new OutboxWireCache<string>(new OutboxWireFormats(), OutboxWireTransport.RabbitMq, _ => ""));
        }

        [Fact]
        public void EntityName_WithoutPublish_Throws_SoTheNameIsNeverDropped()
        {
            var error = Assert.Throws<ArgumentException>(() => new OutboxWireFormats().MassTransit<OrderPlaced>(m => m.EntityName("orders").SendToQueue("q")));
            Assert.Contains("Publish()", error.Message, StringComparison.Ordinal);
            new OutboxWireFormats().MassTransit<OrderPlaced>(m => m.EntityName("orders").Publish()).ResolveAmqp(9701, out var format);
            Assert.Equal("orders", format!.Exchange);
        }

        [Fact]
        public void Registry_FreezesAtTheFirstRead()
        {
            var formats = new OutboxWireFormats().MassTransit<OrderPlaced>();
            formats.ResolveAmqp(9701, out _);
            Assert.Throws<InvalidOperationException>(() => formats.Wolverine<PlainMessage>());
        }

        [Fact]
        public void Names_AreChecked_WhenTheFormatIsBuilt()
        {
            Assert.Throws<ArgumentException>(() => new OutboxWireFormats().MassTransit<OrderPlaced>(m => m.Urns("urn:message:a;b")));
            Assert.Throws<ArgumentException>(() => new OutboxWireFormats().MassTransit<OrderPlaced>(m => m.Urns(" urn:message:a")));
            Assert.Throws<ArgumentException>(() => new OutboxWireFormats().Wolverine<OrderPlaced>(w => w.TypeName("")));
            // The NATS client refuses a subject with whitespace anywhere in it, on every publish.
            Assert.Throws<ArgumentException>(() => new OutboxWireFormats().Wolverine<OrderPlaced>(w => w.ToSubject("orders placed")));
            Assert.Throws<ArgumentException>(() => new OutboxWireFormats().Wolverine<OrderPlaced>(w => w.SendToQueue("a").ToExchange("b")));
            Assert.Throws<ArgumentException>(() => new OutboxWireFormats().Wolverine<OrderPlaced>(w => w.RawJson().MassTransitInterop()));
            Assert.Throws<ArgumentOutOfRangeException>(() => new OutboxWireFormats().Wolverine<OrderPlaced>(w => w.RetryMissingDestinationAfter(TimeSpan.Zero)));
        }

        // A refused name leaves the builder as it was, so a callback that catches the error can leave it out or try another.
        [Fact]
        public void RefusedDestination_IsNotKept()
        {
            var skipped = new OutboxWireFormats().Wolverine<PlainMessage>(w =>
            {
                try { w.ToSubject("orders placed"); } catch (ArgumentException) { }
            });
            Assert.True(new OutboxWireCache<string?>(skipped, OutboxWireTransport.Nats, format => format.Destination).TryGet(Row("[1]") with { TypeId = 9702 }, out var none, out _));
            Assert.Null(none);

            var replaced = new OutboxWireFormats().Wolverine<PlainMessage>(w =>
            {
                try { w.ToSubject("orders placed"); } catch (ArgumentException) { }
                w.ToSubject("orders.placed");
            });
            Assert.True(new OutboxWireCache<string?>(replaced, OutboxWireTransport.Nats, format => format.Destination).TryGet(Row("[1]") with { TypeId = 9702 }, out var subject, out _));
            Assert.Equal("orders.placed", subject);

            new OutboxWireFormats().Wolverine<PlainMessage>(w =>
            {
                try { w.ToExchange("orders", null!); } catch (ArgumentNullException) { }
                w.ToExchange("orders", "placed");
            });
            new OutboxWireFormats().Wolverine<PlainMessage>(w =>
            {
                try { w.Publish(" app"); } catch (ArgumentException) { }
                w.ToExchange("orders", "placed");
            });
            new OutboxWireFormats().Wolverine<PlainMessage>(w =>
            {
                try { w.MassTransitInterop("urn:message:a;b"); } catch (ArgumentException) { }
                w.RawJson();
            });
        }

        private static readonly DateTimeOffset RowTime = new(2026, 11, 17, 10, 0, 0, 123, TimeSpan.Zero);

        private static OutboxStoredMessage Row(string json, Guid? correlationId = null, OutboxContentFormat format = OutboxContentFormat.Json,
            OutboxContentEncoding encoding = OutboxContentEncoding.None) =>
            new(OutboxMessageIds.New(RowTime), 9701, Encoding.UTF8.GetBytes(json), 0, format, encoding, default, correlationId);

        private static string WriteEnvelope(MassTransitEnvelope envelope, in OutboxStoredMessage row)
        {
            var bytes = new byte[envelope.GetLength(row)];
            envelope.Write(row, bytes);
            return Encoding.UTF8.GetString(bytes);
        }

        [Fact]
        public void Envelope_IsTheGoldenBytes_WithTheStoredJsonSplicedIn()
        {
            var envelope = new MassTransitEnvelope(["urn:message:A:B", "urn:message:A:\"Q\""]);
            var correlationId = Guid.NewGuid();
            var row = Row("{\"amount\":1.50, \"tier\":2}", correlationId);
            Assert.Equal(
                $"{{\"messageId\":\"{row.Id:D}\",\"correlationId\":\"{correlationId:D}\",\"messageType\":[\"urn:message:A:B\",\"urn:message:A:\\u0022Q\\u0022\"]," +
                "\"message\":{\"amount\":1.50, \"tier\":2},\"sentTime\":\"2026-11-17T10:00:00.1230000Z\"}",
                WriteEnvelope(envelope, row));
            // The same row gives the same bytes on every attempt.
            Assert.Equal(WriteEnvelope(envelope, row), WriteEnvelope(envelope, row));
        }

        [Fact]
        public void Envelope_OfARowWithAnOutsideId_CarriesIt_AndKeepsTheTimeOfTheRow()
        {
            var envelope = new MassTransitEnvelope(["urn:message:A:B"]);
            var row = Row("{\"a\":1}");
            var outside = Guid.NewGuid();

            Assert.Equal(WriteEnvelope(envelope, row).Replace(row.Id.ToString("D"), outside.ToString("D"), StringComparison.Ordinal),
                WriteEnvelope(envelope, row.WithOutsideId(outside)));
        }

        [Fact]
        public void Envelope_WithoutACorrelationId_LeavesTheFieldOut_AndIsValidJson()
        {
            var row = Row("{\"a\":1}");
            var text = WriteEnvelope(new MassTransitEnvelope(["urn:message:A:B"]), row);
            using var document = JsonDocument.Parse(text);
            Assert.False(document.RootElement.TryGetProperty("correlationId", out _));
            Assert.Equal(row.Id, document.RootElement.GetProperty("messageId").GetGuid());
            Assert.Equal(OutboxMessageIds.GetTimestamp(row.Id), document.RootElement.GetProperty("sentTime").GetDateTimeOffset());
            Assert.Equal(1, document.RootElement.GetProperty("message").GetProperty("a").GetInt32());
        }

        /// <summary>An id that is not time ordered can carry a time past the last date there is; its row is still sent.</summary>
        [Fact]
        public void Envelope_OfAnIdWhoseTimeIsPastTheLastDate_WritesTheLastDate()
        {
            // The first 48 bits are the time in milliseconds: all ones is far past year 9999.
            var row = Row("{\"a\":1}") with { Id = new Guid("ffffffff-ffff-7000-8000-000000000001") };
            Assert.True(OutboxMessageIds.GetUnixMilliseconds(row.Id) > DateTimeOffset.MaxValue.ToUnixTimeMilliseconds());

            using var document = JsonDocument.Parse(WriteEnvelope(new MassTransitEnvelope(["urn:message:A:B"]), row));

            Assert.Equal(row.Id, document.RootElement.GetProperty("messageId").GetGuid());
            Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.MaxValue.ToUnixTimeMilliseconds()),
                document.RootElement.GetProperty("sentTime").GetDateTimeOffset());
        }

        [Fact]
        public void RejectReason_RefusesRowsThatAreNotPlainJson_AndNonObjectsForTheEnvelope()
        {
            Assert.Null(OutboxWireFormats.RejectReason(Row(" \r\n{\"a\":1}"), envelope: true));
            Assert.Null(OutboxWireFormats.RejectReason(Row("[1]"), envelope: false));
            Assert.Contains("MessagePack", OutboxWireFormats.RejectReason(Row("{}", format: OutboxContentFormat.MessagePack), envelope: false), StringComparison.Ordinal);
            Assert.NotNull(OutboxWireFormats.RejectReason(Row("{}", encoding: OutboxContentEncoding.ZstdDictionary), envelope: false));
            // Only the receiver of Princz.Messaging decodes, and it reads JSON too.
            Assert.Null(OutboxWireFormats.RejectReason(Row("{}", encoding: OutboxContentEncoding.ZstdDictionary), envelope: false, takesEncodedRows: true));
            Assert.NotNull(OutboxWireFormats.RejectReason(Row("{}", format: OutboxContentFormat.MessagePack, encoding: OutboxContentEncoding.ZstdDictionary), envelope: false, takesEncodedRows: true));
            Assert.NotNull(OutboxWireFormats.RejectReason(Row("[1]"), envelope: true));
            Assert.NotNull(OutboxWireFormats.RejectReason(Row("\uFEFF{\"a\":1}"), envelope: true));
            Assert.NotNull(OutboxWireFormats.RejectReason(Row(""), envelope: true));
        }

        [Fact]
        public async Task StartUpCheck_RefusesAnInteropTypeWhoseSerializerIsNotJson()
        {
            var json = new SystemTextJsonOutboxSerializer(new JsonSerializerOptions());
            var messagePack = MessagePackOutboxSerializer.CreateRabbitMqDefault(useLz4: false);

            await CheckAsync(new ServiceCollection().AddOutboxSerializers(messagePack, s => s.For<OrderPlaced>(json)));
            await CheckAsync(new ServiceCollection());
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => CheckAsync(new ServiceCollection().AddOutboxSerializers(json, s => s.For<OrderPlaced>(messagePack))));
            Assert.Contains(nameof(OrderPlaced), error.Message, StringComparison.Ordinal);
            Assert.Throws<InvalidOperationException>(() => new ServiceCollection().AddOutboxWireFormats(new OutboxWireFormats()).AddOutboxWireFormats(new OutboxWireFormats()));
        }

        [Fact]
        public async Task StartUpCheck_RefusesAZstdWrappedJsonSerializer()
        {
            var json = new SystemTextJsonOutboxSerializer(new JsonSerializerOptions());
            var zstd = new Princz.Outbox.Compression.Zstd.ZstdDictionaryOutboxSerializer(json, Princz.Outbox.Test.TestCases.PayloadFormats.StandardDictionary.Value);
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                CheckAsync(new ServiceCollection().AddOutboxSerializers(json, s => s.For<OrderPlaced>(zstd))));
            Assert.Contains("ZstdDictionaryOutboxSerializer", error.Message, StringComparison.Ordinal);
        }

        [Fact]
        public async Task StartUpCheck_RefusesATypeWithoutATypeId()
        {
            var formats = new OutboxWireFormats().MassTransit<OrderPlaced>().Wolverine<WithoutTypeId>(w => w.SendToQueue("q"));
            var check = new OutboxWireFormatsCheck(formats);
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => check.StartAsync(CancellationToken.None));
            Assert.Contains(typeof(WithoutTypeId).FullName!, error.Message, StringComparison.Ordinal);
            Assert.Contains("MessageTypeHelper.Add", error.Message, StringComparison.Ordinal);
            Assert.DoesNotContain(typeof(OrderPlaced).FullName!, error.Message, StringComparison.Ordinal);
        }

        public static TheoryData<JsonConverter> StringEnumConverters => [new JsonStringEnumConverter(), new JsonStringEnumConverter<DayOfWeek>()];

        [Theory]
        [MemberData(nameof(StringEnumConverters))]
        public async Task StartUpCheck_WarnsOnAStringEnumConverter_AndStillStarts(JsonConverter converter)
        {
            var options = new JsonSerializerOptions();
            options.Converters.Add(converter);
            var logger = new ListLogger();
            var formats = new OutboxWireFormats().MassTransit<OrderPlaced>();
            await new OutboxWireFormatsCheck(formats, new SystemTextJsonOutboxSerializer(options), logger).StartAsync(CancellationToken.None);
            var warning = Assert.Single(logger.Entries, e => e.Level == LogLevel.Warning);
            Assert.Contains(nameof(OrderPlaced), warning.Message, StringComparison.Ordinal);
            Assert.Contains("JsonStringEnumConverter", warning.Message, StringComparison.Ordinal);

            var plain = new ListLogger();
            await new OutboxWireFormatsCheck(formats, new SystemTextJsonOutboxSerializer(new JsonSerializerOptions()), plain).StartAsync(CancellationToken.None);
            Assert.DoesNotContain(plain.Entries, e => e.Level == LogLevel.Warning);
        }

        private sealed class ListLogger : ILogger<OutboxWireFormatsCheck>
        {
            public List<(LogLevel Level, string Message)> Entries { get; } = [];
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
                Entries.Add((logLevel, formatter(state, exception)));
        }

        [Fact]
        public async Task StartUpCheck_RefusesABuiltInPublisherBuiltWithoutTheRegisteredFormats()
        {
            var formats = new OutboxWireFormats().MassTransit<OrderPlaced>();
            await StartWithPublisherAsync(formats, new WirePublisher(formats));
            var without = await Assert.ThrowsAsync<InvalidOperationException>(() => StartWithPublisherAsync(formats, new WirePublisher(null)));
            Assert.Contains("without them", without.Message, StringComparison.Ordinal);
            var other = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                StartWithPublisherAsync(formats, new WirePublisher(new OutboxWireFormats().MassTransit<OrderPlaced>())));
            Assert.Contains("another registry", other.Message, StringComparison.Ordinal);
        }

        [Fact]
        public void SettingsThatWouldBeIgnored_Throw()
        {
            var typeName = Assert.Throws<ArgumentException>(() => new OutboxWireFormats().Wolverine<OrderPlaced>(w => w.RawJson().TypeName("orders")));
            Assert.Contains("Publish()", typeName.Message, StringComparison.Ordinal);
            new OutboxWireFormats().Wolverine<OrderPlaced>(w => w.RawJson().TypeName("orders").Publish());

            var retry = TimeSpan.FromSeconds(5);
            var noDestination = Assert.Throws<ArgumentException>(() => new OutboxWireFormats().MassTransit<OrderPlaced>(m => m.RetryMissingDestinationAfter(retry)));
            Assert.Contains("RetryMissingDestinationAfter", noDestination.Message, StringComparison.Ordinal);
            Assert.Throws<ArgumentException>(() => new OutboxWireFormats().Wolverine<OrderPlaced>(w => w.RetryMissingDestinationAfter(retry)));
            new OutboxWireFormats().MassTransit<OrderPlaced>(m => m.Publish().RetryMissingDestinationAfter(retry));
        }

        private static async Task StartWithPublisherAsync(OutboxWireFormats formats, IOutboxPublisher publisher)
        {
            await using var provider = new ServiceCollection().AddSingleton(publisher).AddOutboxWireFormats(formats).BuildServiceProvider();
            foreach (var service in provider.GetServices<IHostedService>())
                await service.StartAsync(CancellationToken.None);
        }

        private sealed class WirePublisher(OutboxWireFormats? formats) : IOutboxPublisher, IOutboxWireFormatsPublisher
        {
            public OutboxWireFormats? WireFormats => formats;
            public ValueTask<OutboxPublishResult> PublishAsync(OutboxStoredMessage message, CancellationToken ct = default) =>
                ValueTask.FromResult(OutboxPublishResult.Published);
        }

        private static async Task CheckAsync(IServiceCollection services)
        {
            await using var provider = services.AddOutboxWireFormats(new OutboxWireFormats().MassTransit<OrderPlaced>()).BuildServiceProvider();
            foreach (var service in provider.GetServices<IHostedService>())
                await service.StartAsync(CancellationToken.None);
        }
    }
}
