using CommunityToolkit.Diagnostics;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Princz.Outbox.Persistence.EFCore;

namespace Outbox.Tuning;

internal static class TuningDatabase
{
    internal sealed record Evidence(string ServerVersion, string SynchronousCommit, string Fsync,
        string[] AppliedMigrations, JsonElement Schema);

    internal static async Task<Evidence> Prepare(NpgsqlDataSource source, int typeId)
    {
        var synchronousCommit = await Program.Scalar(source, "SHOW synchronous_commit");
        var fsync = await Program.Scalar(source, "SHOW fsync");
        if (synchronousCommit != "on" || fsync != "on")
            ThrowHelper.ThrowInvalidOperationException("Tuning requires synchronous_commit=on and fsync=on for durable producer saves.");

        await using var context = new OutboxDbContext(new DbContextOptionsBuilder<OutboxDbContext>().UseNpgsql(source).Options);
        var applied = (await context.Database.GetAppliedMigrationsAsync()).ToArray();
        var existing = await Program.Scalar(source, "SELECT to_regclass('outbox.outbox_messages')::text");
        if (!string.IsNullOrEmpty(existing) && !applied.Intersect(context.Database.GetMigrations()).Any())
            ThrowHelper.ThrowInvalidOperationException("This outbox table has no library migration history. Use a fresh disposable tuning database; the harness will not guess a migration baseline.");

        // Use the production migrations, including retention indexes, rather than a reduced benchmark schema.
        await context.Database.MigrateAsync();
        await using (var command = source.CreateCommand("INSERT INTO outbox.outbox_message_types(id, assembly_qualified_type_name) VALUES ($1, 'Outbox.Tuning.Event') ON CONFLICT DO NOTHING"))
        {
            command.Parameters.AddWithValue(typeId);
            await command.ExecuteNonQueryAsync();
        }

        var schema = await Program.Scalar(source, """
            SELECT json_build_object(
              'columns', (SELECT json_agg(c ORDER BY c.table_name, c.ordinal_position) FROM (
                SELECT table_name, ordinal_position, column_name, data_type, udt_schema, udt_name, is_nullable, column_default
                FROM information_schema.columns WHERE table_schema = 'outbox') c),
              'constraints', (SELECT json_agg(c ORDER BY c.table_name, c.name) FROM (
                SELECT r.relname AS table_name, c.conname AS name, pg_get_constraintdef(c.oid) AS definition
                FROM pg_constraint c JOIN pg_class r ON r.oid = c.conrelid
                JOIN pg_namespace n ON n.oid = r.relnamespace WHERE n.nspname = 'outbox') c),
              'indexes', (SELECT json_agg(i ORDER BY i.tablename, i.indexname) FROM (
                SELECT tablename, indexname, indexdef FROM pg_indexes WHERE schemaname = 'outbox') i)
            )::text
            """);
        using var document = JsonDocument.Parse(schema!);
        return new Evidence((await Program.Scalar(source, "SELECT version()"))!, synchronousCommit, fsync,
            (await context.Database.GetAppliedMigrationsAsync()).ToArray(), document.RootElement.Clone());
    }
}
