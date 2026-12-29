using System.Diagnostics;
using System.Text;
using JasperFx.CodeGeneration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Princz.Outbox.Test.TestUtils;
using Princz.Outbox.Transport.Wolverine;
using RabbitMQ.Client;
using Testcontainers.RabbitMq;
using Wolverine;
using Wolverine.Configuration;
using Wolverine.RabbitMQ;
using Wolverine.Runtime;
using Wolverine.Transports;
using Xunit;

namespace Princz.Outbox.Test.TestCases;

public sealed record WolverineBusOrder(int Number);
public sealed record WolverineBusOtherOrder(int Number);
public sealed record WolverineBusLateOrder(int Number);

public sealed class WolverineOutboxPublisherTests(RabbitMqPublisherFixture fixture) : IClassFixture<RabbitMqPublisherFixture>
{
    private const int OrderType = 9801, OtherType = 9802, UnknownType = 9809;
    private const string Trace = "00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01";
    private const string OwnEndpoint = "outbox-orders";
    private const string OtherEndpoint = "outbox-other";
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    static WolverineOutboxPublisherTests()
    {
        MessageTypeHelper.Add(OrderType, typeof(WolverineBusOrder));
        MessageTypeHelper.Add(OtherType, typeof(WolverineBusOtherOrder));
    }

    private static OutboxStoredMessage Row(int type = OrderType) => new(OutboxMessageIds.New(), type, "{\"Number\":42}"u8.ToArray(), 0,
        OutboxContentFormat.Json, OutboxContentEncoding.None, Encoding.ASCII.GetBytes(Trace), Guid.NewGuid());

    private static IHost HostFor(string uri, Action<WolverineOutboxPublisherOptions>? configure = null,
        bool inline = true, bool syncRetry = true, bool confirms = true, bool provision = true,
        DurabilityMode mode = DurabilityMode.Balanced, string ownEndpoint = OwnEndpoint, string otherEndpoint = OtherEndpoint,
        bool stubTransport = false) => Host.CreateDefaultBuilder()
        .ConfigureLogging(logging => logging.SetMinimumLevel(LogLevel.Warning))
        .ConfigureServices(services => services.AddWolverineOutboxPublisher(configure ?? (o => o.DefaultEndpoint = ownEndpoint)))
        .UseWolverine(options =>
        {
            options.Durability.Mode = mode;
            options.Durability.UseSyncRetryBlock = syncRetry;
            options.Discovery.DisableConventionalDiscovery();
            options.CodeGeneration.TypeLoadMode = TypeLoadMode.Static;
            var transport = options.UseRabbitMq(new Uri(uri));
            if (provision) transport.AutoProvision();
            if (stubTransport) options.StubAllExternalTransports();
            if (confirms)
                transport.ConfigureChannelCreation(channel =>
                {
                    channel.PublisherConfirmationsEnabled = true;
                    channel.PublisherConfirmationTrackingEnabled = true;
                });
            var own = options.PublishMessage<WolverineBusOrder>().ToRabbitQueue(ownEndpoint);
            if (inline)
            {
                own.SendInline();
            }
            else
            {
                own.BufferedInMemory();
            }
            options.PublishMessage<WolverineBusOtherOrder>().ToRabbitQueue(otherEndpoint).SendInline();
            options.LocalQueue("outbox-local-endpoint");
        })
        .Build();

    [Fact]
    public async Task BeforeStartup_PublishesNothing_AndAfterStartupBothRoutesKeepRowMetadata()
    {
        const string primary = "outbox-route-primary";
        const string alternate = "outbox-route-alternate";
        using var host = HostFor(fixture.ConnectionString, options =>
        {
            options.DefaultEndpoint = primary;
            options.EndpointForType[typeof(WolverineBusOtherOrder)] = $"rabbitmq://queue/{alternate}";
        }, ownEndpoint: primary, otherEndpoint: alternate);
        var publisher = host.Services.GetRequiredService<IOutboxPublisher>();
        Assert.IsType<WolverineOutboxPublisher>(publisher);
        var first = Row();
        Assert.Equal(OutboxPublishStatus.Outage, (await publisher.PublishAsync(first)).Status);

        await host.StartAsync();
        try
        {
            await using var connection = await fixture.ConnectAmqp091Async();
            await using var channel = await connection.CreateChannelAsync();
            Assert.Equal(0u, await channel.MessageCountAsync(primary));
            Assert.Equal(0u, await channel.MessageCountAsync(alternate));
            foreach (var (row, queue) in new[] { (first, primary), (Row(OtherType) with { CorrelationId = null }, alternate) })
            {
                using var ambient = new Activity("unrelated trace").SetIdFormat(ActivityIdFormat.W3C).Start();
                Assert.Equal(OutboxPublishStatus.Published, (await publisher.PublishAsync(row)).Status);
                var delivered = await RabbitMqPublisherFixture.GetAsync(channel, queue, Patience);
                Assert.Equal(row.Id.ToString("D"), delivered.BasicProperties.MessageId);
                Assert.Equal(row.CorrelationId?.ToString("D"), delivered.BasicProperties.CorrelationId);
                var headers = Assert.IsType<IDictionary<string, object?>>(delivered.BasicProperties.Headers, exactMatch: false);
                Assert.Equal(Trace, Encoding.ASCII.GetString(Assert.IsType<byte[]>(headers["parent-id"])));
                Assert.False(headers.ContainsKey("princz-outbox-stored-parent"));
                Assert.Equal(row.Content.ToArray(), delivered.Body.ToArray());
            }
            Assert.Equal(OutboxPublishStatus.UnknownType, (await publisher.PublishAsync(Row(UnknownType))).Status);
            Assert.Equal(OutboxPublishStatus.Rejected,
                (await publisher.PublishAsync(Row() with { Format = OutboxContentFormat.Raw })).Status);
        }
        finally { await host.StopAsync(); }
    }

    /// <summary>Wolverine leaves out a header whose name it uses, so the names tenant-id and attempts show that none is lost.</summary>
    [Fact]
    public async Task HeadersOfTheRow_AreSent_AndOneThatWolverineWritesItself_FailsTheMessage()
    {
        const string queue = "outbox-headers";
        using var host = HostFor(fixture.ConnectionString, options => options.DefaultEndpoint = queue, ownEndpoint: queue, otherEndpoint: "outbox-headers-other");
        await host.StartAsync();
        try
        {
            var publisher = host.Services.GetRequiredService<IOutboxPublisher>();
            var row = Row().WithMetadata("""{"v":2,"headers":{"flag":true,"ratio":2.5,"saga-id":"s","size":7,"tenant":"north","tenant-id":"t"}}""");
            Assert.Equal(OutboxPublishStatus.Published, (await publisher.PublishAsync(row)).Status);
            // The row's own trace is Wolverine's parent-id. No call stores the name; a row written by hand can.
            var forged = await publisher.PublishAsync(Row().WithMetadata("""{"v":2,"headers":{"parent-id":"forged"}}"""));
            Assert.Equal(OutboxPublishStatus.Failed, forged.Status);
            Assert.Contains("'parent-id'", forged.Error);

            await using var connection = await fixture.ConnectAmqp091Async();
            await using var channel = await connection.CreateChannelAsync();
            var headers = (await RabbitMqPublisherFixture.GetAsync(channel, queue, Patience)).BasicProperties.Headers!;
            Assert.Equal(["True", "2.5", "s", "7", "north", "t"], new[] { "flag", "ratio", "saga-id", "size", "tenant", "tenant-id" }
                .Select(name => Encoding.UTF8.GetString(Assert.IsType<byte[]>(headers[name]))));
            Assert.Equal(0u, await channel.MessageCountAsync(queue));
        }
        finally { await host.StopAsync(); }
    }

    [Theory]
    [InlineData("buffered", "SendInline")]
    [InlineData("sync retry off", "UseSyncRetryBlock")]
    [InlineData("confirms off", "confirmations and tracking")]
    [InlineData("stubbed transport", "instead of stubbing it")]
    [InlineData("local", "must use a configured RabbitMQ transport")]
    [InlineData("unconfigured name", "is not configured")]
    [InlineData("unconfigured URI", "is not configured")]
    [InlineData("missing type", "has no endpoint")]
    public async Task InvalidConfiguration_IsRefusedAtStartup(string problem, string expected)
    {
        using var host = HostFor(fixture.ConnectionString, options =>
        {
            options.DefaultEndpoint = problem switch
            {
                "local" => "local://outbox-local-endpoint/",
                "unconfigured name" => "does-not-exist",
                "unconfigured URI" => "rabbitmq://queue/does-not-exist",
                "missing type" => null,
                _ => OwnEndpoint,
            };
        }, inline: problem != "buffered", syncRetry: problem != "sync retry off", confirms: problem != "confirms off",
            stubTransport: problem == "stubbed transport");

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => host.StartAsync());
        Assert.Contains(expected, exception.Message);
        await host.StopAsync();
    }

    [Fact]
    public async Task ATypeRegisteredAfterStartup_WithoutAnEndpoint_ReturnsUnknownType()
    {
        const int lateType = 9803;
        using var host = HostFor(fixture.ConnectionString, options =>
        {
            foreach (var type in MessageTypeHelper.RegisteredTypes) options.EndpointForType.Add(type, OwnEndpoint);
        });
        await host.StartAsync();
        try
        {
            var publisher = host.Services.GetRequiredService<IOutboxPublisher>();
            Assert.Equal(OutboxPublishStatus.UnknownType, (await publisher.PublishAsync(Row(lateType))).Status);
            MessageTypeHelper.Add(lateType, typeof(WolverineBusLateOrder));
            Assert.Equal(OutboxPublishStatus.UnknownType, (await publisher.PublishAsync(Row(lateType))).Status);
        }
        finally { await host.StopAsync(); }
    }

    [Fact]
    public async Task ServerlessWithOutbox_RefusesADurableEndpointEvenWithAutomaticConfirms()
    {
        using var host = HostFor(fixture.ConnectionString, confirms: false, mode: DurabilityMode.ServerlessWithOutbox);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => host.StartAsync());
        Assert.Contains("Durable under ServerlessWithOutbox", error.Message);
        Assert.Contains("SendInline()", error.Message);
        await host.StopAsync();
    }

    [Fact]
    public async Task OutsideServerlessWithOutbox_AMissingQueueCanBeConfirmedAndDropped()
    {
        await using var broker = new RabbitMqBuilder("rabbitmq:4.4-alpine").Build();
        await broker.StartAsync();
        using var host = HostFor(broker.GetConnectionString(), provision: false);
        await host.StartAsync();
        try
        {
            var publisher = host.Services.GetRequiredService<IOutboxPublisher>();
            Assert.Equal(OutboxPublishStatus.Published, (await publisher.PublishAsync(Row())).Status);
            await using var connection = await new ConnectionFactory { Uri = new Uri(broker.GetConnectionString()) }.CreateConnectionAsync();
            await using var channel = await connection.CreateChannelAsync();
            var missing = await Assert.ThrowsAsync<RabbitMQ.Client.Exceptions.OperationInterruptedException>(
                () => channel.QueueDeclarePassiveAsync(OwnEndpoint));
            Assert.Equal((ushort?)404, missing.ShutdownReason?.ReplyCode);
        }
        finally { await host.StopAsync(); }
    }

    [Fact]
    public async Task ADeliveryWithoutAConfirm_DoesNotReportPublishedBeforeTheDeadline()
    {
        var broker = new Uri(fixture.ConnectionString);
        await using var proxy = PausableTcpProxy.Start(broker.Host, broker.Port);
        var uri = new UriBuilder(broker) { Host = "127.0.0.1", Port = proxy.Port }.Uri;
        using var host = HostFor(uri.AbsoluteUri, ownEndpoint: "outbox-await-confirm");
        await host.StartAsync();
        try
        {
            var publisher = host.Services.GetRequiredService<IOutboxPublisher>();
            Assert.Equal(OutboxPublishStatus.Published, (await publisher.PublishAsync(Row())).Status);
            using var deadline = new CancellationTokenSource(Patience);
            proxy.Pause();
            for (var attempt = 0; attempt < 5; attempt++)
            {
                var pending = publisher.PublishAsync(Row(), deadline.Token).AsTask();
                if (await Task.WhenAny(pending, Task.Delay(TimeSpan.FromSeconds(1))) == pending)
                {
                    Assert.Equal(OutboxPublishStatus.Published, (await pending).Status);
                    continue;
                }
                await deadline.CancelAsync();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
                return;
            }
            Assert.Fail("The stopped proxy forwarded five deliveries.");
        }
        finally
        {
            proxy.Resume();
            await host.StopAsync();
        }
    }

    [Fact]
    public async Task AStoppedBroker_IsUnavailable_WhenTheSendingEndpointReportsDisconnected()
    {
        await using var broker = new RabbitMqBuilder("rabbitmq:4.4-alpine").Build();
        await broker.StartAsync();
        using var host = HostFor(broker.GetConnectionString());
        await host.StartAsync();
        try
        {
            var publisher = host.Services.GetRequiredService<IOutboxPublisher>();
            Assert.Equal(OutboxPublishStatus.Published, (await publisher.PublishAsync(Row())).Status);
            await broker.StopAsync();
            var runtime = host.Services.GetRequiredService<IWolverineRuntime>();
            using var deadline = new CancellationTokenSource(Patience);
            while (!runtime.Endpoints.CollectEndpointHealth().Any(endpoint => endpoint.EndpointName == OwnEndpoint &&
                       endpoint.Direction == EndpointDirection.Sending &&
                       endpoint.ConnectionState is TransportConnectionState.Disconnected or TransportConnectionState.Reconnecting))
            {
                await Task.Delay(50, deadline.Token);
            }
            Assert.Equal(OutboxPublishStatus.Unavailable, (await publisher.PublishAsync(Row(), deadline.Token)).Status);
        }
        finally { await host.StopAsync(); }
    }
}
