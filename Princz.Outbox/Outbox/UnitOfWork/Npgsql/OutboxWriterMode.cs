namespace Princz.Outbox.Outbox.UnitOfWork.Npgsql;

/// <summary>Selects the PostgreSQL producer. All modes commit outbox rows durably with the business transaction.</summary>
public enum OutboxWriterMode
{
    /// <summary>One typed UNNEST INSERT for the whole unit, with pooled value lists and command. The default, and so first:
    /// <c>default(OutboxWriterMode)</c> and a missing configuration key select it.</summary>
    Array,
    /// <summary>One INSERT per message in one prepared <c>NpgsqlBatch</c> (one SQL text, every value a parameter); its
    /// batch and parameters are pooled per provider.</summary>
    Batch,
    /// <summary>Binary COPY: the fewest bytes on the wire for large units; cannot commit with the insert.</summary>
    Copy,
}
