using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Princz.Outbox.Test.TestUtils;
using Xunit;

namespace Princz.Outbox.Test.TestCases;

/// <summary>
/// The dispatcher reuses its time-limit sources from batch to batch. These tests hold what the reuse must not change:
/// what ended one batch's phase never reaches the tokens of a later batch.
/// </summary>
public sealed class OutboxDispatcherDeadlineTests
{
    [Fact]
    public async Task AfterAPublishDeadline_TheNextBatchGetsLiveTokens()
    {
        var store = new RecordingStore();
        var publisher = new RecordingPublisher { Hang = true };
        var dispatcher = Dispatcher(store, publisher, publishTimeout: TimeSpan.FromMilliseconds(100));

        var timedOut = await dispatcher.DispatchAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        publisher.Hang = false;
        var next = await dispatcher.DispatchAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));

        // Nothing was confirmed in the first batch, so it was an outage and its message was released.
        Assert.True(timedOut.PublisherUnavailable);
        Assert.Equal(1, next.Acknowledged);
        Assert.True(publisher.Tokens[0].IsCancellationRequested);
        Assert.Equal([false, false], publisher.CanceledOnEntry);
        Assert.Equal([false, false], store.ReadCanceledOnEntry);
        Assert.Equal([false, false], store.SaveCanceledOnEntry);
    }

    [Fact]
    public async Task AHostStopAfterABatch_DoesNotReachTheNextBatch()
    {
        using var firstHost = new CancellationTokenSource();
        using var secondHost = new CancellationTokenSource();
        var store = new RecordingStore();
        var publisher = new RecordingPublisher();
        var dispatcher = Dispatcher(store, publisher);

        var first = await dispatcher.DispatchAsync(firstHost.Token);
        firstHost.Cancel();
        var second = await dispatcher.DispatchAsync(secondHost.Token);

        Assert.Equal(1, first.Acknowledged);
        Assert.Equal(1, second.Acknowledged);
        Assert.Equal([false, false], publisher.CanceledOnEntry);
        Assert.Equal([false, false], store.ReadCanceledOnEntry);
        Assert.Equal([false, false], store.SaveCanceledOnEntry);
        Assert.False(publisher.Tokens[1].IsCancellationRequested);
    }

    [Fact]
    public async Task AHostStopDuringPublish_CancelsThePublishToken_ButNotTheSaveToken()
    {
        using var host = new CancellationTokenSource();
        var store = new RecordingStore();
        var publisher = new RecordingPublisher { OnPublish = host.Cancel };
        var dispatcher = Dispatcher(store, publisher);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => dispatcher.DispatchAsync(host.Token).AsTask());

        Assert.True(publisher.Tokens[0].IsCancellationRequested);
        // The outcomes are saved after a host stop, within a grace period.
        Assert.Equal([false], store.SaveCanceledOnEntry);
        Assert.Equal(1, Assert.Single(store.Batches).SaveCalls);
    }

    [Fact]
    public async Task ASaveCanceledWithoutAHostStop_IsATimeout()
    {
        var store = new RecordingStore { OnSave = static _ => throw new OperationCanceledException() };

        var error = await Assert.ThrowsAsync<TimeoutException>(() => Dispatcher(store, new RecordingPublisher()).DispatchAsync().AsTask());

        Assert.IsType<OperationCanceledException>(error.InnerException, exactMatch: false);
        Assert.True(Assert.Single(store.Batches).Disposed);
    }

    [Fact]
    public async Task ASaveCanceledAfterAHostStop_StaysACancellation()
    {
        using var host = new CancellationTokenSource();
        var store = new RecordingStore { OnSave = static _ => throw new OperationCanceledException() };
        var dispatcher = Dispatcher(store, new RecordingPublisher { OnPublish = host.Cancel });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => dispatcher.DispatchAsync(host.Token).AsTask());
    }

    private static OutboxDispatcher Dispatcher(IOutboxStore store, IOutboxPublisher publisher, TimeSpan? publishTimeout = null) =>
        new(store, publisher, Options.Create(new OutboxOptions
        {
            PublishParallelism = 1, PublishBatchTimeout = publishTimeout ?? TimeSpan.FromSeconds(30)
        }), NullLogger<OutboxDispatcher>.Instance);

    private sealed class RecordingPublisher : IOutboxPublisher
    {
        internal bool Hang { get; set; }
        internal Action? OnPublish { get; init; }
        internal List<CancellationToken> Tokens { get; } = [];
        internal List<bool> CanceledOnEntry { get; } = [];

        public async ValueTask<OutboxPublishResult> PublishAsync(OutboxStoredMessage message, CancellationToken ct = default)
        {
            Tokens.Add(ct);
            CanceledOnEntry.Add(ct.IsCancellationRequested);
            OnPublish?.Invoke();
            if (Hang) await Task.Delay(Timeout.Infinite, ct);
            return OutboxPublishResult.Published;
        }
    }

    /// <summary>Hands out one message per read and records whether each token it was given had already fired.</summary>
    private sealed class RecordingStore : IOutboxStore
    {
        internal List<bool> ReadCanceledOnEntry { get; } = [];
        internal List<bool> SaveCanceledOnEntry { get; } = [];
        internal List<FakeOutboxReadBatch> Batches { get; } = [];
        internal Func<CancellationToken, ValueTask>? OnSave { get; init; }

        public ValueTask<IOutboxReadBatch> ReadBatchAsync(int batchSize, OutboxReadLane lane = OutboxReadLane.Fresh, CancellationToken ct = default)
        {
            ReadCanceledOnEntry.Add(ct.IsCancellationRequested);
            var message = new OutboxStoredMessage(Guid.NewGuid(), 1, new byte[] { 1 }, 0, OutboxContentFormat.Raw, OutboxContentEncoding.None);
            var batch = new FakeOutboxReadBatch([message], (_, saveToken) =>
            {
                SaveCanceledOnEntry.Add(saveToken.IsCancellationRequested);
                return OnSave?.Invoke(saveToken) ?? ValueTask.CompletedTask;
            });
            Batches.Add(batch);
            return ValueTask.FromResult<IOutboxReadBatch>(batch);
        }

        public ValueTask<IReadOnlyList<OutboxDeadLetter>> GetDeadLettersAsync(int limit, CancellationToken ct = default) => throw new NotSupportedException();
        public ValueTask<int> ReplayAsync(Guid id, CancellationToken ct = default) => throw new NotSupportedException();
        public ValueTask<OutboxBacklog> GetBacklogAsync(CancellationToken ct = default) => throw new NotSupportedException();
    }
}
