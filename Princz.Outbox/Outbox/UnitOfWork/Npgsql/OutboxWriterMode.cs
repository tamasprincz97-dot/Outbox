namespace Princz.Outbox.Outbox.UnitOfWork.Npgsql;

/// <summary>Selects the PostgreSQL producer. All modes commit outbox rows durably with the business transaction.</summary>
public enum OutboxWriterMode
{
    /// <summary>One INSERT per message in one <c>NpgsqlBatch</c> (one SQL text, every value a parameter); its batch,
    /// commands and parameters are pooled per provider.</summary>
    Batch,
    /// <summary>One typed UNNEST INSERT for the whole unit, with pooled value lists and command. The default.</summary>
    Array,
    /// <summary>Binary COPY: the fewest bytes on the wire for large units; cannot commit with the insert.</summary>
    Copy,
}
