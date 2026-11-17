using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Princz.Outbox.Test.TestUtils;
using Xunit;

namespace Princz.Outbox.Test.TestCases;

/// <summary>How the dispatcher uses a publisher's own batch path and reads its per-message results.</summary>
public sealed class OutboxDispatcherBatchPublisherTests
{
    [Fact]
    public async Task BatchPublisher_GetsTheWholeBatchInOneCall_WithTheParallelismAsItsLimit()
    {
        var store = new MemoryOutboxStore(5);
        var publisher = new BatchPublisher((messages, results, _, _) =>
        {
            results.Span[..messages.Count].Fill(OutboxPublishResult.Published);
            return default;
        });

        var result = await Dispatcher(store, publisher, parallelism: 3).DispatchAsync();

        Assert.Equal(5, result.Acknowledged);
        Assert.Equal((1, 0, 0), (publisher.BatchCalls, publisher.SingleCalls, publisher.AloneCalls));
        Assert.Equal((5, 3), (publisher.LastCount, publisher.LastLimit));
    }

    [Fact]
    public async Task WithoutBatchPublish_ABatchPublisherGetsOneCallPerMessage()
    {
        var store = new MemoryOutboxStore(5);
        var publisher = new BatchPublisher((_, _, _, _) => throw new InvalidOperationException("The batch path must not be used."));
        // The options as a host gets them: BatchPublish is off unless it is set.
        var dispatcher = new OutboxDispatcher(store, publisher, Options.Create(new OutboxOptions { PublishParallelism = 3 }),
            NullLogger<OutboxDispatcher>.Instance);

        var result = await dispatcher.DispatchAsync();

        Assert.Equal(5, result.Acknowledged);
        Assert.Equal((0, 5), (publisher.BatchCalls, publisher.SingleCalls));
    }

    [Theory]
    [InlineData(1, 4)]
    [InlineData(3, 1)]
    public async Task OneMessageOrParallelismOne_UsesTheSingleCalls(int count, int parallelism)
    {
        var store = new MemoryOutboxStore(count);
        var publisher = new BatchPublisher((_, _, _, _) => throw new InvalidOperationException("The batch path must not be used."));

        var result = await Dispatcher(store, publisher, parallelism).DispatchAsync();

        Assert.Equal(count, result.Acknowledged);
        Assert.Equal((0, count), (publisher.BatchCalls, publisher.SingleCalls));
    }

    [Fact]
    public async Task Results_AreClassifiedLikeSinglePublishes()
    {
        var store = new MemoryOutboxStore(5);
        var publisher = new BatchPublisher((_, results, _, _) =>
        {
            var written = results.Span;
            written[0] = OutboxPublishResult.Published;
            written[1] = OutboxPublishResult.Failed("failed once");
            written[2] = OutboxPublishResult.Rejected("never accepted");
            // Index 3 is left as the dispatcher set it: never sent.
            written[4] = OutboxPublishResult.Interrupted("the channel closed");
            return default;
        });

        var result = await Dispatcher(store, publisher, parallelism: 4).DispatchAsync();

        // The interrupted message is republished alone and succeeds; the unsent one is released without a retry.
        Assert.Equal(new OutboxDispatchResult(Acquired: 5, Acknowledged: 2, Retried: 2, Released: 1), result);
        Assert.Equal(1, publisher.AloneCalls);
        var batch = Assert.Single(store.Batches);
        Assert.Equal(new[] { store.Messages[0].Id, store.Messages[4].Id }.Order(), batch.Confirmed!.Order());
        var retried = Assert.Single(batch.Failures!, f => f.Id == store.Messages[1].Id);
        Assert.Equal("failed once", retried.Error);
        Assert.NotNull(retried.RetryAfter);
        var deadLettered = Assert.Single(batch.Failures!, f => f.Id == store.Messages[2].Id);
        Assert.Equal("never accepted", deadLettered.Error);
        Assert.Null(deadLettered.RetryAfter);
    }

    /// <summary>
    /// A list that copies its ids gets them read in one call and compacted in place; any other list is read row by row.
    /// Both confirm the same ids, in batch order.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Confirmed_AreThePublishedIdsInOrder_WhetherOrNotTheListCopiesItsIds(bool copiesIds)
    {
        var store = new MemoryOutboxStore(6);
        var publisher = new BatchPublisher((_, results, _, _) =>
        {
            var written = results.Span;
            for (var i = 0; i < 6; i++) written[i] = i % 3 == 1 ? OutboxPublishResult.Failed("no") : OutboxPublishResult.Published;
            return default;
        });

        var result = await Dispatcher(copiesIds ? store : new PlainListStore(store), publisher, parallelism: 4).DispatchAsync();

        Assert.Equal(new OutboxDispatchResult(Acquired: 6, Acknowledged: 4, Retried: 2), result);
        var batch = Assert.Single(store.Batches);
        Assert.Equal(new[] { 0, 2, 3, 5 }.Select(i => store.Messages[i].Id), batch.Confirmed);
        Assert.Equal(new[] { 1, 4 }.Select(i => store.Messages[i].Id), batch.Failures!.Select(f => f.Id));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Unavailable_IsAnOutageWithoutASuccess_AndIsChargedBesideOne(bool oneSucceeds)
    {
        var store = new MemoryOutboxStore(3);
        var publisher = new BatchPublisher((messages, results, _, _) =>
        {
            results.Span[..messages.Count].Fill(OutboxPublishResult.Unavailable("no confirm"));
            if (oneSucceeds) results.Span[0] = OutboxPublishResult.Published;
            return default;
        });

        var result = await Dispatcher(store, publisher, parallelism: 4).DispatchAsync();

        Assert.Equal(oneSucceeds
            ? new OutboxDispatchResult(Acquired: 3, Acknowledged: 1, Retried: 2)
            : new OutboxDispatchResult(Acquired: 3, Acknowledged: 0, Retried: 0, Released: 3, PublisherUnavailable: true), result);
    }

    [Fact]
    public async Task Deadline_KeepsTheResultsWrittenBeforeIt_AndReleasesTheRest()
    {
        var store = new MemoryOutboxStore(3);
        var publisher = new BatchPublisher(async (_, results, _, ct) =>
        {
            results.Span[0] = OutboxPublishResult.Published;
            await Task.Delay(Timeout.Infinite, ct);
        });

        var result = await Dispatcher(store, publisher, parallelism: 4, timeout: TimeSpan.FromMilliseconds(200)).DispatchAsync();

        Assert.Equal(new OutboxDispatchResult(Acquired: 3, Acknowledged: 1, Retried: 0, Released: 2), result);
    }

    [Fact]
    public async Task HostStop_SavesWhatWasConfirmed_AndChargesNoSendItCutShort()
    {
        using var stopping = new CancellationTokenSource();
        var store = new MemoryOutboxStore(3);
        var publisher = new BatchPublisher((_, results, _, _) =>
        {
            stopping.Cancel();
            results.Span[0] = OutboxPublishResult.Published;
            results.Span[1] = OutboxPublishResult.Unavailable("The wait for the confirmation was canceled.");
            return default;
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => Dispatcher(store, publisher, parallelism: 4).DispatchAsync(stopping.Token).AsTask());

        var batch = Assert.Single(store.Batches);
        Assert.Equal(store.Messages[0].Id, Assert.Single(batch.Confirmed!));
        Assert.Empty(batch.Failures!);
        Assert.True(batch.Disposed);
    }

    [Fact]
    public async Task ExceptionFromTheBatchPath_FailsTheDispatch_AndSavesNothing()
    {
        var store = new MemoryOutboxStore(3);
        var publisher = new BatchPublisher((_, results, _, _) =>
        {
            results.Span[0] = OutboxPublishResult.Published;
            throw new InvalidOperationException("A bug in the publisher.");
        });

        await Assert.ThrowsAsync<InvalidOperationException>(() => Dispatcher(store, publisher, parallelism: 4).DispatchAsync().AsTask());

        var batch = Assert.Single(store.Batches);
        Assert.Equal(0, batch.SaveCalls);
        Assert.True(batch.Disposed);
    }

    private static OutboxDispatcher Dispatcher(IOutboxStore store, IOutboxPublisher publisher, int parallelism, TimeSpan? timeout = null) =>
        new(store, publisher, Options.Create(new OutboxOptions
        {
            PublishParallelism = parallelism, PublishBatchTimeout = timeout ?? TimeSpan.FromSeconds(30), BatchPublish = true,
        }), NullLogger<OutboxDispatcher>.Instance);

    /// <summary>Hands the dispatcher each batch's messages as a plain array, which has no id copy of its own.</summary>
    private sealed class PlainListStore(IOutboxStore inner) : IOutboxStore
    {
        public async ValueTask<IOutboxReadBatch> ReadBatchAsync(int batchSize, OutboxReadLane lane = OutboxReadLane.Fresh, CancellationToken ct = default) =>
            new Batch(await inner.ReadBatchAsync(batchSize, lane, ct));

        public ValueTask<IReadOnlyList<OutboxDeadLetter>> GetDeadLettersAsync(int limit, CancellationToken ct = default) => throw new NotSupportedException();
        public ValueTask<int> ReplayAsync(Guid id, CancellationToken ct = default) => throw new NotSupportedException();
        public ValueTask<OutboxBacklog> GetBacklogAsync(CancellationToken ct = default) => throw new NotSupportedException();

        private sealed class Batch(IOutboxReadBatch inner) : IOutboxReadBatch
        {
            public IReadOnlyList<OutboxStoredMessage> Messages { get; } = [.. inner.Messages];
            public ValueTask<OutboxSavedOutcomes> SaveAsync(ReadOnlyMemory<Guid> confirmed, ReadOnlyMemory<OutboxRetry> failures,
                CancellationToken ct = default) => inner.SaveAsync(confirmed, failures, ct);
            public ValueTask DisposeAsync() => inner.DisposeAsync();
        }
    }

    private sealed class BatchPublisher(
        Func<IReadOnlyList<OutboxStoredMessage>, Memory<OutboxPublishResult>, int, CancellationToken, ValueTask> publishBatch) : IOutboxBatchPublisher
    {
        public int BatchCalls, SingleCalls, AloneCalls, LastCount, LastLimit;

        public ValueTask<OutboxPublishResult> PublishAsync(OutboxStoredMessage message, CancellationToken ct = default)
        {
            SingleCalls++;
            return new(OutboxPublishResult.Published);
        }

        public ValueTask<OutboxPublishResult> PublishAloneAsync(OutboxStoredMessage message, CancellationToken ct = default)
        {
            AloneCalls++;
            return new(OutboxPublishResult.Published);
        }

        public ValueTask PublishBatchAsync(IReadOnlyList<OutboxStoredMessage> messages, Memory<OutboxPublishResult> results, int maxInFlight,
            CancellationToken ct = default)
        {
            BatchCalls++;
            (LastCount, LastLimit) = (messages.Count, maxInFlight);
            return publishBatch(messages, results, maxInFlight, ct);
        }
    }
}
