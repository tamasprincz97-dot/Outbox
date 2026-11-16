using System.Diagnostics;
using System.Text;
using Princz.Outbox.Test.TestUtils;
using Princz.Outbox.Transport.RabbitMq;
using RabbitMQ.Client;
using Xunit;

namespace Princz.Outbox.Test.TestCases;

// An ActivityListener is process-wide, and other classes assert that an untraced row carries no header, so this class runs alone.
[CollectionDefinition("RabbitMqClientTracing", DisableParallelization = true)]
public sealed class RabbitMqClientTracingCollection : ICollectionFixture<RabbitMqPublisherFixture>;

/// <summary>
/// What reaches a consumer in the <c>traceparent</c> header when the host listens to RabbitMQ.Client's own activity sources.
/// The client then starts a publish span and injects it into the same header the publisher fills from the stored row.
/// </summary>
[Collection("RabbitMqClientTracing")]
public sealed class RabbitMqClientTracingTests(RabbitMqPublisherFixture fixture)
{
    private const string Stored = "00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01";

    private static ActivityListener ListenToTheClient() => new()
    {
        ShouldListenTo = static source => source.Name.StartsWith("RabbitMQ.Client", StringComparison.Ordinal),
        Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
    };

    private async Task<string?> PublishedTraceParentAsync(ConnectionFactory factory)
    {
        using var listener = ListenToTheClient();
        ActivitySource.AddActivityListener(listener);
        await using var connection = await factory.CreateConnectionAsync();
        await using var reader = await connection.CreateChannelAsync();
        var queue = (await reader.QueueDeclareAsync("", durable: false, exclusive: true, autoDelete: true)).QueueName;
        await using var publisher = await RabbitMqOutboxPublisher.CreateAsync(connection, new RabbitMqOutboxPublisherOptions { RoutingKey = queue });
        var message = new OutboxStoredMessage(OutboxMessageIds.New(), 1, "{}"u8.ToArray(), 0, OutboxContentFormat.Json,
            OutboxContentEncoding.None, Encoding.UTF8.GetBytes(Stored));

        // The dispatcher publishes under its own activity, which is what the client's span would otherwise continue.
        using (new Activity("dispatch").Start())
            Assert.Equal(OutboxPublishStatus.Published, (await publisher.PublishAsync(message)).Status);

        var delivered = await reader.BasicGetAsync(queue, autoAck: true);
        Assert.NotNull(delivered);
        return delivered.BasicProperties.Headers?.TryGetValue("traceparent", out var value) == true && value is byte[] bytes
            ? Encoding.UTF8.GetString(bytes)
            : null;
    }

    [Fact]
    public async Task StoredTraceparent_WithClientTracingOnAndANoOutputPropagator_IsWhatArrives()
    {
        var factory = new ConnectionFactory
        {
            Uri = new Uri(fixture.ConnectionString),
            TracingOptions = new ConnectionTracingOptions { Propagator = DistributedContextPropagator.CreateNoOutputPropagator() },
        };

        Assert.Equal(Stored, await PublishedTraceParentAsync(factory));
    }

    // A characterization of the dependency: it records what RabbitMQ.Client 7.3.0-beta.0 does, which the README warns about.
    [Fact]
    public async Task StoredTraceparent_WithClientTracingAtItsDefaults_IsReplacedByTheClientsSpan()
    {
        var arrived = await PublishedTraceParentAsync(new ConnectionFactory { Uri = new Uri(fixture.ConnectionString) });

        Assert.NotNull(arrived);
        Assert.NotEqual(Stored, arrived);
    }
}
