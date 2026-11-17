using NATS.Client.Core;
using Princz.Outbox.Transport.Nats;
using Xunit;

namespace Princz.Outbox.Test.TestCases;

/// <summary>The NATS publisher's batch path, called directly: one result per message, whatever happens to the others.</summary>
public sealed class NatsBatchPublishTests(NatsPublisherFixture fixture) : IClassFixture<NatsPublisherFixture>
{
    [Fact]
    public async Task Batch_IsAcknowledgedPerMessage_AndStoredInOrderWithItsBodies()
    {
        await using var connection = await NatsTestServer.ConnectAsync(fixture.Url);
        var (stream, subject) = await NatsTestServer.CreateStreamAsync(connection);
        await using var publisher = new NatsOutboxPublisher(connection, new NatsOutboxPublisherOptions { Subject = subject });
        var messages = Enumerable.Range(0, 100).Select(i => NatsTestServer.Message(BitConverter.GetBytes(i))).ToArray();
        var results = NatsTestServer.Unset(messages.Length);

        await publisher.PublishBatchAsync(messages, results, maxInFlight: 16);

        Assert.All(results, result => Assert.Equal(OutboxPublishStatus.Published, result.Status));
        // One connection carries the whole batch in sending order, so the stream stores it in that order.
        var stored = await NatsTestServer.ReadAllAsync(stream);
        Assert.Equal(messages.Select(message => message.Id.ToString("D")), stored.Select(message => NatsTestServer.Header(message, NatsOutboxHeaders.MessageId)));
        Assert.Equal(messages.Select(message => message.Content.ToArray()), stored.Select(message => message.Data!));
    }

    /// <summary>
    /// Held sends never settle, so the batch can start more only by breaking the limit. Once the limit is in flight, the
    /// count of started sends stays there until the test lets them go.
    /// </summary>
    [Fact]
    public async Task Batch_NeverHasMoreThanTheLimitInFlight()
    {
        await using var connection = await NatsTestServer.ConnectAsync(fixture.Url);
        var (stream, subject) = await NatsTestServer.CreateStreamAsync(connection);
        var gate = GatedNatsConnection.Wrap(connection);
        await using var publisher = new NatsOutboxPublisher(gate.Connection, new NatsOutboxPublisherOptions { Subject = subject });
        var messages = Enumerable.Range(0, 40).Select(_ => NatsTestServer.Message()).ToArray();
        var results = NatsTestServer.Unset(messages.Length);
        gate.Hold();
        var started = gate.WhenStarted(8);

        var batch = publisher.PublishBatchAsync(messages, results, maxInFlight: 8).AsTask();
        await started.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(8, gate.Started);
        Assert.False(batch.IsCompleted);
        gate.Release();
        await batch.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.All(results, result => Assert.Equal(OutboxPublishStatus.Published, result.Status));
        Assert.Equal(40, gate.Started);
        Assert.Equal(8, gate.MostInFlight);
        Assert.Equal(40, await NatsTestServer.CountAsync(stream));
    }

    /// <summary>
    /// At the deadline the sends in flight are unavailable and the rest were never started, so they keep the preset. The gate
    /// holds the sends before the client, as its writer lock would: the publisher cannot tell such a send from a written one
    /// on an open connection, so it reports both as unavailable, though nothing reached the stream.
    /// </summary>
    [Fact]
    public async Task BatchCanceledWhileInFlight_ReportsTheStartedAsUnavailable_AndLeavesTheRestUnset()
    {
        await using var connection = await NatsTestServer.ConnectAsync(fixture.Url);
        var (stream, subject) = await NatsTestServer.CreateStreamAsync(connection);
        var gate = GatedNatsConnection.Wrap(connection);
        await using var publisher = new NatsOutboxPublisher(gate.Connection, new NatsOutboxPublisherOptions { Subject = subject });
        var messages = Enumerable.Range(0, 5).Select(_ => NatsTestServer.Message()).ToArray();
        var results = NatsTestServer.Unset(messages.Length);
        gate.Hold();
        var started = gate.WhenStarted(2);
        using var deadline = new CancellationTokenSource();

        var batch = publisher.PublishBatchAsync(messages, results, maxInFlight: 2, deadline.Token).AsTask();
        await started.WaitAsync(TimeSpan.FromSeconds(10));
        await deadline.CancelAsync();
        // Returns without throwing once both started sends have ended.
        await batch.WaitAsync(TimeSpan.FromSeconds(10));
        gate.Release();

        Assert.Equal([OutboxPublishStatus.Unavailable, OutboxPublishStatus.Unavailable, OutboxPublishStatus.NotSent,
            OutboxPublishStatus.NotSent, OutboxPublishStatus.NotSent], results.Select(result => result.Status));
        Assert.Equal(2, gate.Started);
        Assert.Equal(0, await NatsTestServer.CountAsync(stream));
    }

    [Fact]
    public async Task MessagesTooLargeForTheStreamOrTheServer_AreRejected_AndTheRestOfTheBatchIsPublished()
    {
        await using var connection = await NatsTestServer.ConnectAsync(fixture.Url);
        var (stream, subject) = await NatsTestServer.CreateStreamAsync(connection, config => config.MaxMsgSize = 1024);
        await using var publisher = new NatsOutboxPublisher(connection, new NatsOutboxPublisherOptions { Subject = subject });
        var maxPayload = connection.ServerInfo!.MaxPayload;
        var messages = new[]
        {
            NatsTestServer.Message([1]),
            // Above the stream's max_msg_size: the server answers with err_code 10054.
            NatsTestServer.Message(new byte[2048]),
            NatsTestServer.Message([3]),
            // Above the server's max_payload: the client refuses it and sends nothing.
            NatsTestServer.Message(new byte[maxPayload + 1]),
            NatsTestServer.Message([5]),
        };
        var results = NatsTestServer.Unset(messages.Length);

        await publisher.PublishBatchAsync(messages, results, maxInFlight: 5);

        Assert.Equal([OutboxPublishStatus.Published, OutboxPublishStatus.Rejected, OutboxPublishStatus.Published, OutboxPublishStatus.Rejected,
            OutboxPublishStatus.Published], results.Select(result => result.Status));
        Assert.Contains("10054", results[1].Error, StringComparison.Ordinal);
        Assert.Contains(typeof(NatsPayloadTooLargeException).FullName!, results[3].Error, StringComparison.Ordinal);
        Assert.Equal(new[] { new byte[] { 1 }, [3], [5] }, (await NatsTestServer.ReadAllAsync(stream)).Select(message => message.Data!));
    }

    [Fact]
    public async Task DisposedPublisher_ReportsAnOutageForEveryMessage_AndACanceledCallThrows()
    {
        await using var connection = await NatsTestServer.ConnectAsync(fixture.Url);
        var publisher = new NatsOutboxPublisher(connection, new NatsOutboxPublisherOptions { Subject = "unused" });
        var messages = new[] { NatsTestServer.Message(), NatsTestServer.Message() };
        using var canceled = new CancellationTokenSource();
        await canceled.CancelAsync();

        await publisher.DisposeAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => publisher.PublishBatchAsync(messages, NatsTestServer.Unset(2), 2, canceled.Token).AsTask());
        var results = NatsTestServer.Unset(messages.Length);
        await publisher.PublishBatchAsync(messages, results, maxInFlight: 2);

        Assert.All(results, result => Assert.Equal(OutboxPublishStatus.Outage, result.Status));
        Assert.Equal(NatsConnectionState.Open, connection.ConnectionState);
    }
}
