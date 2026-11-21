using Npgsql;
using Princz.Outbox;
using Princz.Outbox.Persistence.Npgsql;

namespace Samples.Billing.Service;

/// <summary>
/// Creates the billing database on first start: the Split layout from <c>outbox-split.sql</c>, id-range partitioning
/// (<see cref="OutboxPartitioning.EnableSql"/>, which must run while the outbox tables are still empty) and the
/// <c>payments</c> table. Layout and partitioning are fixed when the database is created; there is no conversion.
/// ponytail: a sample shortcut, production runs these scripts as a deploy step.
/// </summary>
public static partial class BillingDatabase
{
    public const string PaymentsSql = """
        CREATE TABLE IF NOT EXISTS payments (
            order_id    uuid PRIMARY KEY,
            message_id  uuid NOT NULL,
            amount      numeric(12, 2) NOT NULL,
            status      text NOT NULL,
            captured_at timestamptz
        );
        """;

    public static async Task EnsureCreatedAsync(string connectionString, ILogger logger, CancellationToken ct = default)
    {
        var target = new NpgsqlConnectionStringBuilder(connectionString);
        var admin = new NpgsqlConnectionStringBuilder(connectionString) { Database = "postgres", Pooling = false };
        await using (var connection = new NpgsqlConnection(admin.ConnectionString))
        {
            await connection.OpenAsync(ct);
            await using var exists = new NpgsqlCommand("SELECT 1 FROM pg_database WHERE datname = $1", connection) { Parameters = { new() { Value = target.Database } } };
            if (await exists.ExecuteScalarAsync(ct) is null)
            {
                await using var create = new NpgsqlCommand($"CREATE DATABASE \"{target.Database}\"", connection);
                await create.ExecuteNonQueryAsync(ct);
                LogDatabaseCreated(logger, target.Database);
            }
        }

        await using var db = new NpgsqlConnection(connectionString);
        await db.OpenAsync(ct);
        await using (var check = new NpgsqlCommand("SELECT to_regclass('outbox.outbox_message_state') IS NOT NULL", db))
            if ((bool)(await check.ExecuteScalarAsync(ct))!)
                return;

        var script = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "sql", "outbox-split.sql"), ct);
        var partitioning = OutboxPartitioning.EnableSql(OutboxStorageLayout.Split); // daily partitions, 7 ahead (the defaults)
        await using var setup = new NpgsqlCommand(script + "\n" + partitioning + "\n" + PaymentsSql, db);
        await setup.ExecuteNonQueryAsync(ct);
        LogLayoutCreated(logger);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Created database {Database}")]
    private static partial void LogDatabaseCreated(ILogger logger, string? database);

    [LoggerMessage(Level = LogLevel.Information, Message = "Created the Split outbox layout, partitioned by id, and the payments table")]
    private static partial void LogLayoutCreated(ILogger logger);
}
