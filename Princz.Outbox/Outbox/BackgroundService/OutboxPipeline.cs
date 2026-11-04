using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Princz.Outbox.Outbox.Options;
using Princz.Outbox.Outbox.Storage;

namespace Princz.Outbox.Outbox.BackgroundService;

/// <summary>
/// Overlaps a bounded number of claim/publish/complete cycles, each with its own DI scope.
/// A shared gate caps total broker publications. Payload ownership and renewal stay with each cycle.
/// Single-dispatcher stores cannot run overlapping cycles.
/// </summary>
public sealed class OutboxPipeline(IServiceScopeFactory scopeFactory, IOptions<OutboxOptions> options)
{
    public async Task<OutboxDispatchResult> DispatchAsync(string instanceId, CancellationToken ct = default)
    {
        var settings = options.Value;
        if (settings.ConcurrentBatches is < 1 or > 4) throw new InvalidOperationException("ConcurrentBatches must be between 1 and 4.");
        using var gate = new SemaphoreSlim(settings.OutboxProcessorMaxParalleism);
        using var isolation = new SemaphoreSlim(1);
        var tasks = new Task<OutboxDispatchResult>[settings.ConcurrentBatches];
        for (var i = 0; i < tasks.Length; i++) tasks[i] = RunBatchAsync(instanceId, gate, isolation, ct);
        var results = await Task.WhenAll(tasks).ConfigureAwait(false);
        return new OutboxDispatchResult(results.Sum(r => r.Acquired), results.Sum(r => r.Published),
            results.Sum(r => r.Acknowledged), results.Sum(r => r.Retried), results.Sum(r => r.LostClaims),
            results.Sum(r => r.Released), results.Any(r => r.PublisherUnavailable));
    }

    private async Task<OutboxDispatchResult> RunBatchAsync(string instanceId, SemaphoreSlim gate, SemaphoreSlim isolation, CancellationToken ct)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var store = services.GetRequiredService<IOutboxStore>();
        if (store is NpgsqlSingleDispatcherOutboxStore && options.Value.ConcurrentBatches > 1)
            throw new InvalidOperationException("Single-dispatcher mode requires ConcurrentBatches=1.");
        var publisher = new LimitedPublisher(services.GetRequiredService<IOutboxPublisher>(), gate, isolation, options.Value.OutboxProcessorMaxParalleism);
        var dispatcher = new OutboxDispatcher(store, publisher, options,
            services.GetRequiredService<ILogger<OutboxDispatcher>>(), services.GetService<OutboxCommittedBatchQueue>());
        return await dispatcher.DispatchAsync(instanceId, ct).ConfigureAwait(false);
    }

    private sealed class LimitedPublisher(IOutboxPublisher inner, SemaphoreSlim gate, SemaphoreSlim isolation, int parallelism) : IOutboxPublisher
    {
        public async ValueTask PublishAsync(OutboxLeasedMessage message, CancellationToken ct = default)
        {
            try { await gate.WaitAsync(ct).ConfigureAwait(false); }
            catch (OperationCanceledException ex) { throw new OutboxPublishDeferredException(ex); }
            try { await inner.PublishAsync(message, ct).ConfigureAwait(false); }
            finally { gate.Release(); }
        }

        public async ValueTask PublishIsolatedAsync(OutboxLeasedMessage message, CancellationToken ct = default)
        {
            var acquired = 0;
            var isolated = false;
            try
            {
                try
                {
                    await isolation.WaitAsync(ct).ConfigureAwait(false);
                    isolated = true;
                    for (; acquired < parallelism; acquired++) await gate.WaitAsync(ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException ex) { throw new OutboxPublishDeferredException(ex); }
                await inner.PublishIsolatedAsync(message, ct).ConfigureAwait(false);
            }
            finally
            {
                if (acquired > 0) gate.Release(acquired);
                if (isolated) isolation.Release();
            }
        }
    }
}
