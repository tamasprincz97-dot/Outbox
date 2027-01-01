using System.Runtime.ExceptionServices;
using CommunityToolkit.Diagnostics;

namespace Princz.Messaging;

/// <summary>One call of a handler, for the filters around it.</summary>
public sealed class FilterContext
{
    private readonly Lock _lock = new();
    private HandlerRoute? _route;
    private object? _message;
    private CancellationToken _ct;
    // Differs for each call of a handler, because one context serves a worker for its whole life and a filter can keep an old "next".
    private int _run;
    // The step that was begun last, which is a filter or, after all of them, the handler. How many have not returned.
    private int _reached, _running;
    private ExceptionDispatchInfo? _error;
    private TaskCompletionSource? _stepEnded;

    internal FilterContext(MessageContext? recording, TransactionContext? transaction) => (Recording, Transaction) = (recording, transaction);

    /// <summary>The id of the message, the same at every delivery.</summary>
    public Guid MessageId => Recording?.MessageId ?? Transaction!.MessageId;

    /// <summary>The class of the handler.</summary>
    public Type HandlerType => (_route ?? ThrowHelper.ThrowInvalidOperationException<HandlerRoute>(Closed)).HandlerType;

    /// <summary>What an <see cref="IHandle{T}"/> gets. Null for an <see cref="IHandleInTransaction{T}"/>. What a filter records is committed with the message.</summary>
    public MessageContext? Recording { get; }

    /// <summary>What an <see cref="IHandleInTransaction{T}"/> gets. Null for an <see cref="IHandle{T}"/>.</summary>
    public TransactionContext? Transaction { get; }

    /// <summary>Why the message was left out, or null. Until the next call.</summary>
    internal string? SkipReason { get; private set; }

    private const string Closed = "The filter has returned, so its context is closed. Await everything that uses it.";

    /// <summary>
    /// Leaves the message out: call this in place of <c>next</c>. The message is then done, as if its handler had returned, and a repeated delivery
    /// runs nothing. What the filters recorded or wrote is committed. It is counted in <c>inbox.messages_skipped</c>.
    /// </summary>
    /// <param name="reason">For the log.</param>
    /// <exception cref="InvalidOperationException">The handler has run, or the message is skipped already.</exception>
    public void Skip(string reason)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        lock (_lock)
        {
            if (_route is null) ThrowHelper.ThrowInvalidOperationException(Closed);
            if (SkipReason is not null) throw Failed("A filter called Skip for a message that is skipped already. Call it once, and not after next.");
            if (_reached == _route.Filters!.All.Length) throw Failed("A filter called Skip after the handler had run. Call it in place of next.");
            SkipReason = reason;
        }
    }

    /// <summary>Runs the filters of <paramref name="route"/> and its handler. Everything has returned when this does.</summary>
    internal async ValueTask RunAsync(HandlerRoute route, object message, CancellationToken ct)
    {
        int run;
        lock (_lock)
        {
            (_route, _message, _ct, _error, SkipReason) = (route, message, ct, null, null);
            (_reached, _running) = (-1, 0);
            run = ++_run;
        }
        try { await NextAsync(0, run); }
        finally
        {
            // Also so that no later "next" is taken for one of this message, and the message is not held until the next one.
            lock (_lock) (_route, _message, _run) = (null, null, _run + 1);
        }
    }

    internal async ValueTask NextAsync(int index, int run)
    {
        HandlerRoute route;
        object message;
        CancellationToken ct;
        lock (_lock)
        {
            // Not an error of the message that is handled now.
            if (run != _run) ThrowHelper.ThrowInvalidOperationException(Closed);
            if (SkipReason is not null) throw Failed("A filter called next after the message was skipped. Call one of them.");
            if (_reached != index - 1) throw Failed("A filter called next twice. Call it once: the runtime repeats the handler when that is right.");
            _reached = index;
            _running++;
            (route, message, ct) = (_route!, _message!, _ct);
        }
        try { await route.StepAsync(message, this, index, run, ct); }
        catch (Exception e)
        {
            lock (_lock) _error ??= ExceptionDispatchInfo.Capture(e);
        }
        ExceptionDispatchInfo? error;
        while (true)
        {
            Task ended;
            lock (_lock)
            {
                if (index < route.Filters!.All.Length && _reached == index && SkipReason is null && _error is null)
                    Failed($"{route.Filters.All[index].Type} returned without calling next. Await next.InvokeAsync(), or call Skip with a reason.");
                if (_running == index + 1)
                {
                    _running--;
                    _stepEnded?.SetResult();
                    (_stepEnded, error) = (null, _error);
                    break;
                }
                // What still runs would use the contexts of the next message.
                if (_error is null) Failed($"{route.Filters.All[index].Type} returned before next was done. Await next.InvokeAsync().");
                ended = (_stepEnded ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
            }
            await ended;
        }
        // Also when a filter caught it: whoever is outside sees what really happened.
        error?.Throw();
    }

    // Counts also when the filter catches it. The caller has the lock.
    private InvalidOperationException Failed(string message)
    {
        var error = new InvalidOperationException(message);
        _error ??= ExceptionDispatchInfo.Capture(error);
        return error;
    }
}
