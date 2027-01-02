using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using Princz.Outbox.Test.ExampleServices.IntegrationEvents;
using Princz.Outbox.Test.TestUtils;
using Princz.Outbox.Test.TestUtils.PostgreSql;
using Xunit;
using Princz.Outbox.Persistence.EFCore;
using Princz.Outbox.Persistence.Npgsql;

namespace Princz.Outbox.Test.TestCases;

/// <summary>
/// REVISION 4 (4.11): optional id-range partitioning, for both layouts. Each test builds its own databases in the class's
/// container (EnsureCreated, then <see cref="OutboxPartitioning.EnableSql"/> for the partitioned ones), so the four
/// layout x mode combinations run side by side.
/// </summary>
public sealed class OutboxPartitioningTests(TestDbInDockerFixture fixture) : TestDbTestBase(fixture), IAsyncLifetime
{
    private static readonly IOutboxSerializer Serializer = new SystemTextJsonOutboxSerializer(new JsonSerializerOptions());
    private static readonly TimeSpan Hour = TimeSpan.FromHours(1);
    private readonly List<string> _created = [];

    public static TheoryData<OutboxStorageLayout> Layouts() => new() { OutboxStorageLayout.SingleTable, OutboxStorageLayout.Split };

    public static TheoryData<OutboxStorageLayout, bool> LayoutsAndModes() => new()
    {
        { OutboxStorageLayout.SingleTable, false }, { OutboxStorageLayout.SingleTable, true },
        { OutboxStorageLayout.Split, false }, { OutboxStorageLayout.Split, true },
    };

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        NpgsqlConnection.ClearAllPools();
        await using var administrator = new NpgsqlConnection(TestDbContextFactory.ConnectionString);
        await administrator.OpenAsync();
        foreach (var connectionString in _created)
        {
            await using var drop = new NpgsqlCommand(
                $"DROP DATABASE IF EXISTS {new NpgsqlConnectionStringBuilder(connectionString).Database} WITH (FORCE)", administrator);
            await drop.ExecuteNonQueryAsync();
        }
    }

    // ------------------------------------------------------------------ no database

    [Fact]
    public void EnableSqlAndFunctions_ContainNoBraces()
    {
        Assert.DoesNotContain('{', OutboxPartitioning.FunctionsSqlFor(TestSchema.Current));
        Assert.DoesNotContain('}', OutboxPartitioning.FunctionsSqlFor(TestSchema.Current));
        foreach (var layout in new[] { OutboxStorageLayout.SingleTable, OutboxStorageLayout.Split })
        {
            var sql = OutboxPartitioning.EnableSql(layout, TimeSpan.FromHours(6), 3, schema: TestSchema.Current);
            Assert.DoesNotContain('{', sql);
            Assert.DoesNotContain('}', sql);
            Assert.Contains("interval '21600 seconds', now(), 3)", sql, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void EnableSql_RejectsAnIntervalThatIsNotWholeSeconds_OrTooFewAhead()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => OutboxPartitioning.EnableSql(OutboxStorageLayout.SingleTable, TimeSpan.FromMilliseconds(1500), schema: TestSchema.Current));
        Assert.Throws<ArgumentOutOfRangeException>(() => OutboxPartitioning.EnableSql(OutboxStorageLayout.SingleTable, TimeSpan.Zero, schema: TestSchema.Current));
        Assert.Throws<ArgumentOutOfRangeException>(() => OutboxPartitioning.EnableSql(OutboxStorageLayout.SingleTable, ahead: 1, schema: TestSchema.Current));
    }

    [Theory]
    [MemberData(nameof(Layouts))]
    public void Statements_CarryThePruningQuals_AndThePurgeBound(OutboxStorageLayout layout)
    {
        var sql = OutboxLayoutSql.For(layout, TestSchema.Current);
        Assert.Contains("m.id = ANY($1::uuid[])", sql.Retry, StringComparison.Ordinal);
        foreach (var purge in new[] { sql.PurgeProcessed, sql.PurgeFailed })
        {
            Assert.Contains("id > $4 AND", purge, StringComparison.Ordinal);
            Assert.Contains(", $3)", purge, StringComparison.Ordinal); // LEAST(id_upper_bound($1), $3)
        }
        if (layout == OutboxStorageLayout.Split)
        {
            Assert.Contains("r.id = ANY($1::uuid[])", sql.DeleteMessage, StringComparison.Ordinal);
            Assert.Contains("r.id < $3", sql.PurgeProcessed, StringComparison.Ordinal);
            Assert.Contains("CROSS JOIN LATERAL", sql.FreshRead, StringComparison.Ordinal);
            Assert.Contains("CROSS JOIN LATERAL", sql.DueRead, StringComparison.Ordinal);
        }
    }

    [Theory]
    [MemberData(nameof(Layouts))]
    public void SaveWithCustomPlans_StartsWithTheSetLocal_AndIsOtherwiseUnchanged(OutboxStorageLayout layout)
    {
        var sql = OutboxLayoutSql.For(layout, TestSchema.Current);
        foreach (var completion in Completions(layout))
        {
            using var plain = new NpgsqlOutboxSaveCommand(sql, completion);
            using var custom = new NpgsqlOutboxSaveCommand(sql, completion, customPlans: true);
            foreach (var (complete, retry) in new[] { (true, false), (false, true), (true, true), (false, false) })
                Assert.Equal("SET LOCAL plan_cache_mode = force_custom_plan;\n" + plain.TextOf(complete, retry), custom.TextOf(complete, retry));
            if (completion == OutboxCompletion.DeleteInline)
                Assert.Equal("SET LOCAL plan_cache_mode = force_custom_plan;\n" + plain.TextOf(true, true, mark: true), custom.TextOf(true, true, mark: true));
        }
    }

    [Fact]
    public void OutboxPurged_PartitionCountsDefaultToZero()
    {
        var purged = new OutboxPurged(1, 2, 3);
        Assert.Equal(0, purged.PartitionsCreated);
        Assert.Equal(0, purged.PartitionsDropped);
    }

    private static OutboxOptions ValidOptions() => new()
    {
        CleanupInterval = TimeSpan.FromSeconds(60),
        MaxIdClockSkew = TimeSpan.FromSeconds(5),
        MaxIdAge = TimeSpan.FromSeconds(30),
        ProcessedRetentionDuration = TimeSpan.FromSeconds(60),
        FailedRetentionDuration = TimeSpan.FromSeconds(60),
        InboxRetentionDuration = TimeSpan.FromSeconds(300),
        PublishBatchTimeout = TimeSpan.FromSeconds(30),
        BatchReadTimeout = TimeSpan.FromSeconds(30),
    };

    [Fact]
    public void Validator_EveryRule_AtItsBoundary()
    {
        // The E12 -P arm: Interval 15 s, Ahead 9 (135 s >= 5 + 2 * 60 = 125), 14 partitions.
        var p = new OutboxPartitioning { Interval = TimeSpan.FromSeconds(15), Ahead = 9, MaxPartitions = 14, DetachTimeout = TimeSpan.FromSeconds(61) };
        var o = ValidOptions();
        Assert.Null(OutboxPartitioning.Validate(p, o));

        // 1. whole seconds, >= 1 s; Ahead >= 2
        Assert.NotNull(OutboxPartitioning.Validate(p with { Interval = TimeSpan.FromMilliseconds(15500) }, o));
        Assert.NotNull(OutboxPartitioning.Validate(p with { Interval = TimeSpan.Zero }, o));
        Assert.NotNull(OutboxPartitioning.Validate(p with { Ahead = 1 }, o));
        // 2. Interval * Ahead >= skew + 2 * CleanupInterval: exactly 125 s passes, 124 fails
        Assert.Null(OutboxPartitioning.Validate(p with { Interval = TimeSpan.FromSeconds(25), Ahead = 5, MaxPartitions = 100 }, o));
        Assert.NotNull(OutboxPartitioning.Validate(p with { Interval = TimeSpan.FromSeconds(31), Ahead = 4 }, o));
        Assert.NotNull(OutboxPartitioning.Validate(p, Tweak(o, x => x.MaxIdClockSkew = TimeSpan.FromSeconds(16))));
        // 3. MaxIdAge set, > 0, MaxIdAge + skew <= ProcessedRetention (exactly equal passes)
        Assert.NotNull(OutboxPartitioning.Validate(p, Tweak(o, x => x.MaxIdAge = null)));
        Assert.NotNull(OutboxPartitioning.Validate(p, Tweak(o, x => x.MaxIdAge = TimeSpan.Zero)));
        Assert.Null(OutboxPartitioning.Validate(p, Tweak(o, x => x.MaxIdAge = TimeSpan.FromSeconds(55))));
        Assert.NotNull(OutboxPartitioning.Validate(p, Tweak(o, x => x.MaxIdAge = TimeSpan.FromSeconds(56))));
        // 4. ceil(retention / Interval) + Ahead + 1 <= MaxPartitions: 4 + 9 + 1 = 14
        Assert.NotNull(OutboxPartitioning.Validate(p with { MaxPartitions = 13 }, o));
        Assert.NotNull(OutboxPartitioning.Validate(p, Tweak(o, x => x.ProcessedRetentionDuration = TimeSpan.FromSeconds(61))));
        // 5. DetachTimeout > PublishBatchTimeout + BatchReadTimeout
        Assert.NotNull(OutboxPartitioning.Validate(p with { DetachTimeout = TimeSpan.FromSeconds(60) }, o));
        // Registration derives DetachTimeout = max(2 min, 2 * publish + read).
        Assert.Equal(TimeSpan.FromMinutes(2), p.WithDetachTimeout(o).DetachTimeout);
        Assert.Equal(TimeSpan.FromSeconds(230), p.WithDetachTimeout(Tweak(o, x => x.PublishBatchTimeout = TimeSpan.FromSeconds(100))).DetachTimeout);
        // A larger value set by the application is kept.
        Assert.Equal(TimeSpan.FromMinutes(10), (p with { DetachTimeout = TimeSpan.FromMinutes(10) }).WithDetachTimeout(o).DetachTimeout);
    }

    private static OutboxOptions Tweak(OutboxOptions o, Action<OutboxOptions> change)
    {
        var copy = ValidOptions();
        change(copy);
        return copy;
    }

    [Fact]
    public void AddOutboxPartitioning_SetsMaxIdAgeOnlyWhenNull_AndRegistersCleanupOnce_AndValidates()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddOutboxPartitioning(TimeSpan.FromDays(1));
        services.AddOutboxPartitioning(TimeSpan.FromDays(1));
        Assert.Single(services, d => d.ServiceType == typeof(IHostedService) && d.ImplementationType == typeof(OutboxCleanupService));
        using (var sp = services.BuildServiceProvider())
            Assert.Equal(TimeSpan.FromDays(1), sp.GetRequiredService<IOptions<OutboxOptions>>().Value.MaxIdAge);

        var configured = new ServiceCollection();
        configured.Configure<OutboxOptions>(o => o.MaxIdAge = TimeSpan.FromHours(2));
        configured.AddOutboxPartitioning(runCleanupService: false);
        Assert.DoesNotContain(configured, d => d.ImplementationType == typeof(OutboxCleanupService));
        using (var sp = configured.BuildServiceProvider())
            Assert.Equal(TimeSpan.FromHours(2), sp.GetRequiredService<IOptions<OutboxOptions>>().Value.MaxIdAge);

        // The validator runs: 1 h partitions with 7 days of retention are 7 * 24 + 7 + 1 > 48.
        var tooMany = new ServiceCollection();
        tooMany.AddOutboxPartitioning(TimeSpan.FromHours(1), runCleanupService: false);
        using (var sp = tooMany.BuildServiceProvider())
            Assert.Throws<OptionsValidationException>(() => sp.GetRequiredService<IOptions<OutboxOptions>>().Value);
    }

    [Fact]
    public async Task AddOutboxPartitioning_SetsPartitioningOnTheStoresOfBothPaths_WithDetachTimeoutFromPublishBatchTimeout()
    {
        using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
#pragma warning disable CS0618 // Verify compatibility with existing Lanes configurations.
        foreach (var connections in new[] { OutboxDispatchConnections.Pooled, OutboxDispatchConnections.Lanes })
#pragma warning restore CS0618
        {
            var npgsql = new ServiceCollection();
            npgsql.AddLogging();
            npgsql.AddSingleton(Serializer);
            npgsql.Configure<OutboxOptions>(o => o.PublishBatchTimeout = TimeSpan.FromMinutes(3));
            npgsql.AddTestSchema().AddNpgsqlOutboxServices(source, connections: connections);
            npgsql.AddOutboxPartitioning(TimeSpan.FromHours(12), ahead: 4);
            await using var sp = npgsql.BuildServiceProvider();
            var store = Assert.IsType<NpgsqlOutboxStore>(sp.GetRequiredService<IOutboxStore>(), exactMatch: false);
            Assert.Equal(TimeSpan.FromHours(12), store.Partitioning!.Interval);
            Assert.Equal(4, store.Partitioning.Ahead);
            Assert.Equal(TimeSpan.FromSeconds(390), store.Partitioning.DetachTimeout); // 2 * 180 + 30
            Assert.Contains(npgsql, d => d.ImplementationType == typeof(OutboxSchemaCheck));

            var ef = new ServiceCollection();
            ef.AddLogging();
            ef.AddDbContextFactory<OutboxDbContext>(b => b.UseNpgsql(TestDbContextFactory.ConnectionString));
            ef.AddOutboxPartitioning();
            ef.AddOutboxServices<OutboxDbContext>(connections);
            await using var efSp = ef.BuildServiceProvider();
            var efStore = Assert.IsType<NpgsqlOutboxStore>(efSp.GetRequiredService<IOutboxStore>(), exactMatch: false);
            Assert.Equal(TimeSpan.FromDays(1), efStore.Partitioning!.Interval);
            Assert.Equal(TimeSpan.FromMinutes(2), efStore.Partitioning.DetachTimeout);
        }
    }

    /// <summary>
    /// The overload that takes the whole OutboxPartitioning reaches the stores of both paths with its DetachTimeout. A smaller
    /// value is still raised to what the dispatch timeouts need.
    /// </summary>
    [Fact]
    public async Task AddOutboxPartitioning_WithTheWholeRecord_SetsItsDetachTimeoutOnTheStoresOfBothPaths()
    {
        using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        var partitioning = new OutboxPartitioning { Interval = TimeSpan.FromHours(12), Ahead = 4, DetachTimeout = TimeSpan.FromMinutes(10) };

        var npgsql = new ServiceCollection();
        npgsql.AddLogging();
        npgsql.AddSingleton(Serializer);
        npgsql.AddTestSchema().AddNpgsqlOutboxServices(source);
        npgsql.AddOutboxPartitioning(partitioning, runCleanupService: false);
        Assert.DoesNotContain(npgsql, d => d.ImplementationType == typeof(OutboxCleanupService));
        await using (var sp = npgsql.BuildServiceProvider())
        {
            var store = Assert.IsType<NpgsqlOutboxStore>(sp.GetRequiredService<IOutboxStore>(), exactMatch: false);
            Assert.Equal(partitioning, store.Partitioning);
        }

        var ef = new ServiceCollection();
        ef.AddLogging();
        ef.AddDbContextFactory<OutboxDbContext>(b => b.UseNpgsql(TestDbContextFactory.ConnectionString));
        ef.AddOutboxPartitioning(partitioning with { DetachTimeout = TimeSpan.FromSeconds(61) }, runCleanupService: true);
        ef.AddOutboxServices<OutboxDbContext>();
        Assert.Contains(ef, d => d.ImplementationType == typeof(OutboxCleanupService));
        await using (var efSp = ef.BuildServiceProvider())
        {
            var efStore = Assert.IsType<NpgsqlOutboxStore>(efSp.GetRequiredService<IOutboxStore>(), exactMatch: false);
            Assert.Equal(partitioning with { DetachTimeout = TimeSpan.FromMinutes(2) }, efStore.Partitioning);
        }
    }

    /// <summary>
    /// Npgsql arms CancelAfter with the command timeout, so a DetachTimeout above 4,294,967 s made every cleanup throw
    /// ArgumentOutOfRangeException. Such a value, and one of zero or less, is refused where it is given: by the overload that
    /// takes it, by the store's Partitioning, and by the validator for the value registration derives.
    /// </summary>
    [Fact]
    public void DetachTimeout_OutsideWhatNpgsqlTakes_IsRefusedWhereItIsGiven()
    {
        var largest = TimeSpan.FromSeconds(4_294_967);
        Assert.Equal(largest, OutboxPartitioning.MaxDetachTimeout);
        foreach (var bad in new[] { largest + TimeSpan.FromTicks(1), TimeSpan.MaxValue, TimeSpan.Zero, TimeSpan.FromSeconds(-1) })
        {
            var p = new OutboxPartitioning { DetachTimeout = bad };
            Assert.Contains("DetachTimeout", Assert.Throws<ArgumentOutOfRangeException>(() => new ServiceCollection().AddOutboxPartitioning(p, true)).Message);
            using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
            Assert.Contains("DetachTimeout", Assert.Throws<ArgumentOutOfRangeException>(() => new NpgsqlPooledOutboxStore(source) { Schema = TestSchema.Current, Partitioning = p }).Message);
        }
        using (var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString))
        using (var store = new NpgsqlPooledOutboxStore(source) { Schema = TestSchema.Current, Partitioning = new OutboxPartitioning { DetachTimeout = largest } })
            Assert.Equal(largest, store.Partitioning!.DetachTimeout);

        // The derived value: 2 * 25 days + 30 s is above the largest; the validator says so instead of letting cleanup fail.
        var o = ValidOptions();
        var p13 = new OutboxPartitioning { Interval = TimeSpan.FromSeconds(15), Ahead = 9, MaxPartitions = 14 };
        Assert.Null(OutboxPartitioning.Validate((p13 with { DetachTimeout = largest }).WithDetachTimeout(o), o));
        var derived = p13.WithDetachTimeout(Tweak(o, x => x.PublishBatchTimeout = TimeSpan.FromDays(25)));
        Assert.Contains("DetachTimeout", OutboxPartitioning.Validate(derived, o));

        // A PublishBatchTimeout too large for TimeSpan arithmetic is a validation failure, not an OverflowException.
        var services = new ServiceCollection();
        services.Configure<OutboxOptions>(x => x.PublishBatchTimeout = TimeSpan.MaxValue);
        services.AddOutboxPartitioning(runCleanupService: false);
        using var sp = services.BuildServiceProvider();
        Assert.Throws<OptionsValidationException>(() => sp.GetRequiredService<IOptions<OutboxOptions>>().Value);
    }

    // ------------------------------------------------------------------ database helpers

    private sealed record Db(string ConnectionString, OutboxStorageLayout Layout, bool Partitioned, NpgsqlDataSource Source)
    {
        public OutboxLayoutSql Sql => OutboxLayoutSql.For(Layout, TestSchema.Current);
        public string Guard => OutboxPartitioning.GuardTable(Sql);
        public string? Other => OutboxPartitioning.OtherTable(Sql);
    }

    private async Task<Db> CreateDatabaseAsync(OutboxStorageLayout layout, bool partitioned, TimeSpan? interval = null, int ahead = 3)
    {
        await using var administrator = new NpgsqlConnection(TestDbContextFactory.ConnectionString);
        await administrator.OpenAsync();
        var name = "part_" + Guid.NewGuid().ToString("N");
        await using (var create = new NpgsqlCommand($"CREATE DATABASE {name}", administrator))
            await create.ExecuteNonQueryAsync();
        var connectionString = new NpgsqlConnectionStringBuilder(TestDbContextFactory.ConnectionString) { Database = name }.ConnectionString;
        _created.Add(connectionString);
        await using (var context = OutboxContentColumnsTests.CreateContext(layout, connectionString))
        {
            await context.Database.EnsureCreatedAsync();
            await context.Database.ExecuteSqlRawAsync(OutboxSchema.PostCreateSql(layout, schema: TestSchema.Current));
            await context.Database.ExecuteSqlRawAsync(
                TestSchema.In("INSERT INTO outbox.outbox_message_types (id, assembly_qualified_type_name) VALUES ({0}, {1})"),
                TestDataFactory.ProductAddedEventTypeId, typeof(ProductAddedEvent).AssemblyQualifiedName!);
        }
        var source = NpgsqlDataSource.Create(connectionString);
        if (partitioned) await ExecuteAsync(source, OutboxPartitioning.EnableSql(layout, interval ?? TimeSpan.FromDays(1), ahead, schema: TestSchema.Current));
        return new Db(connectionString, layout, partitioned, source);
    }

    private static async Task ExecuteAsync(NpgsqlDataSource source, string sql, params object[] parameters)
    {
        await using var command = source.CreateCommand(sql);
        foreach (var parameter in parameters) command.Parameters.Add(new NpgsqlParameter { Value = parameter });
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<T> ScalarAsync<T>(NpgsqlDataSource source, string sql, params object[] parameters)
    {
        await using var command = source.CreateCommand(sql);
        foreach (var parameter in parameters) command.Parameters.Add(new NpgsqlParameter { Value = parameter });
        return (T)(await command.ExecuteScalarAsync())!;
    }

    /// <summary>Inserts one message with exactly this id through the layout's insert statement (no writer checks).</summary>
    private static Task InsertAsync(Db db, Guid id) =>
        ExecuteAsync(db.Source, db.Sql.Insert, id, TestDataFactory.ProductAddedEventTypeId, (short)OutboxContentFormat.Json,
            (short)OutboxContentEncoding.None, DBNull.Value, DBNull.Value, "{}"u8.ToArray(), DBNull.Value);

    private sealed record Part(string Name, Guid Lo, Guid Hi, bool Attached, bool Pending)
    {
        public DateTime LoTime => OutboxMessageIds.GetTimestamp(Lo).UtcDateTime;
        public DateTime HiTime => OutboxMessageIds.GetTimestamp(Hi).UtcDateTime;
    }

    private static async Task<List<Part>> PartsAsync(Db db, string table)
    {
        var parts = new List<Part>();
        await using var command = db.Source.CreateCommand(
            TestSchema.In("SELECT t.part::text, t.lo, t.hi, t.attached, t.detach_pending FROM outbox.partition_tables($1::regclass) t ORDER BY t.lo"));
        command.Parameters.AddWithValue(TestSchema.In("outbox.") + table);
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
            parts.Add(new Part(reader.GetString(0), reader.GetGuid(1), reader.GetGuid(2), reader.GetBoolean(3), reader.GetBoolean(4)));
        return parts;
    }

    /// <summary>Inserts <paramref name="count"/> pending messages 1 ms apart from <paramref name="from"/> on, in one statement.</summary>
    private static Task SeedAsync(Db db, DateTime from, int count) =>
        ExecuteAsync(db.Source, TestSchema.In($"""
            WITH r AS (SELECT outbox.id_upper_bound($1::timestamptz + (g * interval '1 ms')) AS base, g FROM generate_series(1, {count}) g),
                 ids AS (SELECT (left(base::text, 24) || lpad(to_hex(g), 12, '0'))::uuid AS id FROM r)
            {(db.Layout == OutboxStorageLayout.Split
                ? ", rec AS (INSERT INTO outbox.outbox_message_records (id, type_id, content_format, content_encoding, content) SELECT id, 1, 1, 0, '\\x7b7d' FROM ids) " +
                  "INSERT INTO outbox.outbox_message_state (id) SELECT id FROM ids"
                : "INSERT INTO outbox.outbox_messages (id, type_id, content_format, content_encoding, content) SELECT id, 1, 1, 0, '\\x7b7d' FROM ids")}
            """), from);

    /// <summary>The completion modes; both layouts take each.</summary>
    internal static OutboxCompletion[] Completions(OutboxStorageLayout layout) =>
        [OutboxCompletion.MarkProcessed, OutboxCompletion.DeleteMessage, OutboxCompletion.DeleteInline];

    private static NpgsqlPooledOutboxStore Store(Db db, TimeProvider clock, OutboxPartitioning? partitioning = null, ILogger? logger = null,
        OutboxCompletion completion = OutboxCompletion.MarkProcessed) =>
        new(db.Source)
        {
            Schema = TestSchema.Current, Layout = db.Layout, Completion = completion, TimeProvider = clock, Logger = logger,
            Partitioning = db.Partitioned ? partitioning ?? new OutboxPartitioning { Interval = TimeSpan.FromDays(1), Ahead = 3 } : null,
        };

    private static async Task<int> CountAsync(Db db, string table) =>
        (int)await ScalarAsync<long>(db.Source, TestSchema.In($"SELECT count(*) FROM outbox.{table}"));

    // ------------------------------------------------------------------ schema

    [Fact]
    public async Task UuidConstant_OfAnExpressionItCannotRead_RaisesInsteadOfReturningNull()
    {
        var db = await CreateDatabaseAsync(OutboxStorageLayout.SingleTable, partitioned: true);
        await using (var create = db.Source.CreateCommand(TestSchema.In("CREATE TABLE outbox.not_bounds (x int CONSTRAINT not_bounds_x CHECK (x > 0))")))
            await create.ExecuteNonQueryAsync();

        var error = await Assert.ThrowsAsync<PostgresException>(() => ScalarAsync<Guid>(db.Source,
            TestSchema.In("SELECT outbox.uuid_constant(conbin, 1) FROM pg_constraint WHERE conname = $1"), "not_bounds_x"));
        Assert.Contains("cannot read uuid constant 1", error.MessageText, StringComparison.Ordinal);
    }

    /// <summary>
    /// partition_guard on a table another instance dropped after the caller resolved it: the regclass then prints as a bare
    /// OID, which used to make the guard's query a syntax error (42601) that ended the whole purge. It now raises 42P01, which
    /// GuardAsync reads as "dropped meanwhile".
    /// </summary>
    [Theory]
    [MemberData(nameof(Layouts))]
    public async Task PartitionGuard_OfATableDroppedAfterItWasResolved_Raises42P01_NotASyntaxError(OutboxStorageLayout layout)
    {
        var db = await CreateDatabaseAsync(layout, partitioned: true);
        await ExecuteAsync(db.Source, TestSchema.In("CREATE TABLE outbox.outbox_messages_p20261209100000 ") +
            "(processed_on_utc timestamptz, failed_permanently_on_utc timestamptz, next_retry_at timestamptz)");
        var oid = await ScalarAsync<long>(db.Source, TestSchema.In("SELECT 'outbox.outbox_messages_p20261209100000'::regclass::oid::bigint"));
        await ExecuteAsync(db.Source, TestSchema.In("DROP TABLE outbox.outbox_messages_p20261209100000"));

        var error = await Assert.ThrowsAsync<PostgresException>(() =>
            ScalarAsync<bool>(db.Source, TestSchema.In("SELECT outbox.partition_guard($1::bigint::oid::regclass, now(), now())"), oid));
        Assert.Equal("42P01", error.SqlState);
    }

    /// <summary>Refresh the installed function while a quoted table contains a pending row.</summary>
    [Theory]
    [MemberData(nameof(Layouts))]
    public async Task PartitionGuard_RefreshOnAPopulatedDatabase_IsRepeatableAndPreservesPendingRows(OutboxStorageLayout layout)
    {
        var db = await CreateDatabaseAsync(layout, partitioned: true);
        await ExecuteAsync(db.Source, TestSchema.In("CREATE TABLE outbox.\"Guard Probe\" ") +
            "(processed_on_utc timestamptz, failed_permanently_on_utc timestamptz, next_retry_at timestamptz)");
        var guard = TestSchema.In("SELECT outbox.partition_guard('outbox.\"Guard Probe\"'::regclass, now(), now())");

        Assert.True(await ScalarAsync<bool>(db.Source, guard));
        await ExecuteAsync(db.Source, TestSchema.In("INSERT INTO outbox.\"Guard Probe\" DEFAULT VALUES"));
        Assert.False(await ScalarAsync<bool>(db.Source, guard));

        // Stand in for a previously installed function with the same signature but a distinguishable result.
        await ExecuteAsync(db.Source, TestSchema.In("""
            CREATE OR REPLACE FUNCTION outbox.partition_guard(part regclass, processed_before timestamptz, failed_before timestamptz)
            RETURNS boolean LANGUAGE sql STABLE AS 'SELECT true'
            """));
        Assert.True(await ScalarAsync<bool>(db.Source, guard));

        for (var pass = 0; pass < 2; pass++)
        {
            await ExecuteAsync(db.Source, OutboxPartitioning.FunctionsSqlFor(TestSchema.Current));
            Assert.False(await ScalarAsync<bool>(db.Source, guard));
        }
        await ExecuteAsync(db.Source, TestSchema.In("DELETE FROM outbox.\"Guard Probe\""));
        Assert.True(await ScalarAsync<bool>(db.Source, guard));
    }

    [Theory]
    [MemberData(nameof(Layouts))]
    public async Task EnableSql_PartitionsEveryTable_Contiguously_WithTheMigrationsKeysAndIndexes_AndNoForeignKeyOrDefault(OutboxStorageLayout layout)
    {
        var before = DateTime.UtcNow;
        var plain = await CreateDatabaseAsync(layout, partitioned: false);
        var db = await CreateDatabaseAsync(layout, partitioned: true, TimeSpan.FromDays(1), ahead: 3);
        var after = DateTime.UtcNow;

        foreach (var table in db.Sql.Tables)
        {
            Assert.Equal("p", (await ScalarAsync<char>(db.Source, "SELECT relkind FROM pg_class WHERE oid = $1::regclass", TestSchema.In("outbox.") + table)).ToString());
            var parts = await PartsAsync(db, table);
            Assert.All(parts, p => Assert.True(p.Attached && !p.Pending));
            // From the day before now through now + 3 days, contiguous, each named by its UTC lower bound.
            Assert.Equal(before.Date.AddDays(-1), parts[0].LoTime);
            Assert.True(parts[^1].HiTime >= after.AddDays(3));
            for (var i = 1; i < parts.Count; i++) Assert.Equal(parts[i - 1].Hi, parts[i].Lo);
            Assert.All(parts, p => Assert.Equal(TestSchema.In($"outbox.{table}_p{p.LoTime:yyyyMMddHHmmss}"), p.Name));
            // Every partition carries its own bounds CHECK.
            Assert.Equal(parts.Count, (int)await ScalarAsync<long>(db.Source,
                "SELECT count(*) FROM pg_constraint k JOIN pg_class c ON c.oid = k.conrelid WHERE k.conname = c.relname || '_bounds' AND c.relname LIKE $1",
                table + "\\_p%"));
            // Every partition has its table's storage parameters, and its primary key fillfactor 100 (REVISION 6).
            Assert.Equal(parts.Count, (int)await ScalarAsync<long>(db.Source,
                "SELECT count(*) FROM pg_class c WHERE c.relname LIKE $1 AND c.relkind = 'r' AND array_to_string(c.reloptions, ', ') = replace($2, ' = ', '=')",
                table + "\\_p%", OutboxSchema.StorageSqlOf(table)));
            Assert.Equal(parts.Count, (int)await ScalarAsync<long>(db.Source,
                "SELECT count(*) FROM pg_index x JOIN pg_class c ON c.oid = x.indrelid JOIN pg_class i ON i.oid = x.indexrelid " +
                "WHERE x.indisprimary AND c.relname LIKE $1 AND c.relkind = 'r' AND i.reloptions = ARRAY['fillfactor=100']",
                table + "\\_p%"));
            // The parent's PK and indexes equal the plain (EF-created) table's, by name and definition.
            var indexes = TestSchema.In("SELECT string_agg(indexname || ': ' || replace(indexdef, 'ONLY ', ''), E'\\n' ORDER BY indexname) FROM pg_indexes WHERE schemaname = 'outbox' AND tablename = $1");
            Assert.Equal(await ScalarAsync<string>(plain.Source, indexes, table), await ScalarAsync<string>(db.Source, indexes, table));
            Assert.Equal(0L, await ScalarAsync<long>(db.Source,
                "SELECT count(*) FROM pg_partitioned_table WHERE partrelid = $1::regclass AND partdefid <> 0", TestSchema.In("outbox.") + table));
        }
        if (layout == OutboxStorageLayout.Split)
            Assert.Equal((await PartsAsync(db, db.Other!)).Select(p => (p.Lo, p.Hi)), (await PartsAsync(db, db.Guard)).Select(p => (p.Lo, p.Hi)));
        Assert.Equal(0L, await ScalarAsync<long>(db.Source,
            TestSchema.In("SELECT count(*) FROM pg_constraint k JOIN pg_class c ON c.oid = k.conrelid WHERE k.contype = 'f' AND c.relnamespace = 'outbox'::regnamespace")));

        // A second EnableSql is a no-op.
        var count = (await PartsAsync(db, db.Guard)).Count;
        await ExecuteAsync(db.Source, OutboxPartitioning.EnableSql(layout, TimeSpan.FromDays(1), 3, schema: TestSchema.Current));
        Assert.Equal(count, (await PartsAsync(db, db.Guard)).Count);

        // EnableSql on a database holding one row raises 55000 and changes nothing.
        await InsertAsync(plain, OutboxMessageIds.New());
        var e = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(plain.Source, OutboxPartitioning.EnableSql(layout, schema: TestSchema.Current)));
        Assert.Equal("55000", e.SqlState);
        Assert.Equal("r", (await ScalarAsync<char>(plain.Source, "SELECT relkind FROM pg_class WHERE oid = $1::regclass", TestSchema.In("outbox.") + plain.Guard)).ToString());
        Assert.Equal(1, await CountAsync(plain, plain.Guard));
    }

    // ------------------------------------------------------------------ routing and the store contract on all four databases

    [Theory]
    [MemberData(nameof(LayoutsAndModes))]
    public async Task EveryWriter_RoutesByIdTime_AndTheStoreClaimsCompletesRetriesAndPurges(OutboxStorageLayout layout, bool partitioned)
    {
        var db = await CreateDatabaseAsync(layout, partitioned);
        var clock = new ManualClock(DateTimeOffset.UtcNow);
        var ids = new List<Guid>();
        var writers = new[] { "v1", "array", "copy", "ef", "interceptor", "v1", "array", "v1" };
        for (var i = 0; i < writers.Length; i++)
        {
            var writer = writers[i];
            // Distinct, increasing id times, so claim order is write order.
            var message = Message(clock.GetUtcNow() - TimeSpan.FromMilliseconds(10 * (writers.Length - i)));
            ids.Add(message.OutboxMessageId);
            await WriteAsync(db, writer, clock, message);
        }

        if (partitioned)
        {
            // Each row sits in the partition whose bounds hold its id time.
            foreach (var table in db.Sql.Tables)
            {
                await using var routed = db.Source.CreateCommand(TestSchema.In($"SELECT id, tableoid::regclass::text FROM outbox.{table}"));
                await using var reader = await routed.ExecuteReaderAsync();
                var rows = 0;
                while (await reader.ReadAsync())
                {
                    rows++;
                    Assert.Equal(TestSchema.In($"outbox.{table}_p{OutboxMessageIds.GetTimestamp(reader.GetGuid(0)).UtcDateTime.Date:yyyyMMddHHmmss}"), reader.GetString(1));
                }
                Assert.Equal(ids.Count, rows);
            }
            // A duplicate id raises 23505 (the parent PK is global).
            var duplicate = await Assert.ThrowsAsync<PostgresException>(() => InsertAsync(db, ids[0]));
            Assert.Equal("23505", duplicate.SqlState);
        }

        // Two messages per valid completion mode, in id order.
        var completions = Completions(layout);
        for (var k = 0; k < completions.Length; k++)
        {
            using var store = Store(db, clock, completion: completions[k]);
            var first = ids[2 * k];
            var second = ids[2 * k + 1];
            await using (var batch = await store.ReadBatchAsync(2))
            {
                Assert.Equal([first, second], batch.Messages.Select(m => m.Id));
                await batch.SaveAsync(new[] { first }, new[] { new OutboxRetry(second, 0, "boom", TimeSpan.Zero) });
            }
            await using (var due = await store.ReadBatchAsync(10, OutboxReadLane.Due))
            {
                var retried = Assert.Single(due.Messages);
                Assert.Equal(second, retried.Id);
                Assert.Equal(1, retried.RetryCount);
                await due.SaveAsync(new[] { second }, ReadOnlyMemory<OutboxRetry>.Empty);
            }
        }
        // MarkProcessed keeps its completions as history; DeleteMessage and DeleteInline (small rows, stored inline) removed
        // their two messages each. Ids 6 and 7 stay pending.
        var split = db.Other is not null;
        Assert.Equal(4, await CountAsync(db, db.Guard));
        if (split) Assert.Equal(4, await CountAsync(db, db.Other!));
        using (var store = Store(db, clock))
        {
            var purged = await store.PurgeAsync(DateTime.UtcNow.AddMinutes(1), DateTime.UtcNow.AddMinutes(1), DateTime.UtcNow, 100);
            // Plain: the two processed rows go by row purge. Partitioned: their partition (today) ends after the cutoff, so
            // nothing is deleted yet (rows live until their whole partition qualifies); yesterday's empty partition is dropped.
            Assert.Equal(partitioned ? 0 : 2, purged.Processed);
            Assert.Equal(partitioned ? 1 : 0, purged.PartitionsDropped);
        }
        Assert.Equal(partitioned ? 4 : 2, await CountAsync(db, db.Guard));
        if (split) Assert.Equal(partitioned ? 4 : 2, await CountAsync(db, db.Other!));
    }

    private static ProductAddedEvent Message(DateTimeOffset at) => new()
    {
        Id = 1, Name = "p", CreationDate = DateTime.UtcNow, OutboxMessageId = OutboxMessageIds.New(at),
    };

    private static async Task WriteAsync(Db db, string writer, TimeProvider clock, ProductAddedEvent message, TimeSpan? maxIdAge = null)
    {
        if (writer == "interceptor")
        {
            await using var context = OutboxContentColumnsTests.CreateContext(db.Layout, db.ConnectionString,
                new OutboxSaveChangesInterceptor(Serializer, clock, maxIdAge: maxIdAge));
            OutboxSaveChangesInterceptor.AddPendingMessage(context, message);
            await context.SaveChangesAsync();
            return;
        }
        IOutboxUnitOfWorkProvider provider = writer switch
        {
            "ef" when db.Layout == OutboxStorageLayout.Split => new EFCoreOutboxUnitOfWorkProvider<OutboxSplitDbContext>(
                new OutboxContentColumnsTests.Factory<OutboxSplitDbContext>(() => (OutboxSplitDbContext)OutboxContentColumnsTests.CreateContext(db.Layout, db.ConnectionString)),
                Serializer, clock, maxIdAge: maxIdAge),
            "ef" => new EFCoreOutboxUnitOfWorkProvider<OutboxDbContext>(
                new OutboxContentColumnsTests.Factory<OutboxDbContext>(() => OutboxContentColumnsTests.CreateContext(db.Layout, db.ConnectionString)),
                Serializer, clock, maxIdAge: maxIdAge),
            _ => new NpgsqlOutboxUnitOfWorkProvider(db.Source, Serializer, clock,
                writerMode: writer == "array" ? OutboxWriterMode.Array : writer == "copy" ? OutboxWriterMode.Copy : OutboxWriterMode.Batch,
                layout: db.Layout, maxIdAge: maxIdAge, schema: TestSchema.Current),
        };
        await using var unit = await provider.CreateUnitOfWorkAsync();
        unit.AddOutboxMessage(message);
        await unit.CommitAsync();
    }

    [Theory]
    [MemberData(nameof(Layouts))]
    public async Task MaxIdAge_RejectsOldIdsOnEveryWritePath_AndAnIdBelowTheOldestPartitionRaises23514(OutboxStorageLayout layout)
    {
        var db = await CreateDatabaseAsync(layout, partitioned: true);
        var clock = new ManualClock(DateTimeOffset.UtcNow);
        var age = TimeSpan.FromHours(1);
        foreach (var writer in new[] { "v1", "array", "copy", "ef", "interceptor" })
        {
            var old = Message(clock.GetUtcNow() - age - TimeSpan.FromMilliseconds(1));
            await Assert.ThrowsAsync<ArgumentException>(() => WriteAsync(db, writer, clock, old, age));
            await WriteAsync(db, writer, clock, Message(clock.GetUtcNow() - age + TimeSpan.FromMilliseconds(1)), age);
        }
        Assert.Equal(5, await CountAsync(db, db.Guard));

        // Raw SQL below the oldest partition: 23514, and neither Split table keeps a row.
        var oldest = (await PartsAsync(db, db.Guard))[0];
        var e = await Assert.ThrowsAsync<PostgresException>(() => InsertAsync(db, OutboxMessageIds.New(oldest.LoTime.AddMilliseconds(-1))));
        Assert.Equal("23514", e.SqlState);
        foreach (var table in db.Sql.Tables) Assert.Equal(5, await CountAsync(db, table));
    }

    // ------------------------------------------------------------------ plans

    [Theory]
    [MemberData(nameof(Layouts))]
    public async Task Plans_FreshIsAnOrderedAppend_DueIsAMergeAppend_SplitProbesOneRecordsPartition_AndCustomPlansLockOnlyTouchedPartitions(OutboxStorageLayout layout)
    {
        // 1 h partitions from the hour before now to 15 h ahead: 17 partitions, 15 of them seeded.
        var db = await CreateDatabaseAsync(layout, partitioned: true, Hour, ahead: 15);
        var parts = await PartsAsync(db, db.Guard);
        Assert.True(parts.Count >= 16);
        var seeded = parts.Take(15).ToList();
        foreach (var part in seeded) await SeedAsync(db, part.LoTime, 400);

        var state = db.Guard;
        await ExecuteAsync(db.Source, TestSchema.In($"UPDATE outbox.{state} SET next_retry_at = now() - interval '1 minute' WHERE retry_count = 0 AND random() < 0.05"));
        await ExecuteAsync(db.Source, TestSchema.In($"ANALYZE outbox.{state}"));
        if (db.Other is not null) await ExecuteAsync(db.Source, TestSchema.In($"ANALYZE outbox.{db.Other}"));

        // bound: the lower id bound ($2) of FreshReadFrom.
        async Task<string> ExplainAsync(string sql, int limit, Guid? bound = null)
        {
            await using var connection = await db.Source.OpenConnectionAsync();
            await using var transaction = await connection.BeginTransactionAsync();
            await using var command = new NpgsqlCommand("EXPLAIN (ANALYZE, COSTS OFF, TIMING OFF, SUMMARY OFF) " + sql, connection, transaction);
            command.Parameters.Add(new NpgsqlParameter<int> { TypedValue = limit });
            if (bound is { } from) command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = from });
            var lines = new List<string>();
            await using (var reader = await command.ExecuteReaderAsync())
                while (await reader.ReadAsync()) lines.Add(reader.GetString(0));
            await transaction.RollbackAsync();
            return string.Join('\n', lines);
        }

        foreach (var limit in new[] { 1, 1000 })
        {
            var fresh = await ExplainAsync(db.Sql.FreshRead, limit);
            Assert.Contains("Append", fresh, StringComparison.Ordinal);
            Assert.DoesNotContain("Merge Append", fresh, StringComparison.Ordinal);
            Assert.Contains("LockRows", fresh, StringComparison.Ordinal);
        }
        // With a lower id bound in the sixth seeded partition, the older partitions are pruned at run time (the bound is an
        // initplan value, so they stay in the plan as never executed), and the claim starts in that partition, on its fresh
        // index (not the primary key).
        var bounded = await ExplainAsync(db.Sql.FreshReadFrom, 1000, FreshClaimBound.LowestId(new DateTimeOffset(seeded[5].LoTime).ToUnixTimeMilliseconds()));
        var scans = bounded.Split('\n').Where(l => l.Contains($" on {db.Guard}_p", StringComparison.Ordinal)).ToList();
        foreach (var part in seeded.Take(5))
        {
            var pruned = Assert.Single(scans, l => l.Contains($"_p{part.LoTime:yyyyMMddHHmmss} ", StringComparison.Ordinal));
            Assert.Contains("never executed", pruned, StringComparison.Ordinal);
        }
        Assert.Contains(scans, l => l.Contains($"_p{seeded[5].LoTime:yyyyMMddHHmmss} ", StringComparison.Ordinal) && l.Contains("Index Scan", StringComparison.Ordinal)
            && !l.Contains("pkey", StringComparison.Ordinal) && !l.Contains("never executed", StringComparison.Ordinal));
        // The due claim reads each seeded partition's due index (a Merge Append, or a Sort over an Append for a small due
        // backlog; the planner picks by cost). Only the empty partitions may be scanned sequentially. (A tiny records partition
        // may be probed by a sequential scan; at production sizes the probe uses the PK, and run-time pruning holds either way.)
        var duePlan = await ExplainAsync(db.Sql.DueRead, 1000);
        Assert.Contains("next_retry_at_id_idx", duePlan, StringComparison.Ordinal);
        foreach (var line in duePlan.Split('\n').Where(l => l.Contains($"Seq Scan on {db.Guard}_p", StringComparison.Ordinal)))
            Assert.False(seeded.Any(part => line.Contains($"_p{part.LoTime:yyyyMMddHHmmss} ", StringComparison.Ordinal)), duePlan);
        if (layout == OutboxStorageLayout.Split)
        {
            var split = await ExplainAsync(db.Sql.FreshRead, 1000);
            Assert.Contains("Nested Loop", split, StringComparison.Ordinal);
            Assert.DoesNotContain("Hash Join", split, StringComparison.Ordinal);
            Assert.DoesNotContain("Merge Join", split, StringComparison.Ordinal);
            Assert.Contains("never executed", split, StringComparison.Ordinal);
        }

        // Six executions of the prepared Retry over ids of one partition: with force_custom_plan only that partition is locked;
        // with a generic plan, every one is (what the save batch's SET LOCAL prevents).
        var ids = new List<Guid>();
        await using (var pick = db.Source.CreateCommand(TestSchema.In($"SELECT id FROM outbox.{db.Guard}_p{seeded[3].LoTime:yyyyMMddHHmmss} LIMIT 10")))
        await using (var reader = await pick.ExecuteReaderAsync())
            while (await reader.ReadAsync()) ids.Add(reader.GetGuid(0));

        async Task<long> LockedPartitionsAsync(string mode)
        {
            await using var connection = await db.Source.OpenConnectionAsync();
            await using var transaction = await connection.BeginTransactionAsync();
            await using (var set = new NpgsqlCommand($"SET LOCAL plan_cache_mode = {mode}", connection, transaction))
                await set.ExecuteNonQueryAsync();
            await using var retry = new NpgsqlCommand(db.Sql.Retry, connection, transaction);
            retry.Parameters.Add(new NpgsqlParameter<Guid[]> { NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Array | NpgsqlTypes.NpgsqlDbType.Uuid, TypedValue = [.. ids] });
            retry.Parameters.Add(new NpgsqlParameter<int[]> { NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Array | NpgsqlTypes.NpgsqlDbType.Integer, TypedValue = new int[ids.Count] });
            retry.Parameters.Add(new NpgsqlParameter<string[]> { NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Array | NpgsqlTypes.NpgsqlDbType.Text, TypedValue = ids.Select(_ => "x").ToArray() });
            retry.Parameters.Add(new NpgsqlParameter<TimeSpan[]> { NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Array | NpgsqlTypes.NpgsqlDbType.Interval, TypedValue = ids.Select(_ => TimeSpan.FromHours(1)).ToArray() });
            await retry.PrepareAsync();
            for (var i = 0; i < 6; i++) await retry.ExecuteNonQueryAsync();
            await using var locks = new NpgsqlCommand("""
                SELECT count(DISTINCT l.relation) FROM pg_locks l JOIN pg_class c ON c.oid = l.relation
                WHERE l.pid = pg_backend_pid() AND l.locktype = 'relation' AND c.relkind = 'r' AND c.relname LIKE 'outbox\_message%\_p%'
                """, connection, transaction);
            var count = (long)(await locks.ExecuteScalarAsync())!;
            await transaction.RollbackAsync();
            return count;
        }
        Assert.Equal(1, await LockedPartitionsAsync("force_custom_plan"));
        Assert.True(await LockedPartitionsAsync("force_generic_plan") >= parts.Count);
    }

    /// <summary>
    /// The gate of the fresh claim bound (FreshClaimBound.MaxPendingShare) on partitions: a mostly pending partition of at
    /// least 1,000 rows keeps the bound off until its own ANALYZE says otherwise. Neither the parent's statistics from a manual
    /// ANALYZE (autovacuum never repeats it) nor a small partition that keeps only dead letters, as a purged one does, keep it
    /// off. A role that may read the parent only sees no partition statistics, so they count as all pending for it.
    /// </summary>
    [Theory]
    [MemberData(nameof(Layouts))]
    public async Task FreshClaimBound_FollowsEachLargePartitionsOwnStatistics(OutboxStorageLayout layout)
    {
        var db = await CreateDatabaseAsync(layout, partitioned: true, Hour, ahead: 3);
        var parts = await PartsAsync(db, db.Guard);
        string Part(int i) => TestSchema.In($"outbox.{db.Guard}_p{parts[i].LoTime:yyyyMMddHHmmss}");
        // 1,100 completed rows, 1,500 pending rows, and three dead letters, each in its own partition: the parent's share
        // is 0.58, the highest of the large partitions 1 and the lowest 0.
        await SeedAsync(db, parts[0].LoTime, 1100);
        await SeedAsync(db, parts[1].LoTime, 1500);
        await SeedAsync(db, parts[2].LoTime, 3);
        await ExecuteAsync(db.Source, $"UPDATE {Part(0)} SET processed_on_utc = now()");
        await ExecuteAsync(db.Source, $"UPDATE {Part(2)} SET failed_permanently_on_utc = now(), retry_count = 5");
        for (var i = 0; i < 3; i++) await ExecuteAsync(db.Source, $"ANALYZE {Part(i)}");
        await ExecuteAsync(db.Source, TestSchema.In($"ANALYZE outbox.{db.Guard}"));

        var clock = new ManualClock(DateTimeOffset.UtcNow);
        using var store = Store(db, clock, new OutboxPartitioning { Interval = Hour, Ahead = 3 });
        async Task<Guid?> QueryAsync()
        {
            clock.Advance(TimeSpan.FromSeconds(5));
            await store.GetBacklogAsync();
            return store.FreshBound;
        }
        await QueryAsync();
        Assert.Null(await QueryAsync());

        // Autovacuum may analyze the partition too; either way its statistics then say completed.
        await ExecuteAsync(db.Source, $"UPDATE {Part(1)} SET processed_on_utc = now()");
        await ExecuteAsync(db.Source, $"ANALYZE {Part(1)}");
        Assert.NotNull(await QueryAsync());

        var role = "parent_only_" + Guid.NewGuid().ToString("N")[..8];
        await ExecuteAsync(db.Source, TestSchema.In($"CREATE ROLE {role}; GRANT USAGE ON SCHEMA outbox TO {role}; GRANT SELECT ON outbox.{db.Guard} TO {role}"));
        try
        {
            await using var connection = await db.Source.OpenConnectionAsync();
            await using var transaction = await connection.BeginTransactionAsync();
            await using (var set = new NpgsqlCommand($"SET LOCAL ROLE {role}", connection, transaction))
                await set.ExecuteNonQueryAsync();
            await using var oldest = new NpgsqlCommand(db.Sql.OldestPending, connection, transaction);
            await using var reader = await oldest.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.Equal(1f, reader.GetFloat(3));
        }
        finally
        {
            await ExecuteAsync(db.Source, $"DROP OWNED BY {role}; DROP ROLE {role}");
        }
    }

    // ------------------------------------------------------------------ ensure

    [Theory]
    [MemberData(nameof(Layouts))]
    public async Task Ensure_CreatesUpToTheLookahead_RecreatesDroppedOnes_RealignsToANewInterval_AndRacesSafely(OutboxStorageLayout layout)
    {
        var db = await CreateDatabaseAsync(layout, partitioned: true, TimeSpan.FromDays(1), ahead: 3);
        var clock = new ManualClock(DateTimeOffset.UtcNow);
        var day = new OutboxPartitioning { Interval = TimeSpan.FromDays(1), Ahead = 3 };
        using (var store = Store(db, clock, day))
        {
            Assert.Equal(0, (await Purge(store, clock)).PartitionsCreated);
            Assert.True((await PartsAsync(db, db.Guard))[^1].HiTime >= clock.GetUtcNow().UtcDateTime.AddDays(3));

            // The newest two partitions dropped by hand come back, contiguous.
            var before = await PartsAsync(db, db.Guard);
            foreach (var table in db.Sql.Tables)
            {
                foreach (var part in before.TakeLast(2))
                    await ExecuteAsync(db.Source, TestSchema.In($"DROP TABLE outbox.{table}_p{part.LoTime:yyyyMMddHHmmss}"));
            }

            Assert.Equal(2 * db.Sql.Tables.Length, (await Purge(store, clock)).PartitionsCreated);
            Assert.Equal(before.Select(p => (p.Lo, p.Hi)), (await PartsAsync(db, db.Guard)).Select(p => (p.Lo, p.Hi)));
        }

        // 1 day -> 6 h: four days later the new partitions start at the old newest bound and end on 6 h boundaries.
        clock.Advance(TimeSpan.FromDays(4));
        var newestBefore = (await PartsAsync(db, db.Guard))[^1].Hi;
        var sixHours = new OutboxPartitioning { Interval = TimeSpan.FromHours(6), Ahead = 3 };
        using (var a = Store(db, clock, sixHours))
        using (var b = Store(db, clock, sixHours))
        {
            // Two instances at once: one creates, neither fails, no duplicates.
            var results = await Task.WhenAll(Purge(a, clock).AsTask(), Purge(b, clock).AsTask());
            Assert.True(results.Sum(r => r.PartitionsCreated) > 0);
        }
        foreach (var table in db.Sql.Tables)
        {
            var parts = await PartsAsync(db, table);
            for (var i = 1; i < parts.Count; i++) Assert.Equal(parts[i - 1].Hi, parts[i].Lo);
            var added = parts.SkipWhile(p => p.Hi != newestBefore).Skip(1).ToList();
            Assert.NotEmpty(added);
            Assert.All(added, p => Assert.Equal(TimeSpan.FromHours(6), p.HiTime - p.LoTime));
            Assert.All(added, p => Assert.Equal(0, p.HiTime.Hour % 6));
            Assert.True(parts[^1].HiTime >= clock.GetUtcNow().UtcDateTime.AddHours(18));
        }
    }

    [Theory]
    [MemberData(nameof(Layouts))]
    public async Task Ensure_AttachesWhileAClaimIsOpen_WithoutWaitingForIt(OutboxStorageLayout layout)
    {
        var db = await CreateDatabaseAsync(layout, partitioned: true, TimeSpan.FromDays(1), ahead: 3);
        var clock = new ManualClock(DateTimeOffset.UtcNow);
        await InsertAsync(db, OutboxMessageIds.New(clock.GetUtcNow()));
        using var store = Store(db, clock);
        await using var claim = await store.ReadBatchAsync(10); // holds its row locks and its transaction open
        Assert.Single(claim.Messages);
        clock.Advance(TimeSpan.FromDays(2));
        // A purge blocked by the claim's locks fails here instead of hanging the run.
        var purged = await Purge(store, clock).AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(purged.PartitionsCreated >= 2 * db.Sql.Tables.Length);
    }

    private static ValueTask<OutboxPurged> Purge(NpgsqlOutboxStore store, ManualClock clock, TimeSpan? processedRetention = null,
        DateTime? failedBefore = null)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        return store.PurgeAsync(now - (processedRetention ?? TimeSpan.FromDays(7)), failedBefore ?? now - TimeSpan.FromDays(30), now - TimeSpan.FromDays(30), 1000);
    }

    // ------------------------------------------------------------------ retention

    public static TheoryData<OutboxStorageLayout, OutboxCompletion> LayoutsAndCompletion() => new()
    {
        { OutboxStorageLayout.SingleTable, OutboxCompletion.MarkProcessed }, { OutboxStorageLayout.SingleTable, OutboxCompletion.DeleteMessage },
        { OutboxStorageLayout.SingleTable, OutboxCompletion.DeleteInline },
        { OutboxStorageLayout.Split, OutboxCompletion.MarkProcessed }, { OutboxStorageLayout.Split, OutboxCompletion.DeleteMessage },
        { OutboxStorageLayout.Split, OutboxCompletion.DeleteInline },
    };

    [Theory]
    [MemberData(nameof(LayoutsAndCompletion))]
    public async Task Retention_DropsOnlyPartitionsRetentionWouldEmpty_AndRowPurgesOnlyInsideExpiredOnes(OutboxStorageLayout layout, OutboxCompletion completion)
    {
        var db = await CreateDatabaseAsync(layout, partitioned: true, Hour, ahead: 9);
        var t0 = DateTime.UtcNow;
        var h0 = new DateTime(t0.Year, t0.Month, t0.Day, t0.Hour, 0, 0, DateTimeKind.Utc);
        var state = db.Guard;

        string Ts(DateTime t) => $"'{t:O}'::timestamptz";
        var processed = $"processed_on_utc = {Ts(t0.AddHours(-1))}";
        async Task<Guid> RowAsync(int hour, string set)
        {
            var id = OutboxMessageIds.New(h0.AddHours(hour).AddMinutes(30));
            await InsertAsync(db, id);
            if (set.Length > 0) await ExecuteAsync(db.Source, TestSchema.In($"UPDATE outbox.{state} SET {set} WHERE id = $1"), id);
            return id;
        }
        await RowAsync(-1, processed);                                                             // only processed: dropped
        var pending = await RowAsync(0, "");                                                       // fresh: kept
        var unexpiredDeadLetter = await RowAsync(1, $"failed_permanently_on_utc = {Ts(t0)}, retry_count = 5");
        await RowAsync(1, processed);                                                              // its neighbour: row-purged
        await RowAsync(2, $"failed_permanently_on_utc = {Ts(t0.AddDays(-2))}, retry_count = 5");   // expired dead letter: dropped
        var waiting = await RowAsync(3, $"next_retry_at = {Ts(t0.AddHours(5))}, retry_count = 1"); // waiting retry: kept
        var young = await RowAsync(7, processed);                                                  // younger partition: untouched

        var clock = new ManualClock(t0.AddHours(10));
        var processedBefore = h0.AddHours(6);
        var failedBefore = t0.AddDays(-1);
        var p = new OutboxPartitioning { Interval = Hour, Ahead = 9 };
        var before = await PartsAsync(db, state);
        using var store = Store(db, clock, p, completion: completion);
        var purged = await store.PurgeAsync(processedBefore, failedBefore, t0.AddDays(-30), 1000);

        var keptHours = new[] { 0, 1, 3 };
        var expected = before.Where(x => x.HiTime <= processedBefore && !keptHours.Contains((int)(x.LoTime - h0).TotalHours)).ToList();
        Assert.Equal(expected.Count, purged.PartitionsDropped);
        Assert.Equal(1, purged.Processed);
        Assert.Equal(0, purged.Failed);
        var after = await PartsAsync(db, state);
        Assert.All(after, x => Assert.True(x.Attached && !x.Pending));
        Assert.Empty(after.Select(x => x.Lo).Intersect(expected.Select(x => x.Lo)));
        foreach (var id in new[] { pending, unexpiredDeadLetter, waiting })
            Assert.Equal(1L, await ScalarAsync<long>(db.Source, TestSchema.In($"SELECT count(*) FROM outbox.{state} WHERE id = $1"), id));
        Assert.Equal(1L, await ScalarAsync<long>(db.Source, TestSchema.In($"SELECT count(*) FROM outbox.{db.Other ?? state} WHERE id = $1"), young));
        foreach (var table in db.Sql.Tables) Assert.Equal(4, await CountAsync(db, table));
        if (db.Other is not null)
            Assert.Equal((await PartsAsync(db, state)).Select(x => x.Lo), (await PartsAsync(db, db.Other)).Select(x => x.Lo));

        // Once the dead letter expires, its partition goes too.
        var again = await store.PurgeAsync(processedBefore, t0.AddHours(1), t0.AddDays(-30), 1000);
        Assert.Equal(1, again.PartitionsDropped);
        Assert.Equal(0L, await ScalarAsync<long>(db.Source, TestSchema.In($"SELECT count(*) FROM outbox.{state} WHERE id = $1"), unexpiredDeadLetter));
    }

    // ------------------------------------------------------------------ races and recovery

    [Theory]
    [MemberData(nameof(Layouts))]
    public async Task CancelledDetach_IsFinalizedAndDropped_ByTheNextPurge_AndAnOldReaderOnlyDelaysIt(OutboxStorageLayout layout)
    {
        var db = await CreateDatabaseAsync(layout, partitioned: true, Hour, ahead: 4);
        var t0 = DateTime.UtcNow;
        var clock = new ManualClock(t0.AddHours(8));
        var oldest = (await PartsAsync(db, db.Guard))[0];
        var suffix = $"{oldest.LoTime:yyyyMMddHHmmss}";

        await PendingDetachAsync(db, suffix);
        Assert.True((await PartsAsync(db, db.Guard))[0].Pending);

        using var store = Store(db, clock, new OutboxPartitioning { Interval = Hour, Ahead = 4 });
        // An old REPEATABLE READ snapshot makes FINALIZE wait; the step is skipped (55P03 or 40P01), not the cycle. The cutoff
        // makes the pending partition the only candidate.
        await using (var reader = await db.Source.OpenConnectionAsync())
        await using (var rr = await reader.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead))
        {
            await using (var read = new NpgsqlCommand(TestSchema.In("SELECT count(*) FROM outbox.inbox_messages"), reader, rr)) await read.ExecuteScalarAsync();
            await store.PurgeAsync(oldest.HiTime, t0.AddDays(-30), t0.AddDays(-30), 1000);
            Assert.True((await PartsAsync(db, db.Guard)).Single(x => x.Lo == oldest.Lo).Pending);
        }
        var purged = await store.PurgeAsync(oldest.HiTime, t0.AddDays(-30), t0.AddDays(-30), 1000);
        Assert.Equal(1, purged.PartitionsDropped);
        Assert.DoesNotContain(await PartsAsync(db, db.Guard), x => x.Lo == oldest.Lo);
        if (db.Other is not null) Assert.DoesNotContain(await PartsAsync(db, db.Other), x => x.Lo == oldest.Lo);
    }

    /// <summary>A blocker holds the parent, DETACH CONCURRENTLY waits on it, and is cancelled: the partition stays pending.</summary>
    private static async Task PendingDetachAsync(Db db, string suffix)
    {
        await using var blocker = await db.Source.OpenConnectionAsync();
        await using var tx = await blocker.BeginTransactionAsync();
        await using (var hold = new NpgsqlCommand(TestSchema.In($"SELECT count(*) FROM outbox.{db.Guard}"), blocker, tx)) await hold.ExecuteScalarAsync();
        await using var detacher = await db.Source.OpenConnectionAsync();
        var pid = detacher.ProcessID;
        var detach = Task.Run(async () =>
        {
            await using var command = new NpgsqlCommand(TestSchema.In($"ALTER TABLE outbox.{db.Guard} DETACH PARTITION outbox.{db.Guard}_p{suffix} CONCURRENTLY"), detacher);
            await command.ExecuteNonQueryAsync();
        });
        await WaitUntilAsync(db, $"SELECT EXISTS (SELECT 1 FROM pg_stat_activity WHERE pid = {pid} AND wait_event_type = 'Lock')");
        await ExecuteAsync(db.Source, $"SELECT pg_cancel_backend({pid})");
        var cancelled = await Assert.ThrowsAsync<PostgresException>(() => detach);
        Assert.Equal("57014", cancelled.SqlState);
    }

    private static async Task WaitUntilAsync(Db db, string condition)
    {
        for (var i = 0; i < 200; i++)
        {
            if (await ScalarAsync<bool>(db.Source, condition)) return;
            await Task.Delay(25);
        }
        Assert.Fail("Timed out waiting for: " + condition);
    }

    [Theory]
    [MemberData(nameof(Layouts))]
    public async Task Standalone_WithPendingRows_IsReattachedAndDrained_AndEmptyOrOrphanedLeftoversAreDropped(OutboxStorageLayout layout)
    {
        var db = await CreateDatabaseAsync(layout, partitioned: true, Hour, ahead: 6);
        var t0 = DateTime.UtcNow;
        var parts = await PartsAsync(db, db.Guard);
        // Two adjacent partitions holding pending rows (one is a dead letter replayed while standalone), both detached.
        var first = OutboxMessageIds.New(parts[0].LoTime.AddMinutes(1));
        var second = OutboxMessageIds.New(parts[1].LoTime.AddMinutes(1));
        await InsertAsync(db, first);
        await InsertAsync(db, second);
        await ExecuteAsync(db.Source, TestSchema.In($"UPDATE outbox.{db.Guard} SET failed_permanently_on_utc = '2020-01-01', retry_count = 5 WHERE id = $1"), second);
        foreach (var part in parts.Take(3))
        {
            foreach (var table in db.Sql.Tables)
                await ExecuteAsync(db.Source, TestSchema.In($"ALTER TABLE outbox.{table} DETACH PARTITION outbox.{table}_p{part.LoTime:yyyyMMddHHmmss}"));
        }
        // The replay commits into the standalone table (the race a detach window allows).
        await ExecuteAsync(db.Source, TestSchema.In($"UPDATE outbox.{db.Guard}_p{parts[1].LoTime:yyyyMMddHHmmss} SET failed_permanently_on_utc = NULL, retry_count = 0 WHERE id = $1"), second);
        string? orphanRecords = null;
        if (db.Other is not null)
        {
            // Split leftovers: a records table whose state twin is gone is dropped.
            orphanRecords = $"{db.Other}_p{parts[3].LoTime:yyyyMMddHHmmss}";
            await ExecuteAsync(db.Source, TestSchema.In($"ALTER TABLE outbox.{db.Other} DETACH PARTITION outbox.{orphanRecords}"));
            await ExecuteAsync(db.Source, TestSchema.In($"ALTER TABLE outbox.{db.Guard} DETACH PARTITION outbox.{db.Guard}_p{parts[3].LoTime:yyyyMMddHHmmss}"));
            await ExecuteAsync(db.Source, TestSchema.In($"DROP TABLE outbox.{db.Guard}_p{parts[3].LoTime:yyyyMMddHHmmss}"));
        }

        var clock = new ManualClock(t0.AddHours(8));
        using var store = Store(db, clock, new OutboxPartitioning { Interval = Hour, Ahead = 6 });
        var purged = await store.PurgeAsync(t0.AddHours(5), t0.AddDays(-30), t0.AddDays(-30), 1000);
        // parts[2] (empty) is dropped, and in Split the orphaned records table; parts[0] and parts[1] are back.
        Assert.True(purged.PartitionsDropped >= (db.Other is null ? 1 : 2));
        foreach (var table in db.Sql.Tables)
        {
            var now = await PartsAsync(db, table);
            Assert.All(now, x => Assert.True(x.Attached));
            Assert.Contains(now, x => x.Lo == parts[0].Lo);
            Assert.Contains(now, x => x.Lo == parts[1].Lo);
            Assert.DoesNotContain(now, x => x.Lo == parts[2].Lo);
        }
        if (orphanRecords is not null)
            Assert.True(await ScalarAsync<bool>(db.Source, TestSchema.In($"SELECT to_regclass('outbox.{orphanRecords}') IS NULL")));

        await using var batch = await store.ReadBatchAsync(10);
        Assert.Equal([first, second], batch.Messages.Select(m => m.Id));
    }

    [Theory]
    [MemberData(nameof(Layouts))]
    public async Task TwoStoresPurgingAtOnce_DropEveryEligiblePartitionOnce_AndLeaveNothingPending(OutboxStorageLayout layout)
    {
        var db = await CreateDatabaseAsync(layout, partitioned: true, Hour, ahead: 6);
        var t0 = DateTime.UtcNow;
        var processedBefore = t0.AddHours(4);
        var eligible = (await PartsAsync(db, db.Guard)).Count(x => x.HiTime <= processedBefore);
        var clock = new ManualClock(t0.AddHours(8));
        var p = new OutboxPartitioning { Interval = Hour, Ahead = 6 };
        using var a = Store(db, clock, p);
        using var b = Store(db, clock, p);
        var results = await Task.WhenAll(
            a.PurgeAsync(processedBefore, t0.AddDays(-30), t0.AddDays(-30), 1000).AsTask(),
            b.PurgeAsync(processedBefore, t0.AddDays(-30), t0.AddDays(-30), 1000).AsTask());
        var dropped = results.Sum(r => r.PartitionsDropped);
        // A loser of a race skips (55000/42P01/55P03); whatever it skipped the next cycle finishes.
        dropped += (await a.PurgeAsync(processedBefore, t0.AddDays(-30), t0.AddDays(-30), 1000)).PartitionsDropped;
        // In Split a partition is two tables. When each store drops one of them, both count it; no table is dropped twice.
        Assert.InRange(dropped, eligible, eligible * db.Sql.Tables.Length);
        foreach (var table in db.Sql.Tables)
            Assert.All(await PartsAsync(db, table), x => Assert.True(x.Attached && !x.Pending && x.HiTime > processedBefore));
    }

    /// <summary>
    /// Makes outbox.partition_guard sleep before its scan, as the full scan of a large partition takes long: for every table, or
    /// only for <paramref name="only"/>; with <paramref name="inFinish"/> only inside finish_partition (the only caller that
    /// sets lock_timeout 2s). With <paramref name="lateCancel"/> the server answers a cancel that many seconds late, as a
    /// stalled disk would. Each test has its own database, so no other test sees it.
    /// </summary>
    private static Task SlowGuardAsync(Db db, int seconds, string? only = null, bool inFinish = false, int lateCancel = 0) =>
        ExecuteAsync(db.Source, TestSchema.In($"""
            ALTER FUNCTION outbox.partition_guard(regclass, timestamptz, timestamptz) RENAME TO partition_guard_scan;
            CREATE FUNCTION outbox.partition_guard(part regclass, processed_before timestamptz, failed_before timestamptz)
            RETURNS boolean LANGUAGE plpgsql AS $fn$
            BEGIN
                IF {(only is null ? "true" : $"part = to_regclass('outbox.{only}')")}
                   {(inFinish ? "AND current_setting('lock_timeout') = '2s'" : "")} THEN
                    {(lateCancel == 0 ? $"PERFORM pg_sleep({seconds});"
                        : $"BEGIN PERFORM pg_sleep({seconds}); EXCEPTION WHEN query_canceled THEN PERFORM pg_sleep({lateCancel}); RAISE; END;")}
                END IF;
                RETURN outbox.partition_guard_scan(part, processed_before, failed_before);
            END
            $fn$;
            """));

    /// <summary>The database with a client command timeout of 1 s on every command that sets none of its own.</summary>
    private static NpgsqlDataSource OneSecondCommands(Db db) =>
        NpgsqlDataSource.Create(new NpgsqlConnectionStringBuilder(db.ConnectionString) { CommandTimeout = 1 }.ConnectionString);

    private static Task InboxMarkerAsync(Db db, DateTime processedOn) =>
        ExecuteAsync(db.Source, TestSchema.In("INSERT INTO outbox.inbox_messages (message_id, consumer_id, processed_on_utc) VALUES ($1, 1, $2)"),
            Guid.NewGuid(), processedOn);

    /// <summary>
    /// A guard scan longer than the connection's command timeout (30 s by default) ended the whole cleanup. The guard, and
    /// finish_partition, which scans again, run up to DetachTimeout.
    /// </summary>
    [Theory]
    [MemberData(nameof(Layouts))]
    public async Task GuardScan_LongerThanTheCommandTimeout_RunsUpToDetachTimeout(OutboxStorageLayout layout)
    {
        var db = await CreateDatabaseAsync(layout, partitioned: true, Hour, ahead: 4);
        var t0 = DateTime.UtcNow;
        var oldest = (await PartsAsync(db, db.Guard))[0];
        await SlowGuardAsync(db, seconds: 2);
        await using var source = OneSecondCommands(db);
        using var store = Store(db with { Source = source }, new ManualClock(t0.AddHours(8)),
            new OutboxPartitioning { Interval = Hour, Ahead = 4, DetachTimeout = TimeSpan.FromMinutes(1) });

        var purged = await store.PurgeAsync(oldest.HiTime, t0.AddDays(-30), t0.AddDays(-30), 1000);

        Assert.Equal(1, purged.PartitionsDropped);
        foreach (var table in db.Sql.Tables) Assert.DoesNotContain(await PartsAsync(db, table), x => x.Lo == oldest.Lo);
    }

    /// <summary>
    /// A guard scan longer than DetachTimeout skips the drop of its own partition only, with a warning: the others are dropped,
    /// the row purge deletes the expired rows of the skipped partition, and the inbox purge runs. With
    /// <paramref name="lateCancel"/> the server answers the cancel after Npgsql gave up waiting (2 s), which closes the
    /// connection; the cleanup opens it again, also when the slow partition is the newest, so the last pair of the loop
    /// (<paramref name="lastPair"/>).
    /// </summary>
    [Theory]
    [InlineData(OutboxStorageLayout.SingleTable, 0, false)]
    [InlineData(OutboxStorageLayout.Split, 0, false)]
    [InlineData(OutboxStorageLayout.SingleTable, 4, false)]
    [InlineData(OutboxStorageLayout.Split, 4, false)]
    [InlineData(OutboxStorageLayout.SingleTable, 4, true)]
    [InlineData(OutboxStorageLayout.Split, 4, true)]
    public async Task GuardScan_LongerThanDetachTimeout_SkipsOnlyItsPartition_AndTheCleanupGoesOn(OutboxStorageLayout layout, int lateCancel,
        bool lastPair)
    {
        var db = await CreateDatabaseAsync(layout, partitioned: true, Hour, ahead: 4);
        var t0 = DateTime.UtcNow;
        var logger = new ListLogger();
        await using var source = OneSecondCommands(db);
        using var store = Store(db with { Source = source }, new ManualClock(t0.AddHours(8)),
            new OutboxPartitioning { Interval = Hour, Ahead = 4, DetachTimeout = TimeSpan.FromSeconds(1) }, logger);
        // Creates the partitions ahead of the clock first, so the newest one is known; nothing is expired yet.
        if (lastPair) await store.PurgeAsync(t0.AddDays(-30), t0.AddDays(-30), t0.AddDays(-30), 1000);
        var parts = await PartsAsync(db, db.Guard);
        var slowPart = lastPair ? parts[^1] : parts[0];
        var slow = $"{db.Guard}_p{slowPart.LoTime:yyyyMMddHHmmss}";
        const int ProcessedRows = 3;
        for (var i = 0; i < ProcessedRows; i++)
        {
            var id = OutboxMessageIds.New(slowPart.LoTime.AddMinutes(1 + i));
            await InsertAsync(db, id);
            await ExecuteAsync(db.Source, TestSchema.In($"UPDATE outbox.{db.Guard} SET processed_on_utc = $2 WHERE id = $1"), id, t0.AddDays(-1));
        }
        await SlowGuardAsync(db, seconds: lateCancel == 0 ? 5 : 30, only: slow, lateCancel: lateCancel);
        await InboxMarkerAsync(db, t0.AddDays(-60));

        var purged = await store.PurgeAsync(lastPair ? slowPart.HiTime : parts[1].HiTime, t0.AddDays(-30), t0.AddDays(-30), 1000);

        Assert.Equal(lastPair ? parts.Count - 1 : 1, purged.PartitionsDropped);
        Assert.Equal(ProcessedRows, purged.Processed);
        Assert.Equal(1, purged.Inbox);
        Assert.Contains(logger.Entries, x => x.Level == LogLevel.Warning && x.Message.Contains($"guard on {slow}", StringComparison.Ordinal)
            && x.Message.Contains("DetachTimeout (00:00:01)", StringComparison.Ordinal));
        foreach (var table in db.Sql.Tables)
        {
            var now = await PartsAsync(db, table);
            Assert.Contains(now, x => x.Lo == slowPart.Lo && x.Attached && !x.Pending);
            if (lastPair) Assert.Single(now);
            else Assert.DoesNotContain(now, x => x.Lo == parts[1].Lo);
            Assert.Equal(0, await CountAsync(db, $"{table}_p{slowPart.LoTime:yyyyMMddHHmmss}"));
        }
    }

    /// <summary>
    /// A late cancel closes the connection also in the ensure step and in the detach of a records partition (Split). The
    /// cleanup opens it again before the next step: the headroom check runs, the partitions are dropped, and the inbox purge
    /// runs. The server answers 2.5 s late: after Npgsql gave up (2 s after the cancel), and early enough that the old
    /// backend's locks are gone within the 1 s command timeout (DetachTimeout) of the next DETACH ... CONCURRENTLY, which starts
    /// right after the reopen. Each side keeps about half a second.
    /// </summary>
    [Theory]
    [InlineData(OutboxStorageLayout.SingleTable, "ensure")]
    [InlineData(OutboxStorageLayout.Split, "ensure")]
    [InlineData(OutboxStorageLayout.Split, "records")]
    public async Task LateCancel_InTheEnsureStepOrARecordsDetach_TheCleanupGoesOn(OutboxStorageLayout layout, string step)
    {
        var db = await CreateDatabaseAsync(layout, partitioned: true, Hour, ahead: 4);
        var t0 = DateTime.UtcNow;
        var parts = await PartsAsync(db, db.Guard);
        var (tag, query) = step == "ensure" ? ("CREATE TABLE", "%")
            : ("ALTER TABLE", TestSchema.In($"%DETACH PARTITION outbox.{db.Other}_p{parts[0].LoTime:yyyyMMddHHmmss} CONCURRENTLY%"));
        await ExecuteAsync(db.Source, $"""
            CREATE FUNCTION public.slow_ddl() RETURNS event_trigger LANGUAGE plpgsql AS $fn$
            BEGIN
                IF current_query() LIKE '{query}' THEN
                    BEGIN PERFORM pg_sleep(30); EXCEPTION WHEN query_canceled THEN PERFORM pg_sleep(2.5); RAISE; END;
                END IF;
            END
            $fn$;
            """);
        await ExecuteAsync(db.Source, $"CREATE EVENT TRIGGER slow_ddl ON ddl_command_start WHEN TAG IN ('{tag}') EXECUTE FUNCTION public.slow_ddl()");
        await InboxMarkerAsync(db, t0.AddDays(-60));
        await using var source = OneSecondCommands(db);
        using var store = Store(db with { Source = source }, new ManualClock(t0.AddHours(8)),
            new OutboxPartitioning { Interval = Hour, Ahead = 4, DetachTimeout = TimeSpan.FromSeconds(1) });

        var purged = await store.PurgeAsync(parts[1].HiTime, t0.AddDays(-30), t0.AddDays(-30), 1000);

        Assert.Equal((step == "ensure" ? 0 : purged.PartitionsCreated, 2, 1), (purged.PartitionsCreated, purged.PartitionsDropped, purged.Inbox));
    }

    /// <summary>finish_partition scans again before the drop; a scan there longer than DetachTimeout is a warning too.</summary>
    [Theory]
    [MemberData(nameof(Layouts))]
    public async Task FinishScan_LongerThanDetachTimeout_IsSkippedWithAWarning(OutboxStorageLayout layout)
    {
        var db = await CreateDatabaseAsync(layout, partitioned: true, Hour, ahead: 4);
        var t0 = DateTime.UtcNow;
        var parts = await PartsAsync(db, db.Guard);
        var slow = $"{db.Guard}_p{parts[0].LoTime:yyyyMMddHHmmss}";
        await SlowGuardAsync(db, seconds: 5, only: slow, inFinish: true);
        await InboxMarkerAsync(db, t0.AddDays(-60));
        var logger = new ListLogger();
        await using var source = OneSecondCommands(db);
        using var store = Store(db with { Source = source }, new ManualClock(t0.AddHours(8)),
            new OutboxPartitioning { Interval = Hour, Ahead = 4, DetachTimeout = TimeSpan.FromSeconds(1) }, logger);

        var purged = await store.PurgeAsync(parts[1].HiTime, t0.AddDays(-30), t0.AddDays(-30), 1000);

        Assert.Equal(1, purged.PartitionsDropped);
        Assert.Equal(1, purged.Inbox);
        Assert.Contains(logger.Entries, x => x.Level == LogLevel.Warning && x.Message.Contains($"finish on {slow}", StringComparison.Ordinal)
            && x.Message.Contains("DetachTimeout (00:00:01)", StringComparison.Ordinal));
    }

    /// <summary>
    /// The server's statement_timeout ends a scan before DetachTimeout (57014 with no cancel by the caller). That skip is a
    /// warning with PostgreSQL's message, which does not say that DetachTimeout was the limit; the other partition is dropped.
    /// </summary>
    [Theory]
    [InlineData(OutboxStorageLayout.SingleTable, "guard")]
    [InlineData(OutboxStorageLayout.Split, "guard")]
    [InlineData(OutboxStorageLayout.SingleTable, "finish")]
    [InlineData(OutboxStorageLayout.Split, "finish")]
    public async Task Scan_EndedByTheServersStatementTimeout_IsSkippedWithAWarning(OutboxStorageLayout layout, string step)
    {
        var db = await CreateDatabaseAsync(layout, partitioned: true, Hour, ahead: 4);
        var t0 = DateTime.UtcNow;
        var parts = await PartsAsync(db, db.Guard);
        var slow = $"{db.Guard}_p{parts[0].LoTime:yyyyMMddHHmmss}";
        await SlowGuardAsync(db, seconds: 5, only: slow, inFinish: step == "finish");
        await InboxMarkerAsync(db, t0.AddDays(-60));
        var logger = new ListLogger();
        await using var source = NpgsqlDataSource.Create(new NpgsqlConnectionStringBuilder(db.ConnectionString)
            { Options = "-c statement_timeout=1000" }.ConnectionString);
        using var store = Store(db with { Source = source }, new ManualClock(t0.AddHours(8)),
            new OutboxPartitioning { Interval = Hour, Ahead = 4, DetachTimeout = TimeSpan.FromMinutes(2) }, logger);

        var purged = await store.PurgeAsync(parts[1].HiTime, t0.AddDays(-30), t0.AddDays(-30), 1000);

        Assert.Equal(1, purged.PartitionsDropped);
        Assert.Equal(1, purged.Inbox);
        var warning = Assert.Single(logger.Entries, x => x.Level == LogLevel.Warning);
        Assert.Contains($"{step} on {slow}", warning.Message, StringComparison.Ordinal);
        Assert.Contains("statement timeout", warning.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("longer than DetachTimeout", warning.Message, StringComparison.Ordinal);
    }

    /// <summary>The largest DetachTimeout Npgsql takes works for the scans, the detach and the drop.</summary>
    [Theory]
    [MemberData(nameof(Layouts))]
    public async Task LargestDetachTimeout_WorksForEveryMaintenanceCommand(OutboxStorageLayout layout)
    {
        var db = await CreateDatabaseAsync(layout, partitioned: true, Hour, ahead: 4);
        var t0 = DateTime.UtcNow;
        var oldest = (await PartsAsync(db, db.Guard))[0];
        using var store = Store(db, new ManualClock(t0.AddHours(8)),
            new OutboxPartitioning { Interval = Hour, Ahead = 4, DetachTimeout = OutboxPartitioning.MaxDetachTimeout });

        var purged = await store.PurgeAsync(oldest.HiTime, t0.AddDays(-30), t0.AddDays(-30), 1000);

        Assert.Equal(1, purged.PartitionsDropped);
        foreach (var table in db.Sql.Tables) Assert.DoesNotContain(await PartsAsync(db, table), x => x.Lo == oldest.Lo);
    }

    /// <summary>
    /// A column added to the parent while a partition is detached does not reach that table, so attaching it again fails with
    /// 42804. That partition is skipped with a warning; the others are dropped and the purge runs.
    /// </summary>
    [Theory]
    [MemberData(nameof(Layouts))]
    public async Task Standalone_WithoutAColumnOfTheParent_IsSkipped_AndTheCleanupGoesOn(OutboxStorageLayout layout)
    {
        var db = await CreateDatabaseAsync(layout, partitioned: true, Hour, ahead: 4);
        var t0 = DateTime.UtcNow;
        var parts = await PartsAsync(db, db.Guard);
        var suffix = $"{parts[0].LoTime:yyyyMMddHHmmss}";
        await InsertAsync(db, OutboxMessageIds.New(parts[0].LoTime.AddMinutes(1))); // pending: the guard re-attaches its table
        foreach (var table in db.Sql.Tables)
            await ExecuteAsync(db.Source, TestSchema.In($"ALTER TABLE outbox.{table} DETACH PARTITION outbox.{table}_p{suffix}"));
        await ExecuteAsync(db.Source, TestSchema.In($"ALTER TABLE outbox.{db.Guard} ADD COLUMN added_later integer"));
        await InboxMarkerAsync(db, t0.AddDays(-60));
        var logger = new ListLogger();
        using var store = Store(db, new ManualClock(t0.AddHours(8)), new OutboxPartitioning { Interval = Hour, Ahead = 4 }, logger);

        var purged = await store.PurgeAsync(parts[1].HiTime, t0.AddDays(-30), t0.AddDays(-30), 1000);

        Assert.Equal(1, purged.PartitionsDropped);
        Assert.Equal(1, purged.Inbox);
        AssertColumnMissingWarning(logger, $"{db.Guard}_p{suffix}");
        var now = await PartsAsync(db, db.Guard);
        Assert.Contains(now, x => x.Lo == parts[0].Lo && !x.Attached);
        Assert.DoesNotContain(now, x => x.Lo == parts[1].Lo);
    }

    /// <summary>
    /// On Split the column can be missing in the records twin only. The warning names that table and PostgreSQL's message, and
    /// once the column is added there the next cleanup attaches both twins again.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Standalone_OnSplitWithoutAColumnOfTheRecordsParent_TheWarningNamesTheRecordsTable(bool outboxOnSearchPath)
    {
        var db = await CreateDatabaseAsync(OutboxStorageLayout.Split, partitioned: true, Hour, ahead: 4);
        var t0 = DateTime.UtcNow;
        var parts = await PartsAsync(db, db.Guard);
        var suffix = $"{parts[0].LoTime:yyyyMMddHHmmss}";
        var records = db.Sql.Tables[0];
        await InsertAsync(db, OutboxMessageIds.New(parts[0].LoTime.AddMinutes(1))); // pending: the guard re-attaches its table
        foreach (var table in db.Sql.Tables)
            await ExecuteAsync(db.Source, TestSchema.In($"ALTER TABLE outbox.{table} DETACH PARTITION outbox.{table}_p{suffix}"));
        await ExecuteAsync(db.Source, TestSchema.In($"ALTER TABLE outbox.{records} ADD COLUMN added_later integer"));
        await InboxMarkerAsync(db, t0.AddDays(-60));
        var logger = new ListLogger();
        // With outbox on the search_path PostgreSQL prints the table in the ATTACH statement without its schema.
        await using var source = NpgsqlDataSource.Create(new NpgsqlConnectionStringBuilder(db.ConnectionString)
            { SearchPath = outboxOnSearchPath ? "outbox,public" : null }.ConnectionString);
        using var store = Store(db with { Source = source }, new ManualClock(t0.AddHours(8)), new OutboxPartitioning { Interval = Hour, Ahead = 4 }, logger);

        await store.PurgeAsync(parts[1].HiTime, t0.AddDays(-30), t0.AddDays(-30), 1000);

        var warning = Assert.Single(logger.Entries, x => x.Level == LogLevel.Warning);
        Assert.Contains($"partition {records}_p{suffix} lacks a column", warning.Message, StringComparison.Ordinal);
        Assert.Contains("added_later", warning.Message, StringComparison.Ordinal);
        Assert.DoesNotContain($"{db.Guard}_p{suffix}", warning.Message, StringComparison.Ordinal);

        await ExecuteAsync(db.Source, TestSchema.In($"ALTER TABLE outbox.{records}_p{suffix} ADD COLUMN added_later integer"));
        logger.Entries.Clear();
        await store.PurgeAsync(parts[1].HiTime, t0.AddDays(-30), t0.AddDays(-30), 1000);

        Assert.DoesNotContain(logger.Entries, x => x.Level >= LogLevel.Warning);
        Assert.Contains(await PartsAsync(db, db.Guard), x => x.Lo == parts[0].Lo && x.Attached);
        Assert.Contains(await PartsAsync(db, records), x => x.Lo == parts[0].Lo && x.Attached);
    }

    /// <summary>
    /// The same with a detach that was interrupted: on PostgreSQL 17 FINALIZE works and the attach fails, on 18 FINALIZE itself
    /// fails with 42804, the partition stays pending, and no other partition of the parent can be detached meanwhile (55000).
    /// Both warn and purge the inbox; whether another partition goes depends on the version.
    /// </summary>
    [Theory]
    [MemberData(nameof(Layouts))]
    public async Task PendingDetach_WithoutAColumnOfTheParent_Warns_AndTheInboxPurgeRuns(OutboxStorageLayout layout)
    {
        var db = await CreateDatabaseAsync(layout, partitioned: true, Hour, ahead: 4);
        var t0 = DateTime.UtcNow;
        var parts = await PartsAsync(db, db.Guard);
        var suffix = $"{parts[0].LoTime:yyyyMMddHHmmss}";
        await InsertAsync(db, OutboxMessageIds.New(parts[0].LoTime.AddMinutes(1))); // pending: the guard re-attaches its table
        await PendingDetachAsync(db, suffix);
        await ExecuteAsync(db.Source, TestSchema.In($"ALTER TABLE outbox.{db.Guard} ADD COLUMN added_later integer"));
        await InboxMarkerAsync(db, t0.AddDays(-60));
        var logger = new ListLogger();
        using var store = Store(db, new ManualClock(t0.AddHours(8)), new OutboxPartitioning { Interval = Hour, Ahead = 4 }, logger);

        var purged = await store.PurgeAsync(parts[1].HiTime, t0.AddDays(-30), t0.AddDays(-30), 1000);

        Assert.Equal(1, purged.Inbox);
        AssertColumnMissingWarning(logger, $"{db.Guard}_p{suffix}");
        Assert.Contains(await PartsAsync(db, db.Guard), x => x.Lo == parts[0].Lo && !(x.Attached && !x.Pending));
        Assert.Equal(1, await CountAsync(db, $"{db.Guard}_p{suffix}"));
    }

    private static void AssertColumnMissingWarning(ListLogger logger, string partition) =>
        Assert.Contains(logger.Entries, x => x.Level == LogLevel.Warning && x.Message.Contains(partition, StringComparison.Ordinal)
            && x.Message.Contains("lacks a column of its parent table", StringComparison.Ordinal));

    // ------------------------------------------------------------------ startup and mismatch

    [Theory]
    [MemberData(nameof(Layouts))]
    public async Task SchemaCheck_ThrowsOnMismatches_LogsCriticalWhenUnmaintained_AndPurgeWarnsWithDefaults(OutboxStorageLayout layout)
    {
        var clock = new ManualClock(DateTimeOffset.UtcNow);
        var plain = await CreateDatabaseAsync(layout, partitioned: false);
        var logger = new ListLogger();

        // The marker on a plain schema throws, at startup and at purge.
        using (var configured = new NpgsqlPooledOutboxStore(plain.Source) { Schema = TestSchema.Current, Layout = layout, Partitioning = new OutboxPartitioning() })
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => configured.CheckSchemaAsync(true, logger, default));
            await Assert.ThrowsAsync<InvalidOperationException>(() => configured.PurgeAsync(DateTime.UtcNow, DateTime.UtcNow, DateTime.UtcNow, 10).AsTask());
        }
        // Plain and unconfigured: nothing.
        using (var unconfigured = Store(plain, clock))
            await unconfigured.CheckSchemaAsync(false, logger, default);
        Assert.Empty(logger.Entries);

        var db = await CreateDatabaseAsync(layout, partitioned: true);
        // Partitioned, no cleanup and no marker: Critical. Declared: nothing.
        using (var unmarked = new NpgsqlPooledOutboxStore(db.Source) { Schema = TestSchema.Current, Layout = layout, TimeProvider = clock })
        {
            await unmarked.CheckSchemaAsync(false, logger, default);
            Assert.Contains(logger.Entries, e => e.Level == LogLevel.Critical && e.Message.Contains("neither maintains", StringComparison.Ordinal));
            logger.Entries.Clear();
            await unmarked.CheckSchemaAsync(true, logger, default);
            Assert.Empty(logger.Entries);

            // Partitioning null on a partitioned schema: PurgeAsync maintains with the defaults and warns once.
            var purging = new ListLogger();
            using var defaults = new NpgsqlPooledOutboxStore(db.Source) { Schema = TestSchema.Current, Layout = layout, TimeProvider = clock, Logger = purging };
            await defaults.PurgeAsync(DateTime.UtcNow.AddDays(-7), DateTime.UtcNow.AddDays(-30), DateTime.UtcNow.AddDays(-30), 10);
            await defaults.PurgeAsync(DateTime.UtcNow.AddDays(-7), DateTime.UtcNow.AddDays(-30), DateTime.UtcNow.AddDays(-30), 10);
            Assert.Single(purging.Entries, e => e.Level == LogLevel.Warning);
        }

        // Headroom: with ensure suppressed (the maintenance lock held elsewhere) and the clock past the lookahead, purge logs
        // Error, the startup check logs Critical, and an insert beyond the last partition raises 23514.
        var late = new ManualClock(DateTimeOffset.UtcNow.AddDays(10)); // past the defaults store's 7-day lookahead
        await using (var holder = await db.Source.OpenConnectionAsync())
        await using (var tx = await holder.BeginTransactionAsync())
        {
            await using (var hold = new NpgsqlCommand($"SELECT pg_advisory_xact_lock({OutboxSchemaName.PartitionLockKey(TestSchema.Current)})", holder, tx))
                await hold.ExecuteScalarAsync();
            var purging = new ListLogger();
            using var store = Store(db, late, logger: purging);
            var purged = await store.PurgeAsync(DateTime.UtcNow.AddDays(-7), DateTime.UtcNow.AddDays(-30), DateTime.UtcNow.AddDays(-30), 10);
            Assert.Equal(0, purged.PartitionsCreated);
            Assert.Contains(purging.Entries, e => e.Level == LogLevel.Error && e.Message.Contains("headroom", StringComparison.Ordinal));
            await store.CheckSchemaAsync(true, purging, default);
            Assert.Contains(purging.Entries, e => e.Level == LogLevel.Critical);
            var beyond = await Assert.ThrowsAsync<PostgresException>(() => InsertAsync(db, OutboxMessageIds.New(late.GetUtcNow())));
            Assert.Equal("23514", beyond.SqlState);
        }

        // A DEFAULT partition throws.
        await ExecuteAsync(db.Source, TestSchema.In($"CREATE TABLE outbox.{db.Guard}_default PARTITION OF outbox.{db.Guard} DEFAULT"));
        using (var store = Store(db, clock))
            await Assert.ThrowsAsync<InvalidOperationException>(() => store.CheckSchemaAsync(true, logger, default));

        if (layout == OutboxStorageLayout.Split)
        {
            // Half-partitioned Split throws: only the state table is partitioned.
            var half = await CreateDatabaseAsync(layout, partitioned: false);
            await ExecuteAsync(half.Source, TestSchema.In("""
                ALTER TABLE outbox.outbox_message_state RENAME TO outbox_message_state_plain;
                CREATE TABLE outbox.outbox_message_state (LIKE outbox.outbox_message_state_plain) PARTITION BY RANGE (id);
                """));
            using var store = Store(half, clock);
            await Assert.ThrowsAsync<InvalidOperationException>(() => store.CheckSchemaAsync(true, logger, default));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SchemaCheck_FailsOnASplitSchemaWithoutItsFreshIndexOrWithTheLinkingForeignKey(bool partitioned)
    {
        var db = await CreateDatabaseAsync(OutboxStorageLayout.Split, partitioned);
        var logger = new ListLogger();
        var clock = new ManualClock(DateTimeOffset.UtcNow);
        using (var store = Store(db, clock))
            await store.CheckSchemaAsync(true, logger, default);

        await ExecuteAsync(db.Source, TestSchema.In("DROP INDEX outbox.\"IX_outbox_message_state_fresh\""));
        using (var store = Store(db, clock))
        {
            Assert.Contains("IX_outbox_message_state_fresh", (await Assert.ThrowsAsync<InvalidOperationException>(
                () => store.CheckSchemaAsync(true, logger, default))).Message);
        }

        await ExecuteAsync(db.Source, TestSchema.In($"CREATE INDEX \"IX_outbox_message_state_fresh\" ON outbox.outbox_message_state (id) WHERE {OutboxSchema.FreshFilter}"));
        await ExecuteAsync(db.Source, TestSchema.In("ALTER TABLE outbox.outbox_message_state ADD CONSTRAINT \"FK_outbox_message_state_outbox_message_records_id\" ") +
            TestSchema.In("FOREIGN KEY (id) REFERENCES outbox.outbox_message_records (id)"));
        using (var store = Store(db, clock))
        {
            Assert.Contains("FK_outbox_message_state_outbox_message_records_id", (await Assert.ThrowsAsync<InvalidOperationException>(
                () => store.CheckSchemaAsync(true, logger, default))).Message);
        }

        await ExecuteAsync(db.Source, TestSchema.In("ALTER TABLE outbox.outbox_message_state DROP CONSTRAINT \"FK_outbox_message_state_outbox_message_records_id\""));
        using (var store = Store(db, clock))
            await store.CheckSchemaAsync(true, logger, default);
    }

    /// <summary>
    /// A database without the schema, or with only a part of it, used to let the host start: the worker then failed on every
    /// read. The start now fails and names each missing table and the script that creates it.
    /// </summary>
    [Theory]
    [InlineData(OutboxStorageLayout.SingleTable, "DROP TABLE outbox.outbox_messages", "outbox.outbox_messages", "outbox.sql")]
    [InlineData(OutboxStorageLayout.SingleTable, "DROP SCHEMA outbox CASCADE", "outbox.outbox_messages", "outbox.sql")]
    [InlineData(OutboxStorageLayout.Split, "DROP TABLE outbox.outbox_message_state", "outbox.outbox_message_state", "outbox-split.sql")]
    [InlineData(OutboxStorageLayout.Split, "DROP SCHEMA outbox CASCADE", "outbox.outbox_message_records, outbox.outbox_message_state", "outbox-split.sql")]
    public async Task SchemaCheck_NamesEachMissingTable_AndItsScript(OutboxStorageLayout layout, string damage, string missing, string script)
    {
        var db = await CreateDatabaseAsync(layout, partitioned: false);
        await ExecuteAsync(db.Source, TestSchema.In(damage));
        using var store = Store(db, new ManualClock(DateTimeOffset.UtcNow));

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => store.CheckSchemaAsync(true, new ListLogger(), default));

        Assert.Contains($"missing: {TestSchema.In(missing)}.", error.Message, StringComparison.Ordinal);
        Assert.Contains(TestSchema.Script(script) + " ", error.Message, StringComparison.Ordinal);
    }

    /// <summary>The likeliest cause of a missing table on a database that has the schema: the other layout.</summary>
    [Theory]
    [InlineData(OutboxStorageLayout.SingleTable, OutboxStorageLayout.Split)]
    [InlineData(OutboxStorageLayout.Split, OutboxStorageLayout.SingleTable)]
    public async Task SchemaCheck_OnTheOtherLayoutsDatabase_NamesTheLayoutToConfigure(OutboxStorageLayout database, OutboxStorageLayout configured)
    {
        var db = await CreateDatabaseAsync(database, partitioned: false);
        using var store = new NpgsqlPooledOutboxStore(db.Source) { Schema = TestSchema.Current, Layout = configured };

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => store.CheckSchemaAsync(true, new ListLogger(), default));

        Assert.Contains($"AddOutboxStorageLayout(OutboxStorageLayout.{database})", error.Message, StringComparison.Ordinal);
    }

    // Constraint names are unique per table only, so an application's own constraint may carry the linking key's name.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SchemaCheck_IgnoresUnrelatedConstraintsWithTheLinkingForeignKeysName(bool partitioned)
    {
        const string Name = "\"FK_outbox_message_state_outbox_message_records_id\"";
        var db = await CreateDatabaseAsync(OutboxStorageLayout.Split, partitioned);
        var logger = new ListLogger();
        var clock = new ManualClock(DateTimeOffset.UtcNow);
        await ExecuteAsync(db.Source, $"CREATE TABLE public.unrelated_parent (id uuid PRIMARY KEY, CONSTRAINT {Name} CHECK (id IS NOT NULL))");
        await ExecuteAsync(db.Source, $"CREATE TABLE public.unrelated_child (id uuid, CONSTRAINT {Name} FOREIGN KEY (id) REFERENCES public.unrelated_parent (id))");
        using (var store = Store(db, clock))
            await store.CheckSchemaAsync(true, logger, default);

        // The real one is still found among them.
        await ExecuteAsync(db.Source, TestSchema.In($"ALTER TABLE outbox.outbox_message_state ADD CONSTRAINT {Name} FOREIGN KEY (id) REFERENCES outbox.outbox_message_records (id)"));
        using (var store = Store(db, clock))
        {
            Assert.Contains("FK_outbox_message_state_outbox_message_records_id is present", (await Assert.ThrowsAsync<InvalidOperationException>(
                () => store.CheckSchemaAsync(true, logger, default))).Message);
        }
    }

    [Fact]
    public async Task SchemaCheck_RunsAtHostStartup_AndFailsItOnAMarkerOverPlainTables()
    {
        var plain = await CreateDatabaseAsync(OutboxStorageLayout.SingleTable, partitioned: false);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(Serializer);
        services.AddTestSchema().AddNpgsqlOutboxServices(plain.Source);
        services.AddOutboxPartitioning(runCleanupService: false);
        await using var sp = services.BuildServiceProvider();
        var check = sp.GetServices<IHostedService>().OfType<OutboxSchemaCheck>().Single();
        await Assert.ThrowsAsync<InvalidOperationException>(() => check.StartAsync(default));
    }

    /// <summary>
    /// A host may start while its database is away. The check then runs once the database answers: it cannot fail the start any
    /// more, so it logs the text that the start would have failed with, once, and the host goes on.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SchemaCheck_OnAnUnreachableDatabase_RunsAgainWhenItAnswers(bool withSchema)
    {
        var db = await CreateDatabaseAsync(OutboxStorageLayout.SingleTable, partitioned: false);
        if (!withSchema) await ExecuteAsync(db.Source, TestSchema.In("DROP SCHEMA outbox CASCADE"));
        var name = new NpgsqlConnectionStringBuilder(db.Source.ConnectionString).Database!;
        await using var admin = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        db.Source.Clear();
        await ExecuteAsync(admin, $"ALTER DATABASE \"{name}\" WITH ALLOW_CONNECTIONS false");
        await ExecuteAsync(admin, $"SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE datname = '{name}'");
        var logger = new ListLogger();
        var clock = new ShortTimers();
        var services = new ServiceCollection();
        services.AddSingleton<ILoggerFactory>(new OneLoggerFactory(logger));
        services.AddSingleton(typeof(ILogger<>), typeof(Logger<>));
        services.AddSingleton<TimeProvider>(clock);
        services.AddSingleton(Serializer);
        services.AddTestSchema().AddNpgsqlOutboxServices(db.Source);
        // A dispatching host also compares where its contexts save. That needs the database as well, so it waits too.
        services.AddSingleton(new OutboxWorkerMarker());
        services.AddSingleton(new OutboxRegistration("A context of another database", typeof(string),
            _ => (new NpgsqlConnection(TestDbContextFactory.ConnectionString), OutboxLayoutSql.For(OutboxStorageLayout.SingleTable, TestSchema.Current))));
        await using var provider = services.BuildServiceProvider();
        var check = provider.GetServices<IHostedService>().OfType<OutboxSchemaCheck>().Single();

        await check.StartAsync(default);
        await clock.WaitForTimersAsync(3);
        Assert.Equal(LogLevel.Warning, Assert.Single(logger.Entries).Level);
        await ExecuteAsync(admin, $"ALTER DATABASE \"{name}\" WITH ALLOW_CONNECTIONS true");
        await check.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(30));
        await check.StopAsync(default);

        if (withSchema)
        {
            var late = Assert.Single(logger.Entries.Skip(1));
            Assert.Equal(LogLevel.Error, late.Level);
            Assert.Contains("A context of another database", late.Message, StringComparison.Ordinal);
            return;
        }
        var (level, message) = Assert.Single(logger.Entries.Skip(1));
        Assert.Equal(LogLevel.Critical, level);
        Assert.Contains(TestSchema.In("missing: outbox.outbox_messages."), message, StringComparison.Ordinal);
        Assert.Contains(TestSchema.Script("outbox.sql") + " ", message, StringComparison.Ordinal);
    }

    // ------------------------------------------------------------------ helpers

    /// <summary>Real timers that fire after 20 ms, and a count of them.</summary>
    private sealed class ShortTimers : TimeProvider
    {
        private int _timers;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Interlocked.Increment(ref _timers);
            return base.CreateTimer(callback, state, TimeSpan.FromMilliseconds(20), period);
        }

        public async Task WaitForTimersAsync(int count)
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            while (Volatile.Read(ref _timers) < count) await Task.Delay(20, deadline.Token);
        }
    }

    private sealed class OneLoggerFactory(ILogger logger) : ILoggerFactory
    {
        public ILogger CreateLogger(string categoryName) => logger;
        public void AddProvider(ILoggerProvider provider) { }
        public void Dispose() { }
    }

    private sealed class ManualClock(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset _now = now;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan by) => _now += by;
    }

    private sealed class ListLogger : ILogger
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel <= LogLevel.Debug) return;
            lock (Entries) Entries.Add((logLevel, formatter(state, exception)));
        }
    }
}
