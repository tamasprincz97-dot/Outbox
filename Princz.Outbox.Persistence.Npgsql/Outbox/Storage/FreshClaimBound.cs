namespace Princz.Outbox.Persistence.Npgsql;

/// <summary>
/// The fresh claim's lower id bound. Completed messages leave dead entries at the start of the fresh index, and a vacuum
/// skips index cleanup while the dead rows sit on fewer than 2% of the table's pages, so with a large retained history every
/// claim would walk them all again. Each backlog query that follows another within <see cref="Valid"/> sets the bound at or
/// below the oldest pending fresh row it saw and at least <see cref="Lag"/> before it started, so no row it saw is hidden; a
/// row that becomes visible later with an older id is found by the next query, which then turns the bound off for
/// <see cref="Hold"/>. A query sets a bound only while the statistics say that at most <see cref="MaxPendingShare"/> of the
/// rows are pending, because otherwise the planner runs the bounded claim on the primary key, past every completed row.
/// </summary>
/// <remarks>
/// ponytail: one bound per store, shared by its lanes and set only by backlog queries (the worker's, every 5 s by default):
/// a row that commits more than <see cref="Lag"/> after its id time waits up to one query interval longer. With queries
/// further apart than <see cref="Valid"/> (a long PollInterval), or none, claims read everything, as before. The bound
/// cannot pass the oldest pending fresh row, so a row that stays pending (an unknown type) keeps every claim walking the
/// dead entries after it. A row hidden by a bound of another process (a replay there) is found by this process's next
/// query. A clock that goes back makes claims read everything until it passes the last query's start again. With
/// DeleteMessage nearly every live row is pending, so the bound stays off; the table stays small and the vacuum cleans its
/// index. DeleteInline does the same for rows up to 2,000 stored bytes and keeps larger ones as MarkProcessed does, so with
/// larger messages the bound is on. Make the constants options if a workload needs other values.
/// </remarks>
internal sealed class FreshClaimBound
{
    /// <summary>How far before its query's start a bound stays at most: the time a producer's transaction may stay open.</summary>
    internal static readonly TimeSpan Lag = TimeSpan.FromSeconds(10);
    /// <summary>How long after its query started a bound is used.</summary>
    internal static readonly TimeSpan Valid = TimeSpan.FromSeconds(15);
    /// <summary>How long claims read everything after a query found a row below the previous bound.</summary>
    internal static readonly TimeSpan Hold = TimeSpan.FromMinutes(10);
    /// <summary>
    /// The highest share of pending rows (null_frac of processed_on_utc, in any outbox table or partition of at least 1,000
    /// rows) at which a query sets a bound. No statistics at all count as below it: without them the planner keeps the fresh
    /// index.
    /// </summary>
    internal const float MaxPendingShare = 0.5f;

    private static readonly long LagMs = (long)Lag.TotalMilliseconds, ValidMs = (long)Valid.TotalMilliseconds, HoldMs = (long)Hold.TotalMilliseconds;

    // Immutable and swapped whole, so a concurrent claim never reads half of one. QueryMs is the last taken query's start;
    // BoundMs is the bound's id time; Bound is null while claims read everything.
    private sealed record State(long StartedMs, long QueryMs, long BoundMs, Guid? Bound, long ValidUntilMs, long FullUntilMs);

    private State? _state;

    /// <summary>
    /// The bound of a claim at <paramref name="nowMs"/> (Unix milliseconds); null reads everything. Also after the clock went
    /// back past the query's start: rows written then carry older ids.
    /// </summary>
    internal Guid? At(long nowMs) =>
        Volatile.Read(ref _state) is { } state && nowMs >= state.StartedMs && nowMs < state.ValidUntilMs ? state.Bound : null;

    /// <summary>
    /// Takes the result of a backlog query that started at <paramref name="startedMs"/> (taken before it was sent) and saw
    /// <paramref name="oldestFreshMs"/> as the id time of its oldest pending fresh row (null: none), and
    /// <paramref name="pendingShare"/> as the highest share of pending rows in the statistics (null: never analyzed).
    /// </summary>
    internal void Observed(long startedMs, long? oldestFreshMs, float? pendingShare = null)
    {
        for (var previous = Volatile.Read(ref _state); ; )
        {
            // A query that started before the last one, or before a replay, knows less; during a hold nothing changes.
            if (previous is not null && (startedMs < previous.StartedMs || startedMs < previous.FullUntilMs)) return;
            var next = previous is not null && oldestFreshMs < previous.BoundMs
                // A row that the previous bound hid: claims read everything for a while.
                ? new State(startedMs, startedMs, 0, null, 0, startedMs + HoldMs)
                : previous is null || startedMs - previous.QueryMs > ValidMs || pendingShare > MaxPendingShare
                    // The first query, or one after a long pause: a bound now would hide a late row until the next poll.
                    // Or statistics that would run the bounded claim on the primary key.
                    ? new State(startedMs, startedMs, 0, null, 0, 0)
                    : Bound(startedMs, Math.Min(oldestFreshMs ?? long.MaxValue, startedMs - LagMs));
            var seen = Interlocked.CompareExchange(ref _state, next, previous);
            if (ReferenceEquals(seen, previous)) return;
            previous = seen;
        }
    }

    private static State Bound(long startedMs, long boundMs) => new(startedMs, startedMs, boundMs, LowestId(boundMs), startedMs + ValidMs, 0);

    /// <summary>
    /// A replay at <paramref name="nowMs"/> moved an old id back to the fresh lane: claims read everything until the next query,
    /// and a query that started in the same millisecond or earlier is ignored, since it may not have seen the replayed row.
    /// A hold stays.
    /// </summary>
    internal void Clear(long nowMs)
    {
        for (var previous = Volatile.Read(ref _state); ; )
        {
            var next = new State(nowMs + 1, previous?.QueryMs ?? 0, 0, null, 0, previous?.FullUntilMs ?? 0);
            var seen = Interlocked.CompareExchange(ref _state, next, previous);
            if (ReferenceEquals(seen, previous)) return;
            previous = seen;
        }
    }

    /// <summary>The smallest time-ordered id of a Unix millisecond: the 48-bit time big-endian, the rest zero.</summary>
    internal static Guid LowestId(long unixMilliseconds) =>
        new((uint)(unixMilliseconds >> 16), (ushort)unixMilliseconds, 0, 0, 0, 0, 0, 0, 0, 0, 0);
}
