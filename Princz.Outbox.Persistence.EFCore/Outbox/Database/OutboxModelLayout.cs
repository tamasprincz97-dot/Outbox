using CommunityToolkit.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Princz.Outbox.Persistence.Npgsql;

namespace Princz.Outbox.Persistence.EFCore;

internal static class OutboxModelLayout
{
    /// <summary>
    /// Which layout an EF model maps: the main table of <see cref="OutboxMessageEntity"/> (records under Split). Throws for any
    /// other mapping, for example a context derived from <see cref="OutboxDbContext"/> whose <c>OnModelCreating</c> skips the
    /// base call and so falls back to EF's conventions: the store's SQL would read tables EF never writes.
    /// </summary>
    internal static OutboxStorageLayout Of(IModel model)
    {
        var entity = model.FindEntityType(typeof(OutboxMessageEntity));
        var (schema, table) = (entity?.GetSchema(), entity?.GetTableName());
        if (schema == "outbox" && table == "outbox_messages") return OutboxStorageLayout.SingleTable;
        if (schema == "outbox" && table == "outbox_message_records") return OutboxStorageLayout.Split;
        return ThrowHelper.ThrowInvalidOperationException<OutboxStorageLayout>(entity is null
            ? $"The model does not map {nameof(OutboxMessageEntity)}; call modelBuilder.AddOutboxEntities(layout)."
            : $"{nameof(OutboxMessageEntity)} is mapped to {schema ?? "(default schema)"}.{table}, not to the outbox tables. Call "
              + "modelBuilder.AddOutboxEntities(layout), or base.OnModelCreating in a context derived from OutboxDbContext.");
    }
}
