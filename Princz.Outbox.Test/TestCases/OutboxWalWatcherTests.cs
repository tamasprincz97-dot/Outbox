using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Npgsql;
using Princz.Outbox.Test.ExampleServices.IntegrationEvents;
using Princz.Outbox.Test.TestUtils;
using Princz.Outbox.Test.TestUtils.PostgreSql;
using Testcontainers.PostgreSql;
using Xunit;
using Princz.Outbox.Persistence.EFCore;
using Princz.Outbox.Persistence.Npgsql;

namespace Princz.Outbox.Test.TestCases;

/// <summary>A server that allows logical replication.</summary>
public sealed class WalDbInDockerFixture : TestDbInDockerFixture
{
    protected override PostgreSqlBuilder Configure(PostgreSqlBuilder builder) => builder.WithCommand("-c", "wal_level=logical");
}

public sealed class OutboxWalWatcherTests(WalDbInDockerFixture fixture) : IClassFixture<WalDbInDockerFixture>
{
    private string ConnectionString => fixture.TestDbInDocker.ConnectionString;

    private OutboxStorageLayout Layout
    {
        get
        {
            using var context = fixture.TestDbInDocker.TestDbContextFactory.CreateDbContext();
            return Princz.Outbox.Persistence.EFCore.OutboxModelLayout.Of(context.Model);
        }
    }

    private NpgsqlWalOutboxNotifier Watcher(string? application = null, Microsoft.Extensions.Logging.ILogger? logger = null) => new(
        application is null ? ConnectionString : new NpgsqlConnectionStringBuilder(ConnectionString) { ApplicationName = application }.ConnectionString,
        Layout, publication: "outbox_wal_" + Guid.NewGuid().ToString("N")[..12], logger: logger, schema: TestSchema.Current) { StatusInterval = TimeSpan.FromMilliseconds(300) };

    // No notify channel and no notifier: nothing but the write-ahead log tells the watcher about a commit.
    private NpgsqlOutboxUnitOfWorkProvider Provider(NpgsqlDataSource source) =>
        new(source, TestDataFactory.JsonOutboxSerializer, TimeProvider.System, writerMode: OutboxWriterMode.Array, layout: Layout, schema: TestSchema.Current);

    private static async Task CommitOneAsync(NpgsqlOutboxUnitOfWorkProvider provider, int index)
    {
        await using var unit = await provider.CreateUnitOfWorkAsync();
        unit.AddOutboxMessage(Message(index));
        await unit.CommitAsync();
    }

    private static ProductAddedEvent Message(int index) => new()
    {
        Id = index, Name = $"message-{index}", CreationDate = DateTime.UtcNow, OutboxMessageId = OutboxMessageIds.New(),
    };

    [Fact]
    public async Task Commit_WakesTheWatcher_AndARollbackDoesNot()
    {
        await using var source = NpgsqlDataSource.Create(ConnectionString);
        await using var watcher = Watcher();
        using var patience = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        // The first wait opens the replication connection, which signals once its slot exists.
        await watcher.WaitAsync(patience.Token);
        var provider = Provider(source);
        var woken = watcher.WaitAsync(patience.Token).AsTask();

        await using (var rolledBack = await provider.CreateUnitOfWorkAsync())
            rolledBack.AddOutboxMessage(Message(0));
        await Task.Delay(300);
        Assert.False(woken.IsCompleted);

        await CommitOneAsync(provider, 1);
        await woken.WaitAsync(TimeSpan.FromSeconds(5));
    }

    // The watcher outlives its first caller, so its setup connection must not join that caller's TransactionScope. In it, the
    // new slot waits for the end of that transaction, so the first wait does not return, and with the caller's own connection
    // the scope holds two, so its commit fails (no prepared transactions).
    [Fact]
    public async Task FirstWaitInsideATransactionScope_StaysOutOfIt()
    {
        await using var source = NpgsqlDataSource.Create(ConnectionString);
        await using var watcher = Watcher();
        using (var scope = new System.Transactions.TransactionScope(System.Transactions.TransactionScopeAsyncFlowOption.Enabled))
        {
            // The first wait returns after the watcher has used its setup connection, connected or not.
            await using (await source.OpenConnectionAsync())
                await watcher.WaitAsync(CancellationToken.None).AsTask().WaitAsync(TimeSpan.FromSeconds(30));
            scope.Complete();
        }
    }

    [Fact]
    public async Task OtherWrites_DoNotWake_AndTheSlotDoesNotHoldTheirWal()
    {
        await using var source = NpgsqlDataSource.Create(ConnectionString);
        await using var watcher = Watcher();
        using var patience = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await watcher.WaitAsync(patience.Token);
        var woken = watcher.WaitAsync(patience.Token).AsTask();

        await using (var noise = source.CreateCommand(
            "CREATE TABLE IF NOT EXISTS public.wal_noise (x int); INSERT INTO public.wal_noise SELECT generate_series(1, 20000)"))
        {
            await noise.ExecuteNonQueryAsync(patience.Token);
        }

        string written;
        await using (var position = source.CreateCommand("SELECT pg_current_wal_flush_lsn()::text"))
            written = (string)(await position.ExecuteScalarAsync(patience.Token))!;

        // No outbox row was written, so the slot only moves if the watcher confirms the WAL it was told to skip.
        await using var confirmed = source.CreateCommand(
            $"SELECT coalesce(bool_and(confirmed_flush_lsn >= '{written}'::pg_lsn), false) FROM pg_replication_slots WHERE slot_name = '{watcher.SlotName}'");
        while (!(bool)(await confirmed.ExecuteScalarAsync(patience.Token))!) await Task.Delay(100, patience.Token);
        Assert.False(woken.IsCompleted);
    }

    [Fact]
    public async Task KilledConnection_Reconnects_AndDisposeLeavesNoSlot()
    {
        var application = "wal-" + Guid.NewGuid().ToString("N")[..16];
        await using var source = NpgsqlDataSource.Create(ConnectionString);
        using var patience = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        string slot;
        var log = new WakeConnectionLog();
        Assert.Null(WakeConnectionLog.Gauge("wal")); // no watcher runs, so there is no sample
        await using (var watcher = Watcher(application, log))
        {
            await watcher.WaitAsync(patience.Token);
            Assert.Equal(1, watcher.Connections);
            Assert.Empty(log.Reconnects);
            Assert.Equal(1, WakeConnectionLog.Gauge("wal"));

            await using (var kill = source.CreateCommand(
                $"SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE application_name = '{application}' AND backend_type = 'walsender'"))
            {
                await kill.ExecuteNonQueryAsync(patience.Token);
            }
            // A commit may have been missed with the connection, so the failure itself wakes the worker.
            await watcher.WaitAsync(patience.Token);
            Assert.Equal(0, WakeConnectionLog.Gauge("wal"));
            while (watcher.Connections < 2) await Task.Delay(50, patience.Token);
            await watcher.WaitAsync(patience.Token); // the reconnect's own signal

            var woken = watcher.WaitAsync(patience.Token).AsTask();
            await CommitOneAsync(Provider(source), 2);
            await woken.WaitAsync(TimeSpan.FromSeconds(5));
            slot = watcher.SlotName!;
            // The loss itself is no failed attempt.
            var reconnect = Assert.Single(log.Reconnects);
            Assert.Contains(watcher.Publication, reconnect);
            Assert.Contains("after 0 failed attempts", reconnect);
            Assert.Equal(1, WakeConnectionLog.Gauge("wal"));
        }
        Assert.Null(WakeConnectionLog.Gauge("wal"));

        // The slot is temporary: the server drops it with the connection, so a stopped watcher holds no WAL.
        await using var slots = source.CreateCommand($"SELECT count(*) FROM pg_replication_slots WHERE slot_name = '{slot}'");
        while ((long)(await slots.ExecuteScalarAsync(patience.Token))! != 0) await Task.Delay(100, patience.Token);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AddOutboxWalWatcher_ReplacesTheNotifier(bool watcherFirst)
    {
        var services = new ServiceCollection();
        services.AddOptions();
        if (watcherFirst) services.AddOutboxWalWatcher(ConnectionString);
        services.AddOutboxProcessorBackgroundService();
        if (!watcherFirst) services.AddOutboxWalWatcher(ConnectionString);
        await using var provider = services.BuildServiceProvider();

        Assert.IsType<NpgsqlWalOutboxNotifier>(provider.GetRequiredService<IOutboxNotifier>());
    }
}
