using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Xunit;
using Princz.Outbox.Persistence.EFCore.Migrations;
using Princz.Outbox.Persistence.EFCore.Migrations.Split;

namespace Princz.Outbox.Test.TestCases;

/// <summary>
/// The deployment scripts are generated copies of the migrations. These tests fail when a migration changes and its script
/// was not generated again (<c>dotnet ef migrations script --idempotent</c>).
/// </summary>
public class OutboxSchemaScriptTests
{
    [Fact]
    public void OutboxSql_MatchesTheMigrations() =>
        AssertMatchesMigrations("outbox.sql", new DesignTimeOutboxDbContextFactory().CreateDbContext([]));

    [Fact]
    public void OutboxSplitSql_MatchesTheMigrations() =>
        AssertMatchesMigrations("outbox-split.sql", new DesignTimeOutboxSplitDbContextFactory().CreateDbContext([]));

    private static void AssertMatchesMigrations(string file, DbContext context)
    {
        using (context)
        {
            // Generating a script opens no connection.
            var generated = context.GetService<IMigrator>().GenerateScript(options: MigrationsSqlGenerationOptions.Idempotent);
            var directory = AppContext.BaseDirectory;
            while (!File.Exists(Path.Combine(directory, "Princz.Outbox.Persistence.Npgsql", file)))
                directory = Path.GetDirectoryName(directory) ?? throw new FileNotFoundException($"Princz.Outbox.Persistence.Npgsql/{file} was not found above the test output.");
            var script = Path.Combine(directory, "Princz.Outbox.Persistence.Npgsql", file);
            Assert.Equal(Normalize(generated), Normalize(File.ReadAllText(script)));
            // dotnet ef writes one. psql skips it only when its client encoding is UTF-8; otherwise the first statement fails.
            Assert.False(File.ReadAllBytes(script).AsSpan().StartsWith("\uFEFF"u8), $"{file} starts with a byte-order mark: remove it.");
        }

        static string Normalize(string sql) => sql.Replace("\r\n", "\n", StringComparison.Ordinal).Trim('﻿', '\n', ' ');
    }
}
