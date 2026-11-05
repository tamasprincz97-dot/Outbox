using Princz.Outbox.Outbox.Storage;

namespace Princz.Outbox.Test.TestUtils;

/// <summary>An in-memory <see cref="IOutboxReadBatch"/> that records what was saved and reports the counts a commit would.</summary>
internal sealed class FakeOutboxReadBatch(OutboxStoredMessage[] rows, Func<FakeOutboxReadBatch, CancellationToken, ValueTask>? onSave = null) : IOutboxReadBatch
{
    private readonly OutboxMessageBatch _messages = OutboxMessageBatch.CopyFrom(rows);
    private int _disposed;

    public IReadOnlyList<OutboxStoredMessage> Messages => _messages;
    public Guid[]? Confirmed { get; private set; }
    public OutboxRetry[]? Failures { get; private set; }
    public TimeSpan[]? RetryIntervals { get; private set; }
    public int SaveCalls { get; private set; }
    public bool Disposed => Volatile.Read(ref _disposed) != 0;

    public async ValueTask<OutboxSavedOutcomes> SaveAsync(ReadOnlyMemory<Guid> confirmed, ReadOnlyMemory<OutboxRetry> failures,
        TimeSpan[] retryIntervals, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(Disposed, this);
        if (++SaveCalls > 1) throw new InvalidOperationException("Saved twice.");
        Confirmed = confirmed.ToArray();
        Failures = failures.ToArray();
        RetryIntervals = retryIntervals;
        if (onSave is not null) await onSave(this, ct);
        return new OutboxSavedOutcomes(confirmed.Length, failures.Length, rows.Length - confirmed.Length - failures.Length);
    }

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0) _messages.Dispose();
        return ValueTask.CompletedTask;
    }
}
