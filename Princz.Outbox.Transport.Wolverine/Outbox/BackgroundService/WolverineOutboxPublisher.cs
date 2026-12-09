using System.Runtime.CompilerServices;
using System.Text;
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
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    [RuntimeAsyncMethodGeneration(OutboxAsyncLowering.PooledRuntimeAsync)]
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
            var send = SendRaw(route, type, message);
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
            return OutboxPublishResult.Published;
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
            return _guard.IsDisconnected(route.Uri) ? OutboxPublishResult.Unavailable(error) : OutboxPublishResult.Failed(error);
        }
    }

    internal static ValueTask SendRaw(WolverineOutboxGuard.Route route, Type type, in OutboxStoredMessage message)
    {
        var id = message.Id;
        var correlationId = message.CorrelationId?.ToString("D");
        var previousParent = t_storedParent;
        try
        {
            t_storedParent = (id, message.TraceParent.IsEmpty ? null : Encoding.ASCII.GetString(message.TraceParent.Span));
            // Wolverine owns the payload even if the caller cancels its wait. The callback owns its values, so the
            // envelope gets this message's id whenever Wolverine calls it; the id is the consumer's dedup key.
            return route.Endpoint.SendRawMessageAsync(message.Content.ToArray(), type, envelope =>
            {
                envelope.Id = id;
                envelope.CorrelationId = correlationId;
            });
        }
        finally
        {
            // The stored parent is matched by envelope id in WolverineOutboxGuard, so a late callback sends no parent.
            // Restore the prior value in case an outgoing rule published again on this thread.
            t_storedParent = previousParent;
        }
    }
}
