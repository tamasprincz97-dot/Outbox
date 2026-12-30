using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Princz.Outbox.Persistence.EFCore;
using Princz.Outbox.Persistence.Npgsql;
using Princz.Outbox.Test.TestUtils;
using Xunit;

namespace Princz.Outbox.Test.TestCases;

/// <summary>The rules of the schema name, and that it changes every text of the library, or none of them for the default.</summary>
public sealed class OutboxSchemaNameTests
{
    private const string NoServer = "Host=127.0.0.1;Port=1;Username=nobody;Database=nothing";
    private static readonly string Longest = new('s', 59);

    public static TheoryData<OutboxStorageLayout> Layouts => [OutboxStorageLayout.SingleTable, OutboxStorageLayout.Split];

    /// <summary>
    /// The hash of all texts of the version before the schema setting. A new hash is right only for a change of the SQL that was
    /// meant for every database, together with its migration.
    /// </summary>
    [Fact]
    public void DefaultSchema_KeepsEveryTextByteForByte()
    {
        var texts = string.Join('\n', DefaultSchemaTexts.All()).Replace("\r\n", "\n", StringComparison.Ordinal);

        Assert.Equal("B3B45E3E2981FE037B3F2782A506D242BE20F5152B8DC411ED5E8FEEBB77F9AD", Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(texts))));
        foreach (var layout in new[] { OutboxStorageLayout.SingleTable, OutboxStorageLayout.Split })
        {
            Assert.Same(OutboxLayoutSql.For(layout), OutboxLayoutSql.For(layout, "outbox"));
            Assert.Equal(OutboxSchema.PostCreateSql(layout), OutboxSchema.PostCreateSql(layout, "outbox"));
        }
        Assert.Equal(OutboxPartitioning.FunctionsSql, OutboxPartitioning.FunctionsSqlFor("outbox"));
        Assert.Equal(OutboxPartitioning.PartitionLockKey, OutboxSchemaName.PartitionLockKey("outbox"));
        Assert.Equal(NpgsqlWalOutboxNotifier.DefaultPublication, OutboxSchemaName.Publication("outbox"));
    }

    [Theory]
    [MemberData(nameof(Layouts))]
    public void DefaultSchema_KeepsTheHistoryTableAndTheScript(OutboxStorageLayout layout)
    {
        var options = Options(layout, "outbox");
        Assert.Null(options.FindExtension<OutboxSchemaOptionsExtension>());
        Assert.Null(RelationalOptionsExtension.Extract(options).MigrationsHistoryTableSchema);

        var directory = AppContext.BaseDirectory;
        var file = layout == OutboxStorageLayout.Split ? "outbox-split.sql" : "outbox.sql";
        while (!File.Exists(Path.Combine(directory, "Princz.Outbox.Persistence.Npgsql", file))) directory = Path.GetDirectoryName(directory)!;
        Assert.Equal(File.ReadAllText(Path.Combine(directory, "Princz.Outbox.Persistence.Npgsql", file)), OutboxSchema.CreateSql(layout));
    }

    [Theory]
    [MemberData(nameof(Layouts))]
    public void AnotherSchema_LeavesNoDefaultNameInAnyText(OutboxStorageLayout layout)
    {
        var sql = OutboxLayoutSql.For(layout, "orders");
        // The two private templates are written for the default schema; their rewritten forms are InboxPurge and FunctionsSqlFor.
        var statements = DefaultSchemaTexts.Of(sql).Where(static t => !t.StartsWith("InboxPurgeSql", StringComparison.Ordinal)
            && !t.StartsWith("PendingShareSql", StringComparison.Ordinal) && !t.StartsWith("MessageTimeFunctionSql", StringComparison.Ordinal)
            && !t.StartsWith("SplitTypeId", StringComparison.Ordinal));
        var texts = statements.Append(sql.InboxPurge).Append(sql.EarlyWalk).Append(sql.EarlyRead).Append(sql.CountPaused).Append(OutboxSchema.PostCreateSql(layout, "orders")).Append(OutboxSchema.PayloadCompressionSql(layout, "orders"))
            .Append(OutboxSchema.ChurnFillFactorSql(layout, 80, "orders")).Append(OutboxSchema.CreateSql(layout, "orders"))
            .Append(OutboxPartitioning.EnableSql(layout, schema: "orders")).Append(OutboxPartitioning.FunctionsSqlFor("orders"));

        foreach (var text in texts)
        {
            Assert.DoesNotMatch(new Regex("""(?<!\w)outbox\.|'outbox'|SCHEMA (IF NOT EXISTS )?outbox\b"""), text);
        }
        Assert.Contains("orders.\"__EFMigrationsHistory\"", OutboxSchema.CreateSql(layout, "orders"), StringComparison.Ordinal);
        Assert.DoesNotMatch(new Regex("(?<!orders\\.)\"__EFMigrationsHistory\""), OutboxSchema.CreateSql(layout, "orders"));
        // One instance, so one text for each prepared statement.
        Assert.Same(sql, OutboxLayoutSql.For(layout, "orders"));
        Assert.NotSame(sql, OutboxLayoutSql.For(layout, "billing"));
        Assert.Same(NpgsqlInboxCommands.For("orders"), NpgsqlInboxCommands.For("orders"));
        Assert.NotSame(NpgsqlInboxCommands.For("orders"), NpgsqlInboxCommands.For("billing"));
    }

    [Theory]
    [MemberData(nameof(Layouts))]
    public void MigrationsOfAReadyMadeContext_NameOnlyItsSchema(OutboxStorageLayout layout)
    {
        using var context = Context(layout, "orders");
        var script = context.GetService<IMigrator>().GenerateScript(options: MigrationsSqlGenerationOptions.Idempotent);

        Assert.DoesNotMatch(new Regex("""(?<!\w)outbox\.|'outbox'|SCHEMA (IF NOT EXISTS )?outbox\b"""), script);
        Assert.Contains("orders.\"__EFMigrationsHistory\"", script, StringComparison.Ordinal);
        Assert.Contains(layout == OutboxStorageLayout.Split ? "CREATE TABLE orders.outbox_message_records" : "CREATE TABLE orders.outbox_messages", script, StringComparison.Ordinal);
    }

    [Fact]
    public void ModelOfAContextType_IsCachedForEachSchema()
    {
        using var first = Context(OutboxStorageLayout.Split, "orders");
        using var second = Context(OutboxStorageLayout.Split, "billing");
        using var again = Context(OutboxStorageLayout.Split, "orders");
        using var plain = Context(OutboxStorageLayout.Split, "outbox");

        Assert.Equal(["orders", "billing", "outbox"], new[] { first, second, plain }.Select(static c => OutboxModelLayout.SqlOf(c).Schema));
        Assert.Same(first.Model, again.Model);
        Assert.Equal("billing", OutboxModelLayout.InboxSchemaOf(second.Model));
    }

    [Fact]
    public void LongestName_LeavesRoomForEveryDerivedName()
    {
        Assert.Equal(Longest, OutboxSchemaName.Validate(Longest));
        Assert.Equal(63, OutboxSchemaName.Publication(Longest).Length);
        Assert.Throws<ArgumentException>(() => OutboxSchemaName.Validate(Longest + "s"));
        Assert.NotEqual(OutboxSchemaName.PartitionLockKey("orders"), OutboxSchemaName.PartitionLockKey("billing"));
        Assert.NotEqual(OutboxPartitioning.PartitionLockKey, OutboxSchemaName.PartitionLockKey("orders"));
        // Processes of every version must take the same lock.
        Assert.Equal(3060169414515280735L, OutboxSchemaName.PartitionLockKey("orders"));
    }

    public static TheoryData<string> RefusedNames =>
        ["", "Orders", "my-orders", "1orders", "orders ", "\u00f6rders", "a.b", "a\"b", "a'b", "pg_orders", "pg_", "user", "order", "table", "between",
            "public", "information_schema"];

    [Theory]
    [MemberData(nameof(RefusedNames))]
    public void RefusedName_StopsEveryRoute(string name)
    {
        using var source = NpgsqlDataSource.Create(NoServer);
        var services = new ServiceCollection();
        var routes = new Action[]
        {
            () => services.AddOutboxSchema(name),
            () => services.AddNpgsqlInboxServices(source, null, name),
            () => new NpgsqlPooledOutboxStore(source) { Schema = name }.Dispose(),
            () => new NpgsqlOutboxWriter(TestDataFactory.JsonOutboxSerializer, TimeProvider.System, schema: name),
            () => new NpgsqlOutboxUnitOfWorkProvider(source, TestDataFactory.JsonOutboxSerializer, TimeProvider.System, schema: name),
            () => _ = new NpgsqlWalOutboxNotifier(NoServer, schema: name),
            () => _ = OutboxSchema.CreateSql(OutboxStorageLayout.Split, name),
            () => _ = OutboxSchema.PostCreateSql(OutboxStorageLayout.Split, name),
            () => _ = OutboxSchema.PayloadCompressionSql(OutboxStorageLayout.Split, name),
            () => _ = OutboxSchema.ChurnFillFactorSql(OutboxStorageLayout.Split, 80, name),
            () => _ = OutboxPartitioning.EnableSql(OutboxStorageLayout.Split, schema: name),
            () => _ = OutboxPartitioning.FunctionsSqlFor(name),
            () => Npgsql(new DbContextOptionsBuilder<OutboxDbContext>()).UseOutboxSchema(name),
            () => new ModelBuilder().AddOutboxEntities(schema: name),
            () => _ = NpgsqlInboxCommands.For(name), // NpgsqlInbox.TryClaimAsync and TryClaimManyAsync
        };

        Assert.All(routes, static route => Assert.Contains("schema of the library's tables", Assert.ThrowsAny<ArgumentException>(route).Message, StringComparison.Ordinal));
        Assert.Empty(services);
    }

    [Theory]
    [InlineData("orders")]
    [InlineData("_orders2")]
    [InlineData("name")] // unreserved, so quote_ident leaves it as it is
    public void AcceptedName(string name) => Assert.Equal(name, OutboxSchemaName.Validate(name));

    [Fact]
    public void OneServiceHasOneSchema()
    {
        var services = new ServiceCollection().AddOutboxSchema("orders").AddOutboxSchema("orders");
        Assert.Contains("already uses the schema orders", Assert.Throws<InvalidOperationException>(() => services.AddOutboxSchema("billing")).Message, StringComparison.Ordinal);
        Assert.Throws<InvalidOperationException>(() => new ServiceCollection().AddOutboxSchema("orders").AddOutboxSchema("outbox"));

        var options = Npgsql(new DbContextOptionsBuilder<OutboxDbContext>()).UseOutboxSchema("orders").UseOutboxSchema("orders");
        Assert.Throws<InvalidOperationException>(() => options.UseOutboxSchema("billing"));
        Assert.Throws<InvalidOperationException>(() => options.UseOutboxSchema("outbox"));
        Assert.Contains("UseNpgsql before", Assert.Throws<InvalidOperationException>(() => new DbContextOptionsBuilder<OutboxDbContext>().UseOutboxSchema("orders")).Message, StringComparison.Ordinal);
    }

    private sealed class OwnContext(DbContextOptions<OwnContext> options) : DbContext(options);

    private sealed class MixedContext(DbContextOptions<MixedContext> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.AddOutboxEntities(schema: "orders");
            modelBuilder.ApplyConfiguration(new InboxMessageConfiguration());
        }
    }

    [Fact]
    public void ContextThatCannotFollowTheSetting_SaysSo()
    {
        using var own = new OwnContext(Npgsql(new DbContextOptionsBuilder<OwnContext>()).UseOutboxSchema("orders").Options);
        Assert.Contains("AddOutboxEntities", Assert.Throws<InvalidOperationException>(() => own.Model).Message, StringComparison.Ordinal);

        using var mixed = new MixedContext(Npgsql(new DbContextOptionsBuilder<MixedContext>()).Options);
        Assert.Contains("InboxMessageEntity to outbox", Assert.Throws<InvalidOperationException>(() => OutboxModelLayout.SqlOf(mixed)).Message, StringComparison.Ordinal);

        // EF's own key factory after the call gives the cached model of another schema.
        using var plain = Context(OutboxStorageLayout.SingleTable, "outbox");
        using var replaced = new OutboxDbContext(Npgsql(new DbContextOptionsBuilder<OutboxDbContext>()).UseModel(plain.Model).UseOutboxSchema("orders").Options);
        Assert.Contains("maps the schema outbox", Assert.Throws<InvalidOperationException>(() => OutboxModelLayout.SqlOf(replaced)).Message, StringComparison.Ordinal);
    }

    // The provider's method, without the schema of the run (TestSchemaOptions).
    private static DbContextOptionsBuilder<T> Npgsql<T>(DbContextOptionsBuilder<T> builder) where T : DbContext =>
        NpgsqlDbContextOptionsBuilderExtensions.UseNpgsql(builder, NoServer);

    private static DbContextOptions Options(OutboxStorageLayout layout, string schema) => layout == OutboxStorageLayout.Split
        ? Npgsql(new DbContextOptionsBuilder<OutboxSplitDbContext>()).UseOutboxSchema(schema).Options
        : Npgsql(new DbContextOptionsBuilder<OutboxDbContext>()).UseOutboxSchema(schema).Options;

    private static OutboxDbContext Context(OutboxStorageLayout layout, string schema) => layout == OutboxStorageLayout.Split
        ? new OutboxSplitDbContext((DbContextOptions<OutboxSplitDbContext>)Options(layout, schema))
        : new OutboxDbContext((DbContextOptions<OutboxDbContext>)Options(layout, schema));
}
