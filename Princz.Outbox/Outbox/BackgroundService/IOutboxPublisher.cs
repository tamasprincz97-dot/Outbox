using Princz.Outbox.Outbox.Storage;

namespace Princz.Outbox.Outbox.BackgroundService;

/// <summary>Publishes a stored message and completes only when the transport has accepted the send.</summary>
/// <remarks>
/// A publisher reports every outcome it can classify as an <see cref="OutboxPublishResult"/>; it throws only for bugs and
/// cancellation. An unexpected exception is charged to the message as <see cref="OutboxPublishStatus.Failed"/>, and an
/// <see cref="OperationCanceledException"/> at the publish deadline counts as <see cref="OutboxPublishStatus.Unavailable"/>.
/// A publisher whose messages share a transport resource, so one message can fail others, reports those others as
/// <see cref="OutboxPublishStatus.Interrupted"/>. The dispatcher republishes each of them through
/// <see cref="PublishAloneAsync"/> and charges a retry when that fails too.
/// </remarks>
public interface IOutboxPublisher
{
    ValueTask<OutboxPublishResult> PublishAsync(OutboxStoredMessage message, CancellationToken ct = default);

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
    /// was published, or for a due retry (those rows already failed and may share no batch with a message that publishes);
    /// otherwise the batch counts as an outage and spends no retry.
    /// </summary>
    Unavailable = 3,
    /// <summary>A broker-wide outage that does not depend on the message: released, never charged, and dispatch pauses.</summary>
    Outage = 4,
    /// <summary>Another message broke a shared transport resource; the dispatcher republishes this one alone.</summary>
    Interrupted = 5,
    /// <summary>Held back until the deadline and never sent: released without a retry, and not an outage.</summary>
    NotSent = 6,
    /// <summary>No type is registered for the row's type id (a newer version wrote it): released without a retry and counted
    /// in <c>outbox.unknown_type</c>.</summary>
    UnknownType = 7,
}

/// <summary>
/// What a publisher reports for one message. <paramref name="Error"/> is stored with a charged failure (a generic text
/// replaces a missing one). <paramref name="RetryAfter"/> is a hint for <see cref="OutboxPublishStatus.Failed"/>: it replaces
/// the configured delay while attempts remain, and never adds an attempt.
/// </summary>
public readonly record struct OutboxPublishResult(OutboxPublishStatus Status, string? Error = null, TimeSpan? RetryAfter = null)
{
    public static OutboxPublishResult Published => new(OutboxPublishStatus.Published);
    public static OutboxPublishResult Failed(string error, TimeSpan? retryAfter = null) => new(OutboxPublishStatus.Failed, error, retryAfter);
    public static OutboxPublishResult Rejected(string error) => new(OutboxPublishStatus.Rejected, error);
    public static OutboxPublishResult Unavailable(string error) => new(OutboxPublishStatus.Unavailable, error);
    public static OutboxPublishResult Outage(string? error = null) => new(OutboxPublishStatus.Outage, error);
    public static OutboxPublishResult Interrupted(string? error = null) => new(OutboxPublishStatus.Interrupted, error);
    public static OutboxPublishResult NotSent => new(OutboxPublishStatus.NotSent);
    public static OutboxPublishResult UnknownType => new(OutboxPublishStatus.UnknownType);
}
