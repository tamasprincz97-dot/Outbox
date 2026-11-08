namespace Princz.Outbox.Outbox.UnitOfWork.Npgsql;

/// <summary>Selects the PostgreSQL producer. All modes commit outbox rows durably with the business transaction.</summary>
public enum OutboxWriterMode
{
    Compatibility,
    /// <summary>Retired: it was slower than <see cref="Compatibility"/>, which already prepares its statements. It now selects that writer.</summary>
    [Obsolete("Prepared measured slower than Compatibility, which also prepares its statements, so it now selects Compatibility. Removed in 2.0.")]
    Prepared,
    Array,
    Copy,
    /// <summary>Retired: this mode needed persisted leases. Registration rejects it, so select <see cref="Array"/>.</summary>
    [Obsolete("Publish-after-commit needed persisted leases and has been removed. Select Array.")]
    PublishAfterCommit
}
