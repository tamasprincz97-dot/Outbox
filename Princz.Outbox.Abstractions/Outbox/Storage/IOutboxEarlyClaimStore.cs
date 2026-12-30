namespace Princz.Outbox;

/// <summary>
/// A store that can claim waiting rows of a paused destination before their time, which <c>OutboxOptions.DestinationTimeout</c>
/// needs. The built-in PostgreSQL stores implement it.
/// </summary>
public interface IOutboxEarlyClaimStore
{
    /// <summary>What the error text of a row starts with that the dispatcher put off for a paused destination.</summary>
    const string MarkPrefix = "Paused: ";

    /// <summary>
    /// Claims up to <paramref name="limit"/> rows that wait for a retry time in the future and carry a mark, in the order of
    /// their retry time and id. The batch is owned and saved like one of <see cref="IOutboxStore.ReadBatchAsync"/>, and rows
    /// that another session holds are skipped.
    /// </summary>
    /// <remarks>One call looks at a bounded number of waiting rows (the built-in stores: 100,000), whatever their mark, and says where
    /// it stopped, so that a large backlog of another destination is read once and not in each call.</remarks>
    /// <param name="limit">The most rows to claim.</param>
    /// <param name="mark">The exact error text of the rows; null for every text that starts with <see cref="MarkPrefix"/>.</param>
    /// <param name="exceptMarks">With a null <paramref name="mark"/>, the texts to leave out.</param>
    /// <param name="after">Where an earlier claim stopped; null starts at the first waiting row.</param>
    /// <param name="ct">Valid for this call only.</param>
    ValueTask<OutboxEarlyClaim> ClaimEarlyAsync(int limit, string? mark, IReadOnlyCollection<string> exceptMarks, OutboxEarlyPosition? after,
        CancellationToken ct = default);

    /// <summary>
    /// How many waiting rows carry a mark, also those whose time has come; at most <paramref name="limit"/>. For a gauge: it may look
    /// at as few rows as one early claim does, and then misses marked rows behind a longer backlog of other retries.
    /// </summary>
    ValueTask<int> CountPausedAsync(int limit, CancellationToken ct = default);
}

/// <summary>A place among the waiting rows. Both values count, because many rows can have the same time.</summary>
public readonly record struct OutboxEarlyPosition(DateTime RetryAt, Guid Id);

/// <summary>
/// What an early claim found. The caller disposes <paramref name="Batch"/>, also an empty one. <paramref name="Reached"/> is the last
/// row looked at, claimed or not; null when no waiting row is left behind it. <paramref name="Found"/> says whether a row with the
/// mark was seen, also when another session holds it.
/// </summary>
public readonly record struct OutboxEarlyClaim(IOutboxReadBatch Batch, OutboxEarlyPosition? Reached, bool Found);
