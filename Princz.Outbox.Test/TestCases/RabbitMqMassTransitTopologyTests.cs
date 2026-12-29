using MassTransit;
using MassTransit.RabbitMqTransport;
using Princz.Outbox.Test.TestUtils;
using Princz.Outbox.Test.TopologyContracts;
using Princz.Outbox.Transport.RabbitMq;
using Xunit;

namespace Princz.Outbox.Test.TopologyContracts
{
    // The shapes the native publisher's topology depends on: interfaces and base classes, [ExcludeFromTopology] on an
    // interface and on a base class, an interface named twice, a nested type and generic types.
    [ExcludeFromTopology]
    public interface ITopoMarker;

    public interface ITopoEvent : ITopoMarker;

    public interface ITopoOrderEvent : ITopoEvent;

    public interface ITopoAudited;

    public abstract class TopoOrderBase : ITopoAudited
    {
        public Guid OrderId { get; set; }
    }

    public sealed class TopoOrder : TopoOrderBase, ITopoOrderEvent, ITopoEvent;

    [ExcludeFromTopology]
    public abstract class TopoExcludedBase : ITopoAudited;

    public sealed class TopoFromExcluded : TopoExcludedBase;

    public static class TopoOuter
    {
        public sealed class Nested : ITopoEvent;

        public static class Middle
        {
            public sealed class Deep;
        }
    }

    public interface ITopoWrapped<T>;

    public sealed class TopoEnvelope<T> : ITopoWrapped<T>
    {
        public T? Payload { get; set; }
    }

    public sealed class TopoPayload;

    public sealed class TopoPair<TFirst, TSecond>;

    [EntityName("topo-named")]
    public sealed class TopoNamed;

    public static class TopoGenericOuter<T>
    {
        public sealed class Inner;
    }
}

namespace Princz.Outbox.Test.TopologyContracts.Other
{
    public sealed class TopoOtherPayload;
}

namespace Princz.Outbox.Test.TestCases
{
    /// <summary>
    /// The optional step that declares MassTransit 8's publish topology for the direct publisher (step 3.5). The names are
    /// compared with MassTransit's own formatter here.
    /// </summary>
    public sealed class RabbitMqMassTransitTopologyNameTests
    {
        public static TheoryData<Type> Types => new()
        {
            typeof(TopoOrder), typeof(ITopoEvent), typeof(TopoOuter.Nested), typeof(TopoEnvelope<TopoPayload>),
            typeof(TopoEnvelope<TopoOuter.Nested>), typeof(TopoEnvelope<TopoEnvelope<TopoPayload>>), typeof(ITopoWrapped<TopoPayload>),
            typeof(TopoEnvelope<TopologyContracts.Other.TopoOtherPayload>), typeof(TopoPair<TopoPayload, TopologyContracts.Other.TopoOtherPayload>), typeof(TopoEnvelope<Guid>), typeof(TopoOuter.Middle.Deep),
            typeof(TopoEnvelope<int?>), typeof(TopoEnvelope<List<TopoPayload>>), typeof(TopoEnvelope<Dictionary<string, TopoPayload>>),
            typeof(ITopoWrapped<List<TopoPayload>>), typeof(TopoEnvelope<TopoEnvelope<TopologyContracts.Other.TopoOtherPayload>>),
        };

        [Theory]
        [MemberData(nameof(Types))]
        public void EntityName_EqualsMassTransitsRabbitMqName(Type type)
        {
            var expected = (string)typeof(RabbitMqMassTransitTopologyNameTests)
                .GetMethod(nameof(MassTransitEntityName), System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!
                .MakeGenericMethod(type).Invoke(null, null)!;
            var actual = OutboxWireNames.MassTransitTopologyEntityName(type);
            Assert.True(expected == actual, $"MassTransit: {expected}, here: {actual}");
        }

        [Theory]
        [InlineData(typeof(TopoEnvelope<>))]
        [InlineData(typeof(Guid))]
        [InlineData(typeof(TopoNamed))]
        [InlineData(typeof(TopoGenericOuter<int>.Inner))]
        [InlineData(typeof(TopoEnvelope<TopoGenericOuter<int>.Inner>))]
        public void Step_RefusesATypeWhoseExchangeIsNotComputed_BeforeItConnects(Type type) =>
            Assert.Throws<ArgumentException>(() => RabbitMqMassTransitTopology.Plan([type]));

        [Fact]
        public void TypeNestedInAGenericType_IsRefusedWithAClearText() =>
            Assert.Contains("nested in a generic type", Assert.Throws<ArgumentException>(
                () => OutboxWireNames.MassTransitTopologyEntityName(typeof(TopoGenericOuter<int>.Inner))).Message, StringComparison.Ordinal);

        private static string MassTransitEntityName<T>() =>
            ((IEntityNameFormatter)new MessageNameFormatterEntityNameFormatter(new RabbitMqMessageNameFormatter())).FormatEntityName<T>();
    }
    /// <summary>
    /// The step against a real RabbitMQ 4.4, read back through its management interface. Each test uses a virtual host of its
    /// own, which starts empty.
    /// </summary>
    public sealed class RabbitMqMassTransitTopologyTests(RabbitMqManagementFixture broker) : IClassFixture<RabbitMqManagementFixture>
    {
        private const int OrderTypeId = 9861;
        private static readonly Type[] s_types = [typeof(TopoOrder), typeof(TopoFromExcluded), typeof(TopoOuter.Nested), typeof(TopoEnvelope<TopoPayload>)];

        static RabbitMqMassTransitTopologyTests() => MessageTypeHelper.Add(OrderTypeId, typeof(TopoOrder));

        [Fact]
        public async Task Step_OnAnEmptyBroker_DeclaresWhatTheNativePublisherDeclares()
        {
            await broker.AddVirtualHostAsync("native");
            var bus = Bus.Factory.CreateUsingRabbitMq(cfg => cfg.Host(broker.Amqp("native")));
            await bus.StartAsync();
            try
            {
                // MassTransit declares its publish topology at the first publish of a type.
                await bus.Publish(new TopoOrder());
                await bus.Publish(new TopoFromExcluded());
                await bus.Publish(new TopoOuter.Nested());
                await bus.Publish(new TopoEnvelope<TopoPayload>());
            }
            finally { await bus.StopAsync(); }

            await broker.AddVirtualHostAsync("step");
            await using (var connection = await broker.ConnectAsync("step"))
                await RabbitMqMassTransitTopology.DeclareAsync(connection, s_types);

            var native = await broker.TopologyAsync("native");
            Assert.Contains(native, line => line.StartsWith("binding Princz.Outbox.Test.TopologyContracts:TopoOrder ->", StringComparison.Ordinal));
            var step = await broker.TopologyAsync("step");
            Assert.True(native.SequenceEqual(step), $"Native:\n{string.Join('\n', native)}\nStep:\n{string.Join('\n', step)}");
        }

        [Fact]
        public async Task ConsumerOfAnInterface_GetsAMessageOfTheDirectPublisher_OnlyAfterTheStep()
        {
            await broker.AddVirtualHostAsync("consumer");
            var received = 0;
            var bus = Bus.Factory.CreateUsingRabbitMq(cfg =>
            {
                cfg.Host(broker.Amqp("consumer"));
                cfg.ReceiveEndpoint("topo-interface", e => e.Handler<ITopoOrderEvent>(_ =>
                {
                    Interlocked.Increment(ref received);
                    return Task.CompletedTask;
                }));
            });
            await bus.StartAsync();
            try
            {
                await using var connection = await broker.ConnectAsync("consumer");
                await using (var before = await CreatePublisherAsync(connection))
                    Assert.NotEqual(OutboxPublishStatus.Published, (await before.PublishAsync(Row())).Status);
                await Task.Delay(TimeSpan.FromSeconds(2));
                Assert.Equal(0, Volatile.Read(ref received));

                // The step as a command in the deployment, then the producer starts.
                await RabbitMqMassTransitTopology.DeclareAsync(connection, [typeof(TopoOrder)]);
                await using var publisher = await CreatePublisherAsync(connection);
                var result = await publisher.PublishAsync(Row());
                Assert.True(result.Status == OutboxPublishStatus.Published, $"{result.Status}: {result.Error}");
                var deadline = DateTime.UtcNow.AddSeconds(20);
                while (Volatile.Read(ref received) == 0 && DateTime.UtcNow < deadline) await Task.Delay(50);
                Assert.Equal(1, Volatile.Read(ref received));
            }
            finally { await bus.StopAsync(); }
        }

        [Fact]
        public async Task ExchangeWithOtherSettings_StopsTheStep_KeepsWhatCameBefore_AndASecondRunWorksAfterTheRepair()
        {
            const string Interface = "Princz.Outbox.Test.TopologyContracts:ITopoOrderEvent";
            await broker.AddVirtualHostAsync("conflict");
            await using var connection = await broker.ConnectAsync("conflict");
            await using (var channel = await connection.CreateChannelAsync())
                await channel.ExchangeDeclareAsync(Interface, RabbitMQ.Client.ExchangeType.Topic, durable: true, autoDelete: false);

            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => RabbitMqMassTransitTopology.DeclareAsync(connection, [typeof(TopoOrder)]));
            Assert.Contains("PRECONDITION_FAILED", error.Message, StringComparison.Ordinal);
            Assert.Contains($"exchange {Interface}", error.Message, StringComparison.Ordinal);
            Assert.Contains("exchange Princz.Outbox.Test.TopologyContracts:TopoOrder", error.Message, StringComparison.Ordinal);
            Assert.Contains("exchange Princz.Outbox.Test.TopologyContracts:TopoOrder type=fanout durable=True auto_delete=False internal=False arguments={}",
                await broker.TopologyAsync("conflict"));

            // The operator's repair; the step itself never deletes.
            await using (var channel = await connection.CreateChannelAsync())
                await channel.ExchangeDeleteAsync(Interface);
            var declared = await RabbitMqMassTransitTopology.DeclareAsync(connection, [typeof(TopoOrder)]);
            Assert.Contains($"binding Princz.Outbox.Test.TopologyContracts:TopoOrder -> {Interface}", declared);
        }

        [Fact]
        public async Task UserWithoutTheConfigureRight_GetsTheBrokersErrorAndTheExchangeNames()
        {
            await broker.AddVirtualHostAsync("limited");
            await broker.AddUserAsync("limited", "limited-password", "limited", configure: "");
            await using var connection = await broker.ConnectAsync("limited", "limited", "limited-password");

            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => RabbitMqMassTransitTopology.DeclareAsync(connection, [typeof(TopoOrder)]));
            Assert.Contains("ACCESS_REFUSED", error.Message, StringComparison.Ordinal);
            foreach (var name in new[] { "TopoOrder", "TopoOrderBase", "ITopoOrderEvent", "ITopoEvent", "ITopoAudited" })
                Assert.Contains($"Princz.Outbox.Test.TopologyContracts:{name}", error.Message, StringComparison.Ordinal);
            Assert.Empty(await broker.TopologyAsync("limited"));
        }

        private static ValueTask<RabbitMqOutboxPublisher> CreatePublisherAsync(RabbitMQ.Client.IConnection connection) =>
            RabbitMqOutboxPublisher.CreateAsync(connection, new RabbitMqOutboxPublisherOptions
            {
                RoutingKey = "nowhere", WireFormats = new OutboxWireFormats().MassTransit<TopoOrder>(m => m.Publish()),
            });

        private static OutboxStoredMessage Row()
        {
            var (content, encoding) = new SystemTextJsonOutboxSerializer(System.Text.Json.JsonSerializerOptions.Default)
                .Serialize(new TopoOrder { OrderId = Guid.NewGuid() });
            return new OutboxStoredMessage(OutboxMessageIds.New(), OrderTypeId, content, 0, OutboxContentFormat.Json, encoding, null, Guid.NewGuid());
        }
    }
}
