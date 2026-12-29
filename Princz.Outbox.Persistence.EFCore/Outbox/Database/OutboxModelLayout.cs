using CommunityToolkit.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Princz.Outbox.Persistence.Npgsql;

namespace Princz.Outbox.Persistence.EFCore;

/// <summary>Reads the layout and the schema of the library's tables from an EF model, so that the model is their only source.</summary>
internal static class OutboxModelLayout
{
    private const string SqlAnnotation = "Princz.Outbox:Sql";
    private const string InboxAnnotation = "Princz.Outbox:InboxSchema";

    internal static OutboxStorageLayout Of(IModel model) => SqlOf(model).Layout;

    /// <summary>
    /// The statements for the layout and schema an EF model maps: the main table of <see cref="OutboxMessageEntity"/> (records
    /// under Split). Throws for any other mapping, for example a context derived from <see cref="OutboxDbContext"/> whose
    /// <c>OnModelCreating</c> skips the base call and so falls back to EF's conventions: the store's SQL would read tables EF
    /// never writes. Throws too when the inbox table is in another schema.
    /// </summary>
    internal static OutboxLayoutSql SqlOf(IModel model) =>
        // ! The factory gets the model that is passed here.
        model.GetOrAddRuntimeAnnotationValue(SqlAnnotation, static m => Read(m!), model);

    /// <summary><see cref="SqlOf(IModel)"/> of the context's model, which must have the schema that its options name.</summary>
    internal static OutboxLayoutSql SqlOf(DbContext context)
    {
        var sql = SqlOf(context.Model);
        if (OutboxSchemaOptionsExtension.SchemaOf(context) is { } schema && schema != sql.Schema)
        {
            ThrowHelper.ThrowInvalidOperationException($"{context.GetType().Name} has UseOutboxSchema(\"{schema}\"), but its model maps the "
                + $"schema {sql.Schema}. A compiled model, or another IModelCacheKeyFactory after UseOutboxSchema, can cause this.");
        }
        return sql;
    }

    /// <summary>
    /// The schema of the inbox table that the model maps. A model that does not map <c>inbox_messages</c> gives the default one,
    /// where a claim on such a context has always gone.
    /// </summary>
    internal static string InboxSchemaOf(IModel model) =>
        // ! The factory gets the model that is passed here.
        model.GetOrAddRuntimeAnnotationValue(InboxAnnotation, static m => ReadInbox(m!), model);

    private static string ReadInbox(IModel model)
    {
        var inbox = model.FindEntityType(typeof(InboxMessageEntity));
        return inbox?.GetTableName() == "inbox_messages" && inbox.GetSchema() is { } schema
            ? OutboxSchemaName.Validate(schema)
            : OutboxSchemaName.Default;
    }

    private static OutboxLayoutSql Read(IModel model)
    {
        var entity = model.FindEntityType(typeof(OutboxMessageEntity));
        var (schema, table) = (entity?.GetSchema(), entity?.GetTableName());
        OutboxStorageLayout? layout = table switch
        {
            "outbox_messages" => OutboxStorageLayout.SingleTable,
            "outbox_message_records" => OutboxStorageLayout.Split,
            _ => null,
        };
        if (schema is null || layout is null)
        {
            return ThrowHelper.ThrowInvalidOperationException<OutboxLayoutSql>(entity is null
                ? $"The model does not map {nameof(OutboxMessageEntity)}; call modelBuilder.AddOutboxEntities(layout)."
                : $"{nameof(OutboxMessageEntity)} is mapped to {schema ?? "(default schema)"}.{table}, not to the outbox tables. Call "
                  + "modelBuilder.AddOutboxEntities(layout), or base.OnModelCreating in a context derived from OutboxDbContext.");
        }
        if (model.FindEntityType(typeof(InboxMessageEntity)) is { } inbox && inbox.GetSchema() != schema)
        {
            ThrowHelper.ThrowInvalidOperationException($"The model maps {nameof(OutboxMessageEntity)} to the schema {schema}, but "
                + $"{nameof(InboxMessageEntity)} to {inbox.GetSchema() ?? "(default schema)"}. One service has one schema for all its library "
                + "tables: pass it to modelBuilder.AddOutboxEntities(layout, schema).");
        }
        return OutboxLayoutSql.For(layout.Value, schema);
    }
}
