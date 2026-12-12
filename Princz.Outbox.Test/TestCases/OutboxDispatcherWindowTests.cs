using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Princz.Outbox.Test.TestUtils;
using Xunit;

namespace Princz.Outbox.Test.TestCases;

/// <summary>The dispatcher's own in-flight window, which publishers without a batch path go through.</summary>
public sealed class OutboxDispatcherWindowTests
{
    [Fact]
    public async Task Window_KeepsAtMostPublishParallelismUnfinished_AndPublishesEveryMessage()
    {
        var store = new MemoryOutboxStore(60);
        int inFlight = 0, most = 0;
        var publisher = new DelegatePublisher(async (_, ct) =>
        {
            var now = Interlocked.Increment(ref inFlight);
            for (var seen = Volatile.Read(ref most); now > seen; seen = Volatile.Read(ref most))
                if (Interlocked.CompareExchange(ref most, now, seen) == seen) break;
            await Task.Delay(5, ct);
            Interlocked.Decrement(ref inFlight);
            return OutboxPublishResult.Published;
        });

        var result = await Dispatcher(store, publisher, parallelism: 4).DispatchAsync();

        Assert.Equal(60, result.Acknowledged);
        // The first four start back to back before any of them finishes, and a fifth never joins them.
        Assert.Equal(4, most);
        Assert.Equal(store.Messages.Select(m => m.Id).Order(), Assert.Single(store.Batches).Confirmed!.Order());
    }

    [Fact]
    public async Task SlowMessage_HoldsBackOnlyItself()
    {
        var store = new MemoryOutboxStore(20);
        var release = Signal();
        var othersDone = Signal();
        var done = 0;
        var publisher = new DelegatePublisher(async (message, ct) =>
        {
            if (message.Content.Span[0] == 0)
            {
                await release.Task.WaitAsync(ct);
            }
            else
            {
                await Task.Yield();
                if (Interlocked.Increment(ref done) == 19) othersDone.TrySetResult();
            }
            return OutboxPublishResult.Published;
        });

        var dispatch = Dispatcher(store, publisher, parallelism: 2).DispatchAsync().AsTask();
        try
        {
            // With the first message still unfinished, the other nineteen pass through the second place of the window.
            await othersDone.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.False(dispatch.IsCompleted);
        }
        finally { release.TrySetResult(); }
        Assert.Equal(20, (await dispatch.WaitAsync(TimeSpan.FromSeconds(10))).Acknowledged);
    }

    [Fact]
    public async Task FaultedPublishTask_WaitsForThePublishesInFlight_BeforeItsErrorLeaves()
    {
        var store = new MemoryOutboxStore(3);
        var release = Signal();
        var entered = 0;
        var bothEntered = Signal();
        var publisher = new DelegatePublisher(async (message, ct) =>
        {
            // The last message fails. Reporting that failure throws in the logger, which faults its publish task.
            if (message.Content.Span[0] == 2) return OutboxPublishResult.Failed("broken");
            if (Interlocked.Increment(ref entered) == 2) bothEntered.TrySetResult();
            await release.Task.WaitAsync(ct);
            // The batch still owns the payload here, although the dispatch has already failed.
            Assert.InRange(message.Content.Span[0], 0, 1);
            return OutboxPublishResult.Published;
        });

        var dispatch = Dispatcher(store, publisher, parallelism: 3, new ThrowingLogger()).DispatchAsync().AsTask();
        try
        {
            await bothEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await Task.Delay(200);
            Assert.False(dispatch.IsCompleted);
            Assert.False(Assert.Single(store.Batches).Disposed);
        }
        finally { release.TrySetResult(); }

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => dispatch.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal("The logger failed.", error.Message);
        var batch = Assert.Single(store.Batches);
        Assert.Equal(0, batch.SaveCalls);
        Assert.True(batch.Disposed);
    }

    [Fact]
    public async Task PublishThatRejectsTheCallback_WaitsForThePublishesInFlight_BeforeItsErrorLeaves()
    {
        var store = new MemoryOutboxStore(3);
        var release = Signal();
        var entered = 0;
        var bothEntered = Signal();
        var publisher = new DelegatePublisher(async (message, ct) =>
        {
            if (Interlocked.Increment(ref entered) == 2) bothEntered.TrySetResult();
            await release.Task.WaitAsync(ct);
            Assert.InRange(message.Content.Span[0], 0, 1);
            return OutboxPublishResult.Published;
        });
        // The broken ValueTask goes to the window directly, not through the async lambda's own task.
        var direct = new DirectPublisher(publisher);

        var dispatch = Dispatcher(store, direct, parallelism: 3).DispatchAsync().AsTask();
        try
        {
            await bothEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await Task.Delay(200);
            Assert.False(dispatch.IsCompleted);
            Assert.False(Assert.Single(store.Batches).Disposed);
        }
        finally { release.TrySetResult(); }

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => dispatch.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal("The source rejects callbacks.", error.Message);
        var batch = Assert.Single(store.Batches);
        Assert.Equal(0, batch.SaveCalls);
        Assert.True(batch.Disposed);
    }

    /// <summary>
    /// Publishes finish on thread-pool threads, as broker confirmations do, while the dispatch loop takes finished ones out.
    /// A publish may be taken only once its own completion callback has run: taken on IsCompleted alone, its pooled state
    /// went back to the pool while the completing thread still used it, which threw there and ended the process.
    /// </summary>
    // ponytail: a race, so the test is a number of tries. The window that polled IsCompleted failed within a few thousand.
    [Fact]
    public async Task PublishesFinishingOnOtherThreads_AreTakenOnlyAfterTheirCallbackRan()
    {
        var store = new ReusableStore(100);
        var publisher = new DelegatePublisher(static async (_, _) =>
        {
            // The thread pool, whatever context the test runs in.
            await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
            return OutboxPublishResult.Published;
        });
        var dispatcher = Dispatcher(store, publisher, parallelism: 16);

        for (var round = 0; round < 20_000; round++)
            Assert.Equal(100, (await dispatcher.DispatchAsync()).Acknowledged);
    }

    /// <summary>
    /// Publishes that finish synchronously never suspend the window: the dispatch completes on the calling thread and
    /// allocates nothing, as the sequential path does.
    /// </summary>
    // The absolute bound holds for optimized code only; Debug builds allocate more in the async state machines.
#if DEBUG
    [Theory(Skip = "Allocation bound is measured on Release builds only.")]
#else
    [Theory]
#endif
    [InlineData(false)]
    [InlineData(true)]
    public async Task WarmWindowDispatch_OfSynchronousPublishes_AllocatesNothing(bool withHostToken)
    {
        using var host = new CancellationTokenSource();
        var ct = withHostToken ? host.Token : CancellationToken.None;
        var store = new ReusableStore(100);
        var dispatcher = Dispatcher(store, new CompletedPublisher(), parallelism: 16);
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
        // The smallest object is 24 B, so this allows none per batch.
        Assert.True(perBatch < 24, $"A warm window dispatch of 100 messages allocated {perBatch:F1} bytes.");
    }

    /// <summary>
    /// Publishes that finish later on the thread pool, as broker confirmations do. The window holds each publisher's own
    /// ValueTask, so the dispatcher adds no state machine per message; this publisher allocates nothing itself, so what is
    /// left is per batch.
    /// </summary>
    // The absolute bound holds for optimized code only; Debug builds allocate more in the async state machines.
#if DEBUG
    [Fact(Skip = "Allocation bound is measured on Release builds only.")]
#else
    [Fact]
#endif
    public async Task WarmWindowDispatch_OfPublishesFinishingOnTheThreadPool_AllocatesNothingPerMessage()
    {
        var store = new ReusableStore(100);
        var dispatcher = Dispatcher(store, new ThreadPoolPublisher(), parallelism: 16);

        // Off the test's synchronization context, as a worker runs; every thread is counted. 50 warm-up dispatches take a few
        // milliseconds, inside tiered compilation's call-counting delay: measured alone, rounds that ran before this path was
        // promoted reached 632 B (CI saw 553 B and 622 B), and with DOTNET_TieredCompilation=0 no round passed 250 B.
        var acknowledged = 0;
        var perBatch = await WarmAllocation.MeasureAsync(() => Task.Run(async () =>
        {
            for (var i = 0; i < 50; i++) await dispatcher.DispatchAsync();
            var sum = 0;
            var before = GC.GetTotalAllocatedBytes(precise: true);
            for (var i = 0; i < 200; i++) sum += (await dispatcher.DispatchAsync()).Acknowledged;
            var measured = (GC.GetTotalAllocatedBytes(precise: true) - before) / 200.0;
            acknowledged = sum;
            return measured;
        }), limit: 512);

        Assert.Equal(200 * 100, acknowledged);
        // A pooled state machine per message cost about 14 KB per batch here (measured). What remains is the dispatch's own state
        // machines when they miss the pool's per-thread cache.
        Assert.True(perBatch < 512, $"A warm window dispatch of 100 messages finishing on the thread pool allocated {perBatch:F1} bytes.");
    }

    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static OutboxDispatcher Dispatcher(IOutboxStore store, IOutboxPublisher publisher, int parallelism, ILogger<OutboxDispatcher>? logger = null) =>
        new(store, publisher, Options.Create(new OutboxOptions { PublishParallelism = parallelism }), logger ?? NullLogger<OutboxDispatcher>.Instance);

    private sealed class DelegatePublisher(Func<OutboxStoredMessage, CancellationToken, ValueTask<OutboxPublishResult>> publish) : IOutboxPublisher
    {
        public ValueTask<OutboxPublishResult> PublishAsync(OutboxStoredMessage message, CancellationToken ct = default) => publish(message, ct);
    }

    /// <summary>Hands the message with first byte 2 a pending ValueTask whose source throws when a callback is registered.</summary>
    private sealed class DirectPublisher(IOutboxPublisher inner) : IOutboxPublisher
    {
        public ValueTask<OutboxPublishResult> PublishAsync(OutboxStoredMessage message, CancellationToken ct = default) =>
            message.Content.Span[0] == 2 ? new ValueTask<OutboxPublishResult>(RejectingSource.Instance, 0) : inner.PublishAsync(message, ct);
    }

    private sealed class RejectingSource : System.Threading.Tasks.Sources.IValueTaskSource<OutboxPublishResult>
    {
        internal static readonly RejectingSource Instance = new();
        public OutboxPublishResult GetResult(short token) => throw new InvalidOperationException("Never completes.");
        public System.Threading.Tasks.Sources.ValueTaskSourceStatus GetStatus(short token) => System.Threading.Tasks.Sources.ValueTaskSourceStatus.Pending;
        public void OnCompleted(Action<object?> continuation, object? state, short token,
            System.Threading.Tasks.Sources.ValueTaskSourceOnCompletedFlags flags) => throw new InvalidOperationException("The source rejects callbacks.");
    }

    private sealed class CompletedPublisher : IOutboxPublisher
    {
        public ValueTask<OutboxPublishResult> PublishAsync(OutboxStoredMessage message, CancellationToken ct = default) => new(OutboxPublishResult.Published);
    }

    /// <summary>
    /// Finishes every publish on a thread-pool thread through reused sources and work items, so it allocates nothing
    /// itself. The completion runs the waiting callback inline on that thread, as a broker confirmation's does.
    /// </summary>
    private sealed class ThreadPoolPublisher : IOutboxPublisher
    {
        private readonly System.Collections.Concurrent.ConcurrentQueue<Source> _free = new();

        public ValueTask<OutboxPublishResult> PublishAsync(OutboxStoredMessage message, CancellationToken ct = default)
        {
            if (!_free.TryDequeue(out var source)) source = new Source(this);
            return source.Start();
        }

        private sealed class Source(ThreadPoolPublisher owner) : System.Threading.Tasks.Sources.IValueTaskSource<OutboxPublishResult>, IThreadPoolWorkItem
        {
            private System.Threading.Tasks.Sources.ManualResetValueTaskSourceCore<OutboxPublishResult> _core;

            internal ValueTask<OutboxPublishResult> Start()
            {
                _core.Reset();
                var publish = new ValueTask<OutboxPublishResult>(this, _core.Version);
                ThreadPool.UnsafeQueueUserWorkItem(this, preferLocal: false);
                return publish;
            }

            public void Execute() => _core.SetResult(OutboxPublishResult.Published);

            public OutboxPublishResult GetResult(short token)
            {
                try { return _core.GetResult(token); }
                finally { owner._free.Enqueue(this); }
            }

            public System.Threading.Tasks.Sources.ValueTaskSourceStatus GetStatus(short token) => _core.GetStatus(token);

            public void OnCompleted(Action<object?> continuation, object? state, short token,
                System.Threading.Tasks.Sources.ValueTaskSourceOnCompletedFlags flags) => _core.OnCompleted(continuation, state, token, flags);
        }
    }

    private sealed class ThrowingLogger : ILogger<OutboxDispatcher>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            throw new InvalidOperationException("The logger failed.");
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
}
