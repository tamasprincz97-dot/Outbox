namespace Princz.Outbox.Transport.MassTransit;

/// <summary>
/// An ordinary message (one without <see cref="IOutboxEvent"/>) reached the inbox without an id that stays the same for all
/// its deliveries, so the inbox cannot recognise its next delivery and refuses it before any database work.
/// </summary>
/// <remarks>
/// A redelivery that gives the message a new message id would make up a key the inbox then accepts, and each delivery of the
/// same bytes would run the effect again. So an endpoint with <c>UseScheduledRedelivery</c>, or with
/// <c>UseDelayedRedelivery</c> and <c>ReplaceMessageId</c>, must ignore this exception: <c>r.Ignore&lt;InboxMessageIdMissingException&gt;()</c>.
/// The message then goes to the error queue.
/// </remarks>
public sealed class InboxMessageIdMissingException : ArgumentException
{
    /// <summary>Creates the exception with the text that names the cause.</summary>
    public InboxMessageIdMissingException()
        : base("The message has no id that stays the same for its deliveries: MassTransit's message id and the MT-OriginalMessageId " +
            "header are both missing, or the message is a redelivery that got a new message id without MT-OriginalMessageId. " +
            "Send it with a message id, and let redelivery ignore InboxMessageIdMissingException.", "context")
    {
    }
}
