using System.Runtime.CompilerServices;
using System.Text;

namespace Princz.Outbox.Transport.Wolverine;

/// <summary>Publishes stored JSON through a validated inline Wolverine RabbitMQ endpoint.</summary>
public sealed class WolverineOutboxPublisher : IOutboxPublisher
{
    private static readonly OutboxPublishResult NotReady = OutboxPublishResult.Outage("The Wolverine outbox startup check has not passed.");
    private readonly WolverineOutboxGuard _guard;

    internal WolverineOutboxPublisher(WolverineOutboxGuard guard) => _guard = guard;

    /// <summary>
    /// Waits for the endpoint to confirm the send. Cancellation ends the wait, while Wolverine may still finish the send.
    /// </summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public async ValueTask<OutboxPublishResult> PublishAsync(OutboxStoredMessage message, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (_guard.ValidatedRoutes is not { } routes) return NotReady;
        if (!MessageTypeHelper.TryGetTypeFromId(message.TypeId, out var type)) return OutboxPublishResult.UnknownType;
        var route = routes.ByType.GetValueOrDefault(type) ?? routes.Default;
        if (route is null) return OutboxPublishResult.UnknownType;
        if (message.Format != OutboxContentFormat.Json || message.Encoding != OutboxContentEncoding.None)
            return OutboxPublishResult.Rejected($"Wolverine needs plain JSON. Type id {message.TypeId} is stored as {message.Format} with encoding {message.Encoding}.");

        Task? send = null;
        try
        {
            var id = message.Id;
            var correlation = message.CorrelationId?.ToString("D");
            var parent = message.TraceParent.IsEmpty ? null : Encoding.ASCII.GetString(message.TraceParent.Span);
            // Wolverine can own the array after this method is canceled, so it must never see the batch slab.
            send = route.Endpoint.SendRawMessageAsync(message.Content.ToArray(), type, envelope =>
            {
                envelope.Id = id;
                envelope.CorrelationId = correlation;
                // Wolverine overwrites ParentId after this callback. The scoped metadata rule restores it before sending.
                if (parent is not null) envelope.Headers[WolverineOutboxGuard.StoredParentHeader] = parent;
            }).AsTask();
            await send.WaitAsync(ct);
            return OutboxPublishResult.Published;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            if (send is not null)
            {
                _ = send.ContinueWith(static task => { _ = task.Exception; }, CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
            throw;
        }
        catch (Exception ex)
        {
            var error = OutboxErrorText.Describe(ex);
            return _guard.IsDisconnected(route.Uri) ? OutboxPublishResult.Unavailable(error) : OutboxPublishResult.Failed(error);
        }
    }
}
