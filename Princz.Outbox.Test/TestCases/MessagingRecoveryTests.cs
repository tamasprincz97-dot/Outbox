using System.Diagnostics;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Princz.Outbox.Persistence.Npgsql;
using Princz.Outbox.Test.TestUtils;
using Princz.Outbox.Test.TestUtils.PostgreSql;
using RabbitMQ.Client;
using Xunit;
using Xunit.Abstractions;

namespace Princz.Outbox.Test.TestCases;

/// <summary>A whole host when its process, PostgreSQL or RabbitMQ fails: every published message has its effects once, and none is a dead letter.</summary>
public sealed partial class MessagingRecoveryTests(TestDbInDockerFixture fixture, RabbitMqPublisherFixture broker, ITestOutputHelper output)
    : TestDbTestBase(fixture), IClassFixture<RabbitMqPublisherFixture>, IAsyncLifetime
{
    private const int Messages = 16;
    private static readonly string[] Queues = ["record-work", "transact-work", "finish-work"];

    private readonly string _service = "recovery-" + Guid.NewGuid().ToString("N");
    /// <summary>What was published in a transaction that is known to be committed, outside the database under test.</summary>
    private readonly List<(Guid Message, Guid Order)> _published = [];
    private readonly NpgsqlDataSource _database = NpgsqlDataSource.Create(fixture.TestDbInDocker.TestDbContextFactory.ConnectionString);
    private IHost _producer = null!;

    public async Task InitializeAsync()
    {
        // No unique key: it would hide a second effect.
        await ExecuteAsync("CREATE TABLE IF NOT EXISTS recovery_effects (message_id uuid NOT NULL, order_id uuid NOT NULL, what text NOT NULL, at timestamptz NOT NULL DEFAULT clock_timestamp())");
        await ExecuteAsync($"{TestLayout.Tables.Truncate}, recovery_effects, {TestSchema.In("outbox.inbox_messages")}");
        await using (var connection = await broker.ConnectAmqp091Async())
        await using (var channel = await connection.CreateChannelAsync())
        {
            // The queues of the last test would get the messages of this one.
            foreach (var exchange in new[] { "recovery.recorded.v1", "recovery.transaction.v1", "recovery.done.v1", "recovery.recorded.v1.faulted", "recovery.transaction.v1.faulted", "recovery.fragile.v1", "recovery.fragile.v1.faulted" }) await channel.ExchangeDeleteAsync(exchange);
        }
        // Never started: it writes events, and sends none.
        _producer = RecoveryHost.Create(broker.ConnectionString, TestDbContextFactory.ConnectionString, _service, new(), receives: false);
    }

    public async Task DisposeAsync()
    {
        _producer.Dispose();
        await _database.DisposeAsync();
        // PublishFaults allows a fault to have no subscriber, which a later test with a publisher would meet.
        MessageTypeHelper.ForgetNoSubscribers();
    }

    [Theory]
    [InlineData(RecoveryHost.Recorded)]
    [InlineData(RecoveryHost.InTransaction)]
    public async Task ProcessKilledInAHandler_AnotherHostFinishes(string kind)
    {
        // All in the queues already: a message that the outbox still holds would be sent again and hide a lost one.
        await PublishToQueuesAsync(Messages);
        using (var child = await ChildAsync(broker.ConnectionString, TestDbContextFactory.ConnectionString, held: kind))
        {
            await child.ExpectAsync(RecoveryHost.Holding);
            await child.KillAsync();
        }
        Assert.True(await EffectsAsync() < 4 * Messages, "The handler did not hold its message.");

        using var host = await HostAsync();
        await AllOnceAsync(host);
    }

    // The batch with the COMMIT has left the process and has not reached the server. It arrives after the process is gone, or never.
    [Theory]
    [InlineData(RecoveryHost.Recorded, true)]
    [InlineData(RecoveryHost.Recorded, false)]
    [InlineData(RecoveryHost.InTransaction, true)]
    [InlineData(RecoveryHost.InTransaction, false)]
    public async Task ProcessKilledWhileItsCommitIsOnTheWay_AnotherHostFinishes(string kind, bool arrives)
    {
        await using var proxy = ToDatabase();
        using (var child = await ChildAsync(broker.ConnectionString, Through(proxy), held: ""))
        {
            // Only the event has the note, and the event goes with the COMMIT.
            var note = "held " + kind;
            var held = proxy.HoldAt(Encoding.UTF8.GetBytes(note));
            // Only the kind under test has it, so the COMMIT that is held is one of that kind.
            await PublishAsync(Messages, kind == RecoveryHost.Recorded ? note : "", kind == RecoveryHost.InTransaction ? note : "");
            await held.WaitAsync(TimeSpan.FromSeconds(30));
            await child.KillAsync();
        }
        if (arrives) proxy.Resume();
        else proxy.Cut();
        // The sessions of the child end, and with them what they had begun.
        await WaitAsync(async () => await ScalarAsync("SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND backend_type = 'client backend' AND state <> 'idle' AND pid <> pg_backend_pid()") == 0, "no session works");
        Assert.Equal(0, await ScalarAsync($"SELECT count(*) FROM recovery_effects e FULL JOIN {TestSchema.In("outbox.inbox_messages")} m USING (message_id) WHERE e.order_id IS NULL OR m.consumer_id IS NULL"));

        using var host = await HostAsync();
        await AllOnceAsync(host);
    }

    [Fact]
    public async Task ProcessKilledBetweenCommitAndAcknowledgement_TheNextHostFindsTheMarkers()
    {
        await PublishToQueuesAsync(Messages);
        var uri = new Uri(broker.ConnectionString);
        await using var proxy = PausableTcpProxy.Start(uri.Host, uri.Port);
        // Basic.Ack, class 60 and method 80. From the first one on nothing of the child reaches the broker.
        var acknowledges = proxy.HoldAt(0, 60, 0, 80);
        using (var child = await ChildAsync(new UriBuilder(uri) { Host = "127.0.0.1", Port = proxy.Port }.Uri.ToString(), TestDbContextFactory.ConnectionString, held: ""))
        {
            await acknowledges.WaitAsync(TimeSpan.FromSeconds(30));
            await WaitAsync(async () => await ScalarAsync("SELECT count(*) FROM recovery_effects WHERE what = 'work'") == 2 * Messages, "the child committed everything");
            await child.KillAsync();
        }
        proxy.Cut();
        // Nothing was acknowledged, so everything comes back.
        await WaitAsync(async () => await CountAsync($"{_service}.record-work") + await CountAsync($"{_service}.transact-work") == 2 * Messages, "the broker has every message again");

        var behaviour = new RecoveryHost.Behaviour();
        using var host = await HostAsync(behaviour);
        await AllOnceAsync(host);
    }

    [Theory]
    [InlineData(10)]
    [InlineData(60)]
    public async Task DatabaseAway_EverythingIsDoneAfterwards(int seconds)
    {
        await using var proxy = ToDatabase();
        var behaviour = new RecoveryHost.Behaviour { DelayMilliseconds = 20 };
        using var host = await HostAsync(behaviour, database: Through(proxy));
        using var stop = new CancellationTokenSource();
        var producing = ProduceAsync(stop.Token);
        await WaitAsync(async () => await EffectsAsync() > 100, "the host works");

        // Until the checks have run, however late they come.
        proxy.Cut(refuseFor: TimeSpan.FromMinutes(5));
        await Task.Delay(TimeSpan.FromSeconds(1));
        var during = await EffectsAsync();
        var calls = behaviour.Calls;
        // The outage is not one in which nothing was tried. The outbox of the host is away too, so its queues can be empty: another host fills them.
        using (var sender = RecoveryHost.Create(broker.ConnectionString, TestDbContextFactory.ConnectionString, _service, new(), receives: false))
        {
            await sender.StartAsync();
            await WaitAsync(() => Task.FromResult(behaviour.Calls > calls), "a handler runs while the database is away");
            await sender.StopAsync();
        }
        await Task.Delay(TimeSpan.FromSeconds(seconds - 1));
        Assert.Equal(during, await EffectsAsync());
        // The clock of the server also dates the effects.
        await using var clock = _database.CreateCommand("SELECT clock_timestamp()");
        var end = (DateTime)(await clock.ExecuteScalarAsync())!;
        proxy.RefuseNewConnections(TimeSpan.Zero);
        await stop.CancelAsync();
        await producing;
        var waiting = 2 * _published.Count - during;
        Assert.True(waiting > 0);

        await AllOnceAsync(host);
        await using var last = _database.CreateCommand("SELECT max(at) FROM recovery_effects");
        output.WriteLine($"{waiting} effects were open. The last commit of a handler came {((DateTime)(await last.ExecuteScalarAsync())! - end).TotalSeconds:F1} s after the end of an outage of {seconds} s.");
    }

    [Fact]
    public async Task BrokerRestarted_TheEventsStayInTheOutbox_AndAreSentLater()
    {
        using var host = await HostAsync(new() { DelayMilliseconds = 20 });
        using var stop = new CancellationTokenSource();
        var producing = ProduceAsync(stop.Token);
        await WaitAsync(async () => await EffectsAsync() > 100, "the host works");

        await ControlAsync("stop_app");
        var before = _published.Count;
        await WaitAsync(() => Task.FromResult(_published.Count >= before + 20), "events wait in the outbox");
        var during = await EffectsAsync();
        Assert.True(during < 2 * _published.Count);
        await ControlAsync("start_app");
        await ControlAsync("await_startup");
        await stop.CancelAsync();
        await producing;

        await AllOnceAsync(host);
    }

    [Fact]
    public async Task EachMessageTwice_OnTwoHosts_HasItsEffectsOnce()
    {
        // The first host could empty the queues before the second one runs, so the handlers wait until both hosts have messages.
        var both = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = new RecoveryHost.Behaviour { DelayMilliseconds = 5, Gate = both.Task };
        var second = new RecoveryHost.Behaviour { DelayMilliseconds = 5, Gate = both.Task };
        await PublishToQueuesAsync(5 * Messages);
        await using (var connection = await broker.ConnectAmqp091Async())
        await using (var channel = await connection.CreateChannelAsync(new(publisherConfirmationsEnabled: true, publisherConfirmationTrackingEnabled: true)))
        {
            foreach (var queue in Queues.Take(2))
            {
                var copies = new List<BasicGetResult>();
                while (await channel.BasicGetAsync($"{_service}.{queue}", autoAck: false) is { } got) copies.Add(got);
                foreach (var copy in copies) await channel.BasicPublishAsync("", $"{_service}.{queue}", mandatory: true, new BasicProperties(copy.BasicProperties), copy.Body);
            }
        }
        await WaitAsync(async () => await WaitingAsync() == 20 * Messages, "every message is there twice");

        using var one = await HostAsync(first);
        using var two = await HostAsync(second);
        try { await Polling.WaitUntil(() => first.Calls > 0 && second.Calls > 0, "both hosts have messages"); }
        finally { both.SetResult(); }
        await AllOnceAsync(one, two);
    }

    [Fact]
    public async Task HostsThatStopAgainAndAgain_MakeNoDeadLetter()
    {
        // One message of each kind is in a handler at every stop, more often than the limit of 5 failures.
        for (var round = 0; round < 8; round++)
        {
            var held = 0;
            using var host = await HostAsync(new() { Held = RecoveryHost.Both, DelayMilliseconds = 20, OnHold = () => Interlocked.Increment(ref held) });
            if (round == 0) await PublishAsync(Messages);
            await Polling.WaitUntil(() => Volatile.Read(ref held) == 2, "both handlers hold their message");
            using var grace = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
            await host.StopAsync(grace.Token);
        }

        using var last = await HostAsync();
        await AllOnceAsync(last);
    }

    /// <summary>Waits until everything is done and checks it: for each message one marker and one row for each handler, and empty queues.</summary>
    private async Task AllOnceAsync(params IHost[] hosts)
    {
        var expected = 2 * _published.Count;
        // Also no row left to send: a second copy of an event would still be in the outbox.
        await WaitAsync(async () => await EffectsAsync() >= expected && await WaitingAsync() == 0 && await OpenRowsAsync() == 0, "everything is done", 90);
        // A message that is not acknowledged comes back when its host is gone.
        foreach (var host in hosts) await host.StopAsync();
        Assert.Equal(0, await WaitingAsync());
        foreach (var queue in Queues) Assert.Equal(0, await CountAsync($"{_service}.{queue}.dead-letters"));

        Guid[] messages = [.. _published.Select(one => one.Message)], orders = [.. _published.Select(one => one.Order)];
        Assert.Equal(_published.Count, await ScalarAsync("SELECT count(*) FROM (SELECT order_id FROM recovery_effects WHERE order_id = ANY($1) GROUP BY order_id HAVING count(*) FILTER (WHERE what = 'work') = 1 AND count(*) FILTER (WHERE what = 'done') = 1) once", orders));
        Assert.Equal(expected, await EffectsAsync());
        var inbox = TestSchema.In("outbox.inbox_messages");
        Assert.Equal(_published.Count, await ScalarAsync($"SELECT count(*) FROM (SELECT message_id FROM {inbox} WHERE message_id = ANY($1) GROUP BY message_id HAVING count(*) = 1) once", messages));
        Assert.Equal(expected, await ScalarAsync($"SELECT count(*) FROM {inbox}"));
    }

    private async Task PublishAsync(int count, string note = "", string? transactionNote = null)
    {
        await using var connection = await _database.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        var outbox = _producer.Services.GetRequiredService<IOutbox>();
        var published = new List<(Guid, Guid)>();
        for (var i = 0; i < count; i++)
        {
            var (recorded, inTransaction) = ((OutboxMessageIds.New(), Guid.NewGuid()), (OutboxMessageIds.New(), Guid.NewGuid()));
            await outbox.For(connection, transaction).InsertAsync(new RecoveryHost.RecordedWork(recorded.Item2, i, note), recorded.Item1);
            await outbox.For(connection, transaction).InsertAsync(new RecoveryHost.TransactionWork(inTransaction.Item2, i, transactionNote ?? note), inTransaction.Item1);
            published.AddRange([recorded, inTransaction]);
        }
        await outbox.CommitAsync(connection, transaction);
        _published.AddRange(published);
    }

    /// <summary>The messages wait in their queues, and no host runs.</summary>
    private async Task PublishToQueuesAsync(int count)
    {
        using (var setup = await HostAsync()) await setup.StopAsync();
        await PublishAsync(count);
        using var sender = RecoveryHost.Create(broker.ConnectionString, TestDbContextFactory.ConnectionString, _service, new(), receives: false);
        await sender.StartAsync();
        await WaitAsync(async () => await WaitingAsync() == 2 * count, "every message is in its queue");
        await sender.StopAsync();
    }

    private async Task ProduceAsync(CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            await PublishAsync(2);
            await Task.Delay(20, CancellationToken.None);
        }
    }

    private async Task<IHost> HostAsync(RecoveryHost.Behaviour? behaviour = null, string? database = null, string? brokerUri = null, bool faults = false)
    {
        var host = RecoveryHost.Create(brokerUri ?? broker.ConnectionString, database ?? TestDbContextFactory.ConnectionString, _service, behaviour ?? new(), faults: faults);
        await host.StartAsync();
        return host;
    }

    private async Task<Child> ChildAsync(string uri, string database, string held, bool faults = false)
    {
        var child = new Child([RecoveryHost.Mode, uri, database, _service, held, .. faults ? [RecoveryHost.Faults] : Array.Empty<string>()]);
        try { await child.ExpectAsync(RecoveryHost.Ready); }
        catch { child.Dispose(); throw; }
        return child;
    }

    private PausableTcpProxy ToDatabase()
    {
        var database = new NpgsqlConnectionStringBuilder(TestDbContextFactory.ConnectionString);
        return PausableTcpProxy.Start(database.Host!, database.Port);
    }

    private string Through(PausableTcpProxy proxy) => new NpgsqlConnectionStringBuilder(TestDbContextFactory.ConnectionString) { Host = "127.0.0.1", Port = proxy.Port }.ConnectionString;

    private async Task ControlAsync(string command)
    {
        var result = await broker.ExecAsync("rabbitmqctl", command);
        Assert.True(result.ExitCode == 0, result.Stderr);
    }

    /// <summary>The messages that wait in all queues of the handlers, without those that a host holds.</summary>
    private async Task<long> WaitingAsync()
    {
        var waiting = 0L;
        foreach (var queue in Queues) waiting += await CountAsync($"{_service}.{queue}");
        return waiting;
    }

    private async Task<long> OpenRowsAsync() => await ScalarAsync($"SELECT count(*) FROM {TestLayout.Tables.State} WHERE processed_on_utc IS NULL");

    private async Task<long> CountAsync(string queue)
    {
        await using var connection = await broker.ConnectAmqp091Async();
        await using var channel = await connection.CreateChannelAsync();
        return (await channel.QueueDeclarePassiveAsync(queue)).MessageCount;
    }

    private Task<long> EffectsAsync() => ScalarAsync("SELECT count(*) FROM recovery_effects");

    private async Task<long> ScalarAsync(string sql, Guid[]? ids = null)
    {
        await using var command = _database.CreateCommand(sql);
        if (ids is not null) command.Parameters.Add(new NpgsqlParameter<Guid[]> { TypedValue = ids });
        return (long)(await command.ExecuteScalarAsync())!;
    }

    private async Task ExecuteAsync(string sql)
    {
        await using var command = _database.CreateCommand(sql);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task WaitAsync(Func<Task<bool>> condition, string what, int seconds = 30)
    {
        var deadline = Stopwatch.StartNew();
        while (!await condition())
        {
            Assert.True(deadline.Elapsed < TimeSpan.FromSeconds(seconds), "Not in time: " + what);
            await Task.Delay(50);
        }
    }

    /// <summary>This test assembly as a process of its own.</summary>
    private sealed class Child : IDisposable
    {
        private readonly Process _process;
        private readonly Task<string> _errors;

        public Child(params string[] arguments)
        {
            var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
            {
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            };
            foreach (var argument in (string[])["exec", typeof(RecoveryHost).Assembly.Location, .. arguments]) start.ArgumentList.Add(argument);
            _process = Process.Start(start)!;
            _errors = _process.StandardError.ReadToEndAsync();
        }

        public async Task ExpectAsync(string line)
        {
            var read = await _process.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(60));
            Assert.True(read == line, $"The process said '{read}' and not '{line}'. {(read is null ? await _errors : "")}");
        }

        /// <summary>A read of the output that must not end in time. The process must outlive it.</summary>
        public async Task ExpectSilenceAsync(TimeSpan howLong)
        {
            string? read;
            try { read = await _process.StandardOutput.ReadLineAsync().WaitAsync(new CancellationTokenSource(howLong).Token); }
            catch (OperationCanceledException) { return; }
            Assert.Fail(read is null ? $"The process ended. {await _errors}" : $"The process said '{read}' and nothing was expected.");
        }

        public async Task KillAsync()
        {
            Assert.False(_process.HasExited, "The process ended by itself.");
            _process.Kill();
            await _process.WaitForExitAsync();
            Assert.NotEqual(0, _process.ExitCode);
        }

        public void Dispose()
        {
            try { _process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { /* It has ended. */ }
            _process.Dispose();
        }
    }
}
