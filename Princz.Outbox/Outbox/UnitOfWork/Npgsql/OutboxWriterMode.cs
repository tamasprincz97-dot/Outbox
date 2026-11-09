namespace Princz.Outbox.Outbox.UnitOfWork.Npgsql;

/// <summary>Selects the PostgreSQL producer. All modes commit outbox rows durably with the business transaction.</summary>
public enum OutboxWriterMode
{
    Compatibility,
    Array,
    Copy
}
