using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Princz.Outbox.Test.ExampleServices.IntegrationEvents;
using Princz.Outbox.Test.TestUtils;
using Princz.Outbox.Test.TestUtils.PostgreSql;
using Xunit;
using Princz.Outbox.Persistence.EFCore;
using Princz.Outbox.Persistence.Npgsql;

namespace Princz.Outbox.Test.TestCases;

/// <summary>
/// REVISION 3: ids carry the enqueue time. Every writer rejects ids outside [2020-01-01, now + MaxIdClockSkew]; the C# and SQL
/// readings of the time agree; both layouts claim fresh rows in id order and report the oldest pending id's time. Each layout
/// gets its own database built by its migration set (which also creates outbox.message_time).
/// </summary>
public sealed class OutboxMessageIdTimeTests(TestDbInDockerFixture fixture) : TestDbTestBase(fixture), IAsyncLifetime
{
    private readonly Dictionary<OutboxStorageLayout, string> _databases = new();

    public async Task InitializeAsync()
    {
        await using var administrator = new NpgsqlConnection(TestDbContextFactory.ConnectionString);
        await administrator.OpenAsync();
        foreach (var layout in new[] { OutboxStorageLayout.SingleTable, OutboxStorageLayout.Split })
        {
            var name = "idtime_" + layout.ToString().ToLowerInvariant() + "_" + Guid.NewGuid().ToString("N");
            await using (var create = new NpgsqlCommand($"CREATE DATABASE {name}", administrator))
                await create.ExecuteNonQueryAsync();
            var connectionString = new NpgsqlConnectionStringBuilder(TestDbContextFactory.ConnectionString) { Database = name }.ConnectionString;
            _databases[layout] = connectionString;
            await using var context = OutboxContentColumnsTests.CreateContext(layout, connectionString);
            await context.Database.MigrateAsync();
            await context.Database.ExecuteSqlRawAsync(
                TestSchema.In("INSERT INTO outbox.outbox_message_types (id, assembly_qualified_type_name) VALUES ({0}, {1})"),
                TestDataFactory.ProductAddedEventTypeId, typeof(ProductAddedEvent).AssemblyQualifiedName!);
        }
    }

    public async Task DisposeAsync()
    {
        NpgsqlConnection.ClearAllPools();
        await using var administrator = new NpgsqlConnection(TestDbContextFactory.ConnectionString);
        await administrator.OpenAsync();
        foreach (var connectionString in _databases.Values)
        {
            await using var drop = new NpgsqlCommand(
                $"DROP DATABASE {new NpgsqlConnectionStringBuilder(connectionString).Database} WITH (FORCE)", administrator);
            await drop.ExecuteNonQueryAsync();
        }
    }

    private static ProductAddedEvent Message(Guid id) =>
        new() { Id = 1, Name = "id-time", CreationDate = DateTime.UtcNow, OutboxMessageId = id };

    private static string Records(OutboxStorageLayout layout) =>
        layout == OutboxStorageLayout.Split ? TestSchema.In("outbox.outbox_message_records") : TestSchema.In("outbox.outbox_messages");

    private async Task<NpgsqlDataSource> CleanAsync(OutboxStorageLayout layout)
    {
        var source = NpgsqlDataSource.Create(_databases[layout]);
        await using var clear = source.CreateCommand($"DELETE FROM {Records(layout)}"); // Split: cascades to state
        await clear.ExecuteNonQueryAsync();
        return source;
    }

    private static async Task<IOutboxUnitOfWork> CreateWriterAsync(string writer, OutboxStorageLayout layout, string connectionString,
        NpgsqlDataSource source, TimeProvider? clock = null)
    {
        clock ??= TimeProvider.System;
        var serializer = TestDataFactory.JsonOutboxSerializer;
        switch (writer)
        {
            case "ef" when layout == OutboxStorageLayout.Split:
                return await new EFCoreOutboxUnitOfWorkProvider<OutboxSplitDbContext>(
                    new OutboxContentColumnsTests.Factory<OutboxSplitDbContext>(
                        () => (OutboxSplitDbContext)OutboxContentColumnsTests.CreateContext(layout, connectionString)),
                    serializer, clock).CreateUnitOfWorkAsync();
            case "ef":
                return await new EFCoreOutboxUnitOfWorkProvider<OutboxDbContext>(
                    new OutboxContentColumnsTests.Factory<OutboxDbContext>(() => OutboxContentColumnsTests.CreateContext(layout, connectionString)),
                    serializer, clock).CreateUnitOfWorkAsync();
            default:
                var mode = writer == "array" ? OutboxWriterMode.Array : writer == "copy" ? OutboxWriterMode.Copy : OutboxWriterMode.Batch;
                return await new NpgsqlOutboxUnitOfWorkProvider(source, serializer, clock, writerMode: mode, layout: layout, schema: TestSchema.Current).CreateUnitOfWorkAsync();
        }
    }

    // A v4 id whose first 48 bits lie far in the future; the random-v4 rate is checked separately below.
    private static readonly Guid V4 = Guid.Parse("f47ac10b-58cc-4372-a567-0e02b2c3d479");

    private static Guid[] RejectedIds() =>
    [
        V4,
        OutboxMessageIds.New(DateTimeOffset.UtcNow.AddHours(1)),
        OutboxMessageIds.New(new DateTimeOffset(2019, 12, 31, 23, 59, 59, 999, TimeSpan.Zero)),
    ];

    private static Guid[] AcceptedIds() =>
    [
        OutboxMessageIds.New(),
        Guid.CreateVersion7(),
        OutboxMessageIds.New(DateTimeOffset.UtcNow.AddSeconds(30)), // inside the default 1 min skew
    ];

    public static TheoryData<OutboxStorageLayout, string> Writers()
    {
        var data = new TheoryData<OutboxStorageLayout, string>();
        foreach (var layout in new[] { OutboxStorageLayout.SingleTable, OutboxStorageLayout.Split })
        {
            foreach (var writer in new[] { "v1", "array", "copy", "ef", "interceptor" })
            data.Add(layout, writer);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Writers))]
    public async Task EveryWriter_RejectsIdsOutsideTheTimeWindow_AndStoresUlidsAndUuidV7s(OutboxStorageLayout layout, string writer)
    {
        await using var source = await CleanAsync(layout);
        var connectionString = _databases[layout];

        foreach (var id in RejectedIds())
        {
            ArgumentException error;
            if (writer == "interceptor")
            {
                await using var context = OutboxContentColumnsTests.CreateContext(layout, connectionString,
                    new OutboxSaveChangesInterceptor(TestDataFactory.JsonOutboxSerializer, TimeProvider.System));
                OutboxSaveChangesInterceptor.AddPendingMessage(context, Message(id));
                error = await Assert.ThrowsAnyAsync<ArgumentException>(() => context.SaveChangesAsync());
            }
            else
            {
                await using var unit = await CreateWriterAsync(writer, layout, connectionString, source);
                error = Assert.ThrowsAny<ArgumentException>(() => unit.AddOutboxMessage(Message(id)));
            }
            Assert.Contains(id.ToString(), error.Message);
        }

        var accepted = AcceptedIds();
        if (writer == "interceptor")
        {
            await using var context = OutboxContentColumnsTests.CreateContext(layout, connectionString,
                new OutboxSaveChangesInterceptor(TestDataFactory.JsonOutboxSerializer, TimeProvider.System));
            foreach (var id in accepted) OutboxSaveChangesInterceptor.AddPendingMessage(context, Message(id));
            await context.SaveChangesAsync();
        }
        else
        {
            await using var unit = await CreateWriterAsync(writer, layout, connectionString, source);
            foreach (var id in accepted) unit.AddOutboxMessage(Message(id));
            await unit.CommitAsync();
        }
        Assert.Equal(accepted.Order().ToArray(), (await IdsAsync(source, layout)).Order().ToArray());
    }

    [Fact]
    public async Task Writers_CheckAgainstTheirClockAndTheConfiguredSkew()
    {
        const OutboxStorageLayout layout = OutboxStorageLayout.SingleTable;
        await using var source = await CleanAsync(layout);
        var connectionString = _databases[layout];

        // A clock a year behind: an id made now is "in the future" for it.
        var past = new FixedClock(DateTimeOffset.UtcNow.AddYears(-1));
        await using (var unit = await CreateWriterAsync("v1", layout, connectionString, source, past))
        {
            Assert.ThrowsAny<ArgumentException>(() => unit.AddOutboxMessage(Message(OutboxMessageIds.New())));
            unit.AddOutboxMessage(Message(OutboxMessageIds.New(past.GetUtcNow())));
        }

        // The registered writer takes OutboxOptions.MaxIdClockSkew.
        var ahead = OutboxMessageIds.New(DateTimeOffset.UtcNow.AddMinutes(5));
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(TestDataFactory.JsonOutboxSerializer);
        services.AddTestSchema().AddNpgsqlOutboxServices(source);
        services.Configure<OutboxOptions>(o => o.MaxIdClockSkew = TimeSpan.FromMinutes(10));
        await using var provider = services.BuildServiceProvider();
        await using (var unit = await provider.GetRequiredService<IOutboxUnitOfWorkProvider>().CreateUnitOfWorkAsync())
        {
            unit.AddOutboxMessage(Message(ahead));
            await unit.CommitAsync();
        }
        Assert.Equal(new[] { ahead }, await IdsAsync(source, layout));
    }

    // N21: a writer reads the clock once per unit while its ids stay under the bound of that reading.
    [Theory]
    [InlineData("v1")]
    [InlineData("array")]
    [InlineData("ef")]
    public async Task Writers_ReadTheClockOncePerUnit_WhileIdsStayUnderItsBound(string writer)
    {
        const OutboxStorageLayout layout = OutboxStorageLayout.SingleTable;
        await using var source = await CleanAsync(layout);
        var clock = new CountingClock(DateTimeOffset.UtcNow);
        await using var unit = await CreateWriterAsync(writer, layout, _databases[layout], source, clock);

        var before = clock.Reads;
        for (var i = 0; i < 10; i++)
            unit.AddOutboxMessage(Message(OutboxMessageIds.New(clock.Now.AddMilliseconds(-i))));
        Assert.Equal(before + 1, clock.Reads);

        // An id above the bound reads the clock again, and is checked against the new reading.
        clock.Now = clock.Now.AddMinutes(5);
        unit.AddOutboxMessage(Message(OutboxMessageIds.New(clock.Now)));
        Assert.Equal(before + 2, clock.Reads);
        Assert.ThrowsAny<ArgumentException>(() => unit.AddOutboxMessage(Message(OutboxMessageIds.New(clock.Now.AddMinutes(2)))));
    }

    [Fact]
    public void RandomV4Ids_AreRejected_AndGetTimestampReadsUlidsAndUuidV7s()
    {
        var now = DateTimeOffset.UtcNow;
        var accepted = 0;
        for (var i = 0; i < 1000; i++)
        {
            try { OutboxMessageIds.EnsureTimeOrdered(Guid.NewGuid(), now, OutboxOptions.DefaultMaxIdClockSkew); accepted++; }
            catch (ArgumentException) { }
        }
        Assert.True(accepted <= 10, $"{accepted} of 1000 random v4 ids passed");

        var at = new DateTimeOffset(2026, 11, 9, 12, 34, 56, 789, TimeSpan.Zero);
        Assert.Equal(at, OutboxMessageIds.GetTimestamp(OutboxMessageIds.New(at)));
        Assert.Equal(at, OutboxMessageIds.GetTimestamp(Guid.CreateVersion7(at)));
        Assert.Equal(OutboxMessageIds.MinTimestamp, OutboxMessageIds.GetTimestamp(OutboxMessageIds.New(OutboxMessageIds.MinTimestamp)));
        OutboxMessageIds.EnsureTimeOrdered(OutboxMessageIds.New(now.AddMinutes(1)), now, OutboxOptions.DefaultMaxIdClockSkew);
        Assert.ThrowsAny<ArgumentException>(() =>
            OutboxMessageIds.EnsureTimeOrdered(OutboxMessageIds.New(now.AddMinutes(1).AddMilliseconds(1)), now, OutboxOptions.DefaultMaxIdClockSkew));
    }

    [Theory]
    [InlineData(OutboxStorageLayout.SingleTable)]
    [InlineData(OutboxStorageLayout.Split)]
    public async Task MessageTime_InSql_AgreesWithTheCSharpHelper_AndTheUuidRoundTripsByteForByte(OutboxStorageLayout layout)
    {
        await using var source = NpgsqlDataSource.Create(_databases[layout]);
        var instants = new[]
        {
            OutboxMessageIds.MinTimestamp,
            new DateTimeOffset(2026, 11, 9, 12, 34, 56, 789, TimeSpan.Zero),
            new DateTimeOffset(2099, 12, 31, 23, 59, 59, 999, TimeSpan.Zero),
            DateTimeOffset.UtcNow,
        };
        foreach (var id in instants.SelectMany(t => new[] { OutboxMessageIds.New(t), Guid.CreateVersion7(t) }))
        {
            await using var command = source.CreateCommand(
                TestSchema.In($"SELECT outbox.message_time($1), {OutboxLayoutSql.MessageTimeSql("$1")}, $1::text"));
            command.Parameters.AddWithValue(id);
            await using var reader = await command.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            var expected = OutboxMessageIds.GetTimestamp(id);
            Assert.Equal(expected, reader.GetFieldValue<DateTimeOffset>(0));
            Assert.Equal(expected, reader.GetFieldValue<DateTimeOffset>(1));
            Assert.Equal(id.ToString(), reader.GetString(2)); // PostgreSQL keeps the time in the first 12 hex digits
        }
    }

    [Theory]
    [InlineData(OutboxStorageLayout.SingleTable)]
    [InlineData(OutboxStorageLayout.Split)]
    public async Task FreshLane_ClaimsInIdOrder_AndOldestPendingIsTheOldestIdsTime(OutboxStorageLayout layout)
    {
        await using var source = await CleanAsync(layout);
        var start = DateTimeOffset.UtcNow.AddHours(-1);
        // Written in shuffled order: ids, not insertion order, decide the claim order.
        var ids = new[] { 7, 2, 9, 0, 5, 1, 8, 3, 6, 4 }.Select(k => OutboxMessageIds.New(start.AddSeconds(k))).ToArray();
        await using (var unit = await CreateWriterAsync("v1", layout, _databases[layout], source))
        {
            foreach (var id in ids) unit.AddOutboxMessage(Message(id));
            await unit.CommitAsync();
        }
        var sorted = ids.OrderBy(OutboxMessageIds.GetTimestamp).ToArray();
        using var store = new NpgsqlPooledOutboxStore(source) { Schema = TestSchema.Current, Layout = layout };
        Assert.Equal(OutboxMessageIds.GetTimestamp(sorted[0]).UtcDateTime, (await store.GetBacklogAsync()).OldestPending);

        await using (var batch = await store.ReadBatchAsync(100))
            Assert.Equal(sorted, batch.Messages.Select(m => m.Id));

        // Complete the oldest and send the second to the due lane (due at once): the oldest pending is still the second's time.
        await using (var batch = await store.ReadBatchAsync(2))
        {
            Assert.Equal(sorted[..2], batch.Messages.Select(m => m.Id));
            await batch.SaveAsync(new[] { sorted[0] }, new OutboxRetry[] { new(sorted[1], 0, "retry", TimeSpan.Zero) });
        }
        Assert.Equal(OutboxMessageIds.GetTimestamp(sorted[1]).UtcDateTime, (await store.GetBacklogAsync()).OldestPending);
        await using (var due = await store.ReadBatchAsync(10, OutboxReadLane.Due))
            Assert.Equal(new[] { sorted[1] }, due.Messages.Select(m => m.Id));
        await using (var fresh = await store.ReadBatchAsync(100))
            Assert.Equal(sorted[2..], fresh.Messages.Select(m => m.Id));
    }

    private static async Task<List<Guid>> IdsAsync(NpgsqlDataSource source, OutboxStorageLayout layout)
    {
        var ids = new List<Guid>();
        await using var command = source.CreateCommand($"SELECT id FROM {Records(layout)}");
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync()) ids.Add(reader.GetGuid(0));
        return ids;
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class CountingClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public int Reads { get; private set; }

        public override DateTimeOffset GetUtcNow()
        {
            Reads++;
            return Now;
        }
    }
}
