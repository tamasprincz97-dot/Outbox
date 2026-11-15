using System.Data.Common;

namespace Princz.Outbox;

/// <summary>
/// Owns a delivery's uncommitted dedup marker. Database business writes made through
/// <see cref="Transaction"/>, or through the EF context of an EF session, commit atomically with that marker.
/// Disposal without a successful commit rolls back the transaction.
/// </summary>
/// <remarks>
/// External side effects still require idempotency. The session owns the transaction;
/// handlers must not commit or dispose the exposed context/transaction themselves.
/// </remarks>
public interface IInboxProcessingSession : IAsyncDisposable
{
    /// <summary>The open transaction for enlisting database business commands.</summary>
    DbTransaction Transaction { get; }

    /// <summary>Saves the session's pending business changes, if it tracks any, and commits the completed delivery.</summary>
    ValueTask CommitAsync(CancellationToken ct = default);
}
