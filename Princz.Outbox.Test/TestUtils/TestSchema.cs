using Microsoft.Extensions.DependencyInjection;
using Princz.Outbox.Persistence.Npgsql;

namespace Princz.Outbox.Test.TestUtils;

/// <summary>
/// The schema of the library's tables that the suites run against. Set <c>OUTBOX_TEST_SCHEMA=orders</c> for a run in which every
/// table is somewhere else; the default is <c>outbox</c>, and then no test sets a schema at all.
/// </summary>
public static class TestSchema
{
    public static string Current { get; } =
        Environment.GetEnvironmentVariable("OUTBOX_TEST_SCHEMA") is { Length: > 0 } name ? OutboxSchemaName.Validate(name) : OutboxSchemaName.Default;

    /// <summary>Test SQL, or an expected text, written for the default schema.</summary>
    public static string In(string sql) => OutboxSchemaName.In(sql, Current)
        .Replace("SCHEMA outbox ", $"SCHEMA {Current} ", StringComparison.Ordinal);

    /// <summary>What the start check names as the way to create the tables: a packed script exists only for the default schema.</summary>
    public static string Script(string packed) =>
        Current == OutboxSchemaName.Default ? packed : $"the script that OutboxSchema.CreateSql returns for the schema {Current}";

    /// <summary>The migration history table of the ready-made contexts.</summary>
    public static string History { get; } = (Current == OutboxSchemaName.Default ? "" : Current + ".") + "\"__EFMigrationsHistory\"";

    /// <summary><c>AddOutboxSchema</c> in a run with another schema, nothing in a default run.</summary>
    public static IServiceCollection AddTestSchema(this IServiceCollection services) =>
        Current == OutboxSchemaName.Default ? services : services.AddOutboxSchema(Current);
}
