using System.Reflection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Princz.Outbox.Transport.RabbitMq;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using RabbitMQ.Client.Exceptions;
using Xunit;

namespace Princz.Outbox.Test.TestCases;

/// <summary>
/// The RabbitMQ publisher's per-message path over a fake channel that takes every send at once and confirms it from a
/// thread of its own, as the client's reader thread does. With no broker, what is measured is the library's own work;
/// <see cref="RabbitMqOutboxPublisherTests"/> covers the same paths against a real broker.
/// </summary>
[Collection("RabbitMQ publisher allocation")]
public sealed class RabbitMqPublisherFastPathTests
{
    private static OutboxStoredMessage Message(byte index = 0) =>
        new(Guid.NewGuid(), 1, new byte[] { index }, 0, OutboxContentFormat.Raw, OutboxContentEncoding.None);

    /// <summary>
    /// Bytes per batch of a warm dispatcher, and the messages acknowledged in the 200 batches measured. Runs off the test's
    /// synchronization context, as a worker does. Every thread of the process is counted, so the smallest of four rounds is
    /// kept: what another thread allocates once is in one round, what the dispatch allocates is in all of them.
    /// </summary>
    private static Task<(double PerBatch, int Acknowledged)> MeasureWarmAsync(OutboxDispatcher dispatcher) => Task.Run(async () =>
    {
        for (var i = 0; i < 50; i++) await dispatcher.DispatchAsync();
        var (best, acknowledged) = (double.MaxValue, 0);
        for (var round = 0; round < 4; round++)
        {
            var before = GC.GetTotalAllocatedBytes(precise: true);
            for (var i = 0; i < 50; i++) acknowledged += (await dispatcher.DispatchAsync()).Acknowledged;
            best = Math.Min(best, (GC.GetTotalAllocatedBytes(precise: true) - before) / 50.0);
        }
        return (best, acknowledged);
    });

    /// <summary>
    /// A send that goes out without suspending returns its confirm waiter as the publish result, and the waiter completes on
    /// the thread pool as its own work item. A warm dispatch then allocates only each message's id string, which is fresh per
    /// message on purpose (the client, a logger or a tracing listener may keep it).
    /// </summary>
    // The absolute bound holds for optimized code only; Debug builds allocate more in the async state machines.
#if DEBUG
    [Fact(Skip = "Allocation bound is measured on Release builds only.")]
#else
    [Fact]
#endif
    public async Task WarmWindowDispatch_AllocatesOnlyTheMessageIdPerMessage()
    {
        using var connection = new FakeConnection(capacity: 40_000);
        await using var publisher = await RabbitMqOutboxPublisher.CreateAsync(connection.Proxy,
            new RabbitMqOutboxPublisherOptions { RoutingKey = "queue", ChannelCount = 1 });
        var dispatcher = new OutboxDispatcher(new ReusableStore(100), publisher, Options.Create(new OutboxOptions { PublishParallelism = 16 }),
            NullLogger<OutboxDispatcher>.Instance);

        var (perBatch, acknowledged) = await MeasureWarmAsync(dispatcher);

        Assert.Equal(200 * 100, acknowledged);
        // The message id is a 36-character string of 96 B. The rest allows for the dispatch's own state machines missing the
        // pool's per-thread cache. Measured: 9,634-9,766 B per batch; at 6866084, with pooled state machines per message in
        // the dispatcher and the publisher, 43,860-53,515 B.
        Assert.True(perBatch < 100 * 96 + 1024, $"A warm dispatch of 100 messages through the publisher allocated {perBatch:F1} bytes.");
    }

    /// <summary>
    /// A Wolverine-native wire format (interop design, section 10) sets a type name, a content type and a <c>parent-id</c>
    /// header on the reused properties, so a warm dispatch still allocates only each message's id string: the header
    /// dictionary and the trace buffer are the waiter's own.
    /// </summary>
#if DEBUG
    [Fact(Skip = "Allocation bound is measured on Release builds only.")]
#else
    [Fact]
#endif
    public async Task WarmWindowDispatch_WithAWolverineNativeFormat_AllocatesOnlyTheMessageIdPerMessage()
    {
        const int typeId = 9741;
        MessageTypeHelper.Add(typeId, typeof(Princz.Outbox.Test.RabbitWireContracts.WireAllocation));
        var trace = System.Text.Encoding.UTF8.GetBytes("00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01");
        using var connection = new FakeConnection(capacity: 40_000);
        await using var publisher = await RabbitMqOutboxPublisher.CreateAsync(connection.Proxy, new RabbitMqOutboxPublisherOptions
        {
            RoutingKey = "queue", ChannelCount = 1,
            WireFormats = new OutboxWireFormats().Wolverine<Princz.Outbox.Test.RabbitWireContracts.WireAllocation>(w => w.SendToQueue("shipments")),
        });
        var store = new ReusableStore(100, i => new OutboxStoredMessage(Guid.NewGuid(), typeId, "{}"u8.ToArray(), 0, OutboxContentFormat.Json,
            OutboxContentEncoding.None, trace));
        var dispatcher = new OutboxDispatcher(store, publisher, Options.Create(new OutboxOptions { PublishParallelism = 16 }),
            NullLogger<OutboxDispatcher>.Instance);

        var (perBatch, acknowledged) = await MeasureWarmAsync(dispatcher);

        Assert.Equal(200 * 100, acknowledged);
        // The same bound as without a format: the message id (96 B) and the dispatch's own state machines.
        Assert.True(perBatch < 100 * 96 + 1024, $"A warm Wolverine-native dispatch of 100 messages allocated {perBatch:F1} bytes.");
    }

    /// <summary>
    /// The MassTransit envelope is written into a buffer the confirm waiter keeps and reuses, so a warm envelope dispatch
    /// allocates no buffer per message: only each message's id string, as without a format. No correlation ids: each is a
    /// fresh string per message by design, like the message id.
    /// </summary>
#if DEBUG
    [Fact(Skip = "Allocation bound is measured on Release builds only.")]
#else
    [Fact]
#endif
    public async Task WarmWindowDispatch_WithTheMassTransitEnvelope_AllocatesOnlyTheMessageIdPerMessage()
    {
        const int typeId = 9742;
        MessageTypeHelper.Add(typeId, typeof(Princz.Outbox.Test.RabbitWireContracts.WireAllocationEnveloped));
        using var connection = new FakeConnection(capacity: 40_000);
        await using var publisher = await RabbitMqOutboxPublisher.CreateAsync(connection.Proxy, new RabbitMqOutboxPublisherOptions
        {
            RoutingKey = "queue", ChannelCount = 1,
            WireFormats = new OutboxWireFormats().MassTransit<Princz.Outbox.Test.RabbitWireContracts.WireAllocationEnveloped>(m => m.SendToQueue("orders")),
        });
        var body = System.Text.Encoding.UTF8.GetBytes("{\"orderId\":\"8d2b5f8e-0000-0000-0000-000000000001\",\"pad\":\"" + new string('x', 2000) + "\"}");
        var store = new ReusableStore(100, i => new OutboxStoredMessage(OutboxMessageIds.New(), typeId, body, 0, OutboxContentFormat.Json,
            OutboxContentEncoding.None));
        var dispatcher = new OutboxDispatcher(store, publisher, Options.Create(new OutboxOptions { PublishParallelism = 16 }),
            NullLogger<OutboxDispatcher>.Instance);

        var (perBatch, acknowledged) = await MeasureWarmAsync(dispatcher);

        Assert.Equal(200 * 100, acknowledged);
        Assert.True(perBatch < 100 * 96 + 1024, $"A warm envelope dispatch of 100 messages allocated {perBatch:F1} bytes.");
    }

    /// <summary>Many sends on several channels from many dispatches at once: every one is confirmed as its own.</summary>
    [Fact]
    public async Task ConcurrentDispatches_OnSeveralChannels_ConfirmEveryMessage()
    {
        using var connection = new FakeConnection(capacity: 20_000);
        await using var publisher = await RabbitMqOutboxPublisher.CreateAsync(connection.Proxy,
            new RabbitMqOutboxPublisherOptions { RoutingKey = "queue", ChannelCount = 4 });
        var acknowledged = 0;
        await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(async () =>
        {
            var dispatcher = new OutboxDispatcher(new ReusableStore(100), publisher, Options.Create(new OutboxOptions { PublishParallelism = 64 }),
                NullLogger<OutboxDispatcher>.Instance);
            for (var i = 0; i < 100; i++) Interlocked.Add(ref acknowledged, (await dispatcher.DispatchAsync()).Acknowledged);
        })));

        Assert.Equal(4 * 100 * 100, acknowledged);
        Assert.Equal(4, connection.Channels.Count);
        Assert.Equal(4 * 100 * 100, connection.Channels.Sum(channel => channel.Published));
    }

    /// <summary>A nack fails its own message, with the client's exception type in the text; the others are confirmed.</summary>
    [Fact]
    public async Task Nack_FailsOnlyItsOwnMessage()
    {
        using var connection = new FakeConnection(capacity: 100, nack: tag => tag % 7 == 0);
        await using var publisher = await RabbitMqOutboxPublisher.CreateAsync(connection.Proxy,
            new RabbitMqOutboxPublisherOptions { RoutingKey = "queue", ChannelCount = 1 });

        var results = await Task.WhenAll(Enumerable.Range(0, 30).Select(i => publisher.PublishAsync(Message((byte)i)).AsTask()));

        // One channel numbers its sends from 1 in the order they went out, which is the order of the calls here.
        for (var i = 0; i < results.Length; i++)
        {
            if ((i + 1) % 7 != 0)
            {
                Assert.Equal(OutboxPublishStatus.Published, results[i].Status);
                continue;
            }
            Assert.Equal(OutboxPublishStatus.Failed, results[i].Status);
            Assert.Contains(typeof(PublishException).FullName!, results[i].Error);
        }
    }

    /// <summary>
    /// A send canceled while it waits for its confirm throws for the caller, ends its share of the publisher (disposal does
    /// not wait for it) and its confirm, arriving late, reaches no later message.
    /// </summary>
    [Fact]
    public async Task CanceledConfirmWait_EndsTheSend_AndItsLateConfirmReachesNoLaterMessage()
    {
        using var connection = new FakeConnection(capacity: 100);
        var publisher = await RabbitMqOutboxPublisher.CreateAsync(connection.Proxy,
            new RabbitMqOutboxPublisherOptions { RoutingKey = "queue", ChannelCount = 1 });
        var channel = Assert.Single(connection.Channels);
        channel.Paused = true;
        using var deadline = new CancellationTokenSource();
        var canceled = publisher.PublishAsync(Message(), deadline.Token).AsTask();
        Assert.Equal(1, channel.Published);
        deadline.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => canceled);

        // The confirm of the canceled send goes out first; the next message waits for its own.
        var next = publisher.PublishAsync(Message(1)).AsTask();
        channel.Paused = false;
        Assert.Equal(OutboxPublishStatus.Published, (await next.WaitAsync(TimeSpan.FromSeconds(10))).Status);
        Assert.Equal(2, channel.Published);
        await publisher.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
    }

    /// <summary>
    /// A blocked connection takes sends and confirms none, so a send already in flight when the broker blocks it ends at its
    /// deadline as the same outage as a send refused afterwards, on the single and the batch path. A connection shutdown ends
    /// the block, and disposal removes every handler it added to the caller's connection.
    /// </summary>
    [Fact]
    public async Task BlockedConnection_SendsInFlightEndAsAnOutage_AndShutdownAndDisposalLetGo()
    {
        using var connection = new FakeConnection(capacity: 100);
        var proxy = (ConnectionProxy)(object)connection.Proxy;
        var publisher = await RabbitMqOutboxPublisher.CreateAsync(connection.Proxy,
            new RabbitMqOutboxPublisherOptions { RoutingKey = "queue", ChannelCount = 1 });
        Assert.Equal(3, proxy.Subscribed);
        var channel = Assert.Single(connection.Channels);
        channel.Paused = true;

        using var deadline = new CancellationTokenSource();
        var single = publisher.PublishAsync(Message(), deadline.Token).AsTask();
        var results = new OutboxPublishResult[2];
        var batch = publisher.PublishBatchAsync([Message(1), Message(2)], results, 2, deadline.Token).AsTask();
        await proxy.RaiseAsync(nameof(IConnection.ConnectionBlockedAsync), new ConnectionBlockedEventArgs("low on memory"));
        await deadline.CancelAsync();
        await batch.WaitAsync(TimeSpan.FromSeconds(10));
        foreach (var result in results.Prepend(await single.WaitAsync(TimeSpan.FromSeconds(10))))
            Assert.Equal((OutboxPublishStatus.Outage, "RabbitMQ blocks publishing on this connection: low on memory"), (result.Status, result.Error));

        // A recovered connection starts unblocked.
        await proxy.RaiseAsync(nameof(IConnection.ConnectionShutdownAsync),
            new ShutdownEventArgs(ShutdownInitiator.Peer, Constants.ConnectionForced, "restart"));
        channel.Paused = false;
        Assert.Equal(OutboxPublishStatus.Published, (await publisher.PublishAsync(Message(3)).AsTask().WaitAsync(TimeSpan.FromSeconds(10))).Status);

        await publisher.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(0, proxy.Subscribed);
    }

    /// <summary>
    /// A send canceled while it waits for the channel's send lock throws for the caller, sends nothing and takes no sequence
    /// number. The lock is free again once the holder is done, and the next send is confirmed under the number after the held one.
    /// </summary>
    [Fact]
    public async Task CanceledLockWait_SendsNothing_AndTheNextSendIsConfirmedAsItsOwn()
    {
        using var connection = new FakeConnection(capacity: 100);
        await using var publisher = await RabbitMqOutboxPublisher.CreateAsync(connection.Proxy,
            new RabbitMqOutboxPublisherOptions { RoutingKey = "queue", ChannelCount = 1 });
        var channel = Assert.Single(connection.Channels);
        channel.Paused = true;
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        channel.HeldPublish = held;
        var first = publisher.PublishAsync(Message()).AsTask();
        channel.HeldPublish = null;
        Assert.Equal(1, channel.Published);

        using var deadline = new CancellationTokenSource();
        var canceled = publisher.PublishAsync(Message(1), deadline.Token).AsTask();
        Assert.False(canceled.IsCompleted);
        await deadline.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => canceled);
        Assert.Equal(1, channel.Published);

        // The first send leaves the lock before its confirm completes it.
        held.SetResult();
        await channel.AckAsync(1);
        Assert.Equal(OutboxPublishStatus.Published, (await first.WaitAsync(TimeSpan.FromSeconds(10))).Status);

        var third = publisher.PublishAsync(Message(2)).AsTask();
        Assert.Equal(2, channel.Published);
        Assert.False(third.IsCompleted);
        await channel.AckAsync(2);
        Assert.Equal(OutboxPublishStatus.Published, (await third.WaitAsync(TimeSpan.FromSeconds(10))).Status);
    }

    /// <summary>
    /// A channel that shuts down interrupts every send waiting on it, which the dispatcher republishes alone, and the next
    /// send goes out on a replacement.
    /// </summary>
    [Fact]
    public async Task ChannelShutdown_InterruptsTheSendsInFlight_AndTheNextGoesOutOnAReplacement()
    {
        using var connection = new FakeConnection(capacity: 100);
        await using var publisher = await RabbitMqOutboxPublisher.CreateAsync(connection.Proxy,
            new RabbitMqOutboxPublisherOptions { RoutingKey = "queue", ChannelCount = 1 });
        var channel = Assert.Single(connection.Channels);
        channel.Paused = true;
        var inFlight = Enumerable.Range(0, 5).Select(i => publisher.PublishAsync(Message((byte)i)).AsTask()).ToArray();
        Assert.Equal(5, channel.Published);

        await channel.ShutDownAsync(new ShutdownEventArgs(ShutdownInitiator.Peer, Constants.PreconditionFailed, "test"));

        var results = await Task.WhenAll(inFlight).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.All(results, result => Assert.Equal(OutboxPublishStatus.Interrupted, result.Status));
        Assert.Equal(OutboxPublishStatus.Published, (await publisher.PublishAsync(Message(9))).Status);
        Assert.Equal(2, connection.Channels.Count);
    }

    [Fact]
    public async Task ConfirmedPublish_DisposeFinishesBeforeTheCallerReadsTheResult()
    {
        using var connection = new FakeConnection(capacity: 10);
        var publisher = await RabbitMqOutboxPublisher.CreateAsync(connection.Proxy,
            new RabbitMqOutboxPublisherOptions { RoutingKey = "queue", ChannelCount = 1 });

        var publish = publisher.PublishAsync(Message());
        await publisher.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(OutboxPublishStatus.Published, (await publish).Status);
    }

    private static async Task UntilAsync(Func<bool> condition)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!condition()) await Task.Delay(5, deadline.Token);
    }

    /// <summary>
    /// More unconfirmed sends than the channel's ring has slots: the ring grows and every send is confirmed as its own, with
    /// a window smaller than the batch and one as large.
    /// </summary>
    [Theory]
    [InlineData(16)]
    [InlineData(3 * 64)]
    public async Task Batch_MoreInFlightThanTheRing_ConfirmsEveryMessageAsItsOwn(int maxInFlight)
    {
        const int count = 3 * 64;
        Assert.Equal(64, RabbitMqConfirmedChannel.InitialPendingSlots);
        using var connection = new FakeConnection(capacity: count, nack: tag => tag % 7 == 0);
        await using var publisher = await RabbitMqOutboxPublisher.CreateAsync(connection.Proxy,
            new RabbitMqOutboxPublisherOptions { RoutingKey = "queue", ChannelCount = 1 });
        var channel = Assert.Single(connection.Channels);
        channel.Paused = true;
        var messages = Enumerable.Range(0, count).Select(i => Message((byte)i)).ToArray();
        var results = new OutboxPublishResult[count];

        var batch = publisher.PublishBatchAsync(messages, results, maxInFlight).AsTask();
        await UntilAsync(() => channel.Published == maxInFlight);
        channel.Paused = false;
        await batch.WaitAsync(TimeSpan.FromSeconds(10));

        // One channel numbers the batch from 1 in message order.
        for (var i = 0; i < count; i++)
            Assert.Equal((i + 1) % 7 == 0 ? OutboxPublishStatus.Failed : OutboxPublishStatus.Published, results[i].Status);
    }

    /// <summary>
    /// A confirm for a number already settled lands on the ring slot that a later send now holds: the waiter's own number
    /// does not match, so it settles nothing, and the later send waits for its own confirm.
    /// </summary>
    [Fact]
    public async Task StaleConfirm_OnASlotALaterSendHolds_SettlesNothing()
    {
        using var connection = new FakeConnection(capacity: 100);
        await using var publisher = await RabbitMqOutboxPublisher.CreateAsync(connection.Proxy,
            new RabbitMqOutboxPublisherOptions { RoutingKey = "queue", ChannelCount = 1 });
        var channel = Assert.Single(connection.Channels);
        channel.Paused = true;
        var first = publisher.PublishAsync(Message()).AsTask();
        await channel.AckAsync(1);
        Assert.Equal(OutboxPublishStatus.Published, (await first.WaitAsync(TimeSpan.FromSeconds(10))).Status);

        // Numbers 2 to 65; 65 takes the slot that 1 had.
        var later = Enumerable.Range(0, RabbitMqConfirmedChannel.InitialPendingSlots)
            .Select(i => publisher.PublishAsync(Message((byte)i)).AsTask()).ToArray();
        await channel.AckAsync(1);
        await Task.Delay(100);
        Assert.All(later, publish => Assert.False(publish.IsCompleted));

        // The fake confirms from 1 again: the stale 1 once more, then each of the later sends.
        channel.Paused = false;
        Assert.All(await Task.WhenAll(later).WaitAsync(TimeSpan.FromSeconds(10)),
            result => Assert.Equal(OutboxPublishStatus.Published, result.Status));
    }

    /// <summary>
    /// A message republished alone waits for the sends in flight and holds back new ones until it is confirmed; the held-back
    /// send then goes out.
    /// </summary>
    [Fact]
    public async Task PublishAlone_WaitsForTheSendsInFlight_AndHoldsBackNewOnes()
    {
        using var connection = new FakeConnection(capacity: 100);
        await using var publisher = await RabbitMqOutboxPublisher.CreateAsync(connection.Proxy,
            new RabbitMqOutboxPublisherOptions { RoutingKey = "queue", ChannelCount = 2 });
        var channels = connection.Channels;
        foreach (var each in channels) each.Paused = true;
        long Published() => channels.Sum(each => each.Published);

        var inFlight = Enumerable.Range(0, 3).Select(i => publisher.PublishAsync(Message((byte)i)).AsTask()).ToArray();
        Assert.Equal(3, Published());
        var alone = publisher.PublishAloneAsync(Message(8)).AsTask();
        var held = publisher.PublishAsync(Message(9)).AsTask();
        await Task.Delay(100);
        Assert.False(alone.IsCompleted);
        Assert.False(held.IsCompleted);
        Assert.Equal(3, Published());

        foreach (var each in channels) each.Paused = false;
        Assert.All(await Task.WhenAll([.. inFlight, alone, held]).WaitAsync(TimeSpan.FromSeconds(10)),
            result => Assert.Equal(OutboxPublishStatus.Published, result.Status));
        Assert.Equal(5, Published());
    }

    /// <summary>
    /// Sends counted in and out without a lock, against isolations and then disposal from other threads: every isolation
    /// waits for the sends it raced with, disposal waits for every send it did not refuse, and no send goes out after it.
    /// </summary>
    [Fact]
    public async Task ConcurrentSends_AgainstIsolationAndDisposal_KeepBothHandshakes()
    {
        using var connection = new FakeConnection(capacity: 1_000);
        var publisher = await RabbitMqOutboxPublisher.CreateAsync(connection.Proxy,
            new RabbitMqOutboxPublisherOptions { RoutingKey = "queue", ChannelCount = 4 });
        using var stop = new CancellationTokenSource();
        var outcomes = new System.Collections.Concurrent.ConcurrentBag<OutboxPublishResult>();
        var senders = Enumerable.Range(0, 4).Select(_ => Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                var result = await publisher.PublishAsync(Message());
                outcomes.Add(result);
                if (result.Status != OutboxPublishStatus.Published) return;
            }
        })).ToArray();

        for (var i = 0; i < 50; i++)
            Assert.Equal(OutboxPublishStatus.Published, (await publisher.PublishAloneAsync(Message()).AsTask().WaitAsync(TimeSpan.FromSeconds(10))).Status);
        await publisher.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        var afterDispose = connection.Channels.Sum(each => each.Published);
        await stop.CancelAsync();
        await Task.WhenAll(senders).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(afterDispose, connection.Channels.Sum(each => each.Published));
        Assert.All(outcomes, result => Assert.True(result.Status == OutboxPublishStatus.Published
            || result is { Status: OutboxPublishStatus.Outage, Error: "The publisher is disposed." }, result.Status + ": " + result.Error));
        Assert.Equal(OutboxPublishStatus.Outage, (await publisher.PublishAsync(Message())).Status);
    }

    /// <summary>Hands out the same batch on every read, so the store itself allocates nothing.</summary>
    internal sealed class ReusableStore(int count, Func<int, OutboxStoredMessage>? make = null) : IOutboxStore, IOutboxReadBatch
    {
        private readonly OutboxStoredMessage[] _messages = Enumerable.Range(0, count).Select(i => make?.Invoke(i) ?? Message((byte)i)).ToArray();
        public IReadOnlyList<OutboxStoredMessage> Messages => _messages;
        public ValueTask<IOutboxReadBatch> ReadBatchAsync(int batchSize, OutboxReadLane lane = OutboxReadLane.Fresh, CancellationToken ct = default) => new(this);
        public ValueTask<OutboxSavedOutcomes> SaveAsync(ReadOnlyMemory<Guid> confirmed, ReadOnlyMemory<OutboxRetry> failures,
            CancellationToken ct = default) =>
            new(new OutboxSavedOutcomes(confirmed.Length, failures.Length, _messages.Length - confirmed.Length - failures.Length));
        public ValueTask DisposeAsync() => default;
        public ValueTask<IReadOnlyList<OutboxDeadLetter>> GetDeadLettersAsync(int limit, CancellationToken ct = default) => throw new NotSupportedException();
        public ValueTask<int> ReplayAsync(Guid id, CancellationToken ct = default) => throw new NotSupportedException();
        public ValueTask<OutboxBacklog> GetBacklogAsync(CancellationToken ct = default) => throw new NotSupportedException();
    }

    /// <summary>
    /// A connection that is always open and creates a <see cref="ConfirmingChannel"/> per channel asked for, or throws where
    /// <c>failChannels</c> says so. It counts its disposals.
    /// </summary>
    internal sealed class FakeConnection : IDisposable
    {
        private readonly List<ConfirmingChannel> _channels = [];

        internal FakeConnection(int capacity, Func<ulong, bool>? nack = null, bool failChannels = false)
        {
            Proxy = DispatchProxy.Create<IConnection, ConnectionProxy>();
            ((ConnectionProxy)(object)Proxy).CreateChannel = () =>
            {
                if (failChannels) throw new InvalidOperationException("The fake connection opens no channel.");
                var channel = new ConfirmingChannel(capacity, nack);
                lock (_channels) _channels.Add(channel);
                return channel;
            };
        }

        internal IConnection Proxy { get; }

        internal int Disposed => ((ConnectionProxy)(object)Proxy).Disposed;

        internal IReadOnlyList<ConfirmingChannel> Channels
        {
            get { lock (_channels) return _channels.ToArray(); }
        }

        public void Dispose()
        {
            foreach (var channel in Channels) channel.Dispose();
        }
    }

    public class ConnectionProxy : DispatchProxy
    {
        internal Func<IChannel> CreateChannel = null!;
        internal int Disposed;
        /// <summary>Runs when the connection is disposed, before the count goes up.</summary>
        internal Action? Disposing;
        /// <summary>What the connection reports as IsOpen; its channels are not affected.</summary>
        internal volatile bool Open = true;

        /// <summary>The event handlers subscribed now, by event name; a test raises them as the client would.</summary>
        internal readonly Dictionary<string, List<Delegate>> Handlers = [];

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            switch (method!.Name)
            {
                case nameof(IConnection.CreateChannelAsync): return Task.FromResult(CreateChannel());
                case "get_" + nameof(IConnection.IsOpen): return Open;
                case nameof(IAsyncDisposable.DisposeAsync): return Dispose();
            }
            if (!method.IsSpecialName) throw new NotSupportedException(method.Name);
            lock (Handlers)
            {
                if (method.Name.StartsWith("add_", StringComparison.Ordinal))
                {
                    var name = method.Name[4..];
                    if (!Handlers.TryGetValue(name, out var list)) Handlers[name] = list = [];
                    list.Add((Delegate)args![0]!);
                    return null;
                }
                if (method.Name.StartsWith("remove_", StringComparison.Ordinal))
                {
                    if (Handlers.TryGetValue(method.Name[7..], out var list)) list.Remove((Delegate)args![0]!);
                    return null;
                }
            }
            throw new NotSupportedException(method.Name);
        }

        internal int Subscribed
        {
            get { lock (Handlers) return Handlers.Values.Sum(each => each.Count); }
        }

        internal Task RaiseAsync<T>(string name, T args) where T : AsyncEventArgs
        {
            Delegate[] handlers;
            lock (Handlers) handlers = Handlers.TryGetValue(name, out var list) ? list.ToArray() : [];
            return Task.WhenAll(handlers.Select(each => ((AsyncEventHandler<T>)each)(this, args)));
        }

        private object Dispose()
        {
            Disposing?.Invoke();
            Interlocked.Increment(ref Disposed);
            return ValueTask.CompletedTask;
        }
    }

    /// <summary>
    /// Takes every send at once and settles it from a thread of its own, in sending order, one sequence number at a time:
    /// an ack, or a nack where <c>nack</c> says so. Its event arguments are made up front, so settling allocates nothing.
    /// </summary>
    internal sealed class ConfirmingChannel : IChannel
    {
        private readonly BasicAckEventArgs[] _acks;
        private readonly BasicNackEventArgs[] _nacks;
        private readonly Func<ulong, bool>? _nack;
        private readonly Thread _confirmer;
        private ulong _next = 1;
        private long _published;
        private volatile bool _stopped;
        private volatile bool _open = true;

        internal ConfirmingChannel(int capacity, Func<ulong, bool>? nack)
        {
            _nack = nack;
            _acks = new BasicAckEventArgs[capacity + 1];
            _nacks = new BasicNackEventArgs[capacity + 1];
            for (var tag = 1; tag <= capacity; tag++)
            {
                _acks[tag] = new BasicAckEventArgs((ulong)tag, multiple: false);
                _nacks[tag] = new BasicNackEventArgs((ulong)tag, multiple: false, requeue: false);
            }
            _confirmer = new Thread(Confirm) { IsBackground = true, Name = "fake confirms" };
            _confirmer.Start();
        }

        /// <summary>Holds the confirms back while set.</summary>
        internal volatile bool Paused;

        /// <summary>While set, a send is taken and counted, but its publish completes only when this does.</summary>
        internal volatile TaskCompletionSource? HeldPublish;

        /// <summary>While set, <see cref="DisposeAsync"/> throws after it has stopped the channel, as a timed-out close does.</summary>
        internal volatile bool FailDisposal;

        internal long Published => Volatile.Read(ref _published);

        /// <summary>Confirms <paramref name="tag"/> as the broker would, whatever the confirming thread does.</summary>
        internal Task AckAsync(ulong tag, bool multiple = false) => BasicAcksAsync!(this, new BasicAckEventArgs(tag, multiple));

        /// <summary>Nacks <paramref name="tag"/> as the broker would.</summary>
        internal Task NackAsync(ulong tag) => BasicNacksAsync!(this, new BasicNackEventArgs(tag, multiple: false, requeue: false));

        /// <summary>Returns the message with <paramref name="id"/> as unroutable, as the broker would before its ack.</summary>
        internal Task ReturnAsync(Guid id) => ReturnAsync(new BasicProperties { MessageId = id.ToString("D") });

        internal Task ReturnAsync(IReadOnlyBasicProperties properties) => BasicReturnAsync is { } handler
            ? handler(this, new BasicReturnEventArgs(312, "NO_ROUTE", "", "well", properties, ReadOnlyMemory<byte>.Empty))
            : Task.CompletedTask;

        internal async Task ShutDownAsync(ShutdownEventArgs reason)
        {
            _open = false;
            CloseReason = reason;
            if (ChannelShutdownAsync is { } handler) await handler(this, reason);
        }

        private void Confirm()
        {
            long settled = 0;
            var spin = new SpinWait();
            while (!_stopped)
            {
                if (Paused || settled == Volatile.Read(ref _published))
                {
                    spin.SpinOnce();
                    continue;
                }
                var tag = (ulong)++settled;
                // Past the arguments made up front, settling allocates; the tests stay below that.
                if (_nack?.Invoke(tag) == true)
                    BasicNacksAsync!(this, tag < (ulong)_nacks.Length ? _nacks[tag] : new BasicNackEventArgs(tag, multiple: false, requeue: false)).GetAwaiter().GetResult();
                else BasicAcksAsync!(this, tag < (ulong)_acks.Length ? _acks[tag] : new BasicAckEventArgs(tag, multiple: false)).GetAwaiter().GetResult();
                spin.Reset();
            }
        }

        public ValueTask<ulong> GetNextPublishSequenceNumberAsync(CancellationToken cancellationToken = default) => new(_next);

        public ValueTask BasicPublishAsync<TProperties>(CachedString exchange, CachedString routingKey, bool mandatory, TProperties basicProperties,
            ReadOnlyMemory<byte> body, CancellationToken cancellationToken = default) where TProperties : IReadOnlyBasicProperties, IAmqpHeader
        {
            if (!_open) throw new AlreadyClosedException(CloseReason!);
            _next++;
            Interlocked.Increment(ref _published);
            return HeldPublish is { } held ? new ValueTask(held.Task) : default;
        }

        // RabbitMQ.Client 7.3: the client reads the caller's memory and releases the owner once the body is written.
        public ValueTask BasicPublishAsync<TProperties>(CachedString exchange, CachedString routingKey, bool mandatory, TProperties basicProperties,
            ReadOnlyMemory<byte> body, IDisposable? bodyOwner, CancellationToken cancellationToken = default) where TProperties : IReadOnlyBasicProperties, IAmqpHeader
        {
            try { return BasicPublishAsync(exchange, routingKey, mandatory, basicProperties, body, cancellationToken); }
            finally { bodyOwner?.Dispose(); }
        }

        public bool IsOpen => _open;
        public bool IsClosed => !_open;
        public ShutdownEventArgs? CloseReason { get; private set; }
        public int ChannelNumber => 1;
        public TimeSpan ContinuationTimeout { get; set; }
        public string? CurrentQueue => null;
        public IAsyncBasicConsumer? DefaultConsumer { get; set; }

        public event AsyncEventHandler<BasicAckEventArgs>? BasicAcksAsync;
        public event AsyncEventHandler<BasicNackEventArgs>? BasicNacksAsync;
        public event AsyncEventHandler<BasicReturnEventArgs>? BasicReturnAsync;
        public event AsyncEventHandler<CallbackExceptionEventArgs>? CallbackExceptionAsync { add { } remove { } }
        public event AsyncEventHandler<ShutdownEventArgs>? ChannelShutdownAsync;
        public event AsyncEventHandler<FlowControlEventArgs>? FlowControlAsync { add { } remove { } }

        public Task CloseAsync(ushort replyCode, string replyText, bool abort, CancellationToken cancellationToken = default)
        {
            _open = false;
            return Task.CompletedTask;
        }

        public Task CloseAsync(ShutdownEventArgs reason, bool abort) => CloseAsync(reason.ReplyCode, reason.ReplyText, abort);
        public Task CloseAsync(ShutdownEventArgs reason, bool abort, CancellationToken cancellationToken) => CloseAsync(reason.ReplyCode, reason.ReplyText, abort, cancellationToken);

        public void Dispose()
        {
            _stopped = true;
            if (Thread.CurrentThread != _confirmer) _confirmer.Join();
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return FailDisposal ? ValueTask.FromException(new TimeoutException("The channel close timed out.")) : default;
        }

        public ValueTask BasicPublishAsync<TProperties>(string exchange, string routingKey, bool mandatory, TProperties basicProperties,
            ReadOnlyMemory<byte> body, IDisposable? bodyOwner, CancellationToken cancellationToken = default) where TProperties : IReadOnlyBasicProperties, IAmqpHeader =>
            throw new NotSupportedException();
        public ValueTask BasicPublishAsync<TProperties>(CachedString exchange, CachedString routingKey, bool mandatory, TProperties basicProperties,
            System.Buffers.ReadOnlySequence<byte> body, IDisposable? bodyOwner, CancellationToken cancellationToken = default) where TProperties : IReadOnlyBasicProperties, IAmqpHeader =>
            throw new NotSupportedException();
        public ValueTask BasicPublishAsync<TProperties>(string exchange, string routingKey, bool mandatory, TProperties basicProperties,
            System.Buffers.ReadOnlySequence<byte> body, IDisposable? bodyOwner, CancellationToken cancellationToken = default) where TProperties : IReadOnlyBasicProperties, IAmqpHeader =>
            throw new NotSupportedException();
        public ValueTask BasicPublishAsync<TProperties>(string exchange, string routingKey, bool mandatory, TProperties basicProperties,
            ReadOnlyMemory<byte> body, CancellationToken cancellationToken = default) where TProperties : IReadOnlyBasicProperties, IAmqpHeader =>
            throw new NotSupportedException();
        public ValueTask BasicAckAsync(ulong deliveryTag, bool multiple, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task BasicCancelAsync(string consumerTag, bool noWait = false, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<string> BasicConsumeAsync(string queue, bool autoAck, string consumerTag, bool noLocal, bool exclusive,
            IDictionary<string, object?>? arguments, IAsyncBasicConsumer consumer, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<BasicGetResult?> BasicGetAsync(string queue, bool autoAck, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public ValueTask BasicNackAsync(ulong deliveryTag, bool multiple, bool requeue, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task BasicQosAsync(uint prefetchSize, ushort prefetchCount, bool global, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public ValueTask BasicRejectAsync(ulong deliveryTag, bool requeue, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<uint> ConsumerCountAsync(string queue, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task ExchangeBindAsync(string destination, string source, string routingKey, IDictionary<string, object?>? arguments = null,
            bool noWait = false, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task ExchangeDeclareAsync(string exchange, string type, bool durable, bool autoDelete, IDictionary<string, object?>? arguments = null,
            bool passive = false, bool noWait = false, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task ExchangeDeclarePassiveAsync(string exchange, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task ExchangeDeleteAsync(string exchange, bool ifUnused = false, bool noWait = false, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task ExchangeUnbindAsync(string destination, string source, string routingKey, IDictionary<string, object?>? arguments = null,
            bool noWait = false, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<uint> MessageCountAsync(string queue, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task QueueBindAsync(string queue, string exchange, string routingKey, IDictionary<string, object?>? arguments = null,
            bool noWait = false, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<QueueDeclareOk> QueueDeclareAsync(string queue = "", bool durable = false, bool exclusive = true, bool autoDelete = true,
            IDictionary<string, object?>? arguments = null, bool passive = false, bool noWait = false, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<QueueDeclareOk> QueueDeclarePassiveAsync(string queue, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<uint> QueueDeleteAsync(string queue, bool ifUnused = false, bool ifEmpty = false, bool noWait = false,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<uint> QueuePurgeAsync(string queue, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task QueueUnbindAsync(string queue, string exchange, string routingKey, IDictionary<string, object?>? arguments = null,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task TxCommitAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task TxRollbackAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task TxSelectAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}

[CollectionDefinition("RabbitMQ publisher allocation", DisableParallelization = true)]
public sealed class RabbitMqPublisherAllocationCollection;
