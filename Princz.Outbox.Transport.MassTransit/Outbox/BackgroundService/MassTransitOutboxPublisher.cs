using CommunityToolkit.Diagnostics;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using MassTransit;
using Princz.Outbox.Threading;

namespace Princz.Outbox.Transport.MassTransit;

/// <summary>
/// Preserves MassTransit's normal message serialization and transport contract. The message carries the outside id, else the row id, as its
/// message id, a stored correlation id, and a stored traceparent as the trace a MassTransit consumer continues. While the
/// broker is down the bus retries the send itself, so a publish waits until <c>ct</c> ends it and throws
/// <see cref="OperationCanceledException"/>, which the dispatcher counts as <see cref="OutboxPublishStatus.Unavailable"/>.
/// A fresh batch in which nothing was published then counts as an outage and spends no retry, and while it does, so does a
/// batch of the retry lane in the same process. In a batch where another message was published, and on the retry lane of an
/// instance whose fresh lane reads nothing (also because another instance holds the fresh rows), each such message is
/// charged a retry, so a broker outage longer than a message's remaining retry delays dead-letters it there. A retry-lane
/// batch around the start or the end of an outage can be charged too, which dead-letters a message on its last attempt. Any other exception is the message's failure.
/// <para>
/// On RabbitMQ the publish sets <c>Mandatory</c>, so a message that no queue takes comes back as MassTransit's
/// <c>MessageReturnedException</c> and is <see cref="OutboxPublishStatus.Failed"/>: charged, and a dead letter after its last
/// retry. A type with <see cref="MessageTypeHelper.AllowNoSubscribers{T}"/> is published without it. Other transports give no
/// such sign and are published as before.
/// </para>
/// </summary>
public sealed class MassTransitOutboxPublisher(IPublishEndpoint endpoint, IOutboxSerializer serializer) : IOutboxPublisher
{
    /// <summary>The name of the type that MassTransit.RabbitMQ throws for a returned message. Matched by name, so this package
    /// needs no reference to MassTransit.RabbitMQ; a test on RabbitMQ pins it.</summary>
    internal const string ReturnedExceptionName = "MessageReturnedException";

    // As many as the AMQP 1.0 publisher leaves on a link. The bus holds each one until the broker is back and then sends it.
    internal const int MaxAbandonedSends = 128;
    private static readonly OutboxPublishResult Stalled = OutboxPublishResult.Unavailable(
        "Too many earlier sends passed their deadline and are still with the MassTransit bus.");
    private int _abandoned;

    [AsyncMethodBuilder(typeof(SharedPoolValueTaskMethodBuilder<>))]
    public async ValueTask<OutboxPublishResult> PublishAsync(OutboxStoredMessage message, CancellationToken ct = default)
    {
        if (!MessageTypeHelper.TryGetTypeFromId(message.TypeId, out var type)) return OutboxPublishResult.UnknownType;
        if (Volatile.Read(ref _abandoned) >= MaxAbandonedSends) return Stalled;
        var payload = serializer.DeserializeMemory(message.Content, type, message.Format, message.Encoding)
            ?? ThrowHelper.ThrowInvalidOperationException<object>($"Outbox message {message.Id} deserialized to null.");
        // The stored trace reaches the consumer in one of two ways. Without a listener on MassTransit's source, the header
        // the pipe sets is the one sent. With a listener, MassTransit replaces that header with its own send activity, and
        // that activity takes its trace from the current one. A malformed traceparent is left out, as the dispatcher does.
        string? traceParent = null;
        Activity? parent = null;
        if (TraceParentUtf8.TryParse(message.TraceParent.Span, out var trace))
        {
            // The text is made here: the row's memory belongs to its batch, and the pipe may run after an await.
            traceParent = Encoding.ASCII.GetString(message.TraceParent.Span);
            // ponytail: this activity has no source, so no exporter sees it and MassTransit's send span names a parent span
            // that no backend has (the trace id is right). Create it from the outbox's ActivitySource when that gap matters.
            parent = new Activity("outbox.publish").SetParentId(trace.TraceId, trace.SpanId, trace.TraceFlags).Start();
        }
        Task? send = null;
        // Stopping it puts back the activity that was current before, also when the publish throws.
        try
        {
            using (parent)
            {
                send = endpoint.Publish(payload, type, new MessageIdPipe(message.WireId, message.CorrelationId, traceParent,
                    !MessageTypeHelper.AllowsNoSubscribers(message.TypeId), message.ReadHeaders(),
                    StoredId(OutboxWireValue.StoredConversationId, message), StoredId(OutboxWireValue.InitiatorId, message)), ct);
                // MassTransit declares a type's topology at its first publish, and that step can ignore the token when the broker
                // stops in the middle of it. The dispatcher's timeout must still end the wait.
                await send.WaitAsync(ct);
            }
        }
        catch (OperationCanceledException) when (send is not null)
        {
            // It counts until it ends. It may still fault then; observe it so the fault is not reported as unobserved.
            Interlocked.Increment(ref _abandoned);
            _ = send.ContinueWith((task, _) =>
            {
                _ = task.Exception;
                Interlocked.Decrement(ref _abandoned);
            }, null, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            throw;
        }
        catch (Exception ex) when (ex.GetType().Name == ReturnedExceptionName)
        {
            // RabbitMQ answered that no queue takes this message: its own failure (W7).
            return OutboxPublishResult.Failed(OutboxErrorText.Describe("RabbitMQ returned the message: no queue is bound for it. ", ex));
        }
        return OutboxPublishResult.Published;
    }

    private static Guid? StoredId(OutboxWireValue value, in OutboxStoredMessage message) =>
        message.Metadata.IsEmpty || OutboxWireText.StoredId(value, message) is not { } id ? null : Guid.Parse(id);

    /// <summary>Sends the outside id of the row, else the row id, as MassTransit's message id, which is the consumer's inbox key;
    /// a stored correlation id as MassTransit's correlation id, and a stored traceparent as the header a MassTransit consumer
    /// continues its trace from. The application's headers go through MassTransit, which puts them into the envelope and on the
    /// broker, and a stored conversation and initiator id replace the ones MassTransit would make.
    /// With <paramref name="mandatory"/> on RabbitMQ it sets <c>Mandatory</c>.</summary>
    private sealed class MessageIdPipe(Guid id, Guid? correlationId, string? traceParent, bool mandatory,
        IReadOnlyList<KeyValuePair<string, object>> headers, Guid? conversationId, Guid? initiatorId) : IPipe<PublishContext>
    {
        public Task Send(PublishContext context)
        {
            context.MessageId = id;
            // Only RabbitMQ answers it; the other transports stay as they were.
            if (mandatory && context.DestinationAddress?.Scheme is "rabbitmq" or "rabbitmqs") context.Mandatory = true;
            if (correlationId is not null) context.CorrelationId = correlationId;
            if (conversationId is not null) context.ConversationId = conversationId;
            if (initiatorId is not null) context.InitiatorId = initiatorId;
            for (var i = 0; i < headers.Count; i++) context.Headers.Set(headers[i].Key, headers[i].Value);
            if (traceParent is not null) context.Headers.Set("MT-Activity-Id", traceParent);
            return Task.CompletedTask;
        }

        public void Probe(ProbeContext context) { }
    }
}

