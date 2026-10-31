using System.Data.Common;
using Microsoft.EntityFrameworkCore;

namespace Princz.Outbox.Inbox.Repository;

/// <summary>
/// Owns a delivery's uncommitted dedup marker. Database business writes made through
/// <see cref="DbContext"/> or <see cref="Transaction"/> commit atomically with that marker.
/// Disposal without a successful commit rolls back the transaction.
/// </summary>
/// <remarks>
/// External side effects still require idempotency. The session owns the transaction;
/// handlers must not commit or dispose the exposed context/transaction themselves.
/// </remarks>
public interface IInboxProcessingSession : IAsyncDisposable
{
    /// <summary>The EF context used for this delivery, or null for a direct Npgsql session.</summary>
    DbContext? DbContext { get; }

    /// <summary>The open transaction for enlisting database business commands.</summary>
    DbTransaction Transaction { get; }

    /// <summary>Saves pending EF business changes, if any, and commits the completed delivery.</summary>
    Task CommitAsync(CancellationToken ct = default);
}
