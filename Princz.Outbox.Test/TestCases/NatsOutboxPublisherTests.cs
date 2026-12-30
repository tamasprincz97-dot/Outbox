using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.Json;
using DotNet.Testcontainers.Configurations;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NATS.Client.Core;
using NATS.Client.JetStream;
using NATS.Client.JetStream.Models;
using Npgsql;
using Princz.Outbox.Persistence.EFCore;
using Princz.Outbox.Persistence.Npgsql;
using Princz.Outbox.Test.ExampleServices.FirstMicroservice.Entities;
using Princz.Outbox.Test.ExampleServices.IntegrationEvents;
using Princz.Outbox.Test.TestUtils;
using Princz.Outbox.Test.TestUtils.PostgreSql;
using Princz.Outbox.Transport.Nats;
using Testcontainers.Nats;
using Xunit;

namespace Princz.Outbox.Test.TestCases;

public sealed class NatsPublisherFixture : IAsyncLifetime
{
    private readonly NatsContainer _container = NatsTestServer.Create();
    public string Url => _container.GetConnectionString();
    public Task InitializeAsync() => _container.StartAsync();
    public Task DisposeAsync() => _container.DisposeAsync().AsTask();
}

/// <summary>The NATS server, streams and reads the NATS tests share. Each test makes a stream of its own.</summary>
internal static class NatsTestServer
{
    // JetStream on, without the builder's default --debug --trace, which log every message.
    internal static NatsContainer Create() => new NatsBuilder("nats:2.15.3-alpine")
        .WithCommand(new OverwriteEnumerable<string>(["--http_port", "8222", "--jetstream"])).Build();

    internal static async Task<NatsConnection> ConnectAsync(string url)
    {
        var connection = new NatsConnection(new NatsOpts { Url = url });
        await connection.ConnectAsync();
        return connection;
    }

    /// <summary>A memory stream capturing <c>{name}.&gt;</c>, and a subject it captures.</summary>
    internal static async Task<(INatsJSStream Stream, string Subject)> CreateStreamAsync(INatsConnection connection, Action<StreamConfig>? configure = null)
    {
        var name = $"outbox_{Guid.NewGuid():N}";
        var config = new StreamConfig(name, [name + ".>"]) { Storage = StreamConfigStorage.Memory };
        configure?.Invoke(config);
        return (await new NatsJSContext(connection).CreateStreamAsync(config), name + ".messages");
    }

    /// <summary>Every message the stream holds, in stream order.</summary>
    internal static async Task<List<INatsJSMsg<byte[]>>> ReadAllAsync(INatsJSStream stream)
    {
        var messages = new List<INatsJSMsg<byte[]>>();
        var count = await CountAsync(stream);
        if (count == 0) return messages;
        var consumer = await stream.CreateOrderedConsumerAsync();
        await foreach (var message in consumer.FetchAsync(new NatsJSFetchOpts { MaxMsgs = (int)count, Expires = TimeSpan.FromSeconds(30) },
                           NatsRawSerializer<byte[]>.Default))
        {
            messages.Add(message);
        }

        Assert.Equal(count, messages.Count);
        return messages;
    }

    internal static async Task<long> CountAsync(INatsJSStream stream)
    {
        await stream.RefreshAsync();
        return stream.Info.State.Messages;
    }

    internal static string? Header(INatsJSMsg<byte[]> message, string name) =>
        message.Headers is { } headers && headers.TryGetValue(name, out var value) ? value.ToString() : null;

    internal static OutboxStoredMessage Message(byte[]? content = null, int typeId = 1) =>
        new(OutboxMessageIds.New(), typeId, content ?? [1], 0, OutboxContentFormat.Raw, OutboxContentEncoding.None);

    /// <summary>Reads <paramref name="count"/> messages, which proves the client wrote the requests that carried them.</summary>
    internal static async Task ReceiveAsync(INatsSub<byte[]> subscription, int count)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        for (var i = 0; i < count; i++) await subscription.Msgs.ReadAsync(deadline.Token);
    }

    /// <summary>Waits until the client has seen the server go away.</summary>
    internal static async Task WaitUntilNotOpenAsync(INatsConnection connection)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (connection.ConnectionState == NatsConnectionState.Open) await Task.Delay(50, deadline.Token);
    }

    /// <summary>What the dispatcher presets: a message the publisher never sends keeps it.</summary>
    internal static OutboxPublishResult[] Unset(int count) => Enumerable.Repeat(OutboxPublishResult.NotSent, count).ToArray();
}

public sealed class NatsOutboxPublisherTests(NatsPublisherFixture fixture) : IClassFixture<NatsPublisherFixture>
{
    [Fact]
    public async Task MixedFormatsInOneBatch_SendEachRowsStoredFormatEncodingAndExactBytes()
    {
        await using var connection = await NatsTestServer.ConnectAsync(fixture.Url);
        var (stream, subject) = await NatsTestServer.CreateStreamAsync(connection);
        await using var publisher = new NatsOutboxPublisher(connection, new NatsOutboxPublisherOptions { Subject = subject });
        // The bytes look like JSON in every row: the stored format wins and nothing sniffs them.
        OutboxStoredMessage Row(int typeId, OutboxContentFormat format, OutboxContentEncoding encoding) =>
            new(OutboxMessageIds.New(), typeId, System.Text.Encoding.UTF8.GetBytes($"{{\"row\":{typeId}}}"), 0, format, encoding);
        // (row, expected content-type, expected content-encoding)
        var rows = new (OutboxStoredMessage Row, string ContentType, string? Encoding)[]
        {
            (Row(1, OutboxContentFormat.MessagePack, OutboxContentEncoding.MessagePackLz4BlockArray), OutboxContentTypes.MessagePack,
                OutboxContentTypes.MessagePackLz4BlockArrayEncoding),
            (Row(2, OutboxContentFormat.Json, OutboxContentEncoding.None), OutboxContentTypes.Json, null),
            (Row(3, OutboxContentFormat.MemoryPack, OutboxContentEncoding.None), OutboxContentTypes.MemoryPack, null),
            (Row(4, OutboxContentFormat.MessagePackNative, OutboxContentEncoding.ZstdDictionary), OutboxContentTypes.MessagePackNative,
                OutboxContentTypes.ZstdDictionaryEncoding),
            (Row(5, OutboxContentFormat.Raw, OutboxContentEncoding.None), OutboxContentTypes.OctetStream, null),
            // A custom format with no serializer to map it.
            (Row(1234, (OutboxContentFormat)1000, OutboxContentEncoding.None), OutboxContentTypes.OctetStream, null),
        };
        var results = NatsTestServer.Unset(rows.Length);

        using (var batch = OutboxMessageBatch.CopyFrom(rows.Select(row => row.Row).ToArray()))
            await publisher.PublishBatchAsync(batch, results, maxInFlight: rows.Length);

        Assert.All(results, result => Assert.Equal(OutboxPublishStatus.Published, result.Status));
        var stored = await NatsTestServer.ReadAllAsync(stream);
        Assert.Equal(rows.Length, stored.Count);
        for (var i = 0; i < rows.Length; i++)
        {
            var (row, contentType, encoding) = rows[i];
            Assert.Equal(row.Id.ToString("D"), NatsTestServer.Header(stored[i], NatsOutboxHeaders.MessageId));
            Assert.Equal(row.TypeId.ToString(CultureInfo.InvariantCulture), NatsTestServer.Header(stored[i], NatsOutboxHeaders.Type));
            Assert.Equal(contentType, NatsTestServer.Header(stored[i], NatsOutboxHeaders.ContentType));
            Assert.Equal(encoding, NatsTestServer.Header(stored[i], NatsOutboxHeaders.ContentEncoding));
            Assert.Equal(row.Content.ToArray(), stored[i].Data);
        }
    }

    [Fact]
    public async Task TraceparentAndCorrelation_AreSentOnlyWhenPresent_AndNothingLeaksIntoTheNextSend()
    {
        await using var connection = await NatsTestServer.ConnectAsync(fixture.Url);
        var (stream, subject) = await NatsTestServer.CreateStreamAsync(connection);
        await using var publisher = new NatsOutboxPublisher(connection, new NatsOutboxPublisherOptions { Subject = subject });
        var traceParent = $"00-{System.Diagnostics.ActivityTraceId.CreateRandom()}-{System.Diagnostics.ActivitySpanId.CreateRandom()}-01";
        var correlation = Guid.NewGuid();
        var full = new OutboxStoredMessage(OutboxMessageIds.New(), 1, new byte[] { 1 }, 0, OutboxContentFormat.MessagePack,
            OutboxContentEncoding.MessagePackLz4BlockArray, System.Text.Encoding.ASCII.GetBytes(traceParent), correlation);
        var bare = new OutboxStoredMessage(OutboxMessageIds.New(), 2, new byte[] { 2 }, 0, OutboxContentFormat.Raw, OutboxContentEncoding.None);

        // One after the other, so the second send reuses the first one's header set.
        Assert.Equal(OutboxPublishStatus.Published, (await publisher.PublishAsync(full)).Status);
        Assert.Equal(OutboxPublishStatus.Published, (await publisher.PublishAsync(bare)).Status);

        var stored = await NatsTestServer.ReadAllAsync(stream);
        Assert.Equal(full.Id.ToString("D"), NatsTestServer.Header(stored[0], NatsOutboxHeaders.MessageId));
        Assert.Equal(traceParent, NatsTestServer.Header(stored[0], NatsOutboxHeaders.TraceParent));
        Assert.Equal(correlation.ToString("D"), NatsTestServer.Header(stored[0], NatsOutboxHeaders.CorrelationId));
        Assert.Equal(OutboxContentTypes.MessagePackLz4BlockArrayEncoding, NatsTestServer.Header(stored[0], NatsOutboxHeaders.ContentEncoding));
        Assert.Equal(bare.Id.ToString("D"), NatsTestServer.Header(stored[1], NatsOutboxHeaders.MessageId));
        Assert.Equal("2", NatsTestServer.Header(stored[1], NatsOutboxHeaders.Type));
        Assert.Null(NatsTestServer.Header(stored[1], NatsOutboxHeaders.TraceParent));
        Assert.Null(NatsTestServer.Header(stored[1], NatsOutboxHeaders.CorrelationId));
        Assert.Null(NatsTestServer.Header(stored[1], NatsOutboxHeaders.ContentEncoding));
        Assert.Equal(3, stored[1].Headers!.Count);
    }

    [Fact]
    public async Task ExplicitContentType_OverridesEveryRowsStoredFormat()
    {
        await using var connection = await NatsTestServer.ConnectAsync(fixture.Url);
        var (stream, subject) = await NatsTestServer.CreateStreamAsync(connection);
        await using var publisher = new NatsOutboxPublisher(connection,
            new NatsOutboxPublisherOptions { Subject = subject, ContentType = "application/vnd.example.event" });

        await publisher.PublishAsync(new OutboxStoredMessage(OutboxMessageIds.New(), 1, new byte[] { 1 }, 0, OutboxContentFormat.Json, OutboxContentEncoding.None));
        await publisher.PublishAsync(new OutboxStoredMessage(OutboxMessageIds.New(), 1, new byte[] { 2 }, 0, OutboxContentFormat.MemoryPack, OutboxContentEncoding.None));

        Assert.All(await NatsTestServer.ReadAllAsync(stream),
            message => Assert.Equal("application/vnd.example.event", NatsTestServer.Header(message, NatsOutboxHeaders.ContentType)));
    }

    [Fact]
    public async Task SubjectForType_IsCachedPerTypeAfterItsFirstUse_AndNullFallsBackToTheSubject()
    {
        await using var connection = await NatsTestServer.ConnectAsync(fixture.Url);
        var (stream, subject) = await NatsTestServer.CreateStreamAsync(connection);
        var routed = stream.Info.Config.Name + ".routed";
        var calls = new System.Collections.Concurrent.ConcurrentDictionary<int, int>();
        await using var publisher = new NatsOutboxPublisher(connection, new NatsOutboxPublisherOptions
        {
            Subject = subject,
            SubjectForType = typeId =>
            {
                calls.AddOrUpdate(typeId, 1, static (_, count) => count + 1);
                return typeId == 7 ? routed : null;
            },
        });

        for (var i = 0; i < 3; i++)
        {
            Assert.Equal(OutboxPublishStatus.Published, (await publisher.PublishAsync(NatsTestServer.Message([7], typeId: 7))).Status);
            Assert.Equal(OutboxPublishStatus.Published, (await publisher.PublishAsync(NatsTestServer.Message([8], typeId: 8))).Status);
        }

        Assert.Equal(new Dictionary<int, int> { [7] = 1, [8] = 1 }, calls.OrderBy(pair => pair.Key).ToDictionary());
        var stored = await NatsTestServer.ReadAllAsync(stream);
        Assert.Equal(6, stored.Count);
        Assert.All(stored, message => Assert.Equal(message.Data![0] == 7 ? routed : subject, message.Subject));
    }

    [Fact]
    public async Task ConcurrentSinglePublishes_AreAllPublishedWithUniqueIdsAndExactBodies()
    {
        await using var connection = await NatsTestServer.ConnectAsync(fixture.Url);
        var (stream, subject) = await NatsTestServer.CreateStreamAsync(connection);
        await using var publisher = new NatsOutboxPublisher(connection, new NatsOutboxPublisherOptions { Subject = subject });
        var ids = Enumerable.Range(0, 24).Select(_ => OutboxMessageIds.New()).ToArray();

        var results = await Task.WhenAll(ids.Select(async id =>
        {
            var payload = new byte[51200];
            id.TryWriteBytes(payload);
            payload[^1] = 77;
            // The batch frees its copy as soon as the publish returns, so a late read of the content would see freed memory.
            using var batch = OutboxMessageBatch.CopyFrom([new OutboxStoredMessage(id, 1, payload, 0, OutboxContentFormat.Raw, OutboxContentEncoding.None)]);
            return await publisher.PublishAsync(batch[0]);
        }));

        Assert.All(results, result => Assert.Equal(OutboxPublishStatus.Published, result.Status));
        var received = new HashSet<Guid>();
        foreach (var message in await NatsTestServer.ReadAllAsync(stream))
        {
            var id = Guid.Parse(NatsTestServer.Header(message, NatsOutboxHeaders.MessageId)!);
            Assert.Equal(id, new Guid(message.Data.AsSpan(0, 16)));
            Assert.Equal(51200, message.Data!.Length);
            Assert.Equal(77, message.Data[^1]);
            Assert.True(received.Add(id));
        }
        Assert.Equal(ids.Order(), received.Order());
    }

    [Fact]
    public async Task TheSameRowPublishedTwice_IsPublishedBothTimes_AndTheStreamHoldsItOnce()
    {
        await using var connection = await NatsTestServer.ConnectAsync(fixture.Url);
        var (stream, subject) = await NatsTestServer.CreateStreamAsync(connection);
        await using var publisher = new NatsOutboxPublisher(connection, new NatsOutboxPublisherOptions { Subject = subject });
        var message = NatsTestServer.Message([4, 2]);

        Assert.Equal(OutboxPublishStatus.Published, (await publisher.PublishAsync(message)).Status);
        // A republish after a lost ack: JetStream acknowledges it as a duplicate of the stored id.
        Assert.Equal(OutboxPublishStatus.Published, (await publisher.PublishAsync(message)).Status);
        var results = NatsTestServer.Unset(2);
        await publisher.PublishBatchAsync([message, NatsTestServer.Message([5])], results, maxInFlight: 1);

        Assert.All(results, result => Assert.Equal(OutboxPublishStatus.Published, result.Status));
        Assert.Equal(new[] { new byte[] { 4, 2 }, new byte[] { 5 } }, (await NatsTestServer.ReadAllAsync(stream)).Select(stored => stored.Data!));
    }

    [Fact]
    public async Task SubjectWithoutAStream_IsUnavailableAtOnce_NotAfterTheAckTimeout()
    {
        await using var connection = await NatsTestServer.ConnectAsync(fixture.Url);
        // An hour-long ack timeout: only the server's no-responders reply can end these publishes within the test's wait.
        await using var publisher = new NatsOutboxPublisher(connection,
            new NatsOutboxPublisherOptions { Subject = $"nostream_{Guid.NewGuid():N}", AckTimeout = TimeSpan.FromHours(1) });

        var single = await publisher.PublishAsync(NatsTestServer.Message()).AsTask().WaitAsync(TimeSpan.FromSeconds(30));
        var results = NatsTestServer.Unset(3);
        await publisher.PublishBatchAsync([NatsTestServer.Message(), NatsTestServer.Message(), NatsTestServer.Message()], results, maxInFlight: 3)
            .AsTask().WaitAsync(TimeSpan.FromSeconds(30));

        Assert.All(results.Append(single), result =>
        {
            Assert.Equal(OutboxPublishStatus.Unavailable, result.Status);
            Assert.Contains(typeof(NatsNoRespondersException).FullName!, result.Error, StringComparison.Ordinal);
            // One subject: nothing else could be sent either, so this is not one destination's trouble.
            Assert.False(result.DestinationMissing);
        });
    }

    /// <summary>With SubjectForType the publisher has more than one subject, so a subject no stream captures is that destination's own trouble.</summary>
    [Fact]
    public async Task SubjectWithoutAStream_IsAMissingDestination_WhenSubjectForTypeIsSet()
    {
        await using var connection = await NatsTestServer.ConnectAsync(fixture.Url);
        await using var publisher = new NatsOutboxPublisher(connection, new NatsOutboxPublisherOptions
        {
            Subject = $"nostream_{Guid.NewGuid():N}", SubjectForType = static _ => null, AckTimeout = TimeSpan.FromHours(1)
        });

        var single = await publisher.PublishAsync(NatsTestServer.Message()).AsTask().WaitAsync(TimeSpan.FromSeconds(30));
        var results = NatsTestServer.Unset(2);
        await publisher.PublishBatchAsync([NatsTestServer.Message(), NatsTestServer.Message()], results, maxInFlight: 2)
            .AsTask().WaitAsync(TimeSpan.FromSeconds(30));

        Assert.All(results.Append(single), result => Assert.Equal((OutboxPublishStatus.Unavailable, true), (result.Status, result.DestinationMissing)));
    }

    /// <summary>
    /// A limit with DiscardNew can belong to one subject, so a refused store is unavailable, not an outage: the batch goes
    /// on and the dispatcher charges the message only when another one was published. One in flight at a time makes the
    /// order certain.
    /// </summary>
    [Fact]
    public async Task FullStreamThatDiscardsNew_IsUnavailable_AndTheBatchGoesOn()
    {
        await using var connection = await NatsTestServer.ConnectAsync(fixture.Url);
        var (stream, subject) = await NatsTestServer.CreateStreamAsync(connection, config =>
        {
            config.MaxMsgs = 1;
            config.Discard = StreamConfigDiscard.New;
        });
        await using var publisher = new NatsOutboxPublisher(connection, new NatsOutboxPublisherOptions { Subject = subject });
        var results = NatsTestServer.Unset(3);

        await publisher.PublishBatchAsync([NatsTestServer.Message([1]), NatsTestServer.Message([2]), NatsTestServer.Message([3])], results,
            maxInFlight: 1);

        Assert.Equal([OutboxPublishStatus.Published, OutboxPublishStatus.Unavailable, OutboxPublishStatus.Unavailable], results.Select(result => result.Status));
        Assert.All(results.Skip(1), result => Assert.Contains("err_code 10077", result.Error, StringComparison.Ordinal));
        Assert.Equal(1, await NatsTestServer.CountAsync(stream));
    }

    /// <summary>
    /// A core subscriber instead of a stream: one that never answers leaves the publish unavailable at the ack timeout, and
    /// one that answers with something other than a PubAck fails the message instead of completing it.
    /// </summary>
    [Fact]
    public async Task SubjectTakenByACoreSubscriber_IsUnavailableWithoutAnAnswer_AndFailedForAnAnswerThatIsNoPubAck()
    {
        await using var connection = await NatsTestServer.ConnectAsync(fixture.Url);
        var prefix = $"core_{Guid.NewGuid():N}";
        // Subscribed on the publishers' connection, so the server has both subscriptions before the first request.
        await using var silent = await connection.SubscribeCoreAsync<byte[]>(prefix + ".silent");
        await using var service = await connection.SubscribeCoreAsync<byte[]>(prefix + ".service");
        var answering = Task.Run(async () => await (await service.Msgs.ReadAsync()).ReplyAsync("{\"stream\":\"orders\"}"u8.ToArray()));
        await using var silentPublisher = new NatsOutboxPublisher(connection,
            new NatsOutboxPublisherOptions { Subject = prefix + ".silent", AckTimeout = TimeSpan.FromMilliseconds(200) });
        await using var servicePublisher = new NatsOutboxPublisher(connection, new NatsOutboxPublisherOptions { Subject = prefix + ".service" });

        var unanswered = await silentPublisher.PublishAsync(NatsTestServer.Message());
        var answered = await servicePublisher.PublishAsync(NatsTestServer.Message());
        await answering;

        Assert.Equal(OutboxPublishStatus.Unavailable, unanswered.Status);
        Assert.Contains(typeof(NatsNoReplyException).FullName!, unanswered.Error, StringComparison.Ordinal);
        Assert.Equal(OutboxPublishStatus.Failed, answered.Status);
        Assert.Equal("The NATS reply carried no PubAck.", answered.Error);
    }

    /// <summary>
    /// The silent subscriber has received every request before the deadline, so the client was waiting for the PubAck when
    /// the token fired: the batch reports the sends as unavailable, the single call throws.
    /// </summary>
    [Fact]
    public async Task CanceledWhileWaitingForThePubAck_IsUnavailableInABatch_AndThrowsAlone()
    {
        await using var connection = await NatsTestServer.ConnectAsync(fixture.Url);
        var subject = $"core_{Guid.NewGuid():N}";
        await using var silent = await connection.SubscribeCoreAsync<byte[]>(subject);
        await using var publisher = new NatsOutboxPublisher(connection, new NatsOutboxPublisherOptions { Subject = subject, AckTimeout = TimeSpan.FromHours(1) });
        using var deadline = new CancellationTokenSource();
        using var singleDeadline = new CancellationTokenSource();
        var results = NatsTestServer.Unset(2);

        var batch = publisher.PublishBatchAsync([NatsTestServer.Message(), NatsTestServer.Message()], results, maxInFlight: 2, deadline.Token).AsTask();
        var single = publisher.PublishAsync(NatsTestServer.Message(), singleDeadline.Token).AsTask();
        await NatsTestServer.ReceiveAsync(silent, 3);
        await deadline.CancelAsync();
        await singleDeadline.CancelAsync();
        await batch.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.All(results, result =>
        {
            Assert.Equal(OutboxPublishStatus.Unavailable, result.Status);
            Assert.Contains("canceled", result.Error, StringComparison.OrdinalIgnoreCase);
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => single.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    /// <summary>
    /// The requests were written and the server went away before their PubAcks: whatever ended the wait, no message can be
    /// sent now, so both paths report an outage and charge nothing.
    /// </summary>
    [Fact]
    public async Task ServerStoppedWhileWaitingForThePubAck_IsAnOutageOnBothPaths()
    {
        var server = NatsTestServer.Create();
        await server.StartAsync();
        try
        {
            await using var connection = await NatsTestServer.ConnectAsync(server.GetConnectionString());
            var subject = $"core_{Guid.NewGuid():N}";
            await using var silent = await connection.SubscribeCoreAsync<byte[]>(subject);
            await using var publisher = new NatsOutboxPublisher(connection, new NatsOutboxPublisherOptions { Subject = subject, AckTimeout = TimeSpan.FromHours(1) });
            using var deadline = new CancellationTokenSource();
            var results = NatsTestServer.Unset(2);

            var batch = publisher.PublishBatchAsync([NatsTestServer.Message(), NatsTestServer.Message()], results, maxInFlight: 2, deadline.Token).AsTask();
            var single = publisher.PublishAsync(NatsTestServer.Message(), deadline.Token).AsTask();
            await NatsTestServer.ReceiveAsync(silent, 3);
            await server.StopAsync();
            await NatsTestServer.WaitUntilNotOpenAsync(connection);
            await deadline.CancelAsync();
            await batch.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.All(results.Append(await single.WaitAsync(TimeSpan.FromSeconds(10))),
                result => Assert.Equal(OutboxPublishStatus.Outage, result.Status));
        }
        finally { await server.DisposeAsync(); }
    }

    /// <summary>
    /// A connection that never connected and keeps retrying holds each publish in the client's connect wait, before anything
    /// is written. At the deadline that is an outage on both paths, and the batch starts nothing after it.
    /// </summary>
    [Fact]
    public async Task CanceledWhileTheFirstConnectIsPending_IsAnOutageOnBothPaths()
    {
        using var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        await using var connection = new NatsConnection(new NatsOpts { Url = $"nats://127.0.0.1:{port}", RetryOnInitialConnect = true });
        await using var publisher = new NatsOutboxPublisher(connection, new NatsOutboxPublisherOptions { Subject = "never.sent" });
        using var deadline = new CancellationTokenSource();
        var results = NatsTestServer.Unset(3);

        // Both calls run to their first wait before returning, so the batch has started its two sends.
        var batch = publisher.PublishBatchAsync([NatsTestServer.Message(), NatsTestServer.Message(), NatsTestServer.Message()], results,
            maxInFlight: 2, deadline.Token).AsTask();
        var single = publisher.PublishAsync(NatsTestServer.Message(), deadline.Token).AsTask();
        await deadline.CancelAsync();
        await batch.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal([OutboxPublishStatus.Outage, OutboxPublishStatus.Outage, OutboxPublishStatus.NotSent], results.Select(result => result.Status));
        Assert.Equal(OutboxPublishStatus.Outage, (await single.WaitAsync(TimeSpan.FromSeconds(10))).Status);
        Assert.NotEqual(NatsConnectionState.Open, connection.ConnectionState);
    }

    /// <summary>A send held before it reaches the server keeps the disposal waiting; nothing else is sent after it began.</summary>
    [Fact]
    public async Task DisposeWhileAPublishIsInFlight_WaitsForIt_ThenReportsOutages_AndLeavesTheConnectionOpen()
    {
        await using var connection = await NatsTestServer.ConnectAsync(fixture.Url);
        var (stream, subject) = await NatsTestServer.CreateStreamAsync(connection);
        var gate = GatedNatsConnection.Wrap(connection);
        var publisher = new NatsOutboxPublisher(gate.Connection, new NatsOutboxPublisherOptions { Subject = subject });
        gate.Hold();
        var started = gate.WhenStarted(1);
        var held = publisher.PublishAsync(NatsTestServer.Message([9])).AsTask();
        await started.WaitAsync(TimeSpan.FromSeconds(10));

        var disposing = publisher.DisposeAsync().AsTask();
        Assert.False(disposing.IsCompleted);
        var late = await publisher.PublishAsync(NatsTestServer.Message());
        var lateBatch = NatsTestServer.Unset(2);
        await publisher.PublishBatchAsync([NatsTestServer.Message(), NatsTestServer.Message()], lateBatch, maxInFlight: 2);
        using (var canceled = new CancellationTokenSource())
        {
            await canceled.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await publisher.PublishAsync(NatsTestServer.Message(), canceled.Token));
        }
        Assert.False(disposing.IsCompleted);

        gate.Release();
        await disposing.WaitAsync(TimeSpan.FromSeconds(10));
        await publisher.DisposeAsync();
        Assert.Equal(OutboxPublishStatus.Published, (await held).Status);
        Assert.Equal(OutboxPublishStatus.Outage, late.Status);
        Assert.All(lateBatch, result => Assert.Equal(OutboxPublishStatus.Outage, result.Status));
        Assert.Equal(1, gate.Started);
        Assert.Equal(NatsConnectionState.Open, connection.ConnectionState);
        Assert.Equal(new byte[] { 9 }, Assert.Single(await NatsTestServer.ReadAllAsync(stream)).Data);
    }

    [Fact]
    public async Task PreCanceledCalls_ThrowAndSendNothing()
    {
        await using var connection = await NatsTestServer.ConnectAsync(fixture.Url);
        var (stream, subject) = await NatsTestServer.CreateStreamAsync(connection);
        await using var publisher = new NatsOutboxPublisher(connection, new NatsOutboxPublisherOptions { Subject = subject });
        using var canceled = new CancellationTokenSource();
        await canceled.CancelAsync();
        var results = NatsTestServer.Unset(2);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await publisher.PublishAsync(NatsTestServer.Message(), canceled.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await publisher.PublishBatchAsync([NatsTestServer.Message(), NatsTestServer.Message()], results, maxInFlight: 2, canceled.Token));

        Assert.All(results, result => Assert.Equal(OutboxPublishStatus.NotSent, result.Status));
        Assert.Equal(0, await NatsTestServer.CountAsync(stream));
    }

    /// <summary>
    /// 10158 (a duplicate id still being stored) and 10077 (the store refused it, a 503) leave the charge to the dispatcher;
    /// the other 503s are outages.
    /// </summary>
    [Theory]
    [InlineData(400, 10054, OutboxPublishStatus.Rejected)]
    [InlineData(503, 10158, OutboxPublishStatus.Unavailable)]
    [InlineData(503, 10077, OutboxPublishStatus.Unavailable)]
    [InlineData(503, 10047, OutboxPublishStatus.Outage)]
    [InlineData(503, 0, OutboxPublishStatus.Outage)]
    [InlineData(400, 10071, OutboxPublishStatus.Failed)]
    public void Classify_MapsEachPubAckErrorToItsOutcome(int code, int errCode, OutboxPublishStatus expected)
    {
        var ack = new PubAckResponse { Error = new ApiError { Code = code, ErrCode = errCode, Description = "refused" } };

        var result = NatsOutboxPublisher.Classify(new NatsMsg<PubAckResponse>("subject", null, 0, null, ack, null));

        Assert.Equal(expected, result.Status);
        Assert.Contains($"err_code {errCode}", result.Error, StringComparison.Ordinal);
    }

    /// <summary>
    /// A stored message's PubAck, also a duplicate, reads as the shared instance; every other reply is read in full, so
    /// <see cref="NatsOutboxPublisher.Classify(in NatsMsg{PubAckResponse})"/> sees what it saw before.
    /// </summary>
    [Theory]
    [InlineData("""{"stream":"ORDERS","seq":7}""", true)]
    [InlineData("""{"stream":"ORDERS","domain":"hub","seq":7,"duplicate":true,"val":"x"}""", true)]
    [InlineData("""{"seq":7,"stream":"ORDERS"}""", true)]
    [InlineData("""{"stream":"ORDERS","seq":0}""", false)]
    [InlineData("""{"stream":"","seq":7}""", false)]
    [InlineData("""{"stream":" ","seq":7}""", false)]
    [InlineData("{\"stream\":\"\\u004F\",\"seq\":7}", false)]
    [InlineData("""{"seq":7}""", false)]
    [InlineData("""{"stream":"ORDERS"}""", false)]
    [InlineData("""{"error":{"code":503,"err_code":10077,"description":"refused"},"stream":"ORDERS","seq":7}""", false)]
    [InlineData("""{"stream":"ORDERS","seq":7,"error":{"code":400,"err_code":10054,"description":"too big"}}""", false)]
    [InlineData("""{"stream":null,"seq":7}""", false)]
    [InlineData("""{"stream":"ORDERS","seq":7,"duplicate":"yes"}""", false)]
    [InlineData("""{"stream":"ORDERS","seq":7,"duplicate":null}""", false)]
    [InlineData("""{"stream":"ORDERS","seq":7,"domain":5}""", false)]
    [InlineData("""{"stream":"ORDERS","seq":7,"domain":null}""", true)]
    [InlineData("""{"stream":"ORDERS","seq":7}garbage""", false)]
    [InlineData("""{"stream":"ORDERS","seq":7} """, true)]
    [InlineData("""[1]""", false)]
    [InlineData("""not json""", false)]
    [InlineData("", false)]
    public void PubAckReader_SharesOnlyAStoredAck(string json, bool shared)
    {
        var bytes = new System.Buffers.ReadOnlySequence<byte>(System.Text.Encoding.UTF8.GetBytes(json));

        Assert.Equal(shared, NatsPubAckReader.IsStored(bytes));
        PubAckResponse? read;
        try { read = NatsPubAckReader.Default.Deserialize(bytes); }
        catch (Exception) { Assert.False(shared); return; }
        Assert.Equal(shared, ReferenceEquals(read, NatsPubAckReader.Stored));
        if (shared) Assert.Equal(OutboxPublishStatus.Published, NatsOutboxPublisher.Classify(new NatsMsg<PubAckResponse>("s", null, 0, null, read, null)).Status);
        else if (read?.Error is { } error) Assert.Equal(NatsJSJsonSerializer<PubAckResponse>.Default.Deserialize(bytes)!.Error!.ErrCode, error.ErrCode);
    }

    /// <summary>The type header is made once per type id and does not follow the thread's culture.</summary>
    [Fact]
    public void TypeName_IsOneInvariantStringPerTypeId()
    {
        var previous = CultureInfo.CurrentCulture;
        var culture = (CultureInfo)CultureInfo.InvariantCulture.Clone();
        culture.NumberFormat.NegativeSign = "~";
        CultureInfo.CurrentCulture = culture;
        try
        {
            Assert.Equal("4321", OutboxWireText.TypeName(4321));
            Assert.Same(OutboxWireText.TypeName(4321), OutboxWireText.TypeName(4321));
            Assert.Equal("-8", OutboxWireText.TypeName(-8));
        }
        finally { CultureInfo.CurrentCulture = previous; }
    }
}

/// <summary>
/// A single publish counts itself in flight and leaves in one method; these pin that every way out of it leaves, so a
/// disposal is not kept waiting. No server: the connection is scripted.
/// </summary>
public sealed class NatsOutboxPublisherInFlightTests
{
    [Fact]
    public async Task EveryExitOfASinglePublish_Leaves_SoDisposalCompletesAtOnce()
    {
        var connection = ScriptedNatsConnection.Create();
        var publisher = new NatsOutboxPublisher(connection.Connection, new NatsOutboxPublisherOptions { Subject = "orders" });

        connection.Reply = _ => new(new NatsMsg<PubAckResponse>("orders", null, 0, null, new PubAckResponse { Stream = "s", Seq = 1 }, null));
        Assert.Equal(OutboxPublishStatus.Published, (await publisher.PublishAsync(NatsTestServer.Message())).Status);
        connection.Reply = _ => ValueTask.FromException<NatsMsg<PubAckResponse>>(new InvalidOperationException("simulated"));
        Assert.Equal(OutboxPublishStatus.Failed, (await publisher.PublishAsync(NatsTestServer.Message())).Status);
        using (var deadline = new CancellationTokenSource())
        {
            connection.Reply = _ =>
            {
                deadline.Cancel();
                return ValueTask.FromCanceled<NatsMsg<PubAckResponse>>(deadline.Token);
            };
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await publisher.PublishAsync(NatsTestServer.Message(), deadline.Token));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await publisher.PublishAsync(NatsTestServer.Message(), deadline.Token));
        }
        connection.State = NatsConnectionState.Reconnecting;
        Assert.Equal(OutboxPublishStatus.Outage, (await publisher.PublishAsync(NatsTestServer.Message())).Status);
        connection.State = NatsConnectionState.Open;
        var ack = new TaskCompletionSource<NatsMsg<PubAckResponse>>(TaskCreationOptions.RunContinuationsAsynchronously);
        connection.Reply = _ => new(ack.Task);
        var held = publisher.PublishAsync(NatsTestServer.Message()).AsTask();

        var disposing = publisher.DisposeAsync().AsTask();
        Assert.False(disposing.IsCompleted);
        ack.SetResult(new NatsMsg<PubAckResponse>("orders", null, 0, null, new PubAckResponse { Stream = "s", Seq = 2 }, null));
        await disposing.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(OutboxPublishStatus.Published, (await held).Status);
        Assert.Equal(OutboxPublishStatus.Outage, (await publisher.PublishAsync(NatsTestServer.Message())).Status);
        Assert.True(publisher.DisposeAsync().IsCompleted);
    }
}

/// <summary>
/// What a publish does before it sends (the subject, the content type, the headers) is this message's own: an error there is
/// its failure, also on a connection that is not open yet. Read as an outage, it would hold every row behind it.
/// </summary>
public sealed class NatsOutboxPublisherPreparationTests
{
    private static ValueTask<NatsMsg<PubAckResponse>> Stored() =>
        new(new NatsMsg<PubAckResponse>("orders", null, 0, null, new PubAckResponse { Stream = "s", Seq = 1 }, null));

    [Theory]
    [InlineData(NatsConnectionState.Closed, "throws")]
    [InlineData(NatsConnectionState.Closed, "")]
    [InlineData(NatsConnectionState.Closed, " ")]
    [InlineData(NatsConnectionState.Closed, "has space")]
    [InlineData(NatsConnectionState.Closed, "line\nbreak")]
    [InlineData(NatsConnectionState.Connecting, "throws")]
    [InlineData(NatsConnectionState.Open, "throws")]
    [InlineData(NatsConnectionState.Open, "")]
    [InlineData(NatsConnectionState.Open, "has space")]
    public async Task UnusableSubjectForType_IsFailed_AndIsAskedForAgain(NatsConnectionState state, string subject)
    {
        var sent = 0;
        var usable = false;
        var connection = ScriptedNatsConnection.Create();
        connection.State = state;
        connection.Reply = _ => { sent++; return Stored(); };
        await using var publisher = new NatsOutboxPublisher(connection.Connection, new NatsOutboxPublisherOptions
        {
            Subject = "orders",
            SubjectForType = _ => usable ? "orders.usable" : subject == "throws" ? throw new InvalidOperationException("no subject") : subject,
        });
        var results = NatsTestServer.Unset(2);

        Assert.Equal(OutboxPublishStatus.Failed, (await publisher.PublishAsync(NatsTestServer.Message())).Status);
        await publisher.PublishBatchAsync([NatsTestServer.Message(), NatsTestServer.Message()], results, maxInFlight: 1);

        Assert.All(results, result => Assert.Equal(OutboxPublishStatus.Failed, result.Status));
        Assert.Equal(0, sent);
        // Nothing unusable was cached.
        usable = true;
        Assert.Equal(OutboxPublishStatus.Published, (await publisher.PublishAsync(NatsTestServer.Message())).Status);
    }

    [Theory]
    [InlineData(NatsConnectionState.Closed)]
    [InlineData(NatsConnectionState.Open)]
    public async Task ThrowingContentTypeSerializer_IsFailed(NatsConnectionState state)
    {
        var connection = ScriptedNatsConnection.Create();
        connection.State = state;
        connection.Reply = _ => Stored();
        await using var publisher = new NatsOutboxPublisher(connection.Connection,
            new NatsOutboxPublisherOptions { Subject = "orders", Serializer = new ThrowingContentType() });
        var custom = new OutboxStoredMessage(OutboxMessageIds.New(), 1, new byte[] { 1 }, 0, (OutboxContentFormat)1000, OutboxContentEncoding.None);

        Assert.Equal(OutboxPublishStatus.Failed, (await publisher.PublishAsync(custom)).Status);
        Assert.Equal(OutboxPublishStatus.Published, (await publisher.PublishAsync(NatsTestServer.Message())).Status);
    }

    // The client writes a header text that its encoding cannot hold with '?' and no error, so the row would count as published.
    private const string German = "Bestellung.Gr\u00f6\u00dfe", Russian = "\u0417\u0430\u043a\u0430\u0437";
    // A lone surrogate, which strict UTF-8 cannot encode. An attribute cannot carry one (its blob is UTF-8), so the cases name
    // it and WithLoneSurrogate puts it in.
    private const string LoneSurrogate = "Bestellung.<lone surrogate>";

    private static string? WithLoneSurrogate(string? text) => text?.Replace("<lone surrogate>", "\ud800", StringComparison.Ordinal);

    // A strict encoding throws EncoderFallbackException instead of writing '?'.
    private static Encoding HeaderEncoding(string name) => name switch
    {
        "ascii" => Encoding.ASCII,
        "latin1" => Encoding.Latin1,
        "strict-ascii" => Encoding.GetEncoding("us-ascii", EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback),
        "strict-utf8" => new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true),
        _ => throw new ArgumentOutOfRangeException(nameof(name)),
    };

    [Theory]
    [InlineData("ascii", German, null)]
    [InlineData("ascii", null, "application/vnd." + German)]
    [InlineData("latin1", Russian, null)]
    [InlineData("latin1", null, "application/vnd." + Russian)]
    [InlineData("strict-ascii", German, null)]
    [InlineData("strict-ascii", null, "application/vnd." + German)]
    [InlineData("strict-utf8", LoneSurrogate, null)]
    [InlineData("strict-utf8", null, "application/vnd." + LoneSurrogate)]
    public void Create_RefusesATypeNameOrContentTypeTheHeaderEncodingCannotHold(string encoding, string? typeName, string? contentType)
    {
        typeName = WithLoneSurrogate(typeName);
        contentType = WithLoneSurrogate(contentType);
        var connection = ScriptedNatsConnection.Create();
        connection.Options = NatsOpts.Default with { HeaderEncoding = HeaderEncoding(encoding) };
        var formats = typeName is null ? null : new OutboxWireFormats().Wolverine<NatsNativeOrder>(w => w.TypeName(typeName));

        var error = Assert.Throws<ArgumentException>(() => new NatsOutboxPublisher(connection.Connection,
            new NatsOutboxPublisherOptions { Subject = "orders", WireFormats = formats, ContentType = contentType }));

        Assert.Contains(typeName ?? contentType!, error.Message, StringComparison.Ordinal);
        Assert.Contains("HeaderEncoding", error.Message);
    }

    [Theory]
    [InlineData("ascii", German, OutboxPublishStatus.Failed)]
    [InlineData("latin1", German, OutboxPublishStatus.Published)]
    [InlineData("latin1", Russian, OutboxPublishStatus.Failed)]
    [InlineData("strict-ascii", German, OutboxPublishStatus.Failed)]
    [InlineData("strict-utf8", German, OutboxPublishStatus.Published)]
    [InlineData("strict-utf8", LoneSurrogate, OutboxPublishStatus.Failed)]
    public async Task SerializerContentTypeTheHeaderEncodingCannotHold_IsFailed_AndNotSent(string encoding, string name, OutboxPublishStatus expected)
    {
        name = WithLoneSurrogate(name)!;
        var sent = 0;
        var connection = ScriptedNatsConnection.Create();
        connection.Options = NatsOpts.Default with { HeaderEncoding = HeaderEncoding(encoding) };
        connection.Reply = _ => { sent++; return Stored(); };
        await using var publisher = new NatsOutboxPublisher(connection.Connection,
            new NatsOutboxPublisherOptions { Subject = "orders", Serializer = new NamedContentType("application/vnd." + name) });
        var custom = new OutboxStoredMessage(OutboxMessageIds.New(), 1, new byte[] { 1 }, 0, (OutboxContentFormat)1000, OutboxContentEncoding.None);
        var results = NatsTestServer.Unset(1);

        var single = await publisher.PublishAsync(custom);
        await publisher.PublishBatchAsync([custom], results, maxInFlight: 1);

        Assert.Equal(expected, single.Status);
        Assert.Equal(expected, results[0].Status);
        if (expected == OutboxPublishStatus.Failed) Assert.Contains("HeaderEncoding", single.Error, StringComparison.Ordinal);
        if (expected == OutboxPublishStatus.Failed) Assert.Contains(name, single.Error, StringComparison.Ordinal);
        Assert.Equal(expected == OutboxPublishStatus.Published ? 2 : 0, sent);
        // A known format's content type is not the serializer's, so it is sent.
        Assert.Equal(OutboxPublishStatus.Published, (await publisher.PublishAsync(NatsTestServer.Message())).Status);
    }

    /// <summary>The connection's state comes first: while it reconnects nothing is prepared, so a bad selector is not charged.</summary>
    [Theory]
    [InlineData(NatsConnectionState.Reconnecting)]
    [InlineData(NatsConnectionState.Failed)]
    public async Task ReconnectingOrFailedConnection_IsAnOutage_BeforeTheSelectorIsAsked(NatsConnectionState state)
    {
        var connection = ScriptedNatsConnection.Create();
        connection.State = state;
        await using var publisher = new NatsOutboxPublisher(connection.Connection, new NatsOutboxPublisherOptions
        {
            Subject = "orders", SubjectForType = _ => throw new InvalidOperationException("no subject"),
        });

        Assert.Equal(OutboxPublishStatus.Outage, (await publisher.PublishAsync(NatsTestServer.Message())).Status);
    }

    [Fact]
    public async Task SelectorThatObservesTheCallersCanceledToken_Throws_AndAnotherCancellationIsFailed()
    {
        var connection = ScriptedNatsConnection.Create();
        using var deadline = new CancellationTokenSource();
        Action cancel = static () => throw new OperationCanceledException();
        await using var publisher = new NatsOutboxPublisher(connection.Connection, new NatsOutboxPublisherOptions
        {
            Subject = "orders", SubjectForType = _ => { cancel(); return null; },
        });

        Assert.Equal(OutboxPublishStatus.Failed, (await publisher.PublishAsync(NatsTestServer.Message(), deadline.Token)).Status);
        cancel = () => { deadline.Cancel(); deadline.Token.ThrowIfCancellationRequested(); };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await publisher.PublishAsync(NatsTestServer.Message(), deadline.Token));
    }

    [Fact]
    public async Task UnreachableServer_IsAnOutageOnBothPaths()
    {
        using var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        await using var connection = new NatsConnection(new NatsOpts { Url = $"nats://127.0.0.1:{port}" });
        await using var publisher = new NatsOutboxPublisher(connection, new NatsOutboxPublisherOptions { Subject = "never.sent", SubjectForType = _ => null });
        var results = NatsTestServer.Unset(2);

        var single = await publisher.PublishAsync(NatsTestServer.Message());
        await publisher.PublishBatchAsync([NatsTestServer.Message(), NatsTestServer.Message()], results, maxInFlight: 1);

        Assert.Equal(OutboxPublishStatus.Outage, single.Status);
        Assert.Equal([OutboxPublishStatus.Outage, OutboxPublishStatus.NotSent], results.Select(result => result.Status));
    }

    private sealed class ThrowingContentType : IOutboxSerializer
    {
        public OutboxContentFormat Format => (OutboxContentFormat)1000;
        public string GetContentType(OutboxContentFormat format) => throw new InvalidOperationException("no content type");
        public OutboxSerializedContent Serialize<T>(T outboxMessagePayload) => throw new NotSupportedException();
        public OutboxContentEncoding Serialize<T>(T outboxMessagePayload, System.Buffers.IBufferWriter<byte> bufferWriter) => throw new NotSupportedException();
        public OutboxSerializedContent Serialize(object message, Type type) => throw new NotSupportedException();
        public object? Deserialize(ReadOnlySpan<byte> data, Type type, OutboxContentFormat format, OutboxContentEncoding encoding) =>
            throw new NotSupportedException();
    }

    private sealed class NamedContentType(string contentType) : IOutboxSerializer
    {
        public OutboxContentFormat Format => (OutboxContentFormat)1000;
        public string GetContentType(OutboxContentFormat format) => contentType;
        public OutboxSerializedContent Serialize<T>(T outboxMessagePayload) => throw new NotSupportedException();
        public OutboxContentEncoding Serialize<T>(T outboxMessagePayload, System.Buffers.IBufferWriter<byte> bufferWriter) => throw new NotSupportedException();
        public OutboxSerializedContent Serialize(object message, Type type) => throw new NotSupportedException();
        public object? Deserialize(ReadOnlySpan<byte> data, Type type, OutboxContentFormat format, OutboxContentEncoding encoding) =>
            throw new NotSupportedException();
    }
}

/// <summary>A connection with a state the test sets and a PubAck reply the test scripts; it sends nothing.</summary>
public class ScriptedNatsConnection : DispatchProxy
{
    public NatsConnectionState State { get; set; } = NatsConnectionState.Open;
    public Func<CancellationToken, ValueTask<NatsMsg<PubAckResponse>>> Reply { get; set; } = _ => throw new InvalidOperationException("No reply scripted.");
    public NatsOpts Options { get; set; } = NatsOpts.Default;

    public static ScriptedNatsConnection Create() => (ScriptedNatsConnection)(object)Create<INatsConnection, ScriptedNatsConnection>();

    public INatsConnection Connection => (INatsConnection)(object)this;

    protected override object? Invoke(MethodInfo? method, object?[]? args) => method!.Name switch
    {
        "get_" + nameof(INatsConnection.ConnectionState) => State,
        "get_" + nameof(INatsConnection.Opts) => Options,
        nameof(INatsConnection.RequestAsync) when method.ReturnType == typeof(ValueTask<NatsMsg<PubAckResponse>>) => Reply((CancellationToken)args![^1]!),
        _ => throw new NotSupportedException(method.Name),
    };
}

/// <summary>
/// A real connection that counts the publisher's requests and how many are in flight together, and can hold each one
/// before it is sent until the test lets them go.
/// </summary>
public class GatedNatsConnection : DispatchProxy
{
    private INatsConnection _inner = null!;
    private TaskCompletionSource _open = Opened();
    private TaskCompletionSource _reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _target = -1;
    private int _started;
    private int _inFlight;
    private int _most;

    public static GatedNatsConnection Wrap(INatsConnection inner)
    {
        var proxy = (GatedNatsConnection)(object)Create<INatsConnection, GatedNatsConnection>();
        proxy._inner = inner;
        return proxy;
    }

    public INatsConnection Connection => (INatsConnection)(object)this;
    /// <summary>Requests the publisher has made.</summary>
    public int Started => Volatile.Read(ref _started);
    /// <summary>The most requests that were made and not yet answered at one time.</summary>
    public int MostInFlight => Volatile.Read(ref _most);
    /// <summary>Holds every request made from now on before it is sent, until <see cref="Release"/>.</summary>
    public void Hold() => _open = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public void Release() => _open.TrySetResult();

    /// <summary>Completes when the publisher has made <paramref name="count"/> requests. Call it before they are made.</summary>
    public Task WhenStarted(int count)
    {
        _reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Volatile.Write(ref _target, count);
        return _reached.Task;
    }

    private static TaskCompletionSource Opened()
    {
        var open = new TaskCompletionSource();
        open.SetResult();
        return open;
    }

    protected override object? Invoke(MethodInfo? method, object?[]? args) =>
        method!.Name == nameof(INatsConnection.RequestAsync) && method.ReturnType == typeof(ValueTask<NatsMsg<PubAckResponse>>)
            ? TrackAsync(method, args!)
            : Call(method, args);

    private object? Call(MethodInfo method, object?[]? args)
    {
        try { return method.Invoke(_inner, args); }
        catch (TargetInvocationException ex) { throw ex.InnerException!; }
    }

    private async ValueTask<NatsMsg<PubAckResponse>> TrackAsync(MethodInfo method, object?[] args)
    {
        var inFlight = Interlocked.Increment(ref _inFlight);
        for (var most = Volatile.Read(ref _most); inFlight > most; most = Volatile.Read(ref _most))
            if (Interlocked.CompareExchange(ref _most, inFlight, most) == most) break;
        if (Interlocked.Increment(ref _started) == Volatile.Read(ref _target)) _reached.TrySetResult();
        try
        {
            await _open.Task.WaitAsync((CancellationToken)args[^1]!);
            return await (ValueTask<NatsMsg<PubAckResponse>>)Call(method, args)!;
        }
        finally { Interlocked.Decrement(ref _inFlight); }
    }
}

public sealed class NatsDispatchTests(TestDbInDockerFixture fixture) : TestDbTestBase(fixture)
{
    private static OutboxDispatcher Dispatcher(IOutboxStore store, IOutboxPublisher publisher, bool batchPublish) =>
        new(store, publisher, Options.Create(new OutboxOptions
        {
            BatchSize = 100, PublishParallelism = 16, BatchPublish = batchPublish,
            PublishBatchTimeout = TimeSpan.FromSeconds(30), RetryIntervals = [TimeSpan.Zero]
        }), NullLogger<OutboxDispatcher>.Instance);

    [Fact]
    public async Task RowsWrittenThroughTheUnitOfWork_AreDispatchedAsOneBatch_AndLandInTheStream()
    {
        var server = NatsTestServer.Create();
        await server.StartAsync();
        try
        {
            await using var connection = await NatsTestServer.ConnectAsync(server.GetConnectionString());
            var (stream, subject) = await NatsTestServer.CreateStreamAsync(connection);
            await using var publisher = new NatsOutboxPublisher(connection, new NatsOutboxPublisherOptions { Subject = subject });
            await using (var db = TestDbContextFactory.CreateDbContext())
            {
                await db.Database.ExecuteSqlRawAsync(TestLayout.Tables.Truncate);
                await using var transaction = await db.Database.BeginTransactionAsync();
                await using var unitOfWork = new EFCoreOutboxUnitOfWork<FirstMicroserviceDbContext>(db, transaction, TestDataFactory.JsonOutboxSerializer,
                    TimeProvider.System);
                for (var i = 0; i < 20; i++)
                    unitOfWork.AddOutboxMessage(new ProductAddedEvent { Id = i, Name = "nats", CreationDate = DateTime.UtcNow, OutboxMessageId = OutboxMessageIds.New() });
                await unitOfWork.CommitAsync();
            }
            await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
            using var store = new NpgsqlPooledOutboxStore(source) { Schema = TestSchema.Current, Layout = TestLayout.Current, Completion = OutboxCompletion.MarkProcessed };

            var result = await Dispatcher(store, publisher, batchPublish: true).DispatchAsync();

            Assert.Equal(20, result.Acknowledged);
            Assert.False(result.PublisherUnavailable);
            await using var check = TestDbContextFactory.CreateDbContext();
            var rows = await check.OutboxMessages.ToDictionaryAsync(row => row.Id.ToString("D"));
            Assert.All(rows.Values, row => Assert.NotNull(row.ProcessedOnUtc));
            var stored = await NatsTestServer.ReadAllAsync(stream);
            Assert.Equal(rows.Keys.Order(), stored.Select(message => NatsTestServer.Header(message, NatsOutboxHeaders.MessageId)!).Order());
            Assert.All(stored, message =>
            {
                var row = rows[NatsTestServer.Header(message, NatsOutboxHeaders.MessageId)!];
                Assert.Equal(row.Content, message.Data);
                Assert.Equal(OutboxContentTypes.Json, NatsTestServer.Header(message, NatsOutboxHeaders.ContentType));
                Assert.Equal(TestDataFactory.ProductAddedEventTypeId.ToString(CultureInfo.InvariantCulture), NatsTestServer.Header(message, NatsOutboxHeaders.Type));
            });
        }
        finally { await server.DisposeAsync(); }
    }

    [Fact]
    public async Task StoppedServer_DispatchIsAnOutage_OnBothPaths_AndSpendsNoRetries()
    {
        var server = NatsTestServer.Create();
        await server.StartAsync();
        try
        {
            await using var connection = await NatsTestServer.ConnectAsync(server.GetConnectionString());
            var (_, subject) = await NatsTestServer.CreateStreamAsync(connection);
            await using var publisher = new NatsOutboxPublisher(connection, new NatsOutboxPublisherOptions { Subject = subject });
            await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
            using var store = new NpgsqlPooledOutboxStore(source) { Schema = TestSchema.Current, Layout = TestLayout.Current, Completion = OutboxCompletion.MarkProcessed };
            await SeedAsync(1);
            Assert.Equal(1, (await Dispatcher(store, publisher, batchPublish: false).DispatchAsync()).Acknowledged);

            await server.StopAsync();
            // Waits for the client to see the drop, so the dispatches below meet a reconnecting connection instead of racing it.
            await NatsTestServer.WaitUntilNotOpenAsync(connection);
            Assert.Equal(OutboxPublishStatus.Outage, (await publisher.PublishAsync(NatsTestServer.Message())).Status);

            await SeedAsync(5);
            foreach (var batchPublish in new[] { false, true })
            {
                var result = await Dispatcher(store, publisher, batchPublish).DispatchAsync();
                Assert.True(result.PublisherUnavailable);
                Assert.Equal(0, result.Acknowledged);
                Assert.Equal(0, result.Retried);
                Assert.Equal(5, result.Released);
                await using var db = TestDbContextFactory.CreateDbContext();
                Assert.All(await db.OutboxMessages.ToListAsync(), row =>
                {
                    Assert.Equal(0, row.RetryCount);
                    Assert.Null(row.FailedPermanentlyOnUtc);
                    Assert.Null(row.ProcessedOnUtc);
                });
            }
        }
        finally { await server.DisposeAsync(); }
    }

    [Fact]
    public async Task MissingFormatSubject_ChargesTheRowWithoutPausingDispatch()
    {
        await using var server = NatsTestServer.Create();
        await server.StartAsync();
        await using var connection = await NatsTestServer.ConnectAsync(server.GetConnectionString());
        var (stream, subject) = await NatsTestServer.CreateStreamAsync(connection);
        var formats = new OutboxWireFormats().Wolverine<ProductAddedEvent>(w =>
            w.ToSubject($"missing_{Guid.NewGuid():N}").RetryMissingDestinationAfter(TimeSpan.FromMinutes(2)));
        await using var publisher = new NatsOutboxPublisher(connection, new() { Subject = subject, WireFormats = formats });
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        using var store = new NpgsqlPooledOutboxStore(source) { Schema = TestSchema.Current, Layout = TestLayout.Current, Completion = OutboxCompletion.MarkProcessed };
        await SeedAsync(1);

        var result = await Dispatcher(store, publisher, batchPublish: true).DispatchAsync();

        Assert.Equal(0, result.Acknowledged);
        Assert.Equal(1, result.Retried);
        Assert.False(result.PublisherUnavailable);
        Assert.Equal(0, await NatsTestServer.CountAsync(stream));
        await using var db = TestDbContextFactory.CreateDbContext();
        var row = Assert.Single(await db.OutboxMessages.ToListAsync());
        Assert.Equal(1, row.RetryCount);
        Assert.Null(row.ProcessedOnUtc);
    }

    /// <summary>
    /// The bad rows come first and fill the first window (batch path) or the first claim (single path) of a connection that
    /// no publish has opened yet. They are charged, and the row behind them is published.
    /// </summary>
    [Theory]
    [InlineData(true, 16)]
    [InlineData(false, 100)]
    public async Task RowsWithAThrowingSubjectSelector_OnAColdConnection_AreCharged_AndDoNotBlockTheRowBehindThem(bool batchPublish, int bad)
    {
        const int BadType = 1, GoodType = 2;
        await using var server = NatsTestServer.Create();
        await server.StartAsync();
        await using var setup = await NatsTestServer.ConnectAsync(server.GetConnectionString());
        var (stream, subject) = await NatsTestServer.CreateStreamAsync(setup);
        await using var connection = new NatsConnection(new NatsOpts { Url = server.GetConnectionString() });
        await using var publisher = new NatsOutboxPublisher(connection, new NatsOutboxPublisherOptions
        {
            Subject = subject, SubjectForType = typeId => typeId == BadType ? throw new InvalidOperationException("no subject") : null,
        });
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        using var store = new NpgsqlPooledOutboxStore(source) { Schema = TestSchema.Current, Layout = TestLayout.Current, Completion = OutboxCompletion.MarkProcessed };
        await SeedAsync(bad + 1, i => i < bad ? BadType : GoodType);
        var dispatcher = Dispatcher(store, publisher, batchPublish);

        // The single path claims 100 rows at a time, so its good row is in the second claim.
        for (var pass = 0; pass < 2; pass++)
            Assert.False((await dispatcher.DispatchAsync()).PublisherUnavailable);

        await using var db = TestDbContextFactory.CreateDbContext();
        var rows = await db.OutboxMessages.ToListAsync();
        Assert.All(rows.Where(row => row.TypeId == BadType), row =>
        {
            Assert.InRange(row.RetryCount, 1, 2);
            Assert.Null(row.ProcessedOnUtc);
        });
        Assert.NotNull(Assert.Single(rows, row => row.TypeId == GoodType).ProcessedOnUtc);
        Assert.Equal(1, await NatsTestServer.CountAsync(stream));
    }

    private async Task SeedAsync(int count, Func<int, int>? typeId = null)
    {
        await using var db = TestDbContextFactory.CreateDbContext();
        await db.Database.ExecuteSqlRawAsync(TestLayout.Tables.Truncate);
        for (var i = 0; i < count; i++)
        {
            db.OutboxMessages.Add(new OutboxMessageEntity
            {
                Id = OutboxMessageIds.New(DateTimeOffset.UtcNow.AddMilliseconds(i)), TypeId = typeId?.Invoke(i) ?? 1, ContentFormat = OutboxContentFormat.Json,
                ContentEncoding = OutboxContentEncoding.None, Content = JsonSerializer.SerializeToUtf8Bytes(new { Id = i })
            });
        }

        await db.SaveChangesAsync();
    }
}
