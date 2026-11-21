using System.Runtime.CompilerServices;
using Princz.Outbox.Outbox.Storage;
using Princz.Outbox.Utils;

namespace Princz.Outbox.Outbox.BackgroundService;

/// <summary>Coordinates publishing across batches in one dispatch wave or drain.</summary>
internal sealed class OutboxPublishConcurrency(int parallelism) : IDisposable
{
    private readonly SemaphoreSlim _publishSlots = new(parallelism, parallelism);
    private readonly SemaphoreSlim _isolatedPublish = new(1, 1);

    internal int Parallelism => parallelism;

    internal ValueTask PublishAsync(IOutboxPublisher publisher, OutboxStoredMessage message, bool isolated, CancellationToken ct) =>
        isolated ? PublishIsolatedAsync(publisher, message, ct) : PublishWithSlotAsync(publisher, message, ct);

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private async ValueTask PublishWithSlotAsync(IOutboxPublisher publisher, OutboxStoredMessage message, CancellationToken ct)
    {
        try
        {
            await _publishSlots.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex)
        {
            OutboxThrowHelper.ThrowPublishDeferred(ex);
        }

        try
        {
            await publisher.PublishAsync(message, ct).ConfigureAwait(false);
        }
        finally
        {
            _publishSlots.Release();
        }
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private async ValueTask PublishIsolatedAsync(IOutboxPublisher publisher, OutboxStoredMessage message, CancellationToken ct)
    {
        // Only one isolated publish may collect permits, or two could each hold a subset and wait for the rest.
        var ownsIsolation = false;
        var acquiredSlots = 0;
        try
        {
            try
            {
                await _isolatedPublish.WaitAsync(ct).ConfigureAwait(false);
                ownsIsolation = true;
                for (; acquiredSlots < parallelism; acquiredSlots++)
                    await _publishSlots.WaitAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException ex)
            {
                OutboxThrowHelper.ThrowPublishDeferred(ex);
            }

            await publisher.PublishIsolatedAsync(message, ct).ConfigureAwait(false);
        }
        finally
        {
            if (acquiredSlots > 0)
                _publishSlots.Release(acquiredSlots);

            if (ownsIsolation)
                _isolatedPublish.Release();
        }
    }

    public void Dispose()
    {
        _isolatedPublish.Dispose();
        _publishSlots.Dispose();
    }
}
