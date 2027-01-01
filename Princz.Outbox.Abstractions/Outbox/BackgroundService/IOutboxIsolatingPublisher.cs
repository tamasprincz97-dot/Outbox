namespace Princz.Outbox;

/// <summary>
/// A publisher that can tell a destination that hangs from a broker that is down, which <c>OutboxOptions.DestinationTimeout</c>
/// needs. The dispatcher then sends each message through <see cref="PublishWithinAsync"/>, pauses a destination that gives no
/// answer, and goes on with the others. <see cref="IOutboxPublisher.PublishAloneAsync"/> keeps its meaning.
/// </summary>
/// <remarks>
/// A destination is the place that answers for a message: a queue, a topic, a stream. The questions to the broker, a connection
/// that is replaced and a side connection for the probes stay inside the publisher.
/// </remarks>
public interface IOutboxIsolatingPublisher : IOutboxPublisher
{
    /// <summary>
    /// The name of the destination of a type's messages, also for a type that this process does not know. Asked once per type and
    /// kept. Types with one name are paused together. The default gives each type a destination of its own.
    /// </summary>
    string GetDestination(int typeId) => string.Create(System.Globalization.CultureInfo.InvariantCulture, $"type {typeId}");

    /// <summary>
    /// The name of the destination of the messages that name <paramref name="queue"/>, whatever their type. Asked once per queue and
    /// kept. It is that of a type whose messages all go to the same queue, if <see cref="GetDestination(int)"/> says it in this way.
    /// </summary>
    string GetDestination(string queue) => "queue " + queue;

    /// <summary>Publishes like <see cref="IOutboxPublisher.PublishAsync"/>, but asks the broker when no answer comes in time.</summary>
    /// <remarks>
    /// <para><see cref="OutboxSendLimit.Timeout"/> counts from the moment the client has taken over the message. If the client has
    /// not done so by then, cancel the send, wait for its end and return <see cref="OutboxPublishStatus.NotSent"/>. No send may read
    /// the message's content after the call has returned, unless it holds it through
    /// <see cref="OutboxStoredMessage.ContentLease"/>.</para>
    /// <para>At the limit, ask whether the broker still answers, for at most 0.5 s per question, and keep the send open meanwhile and
    /// 0.25 s longer. An answer to the message always wins, and only a confirmation is
    /// <see cref="OutboxPublishStatus.Published"/>. If the broker does not answer, return
    /// <see cref="OutboxPublishStatus.Outage"/>. If it does, ask <see cref="OutboxSendLimit.KeepsWaiting"/>: true means to go
    /// on waiting for the message until <paramref name="ct"/> fires, false to return
    /// <see cref="OutboxPublishStatus.NoAnswer"/>.</para>
    /// <para>An answer that comes after the call has returned changes nothing about the row; report its time through
    /// <see cref="OutboxSendLimit.AnsweredLate"/>.</para>
    /// <para>Return a refusal of the destination (no route, a full queue) as <see cref="OutboxPublishStatus.Failed"/> or
    /// <see cref="OutboxPublishResult.MissingDestination"/>, because it ends a pause, and a message that cannot be sent at
    /// all (too large) as <see cref="OutboxPublishStatus.Rejected"/>, which does not.</para>
    /// </remarks>
    ValueTask<OutboxPublishResult> PublishWithinAsync(OutboxStoredMessage message, OutboxSendLimit limit, CancellationToken ct = default);
}

/// <summary>
/// How long one send may stay without an answer before its publisher asks the broker, and whether it is the probe of a paused
/// destination, which belongs on a connection of its own.
/// </summary>
public readonly record struct OutboxSendLimit(TimeSpan Timeout, bool IsProbe = false)
{
    /// <summary>The destination this send counts for; null outside a dispatcher.</summary>
    internal IOutboxSendObserver? Observer { get; init; }
    internal long Sequence { get; init; }
    /// <summary>The send belongs to the retry lane, where a message that fails on its own has the whole batch to be answered.</summary>
    internal bool WaitsForOwnFailure { get; init; }

    /// <summary>
    /// Asked once the limit has passed and the broker has answered: whether to wait for the message until the call's token fires.
    /// That is so for a message of the retry lane when its destination has answered a message sent after it.
    /// </summary>
    public bool KeepsWaiting => WaitsForOwnFailure && Observer is { } observer && observer.AnsweredAfter(Sequence);

    /// <summary>
    /// Reports an answer of the destination that came after the call had returned, with the time since the send. The limits of
    /// later sends follow it, and a paused destination is probed at once. Safe from any thread.
    /// </summary>
    public void AnsweredLate(TimeSpan answerTime) => Observer?.AnsweredLate(answerTime);
}

/// <summary>What the dispatcher keeps about a destination, for <see cref="OutboxSendLimit"/>.</summary>
internal interface IOutboxSendObserver
{
    bool AnsweredAfter(long sequence);
    void AnsweredLate(TimeSpan answerTime);
}
