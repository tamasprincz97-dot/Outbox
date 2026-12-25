// E2: row lock while the broker stalls.
// Run: dotnet run -c Release --project benchmarks/Experiments/e2-broker-stall [-- --reps 3 --stalls 10,60 --cbs 1,4 --rate 200 --pool 10 --skip-fsync]
//   --completion mark|delete|inline: AddOutboxCompletion(MarkProcessed | DeleteMessage | DeleteInline); default mark, as every run before 2026-12-02.
//   --payload N: each event serializes to exactly N bytes of random text, as MakeText in Outbox.EndToEnd makes it (at least 128).
//     Without it the text is 512 copies of one letter, too small for PostgreSQL to compress; a larger payload of one letter would compress to almost nothing.
//   --batch-size N: OutboxOptions.BatchSize, 1 to 1000, default 100. --publish-parallelism N: OutboxOptions.PublishParallelism and the
//     publisher's channel count, default 4.
// recovery_s ends when the outbox backlog is back to its level before the pause (100 rows or the highest earlier backlog). That is not the end of recovery: the backlog may only have moved to RabbitMQ
// and the consumer. recovery.csv adds consumer_done_s, the time from the unpause until the consumer had committed the last
// message that the producers committed before it. Both recovery figures stop observing at the scheduled end of the measured
// window. The unpause timestamp is when the harness observes a successful docker unpause exit on the run clock.
// The 300 s extension (about 66 min): -- --reps 5 --stalls 300 --post 45 --output benchmarks/Experiments/e2-broker-stall/results/stall300
// Needs Docker and the PostgreSQL 17 at OUTBOX_COMPARISON_CONNECTION (default: the Outbox.Tuning server on 127.0.0.1:55432); it truncates the outbox tables.
// Writes results/results.md, runs.csv, timeseries.csv, recovery.csv, environment.json, pg_test_fsync.txt and raw/run-NN.json.
// The parent process prepares the database, starts a private RabbitMQ container, then runs every (ConcurrentBatches, stall) arm
// as a fresh child process (this same executable with --child), interleaved per repetition, and aggregates the results.
using CommunityToolkit.Diagnostics;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using Testcontainers.RabbitMq;
using Experiments.Shared;
using Princz.Outbox;
using Princz.Outbox.Persistence.EFCore;
using Princz.Outbox.Persistence.Npgsql;
using Princz.Outbox.Transport.RabbitMq;

namespace E2BrokerStall;

public sealed class Event : IOutboxEvent
{
    public Guid OutboxMessageId { get; set; }
    public string Text { get; set; } = "";
}

internal sealed record Settings(int Reps, int[] Stalls, int[] Cbs, int Rate, int Pool, int Accounts, int Warmup, int Pre,
    int BaselineWindow, int Seed, string Output, string Connection, bool SkipFsync, int StallPost, OutboxCompletion Completion,
    int Payload, int BatchSize, int PublishParallelism)
{
    /// <summary>--completion mark|delete|inline (default mark: MarkProcessed, as every run before 2026-12-02).</summary>
    internal static OutboxCompletion ParseCompletion(string value) => value switch
    {
        "mark" => OutboxCompletion.MarkProcessed,
        "delete" => OutboxCompletion.DeleteMessage,
        "inline" => OutboxCompletion.DeleteInline,
        _ => throw new ArgumentException("--completion takes mark, delete or inline, not " + value),
    };

    // The stall window, or the matching no-pause window of a baseline run (it mirrors the shortest stall's timeline).
    public int Window(int stall) => stall == 0 ? BaselineWindow : stall;
    // Long enough for the worker's outage backoff (1, 2, 4, then 5 s) to retry and the backlog to drain: 13 s after 10 s, 30 s after 60 s.
    // --post overrides it for stall arms (the 300 s run uses 45 s to fit its time cap).
    public int Post(int stall) => stall > 0 && StallPost > 0 ? StallPost : 10 + Window(stall) / 3;
    public int Measured(int stall) => Pre + Window(stall) + Post(stall);
}

internal sealed class Series
{
    private readonly Lock _lock = new();
    private readonly List<(double T, double V)> _values = new(4096);
    public void Add(double t, double v) { lock (_lock) _values.Add((t, v)); }
    public (double T, double V)[] Snapshot() { lock (_lock) return _values.ToArray(); }
}

internal sealed record DbSample(double T, long XminAge, long XidAge, int IdleInTx, double IdleInTxMaxSeconds, int LockWaiters,
    long DeadOutbox, long DeadInbox, long DeadAccounts, long Pending);

internal sealed record RunSummary(int Run, int Rep, int Cb, int Stall, string Arm, Dictionary<string, double> Metrics, string? Error);

internal static class Program
{
    private const int TypeId = 9202;
    private const string TypeName = "E2BrokerStall.Event";
    private const int PublishTimeoutSeconds = 30; // the library default PublishBatchTimeout, which this harness keeps
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true, NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.AllowNamedFloatingPointLiterals };
    private static string Here([CallerFilePath] string path = "") => Path.GetDirectoryName(path)!;
    private static string Arm(int cb, int stall) => stall == 0 ? $"cb{cb}-baseline" : $"cb{cb}-stall{stall}";

    public static async Task<int> Main(string[] args)
    {
        if (args.Contains("--help"))
        {
            Console.WriteLine("""
                E2: dotnet run -c Release --project benchmarks/Experiments/e2-broker-stall -- [--reps 3] [--stalls 10,60] [--cbs 1,4] [--rate 200]
                    [--pool 10] [--post seconds] [--completion mark|delete|inline] [--payload bytes] [--batch-size 100]
                    [--publish-parallelism 4] [--output dir] [--skip-fsync]
                Pauses a private RabbitMQ container and writes runs.csv, recovery.csv and results.md to --output (default: results
                beside the source, whose earlier contents it deletes). --batch-size takes 1 to 1000. recovery_s ends when the outbox
                backlog is back to its level before the pause (100 rows or the highest earlier backlog). That is not the end of
                recovery; recovery.csv adds consumer_done_s, when the consumer had committed the last message from before the unpause.
                """);
            return 0;
        }
        string Arg(string name, string fallback) => Array.IndexOf(args, name) is var i && i >= 0 ? args[i + 1] : fallback;
        int[] Ints(string name, string fallback) => Arg(name, fallback).Split(',', StringSplitOptions.RemoveEmptyEntries).Select(int.Parse).ToArray();
        var settings = new Settings(
            Reps: int.Parse(Arg("--reps", "3")), Stalls: Ints("--stalls", "10,60"), Cbs: Ints("--cbs", "1,4"),
            Rate: int.Parse(Arg("--rate", "200")), Pool: int.Parse(Arg("--pool", "10")), Accounts: int.Parse(Arg("--accounts", "200")),
            Warmup: int.Parse(Arg("--warmup", "3")), Pre: int.Parse(Arg("--pre", "7")), BaselineWindow: int.Parse(Arg("--window", "10")),
            Seed: int.Parse(Arg("--seed", "42")), Output: Path.GetFullPath(Arg("--output", Path.Combine(Here(), "results"))),
            Connection: Environment.GetEnvironmentVariable("OUTBOX_COMPARISON_CONNECTION") ??
                "Host=127.0.0.1;Port=55432;Database=outbox_compare;Username=postgres;Password=outbox_compare",
            SkipFsync: args.Contains("--skip-fsync"), StallPost: int.Parse(Arg("--post", "0")),
            Completion: Settings.ParseCompletion(Arg("--completion", "mark")),
            Payload: int.Parse(Arg("--payload", "0")), BatchSize: int.Parse(Arg("--batch-size", "100")),
            PublishParallelism: int.Parse(Arg("--publish-parallelism", "4")));
        if (settings.Payload is not 0 and < 128 || settings.BatchSize is < 1 or > OutboxOptions.MaxBatchSize || settings.PublishParallelism < 1)
            throw new ArgumentException("--payload takes at least 128 bytes; --batch-size 1 to 1000; --publish-parallelism at least 1.");
        if (args.Contains("--child"))
        {
            var summary = await Child(settings, int.Parse(Arg("--run", "0")), int.Parse(Arg("--rep", "0")), int.Parse(Arg("--cb", "1")),
                int.Parse(Arg("--stall", "0")), Arg("--amqp", ""), Arg("--container", ""));
            await File.WriteAllTextAsync(Path.Combine(settings.Output, "raw", $"run-{summary.Run:D2}.json"), JsonSerializer.Serialize(summary, Json));
            return summary.Error is null ? 0 : 1;
        }
        await Parent(settings, args);
        return 0;
    }

    // ---------------------------------------------------------------- parent

    private static async Task Parent(Settings s, string[] args)
    {
        Directory.CreateDirectory(s.Output);
        foreach (var stale in new[] { "results.md", "runs.csv", "timeseries.csv", "recovery.csv", "environment.json", "pg_test_fsync.txt", "statements.csv", "relations.csv", "monitor.csv" })
            File.Delete(Path.Combine(s.Output, stale));
        if (Directory.Exists(Path.Combine(s.Output, "raw"))) Directory.Delete(Path.Combine(s.Output, "raw"), recursive: true);
        Directory.CreateDirectory(Path.Combine(s.Output, "raw"));
        await File.WriteAllTextAsync(Path.Combine(s.Output, "timeseries.csv"),
            "run,rep,arm,cb,stall_s,t_s,phase,xmin_age,xid_age,idle_in_tx,idle_in_tx_max_s,lock_waiters,dead_outbox,dead_inbox,dead_accounts,pending," +
            "produced,commit_p99_ms,commit_max_ms,pool_wait_max_ms,biz_read_p99_ms,claim_read_p99_ms,tx_hold_max_ms,received\n");
        // recovery_s (outbox backlog back to its level before the pause) beside consumer_done_s (the consumer committed the last message committed before the unpause).
        await File.WriteAllTextAsync(Path.Combine(s.Output, "recovery.csv"),
            "run,rep,arm,cb,stall_s,recovery_s,consumer_done_s,committed_before_unpause,not_received\n");

        await using (var admin = Source(s.Connection, "e2-setup", 1)) await PrepareDatabase(admin);

        var rabbit = new RabbitMqBuilder("rabbitmq:4-alpine").Build();
        await rabbit.StartAsync();
        try
        {
            var environment = await CaptureEnvironment(s, rabbit.Id);
            await File.WriteAllTextAsync(Path.Combine(s.Output, "environment.json"), JsonSerializer.Serialize(environment, Json));

            var arms = s.Cbs.SelectMany(cb => new[] { 0 }.Concat(s.Stalls).Select(stall => (Cb: cb, Stall: stall))).ToArray();
            var plannedSeconds = s.Reps * arms.Sum(a => s.Warmup + s.Measured(a.Stall));
            Console.WriteLine($"E2: {arms.Length} arms x {s.Reps} reps, about {plannedSeconds / 60.0:N1} min of load plus process startup.");
            var summaries = new List<RunSummary>();
            var run = 0;
            for (var rep = 0; rep < s.Reps; rep++)
            {
                var order = new Random(s.Seed + rep);
                foreach (var (cb, stall) in arms.OrderBy(_ => order.Next()))
                {
                    run++;
                    Console.WriteLine($"[{DateTime.Now:HH:mm:ss}] run {run}: rep {rep} {Arm(cb, stall)}");
                    summaries.Add(await RunChild(s, args, run, rep, cb, stall, rabbit.GetConnectionString(), rabbit.Id));
                    try { await Exec("docker", "unpause", rabbit.Id); } catch (InvalidOperationException) { } // normally already running
                }
            }
            await WriteReport(s, environment, summaries);
        }
        finally { await rabbit.DisposeAsync(); }
    }

    private static async Task<RunSummary> RunChild(Settings s, string[] args, int run, int rep, int cb, int stall, string amqp, string container)
    {
        var exe = Environment.ProcessPath!;
        var psi = new ProcessStartInfo(exe) { UseShellExecute = false };
        if (Path.GetFileNameWithoutExtension(exe).Equals("dotnet", StringComparison.OrdinalIgnoreCase)) psi.ArgumentList.Add(typeof(Program).Assembly.Location);
        // Child-specific values first: Arg() takes the first occurrence.
        foreach (var a in new[] { "--child", "--run", $"{run}", "--rep", $"{rep}", "--cb", $"{cb}", "--stall", $"{stall}", "--amqp", amqp, "--container", container,
                     "--output", s.Output })
            psi.ArgumentList.Add(a);
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var child = Process.Start(psi)!;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(s.Warmup + s.Measured(stall) + 180));
        try { await child.WaitForExitAsync(deadline.Token); }
        catch (OperationCanceledException) { child.Kill(entireProcessTree: true); }
        var file = Path.Combine(s.Output, "raw", $"run-{run:D2}.json");
        return File.Exists(file)
            ? JsonSerializer.Deserialize<RunSummary>(await File.ReadAllTextAsync(file), Json)!
            : new RunSummary(run, rep, cb, stall, Arm(cb, stall), new(), $"child exited {(child.HasExited ? child.ExitCode : -1)} without a summary");
    }

    private static async Task PrepareDatabase(NpgsqlDataSource admin)
    {
        var sync = await Scalar(admin, "SHOW synchronous_commit");
        var fsync = await Scalar(admin, "SHOW fsync");
        if (sync != "on" || fsync != "on") ThrowHelper.ThrowInvalidOperationException($"Needs synchronous_commit=on and fsync=on for durable producer commits (got {sync}/{fsync}).");
        // The library's own migrations, as Outbox.Tuning does.
        await using (var context = new OutboxDbContext(new DbContextOptionsBuilder<OutboxDbContext>().UseNpgsql(admin).Options))
            await context.Database.MigrateAsync();
        await Sql(admin, $"INSERT INTO outbox.outbox_message_types(id, assembly_qualified_type_name) VALUES ({TypeId}, '{TypeName}') ON CONFLICT DO NOTHING");
    }

    private static async Task<Dictionary<string, object?>> CaptureEnvironment(Settings s, string rabbitId)
    {
        async Task<string> Try(Func<Task<string>> f) { try { return await f(); } catch (Exception ex) { return "unavailable: " + ex.Message; } }
        var pgContainer = Environment.GetEnvironmentVariable("E2_PG_CONTAINER") ?? "outbox-comparisons-pg";
        string? cpu = OperatingSystem.IsWindows()
            ? Microsoft.Win32.Registry.GetValue(@"HKEY_LOCAL_MACHINE\HARDWARE\DESCRIPTION\System\CentralProcessor\0", "ProcessorNameString", null) as string
            : File.Exists("/proc/cpuinfo") ? File.ReadLines("/proc/cpuinfo").FirstOrDefault(l => l.StartsWith("model name"))?.Split(':')[1].Trim() : null;
        var env = new Dictionary<string, object?>
        {
            ["utc"] = DateTimeOffset.UtcNow, ["cpu"] = cpu?.Trim(), ["logicalCores"] = Environment.ProcessorCount,
            ["os"] = System.Runtime.InteropServices.RuntimeInformation.OSDescription, ["runtime"] = Environment.Version.ToString(),
            ["npgsql"] = typeof(NpgsqlConnection).Assembly.GetName().Version?.ToString(),
            ["rabbitMqClient"] = typeof(ConnectionFactory).Assembly.GetName().Version?.ToString(),
            ["gitHead"] = await Try(() => Exec("git", "-C", Here(), "rev-parse", "HEAD")),
            ["gitDirtyFiles"] = await Try(async () => (await Exec("git", "-C", Here(), "status", "--porcelain")).Split('\n', StringSplitOptions.RemoveEmptyEntries).Length.ToString(CultureInfo.InvariantCulture)),
            ["docker"] = await Try(() => Exec("docker", "info", "--format", "{{.NCPU}} CPUs, {{.MemTotal}} bytes, {{.OperatingSystem}}, server {{.ServerVersion}}")),
            ["postgresContainer"] = await Try(() => Exec("docker", "inspect", "--format", "{{.Name}} {{.Config.Image}} NanoCpus={{.HostConfig.NanoCpus}} Memory={{.HostConfig.Memory}} ShmSize={{.HostConfig.ShmSize}}", pgContainer)),
            ["rabbitContainer"] = await Try(() => Exec("docker", "inspect", "--format", "{{.Name}} {{.Config.Image}} NanoCpus={{.HostConfig.NanoCpus}} Memory={{.HostConfig.Memory}}", rabbitId)),
            ["rabbitClient"] = "ConnectionFactory defaults: RequestedHeartbeat 60 s, AutomaticRecoveryEnabled true, NetworkRecoveryInterval 5 s",
            ["settings"] = s with { Connection = new NpgsqlConnectionStringBuilder(s.Connection) { Password = null }.ConnectionString },
            ["outboxOptions"] = $"BatchSize {s.BatchSize}, PublishParallelism {s.PublishParallelism}, PublishBatchTimeout 30 s, BatchReadTimeout 30 s, poll 5 s, completion {s.Completion}, other defaults; dispatch shares the producer data source (library default registration)",
        };
        await using (var admin = Source(s.Connection, "e2-setup", 1))
        {
            env["postgresVersion"] = await Scalar(admin, "SELECT version()");
            env["postgresSettings"] = await Scalar(admin, """
                SELECT json_object_agg(name, setting || coalesce(unit, '')) FROM pg_settings WHERE name IN
                ('synchronous_commit','fsync','full_page_writes','wal_level','shared_buffers','max_connections','autovacuum','autovacuum_naptime',
                 'autovacuum_vacuum_scale_factor','autovacuum_vacuum_threshold','idle_in_transaction_session_timeout','default_transaction_isolation',
                 'old_snapshot_threshold','hot_standby_feedback')
                """);
        }
        if (!s.SkipFsync)
        {
            var fsync = await Try(() => Exec("docker", "exec", pgContainer, "pg_test_fsync", "-s", "1", "-f", "/tmp/e2_pg_test_fsync"));
            await File.WriteAllTextAsync(Path.Combine(s.Output, "pg_test_fsync.txt"), fsync);
            env["pgTestFsync"] = "pg_test_fsync.txt (2 s per test, inside the PostgreSQL container)";
        }
        return env;
    }

    // ---------------------------------------------------------------- child

    private static async Task<RunSummary> Child(Settings s, int run, int rep, int cb, int stall, string amqp, string container)
    {
        var arm = Arm(cb, stall);
        var window = s.Window(stall);
        var measured = s.Measured(stall);
        var clock = new Stopwatch();
        double T() => clock.Elapsed.TotalSeconds - s.Warmup; // seconds since the measured window opened; warm-up is negative
        var commit = new Series(); var service = new Series(); var poolWait = new Series(); var bizRead = new Series();
        var claimRead = new Series(); var txHold = new Series(); var received = new Series();
        var counters = new ConcurrentDictionary<string, long>();
        var samples = new List<DbSample>();
        long failed = 0, shed = 0, duplicates = 0, consumerErrors = 0, samplerErrors = 0;
        int inflight = 0;
        string? lastError = null;
        double pausedAt = double.NaN, unpausedAt = double.NaN;

        MessageTypeHelper.Add(TypeId, typeof(Event));
        await using var observer = Source(s.Connection, "e2-observer", 1);
        await using var vacuumer = Source(s.Connection, "e2-vacuum", 1);
        await using var producerSource = Source(s.Connection, "e2-producer", s.Pool);
        await using var readerSource = Source(s.Connection, "e2-reader", 2);
        await using var inboxSource = Source(s.Connection, "e2-consumer", 4);

        // Same data and empty statistics for every run.
        await Sql(observer, "TRUNCATE outbox.outbox_messages, outbox.inbox_messages");
        await Sql(observer, "CREATE SCHEMA IF NOT EXISTS e2");
        await Sql(observer, "DROP TABLE IF EXISTS e2.accounts");
        await Sql(observer, "CREATE TABLE e2.accounts (id int PRIMARY KEY, balance bigint NOT NULL, updated_at timestamptz NOT NULL)");
        await Sql(observer, $"INSERT INTO e2.accounts SELECT g, 0, now() FROM generate_series(1, {s.Accounts}) g");
        foreach (var table in new[] { "outbox.outbox_messages", "outbox.inbox_messages", "e2.accounts" })
        {
            await Sql(observer, $"VACUUM ANALYZE {table}");
            await Sql(observer, $"SELECT pg_stat_reset_single_table_counters('{table}'::regclass)");
        }

        using var meters = new MeterListener();
        meters.InstrumentPublished = (instrument, listener) =>
        {
            if (instrument.Meter.Name == "Princz.Outbox" && instrument.Name is "outbox.read_duration" or "outbox.transaction_duration"
                    or "outbox.messages_retried" or "outbox.publisher_outages" or "outbox.messages_published")
                listener.EnableMeasurementEvents(instrument);
        };
        meters.SetMeasurementEventCallback<double>((instrument, value, _, _) =>
            (instrument.Name == "outbox.read_duration" ? claimRead : txHold).Add(T(), value));
        meters.SetMeasurementEventCallback<long>((instrument, value, _, _) => counters.AddOrUpdate(instrument.Name, value, (_, old) => old + value));
        meters.Start();

        // Broker side: a consumer on its own connection writes the inbox row (the library's inbox insert) and acks.
        var factory = new ConnectionFactory { Uri = new Uri(amqp) };
        await using var consumerConnection = await factory.CreateConnectionAsync("e2-consumer");
        await using var consumerChannel = await consumerConnection.CreateChannelAsync();
        var queue = $"e2-{Guid.NewGuid():N}";
        await consumerChannel.QueueDeclareAsync(queue, durable: true, exclusive: false, autoDelete: false);
        await consumerChannel.BasicQosAsync(0, 200, false);
        var seen = new HashSet<string>();
        var consumerCommitted = new ConcurrentDictionary<Guid, double>(); // first inbox commit per message, run clock
        var producerCommitted = new ConcurrentBag<(Guid Id, double Done)>();
        var consumer = new AsyncEventingBasicConsumer(consumerChannel);
        consumer.ReceivedAsync += async (_, delivery) =>
        {
            try
            {
                var id = delivery.BasicProperties.MessageId ?? "";
                bool duplicate;
                lock (seen) duplicate = !seen.Add(id);
                if (duplicate) Interlocked.Increment(ref duplicates);
                await using (var insert = inboxSource.CreateCommand(
                    "INSERT INTO outbox.inbox_messages (message_id, consumer_id) VALUES ($1::uuid, 1) ON CONFLICT (message_id, consumer_id) DO NOTHING"))
                {
                    insert.Parameters.Add(new NpgsqlParameter<string> { TypedValue = id });
                    await insert.ExecuteNonQueryAsync();
                }
                if (Guid.TryParse(id, out var guid)) consumerCommitted.TryAdd(guid, T());
                received.Add(T(), 1);
                await consumerChannel.BasicAckAsync(delivery.DeliveryTag, false);
            }
            catch (Exception) { Interlocked.Increment(ref consumerErrors); }
        };
        await consumerChannel.BasicConsumeAsync(queue, autoAck: false, consumer);

        await using var publisherConnection = await factory.CreateConnectionAsync("e2-publisher");
        await using var publisher = await RabbitMqOutboxPublisher.CreateAsync(publisherConnection,
            new RabbitMqOutboxPublisherOptions { RoutingKey = queue, ChannelCount = s.PublishParallelism, ContentType = "application/json" });

        // The real worker: OutboxBackgroundService over OutboxPipeline, with the library's default Npgsql registration.
        var services = new ServiceCollection();
        services.AddLogging(b => b.SetMinimumLevel(LogLevel.Warning));
        var serializer = new SystemTextJsonOutboxSerializer(new JsonSerializerOptions(JsonSerializerDefaults.Web));
        services.AddSingleton<IOutboxSerializer>(serializer);
        services.AddSingleton<IOutboxPublisher>(publisher);
        services.AddNpgsqlOutboxServices(producerSource);
        services.AddOutboxCompletion(s.Completion); // --completion; MarkProcessed by default, as every run before 2026-12-02.
        services.AddOutboxProcessorBackgroundService();
        services.Configure<OutboxOptions>(o =>
        {
            o.BatchSize = s.BatchSize; o.PublishParallelism = s.PublishParallelism; o.ConcurrentBatches = cb;
        });
        await using var provider = services.BuildServiceProvider();
        var units = provider.GetRequiredService<IOutboxUnitOfWorkProvider>();
        var hosted = provider.GetServices<IHostedService>().ToArray();

        var payload = s.Payload == 0 ? new string('x', 512) : MakeText(serializer, s.Payload);
        async Task ProduceOne(double scheduled)
        {
            var start = T();
            try
            {
                await using var unit = (INpgsqlOutboxUnitOfWork)await units.CreateUnitOfWorkAsync();
                poolWait.Add(start, (T() - start) * 1000); // Npgsql defers BEGIN, so this is the pool checkout
                await using (var update = new NpgsqlCommand("UPDATE e2.accounts SET balance = balance + 1, updated_at = clock_timestamp() WHERE id = $1",
                                 unit.Connection, unit.Transaction))
                {
                    update.Parameters.Add(new NpgsqlParameter<int> { TypedValue = Random.Shared.Next(1, s.Accounts + 1) });
                    await update.ExecuteNonQueryAsync();
                }
                var id = Guid.CreateVersion7();
                unit.AddOutboxMessage(new Event { OutboxMessageId = id, Text = payload });
                await unit.CommitAsync();
                var done = T();
                if (stall > 0) producerCommitted.Add((id, done));
                commit.Add(scheduled, (done - scheduled) * 1000); // from the intended start: no coordinated omission
                service.Add(start, (done - start) * 1000);
            }
            catch (Exception ex) { Interlocked.Increment(ref failed); lastError = ex.Message; }
            finally { Interlocked.Decrement(ref inflight); }
        }

        using var stopLoad = new CancellationTokenSource();
        using var stopObservers = new CancellationTokenSource();

        async Task ProducerLoop()
        {
            // ponytail: Task.Delay(1) ticks at ~15.6 ms on Windows, so starts come in small bursts; commit latency counts from the intended time.
            long issued = 0;
            while (!stopLoad.IsCancellationRequested)
            {
                var due = (long)((T() + s.Warmup) * s.Rate);
                for (; issued < due; issued++)
                {
                    if (Volatile.Read(ref inflight) >= 256) { shed++; continue; }
                    Interlocked.Increment(ref inflight);
                    _ = ProduceOne((double)issued / s.Rate - s.Warmup);
                }
                await Task.Delay(1);
            }
        }

        async Task ReadProbe()
        {
            while (!stopLoad.IsCancellationRequested)
            {
                var start = T();
                await using (var read = readerSource.CreateCommand("SELECT balance FROM e2.accounts WHERE id = $1"))
                {
                    read.Parameters.Add(new NpgsqlParameter<int> { TypedValue = Random.Shared.Next(1, s.Accounts + 1) });
                    await read.ExecuteScalarAsync();
                }
                bizRead.Add(start, (T() - start) * 1000);
                await Task.Delay(20);
            }
        }

        async Task Sampler()
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
            while (await timer.WaitForNextTickAsync(stopObservers.Token))
            {
                try
                {
                    var t = T();
                    await using var command = observer.CreateCommand("""
                        SELECT
                          coalesce((SELECT max(age(backend_xmin)) FROM pg_stat_activity WHERE datname = current_database() AND application_name NOT IN ('e2-observer','e2-vacuum')), 0)::bigint,
                          coalesce((SELECT max(age(backend_xid)) FROM pg_stat_activity WHERE datname = current_database() AND application_name NOT IN ('e2-observer','e2-vacuum')), 0)::bigint,
                          (SELECT count(*) FROM pg_stat_activity WHERE application_name LIKE 'e2-%' AND state LIKE 'idle in transaction%')::int,
                          coalesce((SELECT max(extract(epoch FROM clock_timestamp() - xact_start)) FROM pg_stat_activity WHERE application_name LIKE 'e2-%' AND state LIKE 'idle in transaction%'), 0)::float8,
                          (SELECT count(*) FROM pg_stat_activity WHERE application_name LIKE 'e2-%' AND wait_event_type = 'Lock')::int,
                          coalesce((SELECT n_dead_tup FROM pg_stat_user_tables WHERE relid = 'outbox.outbox_messages'::regclass), 0),
                          coalesce((SELECT n_dead_tup FROM pg_stat_user_tables WHERE relid = 'outbox.inbox_messages'::regclass), 0),
                          coalesce((SELECT n_dead_tup FROM pg_stat_user_tables WHERE relid = 'e2.accounts'::regclass), 0),
                          (SELECT count(*) FROM outbox.outbox_messages WHERE processed_on_utc IS NULL)
                        """);
                    await using var reader = await command.ExecuteReaderAsync();
                    await reader.ReadAsync();
                    samples.Add(new DbSample(t, reader.GetInt64(0), reader.GetInt64(1), reader.GetInt32(2), reader.GetDouble(3), reader.GetInt32(4),
                        reader.GetInt64(5), reader.GetInt64(6), reader.GetInt64(7), reader.GetInt64(8)));
                }
                catch (Exception ex) when (ex is not OperationCanceledException) { samplerErrors++; }
            }
        }

        // Stands in for autovacuum (default naptime 60 s is longer than a run): n_dead_tup after VACUUM is what it could not remove.
        async Task Vacuumer()
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
            while (await timer.WaitForNextTickAsync(stopObservers.Token))
            {
                try
                {
                    await Sql(vacuumer, "DELETE FROM outbox.inbox_messages WHERE processed_on_utc < now() - interval '5 seconds'");
                    foreach (var table in new[] { "outbox.outbox_messages", "outbox.inbox_messages", "e2.accounts" }) await Sql(vacuumer, $"VACUUM {table}");
                }
                catch (Exception ex) when (ex is not OperationCanceledException) { samplerErrors++; }
            }
        }

        async Task Stall()
        {
            await Task.Delay(TimeSpan.FromSeconds(Math.Max(0, s.Pre - T())));
            if (stall == 0) return;
            await Exec("docker", "pause", container);
            pausedAt = T();
            try { await Task.Delay(TimeSpan.FromSeconds(Math.Max(0, s.Pre + stall - T()))); }
            finally
            {
                await Exec("docker", "unpause", container);
                unpausedAt = T(); // client-observed command completion on the same clock as producer and consumer commits
            }
        }

        var statements = await PgDiagnostics.ResetStatementsAsync(observer); // includes the warm-up: it shares the run's clock
        string? error = null;
        try
        {
            foreach (var service1 in hosted) await service1.StartAsync(CancellationToken.None);
            clock.Start();
            var load = Task.WhenAll(ProducerLoop(), ReadProbe());
            var observers = Task.WhenAll(Sampler(), Vacuumer());
            var stallTask = Stall();
            await Task.Delay(TimeSpan.FromSeconds(s.Warmup + measured));
            await stallTask;
            await stopLoad.CancelAsync();
            await load;
            var drainDeadline = Stopwatch.StartNew();
            while (Volatile.Read(ref inflight) > 0 && drainDeadline.Elapsed < TimeSpan.FromSeconds(20)) await Task.Delay(50);
            foreach (var service1 in hosted) await service1.StopAsync(CancellationToken.None);
            await stopObservers.CancelAsync();
            try { await observers; } catch (OperationCanceledException) { }
        }
        catch (Exception ex) { error = ex.ToString(); }
        finally
        {
            if (stall > 0 && double.IsNaN(unpausedAt)) try { await Exec("docker", "unpause", container); } catch (InvalidOperationException) { }
            try { await consumerChannel.QueueDeleteAsync(queue); } catch (Exception) { }
        }

        await PgDiagnostics.DumpStatementsAsync(observer, statements, Path.Combine(s.Output, "statements.csv"), $"{run}");
        await PgDiagnostics.DumpRelationsAsync(observer, Path.Combine(s.Output, "relations.csv"), $"{run}", "outbox");

        // ---- summary
        var pendingEnd = long.Parse((await Scalar(observer, "SELECT count(*) FROM outbox.outbox_messages WHERE processed_on_utc IS NULL"))!, CultureInfo.InvariantCulture);
        double stallStart = s.Pre, stallEnd = s.Pre + window, end = measured;
        var m = new Dictionary<string, double>();
        static double[] In((double T, double V)[] xs, double from, double to) => xs.Where(x => x.T >= from && x.T < to).Select(x => x.V).ToArray();
        var c = commit.Snapshot(); var sv = service.Snapshot(); var pw = poolWait.Snapshot(); var br = bizRead.Snapshot(); var cr = claimRead.Snapshot();
        var th = txHold.Snapshot(); var rc = received.Snapshot();
        foreach (var (phase, from, to) in new[] { ("pre", 0.0, stallStart), ("stall", stallStart, stallEnd), ("post", stallEnd, end) })
        {
            m[$"commit_p50_{phase}_ms"] = Pct(In(c, from, to), .50);
            m[$"commit_p99_{phase}_ms"] = Pct(In(c, from, to), .99);
            m[$"commit_max_{phase}_ms"] = Pct(In(c, from, to), 1);
            m[$"biz_read_p99_{phase}_ms"] = Pct(In(br, from, to), .99);
            m[$"claim_read_p99_{phase}_ms"] = Pct(In(cr, from, to), .99);
            m[$"pool_wait_p99_{phase}_ms"] = Pct(In(pw, from, to), .99);
        }
        m["service_p99_all_ms"] = Pct(In(sv, 0, end), .99);
        m["pool_wait_max_all_ms"] = Pct(In(pw, 0, end), 1);
        m["tx_hold_max_all_ms"] = Pct(In(th, 0, end), 1);
        var measuredSamples = samples.Where(x => x.T >= 0 && x.T < end).ToArray();
        double Max(Func<DbSample, double> f) => measuredSamples.Length == 0 ? double.NaN : measuredSamples.Max(f);
        m["xmin_age_max"] = Max(x => x.XminAge);
        m["xid_age_max"] = Max(x => x.XidAge);
        m["idle_in_tx_max_s"] = Max(x => x.IdleInTxMaxSeconds);
        m["idle_in_tx_sessions_max"] = Max(x => x.IdleInTx);
        m["lock_waiters_max"] = Max(x => x.LockWaiters);
        m["dead_outbox_max"] = Max(x => x.DeadOutbox);
        m["dead_inbox_max"] = Max(x => x.DeadInbox);
        m["dead_accounts_max"] = Max(x => x.DeadAccounts);
        m["dead_accounts_end"] = measuredSamples.Length == 0 ? double.NaN : measuredSamples[^1].DeadAccounts;
        // Bounded means dead tuples stop growing once PublishBatchTimeout ends the first stuck transaction:
        // the last 30 s of the stall against the 30 s after the first timeout. Needs a stall of at least 90 s.
        if (stall >= 3 * PublishTimeoutSeconds)
        {
            double MaxIn(double from, double to, Func<DbSample, double> f) => samples.Where(x => x.T >= from && x.T < to).Select(f).DefaultIfEmpty(double.NaN).Max();
            m["dead_accounts_early"] = MaxIn(stallStart + PublishTimeoutSeconds, stallStart + 2 * PublishTimeoutSeconds, x => x.DeadAccounts);
            m["dead_accounts_late"] = MaxIn(stallEnd - PublishTimeoutSeconds, stallEnd, x => x.DeadAccounts);
            m["dead_outbox_early"] = MaxIn(stallStart + PublishTimeoutSeconds, stallStart + 2 * PublishTimeoutSeconds, x => x.DeadOutbox);
            m["dead_outbox_late"] = MaxIn(stallEnd - PublishTimeoutSeconds, stallEnd, x => x.DeadOutbox);
            m["xmin_age_late"] = MaxIn(stallEnd - PublishTimeoutSeconds, stallEnd, x => x.XminAge);
        }
        m["pending_max"] = Max(x => x.Pending);
        m["pending_end"] = pendingEnd;
        // Seconds from unpause until the backlog is back to the pre-stall level (at least 100 rows, half a second of production).
        var threshold = Math.Max(100, samples.Where(x => x.T >= 0 && x.T < stallStart).Select(x => x.Pending).DefaultIfEmpty(0).Max());
        m["recovery_s"] = stall == 0 || double.IsNaN(unpausedAt) ? double.NaN
            : measuredSamples.Where(x => x.T >= unpausedAt && x.Pending <= threshold).Select(x => x.T - unpausedAt).DefaultIfEmpty(double.NaN).First();
        m["pause_actual_s"] = unpausedAt - pausedAt;
        m["produced"] = In(c, 0, end).Length;
        m["received"] = In(rc, 0, double.MaxValue).Length;
        m["failed"] = failed; m["shed"] = shed; m["duplicates"] = duplicates; m["consumer_errors"] = consumerErrors; m["sampler_errors"] = samplerErrors;
        m["retries"] = counters.GetValueOrDefault("outbox.messages_retried");
        m["outages"] = counters.GetValueOrDefault("outbox.publisher_outages");
        m["published"] = counters.GetValueOrDefault("outbox.messages_published");

        var csv = new StringBuilder();
        foreach (var x in samples.Where(x => x.T >= 0 && x.T < end))
        {
            var phase = x.T < stallStart ? "pre" : x.T < stallEnd ? (stall == 0 ? "window" : "stall") : "post";
            csv.AppendLine(string.Join(',', new object[]
            {
                run, rep, arm, cb, stall, F(x.T), phase, x.XminAge, x.XidAge, x.IdleInTx, F(x.IdleInTxMaxSeconds), x.LockWaiters, x.DeadOutbox,
                x.DeadInbox, x.DeadAccounts, x.Pending, In(c, x.T - 1, x.T).Length, F(Pct(In(c, x.T - 1, x.T), .99)), F(Pct(In(c, x.T - 1, x.T), 1)),
                F(Pct(In(pw, x.T - 1, x.T), 1)), F(Pct(In(br, x.T - 1, x.T), .99)), F(Pct(In(cr, x.T - 1, x.T), .99)), F(Pct(In(th, x.T - 1, x.T), 1)),
                In(rc, x.T - 1, x.T).Length,
            }.Select(v => v is IFormattable f ? f.ToString(null, CultureInfo.InvariantCulture) : v.ToString())));
        }
        await File.AppendAllTextAsync(Path.Combine(s.Output, "timeseries.csv"), csv.ToString());
        // Use the recorded completion times for cohort membership and stop observing recovery at the measured window's end.
        var before = producerCommitted.Where(x => x.Done <= unpausedAt && x.Done < end).ToArray();
        var notReceived = 0;
        var lastConsumerCommit = double.NegativeInfinity;
        foreach (var (id, _) in before)
        {
            if (consumerCommitted.TryGetValue(id, out var done) && done < end)
                lastConsumerCommit = Math.Max(lastConsumerCommit, done);
            else
                notReceived++;
        }
        var consumerDone = notReceived > 0 || before.Length == 0 || unpausedAt >= end
            ? double.NaN : Math.Max(0, lastConsumerCommit - unpausedAt);
        await File.AppendAllTextAsync(Path.Combine(s.Output, "recovery.csv"), string.Join(',', run, rep, arm, cb, stall, F(m["recovery_s"]),
            F(consumerDone), stall == 0 ? "" : $"{before.Length}", stall == 0 ? "" : $"{notReceived}") + "\n");
        if (lastError is not null) Console.WriteLine($"  last producer error: {lastError}");
        Console.WriteLine($"  {arm}: produced {m["produced"]}, xmin age max {m["xmin_age_max"]}, idle-in-tx max {m["idle_in_tx_max_s"]:N1} s, " +
                          $"commit p99 stall {m["commit_p99_stall_ms"]:N1} ms, outbox drained after {m["recovery_s"]:N1} s (not the end of recovery), " +
                          (stall == 0 ? "no pause" : notReceived > 0 ? $"consumer still missing {notReceived} of {before.Length} messages from before the unpause"
                              : double.IsNaN(consumerDone) ? "consumer recovery unavailable" : $"consumer done after {consumerDone:N1} s"));
        return new RunSummary(run, rep, cb, stall, arm, m, error);
    }

    // ---------------------------------------------------------------- report

    private static readonly (string Title, (string Key, string Label)[] Columns)[] Tables =
    {
        ("Vacuum horizon and dead tuples (max over the measured window)", new (string, string)[]
        {
            ("xmin_age_max", "age(backend_xmin)"), ("xid_age_max", "age(backend_xid)"), ("idle_in_tx_max_s", "idle in tx max s"),
            ("dead_outbox_max", "n_dead_tup outbox"), ("dead_inbox_max", "n_dead_tup inbox"), ("dead_accounts_max", "n_dead_tup business"),
            ("dead_accounts_end", "business at end"), ("lock_waiters_max", "lock waiters"),
        }),
        ("Producer and read latency (ms)", new (string, string)[]
        {
            ("commit_p99_pre_ms", "commit p99 pre"), ("commit_p99_stall_ms", "commit p99 stall/window"), ("commit_max_stall_ms", "commit max stall/window"),
            ("commit_p99_post_ms", "commit p99 post"), ("service_p99_all_ms", "service p99"), ("pool_wait_p99_stall_ms", "pool wait p99 stall"),
            ("pool_wait_max_all_ms", "pool wait max"), ("biz_read_p99_stall_ms", "business read p99 stall"), ("biz_read_p99_post_ms", "business read p99 post"),
            ("claim_read_p99_post_ms", "claim read p99 post"), ("tx_hold_max_all_ms", "dispatch tx max"),
        }),
        ("Recovery and correctness", new (string, string)[]
        {
            ("recovery_s", "recovery s"), ("pause_actual_s", "pause s"), ("pending_max", "pending max"), ("pending_end", "pending end"),
            ("produced", "produced"), ("received", "received"), ("failed", "producer failures"), ("shed", "shed"), ("duplicates", "duplicates"),
            ("retries", "retries charged"), ("outages", "outages"),
        }),
    };

    private static async Task WriteReport(Settings s, Dictionary<string, object?> environment, List<RunSummary> runs)
    {
        var keys = runs.SelectMany(r => r.Metrics.Keys).Distinct().ToArray();
        var csv = new StringBuilder("run,rep,arm,cb,stall_s," + string.Join(',', keys) + ",error\n");
        foreach (var r in runs)
            csv.AppendLine($"{r.Run},{r.Rep},{r.Arm},{r.Cb},{r.Stall}," + string.Join(',', keys.Select(k => F(r.Metrics.GetValueOrDefault(k, double.NaN)))) +
                           "," + (r.Error is null ? "" : "\"" + r.Error.Split('\n')[0].Replace("\"", "'") + "\""));
        await File.WriteAllTextAsync(Path.Combine(s.Output, "runs.csv"), csv.ToString());

        var md = new StringBuilder();
        md.AppendLine("# E2: row lock while the broker stalls").AppendLine();
        md.AppendLine($"Generated {DateTimeOffset.UtcNow:yyyy-MM-dd HH:mm} UTC by `dotnet run -c Release --project benchmarks/Experiments/e2-broker-stall`.").AppendLine();
        md.AppendLine("## Environment").AppendLine();
        foreach (var key in new[] { "cpu", "logicalCores", "os", "docker", "postgresContainer", "rabbitContainer", "postgresVersion", "postgresSettings", "gitHead", "gitDirtyFiles", "outboxOptions", "rabbitClient" })
            md.AppendLine($"- {key}: `{environment.GetValueOrDefault(key)}`");
        md.AppendLine();
        md.AppendLine("## Method").AppendLine();
        md.AppendLine($"- Fixed-rate open-loop producers at {s.Rate} tx/s; each transaction updates one of {s.Accounts} rows in `e2.accounts` and inserts one {(s.Payload == 0 ? "512-char" : $"{s.Payload}-byte random-text")} JSON outbox message through the library's Npgsql unit of work, sharing a {s.Pool}-connection pool with dispatch.");
        md.AppendLine($"- The real `OutboxBackgroundService` dispatches through `RabbitMqOutboxPublisher` (confirms, {s.PublishParallelism} channels). A consumer on its own connection inserts each delivery into `outbox.inbox_messages` and acks.");
        md.AppendLine($"- Timeline per run: {s.Warmup} s warm-up (discarded), {s.Pre} s pre, then `docker pause` of a private RabbitMQ container for the stall (baseline: a {s.BaselineWindow} s window with no pause), then 10 s + window/3 recovery.");
        md.AppendLine("- 1 Hz samples of pg_stat_activity and pg_stat_user_tables. Every 5 s the harness deletes inbox rows older than 5 s and VACUUMs the three tables (stand-in for autovacuum, whose default naptime outlasts a run), so n_dead_tup shows what VACUUM could not remove.");
        md.AppendLine($"- {s.Reps} fresh processes per arm, arm order shuffled per repetition (seed {s.Seed}). Cells: median [min-max] over runs; every run is in `runs.csv`, the 1 Hz shape in `timeseries.csv`.");
        md.AppendLine("- Per run (`run` column joins `runs.csv`): `statements.csv` from pg_stat_statements, reset after setup and before warm-up, and `relations.csv` (pgstatindex of the outbox btree indexes, pgstattuple of their TOAST) at run end.");
        md.AppendLine("- Commit latency counts from the intended start (no coordinated omission); Windows timer granularity (~15.6 ms) adds up to that much to it. Service latency counts from the actual start. Pool wait is the unit-of-work checkout (Npgsql defers BEGIN).");
        md.AppendLine();
        var arms = runs.GroupBy(r => (r.Cb, r.Stall)).OrderBy(g => g.Key.Cb).ThenBy(g => g.Key.Stall).ToArray();
        foreach (var (title, columns) in Tables)
        {
            md.AppendLine($"## {title}").AppendLine();
            md.AppendLine("| arm | n | " + string.Join(" | ", columns.Select(col => col.Label)) + " |");
            md.AppendLine("|---|---|" + string.Concat(columns.Select(_ => "---|")));
            foreach (var g in arms)
            {
                var ok = g.Where(r => r.Error is null).ToArray();
                md.AppendLine($"| {Arm(g.Key.Cb, g.Key.Stall)} | {ok.Length}/{g.Count()} | " + string.Join(" | ", columns.Select(col => Cell(ok.Select(r => r.Metrics.GetValueOrDefault(col.Key, double.NaN))))) + " |");
            }
            md.AppendLine();
        }
        WriteBudget(s, md, arms);
        var failedRuns = runs.Where(r => r.Error is not null).ToArray();
        if (failedRuns.Length > 0)
        {
            md.AppendLine("## Failed runs").AppendLine();
            foreach (var r in failedRuns) md.AppendLine($"- run {r.Run} {r.Arm}: {r.Error!.Split('\n')[0]}");
            md.AppendLine();
        }
        md.AppendLine("## Limits").AppendLine();
        md.AppendLine($"- One host runs client, PostgreSQL and RabbitMQ. {s.Reps} runs per arm show spread, not a distribution; read the 1 Hz series for shape.");
        md.AppendLine($"- Stalls in this run: {string.Join(", ", s.Stalls.Select(x => $"{x} s"))}; recovery window after a stall: {(s.StallPost > 0 ? $"{s.StallPost} s" : "10 s + stall/3")}; short pre windows.");
        md.AppendLine($"- The baseline window is {s.BaselineWindow} s, so stall rows compare against a shorter clean run; compare rates and maxima, not totals.");
        md.AppendLine("- The RabbitMQ container is shared across runs (each run uses a fresh queue); the client's 60 s heartbeat can close connections during pauses of 60 s or more.");
        md.AppendLine("- `received` under-counts when the queue is deleted before the consumer catches up; no budget line depends on it.");
        md.AppendLine("- `recovery s` ends when the outbox backlog is back to its level before the pause (100 rows or the highest earlier backlog). The backlog may still be in RabbitMQ or with the consumer. `recovery.csv` has `consumer_done_s`, the time to the last consumer inbox commit for messages whose producer commit completed by the unpause. Both figures use the run clock, with unpause measured when the harness observes successful `docker unpause` completion. Consumer recovery is zero if complete by that instant. Recovery observations at or after the scheduled end of the measured window are excluded.");
        await File.WriteAllTextAsync(Path.Combine(s.Output, "results.md"), md.ToString());
        Console.WriteLine($"Wrote {Path.Combine(s.Output, "results.md")}");
    }

    // Pass/fail per arm. Every run must meet a line for the arm to pass it; the cell shows how many did.
    private static void WriteBudget(Settings s, StringBuilder md, IGrouping<(int Cb, int Stall), RunSummary>[] arms)
    {
        var xminBudget = s.Rate * PublishTimeoutSeconds * 1.25;
        md.AppendLine("## Budget").AppendLine();
        md.AppendLine($"- **Horizon:** age(backend_xmin) max <= {N(xminBudget)} xids: one PublishBatchTimeout ({PublishTimeoutSeconds} s at {s.Rate} xid/s) plus 25%. " +
                      $"With the stopgap's 5 s timeout the same rule gives {N(s.Rate * 5 * 1.25)}.");
        md.AppendLine($"- **Dead tuples bounded:** for stalls of at least {3 * PublishTimeoutSeconds} s, the n_dead_tup max over the last {PublishTimeoutSeconds} s of the stall is at most 1.25x " +
                      $"the max over the {PublishTimeoutSeconds} s after the first timeout, for the business table and the outbox (outbox floor 100).");
        md.AppendLine("- **Producers:** commit p99 in the stall window <= 3x the median window p99 of the baseline with the same ConcurrentBatches.");
        md.AppendLine("- A line passes only when every run meets it; cells show runs passing / runs.").AppendLine();
        md.AppendLine("| arm | xmin age max | horizon | dead business early -> late | dead outbox early -> late | bounded | commit p99 stall (limit) | producers | verdict |");
        md.AppendLine("|---|---|---|---|---|---|---|---|---|");
        foreach (var g in arms)
        {
            var ok = g.Where(r => r.Error is null).ToArray();
            double V(RunSummary r, string key) => r.Metrics.GetValueOrDefault(key, double.NaN);
            string Line(Func<RunSummary, bool?> pass)
            {
                var results = ok.Select(pass).Where(x => x is not null).ToArray();
                if (results.Length == 0) return "n/a";
                var passed = results.Count(x => x == true);
                return $"{(passed == results.Length ? "PASS" : "FAIL")} {passed}/{results.Length}";
            }
            var baseline = arms.FirstOrDefault(a => a.Key == (g.Key.Cb, 0))?.Where(r => r.Error is null).Select(r => V(r, "commit_p99_stall_ms")).Order().ToArray() ?? [];
            var p99Limit = baseline.Length == 0 ? double.NaN : 3 * baseline[baseline.Length / 2];
            var horizon = Line(r => V(r, "xmin_age_max") <= xminBudget);
            var bounded = Line(r => double.IsNaN(V(r, "dead_accounts_early")) ? null
                : V(r, "dead_accounts_late") <= 1.25 * V(r, "dead_accounts_early") && V(r, "dead_outbox_late") <= 1.25 * Math.Max(V(r, "dead_outbox_early"), 100));
            var producers = g.Key.Stall == 0 || double.IsNaN(p99Limit) ? "n/a" : Line(r => V(r, "commit_p99_stall_ms") <= p99Limit);
            var verdict = ok.Length < g.Count() ? "FAIL (failed runs)" : new[] { horizon, bounded, producers }.Any(l => l.StartsWith("FAIL")) ? "FAIL" : "PASS";
            string Pair(string early, string late) => ok.All(r => double.IsNaN(V(r, early))) ? "-"
                : $"{Cell(ok.Select(r => V(r, early)))} -> {Cell(ok.Select(r => V(r, late)))}";
            md.AppendLine($"| {Arm(g.Key.Cb, g.Key.Stall)} | {Cell(ok.Select(r => V(r, "xmin_age_max")))} | {horizon} | {Pair("dead_accounts_early", "dead_accounts_late")} | " +
                          $"{Pair("dead_outbox_early", "dead_outbox_late")} | {bounded} | {Cell(ok.Select(r => V(r, "commit_p99_stall_ms")))} ({(double.IsNaN(p99Limit) ? "-" : N(p99Limit))}) | {producers} | **{verdict}** |");
        }
        md.AppendLine();
    }

    // Median and range of the runs with a value; "k of n" when some runs have none, as a milestone not reached in the window.
    private static string Cell(IEnumerable<double> values)
    {
        var all = values.ToArray();
        var v = all.Where(x => !double.IsNaN(x)).Order().ToArray();
        if (v.Length == 0) return "-";
        var median = v.Length % 2 == 1 ? v[v.Length / 2] : (v[v.Length / 2 - 1] + v[v.Length / 2]) / 2;
        var reached = v.Length < all.Length ? $", {v.Length} of {all.Length}" : "";
        return (v.Length == 1 ? N(median) : $"{N(median)} [{N(v[0])}-{N(v[^1])}]") + reached;
    }

    // ---------------------------------------------------------------- helpers

    // Random text whose event serializes to exactly targetBytes, as MakeText in Outbox.EndToEnd/Program.cs.
    private static string MakeText(IOutboxSerializer serializer, int targetBytes)
    {
        var entropy = new byte[targetBytes];
        new Random(0xBEEF).NextBytes(entropy);
        var text = Convert.ToBase64String(entropy).Replace('+', '-').Replace('/', '_').TrimEnd('=');
        var length = targetBytes;
        for (var attempt = 0; attempt < 4; attempt++)
        {
            var candidate = text[..length];
            var encoded = serializer.Serialize(new Event { OutboxMessageId = Guid.CreateVersion7(), Text = candidate }).Content.Length;
            if (encoded == targetBytes) return candidate;
            length += targetBytes - encoded;
        }
        throw new InvalidOperationException($"Could not create an encoded event of exactly {targetBytes} bytes.");
    }

    private static double Pct(double[] values, double p)
    {
        if (values.Length == 0) return double.NaN;
        Array.Sort(values);
        return values[Math.Clamp((int)Math.Ceiling(p * values.Length) - 1, 0, values.Length - 1)];
    }

    private static string N(double v) => Math.Abs(v) >= 100 ? v.ToString("N0", CultureInfo.InvariantCulture) : v.ToString("0.##", CultureInfo.InvariantCulture);
    private static string F(double v) => double.IsNaN(v) ? "" : v.ToString("0.###", CultureInfo.InvariantCulture);

    private static NpgsqlDataSource Source(string connection, string application, int pool)
    {
        var builder = new NpgsqlDataSourceBuilder(connection);
        builder.ConnectionStringBuilder.ApplicationName = application;
        builder.ConnectionStringBuilder.MaxPoolSize = pool;
        builder.ConnectionStringBuilder.Multiplexing = false;
        return builder.Build();
    }

    private static async Task Sql(NpgsqlDataSource source, string sql)
    {
        await using var command = source.CreateCommand(sql);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<string?> Scalar(NpgsqlDataSource source, string sql)
    {
        await using var command = source.CreateCommand(sql);
        return (await command.ExecuteScalarAsync())?.ToString();
    }

    private static async Task<string> Exec(string file, params string[] args)
    {
        var psi = new ProcessStartInfo(file) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var process = Process.Start(psi)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        if (process.ExitCode != 0) ThrowHelper.ThrowInvalidOperationException($"{file} {string.Join(' ', args)}: {(await stderr).Trim()}");
        return (await stdout).Trim();
    }
}
