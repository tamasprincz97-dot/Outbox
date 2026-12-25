using RabbitMQ.AMQP.Client;
using RabbitMQ.AMQP.Client.Impl;

namespace Princz.Outbox.Transport.RabbitMqAmqp10;

/// <summary>Turns what the broker, or the client, answered for one message into an <see cref="OutboxPublishResult"/>. Pure.</summary>
internal static class Amqp10Outcomes
{
    // The reasons RabbitMQ 4.3 and later give with a rejection by a queue.
    private const string ReasonQueueFull = "maxlen";
    private const string ReasonQueueUnavailable = "unavailable";
    // Error conditions of AMQP 1.0. A condition under amqp:link: comes with a detach: the link is gone.
    private const string LinkPrefix = "amqp:link:";
    private const string MessageSizeExceeded = "amqp:link:message-size-exceeded";
    private const string NotFound = "amqp:not-found";
    private const string UnauthorizedAccess = "amqp:unauthorized-access";
    // What RabbitMQ detaches the link of a deleted queue with.
    private const string ResourceDeleted = "amqp:resource-deleted";
    private const string InternalError = "amqp:internal-error";
    private const string ConnectionPrefix = "amqp:connection:";

    // The client reports the same outcome for a delivery still queued on a link that is closed, this publisher's own close included.
    private const string ReleasedText =
        "The message was released: no queue is bound for it, or its link was closed before the broker answered.";
    private static readonly OutboxPublishResult Released = OutboxPublishResult.Unavailable(ReleasedText);
    private static readonly OutboxPublishResult ReleasedMissingDestination = OutboxPublishResult.MissingDestination(ReleasedText);

    /// <summary>
    /// The result of one outcome. <paramref name="alone"/>: the message was sent through <c>PublishAloneAsync</c>, so a
    /// link error is its own. <paramref name="open"/>: the connection and the link both report open.
    /// <paramref name="onlyTarget"/>: the publisher sends everything to this link's target, so without it no message can
    /// be sent. <paramref name="linkDead"/>: the link must be replaced before the next send.
    /// <paramref name="abandonedBeside"/>: a message alone was sent while a send that passed its deadline was still with the
    /// client on the same connection, so a link error may be that send's. <paramref name="manyDestinations"/>: the routing
    /// key depends on the type, or wire formats are set, so a release on an open link is this message's missing destination.
    /// </summary>
    internal static OutboxPublishResult Classify(PublishOutcome outcome, bool alone, bool open, bool onlyTarget,
        TimeSpan? queueFullRetryDelay, out bool linkDead, Amqp10WireFormat? destination = null, bool connectionOpen = true,
        bool abandonedBeside = false, bool manyDestinations = false)
    {
        linkDead = false;
        switch (outcome.State)
        {
            case OutcomeState.Accepted:
                return OutboxPublishResult.Published;
            // As with a basic.return on AMQP 0.9.1, the dispatcher charges a release only when another message of the batch was
            // published. With a fixed exchange and routing key a missing binding releases every message; with several
            // destinations the others may be bound, so the dispatcher puts such rows off instead of letting them block.
            // A link the publisher closed because its connection went down or was replaced releases what it still held:
            // the connection's fault, not the message's.
            case OutcomeState.Released:
                if (!open) return OutboxPublishResult.Outage("The AMQP connection or sender closed before the broker answered.");
                if (destination is not null) return destination.Missing("No queue is bound for the formatted message.");
                return manyDestinations ? ReleasedMissingDestination : Released;
        }
        // A queue's own refusal says nothing about the link or the broker.
        switch (outcome.Exception?.Reason)
        {
            case ReasonQueueFull:
                return OutboxPublishResult.Failed($"Queue '{outcome.Exception.RejectedBy}' is full (maxlen).", queueFullRetryDelay);
            case ReasonQueueUnavailable:
                return OutboxPublishResult.Unavailable($"Queue '{outcome.Exception.RejectedBy}' is unavailable.");
        }
        var text = Describe(outcome.Error);
        var code = outcome.Error?.ErrorCode ?? string.Empty;
        if (destination is not null && connectionOpen && IsTargetGone(code))
        {
            linkDead = true;
            return destination.Missing(text);
        }
        // No message can be sent, whatever the broker said about this one, so this must not charge it. The broker's answer
        // that a message is over its size limit is the exception: it is about the message, also when another send has closed
        // the connection meanwhile to replace the session that this answer ended.
        if (!open && !(code == MessageSizeExceeded && outcome.Exception is not null)) return OutboxPublishResult.Outage(text);
        if (IsTargetGone(code))
        {
            linkDead = true;
            return TargetGone(text, onlyTarget);
        }
        // The client refused the send itself: the broker detached the link earlier, and the client goes on reporting it
        // open and answers every send with the link's old error. An answer of the broker comes with an exception; this
        // one has none. The message was not sent, so the error is not its own, whatever its code.
        if (Refused(outcome))
        {
            linkDead = true;
            // Alone there is nobody to republish it; Unavailable is charged only when the broker took another
            // message of the batch or the message already waits for a retry.
            return alone ? OutboxPublishResult.Unavailable(text) : OutboxPublishResult.Interrupted(text);
        }
        if (code.StartsWith(LinkPrefix, StringComparison.Ordinal))
        {
            linkDead = true;
            // A link error cannot name its culprit: every message on the link gets it. Alone, it is this message's own, and
            // a message over the broker's size limit can never succeed, while each retry would close another link.
            if (!alone) return OutboxPublishResult.Interrupted(text);
            // A send that passed its deadline is not counted as in flight, and its link error reaches this message too.
            if (abandonedBeside) return OutboxPublishResult.Outage(text);
            return code == MessageSizeExceeded ? OutboxPublishResult.Rejected(text) : OutboxPublishResult.Failed(text);
        }
        // What messages in flight get when the broker closes the connection.
        if (code == InternalError || code.StartsWith(ConnectionPrefix, StringComparison.Ordinal)) return OutboxPublishResult.Outage(text);
        return OutboxPublishResult.Failed(text);
    }

    /// <summary>
    /// Whether the client refused the send itself, with the old error of a link the broker detached or whose session ended:
    /// the message was not sent. An answer of the broker comes with an exception.
    /// </summary>
    internal static bool Refused(PublishOutcome outcome) => outcome is { Error: not null, Exception: null };

    /// <summary>The result of an exception that is not a cancellation. <paramref name="open"/> as for an outcome.</summary>
    internal static OutboxPublishResult Classify(Exception error, bool open) =>
        // The client throws this while it reconnects, sometimes before the states say so.
        error is AmqpNotOpenException || !open
            ? OutboxPublishResult.Outage(OutboxErrorText.Describe(error))
            : OutboxPublishResult.Failed(OutboxErrorText.Describe(error));

    /// <summary>Whether the code says that the link's target does not exist, or is closed to this user.</summary>
    private static bool IsTargetGone(string code) => code is NotFound or UnauthorizedAccess or ResourceDeleted;

    // Conditions a broker refuses one link's attach with: the session is fine, so replacing the connection would not help.
    private static readonly string[] LinkFaults =
    [
        "amqp:resource-limit-exceeded", "amqp:precondition-failed", "amqp:invalid-field", "amqp:not-allowed",
        "amqp:not-implemented", "amqp:resource-locked",
    ];

    /// <summary>
    /// Whether a failed link open may mean that the session has ended, so that only a new connection opens links again.
    /// RabbitMQ 4.4 names no condition for an open on a session it ended (the text is the reason it ended it); a refused
    /// attach names its condition, and a missing target is <see cref="SaysTargetGone"/>.
    /// </summary>
    internal static bool MayMeanTheSessionEnded(string text) => !SaysTargetGone(text)
        && !Array.Exists(LinkFaults, fault => text.Contains(fault, StringComparison.Ordinal));

    /// <summary>Whether the text of a failed link open names a code of <see cref="IsTargetGone"/>; the client gives no code.</summary>
    internal static bool SaysTargetGone(string text) => text.Contains(NotFound, StringComparison.Ordinal)
        || text.Contains(UnauthorizedAccess, StringComparison.Ordinal) || text.Contains(ResourceDeleted, StringComparison.Ordinal);

    /// <summary>
    /// A link whose target is gone. With one target no message can be sent: an outage. With several (a routing key per type,
    /// or wire formats) it is that target's own trouble: a missing destination.
    /// </summary>
    internal static OutboxPublishResult TargetGone(string text, bool onlyTarget) =>
        onlyTarget ? OutboxPublishResult.Outage(text) : OutboxPublishResult.MissingDestination(text);

    /// <summary><c>"{code}: {description}"</c>, cut to the length a row stores.</summary>
    private static string Describe(Error? error)
    {
        if (error is null) return "The broker rejected the message.";
        var text = string.IsNullOrEmpty(error.Description) ? error.ErrorCode ?? string.Empty : $"{error.ErrorCode}: {error.Description}";
        return OutboxErrorText.Cap(text);
    }
}
