namespace Princz.Messaging.RabbitMq;

/// <summary>
/// Lets one line a minute through for each unknown name and outcome. The names come from outside, so it remembers a fixed number of them,
/// and a name for which there is no room is not logged.
/// </summary>
internal sealed class UnknownNameLog
{
    private const int Room = 100;
    private static readonly TimeSpan Pause = TimeSpan.FromMinutes(1);

    // An old session can still deliver beside the new one.
    private readonly Lock _lock = new();
    private readonly Dictionary<(string? Name, bool Counted), DateTimeOffset> _logged = [];
    private DateTimeOffset _cleared = DateTimeOffset.MinValue;

    internal bool Allows(string? name, bool counted, DateTimeOffset now)
    {
        lock (_lock)
        {
            if (_logged.TryGetValue((name, counted), out var last))
            {
                if (now - last < Pause) return false;
            }
            else if (_logged.Count >= Room)
            {
                // At most once a pause, so that many names do not cost a search each.
                if (now - _cleared < Pause) return false;
                _cleared = now;
                foreach (var (key, time) in _logged)
                    if (now - time >= Pause) _logged.Remove(key);
                if (_logged.Count >= Room) return false;
            }
            _logged[(name, counted)] = now;
            return true;
        }
    }
}
