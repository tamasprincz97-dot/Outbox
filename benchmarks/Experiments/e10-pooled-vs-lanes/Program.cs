#pragma warning disable CS0618 // Keep the legacy Lanes comparison arm available.

// E10: pooled vs lane dispatch connections, end to end. Should the default OutboxDispatchConnections change from Pooled to Lanes?
// Pooled (NpgsqlPooledOutboxStore) rents a pooled connection per batch; Lanes (NpgsqlLaneOutboxStore) holds ConcurrentBatches + 1
// open connections with statements prepared once. A withdrawn microbenchmark claimed Lanes reads 24-30% faster; this checks the real
// OutboxBackgroundService + RabbitMqOutboxPublisher (confirms) end to end and under connection faults.
//
// Decision rule, fixed before the data: switch the default to Lanes only if (1) warm drain msg/s is not worse (ranges overlap or
// Lanes higher) AND read-batch p50 is lower with non-overlapping min-max ranges, AND (2) after each fault the Lanes arm loses no
// messages, charges no more retries than Pooled (retry_count sum) and recovers within 2x Pooled's recovery time.
// Otherwise keep Pooled and document Lanes as opt-in.
//
//   dotnet run -c Release --project benchmarks/Experiments/e10-pooled-vs-lanes
//   options: --reps 5 --arms pooled:1,lanes:1,pooled:4,lanes:4 --messages 20000 --payload 512 --trickle-rate 100 --trickle-seconds 20
//            --idle-seconds 45 --burst 1000 --no-restart --pg-container outbox-comparisons-pg --output <dir>
//   --smoke: reps 1, messages 2000, trickle 5 s, idle 5 s, burst 200 (a quick end-to-end check)
//   --db-delay-ms <one-way ms>: tc netem on --pg-container's replies (2x the value), so a round trip grows by 2x; reapplied after P5.
//   --delays 0,0.5,1,2,5: a sweep, delays in the outer loop, results/delay-<d>ms/ each plus results/summary.md.
//   Both need an explicit --pg-container of its own (never outbox-comparisons-pg); the delay is verified with SELECT 1 before the run.
//   --self-test: checks the "Lanes helps from" rule of the sweep summary.
//
// PostgreSQL: the disposable server of the other benchmarks (OUTBOX_COMPARISON_CONNECTION, default 127.0.0.1:55432), database
// outbox_e10_lanes (created if missing); every child TRUNCATEs the outbox tables. Phase P5 runs `docker restart` on the
// PostgreSQL container (--pg-container) unless --no-restart is given. RabbitMQ: a Testcontainers rabbitmq:4-alpine started by
// the orchestrator. Every arm runs in a fresh child process (this executable with --child); arm order is shuffled per repetition.
// Phases per child: P1 warm drain, P2 open-loop trickle, P3 idle then burst, P4 pg_terminate_backend of the dispatch sessions
// then burst, P5 server restart then burst. Writes environment.json, runs.csv, timeseries.csv, statements.csv, relations.csv, results.md.
using CommunityToolkit.Diagnostics;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using Experiments.Shared;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using Testcontainers.RabbitMq;
using Princz.Outbox;
using Princz.Outbox.Persistence.EFCore;
using Princz.Outbox.Persistence.Npgsql;
using Princz.Outbox.Transport.RabbitMq;

namespace E10PooledVsLanes;

public abstract class Event : IOutboxEvent
{
    public Guid OutboxMessageId { get; set; }
    public string Text { get; set; } = "";
}
public sealed class Trickle : Event;
public sealed class IdleBurst : Event;
public sealed class KillBurst : Event;
public sealed class RestartBurst : Event;

internal sealed record Settings(int Reps, (string Mode, int Cb)[] Arms, int Messages, int Payload, int TrickleRate, int TrickleSeconds,
    int IdleSeconds, int Burst, bool Restart, string PgContainer, string Output, bool Smoke, double DelayMs, double[] Delays)
{
    public int Warmup => Math.Min(2000, Messages / 10);
}

internal sealed record PhaseResult(string Phase, Dictionary<string, double> M, string Errors);

internal sealed record ChildResult(string Run, int Rep, int Order, string Mode, int Cb, List<PhaseResult> Phases, string? Error);

internal static class Program
{
    private const string Database = "outbox_e10_lanes";
    private const long RunLock = 0xE10_1A9E5;
    private static readonly string[] PhaseNames = ["setup", "P1-warm-drain", "P2-trickle", "P3-idle-burst", "P4-backend-kill", "P5-restart"];
    // Type id per phase (P1 .. P5), so late or duplicate deliveries count against their own phase.
    private static readonly int[] TypeIds = [0, 9401, 9402, 9403, 9404, 9405];
    private static readonly TimeSpan PhaseTimeout = TimeSpan.FromSeconds(60);
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true, NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals };
    private static string SourceDir([CallerFilePath] string path = "") => Path.GetDirectoryName(path)!;

    private static string BaseConnection => Environment.GetEnvironmentVariable("OUTBOX_COMPARISON_CONNECTION") ??
        "Host=127.0.0.1;Port=55432;Database=outbox_compare;Username=postgres;Password=outbox_compare";
    private static string Connection => new NpgsqlConnectionStringBuilder(BaseConnection) { Database = Database }.ConnectionString;

    public static async Task<int> Main(string[] args)
    {
        if (args.Contains("--self-test")) return SelfTest();
        string Arg(string name, string fallback) => Array.IndexOf(args, name) is var i && i >= 0 && i + 1 < args.Length ? args[i + 1] : fallback;
        var smoke = args.Contains("--smoke");
        var s = new Settings(
            Reps: int.Parse(Arg("--reps", smoke ? "1" : "5")),
            Arms: Arg("--arms", "pooled:1,lanes:1,pooled:4,lanes:4").Split(',', StringSplitOptions.RemoveEmptyEntries)
                .Select(a => a.Split(':')).Select(p => (p[0], int.Parse(p[1]))).ToArray(),
            Messages: int.Parse(Arg("--messages", smoke ? "2000" : "20000")), Payload: int.Parse(Arg("--payload", "512")),
            TrickleRate: int.Parse(Arg("--trickle-rate", "100")), TrickleSeconds: int.Parse(Arg("--trickle-seconds", smoke ? "5" : "20")),
            IdleSeconds: int.Parse(Arg("--idle-seconds", smoke ? "5" : "45")), Burst: int.Parse(Arg("--burst", smoke ? "200" : "1000")),
            Restart: !args.Contains("--no-restart"), PgContainer: Arg("--pg-container", "outbox-comparisons-pg"),
            Output: Path.GetFullPath(Arg("--output", Path.Combine(SourceDir(), "results"))), Smoke: smoke,
            DelayMs: double.Parse(Arg("--db-delay-ms", "0"), CultureInfo.InvariantCulture),
            Delays: Arg("--delays", "").Split(',', StringSplitOptions.RemoveEmptyEntries).Select(d => double.Parse(d, CultureInfo.InvariantCulture)).ToArray());
        if (s.DelayMs < 0 || s.Delays.Any(d => d < 0)) ThrowHelper.ThrowArgumentException("--db-delay-ms and --delays take one-way milliseconds >= 0.");
        if (s.Arms.Any(a => a.Mode is not ("pooled" or "lanes"))) ThrowHelper.ThrowArgumentException("--arms takes pooled:N or lanes:N entries.");
        // netem delays every client of the container: never the shared benchmark server. Children get --db-delay-ms from the orchestrator.
        if (!args.Contains("--child") && (args.Contains("--db-delay-ms") || args.Contains("--delays")) &&
            (!args.Contains("--pg-container") || s.PgContainer == "outbox-comparisons-pg"))
            ThrowHelper.ThrowArgumentException("--db-delay-ms and --delays need an explicit --pg-container of a PostgreSQL container of their own " +
                "(not the shared outbox-comparisons-pg), e.g. --pg-container outbox-e10-pg; see the README.");
        if (args.Contains("--child"))
        {
            var result = await Child(s, Arg("--run", "run"), int.Parse(Arg("--rep", "0")), int.Parse(Arg("--order", "0")),
                Arg("--mode", "pooled"), int.Parse(Arg("--cb", "1")), Arg("--amqp", ""));
            await File.WriteAllTextAsync(Path.Combine(s.Output, "raw", result.Run + ".json"), JsonSerializer.Serialize(result, Json));
            return result.Error is null ? 0 : 1;
        }
        if (s.Delays.Length == 0)
        {
            var results = await WithDelay(s, () => Orchestrate(s, args));
            return results.Count > 0 && results.All(r => r.Error is null) ? 0 : 1;
        }
        // Sweep: delays in the outer loop, one results folder each, then one summary across them.
        var sweep = new List<(double Delay, List<ChildResult> Results)>();
        foreach (var delay in s.Delays)
        {
            var ds = s with { DelayMs = delay, Output = Path.Combine(s.Output, $"delay-{F(delay)}ms") };
            Console.WriteLine($"== one-way delay {F(delay)} ms -> {ds.Output}");
            sweep.Add((delay, await WithDelay(ds, () => Orchestrate(ds, args))));
            await WriteSweepSummary(s, sweep);
        }
        return sweep.All(x => x.Results.Count > 0 && x.Results.All(r => r.Error is null)) ? 0 : 1;
    }

    // ---------------------------------------------------------------- network delay (tc netem through a sidecar)

    private const string NetemImage = "outbox-e10-netem";

    /// <summary>
    /// Sets the server's network delay: netem on the PostgreSQL container's eth0, from a throwaway sidecar sharing its network
    /// namespace (the server image has no tc and the container no NET_ADMIN). netem delays only what leaves eth0, so a one-way
    /// delay d is applied as 2d on the replies, and one request-reply round trip grows by 2d, like delay_proxy.py. 0 removes it.
    /// </summary>
    private static async Task ApplyDelay(Settings s, double oneWayMs)
    {
        // ponytail: one docker run per call (about 1 s); a long-lived sidecar would lose the namespace on every P5 restart.
        string[] Tc(params string[] tc) => ["run", "--rm", "--network", $"container:{s.PgContainer}", "--cap-add", "NET_ADMIN", NetemImage, "tc", .. tc];
        if (oneWayMs == 0 && !UsesDelay(s)) return; // never touched the qdisc, and the sidecar image may not exist
        if (oneWayMs == 0)
        {
            // tc answers "handle of zero" when no qdisc is set (the normal case at delay 0). Any other failure may have left the
            // delay in place: reported, not thrown, since this also runs in finally; the round-trip check in WithDelay catches it.
            try { await Exec("docker", Tc("qdisc", "del", "dev", "eth0", "root")); }
            catch (InvalidOperationException ex) when (!ex.Message.Contains("handle of zero", StringComparison.Ordinal))
            {
                Console.WriteLine($"  WARNING netem: removing the delay on {s.PgContainer} failed, it may still be set: {ex.Message.Split('\n')[0]}");
            }
            catch (InvalidOperationException) { } // no qdisc was set
            return;
        }
        await Exec("docker", Tc("qdisc", "replace", "dev", "eth0", "root", "netem", "delay", F(2 * oneWayMs) + "ms"));
    }

    private static bool UsesDelay(Settings s) => s.DelayMs > 0 || s.Delays.Any(d => d > 0);

    private static async Task<T> WithDelay<T>(Settings s, Func<Task<T>> run)
    {
        // A plain run touches no qdisc, so it gets no delay check: host noise must not abort it.
        if (!UsesDelay(s)) return await run();
        if (UsesDelay(s))
        {
            try { await Exec("docker", "image", "inspect", NetemImage); }
            // Empty build context: the Dockerfile on stdin, nothing of the repository sent to the daemon.
            catch (InvalidOperationException) { await ExecIn(await File.ReadAllTextAsync(Path.Combine(SourceDir(), "netem.Dockerfile")), "docker", "build", "-q", "-t", NetemImage, "-"); }
        }
        try
        {
            // Verify the delay took: SELECT 1 p50 before and after, on the server database (outbox_e10_lanes may not exist yet).
            var before = await RoundTripP50(BaseConnection);
            await ApplyDelay(s, s.DelayMs); // before environment.json measures the round trip
            var after = await RoundTripP50(BaseConnection);
            var (increase, expected) = (after - before, 2 * s.DelayMs);
            Console.WriteLine($"  delay check: SELECT 1 p50 {N(before)} ms before, {N(after)} ms after (+{N(increase)} ms, expected +{N(expected)} ms)");
            // Within a factor of 1.5 of the expected +2d; without a delay, no more than 0.5 ms of VM network noise.
            if (s.DelayMs > 0 ? increase < expected / 1.5 || increase > 1.5 * expected : increase > 0.5)
                ThrowHelper.ThrowInvalidOperationException($"Delay check failed on {s.PgContainer}: one-way {F(s.DelayMs)} ms should add {F(expected)} ms per round trip, " +
                    $"measured {F(increase)} ms ({F(before)} -> {F(after)} ms SELECT 1 p50). " +
                    (s.DelayMs > 0 ? "netem did not take (or a stale qdisc was already set); " : "a qdisc is still set; ") +
                    $"check with: docker run --rm --network container:{s.PgContainer} --cap-add NET_ADMIN {NetemImage} tc qdisc show dev eth0");
            return await run();
        }
        finally { await ApplyDelay(s, 0); }
    }

    /// <summary>p50 of 200 empty round trips (SELECT 1) on one unpooled connection: the delay the run actually saw.</summary>
    private static async Task<double> RoundTripP50(string? connectionString = null)
    {
        await using var connection = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(connectionString ?? Connection) { Pooling = false, ApplicationName = "e10-rtt" }.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("SELECT 1", connection);
        await command.PrepareAsync();
        var samples = new double[200];
        for (var i = 0; i < samples.Length; i++)
        {
            var start = Stopwatch.GetTimestamp();
            await command.ExecuteScalarAsync();
            samples[i] = Ms(Stopwatch.GetTimestamp() - start);
        }
        return Pct(samples, .50);
    }

    // ---------------------------------------------------------------- orchestrator

    private static async Task<List<ChildResult>> Orchestrate(Settings s, string[] args)
    {
        Directory.CreateDirectory(s.Output);
        foreach (var stale in new[] { "results.md", "runs.csv", "timeseries.csv", "environment.json", "statements.csv", "relations.csv", "monitor.csv" })
            File.Delete(Path.Combine(s.Output, stale));
        if (Directory.Exists(Path.Combine(s.Output, "raw"))) Directory.Delete(Path.Combine(s.Output, "raw"), recursive: true);
        Directory.CreateDirectory(Path.Combine(s.Output, "raw"));
        await File.WriteAllTextAsync(Path.Combine(s.Output, "timeseries.csv"), "run,rep,mode,cb,t_s,phase,connections,active,idle,idle_in_tx,other\n");
        var started = Stopwatch.GetTimestamp();

        var postgres = await PrepareDatabase();
        // One harness per database: a second run would claim this run's rows and feed its queue. The lock dies with the server
        // in P5, so it is taken again before every child (and the child checks for foreign dispatchers after the restart).
        NpgsqlConnection? held = null;
        async Task HoldLock()
        {
            try { if (held is not null && await Scalar(held, "SELECT 1") == "1") return; } catch (Exception) { }
            if (held is not null) await held.DisposeAsync();
            held = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(Connection) { Pooling = false, ApplicationName = "e10-lock" }.ConnectionString);
            await held.OpenAsync();
            if (await Scalar(held, $"SELECT pg_try_advisory_lock({RunLock})") != "True")
                ThrowHelper.ThrowInvalidOperationException($"Another E10 run holds advisory lock {RunLock} on {Database}; aborting.");
        }
        await HoldLock();
        await using var rabbit = new RabbitMqBuilder("rabbitmq:4-alpine").Build();
        await rabbit.StartAsync();
        var amqp = rabbit.GetConnectionString();

        var environment = await CaptureEnvironment(s, postgres, rabbit.Id);
        await File.WriteAllTextAsync(Path.Combine(s.Output, "environment.json"), JsonSerializer.Serialize(environment, Json));

        var results = new List<ChildResult>();
        var order = new Random(42);
        var total = s.Reps * s.Arms.Length;
        for (var rep = 1; rep <= s.Reps; rep++)
        {
            var position = 0;
            foreach (var (mode, cb) in s.Arms.OrderBy(_ => order.Next()).ToArray())
            {
                var run = $"rep{rep}-{mode}{cb}";
                await HoldLock();
                await ApplyDelay(s, s.DelayMs); // again before every child: a killed child's `docker start` resets the qdisc
                var result = await RunChild(s, args, run, rep, ++position, mode, cb, amqp);
                results.Add(result);
                var elapsed = Stopwatch.GetElapsedTime(started);
                var eta = elapsed / results.Count * (total - results.Count);
                string Get(string phase, string key) => result.Phases.FirstOrDefault(p => p.Phase == phase)?.M.GetValueOrDefault(key, double.NaN) is { } v ? N(v) : "-";
                Console.WriteLine($"[{results.Count}/{total}] {run}: P1 {Get("P1-warm-drain", "msg_per_s")} msg/s, read p50 {Get("P1-warm-drain", "read_p50_ms")} ms; " +
                    $"P4 lost {Get("P4-backend-kill", "lost")}, recovery {Get("P4-backend-kill", "recovery_s")} s; P5 lost {Get("P5-restart", "lost")}" +
                    $"{(result.Error is null ? "" : " ERROR " + result.Error.Split('\n')[0])} | elapsed {elapsed:hh\\:mm\\:ss}, ETA {eta:hh\\:mm\\:ss}");
                await WriteResults(s, environment, results);
            }
        }
        Console.WriteLine($"Done in {Stopwatch.GetElapsedTime(started):hh\\:mm\\:ss}. Results: {s.Output}");
        if (held is not null) await held.DisposeAsync();
        return results;
    }

    private static async Task<object> PrepareDatabase()
    {
        await using (var root = NpgsqlDataSource.Create(BaseConnection))
            if (await Scalar(root, $"SELECT 1 FROM pg_database WHERE datname = '{Database}'") is null)
                await Sql(root, $"CREATE DATABASE {Database}");
        await using var admin = NpgsqlDataSource.Create(Connection);
        await using (var context = new OutboxDbContext(new DbContextOptionsBuilder<OutboxDbContext>().UseNpgsql(admin).Options))
            await context.Database.MigrateAsync();
        await Sql(admin, "INSERT INTO outbox.outbox_message_types(id, assembly_qualified_type_name) VALUES " +
            string.Join(", ", TypeIds.Skip(1).Select((id, i) => $"({id}, 'E10.{PhaseNames[i + 1]}')")) + " ON CONFLICT DO NOTHING");
        return new
        {
            Version = await Scalar(admin, "SELECT version()"),
            Settings = JsonDocument.Parse((await Scalar(admin, """
                SELECT json_object_agg(name, setting || coalesce(unit, '')) FROM pg_settings WHERE name IN
                ('synchronous_commit','fsync','full_page_writes','wal_level','shared_buffers','max_connections','tcp_keepalives_idle',
                 'idle_in_transaction_session_timeout','idle_session_timeout','autovacuum','max_wal_size','checkpoint_timeout')
                """))!).RootElement,
        };
    }

    private static async Task<Dictionary<string, object?>> CaptureEnvironment(Settings s, object postgres, string rabbitId)
    {
        async Task<string> Try(params string[] command) { try { return await Exec(command[0], command[1..]); } catch (Exception ex) { return "unavailable: " + ex.Message; } }
        var defaults = new OutboxOptions();
        return new Dictionary<string, object?>
        {
            ["utc"] = DateTimeOffset.UtcNow, ["cpu"] = CpuModel(), ["logicalCores"] = Environment.ProcessorCount,
            ["os"] = System.Runtime.InteropServices.RuntimeInformation.OSDescription, ["runtime"] = Environment.Version.ToString(),
            ["npgsql"] = typeof(NpgsqlConnection).Assembly.GetName().Version?.ToString(),
            ["docker"] = await Try("docker", "info", "--format", "{{.ServerVersion}} {{.OperatingSystem}} ncpu={{.NCPU}} mem={{.MemTotal}}"),
            ["postgresContainer"] = await Try("docker", "inspect", "--format", "{{.Name}} {{.Config.Image}} NanoCpus={{.HostConfig.NanoCpus}} Memory={{.HostConfig.Memory}}", s.PgContainer),
            ["rabbitContainer"] = await Try("docker", "inspect", "--format", "{{.Name}} {{.Config.Image}}", rabbitId),
            ["postgres"] = postgres,
            ["gitHead"] = await Try("git", "-C", SourceDir(), "rev-parse", "HEAD"),
            ["gitDirtyFiles"] = (await Try("git", "-C", SourceDir(), "status", "--porcelain")).Split('\n', StringSplitOptions.RemoveEmptyEntries).Length,
            ["database"] = Database,
            ["dbDelay"] = s.DelayMs == 0 ? "none" : $"tc netem delay {F(2 * s.DelayMs)}ms on {s.PgContainer} eth0 (replies), i.e. {F(s.DelayMs)} ms one way, +{F(2 * s.DelayMs)} ms per round trip",
            ["select1RoundTripP50Ms"] = await RoundTripP50(),
            ["settings"] = s with { Arms = [] },
            ["arms"] = string.Join(",", s.Arms.Select(a => $"{a.Mode}:{a.Cb}")),
            ["armOrder"] = "shuffled per repetition with one Random(42)",
            ["outboxOptions"] = new
            {
                BatchSize = 100, ConcurrentBatches = "per arm", defaults.PublishParallelism,
                PublishBatchTimeout = defaults.PublishBatchTimeout.ToString(), BatchReadTimeout = defaults.BatchReadTimeout.ToString(),
                PollInterval = defaults.PollInterval.ToString(), RetryPollInterval = defaults.RetryPollInterval.ToString(),
                RetryIntervals = string.Join(" ", defaults.RetryIntervals.Select(r => r.ToString())),
            },
            ["dispatchDataSource"] = "UseOutboxDispatchSettings(cb, mode), Application Name e10-dispatch-<pid>; producers use a separate 10-connection source",
            ["rabbitPublisher"] = "RabbitMqOutboxPublisher, confirms, 4 channels, classic durable queue per child, consumer autoAck on its own connection",
        };
    }

    private static async Task<ChildResult> RunChild(Settings s, string[] args, string run, int rep, int order, string mode, int cb, string amqp)
    {
        var exe = Environment.ProcessPath!;
        var psi = new ProcessStartInfo(exe) { UseShellExecute = false };
        if (Path.GetFileNameWithoutExtension(exe).Equals("dotnet", StringComparison.OrdinalIgnoreCase)) psi.ArgumentList.Add(typeof(Program).Assembly.Location);
        // Child-specific values first: Arg() takes the first occurrence.
        foreach (var a in new[] { "--child", "--run", run, "--rep", $"{rep}", "--order", $"{order}", "--mode", mode, "--cb", $"{cb}", "--amqp", amqp, "--output", s.Output, "--db-delay-ms", F(s.DelayMs) })
            psi.ArgumentList.Add(a);
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var child = Process.Start(psi)!;
        // Every wait in the child is bounded (worst case ~970 s + idle + trickle); this only catches a hang. raw/<run>.json is
        // rewritten after every phase, so a killed child keeps the phases it finished.
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10 * 120 + s.IdleSeconds + s.TrickleSeconds + 300));
        try { await child.WaitForExitAsync(deadline.Token); }
        catch (OperationCanceledException)
        {
            child.Kill(entireProcessTree: true);
            // A child killed during P5 must not leave the server down.
            if (s.Restart) try { await Exec("docker", "start", s.PgContainer); } catch (InvalidOperationException) { }
        }
        var file = Path.Combine(s.Output, "raw", run + ".json");
        return File.Exists(file)
            ? JsonSerializer.Deserialize<ChildResult>(await File.ReadAllTextAsync(file), Json)!
            : new ChildResult(run, rep, order, mode, cb, [], $"child exited {(child.HasExited ? child.ExitCode : -1)} without a result");
    }

    // ---------------------------------------------------------------- child process (one arm, every phase)

    private static async Task<ChildResult> Child(Settings s, string run, int rep, int order, string mode, int cb, string amqp)
    {
        var phases = new List<PhaseResult>();
        var connections = mode == "lanes" ? OutboxDispatchConnections.Lanes : OutboxDispatchConnections.Pooled;
        var dispatchApp = $"e10-dispatch-{Environment.ProcessId}";
        var childStart = Stopwatch.GetTimestamp();
        string? error = null;

        MessageTypeHelper.Add(TypeIds[2], typeof(Trickle));
        MessageTypeHelper.Add(TypeIds[3], typeof(IdleBurst));
        MessageTypeHelper.Add(TypeIds[4], typeof(KillBurst));
        MessageTypeHelper.Add(TypeIds[5], typeof(RestartBurst));

        await using var admin = Source("e10-observer", 3);
        await using var producer = Source("e10-producer", 10);
        var dispatchBuilder = new NpgsqlDataSourceBuilder(Connection);
        dispatchBuilder.ConnectionStringBuilder.ApplicationName = dispatchApp; // kept by UseOutboxDispatchSettings
        await using var dispatch = dispatchBuilder.UseOutboxDispatchSettings(cb, connections).Build();
        async Task NoOtherDispatcher()
        {
            var others = await Count(admin, "", "count(*)", $"pg_stat_activity WHERE application_name LIKE 'e10-dispatch-%' AND application_name <> '{dispatchApp}'");
            if (others > 0) ThrowHelper.ThrowInvalidOperationException($"{others} sessions of another e10 dispatcher are connected; its rows and ours would mix.");
        }
        await NoOtherDispatcher();
        await Sql(admin, "TRUNCATE outbox.outbox_messages, outbox.inbox_messages");

        // Consumer on its own connection: first receive time per id, duplicates counted by id.
        var factory = new ConnectionFactory { Uri = new Uri(amqp) };
        await using var consumeConnection = await factory.CreateConnectionAsync("e10-consumer");
        await using var consumeChannel = await consumeConnection.CreateChannelAsync();
        var queue = (await consumeChannel.QueueDeclareAsync("e10-" + Guid.NewGuid().ToString("N"), durable: true, exclusive: false, autoDelete: false)).QueueName;
        var receipts = new Dictionary<string, Phase>
        {
            [$"{TypeIds[1]}"] = new(s.Messages), [$"{TypeIds[2]}"] = new(s.TrickleRate * s.TrickleSeconds),
            [$"{TypeIds[3]}"] = new(s.Burst), [$"{TypeIds[4]}"] = new(s.Burst), [$"{TypeIds[5]}"] = new(s.Burst),
        };
        Phase P(int phase) => receipts[$"{TypeIds[phase]}"];
        var consumer = new AsyncEventingBasicConsumer(consumeChannel);
        consumer.ReceivedAsync += (_, delivery) =>
        {
            var now = Stopwatch.GetTimestamp();
            if (delivery.BasicProperties.Type is { } type && receipts.TryGetValue(type, out var phase) && Guid.TryParse(delivery.BasicProperties.MessageId, out var id))
                phase.Add(id, now);
            else Interlocked.Increment(ref Rec.Unmatched[Rec.Phase]);
            return Task.CompletedTask;
        };
        await consumeChannel.BasicConsumeAsync(queue, autoAck: true, consumer);
        await using var publishConnection = await factory.CreateConnectionAsync("e10-publisher");
        await using var publisher = await RabbitMqOutboxPublisher.CreateAsync(publishConnection,
            new RabbitMqOutboxPublisherOptions { RoutingKey = queue, ContentType = "application/json" });

        var services = new ServiceCollection();
        services.AddLogging(b => b.SetMinimumLevel(LogLevel.Warning).AddProvider(new WarningCounter()));
        services.AddSingleton<IOutboxSerializer>(new SystemTextJsonOutboxSerializer(new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        services.AddSingleton<IOutboxPublisher>(publisher);
        services.AddNpgsqlOutboxServices(producer, dispatchDataSource: dispatch, connections: connections);
        // The library's own store for this mode (same constructor, data source and lane count as AddNpgsqlOutboxServices builds),
        // wrapped so every read, save and dispose is timed. Replaces the registration above; both arms pay the same wrapper.
        services.Replace(ServiceDescriptor.Singleton<IOutboxStore>(sp => new TimedStore(connections == OutboxDispatchConnections.Lanes
            ? new NpgsqlLaneOutboxStore(dispatch, sp.GetRequiredService<IOptions<OutboxOptions>>().Value.ConcurrentBatches + 1) { Completion = OutboxCompletion.MarkProcessed }
            : new NpgsqlPooledOutboxStore(dispatch) { Completion = OutboxCompletion.MarkProcessed }))); // MarkProcessed was the default when this ran; pinned so reruns measure the same.
        services.AddOutboxProcessorBackgroundService();
        services.Configure<OutboxOptions>(o =>
        {
            o.BatchSize = 100;
            o.ConcurrentBatches = cb;
        });
        await using var provider = services.BuildServiceProvider();
        var units = provider.GetRequiredService<IOutboxUnitOfWorkProvider>();
        var workers = provider.GetServices<IHostedService>().ToArray();
        var text = new string('x', Math.Max(0, s.Payload - 64)); // the JSON envelope and id make up the rest of the payload

        // 1 Hz pg_stat_activity of the dispatch sessions.
        var timeseries = new StringBuilder();
        using var stopSampler = new CancellationTokenSource();
        async Task Sampler()
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
            try
            {
                while (await timer.WaitForNextTickAsync(stopSampler.Token))
                {
                    try
                    {
                        await using var command = admin.CreateCommand("""
                            SELECT count(*)::int, (count(*) FILTER (WHERE state = 'active'))::int, (count(*) FILTER (WHERE state = 'idle'))::int,
                                   (count(*) FILTER (WHERE state LIKE 'idle in transaction%'))::int
                            FROM pg_stat_activity WHERE application_name = $1
                            """);
                        command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = dispatchApp });
                        await using var reader = await command.ExecuteReaderAsync(stopSampler.Token);
                        await reader.ReadAsync(stopSampler.Token);
                        int all = reader.GetInt32(0), active = reader.GetInt32(1), idle = reader.GetInt32(2), idleTx = reader.GetInt32(3);
                        lock (timeseries) timeseries.AppendLine(string.Join(',', run, rep, mode, cb, F(Stopwatch.GetElapsedTime(childStart).TotalSeconds),
                            PhaseNames[Rec.Phase], all, active, idle, idleTx, all - active - idle - idleTx));
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        // The server is down (P5) or the observer connection broke: record the gap.
                        lock (timeseries) timeseries.AppendLine(string.Join(',', run, rep, mode, cb, F(Stopwatch.GetElapsedTime(childStart).TotalSeconds), PhaseNames[Rec.Phase], "", "", "", "", ""));
                    }
                }
            }
            catch (OperationCanceledException) { }
        }
        var sampler = Sampler();

        // After every phase: the result so far (marked incomplete until the end) and the timeseries, so a killed child keeps them.
        async Task Flush(bool final)
        {
            string chunk;
            lock (timeseries) { chunk = timeseries.ToString(); timeseries.Clear(); }
            await File.AppendAllTextAsync(Path.Combine(s.Output, "timeseries.csv"), chunk);
            if (!final)
                await File.WriteAllTextAsync(Path.Combine(s.Output, "raw", run + ".json"), JsonSerializer.Serialize(
                    new ChildResult(run, rep, order, mode, cb, phases, error ?? "incomplete: the child stopped before its last phase"), Json));
        }

        // One unit of work holding the whole burst. Retried until the server takes it (bounded); a unique violation means an
        // earlier attempt whose reply was lost did commit.
        async Task<(long CommitStart, long Committed, int Attempts, bool Uncertain, bool Failed)> Burst<T>(int count, Phase phase) where T : Event, new()
        {
            var events = Enumerable.Range(0, count).Select(_ => new T { OutboxMessageId = Guid.CreateVersion7(), Text = text }).ToArray();
            foreach (var e in events) phase.Sent.TryAdd(e.OutboxMessageId, 0);
            var first = Stopwatch.GetTimestamp();
            for (var attempt = 1; ; attempt++)
            {
                var start = Stopwatch.GetTimestamp();
                try
                {
                    await using var unit = await units.CreateUnitOfWorkAsync();
                    foreach (var e in events) unit.AddOutboxMessage(e);
                    await unit.CommitAsync();
                    return (start, Stopwatch.GetTimestamp(), attempt, false, false);
                }
                catch (Exception ex) when (ex is PostgresException { SqlState: "23505" } || ex.InnerException is PostgresException { SqlState: "23505" })
                {
                    // An earlier attempt committed and only its reply was lost; its rows may have been claimed long before now,
                    // so the clock starts at the first attempt (an upper bound on recovery).
                    Console.WriteLine($"  {run}: burst attempt {attempt} hit a unique violation, so an earlier attempt committed");
                    return (first, first, attempt, true, false);
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"  {run}: producer retry {attempt}: {ex.GetType().Name}: {ex.Message.Split('\n')[0]}");
                    if (Stopwatch.GetElapsedTime(first) >= PhaseTimeout) return (first, Stopwatch.GetTimestamp(), attempt, false, true);
                    await Task.Delay(250);
                }
            }
        }

        async Task<bool> WaitPending() => await WaitUntil(async () =>
            await Count(admin, "processed_on_utc IS NULL AND failed_permanently_on_utc IS NULL") == 0, PhaseTimeout);

        // Metrics every phase shares: delivery, store timings in the measured window, exceptions and logs, retries, leftovers.
        async Task Close(int index, long from, long to, bool complete, Dictionary<string, double> m, long committed = 0)
        {
            var phase = P(index);
            m["sent"] = phase.Sent.Count;
            m["received_at_end"] = Volatile.Read(ref phase.Distinct);
            m["timed_out"] = complete ? 0 : 1;
            StoreTimings(m, from, to);
            m["pending_wait_timed_out"] = await WaitPending() ? 0 : 1;
            await Task.Delay(500); // late receipts and duplicates
            m["received"] = Volatile.Read(ref phase.Distinct);
            m["duplicates"] = Volatile.Read(ref phase.Duplicates);
            m["lost"] = phase.Lost(); // sent ids never received
            m["foreign"] = phase.Foreign.Count; // received ids of this phase's type that this child never sent
            m["unmatched_deliveries"] = Interlocked.Exchange(ref Rec.Unmatched[index], 0); // unknown type or unparseable id
            if (committed != 0)
            {
                // All received (possibly after the 60 s window: censored) gives the real time; anything missing counts as the slowest.
                var r = m["lost"] == 0 ? Stopwatch.GetElapsedTime(committed, Volatile.Read(ref phase.LastAt)).TotalSeconds : double.PositiveInfinity;
                m["recovery_censored"] = complete ? 0 : 1;
                m["recovery_anomaly"] = r < 0 ? 1 : 0;
                m["recovery_s"] = r < 0 ? double.NaN : r;
            }
            var type = TypeIds[index];
            m["pending_end"] = await Count(admin, $"type_id = {type} AND processed_on_utc IS NULL");
            m["retry_sum"] = await Count(admin, $"type_id = {type}", "coalesce(sum(retry_count), 0)");
            m["rows_retried"] = await Count(admin, $"type_id = {type} AND retry_count > 0");
            m["dead_lettered"] = await Count(admin, $"type_id = {type} AND failed_permanently_on_utc IS NOT NULL");
            var errors = Rec.Errors.Where(e => e.Key.StartsWith(PhaseNames[index] + "|", StringComparison.Ordinal)).OrderBy(e => e.Key).ToArray();
            m["store_exceptions"] = errors.Where(e => !e.Key.Contains("|log:")).Sum(e => e.Value);
            m["log_warnings"] = errors.Where(e => e.Key.Contains("|log:")).Sum(e => e.Value);
            phases.Add(new PhaseResult(PhaseNames[index], m, string.Join("; ", errors.Select(e => $"{e.Key[(e.Key.IndexOf('|') + 1)..]}={e.Value}"))));
            await Flush(final: false);
        }

        // Burst phases P3, P4, P5: commit -> all received.
        async Task BurstPhase<T>(int index, Dictionary<string, double> m) where T : Event, new()
        {
            var phase = P(index);
            var (commitStart, committed, attempts, uncertain, failed) = await Burst<T>(s.Burst, phase);
            m["producer_attempts"] = attempts;
            m["producer_failed"] = failed ? 1 : 0;
            m["commit_time_uncertain"] = uncertain ? 1 : 0;
            m["commit_ms"] = Ms(committed - commitStart);
            var complete = !failed && await phase.WaitFor(s.Burst, PhaseTimeout);
            var end = complete ? phase.LastAt : Stopwatch.GetTimestamp();
            m["first_read_ms"] = Rec.FirstBatchRead(commitStart);
            await Close(index, commitStart, end, complete, m, committed);
        }

        var statements = false;
        try
        {
            // ---- P1 warm drain: seed, start the host, discard the first Warmup receipts, measure the rest.
            Rec.Phase = 1;
            var p1 = P(1);
            var rtt1 = await RoundTripP50();
            await Seed(admin, TypeIds[1], s.Messages, s.Payload, p1.Sent);
            foreach (var worker in workers) await worker.StartAsync(CancellationToken.None);
            var warmed = await WaitUntil(() => Task.FromResult(Volatile.Read(ref p1.Distinct) >= s.Warmup), PhaseTimeout);
            statements = await PgDiagnostics.ResetStatementsAsync(admin);
            var cpu = Process.GetCurrentProcess().TotalProcessorTime;
            var cpuFrom = Volatile.Read(ref p1.Distinct);
            var complete1 = warmed && await p1.WaitFor(s.Messages, PhaseTimeout);
            var cpuMs = (Process.GetCurrentProcess().TotalProcessorTime - cpu).TotalMilliseconds;
            var cpuTo = Volatile.Read(ref p1.Distinct);
            var m1 = new Dictionary<string, double>();
            var from1 = warmed ? p1.At(s.Warmup - 1) : Stopwatch.GetTimestamp();
            var to1 = p1.At(Math.Min(cpuTo, s.Messages) - 1);
            m1["warmup_discarded"] = s.Warmup;
            m1["select1_p50_ms"] = rtt1;
            m1["msg_per_s"] = warmed && to1 > from1 ? (Math.Min(cpuTo, s.Messages) - s.Warmup) / Stopwatch.GetElapsedTime(from1, to1).TotalSeconds : double.NaN;
            m1["drain_s"] = warmed ? Stopwatch.GetElapsedTime(from1, to1).TotalSeconds : double.NaN;
            m1["cpu_ms_per_msg"] = cpuTo > cpuFrom ? cpuMs / (cpuTo - cpuFrom) : double.NaN;
            await Close(1, from1, to1, complete1, m1);

            // ---- P2 trickle: open loop at a fixed schedule; latency from the intended send time (no coordinated omission).
            Rec.Phase = 2;
            var p2 = P(2);
            var m2 = new Dictionary<string, double>();
            var planned = s.TrickleRate * s.TrickleSeconds;
            var intended = new ConcurrentDictionary<Guid, long>();
            var committedAt = new ConcurrentDictionary<Guid, long>();
            var failures = 0;
            long lagMax = 0;
            async Task ProduceOne(long intendedAt)
            {
                var e = new Trickle { OutboxMessageId = Guid.CreateVersion7(), Text = text };
                intended[e.OutboxMessageId] = intendedAt;
                p2.Sent.TryAdd(e.OutboxMessageId, 0);
                try
                {
                    await using var unit = await units.CreateUnitOfWorkAsync();
                    unit.AddOutboxMessage(e);
                    await unit.CommitAsync();
                    committedAt[e.OutboxMessageId] = Stopwatch.GetTimestamp();
                }
                catch (Exception ex)
                {
                    Interlocked.Increment(ref failures);
                    intended.TryRemove(e.OutboxMessageId, out _);
                    p2.Sent.TryRemove(e.OutboxMessageId, out _);
                    Console.WriteLine($"  {run}: trickle send failed: {ex.Message.Split('\n')[0]}");
                }
            }
            var from2 = Stopwatch.GetTimestamp();
            var sends = new List<Task>(planned);
            // ponytail: Task.Delay(1) ticks at ~15.6 ms on Windows, so sends leave in small bursts; latency counts from the intended time.
            for (var issued = 0; issued < planned;)
            {
                var due = Math.Min(planned, (int)(Stopwatch.GetElapsedTime(from2).TotalSeconds * s.TrickleRate) + 1);
                for (; issued < due; issued++)
                {
                    var at = from2 + (long)((double)issued * Stopwatch.Frequency / s.TrickleRate);
                    lagMax = Math.Max(lagMax, Stopwatch.GetTimestamp() - at);
                    sends.Add(ProduceOne(at));
                }
                await Task.Delay(1);
            }
            await Task.WhenAll(sends);
            var sent2 = planned - failures;
            var complete2 = await p2.WaitFor(sent2, PhaseTimeout);
            var to2 = complete2 ? p2.LastAt : Stopwatch.GetTimestamp();
            // A message not received within the phase counts as infinitely late, so p99/max cannot hide it.
            var e2e = intended.Select(x => p2.First.TryGetValue(x.Key, out var r) ? Ms(r - x.Value) : double.PositiveInfinity).ToArray();
            var c2r = committedAt.Select(x => p2.First.TryGetValue(x.Key, out var r) ? Ms(r - x.Value) : double.PositiveInfinity).ToArray();
            m2["e2e_n"] = e2e.Count(double.IsFinite);
            m2["produce_failures"] = failures;
            m2["schedule_lag_max_ms"] = Ms(lagMax);
            m2["e2e_p50_ms"] = Pct(e2e, .50); m2["e2e_p99_ms"] = Pct(e2e, .99); m2["e2e_max_ms"] = Pct(e2e, 1);
            m2["commit_to_receive_p50_ms"] = Pct(c2r, .50); m2["commit_to_receive_p99_ms"] = Pct(c2r, .99); m2["commit_to_receive_max_ms"] = Pct(c2r, 1);
            await Close(2, from2, to2, complete2, m2);

            // ---- P3 idle longer than Keepalive (30 s), then one burst.
            Rec.Phase = 3;
            await Task.Delay(TimeSpan.FromSeconds(s.IdleSeconds));
            await BurstPhase<IdleBurst>(3, new Dictionary<string, double> { ["idle_s"] = s.IdleSeconds });

            // ---- P4 terminate every dispatch backend while the dispatcher is idle, then one burst.
            Rec.Phase = 4;
            var m4 = new Dictionary<string, double>
            {
                ["dispatch_backends"] = await Count(admin, "", "count(*)", $"pg_stat_activity WHERE application_name = '{dispatchApp}'"),
                ["killed"] = await Count(admin, "", "count(*) FILTER (WHERE pg_terminate_backend(pid))", $"pg_stat_activity WHERE application_name = '{dispatchApp}'"),
            };
            await BurstPhase<KillBurst>(4, m4);

            // ---- P5 restart the PostgreSQL container, wait for a fresh connection, then one burst.
            if (s.Restart)
            {
                Rec.Phase = 5;
                var m5 = new Dictionary<string, double> { ["dispatch_backends"] = await Count(admin, "", "count(*)", $"pg_stat_activity WHERE application_name = '{dispatchApp}'") };
                var restartStart = Stopwatch.GetTimestamp();
                await Exec("docker", "restart", s.PgContainer);
                m5["docker_restart_s"] = Stopwatch.GetElapsedTime(restartStart).TotalSeconds;
                var up = await WaitUntil(async () =>
                {
                    await using var probe = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(Connection) { Pooling = false, Timeout = 2 }.ConnectionString);
                    await probe.OpenAsync();
                    return true;
                }, TimeSpan.FromSeconds(120));
                m5["server_up_s"] = up ? Stopwatch.GetElapsedTime(restartStart).TotalSeconds : double.NaN;
                await ApplyDelay(s, s.DelayMs); // the restart gave the container a fresh network namespace without the qdisc
                m5["select1_p50_ms"] = await RoundTripP50();
                admin.Clear(); // the observer's own connections died with the server; the dispatch source is left to recover on its own
                await NoOtherDispatcher(); // the orchestrator's run lock died with the server too
                await BurstPhase<RestartBurst>(5, m5);
            }
        }
        catch (Exception ex) { error = ex.ToString(); Console.WriteLine($"  {run}: {ex.GetType().Name}: {ex.Message.Split('\n')[0]}"); }
        finally
        {
            foreach (var worker in workers) try { await worker.StopAsync(CancellationToken.None); } catch (Exception) { }
            await stopSampler.CancelAsync();
            await sampler;
            try { await consumeChannel.QueueDeleteAsync(queue); } catch (Exception) { }
        }
        try
        {
            await PgDiagnostics.DumpStatementsAsync(admin, statements, Path.Combine(s.Output, "statements.csv"), run);
            await PgDiagnostics.DumpRelationsAsync(admin, Path.Combine(s.Output, "relations.csv"), run, "outbox");
        }
        catch (Exception ex) { error ??= "diagnostics: " + ex.Message; }
        await Flush(final: true);
        return new ChildResult(run, rep, order, mode, cb, phases, error);
    }

    /// <summary>Same rows for every arm: one INSERT, distinct id times in insertion order.</summary>
    private static async Task Seed(NpgsqlDataSource source, int type, int count, int payload, ConcurrentDictionary<Guid, byte> ids)
    {
        await using var command = source.CreateCommand("""
            INSERT INTO outbox.outbox_messages (id, type_id, content, content_format, content_encoding)
            SELECT (lpad(to_hex(floor(extract(epoch FROM clock_timestamp()) * 1000)::bigint), 12, '0') || substr(replace(gen_random_uuid()::text, '-', ''), 13))::uuid, $1, convert_to('{"t":"' || repeat('x', $2) || '"}', 'UTF8'), 1, 0
            FROM generate_series(1, $3)
            RETURNING id
            """);
        command.Parameters.Add(new NpgsqlParameter<int> { TypedValue = type });
        command.Parameters.Add(new NpgsqlParameter<int> { TypedValue = Math.Max(0, payload - 8) });
        command.Parameters.Add(new NpgsqlParameter<int> { TypedValue = count });
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync()) ids.TryAdd(reader.GetGuid(0), 0);
    }

    private static async Task<double> Count(NpgsqlDataSource source, string where, string what = "count(*)", string from = "outbox.outbox_messages") =>
        double.Parse((await Scalar(source, $"SELECT ({what})::float8 FROM {from}{(where.Length == 0 ? "" : " WHERE " + where)}"))!, CultureInfo.InvariantCulture);

    /// <summary>Store timings from the decorator's samples that started in [from, to].</summary>
    private static void StoreTimings(Dictionary<string, double> m, long from, long to)
    {
        var samples = Rec.Snapshot().Where(x => x.At >= from && x.At <= to).ToArray();
        double[] Of(Func<Sample, bool> f) => samples.Where(f).Select(x => Ms(x.Ticks)).ToArray();
        var reads = Of(x => x.Kind == Rec.Fresh && x.Count > 0);
        var due = Of(x => x.Kind == Rec.Due && x.Count > 0);
        var empty = Of(x => x.Kind is Rec.Fresh or Rec.Due && x.Count == 0);
        var saves = Of(x => x.Kind == Rec.Save);
        var disposes = Of(x => x.Kind == Rec.Dispose);
        m["read_n"] = reads.Length; m["read_p50_ms"] = Pct(reads, .50); m["read_p99_ms"] = Pct(reads, .99); m["read_max_ms"] = Pct(reads, 1);
        m["due_read_n"] = due.Length; m["due_read_p50_ms"] = Pct(due, .50);
        m["empty_read_n"] = empty.Length; m["empty_read_p50_ms"] = Pct(empty, .50);
        m["save_p50_ms"] = Pct(saves, .50); m["save_p99_ms"] = Pct(saves, .99);
        m["dispose_p50_ms"] = Pct(disposes, .50); m["dispose_p99_ms"] = Pct(disposes, .99);
    }

    // ---------------------------------------------------------------- receipts, timing decorator, log counter

    private sealed class Phase(int expected)
    {
        /// <summary>Ids this child produced for the phase, registered before their commit. Only these count as received.</summary>
        public readonly ConcurrentDictionary<Guid, byte> Sent = new();
        public readonly ConcurrentDictionary<Guid, byte> Foreign = new();
        public readonly ConcurrentDictionary<Guid, long> First = new();
        private readonly long[] _order = new long[expected];
        private readonly TaskCompletionSource _reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _target = int.MaxValue;
        public int Distinct, Duplicates;
        public long LastAt;

        public void Add(Guid id, long now)
        {
            if (!Sent.ContainsKey(id)) { Foreign.TryAdd(id, 0); return; }
            if (!First.TryAdd(id, now)) { Interlocked.Increment(ref Duplicates); return; }
            var n = Interlocked.Increment(ref Distinct);
            if (n <= _order.Length) _order[n - 1] = now;
            Volatile.Write(ref LastAt, now);
            if (n >= Volatile.Read(ref _target)) _reached.TrySetResult();
        }

        public int Lost() => Sent.Keys.Count(id => !First.ContainsKey(id));

        /// <summary>Receive time of the n-th distinct message (0-based).</summary>
        public long At(int index) => index < 0 ? 0 : _order[Math.Min(index, _order.Length - 1)];

        /// <summary>Call once per phase. False on timeout.</summary>
        public async Task<bool> WaitFor(int count, TimeSpan timeout)
        {
            // Full fences on both sides (Interlocked here and in Add), so the last receipt and this call cannot miss each other.
            Interlocked.Exchange(ref _target, count);
            if (Volatile.Read(ref Distinct) >= count) _reached.TrySetResult();
            try { await _reached.Task.WaitAsync(timeout); return true; }
            catch (TimeoutException) { return false; }
        }
    }

    internal readonly record struct Sample(long At, long Ticks, int Count, byte Kind);

    /// <summary>Preallocated sample log the decorator writes into, and the per-phase exception and warning counts.</summary>
    internal static class Rec
    {
        public const byte Fresh = 0, Due = 1, Save = 2, Dispose = 3;
        private static readonly Sample[] Samples = new Sample[1 << 18];
        private static int _count;
        public static volatile int Phase;
        public static readonly ConcurrentDictionary<string, int> Errors = new();
        public static readonly int[] Unmatched = new int[6];

        public static void Add(byte kind, long start, int count)
        {
            var i = Interlocked.Increment(ref _count) - 1;
            if (i < Samples.Length) Samples[i] = new Sample(start, Stopwatch.GetTimestamp() - start, count, kind);
        }

        public static void Count(string what) => Errors.AddOrUpdate($"{PhaseNames[Phase]}|{what}", 1, static (_, v) => v + 1);

        public static void Error(string where, Exception ex) =>
            Count($"{where}:{(ex is PostgresException p ? "PostgresException " + p.SqlState : ex.GetType().Name)}{(ex.InnerException is { } inner ? "/" + inner.GetType().Name : "")}");

        public static Sample[] Snapshot() => Samples[..Math.Min(Volatile.Read(ref _count), Samples.Length)].Where(x => x.At != 0).ToArray();

        /// <summary>The first fresh read that returned rows and ended after <paramref name="after"/>.</summary>
        public static double FirstBatchRead(long after) =>
            Snapshot().Where(x => x.Kind == Fresh && x.Count > 0 && x.At + x.Ticks >= after).Select(x => Ms(x.Ticks)).DefaultIfEmpty(double.NaN).First();
    }

    /// <summary>Times the real store's reads (acquire + claim) and its batches' save and dispose; records exceptions by phase and type.</summary>
    private sealed class TimedStore(NpgsqlOutboxStore inner) : IOutboxStore, IAsyncDisposable
    {
        [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
        [RuntimeAsyncMethodGeneration(false)]
        public async ValueTask<IOutboxReadBatch> ReadBatchAsync(int batchSize, OutboxReadLane lane = OutboxReadLane.Fresh, CancellationToken ct = default)
        {
            var start = Stopwatch.GetTimestamp();
            IOutboxReadBatch batch;
            try { batch = await inner.ReadBatchAsync(batchSize, lane, ct); }
            catch (Exception ex) { Rec.Error(lane == OutboxReadLane.Fresh ? "read-fresh" : "read-due", ex); throw; }
            var count = batch.Messages.Count;
            Rec.Add(lane == OutboxReadLane.Fresh ? Rec.Fresh : Rec.Due, start, count);
            return count == 0 ? batch : new TimedBatch(batch);
        }

        public ValueTask<IReadOnlyList<OutboxDeadLetter>> GetDeadLettersAsync(int limit, CancellationToken ct = default) => inner.GetDeadLettersAsync(limit, ct);
        public ValueTask<int> ReplayAsync(Guid id, CancellationToken ct = default) => inner.ReplayAsync(id, ct);

        public async ValueTask<OutboxBacklog> GetBacklogAsync(CancellationToken ct = default)
        {
            try { return await inner.GetBacklogAsync(ct); }
            catch (Exception ex) { Rec.Error("oldest-pending", ex); throw; }
        }

        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }

    private sealed class TimedBatch(IOutboxReadBatch inner) : IOutboxReadBatch
    {
        public IReadOnlyList<OutboxStoredMessage> Messages => inner.Messages;

        [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
        [RuntimeAsyncMethodGeneration(false)]
        public async ValueTask<OutboxSavedOutcomes> SaveAsync(ReadOnlyMemory<Guid> confirmed, ReadOnlyMemory<OutboxRetry> failures,
            CancellationToken ct = default)
        {
            var start = Stopwatch.GetTimestamp();
            try { return await inner.SaveAsync(confirmed, failures, ct); }
            catch (Exception ex) { Rec.Error("save", ex); throw; }
            finally { Rec.Add(Rec.Save, start, confirmed.Length + failures.Length); }
        }

        [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
        [RuntimeAsyncMethodGeneration(false)]
        public async ValueTask DisposeAsync()
        {
            var start = Stopwatch.GetTimestamp();
            try { await inner.DisposeAsync(); }
            catch (Exception ex) { Rec.Error("dispose", ex); throw; }
            finally { Rec.Add(Rec.Dispose, start, 0); }
        }
    }

    /// <summary>Counts warnings and errors the library logs (outages, failed ticks), by phase and event name.</summary>
    private sealed class WarningCounter : ILoggerProvider, ILogger
    {
        public ILogger CreateLogger(string categoryName) => this;
        public void Dispose() { }
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(logLevel)) Rec.Count($"log:{logLevel}:{eventId.Name ?? eventId.Id.ToString(CultureInfo.InvariantCulture)}");
        }
    }

    // ---------------------------------------------------------------- output

    private static readonly string[] FaultPhases = ["P4-backend-kill", "P5-restart"];

    private static int[] Cbs(Settings s)
    {
        var arms = s.Arms.Distinct().ToArray();
        return arms.Select(a => a.Cb).Distinct().Order().Where(cb => arms.Contains(("pooled", cb)) && arms.Contains(("lanes", cb))).ToArray();
    }

    // One entry per run of the arm (null = the run produced no result for the phase), so a missing run is never silently dropped.
    private static PhaseResult?[] RunsOf(List<ChildResult> results, string mode, int cb, string phase) =>
        results.Where(r => r.Mode == mode && r.Cb == cb).Select(r => r.Phases.FirstOrDefault(p => p.Phase == phase)).ToArray();
    private static double G(PhaseResult p, string key) => p.M.GetValueOrDefault(key, double.NaN);
    private static double[] Of(IEnumerable<PhaseResult> runs, string key) => runs.Select(p => G(p, key)).Order().ToArray();

    // Clauses 1a and 1b of the decision rule: [verdict, detail].
    private static string[] DrainMsgPerS(List<ChildResult> results, int cb) => Drain(results, cb, "msg_per_s", (p, l) => l[^1] < p[0] ? "FAIL" : "PASS");
    private static string[] DrainReadP50(List<ChildResult> results, int cb) =>
        Drain(results, cb, "read_p50_ms", (p, l) => l[^1] < p[0] ? "PASS" : l[0] > p[^1] ? "FAIL" : "insufficient (ranges overlap)");

    // P1: every run of both arms must be present and complete, else the clause is insufficient.
    private static string[] Drain(List<ChildResult> results, int cb, string key, Func<double[], double[], string> rule)
    {
        var (pr, lr) = (RunsOf(results, "pooled", cb, "P1-warm-drain"), RunsOf(results, "lanes", cb, "P1-warm-drain"));
        var all = pr.Concat(lr).ToArray();
        var (missing, timedOut) = (all.Count(p => p is null), all.Count(p => p is not null && G(p, "timed_out") != 0));
        double[] Ok(PhaseResult?[] runs) => Of(runs.OfType<PhaseResult>().Where(p => G(p, "timed_out") == 0 && !double.IsNaN(G(p, key))), key);
        var (p, l) = (Ok(pr), Ok(lr));
        var verdict = p.Length < pr.Length || l.Length < lr.Length || p.Length == 0 || l.Length == 0
            ? $"insufficient ({missing} missing, {timedOut} timed out, of {all.Length})" : rule(p, l);
        return [verdict, $"pooled {Cell(p)} vs lanes {Cell(l)}"];
    }

    /// <summary>summary.md across the sweep: per delay and arm the P1 drain, the measured round trip, the per-rep ratios and the 1a+1b verdict.</summary>
    private static async Task WriteSweepSummary(Settings s, List<(double Delay, List<ChildResult> Results)> sweep)
    {
        var md = new StringBuilder();
        md.AppendLine("# E10 latency sweep: Pooled vs Lanes by database round trip").AppendLine();
        md.AppendLine($"Generated {DateTimeOffset.UtcNow:yyyy-MM-dd HH:mm} UTC{(s.Smoke ? " (--smoke: not a measurement)" : "")}. Delays (one way, ms): {string.Join(", ", s.Delays.Select(F))}; " +
            $"{s.Reps} repetition(s) per arm and delay; each delay's full results are in `delay-<d>ms/results.md`.").AppendLine();
        md.AppendLine("Delay = `tc netem` on the PostgreSQL container's replies, set to 2x the one-way value, so each request-reply round trip grows by 2x the one-way delay. " +
            "SELECT 1 p50 is measured at the start of every child (200 prepared round trips on one connection). Cells: median [min-max] over runs. " +
            "Ratios are lanes / pooled for the same repetition and ConcurrentBatches, one per repetition: msg/s above 1 and read p50 below 1 favour Lanes.").AppendLine();
        md.AppendLine("Rule (E10 clauses 1a and 1b): Lanes helps at a delay when its P1 read p50 is lower with non-overlapping min-max ranges and its drain msg/s is not lower " +
            "(lanes max not below pooled min). The fault clauses (2a-2c) are in each delay's results.md and are not part of this line.").AppendLine();
        md.AppendLine("| one-way delay ms | cb | SELECT 1 p50 ms | pooled msg/s | lanes msg/s | pooled read p50 ms | lanes read p50 ms | msg/s ratio per rep | read p50 ratio per rep | 1a | 1b |");
        md.AppendLine("|---|---|---|---|---|---|---|---|---|---|---|");
        var verdicts = new SortedDictionary<int, List<(double Delay, Row State)>>();
        foreach (var (delay, results) in sweep)
            foreach (var cb in Cbs(s))
            {
                PhaseResult[] Ok(string mode) => RunsOf(results, mode, cb, "P1-warm-drain").OfType<PhaseResult>().ToArray();
                var (pooled, lanes) = (Ok("pooled"), Ok("lanes"));
                PhaseResult? P1Of(string mode, int rep) => results.FirstOrDefault(r => r.Mode == mode && r.Cb == cb && r.Rep == rep)?.Phases.FirstOrDefault(p => p.Phase == "P1-warm-drain");
                // '-' when a run is missing, timed out or has no finite value: a ratio of a partial drain is not comparable.
                bool Usable(PhaseResult? p, string key) => p is not null && G(p, "timed_out") == 0 && double.IsFinite(G(p, key));
                string Ratios(string key) => string.Join(", ", Enumerable.Range(1, s.Reps).Select(rep =>
                    P1Of("lanes", rep) is var l && P1Of("pooled", rep) is var p && Usable(l, key) && Usable(p, key) && double.IsFinite(G(l!, key) / G(p!, key))
                        ? (G(l!, key) / G(p!, key)).ToString("0.00", CultureInfo.InvariantCulture) : "-"));
                var (a, b) = (DrainMsgPerS(results, cb)[0], DrainReadP50(results, cb)[0]);
                if (!verdicts.TryGetValue(cb, out var list)) verdicts[cb] = list = [];
                // Overlapping read ranges mean the rule is not met at this delay (a measured answer), not missing data.
                list.Add((delay, a == "PASS" && b == "PASS" ? Row.Pass
                    : a == "FAIL" || b == "FAIL" || b.StartsWith("insufficient (ranges overlap)", StringComparison.Ordinal) ? Row.Fail : Row.Insufficient));
                md.AppendLine($"| {F(delay)} | {cb} | {Cell(Of(pooled.Concat(lanes), "select1_p50_ms").Where(double.IsFinite).ToArray())} | {Cell(Of(pooled, "msg_per_s"))} | {Cell(Of(lanes, "msg_per_s"))} | " +
                    $"{Cell(Of(pooled, "read_p50_ms"))} | {Cell(Of(lanes, "read_p50_ms"))} | {Ratios("msg_per_s")} | {Ratios("read_p50_ms")} | {a} | {b} |");
            }
        md.AppendLine();
        foreach (var (cb, list) in verdicts)
            md.AppendLine($"- ConcurrentBatches {cb}: " + HelpsFrom(list) switch
            {
                (_, { } at) => $"**undecided: insufficient data at {F(at)} ms** one way (every larger delay passed; this one could move the answer).",
                ({ } from, _) => $"**Lanes helps from {F(from)} ms one way on** (the rule holds at that delay and at every larger one in the sweep).",
                _ => "**no delay in the sweep met the rule**.",
            });
        md.AppendLine().AppendLine("Limits: one host; netem itself adds no jitter, but the Docker Desktop VM's virtual network and timer granularity add their own; " +
            $"{s.Reps} run(s) per arm and delay show spread, not a distribution. RabbitMQ stays on localhost. Delays beyond the sweep are not measured.");
        await File.WriteAllTextAsync(Path.Combine(s.Output, "summary.md"), md.ToString());
    }

    private static async Task WriteResults(Settings s, Dictionary<string, object?> environment, List<ChildResult> results)
    {
        var keys = results.SelectMany(r => r.Phases).SelectMany(p => p.M.Keys).Distinct().ToArray();
        var csv = new StringBuilder("run,rep,order,mode,cb,phase," + string.Join(',', keys) + ",errors,child_error\n");
        foreach (var r in results)
        {
            foreach (var p in r.Phases)
                csv.AppendLine($"{r.Run},{r.Rep},{r.Order},{r.Mode},{r.Cb},{p.Phase}," + string.Join(',', keys.Select(k => F(p.M.GetValueOrDefault(k, double.NaN)))) +
                    $",{Quote(p.Errors)},{Quote(r.Error?.Split('\n')[0] ?? "")}");
            if (r.Phases.Count == 0) csv.AppendLine($"{r.Run},{r.Rep},{r.Order},{r.Mode},{r.Cb},," + new string(',', keys.Length) + "," + Quote(r.Error ?? ""));
        }
        await File.WriteAllTextAsync(Path.Combine(s.Output, "runs.csv"), csv.ToString());

        double[] Values(string mode, int cb, string phase, string key) => results.Where(r => r.Mode == mode && r.Cb == cb)
            .SelectMany(r => r.Phases.Where(p => p.Phase == phase)).Select(p => p.M.GetValueOrDefault(key, double.NaN))
            .Where(v => !double.IsNaN(v)).Order().ToArray();

        var md = new StringBuilder();
        md.AppendLine("# E10: pooled vs lane dispatch connections, end to end").AppendLine();
        md.AppendLine($"Generated {DateTimeOffset.UtcNow:yyyy-MM-dd HH:mm} UTC by `dotnet run -c Release --project benchmarks/Experiments/e10-pooled-vs-lanes`{(s.Smoke ? " (--smoke: not a measurement)" : "")}.").AppendLine();
        md.AppendLine("## Environment").AppendLine();
        foreach (var key in new[] { "cpu", "logicalCores", "os", "runtime", "npgsql", "docker", "postgresContainer", "gitHead", "gitDirtyFiles", "database", "dbDelay", "select1RoundTripP50Ms", "arms", "armOrder" })
            md.AppendLine($"- {key}: `{environment.GetValueOrDefault(key)}`");
        md.AppendLine($"- postgres: `{JsonSerializer.Serialize(environment.GetValueOrDefault("postgres"))}`");
        md.AppendLine($"- outbox options: `{JsonSerializer.Serialize(environment.GetValueOrDefault("outboxOptions"))}`").AppendLine();

        md.AppendLine("## Method").AppendLine();
        md.AppendLine("- Arms: mode {pooled, lanes} x ConcurrentBatches; batch 100, library-default PublishParallelism and PublishBatchTimeout. " +
            $"{s.Reps} repetitions, every run a fresh process, arm order shuffled per repetition (Random(42)).");
        md.AppendLine("- Dispatch has its own data source built with `UseOutboxDispatchSettings(cb, mode)` and a per-process Application Name; the store is the library's " +
            "`NpgsqlPooledOutboxStore` or `NpgsqlLaneOutboxStore` (lanes = cb + 1) registered through `AddNpgsqlOutboxServices(connections: mode)`, then wrapped " +
            "in a timing decorator (both arms). Producers use a separate source and the library's Npgsql unit of work.");
        md.AppendLine("- Read = `ReadBatchAsync` (acquire + claim) of the fresh lane that returned rows; empty reads (idle polls) and due-lane reads are reported apart. " +
            "Save and dispose are the returned batch's `SaveAsync` and `DisposeAsync`. Stopwatch timestamps.");
        md.AppendLine($"- P1 warm drain: {s.Messages} x {s.Payload} B seeded, host started, first {s.Warmup} receipts discarded; msg/s from the {s.Warmup}th receipt to the last; " +
            "CPU ms/msg is whole-process TotalProcessorTime over the messages received meanwhile.");
        md.AppendLine($"- P2 trickle: open loop at {s.TrickleRate} msg/s for {s.TrickleSeconds} s, one unit of work per message; e2e latency from the intended send time to first receipt.");
        md.AppendLine($"- P3: {s.IdleSeconds} s with no messages, then a {s.Burst}-message burst in one commit; first_read_ms is the first fresh read with rows ending after the commit started.");
        md.AppendLine($"- P4: `pg_terminate_backend` of every dispatch backend while idle, then a {s.Burst}-message burst. P5: `docker restart {s.PgContainer}`, wait for a fresh connection, " +
            $"then a {s.Burst}-message burst{(s.Restart ? "" : " (skipped in this run: --no-restart)")}. recovery_s = burst commit (first attempt if a lost reply made it uncertain) to last receipt of a sent id.");
        md.AppendLine("- Each phase ends when all its messages arrive or 60 s pass (timed_out); then the harness waits for pending = 0 (pending_wait_timed_out). " +
            "Only ids this child produced count: lost = sent ids never received after that wait, foreign = received ids of the phase's type it never sent, " +
            "unmatched_deliveries = unknown type or id; duplicates are repeated ids; retry_sum = sum(retry_count) on the phase's rows. " +
            "P2 messages not received count as +inf latency (e2e_n = how many arrived). A run lock (advisory lock on the database) keeps a second harness out.");
        md.AppendLine("- Cells: median [min-max] over runs. Every row is in runs.csv; dispatch sessions at 1 Hz in timeseries.csv; pg_stat_statements (reset at the start of P1's " +
            "measured window) in statements.csv; index and TOAST state at run end in relations.csv.").AppendLine();

        var armList = s.Arms.Distinct().OrderBy(a => a.Cb).ThenBy(a => a.Mode).ToArray();
        foreach (var phase in PhaseNames.Skip(1))
        {
            var phaseKeys = results.SelectMany(r => r.Phases.Where(p => p.Phase == phase)).SelectMany(p => p.M.Keys).Distinct().ToArray();
            if (phaseKeys.Length == 0) continue;
            md.AppendLine($"## {phase}").AppendLine();
            md.AppendLine("| metric | " + string.Join(" | ", armList.Select(a => $"{a.Mode}:{a.Cb} (n={results.Count(r => r.Mode == a.Mode && r.Cb == a.Cb && r.Phases.Any(p => p.Phase == phase))})")) + " |");
            md.AppendLine("|---|" + string.Concat(armList.Select(_ => "---|")));
            foreach (var key in phaseKeys) md.AppendLine($"| {key} | " + string.Join(" | ", armList.Select(a => Cell(Values(a.Mode, a.Cb, phase, key)))) + " |");
            var errors = results.SelectMany(r => r.Phases.Where(p => p.Phase == phase && p.Errors.Length > 0).Select(p => $"- {r.Run}: {p.Errors}")).ToArray();
            if (errors.Length > 0) md.AppendLine().AppendLine("Store exceptions and library warnings:").AppendLine().AppendLine(string.Join('\n', errors));
            md.AppendLine();
        }

        md.AppendLine("## Verdict (decision rule applied mechanically)").AppendLine();
        md.AppendLine("Clauses: (1a) P1 msg/s not worse: PASS unless the lanes max is below the pooled min. (1b) P1 read p50 lower with non-overlapping ranges: " +
            "PASS if lanes max < pooled min, FAIL if lanes min > pooled max, otherwise insufficient; 1a and 1b are insufficient if any P1 run is missing or timed out. " +
            "Per fault phase: (2a) lanes lose nothing: every lanes run has a result with lost = 0, foreign = 0 and pending_end = 0; (2b) retries: mean retry_sum per lanes run <= the pooled mean; " +
            "(2c) recovery: lanes median recovery_s <= 2x the pooled median, where a run that never received everything counts as +inf (a lanes one FAILs) and a run complete only " +
            "after the 60 s window keeps its real time. A lanes run without a result FAILs 2a and 2c. " +
            "A fault phase that did not run counts as insufficient. Switch only if every clause passes for every ConcurrentBatches value.").AppendLine();
        md.AppendLine("| cb | 1a drain msg/s | 1b read p50 | 2a P4 lost | 2b P4 retries | 2c P4 recovery | 2a P5 lost | 2b P5 retries | 2c P5 recovery | verdict |");
        md.AppendLine("|---|---|---|---|---|---|---|---|---|---|");
        var allPass = true;
        var cbs = Cbs(s);
        PhaseResult?[] Runs(string mode, int cb, string phase) => RunsOf(results, mode, cb, phase);
        foreach (var cb in cbs)
        {
            var cells = new List<string[]> { DrainMsgPerS(results, cb), DrainReadP50(results, cb) };
            foreach (var fault in FaultPhases)
            {
                if (fault == "P5-restart" && !s.Restart) { cells.AddRange([["insufficient (not run: --no-restart)", ""], ["insufficient (not run)", ""], ["insufficient (not run)", ""]]); continue; }
                var (pr, lr) = (Runs("pooled", cb, fault), Runs("lanes", cb, fault));
                var (pooled, lanes) = (pr.OfType<PhaseResult>().ToArray(), lr.OfType<PhaseResult>().ToArray());
                var (pMissing, lMissing) = (pr.Length - pooled.Length, lr.Length - lanes.Length);
                var noData = lr.Length == 0 || pr.Length == 0;
                // 2a: a lanes run without a result for this phase (child failed or stopped) counts as losing messages.
                cells.Add([noData ? "insufficient (no data)" : lMissing > 0 ? $"FAIL ({lMissing} lanes run(s) without a result)"
                    : lanes.All(p => G(p, "lost") == 0 && G(p, "foreign") == 0 && G(p, "pending_end") == 0) ? "PASS" : "FAIL",
                    $"lanes lost {Cell(Of(lanes, "lost"))}, foreign {Cell(Of(lanes, "foreign"))}, pending {Cell(Of(lanes, "pending_end"))}"]);
                var (pRetry, lRetry) = (Of(pooled, "retry_sum"), Of(lanes, "retry_sum"));
                cells.Add([noData || pMissing + lMissing > 0 ? $"insufficient ({pMissing + lMissing} run(s) without a result)" : lRetry.Average() <= pRetry.Average() ? "PASS" : "FAIL",
                    $"pooled {Cell(pRetry)} vs lanes {Cell(lRetry)}"]);
                // 2c: recovery_s is the real time even past the 60 s window (censored); +inf when messages never arrived; NaN = anomaly.
                var (pRec, lRec) = (Of(pooled, "recovery_s"), Of(lanes, "recovery_s"));
                var censored = pooled.Concat(lanes).Count(p => G(p, "recovery_censored") == 1);
                cells.Add([noData ? "insufficient (no data)"
                    : lMissing > 0 ? $"FAIL ({lMissing} lanes run(s) without a result)"
                    : lRec.Any(double.IsPositiveInfinity) ? "FAIL (a lanes run never received everything)"
                    : lRec.Any(double.IsNaN) ? "insufficient (lanes recovery anomaly)"
                    : pMissing > 0 || pRec.Any(double.IsNaN) ? "insufficient (pooled runs missing or anomalous)"
                    : Median(lRec) <= 2 * Median(pRec) ? "PASS" : "FAIL",
                    $"pooled {Cell(pRec)} vs lanes {Cell(lRec)}{(censored > 0 ? $" ({censored} run(s) past the 60 s window)" : "")}"]);
            }
            var pass = cells.All(c => c[0] == "PASS");
            allPass &= pass;
            md.AppendLine($"| {cb} | " + string.Join(" | ", cells.Select(c => $"**{c[0]}** {c[1]}")) + $" | **{(pass ? "Lanes qualifies" : "keep Pooled")}** |");
        }
        md.AppendLine().AppendLine(cbs.Length == 0 ? "No ConcurrentBatches value has both arms; no verdict."
            : allPass ? "**Decision: switch the default OutboxDispatchConnections to Lanes.**"
            : "**Decision: keep Pooled as the default and document Lanes as opt-in.**").AppendLine();

        var failed = results.Where(r => r.Error is not null).ToArray();
        if (failed.Length > 0)
        {
            md.AppendLine("## Failed runs").AppendLine();
            foreach (var r in failed) md.AppendLine($"- {r.Run}: {r.Error!.Split('\n')[0]}");
            md.AppendLine();
        }
        md.AppendLine("## Limits").AppendLine();
        md.AppendLine(s.DelayMs == 0
            ? "- One host runs the client, PostgreSQL and RabbitMQ over localhost: no real network latency, so the gain from reusing connections and prepared statements is understated."
            : $"- The database delay is `tc netem` ({F(2 * s.DelayMs)} ms on the server's replies): constant, no jitter, loss or bandwidth limit; RabbitMQ stays on localhost. " +
              "It delays every client of the server, producers and the observer included.");
        md.AppendLine("- Faults are an RST-style backend termination (`pg_terminate_backend`) and a server restart; a silent firewall drop (no RST, only Keepalive notices) is not simulated.");
        md.AppendLine($"- {s.Reps} runs per arm show spread, not a distribution; the non-overlap test is strict for that reason.");
        md.AppendLine("- Windows timer granularity (~15.6 ms) affects sleeps and the trickle schedule (e2e counts from the intended time), not Stopwatch measurements.");
        md.AppendLine("- The idle dispatcher still polls (fresh lane every PollInterval, retry lane every RetryPollInterval), so held lanes are not idle for the whole P3 window.");
        md.AppendLine("- The timing decorator adds one small object per non-empty batch and its timestamps to both arms.");
        await File.WriteAllTextAsync(Path.Combine(s.Output, "results.md"), md.ToString());
    }

    internal enum Row { Pass, Fail, Insufficient }

    /// <summary>
    /// From the largest delay down: From = the smallest delay from which the rule holds at it and at every larger delay, null if
    /// none. An insufficient row met before the first failure blocks the answer (the true start could be at it): UndecidedAt.
    /// </summary>
    internal static (double? From, double? UndecidedAt) HelpsFrom(IEnumerable<(double Delay, Row State)> sweep)
    {
        double? from = null;
        foreach (var (delay, state) in sweep.OrderByDescending(x => x.Delay))
        {
            if (state == Row.Fail) break;
            if (state == Row.Insufficient) return (null, delay);
            from = delay;
        }
        return (from, null);
    }

    private static int SelfTest()
    {
        var failures = 0;
        void Check(string name, (double? From, double? UndecidedAt) actual, double? from, double? undecidedAt = null)
        {
            if (actual == (from, undecidedAt)) return;
            failures++;
            Console.WriteLine($"FAIL {name}: expected {(from, undecidedAt)}, got {actual}");
        }
        const Row P = Row.Pass, X = Row.Fail, I = Row.Insufficient;
        Check("passes from 1 on", HelpsFrom([(0, X), (1, P), (2, P)]), 1);
        Check("unsorted input", HelpsFrom([(2, P), (0, X), (0.5, P)]), 0.5);
        Check("a later failure resets", HelpsFrom([(0, X), (1, P), (2, X)]), null);
        Check("passes everywhere", HelpsFrom([(0, P), (1, P)]), 0);
        Check("never passes", HelpsFrom([(0, X), (1, X)]), null);
        Check("empty sweep", HelpsFrom([]), null);
        Check("insufficient at the top blocks", HelpsFrom([(0, X), (1, P), (2, I)]), null, 2);
        Check("insufficient below passes blocks", HelpsFrom([(0, X), (1, I), (2, P)]), null, 1);
        Check("insufficient at the bottom blocks", HelpsFrom([(0, I), (1, P), (2, P)]), null, 0);
        Check("insufficient below a failure is moot", HelpsFrom([(0, I), (1, X), (2, P)]), 2);
        Check("insufficient below a top failure is moot", HelpsFrom([(0, I), (1, X)]), null);
        Console.WriteLine(failures == 0 ? "self-test: all checks passed" : $"self-test: {failures} check(s) failed");
        return failures == 0 ? 0 : 1;
    }

    // ---------------------------------------------------------------- helpers

    private static double Ms(long ticks) => ticks * 1000.0 / Stopwatch.Frequency;

    private static double Pct(double[] values, double p)
    {
        if (values.Length == 0) return double.NaN;
        Array.Sort(values);
        return values[Math.Clamp((int)Math.Ceiling(p * values.Length) - 1, 0, values.Length - 1)];
    }

    private static double Median(double[] sorted) => sorted.Length == 0 ? double.NaN
        : sorted.Length % 2 == 1 ? sorted[sorted.Length / 2] : (sorted[sorted.Length / 2 - 1] + sorted[sorted.Length / 2]) / 2;

    private static string Cell(double[] sorted) => sorted.Length == 0 ? "-" : sorted.Length == 1 ? N(sorted[0]) : $"{N(Median(sorted))} [{N(sorted[0])}-{N(sorted[^1])}]";
    private static string N(double v) => double.IsNaN(v) ? "-" : Math.Abs(v) >= 100 ? v.ToString("N0", CultureInfo.InvariantCulture) : v.ToString("0.##", CultureInfo.InvariantCulture);
    private static string F(double v) => double.IsNaN(v) ? "" : v.ToString("0.###", CultureInfo.InvariantCulture);
    private static string Quote(string value) => "\"" + value.Replace("\r", " ").Replace("\n", " ").Replace("\"", "'") + "\"";

    private static string CpuModel()
    {
        if (OperatingSystem.IsWindows() && Microsoft.Win32.Registry.GetValue(
                @"HKEY_LOCAL_MACHINE\HARDWARE\DESCRIPTION\System\CentralProcessor\0", "ProcessorNameString", null) is string name)
            return name.Trim();
        if (File.Exists("/proc/cpuinfo") && File.ReadLines("/proc/cpuinfo").FirstOrDefault(l => l.StartsWith("model name", StringComparison.Ordinal)) is { } line)
            return line.Split(':', 2)[1].Trim();
        return Environment.GetEnvironmentVariable("PROCESSOR_IDENTIFIER") ?? "unknown";
    }

    private static NpgsqlDataSource Source(string application, int pool)
    {
        var builder = new NpgsqlDataSourceBuilder(Connection);
        builder.ConnectionStringBuilder.ApplicationName = application;
        builder.ConnectionStringBuilder.MaxPoolSize = pool;
        return builder.Build();
    }

    private static async Task<bool> WaitUntil(Func<Task<bool>> condition, TimeSpan timeout)
    {
        var start = Stopwatch.GetTimestamp();
        while (Stopwatch.GetElapsedTime(start) < timeout)
        {
            try { if (await condition()) return true; }
            catch (Exception) { } // the server may be restarting
            await Task.Delay(50);
        }
        return false;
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

    private static async Task<string?> Scalar(NpgsqlConnection connection, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        return (await command.ExecuteScalarAsync())?.ToString();
    }

    private static Task<string> Exec(string file, params string[] args) => ExecIn(null, file, args);

    /// <summary>Runs a command, with <paramref name="stdin"/> written to its standard input when given; throws on a non-zero exit.</summary>
    private static async Task<string> ExecIn(string? stdin, string file, params string[] args)
    {
        var psi = new ProcessStartInfo(file) { RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = stdin is not null, UseShellExecute = false };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var process = Process.Start(psi)!;
        if (stdin is not null)
        {
            await process.StandardInput.WriteAsync(stdin);
            process.StandardInput.Close();
        }
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        if (process.ExitCode != 0) ThrowHelper.ThrowInvalidOperationException($"{file} {string.Join(' ', args)}: {(await stderr).Trim()}");
        return (await stdout).Trim();
    }
}
