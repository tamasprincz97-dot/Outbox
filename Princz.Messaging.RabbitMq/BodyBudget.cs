namespace Princz.Messaging.RabbitMq;

/// <summary>
/// Keeps the arrays for the bodies of one receiver inside <see cref="RabbitMqMessagingOptions.MaxBufferedBytes"/>. Counts arrays, each as
/// large as the largest message needs, because the prefetch that keeps the broker from sending more counts messages too.
/// </summary>
/// <remarks>The credit of the present session and the arrays that are not its own never make more than the limit together. A handler that is left
/// behind breaks that, since its message has an answer and its array is still in use: the next message can then find no room, and the
/// receiver opens a new session with less credit.</remarks>
/// <param name="most">How many arrays there may be.</param>
/// <param name="wanted">The credit of a session that has all the room.</param>
internal sealed class BodyBudget(int most, int wanted)
{
    private readonly Lock _lock = new();
    // All arrays in use; those of the present session among them; and those of handlers that were left behind, which are in neither session.
    private int _held, _own, _leftBehind;
    private int _credit;
    private RabbitMqSession? _session;
    private TaskCompletionSource<ushort>? _waiting;

    /// <summary>Handlers that were left behind hold everything, so nothing is received until one of them ends.</summary>
    internal bool IsStuck
    {
        get { lock (_lock) return _leftBehind >= most; }
    }

    /// <summary>The next credit is for this session. Only after the one before it hands nothing out any more.</summary>
    internal void Begin(RabbitMqSession session)
    {
        lock (_lock) (_session, _own, _credit, _waiting) = (session, 0, 0, null);
    }

    /// <summary>Waits until the present session may receive, or may receive more, and tells how much more.</summary>
    /// <remarks>It starts with what is free. It gets the rest at once and not bit by bit, when the groups of older sessions have ended:
    /// each further credit is another consumer.</remarks>
    internal Task<ushort> GrowAsync()
    {
        lock (_lock)
        {
            var more = Grow();
            if (more > 0) return Task.FromResult((ushort)more);
            _waiting = new(TaskCreationOptions.RunContinuationsAsynchronously);
            return _waiting.Task;
        }
    }

    private int Grow()
    {
        var older = _held - _own - _leftBehind;
        if (_credit > 0 && older > 0) return 0;
        var more = Math.Min(wanted, most - _leftBehind - older) - _credit;
        if (more <= 0) return 0;
        _credit += more;
        return more;
    }

    internal bool TryTake(RabbitMqSession session)
    {
        lock (_lock)
        {
            if (_held >= most) return false;
            _held++;
            if (ReferenceEquals(session, _session)) _own++;
            return true;
        }
    }

    /// <summary>The handler still reads the body, and the message gets its answer now.</summary>
    internal void LeaveBehind(RabbitMqDelivery delivery)
    {
        lock (_lock)
        {
            delivery.IsLeftBehind = true;
            _leftBehind++;
            if (ReferenceEquals(delivery.Session, _session)) _own--;
        }
    }

    internal void Return(RabbitMqDelivery delivery)
    {
        lock (_lock)
        {
            _held--;
            if (delivery.IsLeftBehind) _leftBehind--;
            else if (ReferenceEquals(delivery.Session, _session)) _own--;
            delivery.IsLeftBehind = false;
            if (_waiting is null) return;
            var more = Grow();
            if (more == 0) return;
            _waiting.SetResult((ushort)more);
            _waiting = null;
        }
    }
}
