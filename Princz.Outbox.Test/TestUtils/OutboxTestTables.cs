using Princz.Outbox.Persistence.Npgsql;

namespace Princz.Outbox.Test.TestUtils;

/// <summary>Schema-qualified outbox table names for raw test SQL, derived from the layout's <c>OutboxLayoutSql.Tables</c>.</summary>
public sealed class OutboxTestTables
{
    private static readonly OutboxTestTables Single = new(OutboxStorageLayout.SingleTable);
    private static readonly OutboxTestTables Split = new(OutboxStorageLayout.Split);

    private OutboxTestTables(OutboxStorageLayout layout)
    {
        var tables = OutboxLayoutSql.For(layout).Tables;
        Layout = layout;
        FirstInsert = TestSchema.Current + "." + tables[0];
        State = TestSchema.Current + "." + tables[^1];
        Truncate = "TRUNCATE " + string.Join(", ", tables.Select(t => TestSchema.Current + "." + t));
    }

    public static OutboxTestTables For(OutboxStorageLayout layout) =>
        layout == OutboxStorageLayout.Split ? Split : Single;

    public OutboxStorageLayout Layout { get; }

    /// <summary>One TRUNCATE of every outbox message table.</summary>
    public string Truncate { get; }

    /// <summary>The table dispatch updates (processed_on_utc, next_retry_at, retry_count, error, ...): state UPDATEs and
    /// UPDATE/DELETE triggers, counts, and the dispatch-side LOCK TABLE.</summary>
    public string State { get; }

    /// <summary>The table a writer inserts first (records under Split): INSERT triggers and the writer-side LOCK TABLE.</summary>
    public string FirstInsert { get; }
}
