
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
    /// Claims a group of deliveries in one uncommitted database transaction, with one statement for every marker. Returns
    /// null when no id is new. Otherwise the session lists the new ids; commit it after the handler processed them, or
    /// dispose it to roll back every marker of the group. Markers are claimed in id order, so overlapping groups wait for
    /// each other instead of deadlocking. Call it inside <see cref="ExecuteProcessingAsync{TState}"/>;
    /// <c>InboxProcessor.ProcessBatchAsync</c> (Princz.Outbox) does both.
    /// </summary>
    /// <param name="messageIds">The outbox ids of the deliveries; none is <see cref="Guid.Empty"/>. Not kept after the call.</param>
    /// <param name="consumerId">The consumer half of the dedup key, as for <see cref="BeginProcessingAsync"/>.</param>
    /// <param name="ct">Cancels the claim; the deliveries then fail.</param>
    /// <exception cref="NotSupportedException">The repository claims one delivery at a time only. Both built-in repositories support groups.</exception>
    ValueTask<IInboxBatchProcessingSession?> BeginBatchProcessingAsync(Guid[] messageIds, int consumerId, CancellationToken ct = default) =>
        throw new NotSupportedException($"{GetType().Name} does not claim groups of deliveries. Use BeginProcessingAsync per delivery.");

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
