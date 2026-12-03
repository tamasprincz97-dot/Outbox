using System.Diagnostics;
using System.Runtime.CompilerServices;
using CommunityToolkit.Diagnostics;
using Microsoft.Extensions.Logging;

namespace Princz.Outbox;

/// <summary>
/// The transport-neutral inbox: deduplicates one delivery through an <see cref="IInboxRepository"/> and runs its handler in
/// the database transaction that holds the uncommitted dedup marker. A consumer on RabbitMQ.Client, Confluent.Kafka, NATS or
/// any other client calls <see cref="ProcessAsync{TState}"/>; <c>InboxConsumer&lt;T&gt;</c>
/// (Princz.Outbox.Transport.MassTransit) is a wrapper over it. Stateless and safe to call concurrently.
/// </summary>
public static class InboxProcessor
{
    /// <summary>
    /// Processes one delivery. Acknowledge it (ack, store the offset) only after the returned task completes successfully,
    /// which it also does for a duplicate. After an exception, do not acknowledge it: nack it (RabbitMQ, NATS) so the
    /// broker redelivers it. On Kafka, where an offset covers the whole partition, seek back to the failed message before
    /// storing any later offset; storing a later one skips it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Each attempt claims the marker of (<paramref name="messageId"/>, <paramref name="consumerId"/>) with
    /// <see cref="IInboxRepository.BeginProcessingAsync"/>, runs <paramref name="handler"/> while the marker is uncommitted,
    /// commits the session (the marker and the handler's enlisted writes together) and disposes it. A delivery of the same
    /// key that is still running makes the claim wait until its transaction ends. When the marker is already committed, the
    /// handler does not run and the task completes: a duplicate.
    /// </para>
    /// <para>
    /// When the claim, the handler or the commit throws, the session is disposed first, which rolls back the marker and
    /// every write enlisted in it, and the exception then propagates unchanged; a redelivery runs the handler again. Only
    /// a retrying repository differs: once its retries run out it throws its own exception, EF Core's
    /// <c>RetryLimitExceededException</c>, with the last transient failure as <c>InnerException</c>. A caller that sorts
    /// failures by type unwraps it. A failed commit does not prove that nothing committed: the redelivery then finds the
    /// marker and is a duplicate.
    /// </para>
    /// <para>
    /// The attempt runs inside <see cref="IInboxRepository.ExecuteProcessingAsync{TState}"/>, so a repository whose
    /// connection retries (EF Core with <c>EnableRetryOnFailure()</c>) runs the claim, the handler and the commit again after
    /// a transient failure, in a new session after the previous one rolled back. The handler can therefore run more than
    /// once in one call, each time with the same <paramref name="state"/>. External side effects need their own idempotency.
    /// </para>
    /// <para>
    /// The processor owns the session. The handler writes through <see cref="IInboxProcessingSession.Transaction"/> or the EF
    /// context of an EF session, must not commit, roll back or dispose either, and must not use the session after its own
    /// task completes.
    /// </para>
    /// <para>
    /// Each attempt runs in the logging scope <c>OutboxMessageId</c> on <paramref name="logger"/>. A duplicate is counted in
    /// <see cref="OutboxInstrumentation.InboxDuplicatesDetected"/> and logged at Debug; each attempt that claimed the marker
    /// records <see cref="OutboxInstrumentation.InboxHandlerDuration"/> (handler and commit), also when it fails.
    /// </para>
    /// <para>
    /// The argument checks throw synchronously, before any database work. Await the returned task exactly once, or call
    /// <see cref="ValueTask.AsTask"/> once at a Task-only boundary.
    /// </para>
    /// </remarks>
    /// <typeparam name="TState">What the handler needs besides the session, such as the message.</typeparam>
    /// <param name="repository">The inbox repository of the delivery's scope: the EF one is scoped, the Npgsql one shared.</param>
    /// <param name="messageId">
    /// The message's outbox id: the transport message id the publishers send, which is also the payload's
    /// <see cref="IOutboxEvent.OutboxMessageId"/>. Never <see cref="Guid.Empty"/>.
    /// </param>
    /// <param name="consumerId">
    /// The consumer half of the dedup key, the same for every delivery to this consumer: a fixed value, or
    /// <see cref="InboxConsumerId.Of(Type)"/> of the consumer's type, which is the id an <c>InboxConsumer&lt;T&gt;</c> of that
    /// type uses unless it overrides <c>ConsumerId</c>.
    /// </param>
    /// <param name="handler">The business work; runs only in an attempt that claimed the marker. Pass a static lambda.</param>
    /// <param name="state">Passed to <paramref name="handler"/> unchanged, so the handler needs no closure.</param>
    /// <param name="logger">Receives the message-id scope and the duplicate entry, under its own category.</param>
    /// <param name="ct">
    /// Cancels the claim and the handler; the delivery then fails. Once the handler has returned, the commit runs to completion
    /// regardless, so a cancellation at that point does not discard finished work.
    /// </param>
    /// <exception cref="ArgumentNullException"><paramref name="repository"/>, <paramref name="handler"/> or <paramref name="logger"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="messageId"/> is <see cref="Guid.Empty"/>.</exception>
    public static ValueTask ProcessAsync<TState>(IInboxRepository repository, Guid messageId, int consumerId,
        Func<TState, IInboxProcessingSession, CancellationToken, ValueTask> handler, TState state, ILogger logger,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(repository);
        ArgumentNullException.ThrowIfNull(handler);
        ArgumentNullException.ThrowIfNull(logger);
        // A producer outside this library may leave the id unset; deduplicating on it would drop every later message.
        if (messageId == Guid.Empty)
        {
            ThrowHelper.ThrowArgumentException(nameof(messageId),
                "The message id is Guid.Empty. Give every message its own id, for example Guid.CreateVersion7().");
        }

        // Not async, so a delivery runs one state machine, the attempt's, as InboxConsumer<T> did before.
        return repository.ExecuteProcessingAsync(static (attempt, token) => AttemptAsync(attempt, token),
            new Attempt<TState>(repository, messageId, consumerId, handler, state, logger), ct);
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private static async ValueTask AttemptAsync<TState>(Attempt<TState> attempt, CancellationToken ct)
    {
        using (OutboxLogger.BeginMessageScope(attempt.Logger, attempt.MessageId))
        {
            // The marker stays uncommitted until the handler succeeds. PostgreSQL serializes conflicting inserts.
            await using var session = await attempt.Repository.BeginProcessingAsync(attempt.MessageId, attempt.ConsumerId, ct);
            if (session is null)
            {
                OutboxInstrumentation.InboxDuplicatesDetected.Add(1);
                OutboxLogger.LogInboxDuplicateMessage(attempt.Logger, attempt.MessageId);
                return;
            }

            var histogram = OutboxInstrumentation.InboxHandlerDuration;
            var handlerStarted = histogram.Enabled ? Stopwatch.GetTimestamp() : 0;
            try
            {
                // Session disposal rolls back the marker and enlisted writes after a failed handler or commit.
                await attempt.Handler(attempt.State, session, ct);
                // The handler finished its work: a cancellation from here on would roll it back and run it again on
                // redelivery, so the commit is not cancelable.
                await session.CommitAsync(CancellationToken.None);
            }
            finally
            {
                if (handlerStarted != 0)
                    histogram.Record(Stopwatch.GetElapsedTime(handlerStarted).TotalMilliseconds);
            }
        }
    }

    private readonly record struct Attempt<TState>(IInboxRepository Repository, Guid MessageId, int ConsumerId,
        Func<TState, IInboxProcessingSession, CancellationToken, ValueTask> Handler, TState State, ILogger Logger);
}
