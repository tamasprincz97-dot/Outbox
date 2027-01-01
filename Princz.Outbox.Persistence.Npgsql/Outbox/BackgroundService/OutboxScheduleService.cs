using CommunityToolkit.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Princz.Outbox.Persistence.Npgsql;

/// <summary>
/// Puts scheduled messages into the outbox when they are due, and wakes the dispatcher after each move. It asks every
/// <see cref="OutboxOptions.RetryPollInterval"/>, or earlier when the next message that it knows is due. An error pauses it with the
/// delays of the dispatcher and never stops the host.
/// </summary>
internal sealed class OutboxScheduleService(
    IServiceProvider services,
    IOutboxNotifier notifier,
    IOptions<OutboxOptions> options,
    ILogger<OutboxScheduleService> logger) : Microsoft.Extensions.Hosting.BackgroundService
{
    /// <summary>Between two moves while more is due: the dispatcher makes room in that time, and a move stays worth its commit.
    /// Without room it doubles each time, up to 16 times.</summary>
    private static readonly TimeSpan Pace = TimeSpan.FromMilliseconds(20);

    /// <summary>After this time without room, <see cref="OutboxScheduleMover.Floor"/> messages move all the same.</summary>
    private static readonly TimeSpan StarvedAfter = TimeSpan.FromSeconds(1);

    private readonly TimeProvider _timeProvider = services.GetService<TimeProvider>() ?? TimeProvider.System;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var mover = new OutboxScheduleMover(services.GetRequiredService<IOutboxStore>() as NpgsqlOutboxStore
            ?? ThrowHelper.ThrowInvalidOperationException<NpgsqlOutboxStore>($"Scheduled messages need the PostgreSQL store of this library, but another {nameof(IOutboxStore)} is registered."));
        var poll = options.Value.RetryPollInterval;
        var errors = 0;
        long? lastMove = null;
        var more = false;
        var full = 0;
        while (!stoppingToken.IsCancellationRequested)
        {
            TimeSpan wait;
            try
            {
                var asked = !more;
                wait = more ? TimeSpan.Zero : await mover.NextDueAsync(poll, stoppingToken);
                if (wait <= TimeSpan.Zero)
                {
                    var starved = lastMove is not { } last || _timeProvider.GetElapsedTime(last) >= StarvedAfter;
                    (var moved, more) = await mover.MoveAsync(starved, stoppingToken);
                    if (moved > 0)
                    {
                        lastMove = _timeProvider.GetTimestamp();
                        OutboxInstrumentation.CountEnqueued(moved);
                        Signal();
                    }
                    full = more && moved == 0 ? Math.Min(full + 1, 4) : 0;
                    // Nothing moved although one is due: another process moves, or a cancellation holds the rows.
                    wait = more ? Pace * (1 << full) : moved > 0 || !asked ? TimeSpan.Zero : poll;
                }
                errors = 0;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                more = false;
                wait = OutboxBackgroundService.GetErrorDelay(++errors);
                OutboxLogger.LogScheduleMoveFailed(logger, ex, errors, wait);
            }
            if (wait <= TimeSpan.Zero) continue;
            // Whole milliseconds, rounded up: a timer that ends a little early would ask the database again and again.
            try { await Task.Delay(TimeSpan.FromMilliseconds(Math.Ceiling(wait.TotalMilliseconds)), _timeProvider, stoppingToken); }
            catch (OperationCanceledException) { break; }
        }
    }

    private void Signal()
    {
        try { notifier.SignalNewMessages(); }
        catch (Exception)
        {
            // The messages are committed, and the dispatcher's polling finds them.
        }
    }
}

/// <summary>Registered by AddOutboxScheduleService: this process moves scheduled messages and needs their table.</summary>
#pragma warning disable S2094 // A DI marker: its registration is the information.
internal sealed class OutboxScheduleMarker;
#pragma warning restore S2094
