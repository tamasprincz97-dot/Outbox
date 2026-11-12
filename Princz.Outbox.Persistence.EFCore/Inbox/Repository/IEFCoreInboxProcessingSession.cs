using Microsoft.EntityFrameworkCore;

namespace Princz.Outbox.Persistence.EFCore;

/// <summary>
/// An inbox session of the EF Core repository. Business changes tracked by <see cref="DbContext"/> are saved by
/// <see cref="IInboxProcessingSession.CommitAsync"/> and commit atomically with the dedup marker.
/// </summary>
public interface IEFCoreInboxProcessingSession : IInboxProcessingSession
{
    /// <summary>The EF context used for this delivery. The session owns its transaction; do not commit or dispose it.</summary>
    DbContext DbContext { get; }
}

/// <summary>Reads the EF context of an inbox session without a cast.</summary>
public static class EFCoreInboxProcessingSessionExtensions
{
    extension(IInboxProcessingSession session)
    {
        /// <summary>The EF context used for this delivery, or null when the session is not an EF one (a direct Npgsql session).</summary>
        public DbContext? DbContext => (session as IEFCoreInboxProcessingSession)?.DbContext;
    }
}
