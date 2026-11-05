namespace Princz.Outbox.Outbox.UnitOfWork.Npgsql;

/// <summary>Selects the PostgreSQL producer. All modes commit outbox rows durably with the business transaction.</summary>
public enum OutboxWriterMode
{
    Compatibility,
    Prepared,
    Array,
    Copy,
    /// <summary>Retired: this mode needed persisted leases. Registration rejects it, so select <see cref="Array"/>.</summary>
    [Obsolete("Publish-after-commit needed persisted leases and has been removed. Select Array.")]
    PublishAfterCommit
}
