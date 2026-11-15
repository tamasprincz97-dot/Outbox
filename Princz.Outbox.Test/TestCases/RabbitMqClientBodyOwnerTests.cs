using System.Security.Cryptography;
using RabbitMQ.Client;
using RabbitMQ.Client.Exceptions;
using Xunit;

namespace Princz.Outbox.Test.TestCases;

/// <summary>
/// Pins what RabbitMQ.Client does with the <c>bodyOwner</c> of a publish, which the zero-copy path of
/// <c>RabbitMqOutboxPublisher</c> relies on: the owner is released exactly once, whatever happens to the publish.
/// These tests are about the dependency, not about this library. Run them again when the client version changes.
/// </summary>
/// <remarks>
/// Read in the client's source at tag v7.3.0-beta.0 (projects/RabbitMQ.Client):
/// <list type="bullet">
/// <item>The method and header frames (the <c>BasicProperties</c>) are written into the client's own pooled buffer by
/// <c>Framing.SerializeToFrames</c> (Impl/Frame.cs:231-286), which <c>SessionBase.TransmitAsync</c> (Impl/SessionBase.cs:182-211)
/// calls before it hands the frame to the connection's write queue. So the properties are no longer read once the awaited
/// publish has completed; only the body is read later, by the write loop.</item>
/// <item>Every path that ends a publish without writing the body releases the owner: the <c>finally</c> of
/// <c>BasicPublishCoreAsync</c> while the owner has not reached a frame (Impl/Channel.BasicPublish.cs:268-273),
/// <c>TransmitAsync</c> on a closed session or a failed serialization (Impl/SessionBase.cs:186-209), and the frame's own
/// disposal when the write queue refuses it or is drained at shutdown (Impl/SocketFrameHandler.cs:337-420).</item>
/// </list>
/// </remarks>
public sealed class RabbitMqClientBodyOwnerTests(RabbitMqPublisherFixture fixture) : IClassFixture<RabbitMqPublisherFixture>
{
    internal sealed class CountingOwner : IDisposable
    {
        private int _disposed;
        public int Disposed => Volatile.Read(ref _disposed);
        public void Dispose() => Interlocked.Increment(ref _disposed);
    }

    private static readonly BasicProperties Persistent = new() { Persistent = true };

    private Task<IConnection> ConnectAsync() => new ConnectionFactory { Uri = new Uri(fixture.ConnectionString) }.CreateConnectionAsync();

    /// <summary>The client releases the owner on its write loop, which can run just after the publish has completed.</summary>
    private static async Task<int> SettledCountAsync(CountingOwner owner)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (owner.Disposed == 0 && DateTime.UtcNow < deadline) await Task.Delay(10);
        // A second release would come right behind the first.
        await Task.Delay(100);
        return owner.Disposed;
    }

    // Tracking on is the client's default; tracking off is how RabbitMqConfirmedChannel opens its channels.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BodyOwner_AfterAConfirmedPublish_IsDisposedOnce(bool tracking)
    {
        await using var connection = await ConnectAsync();
        await using var channel = await connection.CreateChannelAsync(new CreateChannelOptions(publisherConfirmationsEnabled: true,
            publisherConfirmationTrackingEnabled: tracking));
        var queue = (await channel.QueueDeclareAsync("", durable: false, exclusive: true, autoDelete: true)).QueueName;
        var owner = new CountingOwner();
        var body = "owned"u8.ToArray();

        await channel.BasicPublishAsync(string.Empty, queue, mandatory: true, Persistent, body, owner);

        Assert.Equal(1, await SettledCountAsync(owner));
        var delivered = await GetAsync(channel, queue);
        Assert.Equal(body, delivered.Body.ToArray());
    }

    [Fact]
    public async Task BodyOwner_WithAnEmptyBody_IsDisposedOnce()
    {
        await using var connection = await ConnectAsync();
        await using var channel = await connection.CreateChannelAsync(new CreateChannelOptions(publisherConfirmationsEnabled: true,
            publisherConfirmationTrackingEnabled: true));
        var queue = (await channel.QueueDeclareAsync("", durable: false, exclusive: true, autoDelete: true)).QueueName;
        var owner = new CountingOwner();

        await channel.BasicPublishAsync(string.Empty, queue, mandatory: true, Persistent, ReadOnlyMemory<byte>.Empty, owner);

        Assert.Equal(1, await SettledCountAsync(owner));
        var delivered = await GetAsync(channel, queue);
        Assert.Equal(0, delivered.Body.Length);
    }

    [Fact]
    public async Task BodyOwner_WhenTheTokenIsAlreadyCanceled_IsDisposedOnce_AndNothingArrives()
    {
        await using var connection = await ConnectAsync();
        await using var channel = await connection.CreateChannelAsync(new CreateChannelOptions(publisherConfirmationsEnabled: true,
            publisherConfirmationTrackingEnabled: true));
        var queue = (await channel.QueueDeclareAsync("", durable: false, exclusive: true, autoDelete: true)).QueueName;
        var owner = new CountingOwner();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await channel.BasicPublishAsync(string.Empty, queue,
            mandatory: true, Persistent, "canceled"u8.ToArray(), owner, new CancellationToken(canceled: true)));

        Assert.Equal(1, await SettledCountAsync(owner));
        Assert.Null(await channel.BasicGetAsync(queue, autoAck: true));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BodyOwner_OnAClosedChannel_IsDisposedOnce(bool tracking)
    {
        await using var connection = await ConnectAsync();
        await using var channel = await connection.CreateChannelAsync(new CreateChannelOptions(publisherConfirmationsEnabled: true,
            publisherConfirmationTrackingEnabled: tracking));
        await channel.CloseAsync();
        var owner = new CountingOwner();

        await Assert.ThrowsAsync<AlreadyClosedException>(async () => await channel.BasicPublishAsync(string.Empty, "no-such-queue",
            mandatory: true, Persistent, "closed"u8.ToArray(), owner));

        Assert.Equal(1, await SettledCountAsync(owner));
    }

    [Fact]
    public async Task BodyOwner_ASliceOfSeveralFrames_ArrivesByteForByte()
    {
        await using var connection = await ConnectAsync();
        await using var channel = await connection.CreateChannelAsync(new CreateChannelOptions(publisherConfirmationsEnabled: true,
            publisherConfirmationTrackingEnabled: true));
        var queue = (await channel.QueueDeclareAsync("", durable: false, exclusive: true, autoDelete: true)).QueueName;
        // A slice in the middle of a larger slab, as a batch hands it out, and larger than one frame (131072 bytes by default).
        const int offset = 1_000_003, length = 1_048_576;
        var slab = RandomNumberGenerator.GetBytes(3 * 1024 * 1024);
        var owner = new CountingOwner();

        await channel.BasicPublishAsync(string.Empty, queue, mandatory: true, Persistent, slab.AsMemory(offset, length), owner);

        Assert.Equal(1, await SettledCountAsync(owner));
        var delivered = await GetAsync(channel, queue);
        Assert.True(delivered.Body.Span.SequenceEqual(slab.AsSpan(offset, length)));
    }

    /// <summary>With tracking off the publish completes before the broker has the message, so the read polls.</summary>
    private static async Task<BasicGetResult> GetAsync(IChannel channel, string queue)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (true)
        {
            if (await channel.BasicGetAsync(queue, autoAck: true) is { } delivered) return delivered;
            Assert.True(DateTime.UtcNow < deadline, "The message did not arrive.");
            await Task.Delay(20);
        }
    }
}
