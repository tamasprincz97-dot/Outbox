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
            Assert.Equal(Normalize(generated), Normalize(File.ReadAllText(Path.Combine(directory, "Princz.Outbox.Persistence.Npgsql", file))));
        }

        static string Normalize(string sql) => sql.Replace("\r\n", "\n", StringComparison.Ordinal).Trim('﻿', '\n', ' ');
    }
}
