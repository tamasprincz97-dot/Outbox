using Microsoft.EntityFrameworkCore;

namespace Princz.Outbox.Persistence.EFCore;

/// <summary>
/// An inbox session of the EF Core repository. Business changes tracked by <see cref="DbContext"/>, and events added to it with
/// <c>OutboxSaveChangesInterceptor.AddPendingMessage(context, message)</c>, are saved by
/// <see cref="IInboxProcessingSession.CommitAsync"/> and commit atomically with the dedup marker. Disposal without a commit
/// rolls back, clears the tracker and drops those events.
/// </summary>
public interface IEFCoreInboxProcessingSession : IInboxProcessingSession
{
    /// <summary>The EF context used for this delivery. The session owns its transaction; do not commit or dispose it.</summary>
    DbContext DbContext { get; }
}

/// <summary>Reads the EF context of an inbox session.</summary>
public static class EFCoreInboxProcessingSessionExtensions
{
    extension(IInboxProcessingSession session)
    {
        /// <summary>The EF context used for this delivery, or null when the session is not an EF one (a direct Npgsql session).</summary>
        public DbContext? DbContext => (session as IEFCoreInboxProcessingSession)?.DbContext;

        /// <summary>
        /// The EF context of this delivery as <typeparamref name="TContext"/>. Stage the events of an inbox handler on it, never on
        /// an injected context: the session's commit stores them with the dedup marker.
        /// </summary>
        /// <exception cref="InvalidOperationException">
        /// The session is not an EF Core one, or its context is not a <typeparamref name="TContext"/>.
        /// </exception>
        public TContext GetDbContext<TContext>() where TContext : DbContext
        {
            ArgumentNullException.ThrowIfNull(session);
            if (session is not IEFCoreInboxProcessingSession efCore)
            {
                throw new InvalidOperationException(
                    $"This inbox session ({session.GetType().Name}) is not an EF Core one, so it has no context.");
            }
            return efCore.DbContext as TContext ?? throw new InvalidOperationException(
                $"The context of this inbox session is a {efCore.DbContext.GetType().Name}, not a {typeof(TContext).Name}.");
        }
    }
}
