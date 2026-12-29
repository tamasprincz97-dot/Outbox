using System.Runtime.CompilerServices;
using System.Text;
using Princz.Outbox.Threading;
using RabbitMQ.Client;
using RabbitMQ.Client.Exceptions;
using Wolverine;

namespace Princz.Outbox.Transport.Wolverine;

/// <summary>Publishes stored JSON through a validated inline Wolverine RabbitMQ endpoint.</summary>
public sealed class WolverineOutboxPublisher : IOutboxPublisher
{
    private static readonly OutboxPublishResult NotReady = OutboxPublishResult.Outage("The Wolverine outbox startup check has not passed.");
    // The traceparent of the message being sent on this thread, keyed by its envelope id (see WolverineOutboxGuard).
    [ThreadStatic] private static (Guid Id, string? Parent) t_storedParent;
    private readonly WolverineOutboxGuard _guard;

    internal WolverineOutboxPublisher(WolverineOutboxGuard guard) => _guard = guard;

    internal static (Guid Id, string? Parent) StoredParent => t_storedParent;

    /// <summary>
    /// Waits for the endpoint to confirm the send. Cancellation ends the wait, while Wolverine may still finish the send.
    /// </summary>
    [AsyncMethodBuilder(typeof(SharedPoolValueTaskMethodBuilder<>))]
    public async ValueTask<OutboxPublishResult> PublishAsync(OutboxStoredMessage message, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (_guard.ValidatedRoutes is not { } routes) return NotReady;
        if (!MessageTypeHelper.TryGetTypeFromId(message.TypeId, out var type)) return OutboxPublishResult.UnknownType;
        var route = routes.ByType.GetValueOrDefault(type) ?? routes.Default;
        if (route is null) return OutboxPublishResult.UnknownType;
        if (message.Format != OutboxContentFormat.Json || message.Encoding != OutboxContentEncoding.None)
            return OutboxPublishResult.Rejected($"Wolverine needs plain JSON. Type id {message.TypeId} is stored as {message.Format} with encoding {message.Encoding}.");

        Task? pending = null;
        try
        {
            var send = SendRaw(route, type, message, out var raw);
            // Wolverine's send is Task-backed, so AsTask allocates nothing and WaitAsync adds one promise (N23: 104 B,
            // against 312 B for a ValueTaskSupplement WhenAny). A completed send or an uncancelable token needs neither.
            if (!ct.CanBeCanceled || send.IsCompleted)
            {
                await send;
            }
            else
            {
                pending = send.AsTask();
                await pending.WaitAsync(ct);
            }
            // Wolverine counts a failed try when the endpoint has a sending failure rule. A rule that takes the failure makes the send
            // return normally, so the count is the only sign of it.
            if (raw.Envelope is { SendAttempts: > 0 }) return Hidden(route);
            // The other way to return normally without a send is to never reach the sender: a stopping Wolverine does that.
            if (raw.ReachedTheSender) return OutboxPublishResult.Published;
            return _guard.IsStopping ? OutboxPublishResult.NotSent : OutboxPublishResult.Failed(
                $"Wolverine reported a send to {route.Uri} as done, but its RabbitMQ sender never got the message. An outgoing rule or another extension of this host took it.");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // The send may still fault after the wait ended; observe it so the fault is not reported as unobserved.
            _ = pending?.ContinueWith(static task => { _ = task.Exception; }, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            throw;
        }
        catch (Exception ex)
        {
            var error = OutboxErrorText.Describe(ex);
            return ex is ScheduledSendException ? OutboxPublishResult.Failed(error) : Failure(route, error, IsNotFound(ex));
        }
    }

    /// <summary>A failed send is the message's own failure only while Wolverine runs and has its connection.</summary>
    private OutboxPublishResult Failure(WolverineOutboxGuard.Route route, string error) => Failure(route, error, notFound: false);

    /// <summary>
    /// With <paramref name="notFound"/> (reply code 404: the exchange is missing) a missing destination. Asked before the
    /// connection, because Wolverine reports the endpoint as disconnected after a 404.
    /// </summary>
    private OutboxPublishResult Failure(WolverineOutboxGuard.Route route, string error, bool notFound) =>
        _guard.IsStopping ? OutboxPublishResult.Outage(error)
        : notFound ? OutboxPublishResult.MissingDestination(error)
        : _guard.IsDisconnected(route.Uri) ? OutboxPublishResult.Unavailable(error)
        : OutboxPublishResult.Failed(error);

    /// <summary>Whether RabbitMQ closed the channel with reply code 404, anywhere in the exception's chain.</summary>
    internal static bool IsNotFound(Exception? ex)
    {
        for (; ex is not null; ex = ex.InnerException)
            if (ex is OperationInterruptedException { ShutdownReason.ReplyCode: Constants.NotFound }) return true;
        return false;
    }

    private OutboxPublishResult Hidden(WolverineOutboxGuard.Route route) => Failure(route,
        $"A send to the Wolverine endpoint {route.Uri} failed at least once, and a sending failure rule of this host can hide "
        + $"how it ended ({route.FailureRules ?? "added after the start"}). The event may have arrived, so check before sending it again.");

    /// <summary>A rule of the host is at fault, whatever the state of the connection, which may not even be open yet.</summary>
    internal sealed class ScheduledSendException(string message) : InvalidOperationException(message);

    /// <summary>What one send writes on its envelope, and the envelope itself once Wolverine has called back.</summary>
    internal sealed class RawSend(Guid id, string? correlationId, IReadOnlyList<KeyValuePair<string, object>> headers)
    {
        public Envelope? Envelope { get; private set; }

        /// <summary>Whether <see cref="OutboxEnvelopeMapper"/> has marked the envelope.</summary>
        public bool ReachedTheSender => Envelope?.RoutingInformation is OutboxEnvelopeMapper.Reached;

        /// <exception cref="ScheduledSendException">An outgoing rule has scheduled the message for later.</exception>
        public void Configure(Envelope envelope)
        {
            // Wolverine calls this after the outgoing rules and before it routes the envelope. RabbitMQ has no scheduled send, so
            // Wolverine would keep the message in a local queue and return: the row would count as published with nothing sent.
            if (envelope.IsScheduledForLater(DateTimeOffset.UtcNow))
                throw new ScheduledSendException("An outgoing rule of this Wolverine host schedules the message for later (ScheduleDelayed, "
                    + "ScheduleAt or ScheduledTime). The outbox needs the broker's confirmation now, so nothing was sent. Remove the rule for this message type.");
            envelope.Id = id;
            envelope.CorrelationId = correlationId;
            if (headers.Count > 0) OutboxEnvelopeMapper.SendHeaders(envelope, headers);
            Envelope = envelope;
        }
    }

    internal static ValueTask SendRaw(WolverineOutboxGuard.Route route, Type type, in OutboxStoredMessage message, out RawSend raw)
    {
        // Also the key of the stored parent, which is matched by the envelope id.
        var id = message.WireId;
        raw = new RawSend(id, message.CorrelationId?.ToString("D"), message.ReadHeaders());
        var previousParent = t_storedParent;
        try
        {
            t_storedParent = (id, message.TraceParent.IsEmpty ? null : Encoding.ASCII.GetString(message.TraceParent.Span));
            // Wolverine owns the payload even if the caller cancels its wait. The callback owns its values, so the
            // envelope gets this message's id whenever Wolverine calls it; the id is the consumer's dedup key.
            return route.Endpoint.SendRawMessageAsync(message.Content.ToArray(), type, raw.Configure);
        }
        finally
        {
            // The stored parent is matched by envelope id in WolverineOutboxGuard, so a late callback sends no parent.
            // Restore the prior value in case an outgoing rule published again on this thread.
            t_storedParent = previousParent;
        }
    }
}
