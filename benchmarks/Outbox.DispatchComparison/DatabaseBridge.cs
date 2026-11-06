using Npgsql;

namespace Outbox.Tuning;

// TuningDatabase is linked unchanged and expects this helper in its original namespace.
internal static class Program
{
    internal static async Task<string?> Scalar(NpgsqlDataSource source, string sql)
    {
        await using var command = source.CreateCommand(sql);
        return (await command.ExecuteScalarAsync())?.ToString();
    }
}
