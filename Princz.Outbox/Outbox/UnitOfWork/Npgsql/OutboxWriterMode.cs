namespace Princz.Outbox.Outbox.UnitOfWork.Npgsql;

/// <summary>Selects the PostgreSQL producer. All modes commit outbox rows durably with the business transaction.</summary>
public enum OutboxWriterMode
{
    Compatibility,
    Prepared,
    Array,
    Copy,
    /// <summary>Uses array insertion and offers committed, leased bytes to a bounded local queue.</summary>
    PublishAfterCommit
}
