
namespace Princz.Outbox;

public interface IInboxRepository
{
    /// <summary>
    /// Claims a delivery in an uncommitted database transaction. Returns null only when a
    /// completed delivery is already durable. Concurrent attempts wait for the transaction
    /// owning the same key; cancellation or a database timeout must fail the delivery.
    /// Dispose the returned session to roll back, or commit it after the handler succeeds.
    /// Call it inside <see cref="ExecuteProcessingAsync{TState}"/>; <c>InboxProcessor.ProcessAsync</c> (Princz.Outbox) does both.
    /// </summary>
    /// <param name="messageId">The message's outbox id; never <see cref="Guid.Empty"/>.</param>
    /// <param name="consumerId">The consumer half of the dedup key, stable for one consumer: a fixed value or <c>InboxConsumerId.Of</c> of its type, the default of <c>InboxConsumer&lt;T&gt;.ConsumerId</c>.</param>
    /// <param name="ct">Cancels the claim; the delivery then fails.</param>
    ValueTask<IInboxProcessingSession?> BeginProcessingAsync(Guid messageId, int consumerId, CancellationToken ct = default);

    /// <summary>
    /// Runs one whole processing attempt: begin, handler and commit. A repository whose
    /// database connection retries may run it again, so each attempt must begin its own session.
    /// A repository without a retrying connection runs <paramref name="attempt"/> once.
    /// </summary>
    /// <remarks>
    /// No default body: an implementation of the earlier non-generic overload would otherwise still compile and never run.
    /// </remarks>
    ValueTask ExecuteProcessingAsync<TState>(Func<TState, CancellationToken, ValueTask> attempt, TState state,
        CancellationToken ct = default);
}
