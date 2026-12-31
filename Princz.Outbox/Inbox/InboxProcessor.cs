using System.Diagnostics;
using System.Runtime.CompilerServices;
using CommunityToolkit.Diagnostics;
using Microsoft.Extensions.Logging;

namespace Princz.Outbox;

/// <summary>
/// The transport-neutral inbox: deduplicates one delivery through an <see cref="IInboxRepository"/> and runs its handler in
/// the database transaction that holds the uncommitted dedup marker. A consumer on RabbitMQ.Client, Confluent.Kafka, NATS or
/// any other client calls <c>ProcessAsync</c>; <c>InboxConsumer&lt;T&gt;</c>
/// (Princz.Outbox.Transport.MassTransit) is a wrapper over it. Stateless and safe to call concurrently.
/// </summary>
public static class InboxProcessor
{
    /// <summary>
    /// Processes one delivery. Acknowledge it (ack, store the offset) only after the returned task completes successfully,
    /// which it also does for a duplicate. After an exception, do not acknowledge it, so the broker redelivers it: on
    /// RabbitMQ reject it with requeue, which counts towards a quorum queue's delivery limit, and nack it only while the
    /// database is away, which from RabbitMQ 4.3 does not count; on NATS nak it. On Kafka, where an offset covers the
    /// whole partition, seek back to the failed message before storing any later offset; storing a later one skips it.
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
    /// task completes. A failed SQL statement aborts the transaction, so a handler that catches the error and returns fails the
    /// delivery, unless it rolled back to a savepoint set before the statement: with <see cref="InvalidOperationException"/>, or
    /// with EF Core's <c>DbUpdateException</c> when the EF session still had rows or events to save.
    /// </para>
    /// <para>
    /// Each attempt runs in the logging scope <c>OutboxMessageId</c> on <paramref name="logger"/>. A duplicate is counted in
    /// <see cref="OutboxInstrumentation.InboxDuplicatesDetected"/> and logged at Debug; each attempt that claimed the marker
    /// records <see cref="OutboxInstrumentation.InboxHandlerDuration"/> (handler and commit), also when it fails, and counts
    /// in <see cref="OutboxInstrumentation.InboxMessagesProcessed"/>; <see cref="OutboxInstrumentation.InboxMessageAgeAtHandler"/>
    /// records the message's age from its id just before the handler.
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
        => Start(repository, messageId, ageFromId: true, sentTime: null, consumerId, handler, state, logger, ct);

    /// <summary>
    /// Processes one delivery whose id was not made by this library, such as MassTransit's message id, exactly as the
    /// overload without <paramref name="sentTime"/> does. Only the age differs:
    /// <see cref="OutboxInstrumentation.InboxMessageAgeAtHandler"/> records the time from <paramref name="sentTime"/>, never
    /// from the id, and a message without a known sent time counts in <see cref="OutboxInstrumentation.InboxMessageAgeUnknown"/>.
    /// </summary>
    /// <remarks>
    /// Acknowledgement, the claim, retries, cancellation, the session's rules and the exceptions are those of the other
    /// overload. Use it when the id may be random or made by another library: an id of <c>OutboxMessageIds.New()</c> carries
    /// its time already, and the other overload reads it.
    /// </remarks>
    /// <typeparam name="TState">What the handler needs besides the session, such as the message.</typeparam>
    /// <param name="repository">The inbox repository of the delivery's scope.</param>
    /// <param name="messageId">The dedup key's message half: any id that stays the same for every delivery of the message. Never <see cref="Guid.Empty"/>.</param>
    /// <param name="sentTime">
    /// When the producer sent the message, from the transport, or <see langword="null"/> when it is not known. A time more than
    /// a minute ahead of this host's clock counts as not known; up to a minute ahead records 0.
    /// </param>
    /// <param name="consumerId">The consumer half of the dedup key, the same for every delivery to this consumer.</param>
    /// <param name="handler">The business work; runs only in an attempt that claimed the marker. Pass a static lambda.</param>
    /// <param name="state">Passed to <paramref name="handler"/> unchanged, so the handler needs no closure.</param>
    /// <param name="logger">Receives the message-id scope and the duplicate entry, under its own category.</param>
    /// <param name="ct">Cancels the claim and the handler. Once the handler has returned, the commit runs to completion.</param>
    /// <exception cref="ArgumentNullException"><paramref name="repository"/>, <paramref name="handler"/> or <paramref name="logger"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="messageId"/> is <see cref="Guid.Empty"/>.</exception>
    public static ValueTask ProcessAsync<TState>(IInboxRepository repository, Guid messageId, DateTimeOffset? sentTime, int consumerId,
        Func<TState, IInboxProcessingSession, CancellationToken, ValueTask> handler, TState state, ILogger logger,
        CancellationToken ct = default)
        => Start(repository, messageId, ageFromId: false, sentTime, consumerId, handler, state, logger, ct);

    private static ValueTask Start<TState>(IInboxRepository repository, Guid messageId, bool ageFromId, DateTimeOffset? sentTime,
        int consumerId, Func<TState, IInboxProcessingSession, CancellationToken, ValueTask> handler, TState state, ILogger logger,
        CancellationToken ct)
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
            new Attempt<TState>(repository, messageId, ageFromId, sentTime, consumerId, handler, state, logger), ct);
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

            OutboxInstrumentation.InboxMessagesProcessed.Add(1);
            if (AgeEnabled)
            {
                if (attempt.AgeFromId) RecordAgeAtHandler(NowUnixMilliseconds(), attempt.MessageId);
                else RecordSentAgeAtHandler(NowUnixMilliseconds(), attempt.SentTime);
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

    /// <summary>
    /// Processes a group of deliveries in one database transaction: one statement claims every dedup marker, the handler
    /// runs once for the group, and one commit covers the markers and the handler's writes. Against one transaction and one
    /// durable commit per delivery, a group of N costs one round trip for the markers and one commit. Acknowledge every
    /// delivery of the group only after the returned task completes successfully.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The handler processes the deliveries whose ids are in <see cref="IInboxBatchProcessingSession.NewMessageIds"/> and
    /// skips the others, which are duplicates. It does not run when no id is new. A redelivered or repeated id counts in
    /// <see cref="OutboxInstrumentation.InboxDuplicatesDetected"/>; <see cref="OutboxInstrumentation.InboxHandlerDuration"/>
    /// records one value for the group, <see cref="OutboxInstrumentation.InboxMessagesProcessed"/> counts its new ids and
    /// <see cref="OutboxInstrumentation.InboxMessageAgeAtHandler"/> records one age per new id.
    /// </para>
    /// <para>
    /// The group is atomic: when the claim, the handler or the commit throws, every marker and every enlisted write rolls
    /// back and the exception propagates. Do not acknowledge any delivery of the group then. To get past one failing
    /// message, process the group's deliveries one at a time with <c>ProcessAsync</c>. A group holds its
    /// markers and row locks until the commit, so keep groups small enough to commit quickly. Retries, cancellation and
    /// session ownership are as for <c>ProcessAsync</c>.
    /// </para>
    /// </remarks>
    /// <typeparam name="TState">What the handler needs besides the session, such as the deliveries.</typeparam>
    /// <param name="repository">The inbox repository of the deliveries' scope.</param>
    /// <param name="messageIds">The outbox ids of the deliveries. None is <see cref="Guid.Empty"/>. Not kept after the call.</param>
    /// <param name="consumerId">The consumer half of the dedup key, the same for every delivery to this consumer.</param>
    /// <param name="handler">The business work for the new deliveries. Pass a static lambda.</param>
    /// <param name="state">Passed to <paramref name="handler"/> unchanged.</param>
    /// <param name="ct">Cancels the claim and the handler. Once the handler has returned, the commit runs to completion.</param>
    /// <exception cref="ArgumentNullException"><paramref name="repository"/>, <paramref name="messageIds"/> or <paramref name="handler"/> is null.</exception>
    /// <exception cref="ArgumentException">An id is <see cref="Guid.Empty"/>.</exception>
    public static ValueTask ProcessBatchAsync<TState>(IInboxRepository repository, Guid[] messageIds, int consumerId,
        Func<TState, IInboxBatchProcessingSession, CancellationToken, ValueTask> handler, TState state,
        CancellationToken ct = default)
        => StartBatch(repository, messageIds, sentTimes: null, consumerId, handler, state, ct);

    /// <summary>
    /// Processes a group of deliveries whose ids were not made by this library, exactly as the overload without
    /// <paramref name="sentTimes"/> does. Only the ages differ: each new delivery records its age from its own sent time,
    /// never from its id, and one without a known sent time counts in
    /// <see cref="OutboxInstrumentation.InboxMessageAgeUnknown"/>.
    /// </summary>
    /// <remarks>
    /// The handler, atomicity, retries, cancellation and session ownership are those of the other overload. A repeated id
    /// records the sent time of its first position.
    /// </remarks>
    /// <typeparam name="TState">What the handler needs besides the session, such as the deliveries.</typeparam>
    /// <param name="repository">The inbox repository of the deliveries' scope.</param>
    /// <param name="messageIds">The dedup keys of the deliveries. None is <see cref="Guid.Empty"/>. Not kept after the call.</param>
    /// <param name="sentTimes">
    /// The sent time of the delivery at the same position, or <see langword="null"/> when it is not known; as long as
    /// <paramref name="messageIds"/>. Not kept after the call.
    /// </param>
    /// <param name="consumerId">The consumer half of the dedup key, the same for every delivery to this consumer.</param>
    /// <param name="handler">The business work for the new deliveries. Pass a static lambda.</param>
    /// <param name="state">Passed to <paramref name="handler"/> unchanged.</param>
    /// <param name="ct">Cancels the claim and the handler. Once the handler has returned, the commit runs to completion.</param>
    /// <exception cref="ArgumentNullException"><paramref name="repository"/>, <paramref name="messageIds"/>, <paramref name="sentTimes"/> or <paramref name="handler"/> is null.</exception>
    /// <exception cref="ArgumentException">An id is <see cref="Guid.Empty"/>, or <paramref name="sentTimes"/> has another length.</exception>
    public static ValueTask ProcessBatchAsync<TState>(IInboxRepository repository, Guid[] messageIds, DateTimeOffset?[] sentTimes,
        int consumerId, Func<TState, IInboxBatchProcessingSession, CancellationToken, ValueTask> handler, TState state,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(messageIds);
        ArgumentNullException.ThrowIfNull(sentTimes);
        if (sentTimes.Length != messageIds.Length)
        {
            ThrowHelper.ThrowArgumentException(nameof(sentTimes),
                $"There are {sentTimes.Length} sent times for {messageIds.Length} message ids. Give one for each id, null when it is not known.");
        }

        return StartBatch(repository, messageIds, sentTimes, consumerId, handler, state, ct);
    }

    private static ValueTask StartBatch<TState>(IInboxRepository repository, Guid[] messageIds, DateTimeOffset?[]? sentTimes,
        int consumerId, Func<TState, IInboxBatchProcessingSession, CancellationToken, ValueTask> handler, TState state,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(repository);
        ArgumentNullException.ThrowIfNull(messageIds);
        ArgumentNullException.ThrowIfNull(handler);
        if (Array.IndexOf(messageIds, Guid.Empty) >= 0)
        {
            ThrowHelper.ThrowArgumentException(nameof(messageIds),
                "A message id is Guid.Empty. Give every message its own id, for example Guid.CreateVersion7().");
        }

        return messageIds.Length == 0
            ? ValueTask.CompletedTask
            : repository.ExecuteProcessingAsync(static (attempt, token) => AttemptBatchAsync(attempt, token),
                new BatchAttempt<TState>(repository, messageIds, sentTimes, consumerId, handler, state), ct);
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private static async ValueTask AttemptBatchAsync<TState>(BatchAttempt<TState> attempt, CancellationToken ct)
    {
        await using var session = await attempt.Repository.BeginBatchProcessingAsync(attempt.MessageIds, attempt.ConsumerId, ct);
        var duplicates = attempt.MessageIds.Length - (session?.NewMessageIds.Count ?? 0);
        if (duplicates > 0)
            OutboxInstrumentation.InboxDuplicatesDetected.Add(duplicates);
        if (session is null)
            return;

        var newIds = session.NewMessageIds;
        OutboxInstrumentation.InboxMessagesProcessed.Add(newIds.Count);
        if (AgeEnabled)
        {
            if (attempt.SentTimes is null) RecordAgesAtHandler(attempt.MessageIds, newIds);
            else RecordSentAgesAtHandler(attempt.MessageIds, attempt.SentTimes, newIds);
        }
        var histogram = OutboxInstrumentation.InboxHandlerDuration;
        var handlerStarted = histogram.Enabled ? Stopwatch.GetTimestamp() : 0;
        try
        {
            await attempt.Handler(attempt.State, session, ct);
            // As for one delivery: the handler finished, so the commit is not cancelable.
            await session.CommitAsync(CancellationToken.None);
        }
        finally
        {
            if (handlerStarted != 0)
                histogram.Record(Stopwatch.GetElapsedTime(handlerStarted).TotalMilliseconds);
        }
    }

    /// <summary>
    /// Counts a group whose handlers recorded their work before its markers were written, so its duplicates are known only at the
    /// end. The same instruments as for the other groups: call it once for each group, when its outcome is known.
    /// </summary>
    /// <param name="newIds">The messages without a marker before, also those whose handler or statement failed.</param>
    /// <param name="duplicates">The other deliveries of the group.</param>
    /// <param name="startedAt">The clock before the first handler ran, for the ages.</param>
    /// <param name="started"><see cref="Stopwatch.GetTimestamp"/> at the same moment. The duration goes on until this call, so it holds
    /// the handlers, the commit and every repeat after a failed statement or an existing marker.</param>
    internal static void CountRecordedGroup(ReadOnlySpan<Guid> newIds, int duplicates, DateTimeOffset startedAt, long started)
    {
        try
        {
            if (duplicates > 0)
                OutboxInstrumentation.InboxDuplicatesDetected.Add(duplicates);
            if (newIds.IsEmpty)
                return;
            OutboxInstrumentation.InboxMessagesProcessed.Add(newIds.Length);
            OutboxInstrumentation.InboxHandlerDuration.Record(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            if (!AgeEnabled)
                return;
            foreach (var id in newIds)
                RecordAgeAtHandler(startedAt.ToUnixTimeMilliseconds(), id);
        }
        catch (Exception)
        {
            // The group is committed: a listener that throws must not keep it from being acknowledged.
        }
    }

    private static readonly long MinIdUnixMilliseconds = OutboxMessageIds.MinTimestamp.ToUnixTimeMilliseconds();
    private const long MaxIdLeadMilliseconds = 60_000;

    // The processor is static and its callers pass no clock, so it reads the system clock: the age compares the producer's
    // clock with this host's anyway, and a parameter for it would change public signatures.
    private static long NowUnixMilliseconds() => TimeProvider.System.GetUtcNow().ToUnixTimeMilliseconds();

    private static void RecordAgesAtHandler(Guid[] ids, IReadOnlySet<Guid> newIds)
    {
        var now = NowUnixMilliseconds();
        // The input array is contiguous, so use it when every delivery is new.
        if (newIds.Count == ids.Length)
        {
            foreach (var id in ids)
                RecordAgeAtHandler(now, id);
            return;
        }

        // Both built-in repositories return a HashSet for claimed ids. Its struct enumerator avoids boxing.
        if (newIds is HashSet<Guid> claimed)
        {
            foreach (var id in claimed)
                RecordAgeAtHandler(now, id);
            return;
        }

        foreach (var id in newIds)
            RecordAgeAtHandler(now, id);
    }

    private static bool AgeEnabled =>
        OutboxInstrumentation.InboxMessageAgeAtHandler.Enabled || OutboxInstrumentation.InboxMessageAgeUnknown.Enabled;

    // Ids that other systems made may carry no time.
    private static void RecordAgeAtHandler(long now, Guid id) => RecordAge(now, OutboxMessageIds.GetUnixMilliseconds(id));

    // The id is never read here: an outside id can pass the time check with a false time.
    private static void RecordSentAgeAtHandler(long now, DateTimeOffset? sentTime) =>
        RecordAge(now, sentTime is { } sent ? sent.ToUnixTimeMilliseconds() : long.MinValue);

    private static void RecordSentAgesAtHandler(Guid[] ids, DateTimeOffset?[] sentTimes, IReadOnlySet<Guid> newIds)
    {
        var now = NowUnixMilliseconds();
        // As many new ids as deliveries means every position is new and none repeats.
        if (newIds.Count == ids.Length)
        {
            foreach (var sentTime in sentTimes)
                RecordSentAgeAtHandler(now, sentTime);
            return;
        }

        // The first position of each new id. Allocates on this path only, as the batch consumer does for the same group.
        var remaining = new HashSet<Guid>(newIds);
        for (var i = 0; i < ids.Length; i++)
        {
            if (remaining.Remove(ids[i]))
                RecordSentAgeAtHandler(now, sentTimes[i]);
        }
    }

    private static void RecordAge(long now, long ms)
    {
        // Up to a minute ahead is clock skew: 0, as histograms expect no negative values. Outside the window the time is
        // not known, and the message is counted instead.
        if (ms >= MinIdUnixMilliseconds && ms <= now + MaxIdLeadMilliseconds)
            OutboxInstrumentation.InboxMessageAgeAtHandler.Record(Math.Max(0, now - ms) / (double)TimeSpan.MillisecondsPerSecond);
        else
            OutboxInstrumentation.InboxMessageAgeUnknown.Add(1);
    }

    private readonly record struct BatchAttempt<TState>(IInboxRepository Repository, Guid[] MessageIds, DateTimeOffset?[]? SentTimes,
        int ConsumerId,
        Func<TState, IInboxBatchProcessingSession, CancellationToken, ValueTask> Handler, TState State);

    private readonly record struct Attempt<TState>(IInboxRepository Repository, Guid MessageId, bool AgeFromId,
        DateTimeOffset? SentTime, int ConsumerId,
        Func<TState, IInboxProcessingSession, CancellationToken, ValueTask> Handler, TState State, ILogger Logger);
}
