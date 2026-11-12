using Princz.Outbox.Serialization;
using System.Runtime.ExceptionServices;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Princz.Outbox.Outbox.BackgroundService;
using Princz.Outbox.Outbox.Options;
using Princz.Outbox.Outbox.Storage;
using Princz.Outbox.Test.TestUtils;
using Xunit;

namespace Princz.Outbox.Test.TestCases;

public sealed class OutboxDispatcherAllocationTests
{
    private static readonly AsyncLocal<object?> DispatchScope = new();

    [Theory]
    [InlineData(1, 4)]
    [InlineData(3, 1)]
    public async Task SuccessfulDispatch_ThrowsNoCancellationExceptions(int count, int parallelism)
    {
        var store = new MemoryStore(count);
        var published = new List<byte>();
        var publisher = new DelegatePublisher(async (message, _) =>
        {
            await Task.Yield();
            published.Add(message.Content.Span[0]);
            return OutboxPublishResult.Published;
        });
        var cancellations = 0;
        var operation = new object();
        DispatchScope.Value = operation;
        EventHandler<FirstChanceExceptionEventArgs> capture = (_, args) =>
        {
            if (ReferenceEquals(DispatchScope.Value, operation) && args.Exception is OperationCanceledException)
                Interlocked.Increment(ref cancellations);
        };
        OutboxDispatchResult result;
        AppDomain.CurrentDomain.FirstChanceException += capture;
        try { result = await Dispatcher(store, publisher, parallelism).DispatchAsync(); }
        finally
        {
            AppDomain.CurrentDomain.FirstChanceException -= capture;
            DispatchScope.Value = null;
        }

        Assert.Equal(count, result.Acknowledged);
        Assert.Equal(Enumerable.Range(0, count).Select(i => (byte)i), published);
        Assert.Equal(0, cancellations);
        var batch = Assert.Single(store.Batches);
        Assert.Equal(store.Messages.Select(m => m.Id).Order(), batch.Confirmed!.Order());
        Assert.True(batch.Disposed);
    }

    [Fact]
    public async Task PayloadOwner_OutlivesEveryPublisher_AndIsDisposedOnlyAfterTheSave()
    {
        var entered = Signal();
        var release = Signal();
        var store = new MemoryStore(1);
        var publisher = new DelegatePublisher(async (message, ct) =>
        {
            entered.TrySetResult();
            await release.Task.WaitAsync(ct);
            // The payload is pooled memory owned by the batch, so it must still be intact here.
            Assert.Equal(0, message.Content.Span[0]);
            return OutboxPublishResult.Published;
        });
        var dispatch = Dispatcher(store, publisher).DispatchAsync().AsTask();
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var batch = Assert.Single(store.Batches);
            Assert.Equal(0, batch.SaveCalls);
            Assert.False(batch.Disposed);
        }
        finally { release.TrySetResult(); }
        Assert.Equal(1, (await dispatch.WaitAsync(TimeSpan.FromSeconds(5))).Acknowledged);
        var saved = Assert.Single(store.Batches);
        Assert.Equal(1, saved.SaveCalls);
        Assert.True(saved.Disposed);
    }

    [Fact]
    public async Task SequentialDispatch_KeepsIsolatedRetries()
    {
        var store = new MemoryStore(3);
        var attempts = new List<byte>();
        var publisher = new DelegatePublisher((message, _) =>
        {
            var index = message.Content.Span[0];
            attempts.Add(index);
            // Only the first attempt, which shared the channel with its siblings, is interrupted.
            return index == 0 && attempts.Count(a => a == 0) == 1
                ? new ValueTask<OutboxPublishResult>(OutboxPublishResult.Interrupted("shared channel closed"))
                : new(OutboxPublishResult.Published);
        });

        var result = await Dispatcher(store, publisher, parallelism: 1).DispatchAsync();

        // The interrupted message is republished alone after its siblings.
        Assert.Equal(new byte[] { 0, 1, 2, 0 }, attempts);
        Assert.Equal(3, result.Acknowledged);
        Assert.Equal(0, result.Released);
        Assert.Equal(0, result.Retried);
        Assert.False(result.PublisherUnavailable);
    }

    /// <summary>
    /// With an allocation-free store and publisher, a warm sequential dispatch allocates nothing: outcome arrays, state
    /// machines and the time-limit source are reused, with or without a host token to stop on.
    /// Everything runs synchronously on this thread.
    /// </summary>
    // The absolute bound holds for optimized code only; Debug builds allocate more in the async state machines.
#if DEBUG
    [Theory(Skip = "Allocation bound is measured on Release builds only.")]
#else
    [Theory]
#endif
    [InlineData(false)]
    [InlineData(true)]
    public async Task WarmSequentialDispatch_AllocatesNothing(bool withHostToken)
    {
        using var host = new CancellationTokenSource();
        var ct = withHostToken ? host.Token : CancellationToken.None;
        var store = new ReusableStore(100);
        var dispatcher = Dispatcher(store, new CompletedPublisher(), parallelism: 1);
        for (var i = 0; i < 50; i++) await dispatcher.DispatchAsync(ct);

        // Asserting inside the window would measure xUnit's comparers, so only sums are taken there.
        var synchronous = 0;
        var acknowledged = 0;
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 200; i++)
        {
            var pending = dispatcher.DispatchAsync(ct);
            if (pending.IsCompletedSuccessfully) synchronous++;
            acknowledged += pending.Result.Acknowledged;
        }
        var perBatch = (GC.GetAllocatedBytesForCurrentThread() - before) / 200.0;

        Assert.Equal(200, synchronous);
        Assert.Equal(200 * 100, acknowledged);
        // The smallest object is 24 B, so this allows none per batch. Fresh time-limit sources measured 448 B.
        Assert.True(perBatch < 24, $"A warm dispatch of 100 messages allocated {perBatch:F1} bytes.");
    }

    [Fact]
    public async Task StoppingBeforeIsolation_SavesConfirmedMessagesAndReleasesInterruptedMessages()
    {
        using var stopping = new CancellationTokenSource();
        var store = new MemoryStore(2);
        var interrupted = 0;
        var publisher = new DelegatePublisher((message, _) =>
        {
            if (message.Content.Span[0] == 0)
            {
                if (++interrupted > 1) throw new InvalidOperationException("An isolated publish started during shutdown.");
                return new ValueTask<OutboxPublishResult>(OutboxPublishResult.Interrupted("shared channel closed"));
            }

            stopping.Cancel();
            return new(OutboxPublishResult.Published);
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => Dispatcher(store, publisher, parallelism: 1).DispatchAsync(stopping.Token).AsTask());

        var batch = Assert.Single(store.Batches);
        Assert.Equal(store.Messages[1].Id, Assert.Single(batch.Confirmed!));
        Assert.Empty(batch.Failures!);
        Assert.True(batch.Disposed);
    }

    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static OutboxDispatcher Dispatcher(IOutboxStore store, IOutboxPublisher publisher, int parallelism = 4) =>
        new(store, publisher, Options.Create(new OutboxOptions { PublishParallelism = parallelism }), NullLogger<OutboxDispatcher>.Instance);

    private sealed class DelegatePublisher(Func<OutboxStoredMessage, CancellationToken, ValueTask<OutboxPublishResult>> publish) : IOutboxPublisher
    {
        public ValueTask<OutboxPublishResult> PublishAsync(OutboxStoredMessage message, CancellationToken ct = default) => publish(message, ct);
    }

    private sealed class CompletedPublisher : IOutboxPublisher
    {
        public ValueTask<OutboxPublishResult> PublishAsync(OutboxStoredMessage message, CancellationToken ct = default) => new(OutboxPublishResult.Published);
    }

    /// <summary>Hands out the same batch on every read, so the store itself allocates nothing.</summary>
    private sealed class ReusableStore(int count) : IOutboxStore, IOutboxReadBatch
    {
        private readonly OutboxStoredMessage[] _messages = Enumerable.Range(0, count)
            .Select(i => new OutboxStoredMessage(Guid.NewGuid(), 1, new byte[] { (byte)i }, 0, OutboxContentFormat.Raw, OutboxContentEncoding.None)).ToArray();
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

    private sealed class MemoryStore(int count) : IOutboxStore
    {
        internal OutboxStoredMessage[] Messages { get; } = Enumerable.Range(0, count)
            .Select(i => new OutboxStoredMessage(Guid.NewGuid(), 1, new byte[] { (byte)i }, 0, OutboxContentFormat.Raw, OutboxContentEncoding.None)).ToArray();
        internal List<FakeOutboxReadBatch> Batches { get; } = [];

        public ValueTask<IOutboxReadBatch> ReadBatchAsync(int batchSize, OutboxReadLane lane = OutboxReadLane.Fresh, CancellationToken ct = default)
        {
            var batch = new FakeOutboxReadBatch(Messages);
            Batches.Add(batch);
            return ValueTask.FromResult<IOutboxReadBatch>(batch);
        }

        public ValueTask<IReadOnlyList<OutboxDeadLetter>> GetDeadLettersAsync(int limit, CancellationToken ct = default) => throw new NotSupportedException();
        public ValueTask<int> ReplayAsync(Guid id, CancellationToken ct = default) => throw new NotSupportedException();
        public ValueTask<OutboxBacklog> GetBacklogAsync(CancellationToken ct = default) => throw new NotSupportedException();
    }
}
