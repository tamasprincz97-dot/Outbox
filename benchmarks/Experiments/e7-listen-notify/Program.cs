// E7: cross-process LISTEN/NOTIFY prototype vs the shipped 5 s poll, at a 1 msg/s trickle.
// One executable, three roles: the orchestrator (default) spawns a dispatcher process and a producer process per run,
// consumes from RabbitMQ itself and measures e2e latency and the dispatcher's CPU. Library code is unchanged:
// the "notify" arm adds a statement-level AFTER INSERT trigger calling pg_notify, and a LISTEN connection in the
// dispatcher process that calls the library's public OutboxNotifier.SignalNewMessages(). Both arms keep the 5 s poll.
using CommunityToolkit.Diagnostics;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Experiments.Shared;
using Npgsql;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using Princz.Outbox;
using Princz.Outbox.Persistence.EFCore;
using Princz.Outbox.Persistence.Npgsql;
using Princz.Outbox.Transport.RabbitMq;

namespace Outbox.Experiments.E7;

public sealed class Event : IOutboxEvent
{
    public Guid OutboxMessageId { get; set; }
    public string Text { get; set; } = "";
}

internal sealed record RunResult(string Arm, int Round, int Order, int Expected, int Received, int Duplicates, int Foreign,
    double P50, double P99, double Max, double IdleCpuMsPerSecond, double TrickleCpuMsPerSecond, double WallSeconds);

internal static class Program
{
    private const int TypeId = 9107;
    private const string NotifyChannel = "outbox_e7";
    private const int PollSeconds = 5;
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    private static string Db => Environment.GetEnvironmentVariable("OUTBOX_COMPARISON_CONNECTION") ??
        "Host=127.0.0.1;Port=55432;Database=outbox_compare;Username=postgres;Password=outbox_compare";
    private static string Amqp => Environment.GetEnvironmentVariable("OUTBOX_COMPARISON_AMQP") ?? "amqp://compare:compare@127.0.0.1:55672/";

    private const string CreateTrigger = $"""
        CREATE OR REPLACE FUNCTION outbox.e7_notify() RETURNS trigger LANGUAGE plpgsql AS
        $$ BEGIN PERFORM pg_notify('{NotifyChannel}', ''); RETURN NULL; END $$;
        DROP TRIGGER IF EXISTS e7_notify ON outbox.outbox_messages;
        CREATE TRIGGER e7_notify AFTER INSERT ON outbox.outbox_messages FOR EACH STATEMENT EXECUTE FUNCTION outbox.e7_notify();
        """;
    private const string DropTrigger = "DROP TRIGGER IF EXISTS e7_notify ON outbox.outbox_messages; DROP FUNCTION IF EXISTS outbox.e7_notify();";

    public static async Task<int> Main(string[] args)
    {
        string Arg(string name, string fallback) => Array.IndexOf(args, name) is var i && i >= 0 ? args[i + 1] : fallback;
        int IntArg(string name, int fallback) => int.Parse(Arg(name, fallback.ToString(Inv)), Inv);
        MessageTypeHelper.Add(TypeId, typeof(Event));
        return Arg("--role", "orchestrator") switch
        {
            "dispatcher" => await Dispatcher(Arg("--arm", ""), Arg("--queue", "")),
            "producer" => await Producer(Arg("--run", ""), IntArg("--warmup", 5), IntArg("--count", 60), IntArg("--seed", 1)),
            _ => await Orchestrate(IntArg("--runs", 3), IntArg("--trickle-seconds", 60), IntArg("--idle-seconds", 30),
                IntArg("--warmup", 5), Arg("--output", Path.Combine(ProjectDirectory(), "results")))
        };
    }

    // ---------------- dispatcher process ----------------

    private static async Task<int> Dispatcher(string arm, string queue)
    {
        await using var source = DataSource("e7-dispatch");
        await using var broker = await new ConnectionFactory { Uri = new Uri(Amqp) }.CreateConnectionAsync();
        await using var publisher = await RabbitMqOutboxPublisher.CreateAsync(broker,
            new RabbitMqOutboxPublisherOptions { RoutingKey = queue, ContentType = "application/json" });
        var services = new ServiceCollection();
        services.AddLogging(b => b.SetMinimumLevel(LogLevel.Warning));
        services.AddSingleton(Json());
        services.AddSingleton<IOutboxPublisher>(publisher);
        services.AddNpgsqlOutboxServices(source);
        services.AddOutboxCompletion(OutboxCompletion.MarkProcessed); // MarkProcessed was the default when this ran; pinned so reruns measure the same.
        services.AddOutboxProcessorBackgroundService();
        services.Configure<OutboxOptions>(o => o.PollInterval = TimeSpan.FromSeconds(PollSeconds));
        await using var provider = services.BuildServiceProvider();

        using var stop = new CancellationTokenSource();
        var listen = Task.CompletedTask;
        if (arm == "notify")
        {
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            listen = Listen(provider.GetRequiredService<IOutboxNotifier>(), ready, stop.Token);
            await ready.Task;
        }
        var hosted = provider.GetServices<IHostedService>().ToList();
        foreach (var service in hosted) await service.StartAsync(CancellationToken.None);
        Console.WriteLine("READY");
        await Console.In.ReadLineAsync(); // the orchestrator closes stdin to stop us
        await stop.CancelAsync();
        foreach (var service in hosted) await service.StopAsync(CancellationToken.None);
        try { await listen; } catch (OperationCanceledException) { }
        return 0;
    }

    // ponytail: no reconnect on a dropped LISTEN connection; the 5 s poll still delivers. A real feature needs reconnect + re-signal.
    private static async Task Listen(IOutboxNotifier notifier, TaskCompletionSource ready, CancellationToken ct)
    {
        try
        {
            var settings = new NpgsqlConnectionStringBuilder(Db) { ApplicationName = "e7-listen", Pooling = false, KeepAlive = 30 };
            await using var connection = new NpgsqlConnection(settings.ConnectionString);
            await connection.OpenAsync(ct);
            connection.Notification += (_, _) => notifier.SignalNewMessages();
            await using (var command = new NpgsqlCommand("LISTEN " + NotifyChannel, connection))
                await command.ExecuteNonQueryAsync(ct);
            notifier.SignalNewMessages(); // anything committed before LISTEN took effect
            ready.TrySetResult();
            while (true) await connection.WaitAsync(ct);
        }
        catch (Exception ex) when (ready.TrySetException(ex)) { throw; }
    }

    // ---------------- producer process ----------------

    private static async Task<int> Producer(string run, int warmup, int count, int seed)
    {
        await using var source = DataSource("e7-producer");
        var services = new ServiceCollection();
        services.AddLogging(b => b.SetMinimumLevel(LogLevel.Warning));
        services.AddSingleton(Json());
        services.AddNpgsqlOutboxServices(source);
        await using var provider = services.BuildServiceProvider();
        var producer = provider.GetRequiredService<IOutboxUnitOfWorkProvider>();
        // Mean 1 msg/s with +-250 ms uniform jitter, so arrivals sample every phase of the 5 s poll timer.
        var random = new Random(seed);
        var start = Stopwatch.GetTimestamp();
        double dueMs = 0;
        for (var seq = -warmup; seq < count; seq++)
        {
            if (seq == 0) Console.WriteLine("MEASURE");
            var remaining = dueMs - Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            if (remaining > 0) await Task.Delay(TimeSpan.FromMilliseconds(remaining));
            await using (var unit = await producer.CreateUnitOfWorkAsync())
            {
                // Timestamp taken before the commit: e2e covers commit + wake-up + read + publish + delivery.
                unit.AddOutboxMessage(new Event
                {
                    OutboxMessageId = Princz.Outbox.OutboxMessageIds.New(),
                    Text = string.Create(Inv, $"{run}|{seq}|{Stopwatch.GetTimestamp()}")
                });
                await unit.CommitAsync();
            }
            dueMs += 750 + random.Next(501);
        }
        Console.WriteLine("DONE");
        return 0;
    }

    // ---------------- orchestrator ----------------

    private static async Task<int> Orchestrate(int runs, int trickleSeconds, int idleSeconds, int warmup, string output)
    {
        Directory.CreateDirectory(output);
        // PgDiagnostics appends; start fresh so `order` labels match this invocation's e7-runs.csv.
        File.Delete(Path.Combine(output, "statements.csv"));
        File.Delete(Path.Combine(output, "relations.csv"));
        File.Delete(Path.Combine(output, "monitor.csv"));
        var wall = Stopwatch.StartNew();
        await using var admin = DataSource("e7-orchestrator");
        await Prepare(admin);
        await using var broker = await new ConnectionFactory { Uri = new Uri(Amqp) }.CreateConnectionAsync();
        await using var channel = await broker.CreateChannelAsync();
        var environment = await DescribeEnvironment(admin, broker);

        var results = new List<RunResult>();
        var raw = new List<(string Arm, int Round, int Order, int Seq, double Ms)>();
        var order = new Random(7);
        var position = 0;
        try
        {
            for (var round = 0; round < runs; round++)
                foreach (var arm in order.Next(2) == 0 ? new[] { "poll", "notify" } : new[] { "notify", "poll" })
                {
                    var (result, latencies) = await RunOnce(admin, channel, arm, round, position++, trickleSeconds, idleSeconds, warmup, output);
                    results.Add(result);
                    raw.AddRange(latencies.Select(l => (arm, round, result.Order, l.Key, l.Value)));
                    Console.WriteLine(JsonSerializer.Serialize(result));
                }
        }
        finally
        {
            await Sql(admin, DropTrigger);
        }

        await File.WriteAllLinesAsync(Path.Combine(output, "e7-raw.csv"),
            raw.OrderBy(r => r.Order).ThenBy(r => r.Seq).Select(r => string.Create(Inv, $"{r.Arm},{r.Round},{r.Order},{r.Seq},{r.Ms:F3}"))
                .Prepend("arm,round,order,seq,e2e_ms"));
        await File.WriteAllLinesAsync(Path.Combine(output, "e7-runs.csv"),
            results.Select(r => string.Create(Inv,
                    $"{r.Arm},{r.Round},{r.Order},{r.Expected},{r.Received},{r.Duplicates},{r.Foreign},{r.P50:F3},{r.P99:F3},{r.Max:F3},{r.IdleCpuMsPerSecond:F4},{r.TrickleCpuMsPerSecond:F4},{r.WallSeconds:F1}"))
                .Prepend("arm,round,order,expected,received,duplicates,foreign,p50_ms,p99_ms,max_ms,idle_cpu_ms_per_s,trickle_cpu_ms_per_s,wall_s"));
        await File.WriteAllTextAsync(Path.Combine(output, "e7-results.md"),
            Report(environment, results, raw.Select(r => (r.Arm, r.Ms)).ToList(), runs, trickleSeconds, idleSeconds, warmup, wall.Elapsed));
        Console.WriteLine($"Wrote {output} in {wall.Elapsed:mm\\:ss}");
        return results.All(r => r.Received == r.Expected && r.Duplicates == 0) ? 0 : 1;
    }

    private static async Task<(RunResult, Dictionary<int, double>)> RunOnce(NpgsqlDataSource admin, IChannel channel, string arm,
        int round, int position, int trickleSeconds, int idleSeconds, int warmup, string output)
    {
        var wall = Stopwatch.StartNew();
        var runId = Guid.NewGuid().ToString("N");
        await Sql(admin, "TRUNCATE outbox.outbox_messages");
        await Sql(admin, arm == "notify" ? CreateTrigger : DropTrigger);

        var queue = (await channel.QueueDeclareAsync("outbox-e7-" + runId, durable: true, exclusive: false, autoDelete: false)).QueueName;
        var serializer = Json();
        var latencies = new ConcurrentDictionary<int, double>();
        int duplicates = 0, foreign = 0;
        var consumer = new AsyncEventingBasicConsumer(channel);
        consumer.ReceivedAsync += (_, delivery) =>
        {
            var now = Stopwatch.GetTimestamp();
            var parts = ((Event)serializer.DeserializeMemory(delivery.Body, typeof(Event), serializer.Format, delivery.BasicProperties.ContentEncoding is null ? OutboxContentEncoding.None : OutboxContentEncoding.MessagePackLz4BlockArray)!).Text.Split('|');
            if (parts[0] != runId) Interlocked.Increment(ref foreign);
            else if (!latencies.TryAdd(int.Parse(parts[1], Inv), (now - long.Parse(parts[2], Inv)) * 1000.0 / Stopwatch.Frequency))
                Interlocked.Increment(ref duplicates);
            return Task.CompletedTask;
        };
        var tag = await channel.BasicConsumeAsync(queue, autoAck: true, consumer);

        Process? dispatcher = null, producer = null;
        try
        {
            dispatcher = Spawn("--role", "dispatcher", "--arm", arm, "--queue", queue);
            await ExpectLine(dispatcher, "READY", TimeSpan.FromSeconds(60));
            producer = Spawn("--role", "producer", "--run", runId, "--warmup", warmup.ToString(Inv),
                "--count", trickleSeconds.ToString(Inv), "--seed", (1000 + position).ToString(Inv));
            await ExpectLine(producer, "MEASURE", TimeSpan.FromSeconds(60 + warmup * 2));
            var statements = await PgDiagnostics.ResetStatementsAsync(admin);
            var trickleCpu = Cpu(dispatcher);
            var trickleStart = Stopwatch.GetTimestamp();
            await ExpectLine(producer, "DONE", TimeSpan.FromSeconds(trickleSeconds * 2 + 30));
            await producer.WaitForExitAsync();
            // Wait for the last message: at most one poll period plus slack.
            var deadline = Stopwatch.GetTimestamp() + Stopwatch.Frequency * (PollSeconds + 10);
            while (latencies.Count < warmup + trickleSeconds && Stopwatch.GetTimestamp() < deadline) await Task.Delay(20);
            var trickleCpuRate = (Cpu(dispatcher) - trickleCpu).TotalMilliseconds / Stopwatch.GetElapsedTime(trickleStart).TotalSeconds;

            await Task.Delay(TimeSpan.FromSeconds(2)); // let the last drain settle
            var idleCpu = Cpu(dispatcher);
            var idleStart = Stopwatch.GetTimestamp();
            await Task.Delay(TimeSpan.FromSeconds(idleSeconds));
            var idleCpuRate = (Cpu(dispatcher) - idleCpu).TotalMilliseconds / Stopwatch.GetElapsedTime(idleStart).TotalSeconds;

            dispatcher.StandardInput.Close();
            using (var exit = new CancellationTokenSource(TimeSpan.FromSeconds(30)))
                await dispatcher.WaitForExitAsync(exit.Token);
            // Label = the run's order, the key column of e7-runs.csv.
            var label = position.ToString(Inv);
            await PgDiagnostics.DumpStatementsAsync(admin, statements, Path.Combine(output, "statements.csv"), label);
            await PgDiagnostics.DumpRelationsAsync(admin, Path.Combine(output, "relations.csv"), label, "outbox");

            var measured = latencies.Where(l => l.Key >= 0).Select(l => l.Value).Order().ToArray();
            var result = new RunResult(arm, round, position, trickleSeconds, measured.Length, duplicates, foreign,
                Percentile(measured, .50), Percentile(measured, .99), measured.Length == 0 ? double.NaN : measured[^1],
                idleCpuRate, trickleCpuRate, wall.Elapsed.TotalSeconds);
            return (result, latencies.Where(l => l.Key >= 0).ToDictionary(l => l.Key, l => l.Value));
        }
        finally
        {
            foreach (var process in new[] { producer, dispatcher })
            {
                if (process is { HasExited: false }) process.Kill(entireProcessTree: true);
                process?.Dispose();
            }
            await channel.BasicCancelAsync(tag);
            await channel.QueueDeleteAsync(queue);
        }
    }

    private static TimeSpan Cpu(Process process)
    {
        process.Refresh();
        return process.TotalProcessorTime;
    }

    private static Process Spawn(params string[] args)
    {
        var path = Environment.ProcessPath!;
        var info = new ProcessStartInfo(path) { UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true };
        // Under `dotnet e7-listen-notify.dll` the host is dotnet itself; pass the entry assembly first.
        if (Path.GetFileNameWithoutExtension(path).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            info.ArgumentList.Add(typeof(Program).Assembly.Location);
        foreach (var arg in args) info.ArgumentList.Add(arg);
        return Process.Start(info)!;
    }

    private static async Task ExpectLine(Process process, string expected, TimeSpan timeout)
    {
        using var cts = new CancellationTokenSource(timeout);
        string? line;
        while ((line = await process.StandardOutput.ReadLineAsync(cts.Token)) != expected)
            if (line is null) ThrowHelper.ThrowInvalidOperationException($"Child exited (code {(process.HasExited ? process.ExitCode : -1)}) before '{expected}'.");
    }

    // ---------------- setup, environment, report ----------------

    private static async Task Prepare(NpgsqlDataSource admin)
    {
        await using (var context = new OutboxDbContext(new DbContextOptionsBuilder<OutboxDbContext>().UseNpgsql(admin).Options))
            await context.Database.MigrateAsync();
        await Sql(admin, $"INSERT INTO outbox.outbox_message_types(id, assembly_qualified_type_name) VALUES ({TypeId}, 'Outbox.Experiments.E7.Event') ON CONFLICT DO NOTHING");
    }

    private static async Task<List<(string Key, string Value)>> DescribeEnvironment(NpgsqlDataSource admin, IConnection broker)
    {
        var rows = new List<(string, string)>
        {
            ("UTC", DateTimeOffset.UtcNow.ToString("u", Inv)),
            ("CPU model", CpuModel()),
            ("Logical cores", Environment.ProcessorCount.ToString(Inv)),
            ("OS", System.Runtime.InteropServices.RuntimeInformation.OSDescription),
            (".NET", Environment.Version.ToString()),
            ("Npgsql", typeof(NpgsqlConnection).Assembly.GetName().Version?.ToString() ?? "?"),
            ("RabbitMQ.Client", typeof(ConnectionFactory).Assembly.GetName().Version?.ToString() ?? "?"),
            ("RabbitMQ server", broker.ServerProperties?.TryGetValue("version", out var v) == true && v is byte[] b ? Encoding.UTF8.GetString(b) : "?"),
            ("PostgreSQL", await Scalar(admin, "SELECT version()")),
            ("synchronous_commit", await Scalar(admin, "SHOW synchronous_commit")),
            ("fsync", await Scalar(admin, "SHOW fsync")),
            ("shared_buffers", await Scalar(admin, "SHOW shared_buffers")),
            ("Connection", new NpgsqlConnectionStringBuilder(Db) { Password = null }.ConnectionString),
            ("Docker engine", await Shell("docker", "info --format \"{{.ServerVersion}}, {{.NCPU}} CPUs, {{.MemTotal}} bytes memory, {{.OperatingSystem}}\"")),
            ("Docker containers", (await Shell("docker", "ps --format \"{{.Names}} {{.Image}} {{.Ports}}\"")).Replace('\n', ';')),
        };
        return rows;
    }

    private static string CpuModel()
    {
        try
        {
            if (OperatingSystem.IsWindows())
                return Microsoft.Win32.Registry.GetValue(@"HKEY_LOCAL_MACHINE\HARDWARE\DESCRIPTION\System\CentralProcessor\0", "ProcessorNameString", null)?.ToString()?.Trim() ?? "?";
            return File.ReadLines("/proc/cpuinfo").FirstOrDefault(l => l.StartsWith("model name", StringComparison.Ordinal))?.Split(':', 2)[1].Trim() ?? "?";
        }
        catch (Exception ex) { return "unknown (" + ex.GetType().Name + ")"; }
    }

    private static async Task<string> Shell(string file, string arguments)
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo(file, arguments) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true })!;
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var text = await process.StandardOutput.ReadToEndAsync(cts.Token);
            await process.WaitForExitAsync(cts.Token);
            return text.Trim();
        }
        catch (Exception ex) { return "unavailable (" + ex.GetType().Name + ")"; }
    }

    private static string Report(List<(string Key, string Value)> environment, List<RunResult> results, List<(string Arm, double Ms)> pooled,
        int runs, int trickleSeconds, int idleSeconds, int warmup, TimeSpan wall)
    {
        var md = new StringBuilder();
        void Line(string s = "") => md.AppendLine(s);
        static string F(double v) => double.IsNaN(v) ? "n/a" : v.ToString(v >= 100 ? "F0" : v >= 1 ? "F1" : "F3", Inv);

        Line("# E7: cross-process LISTEN/NOTIFY vs 5 s polling");
        Line();
        Line($"Generated by `dotnet run -c Release --project benchmarks/Experiments/e7-listen-notify`. Total wall time {wall:mm\\:ss}.");
        Line();
        Line("## Method");
        Line();
        Line($"- Three processes per run: orchestrator (RabbitMQ consumer, measurement), dispatcher (library `OutboxBackgroundService`, `AddNpgsqlOutboxServices`, `RabbitMqOutboxPublisher`, poll {PollSeconds} s), producer (library Npgsql unit of work, one message per transaction).");
        Line($"- Trickle: mean 1 msg/s, uniform jitter 750-1250 ms between commits; {warmup} warm-up messages discarded, then {trickleSeconds} measured.");
        Line("- `poll`: library as shipped. The producer's in-process notifier cannot reach the dispatcher, so only the 5 s timer wakes it.");
        Line("- `notify`: harness prototype. `AFTER INSERT ... FOR EACH STATEMENT` trigger calls `pg_notify` (delivered at commit); the dispatcher holds one extra LISTEN connection and calls the public `OutboxNotifier.SignalNewMessages()` per notification. The 5 s poll stays as the safety net.");
        Line("- e2e = consumer receipt minus a `Stopwatch` timestamp taken in the producer before `CommitAsync` (QPC/monotonic clock, consistent across processes on one host). Covers commit, wake-up, read, publish with confirm, delivery.");
        Line($"- Dispatcher CPU from the orchestrator via `Process.TotalProcessorTime` of the child: under trickle (MEASURE line to last receipt) and idle ({idleSeconds} s, no producer, starting 2 s after the last receipt).");
        Line($"- {runs} fresh process pairs per arm, arms interleaved in a seeded random order per round, same database, table truncated before every run.");
        Line("- `statements.csv` and `relations.csv` are written per run, keyed by `order` (pg_stat_statements reset at the producer's MEASURE line, after warm-up; relations at run end, after the dispatcher exits).");
        Line($"- Durations shortened to fit a ~15 minute budget (the spec gives no duration): per-run p99 of {trickleSeconds} samples is the nearest-rank maximum, so the pooled distribution below is the better tail estimate.");
        Line();
        Line("## Environment");
        Line();
        Line("| Key | Value |");
        Line("|---|---|");
        foreach (var (key, value) in environment) Line($"| {key} | {value.Replace("|", "\\|", StringComparison.Ordinal)} |");
        Line();
        Line("## Per arm, across runs (min / median / max of the per-run value)");
        Line();
        Line("| Arm | Runs | e2e p50 ms | e2e p99 ms | e2e max ms | idle CPU ms/s | trickle CPU ms/s | missing | duplicates |");
        Line("|---|---|---|---|---|---|---|---|---|");
        foreach (var group in results.GroupBy(r => r.Arm).OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            string Mmm(Func<RunResult, double> f)
            {
                var v = group.Select(f).Order().ToArray();
                return $"{F(v[0])} / {F(Median(v))} / {F(v[^1])}";
            }
            Line($"| {group.Key} | {group.Count()} | {Mmm(r => r.P50)} | {Mmm(r => r.P99)} | {Mmm(r => r.Max)} | {Mmm(r => r.IdleCpuMsPerSecond)} | {Mmm(r => r.TrickleCpuMsPerSecond)} | {group.Sum(r => r.Expected - r.Received)} | {group.Sum(r => r.Duplicates)} |");
        }
        Line();
        Line("## Pooled e2e distribution (all measured messages of an arm)");
        Line();
        Line("| Arm | n | min | p10 | p25 | p50 | p75 | p90 | p99 | max |");
        Line("|---|---|---|---|---|---|---|---|---|---|");
        double[] edges = [0, 10, 25, 50, 100, 250, 500, 1000, 2000, 3000, 4000, 5000, 6000, double.PositiveInfinity];
        var histograms = new List<string>();
        foreach (var group in pooled.GroupBy(p => p.Arm).OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            var v = group.Select(p => p.Ms).Order().ToArray();
            Line($"| {group.Key} | {v.Length} | {F(v[0])} | {F(Percentile(v, .10))} | {F(Percentile(v, .25))} | {F(Percentile(v, .50))} | {F(Percentile(v, .75))} | {F(Percentile(v, .90))} | {F(Percentile(v, .99))} | {F(v[^1])} |");
            var h = new StringBuilder($"{group.Key}:\n");
            for (var i = 0; i < edges.Length - 1; i++)
            {
                var count = v.Count(x => x >= edges[i] && x < edges[i + 1]);
                if (count == 0) continue;
                var label = double.IsPositiveInfinity(edges[i + 1]) ? $">= {edges[i]} ms" : $"{edges[i]}-{edges[i + 1]} ms";
                h.AppendLine(CultureInfo.InvariantCulture, $"  {label,-14} {count,5}  {new string('#', (int)Math.Ceiling(60.0 * count / v.Length))}");
            }
            histograms.Add(h.ToString());
        }
        Line();
        Line("Histogram (shape check: polling should be roughly uniform over 0-5 s; NOTIFY should be a tight low-ms mode):");
        Line();
        Line("```");
        foreach (var h in histograms) md.Append(h);
        Line("```");
        Line();
        Line("## Per run (execution order)");
        Line();
        Line("| Order | Round | Arm | received/expected | dup | p50 ms | p99 ms | max ms | idle CPU ms/s | trickle CPU ms/s | wall s |");
        Line("|---|---|---|---|---|---|---|---|---|---|---|");
        foreach (var r in results)
            Line($"| {r.Order} | {r.Round} | {r.Arm} | {r.Received}/{r.Expected} | {r.Duplicates} | {F(r.P50)} | {F(r.P99)} | {F(r.Max)} | {F(r.IdleCpuMsPerSecond)} | {F(r.TrickleCpuMsPerSecond)} | {F(r.WallSeconds)} |");
        Line();
        Line("Raw data: `e7-raw.csv` (one row per measured message), `e7-runs.csv` (one row per run).");
        Line();
        Line("## Limitations");
        Line();
        Line("- Client processes, PostgreSQL and RabbitMQ share one host; CPU is the dispatcher process only, not PostgreSQL's backend for the LISTEN session.");
        Line("- The prototype has no LISTEN reconnect and fires one NOTIFY per insert statement; an idle LISTEN costs one held connection per dispatcher.");
        Line("- Idle CPU at this resolution is dominated by the shared 5 s poll and GC/timer noise; differences under ~0.1 ms/s are not meaningful with these run counts.");
        return md.ToString();
    }

    private static double Median(double[] sorted) => sorted.Length % 2 == 1 ? sorted[sorted.Length / 2] : (sorted[sorted.Length / 2 - 1] + sorted[sorted.Length / 2]) / 2;
    private static double Percentile(double[] sorted, double p) =>
        sorted.Length == 0 ? double.NaN : sorted[Math.Clamp((int)Math.Ceiling(p * sorted.Length) - 1, 0, sorted.Length - 1)];

    private static IOutboxSerializer Json() => new SystemTextJsonOutboxSerializer(new JsonSerializerOptions(JsonSerializerDefaults.Web));

    private static NpgsqlDataSource DataSource(string application)
    {
        var builder = new NpgsqlDataSourceBuilder(Db);
        builder.ConnectionStringBuilder.ApplicationName = application;
        return builder.Build();
    }

    private static string ProjectDirectory()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "e7-listen-notify.csproj"))) return dir.FullName;
        return Directory.GetCurrentDirectory();
    }

    private static async Task Sql(NpgsqlDataSource source, string sql)
    {
        await using var command = source.CreateCommand(sql);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<string> Scalar(NpgsqlDataSource source, string sql)
    {
        await using var command = source.CreateCommand(sql);
        return (await command.ExecuteScalarAsync())?.ToString() ?? "";
    }
}
