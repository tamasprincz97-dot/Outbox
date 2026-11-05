namespace Princz.Outbox.Outbox.Storage;

/// <summary>Durable storage operations independent of the broker and application DbContext.</summary>
public interface IOutboxStore
{
    ValueTask<OutboxMessageBatch> ClaimAsync(int batchSize, string claimToken, TimeSpan leaseDuration, CancellationToken ct = default);
    ValueTask<int> CompleteAsync(ReadOnlyMemory<Guid> messageIds, string claimToken, CancellationToken ct = default);
    ValueTask<int> RetryAsync(ReadOnlyMemory<OutboxRetry> failures, string claimToken, TimeSpan[] retryIntervals, CancellationToken ct = default);
    ValueTask<int> RenewAsync(string claimToken, TimeSpan leaseDuration, CancellationToken ct = default);
    /// <summary>Renews a known batch. A store with an id lookup should override this, because searching by token can grow with the backlog.</summary>
    ValueTask<int> RenewAsync(ReadOnlyMemory<Guid> messageIds, string claimToken, TimeSpan leaseDuration, CancellationToken ct = default) => RenewAsync(claimToken, leaseDuration, ct);
    /// <summary>Returns unpublished messages to the queue at once without spending a retry. A store without this leaves them to lease expiry.</summary>
    ValueTask<int> ReleaseAsync(ReadOnlyMemory<Guid> messageIds, string claimToken, CancellationToken ct = default) => ValueTask.FromResult(0);
    ValueTask<IReadOnlyList<OutboxDeadLetter>> GetDeadLettersAsync(int limit, CancellationToken ct = default);
    ValueTask<int> ReplayAsync(Guid id, CancellationToken ct = default);
}

/// <summary>The content memory is valid only until its owning batch is disposed.</summary>
public readonly record struct OutboxLeasedMessage(Guid Id, int TypeId, ReadOnlyMemory<byte> Content, int RetryCount);
public readonly record struct OutboxRetry(Guid Id, int RetryCount, string Error);
public sealed record OutboxDeadLetter(Guid Id, int TypeId, int RetryCount, string? Error, DateTime FailedOnUtc);
