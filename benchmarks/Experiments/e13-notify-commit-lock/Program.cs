// E13: what each wake-up path costs the producers at high commit concurrency.
// Arms: off (no wake-up statement), intx (NOTIFY inside every producer transaction, by a statement trigger on the outbox
// table; the library did this until 2026-11-10), notify (the library's AddOutboxListenNotify: the notifier sends NOTIFY
// after the commit, on its own connection, one for all commits since its previous one), wal (no statement; the library's
// WAL watcher streams a publication of the outbox table). intx and notify each have one LISTEN session.
// Closed loop: every producer commits as fast as it can. There is no dispatcher, so only the write path is measured.
// One fresh PostgreSQL container for the whole run, with fsync=on, synchronous_commit=on and wal_level=logical in every arm.
// Rounds rotate the arm order; each run truncates the table and checkpoints first. Writes results/<stamp>/summary.md + raw.csv.
using CommunityToolkit.Diagnostics;
using System.Diagnostics;
using System.Globalization;
using System.Runtime;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using Testcontainers.PostgreSql;
using Princz.Outbox;
using Princz.Outbox.Persistence.EFCore;
using Princz.Outbox.Persistence.Npgsql;

namespace E13.NotifyCommitLock;

public sealed class Event : IOutboxEvent
{
    public Guid OutboxMessageId { get; set; }
    public string Text { get; set; } = string.Empty;
}

internal sealed record Run(int Round, int Order, string Arm, double CommitsPerSecond, double P50Ms, double P99Ms, double MaxMs, long Wakes,
    double WalMb, long Checkpoints, long Autovacuums, string PerSecond);

internal static class Program
{
    private const int TypeId = 9113;
    private const string Channel = "outbox_e13";
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    private static readonly string[] Arms = ["off", "intx", "notify", "wal"];

    public static async Task<int> Main(string[] args)
    {
        string Arg(string name, string fallback) => Array.IndexOf(args, name) is var i && i >= 0 ? args[i + 1] : fallback;
        int IntArg(string name, int fallback) => int.Parse(Arg(name, fallback.ToString(Inv)), Inv);
        var (producers, perTx, payload) = (IntArg("--producers", 100), IntArg("--per-tx", 3), IntArg("--payload", 200));
        var (seconds, warmup, rounds) = (IntArg("--seconds", 15), IntArg("--warmup", 3), IntArg("--rounds", 3));
        var image = Arg("--image", "postgres:17.11-alpine");
        var output = Path.Combine(Arg("--output", Path.Combine(ProjectDirectory(), "results")), DateTime.UtcNow.ToString("yyyyMMdd-HHmmss", Inv));

        // The Testcontainers module turns fsync, synchronous_commit and full_page_writes off; later -c flags win, and SHOW checks it.
        await using var container = new PostgreSqlBuilder(image)
            .WithCommand("-c", "fsync=on", "-c", "synchronous_commit=on", "-c", "full_page_writes=on",
                "-c", "wal_level=logical", "-c", $"max_connections={producers + 50}")
            .Build();
        await container.StartAsync();
        var cs = container.GetConnectionString();
        await using var admin = Source(cs, "e13-admin", 2);
        var environment = new List<(string Key, string Value)>
        {
            ("OS", RuntimeInformation.OSDescription), ("CPU", Environment.GetEnvironmentVariable("PROCESSOR_IDENTIFIER") ?? "unknown"),
            ("Logical cores", Environment.ProcessorCount.ToString(Inv)), (".NET", RuntimeInformation.FrameworkDescription),
            ("Server GC", GCSettings.IsServerGC.ToString()), ("Image", image),
            ("Producers", producers.ToString(Inv)), ("Messages per commit", perTx.ToString(Inv)), ("Payload text", payload + " chars"),
            ("Window", $"{seconds} s after {warmup} s warm-up, {rounds} rounds, arm order rotated"),
        };
        foreach (var name in new[] { "server_version", "fsync", "synchronous_commit", "full_page_writes", "wal_level", "max_connections", "shared_buffers", "commit_delay" })
            environment.Add((name, await Scalar(admin, $"SHOW {name}")));
        if (environment.Any(s => s is ("fsync" or "synchronous_commit", not "on") or ("wal_level", not "logical")))
            ThrowHelper.ThrowInvalidOperationException("E13 needs fsync=on, synchronous_commit=on and wal_level=logical.");

        await using (var context = new OutboxDbContext(new DbContextOptionsBuilder<OutboxDbContext>().UseNpgsql(admin).Options))
            await context.Database.MigrateAsync();
        await Exec(admin, $"INSERT INTO outbox.outbox_message_types(id, assembly_qualified_type_name) VALUES ({TypeId}, 'E13.NotifyCommitLock.Event')");
        MessageTypeHelper.Add(TypeId, typeof(Event));

        if (Arg("--mode", "throughput") == "latency")
        {
            Console.WriteLine(await Latency(cs, IntArg("--samples", 300)));
            return 0;
        }

        var runs = new List<Run>();
        // --sequence a,b,c runs exactly that order once (to check order effects); otherwise rounds with a rotated order.
        var sequence = Arg("--sequence", string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries);
        var plan = sequence.Length > 0
            ? sequence.Select((arm, i) => (Arm: arm, Round: 1, Order: i + 1)).ToArray()
            : Enumerable.Range(0, rounds).SelectMany(round => Enumerable.Range(0, Arms.Length)
                .Select(order => (Arm: Arms[(round + order) % Arms.Length], Round: round + 1, Order: order + 1))).ToArray();
        foreach (var step in plan)
        {
            var run = await RunArm(cs, admin, step.Arm, step.Round, step.Order, producers, perTx, payload, seconds, warmup);
            runs.Add(run);
            Console.WriteLine(string.Create(Inv,
                $"round {run.Round} #{run.Order,2} {run.Arm,-6} {run.CommitsPerSecond,6:F0} commits/s  p50 {run.P50Ms,6:F2}  p99 {run.P99Ms,6:F2} ms  wal {run.WalMb,4:F0} MB  ckpt {run.Checkpoints}  autovac {run.Autovacuums}  k/s [{run.PerSecond}]"));
        }

        Directory.CreateDirectory(output);
        var csv = new StringBuilder("round,order,arm,commits_per_second,p50_ms,p99_ms,max_ms,wakes,wal_mb,checkpoints,autovacuums,thousand_commits_each_second\n");
        foreach (var r in runs)
            csv.Append(Inv, $"{r.Round},{r.Order},{r.Arm},{r.CommitsPerSecond:F1},{r.P50Ms:F3},{r.P99Ms:F3},{r.MaxMs:F3},{r.Wakes},{r.WalMb:F0},{r.Checkpoints},{r.Autovacuums},{r.PerSecond.Replace(' ', ';')}\n");
        await File.WriteAllTextAsync(Path.Combine(output, "raw.csv"), csv.ToString());
        var summary = Report(environment, runs);
        await File.WriteAllTextAsync(Path.Combine(output, "summary.md"), summary);
        Console.WriteLine();
        Console.WriteLine(summary);
        Console.WriteLine("Written to " + output);
        return 0;
    }

    private static async Task<Run> RunArm(string cs, NpgsqlDataSource admin, string arm, int round, int order,
        int producers, int perTx, int payload, int seconds, int warmup)
    {
        await Exec(admin, "TRUNCATE outbox.outbox_messages");
        await Exec(admin, "CHECKPOINT");
        await using var source = Source(cs, "e13-producer", producers + 5);
        var services = new ServiceCollection();
        services.AddLogging(b => b.SetMinimumLevel(LogLevel.Warning));
        services.AddSingleton<IOutboxSerializer>(new SystemTextJsonOutboxSerializer(new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        services.AddNpgsqlOutboxServices(source);
        services.AddOutboxCompletion(OutboxCompletion.MarkProcessed); // MarkProcessed was the default when this ran; pinned so reruns measure the same.
        await using var notifySource = Source(cs, "e13-notify", 4);
        if (arm == "notify") services.AddOutboxListenNotify(notifySource, Channel);
        await InTransactionNotify(admin, arm == "intx");
        await using var provider = services.BuildServiceProvider();
        var units = provider.GetRequiredService<IOutboxUnitOfWorkProvider>();

        using var stop = new CancellationTokenSource();
        long wakes = 0;
        // The other end of each wake-up path, as a dispatcher process would hold it.
        var observer = Task.CompletedTask;
        NpgsqlConnection? listener = null;
        NpgsqlWalOutboxNotifier? watcher = null;
        if (arm is "notify" or "intx")
        {
            listener = new NpgsqlConnection(cs);
            await listener.OpenAsync();
            listener.Notification += (_, _) => Interlocked.Increment(ref wakes);
            await using (var listen = new NpgsqlCommand($"LISTEN \"{Channel}\"", listener)) await listen.ExecuteNonQueryAsync();
            observer = Observe(async ct => await listener.WaitAsync(ct));
        }
        else if (arm == "wal")
        {
            watcher = new NpgsqlWalOutboxNotifier(cs);
            await watcher.WaitAsync(stop.Token); // connected: the slot streams from here
            observer = Observe(async ct => { await watcher.WaitAsync(ct); Interlocked.Increment(ref wakes); });
        }

        async Task Observe(Func<CancellationToken, Task> once)
        {
            try { while (true) await once(stop.Token); }
            catch (OperationCanceledException) { }
        }

        var text = string.Concat(Enumerable.Repeat("order-product-customer-", payload / 23 + 1))[..payload];
        var measuring = false;
        long commits = 0;
        var latencies = new List<double>[producers];

        async Task Produce(int index)
        {
            var mine = latencies[index] = new List<double>(32_000);
            while (!stop.IsCancellationRequested)
            {
                var started = Stopwatch.GetTimestamp();
                await using (var unit = await units.CreateUnitOfWorkAsync())
                {
                    for (var m = 0; m < perTx; m++) unit.AddOutboxMessage(new Event { OutboxMessageId = OutboxMessageIds.New(), Text = text });
                    await unit.CommitAsync();
                }
                if (!Volatile.Read(ref measuring)) continue;
                Interlocked.Increment(ref commits);
                mine.Add(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            }
        }

        // What the server did during the window: WAL written, checkpoints (the CHECKPOINT above is before it), autovacuum work.
        const string Counters = "SELECT pg_wal_lsn_diff(pg_current_wal_lsn(), '0/0')::text || ' ' || (SELECT num_timed + num_requested FROM pg_stat_checkpointer) || ' ' || " +
            "(SELECT autovacuum_count + autoanalyze_count FROM pg_stat_user_tables WHERE relid = 'outbox.outbox_messages'::regclass)";
        var tasks = Enumerable.Range(0, producers).Select(i => Task.Run(() => Produce(i))).ToArray();
        await Task.Delay(TimeSpan.FromSeconds(warmup));
        var before = (await Scalar(admin, Counters)).Split(' ').Select(v => decimal.Parse(v, Inv)).ToArray();
        var windowStart = Stopwatch.GetTimestamp();
        Volatile.Write(ref measuring, true);
        var perSecond = new List<long>();
        for (long previous = 0; perSecond.Count < seconds;)
        {
            await Task.Delay(TimeSpan.FromSeconds(1));
            var now = Interlocked.Read(ref commits);
            perSecond.Add(now - previous);
            previous = now;
        }
        var counted = Interlocked.Read(ref commits);
        var window = Stopwatch.GetElapsedTime(windowStart).TotalSeconds;
        var after = (await Scalar(admin, Counters)).Split(' ').Select(v => decimal.Parse(v, Inv)).ToArray();
        Volatile.Write(ref measuring, false);
        await stop.CancelAsync();
        await Task.WhenAll(tasks);
        await observer;
        if (listener is not null) await listener.DisposeAsync();
        if (watcher is not null) await watcher.DisposeAsync();
        if (arm != "off" && Interlocked.Read(ref wakes) == 0)
            ThrowHelper.ThrowInvalidOperationException($"The {arm} arm delivered no wake-up, so it did not measure that path.");

        var sorted = latencies.SelectMany(l => l).Order().ToArray();
        return new Run(round, order, arm, counted / window, Percentile(sorted, 0.50), Percentile(sorted, 0.99), sorted[^1], Interlocked.Read(ref wakes),
            (double)(after[0] - before[0]) / (1024 * 1024), (long)(after[1] - before[1]), (long)(after[2] - before[2]),
            string.Join(' ', perSecond.Select(c => (c / 1000.0).ToString("F1", Inv))));
    }

    /// <summary>The intx arm: a statement trigger sends NOTIFY in the producer's transaction, as the library's writers did.</summary>
    private static Task InTransactionNotify(NpgsqlDataSource admin, bool on) => Exec(admin, on
        ? $"CREATE OR REPLACE FUNCTION outbox.e13_notify() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN PERFORM pg_notify('{Channel}', ''); RETURN NULL; END $$; " +
          "CREATE OR REPLACE TRIGGER e13_notify AFTER INSERT ON outbox.outbox_messages FOR EACH STATEMENT EXECUTE FUNCTION outbox.e13_notify()"
        : "DROP TRIGGER IF EXISTS e13_notify ON outbox.outbox_messages");

    // --mode latency: one producer, one commit at a time; how long after the commit starts does each path wake a waiter?
    private static async Task<string> Latency(string cs, int samples)
    {
        var b = new StringBuilder("| Path | Commit p50 ms | Commit start to wake p50 ms | p99 ms | max ms |\n|---|---:|---:|---:|---:|\n");
        foreach (var arm in new[] { "intx", "notify", "wal" })
        {
            await using var source = Source(cs, "e13-latency", 4);
            var services = new ServiceCollection();
            services.AddLogging(l => l.SetMinimumLevel(LogLevel.Warning));
            services.AddSingleton<IOutboxSerializer>(new SystemTextJsonOutboxSerializer(new JsonSerializerOptions(JsonSerializerDefaults.Web)));
            services.AddNpgsqlOutboxServices(source);
            services.AddOutboxCompletion(OutboxCompletion.MarkProcessed); // MarkProcessed was the default when this ran; pinned so reruns measure the same.
            if (arm == "notify") services.AddOutboxListenNotify(source, Channel);
            await InTransactionNotify(source, arm == "intx");
            await using var provider = services.BuildServiceProvider();
            var units = provider.GetRequiredService<IOutboxUnitOfWorkProvider>();
            // Its own notifier, as a dispatcher in another process has; the producers' one above only sends.
            IOutboxNotifier waiter = arm == "wal" ? new NpgsqlWalOutboxNotifier(cs) : new NpgsqlOutboxNotifier(source, Channel);
            await using var owner = (IAsyncDisposable)waiter;
            await waiter.WaitAsync(CancellationToken.None); // connected
            var (commit, wake) = (new double[samples], new double[samples]);
            for (var i = -20; i < samples; i++)
            {
                var woken = waiter.WaitAsync(CancellationToken.None).AsTask();
                await using var unit = await units.CreateUnitOfWorkAsync();
                unit.AddOutboxMessage(new Event { OutboxMessageId = OutboxMessageIds.New(), Text = "latency" });
                var started = Stopwatch.GetTimestamp();
                await unit.CommitAsync();
                var committed = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                await woken;
                if (i >= 0) (commit[i], wake[i]) = (committed, Stopwatch.GetElapsedTime(started).TotalMilliseconds);
                await Task.Delay(10);
            }
            Array.Sort(commit);
            Array.Sort(wake);
            b.Append(Inv, $"| {arm} | {Percentile(commit, 0.5):F2} | {Percentile(wake, 0.5):F2} | {Percentile(wake, 0.99):F2} | {wake[^1]:F2} |\n");
        }
        return b.ToString();
    }

    private static string Report(List<(string Key, string Value)> environment, List<Run> runs)
    {
        static string F(double v) => v.ToString(v >= 100 ? "F0" : "F2", Inv);
        var b = new StringBuilder("# E13: producer cost of each wake-up path\n\n");
        foreach (var (key, value) in environment) b.Append(Inv, $"- {key}: {value}\n");
        var baseline = Median(runs.Where(r => r.Arm == "off").Select(r => r.CommitsPerSecond));
        b.Append("\n| Arm | Commits/s, median | min | max | vs off | p50 ms, median | p99 ms, median | max ms |\n|---|---:|---:|---:|---:|---:|---:|---:|\n");
        foreach (var arm in Arms)
        {
            var mine = runs.Where(r => r.Arm == arm).ToArray();
            var median = Median(mine.Select(r => r.CommitsPerSecond));
            b.Append(Inv, $"| {arm} | {F(median)} | {F(mine.Min(r => r.CommitsPerSecond))} | {F(mine.Max(r => r.CommitsPerSecond))} | {median / baseline:F2}x | ");
            b.Append(Inv, $"{F(Median(mine.Select(r => r.P50Ms)))} | {F(Median(mine.Select(r => r.P99Ms)))} | {F(mine.Max(r => r.MaxMs))} |\n");
        }
        b.Append("\n| Round | Order | Arm | Commits/s | p50 ms | p99 ms | Wake-ups seen |\n|---:|---:|---|---:|---:|---:|---:|\n");
        foreach (var r in runs) b.Append(Inv, $"| {r.Round} | {r.Order} | {r.Arm} | {F(r.CommitsPerSecond)} | {F(r.P50Ms)} | {F(r.P99Ms)} | {r.Wakes} |\n");
        return b.ToString();
    }

    private static double Median(IEnumerable<double> values)
    {
        var sorted = values.Order().ToArray();
        return sorted.Length % 2 == 1 ? sorted[sorted.Length / 2] : (sorted[sorted.Length / 2 - 1] + sorted[sorted.Length / 2]) / 2;
    }

    private static double Percentile(double[] sorted, double p) => sorted[Math.Min(sorted.Length - 1, (int)Math.Ceiling(p * sorted.Length) - 1)];

    private static NpgsqlDataSource Source(string cs, string application, int maxPool)
    {
        var builder = new NpgsqlDataSourceBuilder(cs);
        builder.ConnectionStringBuilder.ApplicationName = application;
        builder.ConnectionStringBuilder.MaxPoolSize = maxPool;
        return builder.Build();
    }

    private static string ProjectDirectory()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !directory.EnumerateFiles("*.csproj").Any()) directory = directory.Parent;
        return directory?.FullName ?? Environment.CurrentDirectory;
    }

    private static async Task Exec(NpgsqlDataSource source, string sql)
    {
        await using var command = source.CreateCommand(sql);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<string> Scalar(NpgsqlDataSource source, string sql)
    {
        await using var command = source.CreateCommand(sql);
        return Convert.ToString(await command.ExecuteScalarAsync(), Inv) ?? string.Empty;
    }
}
