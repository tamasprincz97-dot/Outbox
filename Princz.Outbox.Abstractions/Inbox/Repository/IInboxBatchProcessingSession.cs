namespace Princz.Outbox;

/// <summary>
/// Owns the uncommitted dedup markers of a group of deliveries. Database business writes made through
/// <see cref="IInboxProcessingSession.Transaction"/>, or through the EF context of an EF session, commit atomically with
/// every marker of the group. Disposal without a successful commit rolls back the whole group.
/// </summary>
public interface IInboxBatchProcessingSession : IInboxProcessingSession
{
    /// <summary>
    /// The ids this session claimed: the deliveries to process. An id of the group that is missing here already has a
    /// committed marker (a duplicate); an id repeated in the group is here once.
    /// </summary>
    IReadOnlySet<Guid> NewMessageIds { get; }
}
