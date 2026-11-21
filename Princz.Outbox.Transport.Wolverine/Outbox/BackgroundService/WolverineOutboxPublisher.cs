using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Threading.Tasks.Sources;
using Microsoft.Extensions.ObjectPool;
using ValueTaskSupplement;
using Wolverine;

namespace Princz.Outbox.Transport.Wolverine;

/// <summary>Publishes stored JSON through a validated inline Wolverine RabbitMQ endpoint.</summary>
public sealed class WolverineOutboxPublisher : IOutboxPublisher
{
    private static readonly OutboxPublishResult NotReady = OutboxPublishResult.Outage("The Wolverine outbox startup check has not passed.");
    private static readonly ObjectPool<SendMetadata> MetadataPool = ObjectPool.Create<SendMetadata>();
    [ThreadStatic] private static string? t_storedParent;
    private readonly WolverineOutboxGuard _guard;

    internal WolverineOutboxPublisher(WolverineOutboxGuard guard) => _guard = guard;

    internal static string? StoredParent => t_storedParent;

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

        try
        {
            await WithCancellation(SendRaw(route, type, message), ct);
            return OutboxPublishResult.Published;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            var error = OutboxErrorText.Describe(ex);
            return _guard.IsDisconnected(route.Uri) ? OutboxPublishResult.Unavailable(error) : OutboxPublishResult.Failed(error);
        }
    }

    private static ValueTask WithCancellation(ValueTask send, CancellationToken ct) =>
        ct.CanBeCanceled && !send.IsCompleted ? WaitForSendAsync(send, ct) : send;

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private static async ValueTask WaitForSendAsync(ValueTask send, CancellationToken ct)
    {
        var cancellation = new CancellationSignal();
        // ! This call always passes a CancellationSignal as callback state.
        var registration = ct.UnsafeRegister(static state => ((CancellationSignal)state!).Complete(), cancellation);
        try
        {
            var (winner, failure, _) = await ValueTaskEx.WhenAny(ObserveSendAsync(send), cancellation.WaitAsync());
            if (winner == 1) ct.ThrowIfCancellationRequested();
            if (failure is not null) ExceptionDispatchInfo.Throw(failure);
        }
        finally
        {
            // The signal belongs to this send, so a callback already in flight can finish after unregistration.
            registration.Unregister();
        }
    }

    // WhenAny observes both operations. Report faults as values so a late send fault cannot overwrite cancellation.
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private static async ValueTask<Exception?> ObserveSendAsync(ValueTask send)
    {
        try
        {
            await send;
            return null;
        }
        catch (Exception ex)
        {
            return ex;
        }
    }

    private static ValueTask SendRaw(WolverineOutboxGuard.Route route, Type type, in OutboxStoredMessage message)
    {
        var metadata = MetadataPool.Get();
        var previousParent = t_storedParent;
        try
        {
            metadata.Id = message.Id;
            metadata.CorrelationId = message.CorrelationId?.ToString("D");
            t_storedParent = message.TraceParent.IsEmpty ? null : Encoding.ASCII.GetString(message.TraceParent.Span);
            // Wolverine owns the payload even if the caller cancels its wait.
            return route.Endpoint.SendRawMessageAsync(message.Content.ToArray(), type, metadata.Configure);
        }
        finally
        {
            // Wolverine 6.59.1 invokes Configure and the bus metadata rules before its first await.
            // Restore the prior value in case an outgoing rule published again on this thread.
            t_storedParent = previousParent;
            MetadataPool.Return(metadata);
        }
    }

    private sealed class SendMetadata : IResettable
    {
        internal Guid Id;
        internal string? CorrelationId;

        private Action<Envelope>? _configure;

        internal Action<Envelope> Configure => _configure ??= Apply;

        private void Apply(Envelope envelope)
        {
            envelope.Id = Id;
            envelope.CorrelationId = CorrelationId;
        }

        public bool TryReset()
        {
            CorrelationId = null;
            return true;
        }
    }

    private sealed class CancellationSignal : IValueTaskSource<bool>
    {
        private ManualResetValueTaskSourceCore<bool> _core = new();

        internal ValueTask<bool> WaitAsync() => new(this, _core.Version);

        internal void Complete() => _core.SetResult(true);

        bool IValueTaskSource<bool>.GetResult(short token) => _core.GetResult(token);

        ValueTaskSourceStatus IValueTaskSource<bool>.GetStatus(short token) => _core.GetStatus(token);

        // Settle WhenAny on the cancellation callback. WhenAny schedules the publishing continuation itself.
        void IValueTaskSource<bool>.OnCompleted(Action<object?> continuation, object? state, short token,
            ValueTaskSourceOnCompletedFlags flags) => _core.OnCompleted(continuation, state, token, ValueTaskSourceOnCompletedFlags.None);
    }
}
