using CommunityToolkit.Diagnostics;
namespace Princz.Outbox.Inbox.Repository
{
    public interface IInboxRepository
    {
        /// <summary>
        /// Explicitly records a completed delivery. Returns false if already recorded.
        /// This compatibility API must not be used to claim work before running a handler.
        /// </summary>
        [Obsolete("Replay needs the marker and any cache entry removed together, which these members do not do. Removed in 2.0.")]
        Task<bool> TryAddAsync(string messageId, string consumerType, CancellationToken ct = default);

        /// <summary>
        /// Explicitly removes a completed marker, allowing a delivery to be processed again.
        /// No-op if the marker is absent. Callers must also invalidate any completion cache
        /// entry before replaying the delivery.
        /// </summary>
        [Obsolete("Replay needs the marker and any cache entry removed together, which these members do not do. Removed in 2.0.")]
        Task RemoveAsync(string messageId, string consumerType, CancellationToken ct = default);

        /// <summary>
        /// Claims a delivery in an uncommitted database transaction. Returns null only when a
        /// completed delivery is already durable. Concurrent attempts wait for the transaction
        /// owning the same key; cancellation or a database timeout must fail the delivery.
        /// Dispose the returned session to roll back, or commit it after the handler succeeds.
        /// </summary>
        /// <remarks>
        /// Existing custom repositories remain source compatible but must implement this method
        /// to be used by InboxConsumer. An unsafe precommitted-marker fallback is deliberately
        /// unavailable.
        /// </remarks>
        Task<IInboxProcessingSession?> BeginProcessingAsync(string messageId, string consumerType, CancellationToken ct = default)
            => ThrowHelper.ThrowNotSupportedException<Task<IInboxProcessingSession?>>("This inbox repository must implement transactional processing sessions before it can be used by InboxConsumer.");

        /// <summary>
        /// Runs one whole processing attempt: begin, handler and commit. A repository whose
        /// database connection retries may run it again, so each attempt must begin its own session.
        /// </summary>
        Task ExecuteProcessingAsync(Func<CancellationToken, Task> attempt, CancellationToken ct = default)
            => attempt(ct);
    }
}
