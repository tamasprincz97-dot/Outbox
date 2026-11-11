using Npgsql;

namespace Princz.Outbox.Test.TestUtils;

/// <summary>
/// What the server sees of one data source's pool, found by the application name its connections carry. Npgsql's own pool
/// statistics are not public.
/// </summary>
internal static class PoolSessions
{
    /// <summary>A copy of <paramref name="connectionString"/> whose connections can be told apart from every other pool's.</summary>
    internal static string Named(string connectionString, out string applicationName, int? maxPoolSize = null)
    {
        applicationName = "pool-" + Guid.NewGuid().ToString("N");
        var builder = new NpgsqlConnectionStringBuilder(connectionString) { ApplicationName = applicationName };
        if (maxPoolSize is { } size) builder.MaxPoolSize = size;
        return builder.ConnectionString;
    }

    /// <summary>The pool's sessions, and how many of them are inside a statement or a transaction.</summary>
    internal static async Task<(int Total, int Busy)> CountAsync(string connectionString, string applicationName)
    {
        await using var connection = new NpgsqlConnection(
            new NpgsqlConnectionStringBuilder(connectionString) { ApplicationName = "pool-sessions-probe", Pooling = false }.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "SELECT count(*)::int, (count(*) FILTER (WHERE state <> 'idle'))::int FROM pg_stat_activity WHERE application_name = $1", connection)
        {
            Parameters = { new NpgsqlParameter<string> { TypedValue = applicationName } },
        };
        await using var reader = await command.ExecuteReaderAsync();
        await reader.ReadAsync();
        return (reader.GetInt32(0), reader.GetInt32(1));
    }
}
