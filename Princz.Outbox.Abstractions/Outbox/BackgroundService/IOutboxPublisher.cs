
namespace Princz.Outbox;

/// <summary>Publishes a stored message and completes only when the transport has accepted the send.</summary>
/// <remarks>
/// A publisher reports every outcome it can classify as an <see cref="OutboxPublishResult"/>; it throws only for bugs and
/// cancellation. An unexpected exception is charged to the message as <see cref="OutboxPublishStatus.Failed"/>, and an
/// <see cref="OperationCanceledException"/> at the publish deadline counts as <see cref="OutboxPublishStatus.Unavailable"/>.
/// A publisher whose messages share a transport resource, so one message can fail others, reports those others as
/// <see cref="OutboxPublishStatus.Interrupted"/>. The dispatcher republishes each of them through
/// <see cref="PublishAloneAsync"/> and charges a retry when that fails too.
/// <para>
/// The <see cref="CancellationToken"/> of a call is valid until the returned task completes. The dispatcher reuses it for
/// later phases and batches, so a publisher that keeps it longer (in a background task, say) can see a later batch's
/// deadline. A token that has fired is never reused.
/// </para>
/// </remarks>
public interface IOutboxPublisher
{
    ValueTask<OutboxPublishResult> PublishAsync(OutboxStoredMessage message, CancellationToken ct = default);

    /// <summary>
    /// Whether this publisher sends a message that names a queue (<see cref="OutboxStoredMessage.ReadQueue"/>) to that queue and nowhere
    /// else. False by default: the dispatcher then leaves such a message waiting and never hands it over. A publisher that wraps
    /// another one passes its answer on.
    /// </summary>
    bool SendsToQueues => false;

    /// <summary>
    /// Republishes a message that another message interrupted. A failure here is charged to this message (an
    /// <see cref="OutboxPublishStatus.Interrupted"/> result too), so no other send of this publisher, from any batch, may be
    /// able to cause it: hold the others back until this one finishes. A message held back until the deadline and never sent
    /// reports <see cref="OutboxPublishStatus.NotSent"/>.
    /// </summary>
    /// <remarks>
    /// The default only calls <see cref="PublishAsync"/>. That suits a publisher that never reports
    /// <see cref="OutboxPublishStatus.Interrupted"/>; one that does should override this, or a concurrent batch can
    /// interrupt the retry and spend this message's retries.
    /// </remarks>
    ValueTask<OutboxPublishResult> PublishAloneAsync(OutboxStoredMessage message, CancellationToken ct = default) => PublishAsync(message, ct);
}

/// <summary>
/// A publisher with its own path for a whole batch, for a transport that can send several messages back to back and wait
/// for their confirmations together. With <c>OutboxOptions.BatchPublish</c>, the dispatcher hands it every batch of more
/// than one message in one call; without it, the single calls are used. A batch of one,
/// <see cref="IOutboxPublisher.PublishAloneAsync"/> and <c>PublishParallelism</c> 1 always use the single calls.
/// </summary>
public interface IOutboxBatchPublisher : IOutboxPublisher
{
    /// <summary>
    /// Publishes <paramref name="messages"/> and writes each message's outcome to the same index of
    /// <paramref name="results"/>, with the meaning it has for <see cref="IOutboxPublisher.PublishAsync"/>. At most
    /// <paramref name="maxInFlight"/> messages may be sent and not yet settled at any time.
    /// </summary>
    /// <remarks>
    /// An entry it does not write keeps the caller's value. The dispatcher presets <see cref="OutboxPublishStatus.NotSent"/>,
    /// so a message that was never sent needs no write. A message sent but not settled when <paramref name="ct"/> is canceled
    /// is <see cref="OutboxPublishStatus.Unavailable"/>. It must not return or throw while a send can still read a message's
    /// content, unless it holds that content through the message's <see cref="OutboxStoredMessage.ContentLease"/>. It throws
    /// only for bugs and cancellation: any other exception fails the whole dispatch, and nothing of the batch is saved.
    /// </remarks>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was canceled, and no send still reads a message's content
    /// without holding it.</exception>
    ValueTask PublishBatchAsync(IReadOnlyList<OutboxStoredMessage> messages, Memory<OutboxPublishResult> results, int maxInFlight,
        CancellationToken ct = default);
}

/// <summary>How a publish ended, which decides what the dispatcher does with the message.</summary>
public enum OutboxPublishStatus : byte
{
    /// <summary>
    /// A failure of this message, charged as an attempt. The message waits its retry delay (the result's
    /// <see cref="OutboxPublishResult.RetryAfter"/> when given, otherwise <c>RetryIntervals</c>) and is dead-lettered when its
    /// last attempt fails. The default value, so a result that a publisher never set is retried, not completed.
    /// </summary>
    Failed = 0,
    /// <summary>The transport accepted the message, so it is completed.</summary>
    Published = 1,
    /// <summary>A permanent rejection of this message: dead-lettered now, whatever attempts remain.</summary>
    Rejected = 2,
    /// <summary>
    /// The broker could not be reached for this send. Charged as <see cref="Failed"/> when another message of the same batch
    /// was published, or for a due retry of a row that failed before (such rows may share no batch with a message that
    /// publishes) unless the dispatcher's own fresh lane is in an outage; otherwise the batch counts as an outage and spends no
    /// retry. Outside an outage, a due row that was only ever deferred is deferred again instead. With
    /// <see cref="OutboxPublishResult.DestinationMissing"/> such a row may also be put off; see there.
    /// </summary>
    Unavailable = 3,
    /// <summary>A broker-wide outage that does not depend on the message: released, never charged, and dispatch pauses.</summary>
    Outage = 4,
    /// <summary>Another message broke a shared transport resource; the dispatcher republishes this one alone.</summary>
    Interrupted = 5,
    /// <summary>Held back until the deadline and never sent: released without a retry, and not an outage.</summary>
    NotSent = 6,
    /// <summary>No type or route is registered for the row's type id (a newer version wrote it): released or deferred without a
    /// retry and counted in <c>outbox.unknown_type</c>. Such rows are deferred (put off for one to fifteen minutes) when they
    /// fill at least half of a full fresh read that brings back rows of an unknown type this process released before, and
    /// always in the due lane, so that they do not hold back the rows behind them. At the first such read they are released,
    /// so that another version that knows the type can take them at once.</summary>
    UnknownType = 7,
    /// <summary>
    /// Only from <see cref="IOutboxIsolatingPublisher.PublishWithinAsync"/>: the destination gave no answer within the limit, while
    /// the broker answers. The dispatcher pauses the destination and puts the message off without spending a retry. When the
    /// destination has answered a message sent after this one, the failure is this message's own and is charged like
    /// <see cref="Failed"/>.
    /// </summary>
    NoAnswer = 8,
}

/// <summary>
/// What a publisher reports for one message. <paramref name="Error"/> is stored with a charged failure (a generic text
/// replaces a missing one). For an <see cref="OutboxPublishStatus.Unavailable"/> or <see cref="OutboxPublishStatus.Outage"/>
/// that is not charged, the dispatcher logs the text once per reason, so it must hold no secret and no value that changes
/// from message to message or batch to batch. The text of a missing destination may name the destination; the warning is
/// then logged for each one that comes first in a batch. <paramref name="RetryAfter"/> is a hint for
/// <see cref="OutboxPublishStatus.Failed"/>: it replaces the configured delay while attempts remain, and never adds an attempt.
/// </summary>
public readonly record struct OutboxPublishResult(OutboxPublishStatus Status, string? Error = null, TimeSpan? RetryAfter = null)
{
    /// <summary>
    /// With <see cref="OutboxPublishStatus.Unavailable"/>: the transport answered that nothing takes this message (no queue
    /// bound, no topic, no stream, or a destination closed to this client), while the publisher's other messages may go to
    /// other destinations that work. A publisher with one destination does not set it: then nothing behind the row could be
    /// sent either, which is an outage. The dispatcher does one of three things with such a row. In the fresh lane it charges
    /// it when another message of the batch was published or <c>ChargeUnavailableAfter</c> has passed; otherwise it defers
    /// it (puts it off without spending a retry) when such rows and unknown types fill at least half of a full read, or
    /// releases it, and in both cases the batch counts as an outage. In the due lane it charges a row whose retry count is
    /// above zero and defers one that was never charged.
    /// </summary>
    public bool DestinationMissing { get; init; }

    public static OutboxPublishResult Published => new(OutboxPublishStatus.Published);
    public static OutboxPublishResult Failed(string error, TimeSpan? retryAfter = null) => new(OutboxPublishStatus.Failed, error, retryAfter);
    public static OutboxPublishResult Rejected(string error) => new(OutboxPublishStatus.Rejected, error);
    public static OutboxPublishResult Unavailable(string error) => new(OutboxPublishStatus.Unavailable, error);
    /// <summary><see cref="OutboxPublishStatus.Unavailable"/> with <see cref="DestinationMissing"/>.</summary>
    public static OutboxPublishResult MissingDestination(string error) => new(OutboxPublishStatus.Unavailable, error) { DestinationMissing = true };
    public static OutboxPublishResult Outage(string? error = null) => new(OutboxPublishStatus.Outage, error);
    public static OutboxPublishResult Interrupted(string? error = null) => new(OutboxPublishStatus.Interrupted, error);
    public static OutboxPublishResult NotSent => new(OutboxPublishStatus.NotSent);
    public static OutboxPublishResult UnknownType => new(OutboxPublishStatus.UnknownType);
    public static OutboxPublishResult NoAnswer => new(OutboxPublishStatus.NoAnswer);
}
