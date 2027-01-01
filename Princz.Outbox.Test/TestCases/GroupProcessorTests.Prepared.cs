using Npgsql;
using Princz.Messaging;
using Princz.Outbox.Test.TestUtils;
using Princz.Outbox.Test.TestUtils.PostgreSql;
using Xunit;

namespace Princz.Outbox.Test.TestCases;

// With the settings that UseNpgsql(string) gives: the statements are prepared from their second use on.
public sealed partial class GroupProcessorTests
{
    private NpgsqlDataSource DefaultSource(string more = "", int? port = null)
    {
        var settings = MessagingBuilder.WithDefaults(TestDbContextFactory.ConnectionString + more);
        if (port is { } other) (settings.Host, settings.Port, settings.SslMode, settings.GssEncryptionMode) = ("127.0.0.1", other, SslMode.Disable, GssEncryptionMode.Disable);
        return NpgsqlDataSource.Create(settings);
    }

    // The second pair shows that the proxy sees what the first says is gone.
    [Theory]
    [InlineData(1, "", false)]
    [InlineData(16, "", false)]
    [InlineData(1, ";Max Auto Prepare=0", true)]
    [InlineData(16, ";Max Auto Prepare=0", true)]
    public async Task WarmGroup_IsOneRoundTrip_AndIsParsedOnlyWithoutPreparation(int size, string more, bool parses)
    {
        const int Groups = 20;
        var frames = new PostgresFrames();
        var database = new NpgsqlConnectionStringBuilder(TestDbContextFactory.ConnectionString);
        await using var proxy = PausableTcpProxy.Start(database.Host!, database.Port, frames);
        await using var source = DefaultSource(more, proxy.Port);
        using var processor = Processor(source, Record);
        for (var i = 0; i < 4; i++) await processor.ProcessAsync(Group(size), default);

        var (parsed, synced, queries) = (frames['P'], frames['S'], frames['Q']);
        for (var i = 0; i < Groups; i++)
        {
            var group = Group(size);
            await processor.ProcessAsync(group, default);
            Assert.All(group, delivery => Assert.Equal(Settlement.Acknowledge, delivery.Settlement));
        }

        output.WriteLine($"{(frames['P'] - parsed) / (double)Groups} Parse, {(frames['S'] - synced) / (double)Groups} Sync and {(frames['Q'] - queries) / (double)Groups} Query for each group of {size}{more}");
        Assert.Equal(parses, frames['P'] > parsed);
        // The reset of the pool travels in front of the next batch and has no Sync of its own.
        Assert.Equal(Groups, frames['S'] - synced);
    }

    // The limit has to hold before the insert is parsed or its plan is taken from the cache: both take a lock on the table.
    [Theory]
    [InlineData(0)]
    [InlineData(4)]
    public async Task LockOnTheInbox_ReturnsTheGroupInTime_OnAColdAndAWarmConnection(int groups)
    {
        await using var source = DefaultSource(";Maximum Pool Size=1");
        using var processor = Processor(source, Record, new() { MarkerWait = TimeSpan.FromMilliseconds(200) });
        for (var i = 0; i < groups; i++) await processor.ProcessAsync(Group(2), default);
        var group = Group(2);
        await using (var other = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString))
        await using (var holder = await other.OpenConnectionAsync())
        await using (var held = await holder.BeginTransactionAsync())
        {
            await using (var command = new NpgsqlCommand($"LOCK TABLE {TestSchema.In("outbox.inbox_messages")} IN ACCESS EXCLUSIVE MODE", holder, held)) await command.ExecuteNonQueryAsync();
            await processor.ProcessAsync(group, default).AsTask().WaitAsync(TimeSpan.FromSeconds(10));
            AssertSettled(group, Settlement.Return, Settlement.Return);
        }

        await processor.ProcessAsync(group, default);
        AssertSettled(group, Settlement.Acknowledge, Settlement.Acknowledge);
        await AssertStoredAsync(group, 0, 1);
    }

    // A migration while the host runs: the server refuses the old plan once for each connection, and no message is to blame.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TableThatGetsAColumnBetweenTwoGroups_CostsNoMessageAnAttempt(bool returning)
    {
        await ExecuteAsync("DROP TABLE IF EXISTS group_shape; CREATE TABLE group_shape (a int)");
        await using var source = DefaultSource(";Maximum Pool Size=1");
        using var processor = Processor(source, (work, context) =>
        {
            Record(work, context);
            if (returning) context.Execute($"INSERT INTO group_shape DEFAULT VALUES RETURNING *");
            else context.Execute($"SELECT * FROM group_shape");
        });
        for (var i = 0; i < 4; i++) await processor.ProcessAsync(Group(2), default);
        await ExecuteAsync("ALTER TABLE group_shape ADD COLUMN b int");

        var group = Group(2);
        await processor.ProcessAsync(group, default);
        AssertSettled(group, Settlement.Acknowledge, Settlement.Acknowledge);
        await AssertStoredAsync(group, 0, 1);
    }

    // The same code as for the old plan, and the fault of the statement.
    [Fact]
    public async Task StatementThatTheServerDoesNotSupport_IsRejected()
    {
        await using var source = DefaultSource();
        using var processor = Processor(source, static (_, context) => context.Execute($"SELECT count(*) FROM group_effects FOR UPDATE"));
        var group = Group(1);
        await processor.ProcessAsync(group, default);
        AssertSettled(group, Settlement.Reject);
        var error = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync("SELECT count(*) FROM group_effects FOR UPDATE"));
        Assert.Equal(PostgresErrorCodes.FeatureNotSupported, error.SqlState);
    }

    // All connections are in use, which looks like a database that is away.
    [Fact]
    public async Task PoolWithoutAFreeConnection_ReturnsTheGroup_WhichCommitsLater()
    {
        await using var source = DefaultSource(";Maximum Pool Size=1;Timeout=1");
        using var processor = Processor(source, Record, new() { Outage = TimeSpan.Zero });
        var group = Group(2);
        await using (await source.OpenConnectionAsync())
        {
            await processor.ProcessAsync(group, default);
            AssertSettled(group, Settlement.Return, Settlement.Return);
        }
        await processor.ProcessAsync(group, default);
        AssertSettled(group, Settlement.Acknowledge, Settlement.Acknowledge);
        await AssertStoredAsync(group, 0, 1);
    }

    // The read fails at each of its uses in turn: unprepared, while it is prepared, and prepared.
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task ReadOfAHandler_ThatEndsWithALockTimeout_LeavesNoBrokenStatement(int before)
    {
        await ExecuteAsync("CREATE TABLE IF NOT EXISTS group_read (a int); TRUNCATE group_read; INSERT INTO group_read VALUES (1)");
        await using var source = DefaultSource(";Maximum Pool Size=1;Options=-c lock_timeout=100");
        using var processor = Processor(source, async (work, context, ct) =>
        {
            await using (var command = source.CreateCommand("SELECT a FROM group_read FOR UPDATE")) Assert.Equal(1, await command.ExecuteScalarAsync(ct));
            Record(work, context);
        });
        for (var i = 0; i < before; i++) await HandleAsync(Settlement.Acknowledge);
        await using (var other = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString))
        await using (var holder = await other.OpenConnectionAsync())
        await using (var held = await holder.BeginTransactionAsync())
        {
            await using (var command = new NpgsqlCommand("SELECT a FROM group_read FOR UPDATE", holder, held)) await command.ExecuteNonQueryAsync();
            await HandleAsync(Settlement.Reject);
        }
        for (var i = 0; i < 4; i++) await HandleAsync(Settlement.Acknowledge);

        async Task HandleAsync(Settlement expected)
        {
            var group = Group(1);
            await processor.ProcessAsync(group, default);
            AssertSettled(group, expected);
        }
    }
}
