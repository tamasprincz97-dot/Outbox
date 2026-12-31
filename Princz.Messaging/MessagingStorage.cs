using CommunityToolkit.Diagnostics;
using Microsoft.Extensions.Logging;
using Princz.Outbox.Persistence.Npgsql;

namespace Princz.Messaging;

/// <summary>
/// Holds the receivers back until the database that the handlers commit to is known to be the one whose outbox this host dispatches.
/// Otherwise the events of the handlers would stay in a table that nobody reads.
/// </summary>
/// <remarks>A difference stops the start. A database that does not answer does not: the host starts, the receivers wait, and a difference that
/// shows later is an error in the log and the receivers never begin.</remarks>
internal sealed partial class MessagingStorage(IServiceProvider services, TimeProvider time, ILogger<MessagingStorage> logger) : IDisposable
{
    private static readonly TimeSpan StartLimit = TimeSpan.FromSeconds(5), RetryMinimum = TimeSpan.FromSeconds(1), RetryMaximum = TimeSpan.FromSeconds(30);

    private readonly CancellationTokenSource _stopping = new();
    private readonly TaskCompletionSource _firstAnswer = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Task? _verified;

    /// <summary>Ends when the receivers may begin. Fails when they never may, and is canceled with this object.</summary>
    internal Task Verified => _verified ?? ThrowHelper.ThrowInvalidOperationException<Task>("The check has not begun.");

    /// <summary>Begins the check, or takes the one that runs, and waits for its first answer, but not for long.</summary>
    /// <exception cref="InvalidOperationException">The handlers and the dispatcher have different databases, layouts or schemas.</exception>
    internal async Task CheckAsync(CancellationToken ct)
    {
        _verified ??= Task.Run(VerifyAsync, CancellationToken.None);
        await Task.WhenAny(_verified, _firstAnswer.Task, Task.Delay(StartLimit, ct));
        ct.ThrowIfCancellationRequested();
        if (_verified.IsCompleted) await _verified;
    }

    // One question at a time, and each ends before the next: the timeout of the connections bounds them.
    private async Task VerifyAsync()
    {
        try
        {
            await VerifyUntilKnownAsync();
        }
        catch (Exception e) when (_stopping.IsCancellationRequested)
        {
            // Also what a disposed container throws: nobody waits for an answer any more.
            throw new OperationCanceledException("The host has stopped.", e, _stopping.Token);
        }
    }

    private async Task VerifyUntilKnownAsync()
    {
        var late = false;
        for (var wait = RetryMinimum; ; wait = wait * 2 < RetryMaximum ? wait * 2 : RetryMaximum)
        {
            var (result, because, error) = await OutboxRegistration.VerifyAsync(services, typeof(MessagingDataSource), _stopping.Token);
            if (result == OutboxTarget.Mismatch) ThrowHelper.ThrowInvalidOperationException($"{because} The events of its handlers would never be sent. Use one database, one layout and one schema.");
            if (result == OutboxTarget.Verified)
            {
                if (late) LogVerified(logger);
                return;
            }
            late = true;
            LogUnavailable(logger, error, because);
            _firstAnswer.TrySetResult();
            await Task.Delay(wait * (0.5 + (Random.Shared.NextDouble() / 2)), time, _stopping.Token);
        }
    }

    public void Dispose() => _stopping.Cancel();

    [LoggerMessage(20, LogLevel.Warning, "The handlers wait for their database. {Because} The next try follows.")]
    private static partial void LogUnavailable(ILogger logger, Exception? exception, string? because);

    [LoggerMessage(21, LogLevel.Information, "The database answers, and it is the one whose outbox this host dispatches.")]
    private static partial void LogVerified(ILogger logger);
}
