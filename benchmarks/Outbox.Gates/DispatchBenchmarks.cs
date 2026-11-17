using System.Globalization;
using BenchmarkDotNet.Attributes;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Princz.Outbox;
// The namespaces of a base commit from before the package split; see BaseCommitNamespaces.cs.
using Princz.Outbox.Outbox.BackgroundService;
using Princz.Outbox.Outbox.Options;
using Princz.Outbox.Outbox.Storage;
using Princz.Outbox.Serialization;

namespace Outbox.Gates;

/// <summary>
/// One batch of 100 through the real <see cref="OutboxDispatcher"/> with a memory store and a publisher that does no I/O:
/// the dispatcher's own work per batch (plan 2026-11-11 item B1). Only members that the base commit also has are used, so
/// the same source builds against both. The benchmarks return the dispatcher's own ValueTask: an async wrapper here would
/// add a state machine that costs the commit whose dispatch completes later more than the other.
/// </summary>
public class DispatchBenchmarks
{
    private const int BatchSize = 100;
    private OutboxDispatcher _synchronous = null!, _asynchronous = null!;

    [Params(512)]
    public int PayloadBytes;

    /// <summary>
    /// Repeats every case OUTBOX_GATES_ROUNDS times (default 1). With more than one round, Program runs one launch per case
    /// and puts base and head of a round next to each other, so the report can judge the per-round ratio.
    /// </summary>
    public static IEnumerable<int> Rounds =>
        Enumerable.Range(1, int.Parse(Environment.GetEnvironmentVariable("OUTBOX_GATES_ROUNDS") ?? "1", CultureInfo.InvariantCulture));

    [ParamsSource(nameof(Rounds))]
    public int Round { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        var random = new Random(17893);
        var stored = new OutboxStoredMessage[BatchSize];
        for (var i = 0; i < stored.Length; i++)
        {
            var body = new byte[PayloadBytes];
            random.NextBytes(body);
            stored[i] = new OutboxStoredMessage(Guid.CreateVersion7(), 1, body, 0, OutboxContentFormat.Raw, OutboxContentEncoding.None);
        }
        var options = Options.Create(new OutboxOptions { BatchSize = BatchSize });
        _synchronous = new OutboxDispatcher(new MemoryStore(stored), new CompletedPublisher(), options, NullLogger<OutboxDispatcher>.Instance);
        _asynchronous = new OutboxDispatcher(new MemoryStore(stored), new YieldingPublisher(), options, NullLogger<OutboxDispatcher>.Instance);
    }

    /// <summary>Every publish completes before it returns, as the comparison's process lane measures it.</summary>
    [Benchmark]
    public ValueTask<OutboxDispatchResult> SynchronousPublish() => _synchronous.DispatchAsync();

    /// <summary>Every publish completes later on the thread pool, so the in-flight limit and its bookkeeping are in the clock.</summary>
    [Benchmark]
    public ValueTask<OutboxDispatchResult> AsynchronousPublish() => _asynchronous.DispatchAsync();

    private sealed class CompletedPublisher : IOutboxPublisher
    {
        public ValueTask<OutboxPublishResult> PublishAsync(OutboxStoredMessage message, CancellationToken ct = default) => new(OutboxPublishResult.Published);
    }

    private sealed class YieldingPublisher : IOutboxPublisher
    {
        public async ValueTask<OutboxPublishResult> PublishAsync(OutboxStoredMessage message, CancellationToken ct = default)
        {
            await Task.Yield();
            return OutboxPublishResult.Published;
        }
    }

    /// <summary>Copies the messages into a pooled batch per read, as the real store does, and saves without I/O.</summary>
    private sealed class MemoryStore(OutboxStoredMessage[] messages) : IOutboxStore
    {
        public ValueTask<IOutboxReadBatch> ReadBatchAsync(int batchSize, OutboxReadLane lane = OutboxReadLane.Fresh, CancellationToken ct = default) =>
            ValueTask.FromResult<IOutboxReadBatch>(new Batch(OutboxMessageBatch.CopyFrom(messages)));
        public ValueTask<IReadOnlyList<OutboxDeadLetter>> GetDeadLettersAsync(int limit, CancellationToken ct = default) => ValueTask.FromResult<IReadOnlyList<OutboxDeadLetter>>([]);
        public ValueTask<int> ReplayAsync(Guid id, CancellationToken ct = default) => ValueTask.FromResult(0);
        public ValueTask<OutboxBacklog> GetBacklogAsync(CancellationToken ct = default) => default;

        private sealed class Batch(OutboxMessageBatch messages) : IOutboxReadBatch
        {
            public IReadOnlyList<OutboxStoredMessage> Messages => messages;
            public ValueTask<OutboxSavedOutcomes> SaveAsync(ReadOnlyMemory<Guid> confirmed, ReadOnlyMemory<OutboxRetry> failures, CancellationToken ct = default) =>
                ValueTask.FromResult(new OutboxSavedOutcomes(confirmed.Length, failures.Length, messages.Count - confirmed.Length - failures.Length));
            public ValueTask DisposeAsync() { messages.Dispose(); return default; }
        }
    }
}
