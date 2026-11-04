using System.Diagnostics;
using System.Runtime.ExceptionServices;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Princz.Outbox.Outbox.BackgroundService;
using Princz.Outbox.Outbox.Options;
using Princz.Outbox.Outbox.Storage;
using Xunit;

namespace Princz.Outbox.Test.TestCases;

public sealed class OutboxDispatcherAllocationTests
{
    private static readonly AsyncLocal<object?> DispatchScope = new();

    [Theory]
    [InlineData(1, 4)]
    [InlineData(3, 1)]
    public async Task SuccessfulDispatch_StopsRenewalWithoutCancellationExceptions(int count, int parallelism)
    {
        var store = new MemoryStore(count);
        var published = new List<byte>();
        var publisher = new DelegatePublisher(async (message, _) =>
        {
            await Task.Yield();
            published.Add(message.Content.Span[0]);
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
        try { result = await Dispatcher(store, publisher, parallelism).DispatchAsync("worker"); }
        finally
        {
            AppDomain.CurrentDomain.FirstChanceException -= capture;
            DispatchScope.Value = null;
        }

        Assert.Equal(count, result.Acknowledged);
        Assert.Equal(Enumerable.Range(0, count).Select(i => (byte)i), published);
        Assert.Equal(0, cancellations);
        Assert.StartsWith("worker/", store.ClaimToken);
        Assert.Equal(store.ClaimToken, store.CompleteToken);
    }

    [Fact]
    public async Task PublishingFinishesDuringRenewal_CancelsAndAwaitsRenewalBeforeCompleting()
    {
        var publisherEntered = Signal();
        var releasePublisher = Signal();
        var renewalEntered = Signal();
        var renewalCancelled = Signal();
        var finishRenewal = Signal();
        var renewalFinished = false;
        var store = new MemoryStore(1)
        {
            Renew = async ct =>
            {
                // An aged acquisition can renew before publication starts.
                if (!publisherEntered.Task.IsCompleted) return 1;
                renewalEntered.TrySetResult();
                try { await Task.Delay(Timeout.InfiniteTimeSpan, ct); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    renewalCancelled.TrySetResult();
                    await finishRenewal.Task;
                    renewalFinished = true;
                    throw;
                }
                return 1;
            },
            BeforeComplete = () => Assert.True(renewalFinished)
        };
        var publisher = new DelegatePublisher(async (_, ct) =>
        {
            publisherEntered.TrySetResult();
            await releasePublisher.Task.WaitAsync(ct);
        });
        var dispatch = Dispatcher(store, publisher, lease: TimeSpan.FromMilliseconds(90)).DispatchAsync("worker").AsTask();
        try
        {
            await publisherEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await renewalEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            releasePublisher.TrySetResult();
            await renewalCancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(dispatch.IsCompleted);
            Assert.Null(store.CompleteToken);
            finishRenewal.TrySetResult();
            Assert.Equal(1, (await dispatch.WaitAsync(TimeSpan.FromSeconds(5))).Acknowledged);
        }
        finally
        {
            releasePublisher.TrySetResult();
            finishRenewal.TrySetResult();
            await dispatch.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task SequentialDispatch_KeepsIsolatedRetriesAndReleasesDeferredMessages()
    {
        var store = new MemoryStore(3);
        var normal = new List<byte>();
        var isolated = new List<byte>();
        var publisher = new DelegatePublisher((message, _) =>
        {
            var index = message.Content.Span[0];
            normal.Add(index);
            return index switch
            {
                0 => ValueTask.FromException(new OutboxPublishInterruptedException("shared channel closed")),
                1 => ValueTask.FromException(new OutboxPublishDeferredException(new OperationCanceledException())),
                _ => ValueTask.CompletedTask
            };
        }, (message, _) =>
        {
            isolated.Add(message.Content.Span[0]);
            return ValueTask.CompletedTask;
        });

        var result = await Dispatcher(store, publisher, parallelism: 1).DispatchAsync("worker");

        Assert.Equal(new byte[] { 0, 1, 2 }, normal);
        Assert.Equal(new byte[] { 0 }, isolated);
        Assert.Equal(2, result.Acknowledged);
        Assert.Equal(1, result.Released);
        Assert.Equal(0, result.Retried);
        Assert.False(result.PublisherUnavailable);
    }

    [Fact]
    public async Task CommittedDispatch_UsesProducerTokenWithoutPolling()
    {
        var options = Options.Create(new OutboxOptions());
        using var queue = new OutboxCommittedBatchQueue(options);
        queue.TryRead(out _, afterPolling: true);
        var store = new MemoryStore(1);
        using var reservation = queue.TryReserve(1, 1);
        Assert.NotNull(reservation);
        reservation.Enqueue(OutboxMessageBatch.CopyFrom(store.Messages), "producer-token", Stopwatch.GetTimestamp());
        var dispatcher = new OutboxDispatcher(store, new DelegatePublisher(static (_, _) => ValueTask.CompletedTask),
            options, NullLogger<OutboxDispatcher>.Instance, queue);

        Assert.Equal(1, (await dispatcher.DispatchAsync("worker")).Acknowledged);
        Assert.Equal(0, store.ClaimCalls);
        Assert.Equal("producer-token", store.CompleteToken);
    }

    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static OutboxDispatcher Dispatcher(IOutboxStore store, IOutboxPublisher publisher, int parallelism = 4, TimeSpan? lease = null) =>
        new(store, publisher, Options.Create(new OutboxOptions
        {
            OutboxProcessorMaxParalleism = parallelism,
            LeaseDuration = lease ?? TimeSpan.FromMinutes(5)
        }), NullLogger<OutboxDispatcher>.Instance);

    private sealed class DelegatePublisher(Func<OutboxLeasedMessage, CancellationToken, ValueTask> publish,
        Func<OutboxLeasedMessage, CancellationToken, ValueTask>? isolated = null) : IOutboxPublisher
    {
        public ValueTask PublishAsync(OutboxLeasedMessage message, CancellationToken ct = default) => publish(message, ct);
        public ValueTask PublishIsolatedAsync(OutboxLeasedMessage message, CancellationToken ct = default) => (isolated ?? publish)(message, ct);
    }

    private sealed class MemoryStore(int count) : IOutboxStore
    {
        internal OutboxLeasedMessage[] Messages { get; } = Enumerable.Range(0, count)
            .Select(i => new OutboxLeasedMessage(Guid.NewGuid(), 1, new byte[] { (byte)i }, 0)).ToArray();
        internal Func<CancellationToken, ValueTask<int>>? Renew { get; init; }
        internal Action? BeforeComplete { get; init; }
        internal int ClaimCalls { get; private set; }
        internal string? ClaimToken { get; private set; }
        internal string? CompleteToken { get; private set; }

        public ValueTask<OutboxMessageBatch> ClaimAsync(int batchSize, string claimToken, TimeSpan leaseDuration, CancellationToken ct = default)
        {
            ClaimCalls++;
            ClaimToken = claimToken;
            return ValueTask.FromResult(OutboxMessageBatch.CopyFrom(Messages));
        }

        public ValueTask<int> CompleteAsync(ReadOnlyMemory<Guid> messageIds, string claimToken, CancellationToken ct = default)
        {
            BeforeComplete?.Invoke();
            CompleteToken = claimToken;
            return ValueTask.FromResult(messageIds.Length);
        }

        public ValueTask<int> RenewAsync(string claimToken, TimeSpan leaseDuration, CancellationToken ct = default) =>
            Renew?.Invoke(ct) ?? ValueTask.FromResult(Messages.Length);
        public ValueTask<int> RetryAsync(ReadOnlyMemory<OutboxRetry> failures, string claimToken, TimeSpan[] retryIntervals, CancellationToken ct = default) => ValueTask.FromResult(failures.Length);
        public ValueTask<int> ReleaseAsync(ReadOnlyMemory<Guid> messageIds, string claimToken, CancellationToken ct = default) => ValueTask.FromResult(messageIds.Length);
        public ValueTask<IReadOnlyList<OutboxDeadLetter>> GetDeadLettersAsync(int limit, CancellationToken ct = default) => throw new NotSupportedException();
        public ValueTask<int> ReplayAsync(Guid id, CancellationToken ct = default) => throw new NotSupportedException();
    }
}
