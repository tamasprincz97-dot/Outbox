// E3: publish parallelism sweep. PublishParallelism 4 / 16 / 32 / 64 on the current row-lock dispatcher
// (real OutboxBackgroundService + NpgsqlPooledOutboxStore + RabbitMqOutboxPublisher with confirms). Baseline: p4.
//
//   dotnet run -c Release --project benchmarks/Experiments/e3-parallelism
//   options: --reps 5 --arms 4,16,32,64 --messages 20000 --payload 512 --stall-messages 5000
//            --stall-seconds 10 --publish-timeout 5 --budget-minutes 14 --output <dir>
//            --batch-publish: OutboxOptions.BatchPublish, the publisher's batch path (default: one publish call per message)
//            --completion mark|delete|inline: AddOutboxCompletion(MarkProcessed | DeleteMessage | DeleteInline); default mark,
//            as every run before 2026-12-02
//
// PostgreSQL: the disposable server the other benchmarks use (OUTBOX_COMPARISON_CONNECTION, default 127.0.0.1:55432); outbox.outbox_messages is TRUNCATED.
// RabbitMQ: a Testcontainers rabbitmq:4-alpine started by the orchestrator, because the stall phase runs `docker pause` on it.
// The orchestrator runs every arm in a fresh child process, shuffling the arm order in each repetition.
using CommunityToolkit.Diagnostics;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Experiments.Shared;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using Testcontainers.RabbitMq;
using Princz.Outbox;
using Princz.Outbox.Persistence.EFCore;
using Princz.Outbox.Persistence.Npgsql;
using Princz.Outbox.Transport.RabbitMq;

namespace E3Parallelism;

internal sealed record Settings(int Messages, int Payload, int StallMessages, int StallSeconds, int PublishTimeoutSeconds, bool BatchPublish,
    OutboxCompletion Completion)
{
    /// <summary>--completion mark|delete|inline (default mark: MarkProcessed, as every run before 2026-12-02).</summary>
    internal static OutboxCompletion ParseCompletion(string value) => value switch
    {
        "mark" => OutboxCompletion.MarkProcessed,
        "delete" => OutboxCompletion.DeleteMessage,
        "inline" => OutboxCompletion.DeleteInline,
        _ => throw new ArgumentException("--completion takes mark, delete or inline, not " + value),
    };
}

internal sealed record ChildResult(int Parallelism, double MessagesPerSecond, double ThroughputSeconds, double CpuMsPerMessage,
    int ThroughputRetries, int ThroughputDuplicates, int ConfirmSamples, double ConfirmP50, double ConfirmP90, double ConfirmP99,
    double ConfirmP999, double ConfirmMax, long[] ConfirmHistogram, int StallReceivedBeforePause, double StallPausedSeconds,
    int StallRetriesCharged, int StallRowsCharged, int StallDeadLettered, int StallDuplicates, double StallRecoverySeconds, bool StallComplete);

internal sealed record Row(int Rep, int Order, DateTimeOffset StartedUtc, int Parallelism, ChildResult? Result, string? Error);

internal static class Program
{
    private const int WarmupType = 9300, ThroughputType = 9301, StallType = 9302, WarmupMessages = 2000;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private static string ConnectionString => Environment.GetEnvironmentVariable("OUTBOX_COMPARISON_CONNECTION") ??
        "Host=127.0.0.1;Port=55432;Database=outbox_compare;Username=postgres;Password=outbox_compare";

    public static async Task<int> Main(string[] args)
    {
        string Arg(string name, string fallback) => Array.IndexOf(args, name) is var i && i >= 0 && i + 1 < args.Length ? args[i + 1] : fallback;
        var settings = new Settings(int.Parse(Arg("--messages", "20000")), int.Parse(Arg("--payload", "512")),
            int.Parse(Arg("--stall-messages", "5000")), int.Parse(Arg("--stall-seconds", "10")), int.Parse(Arg("--publish-timeout", "5")),
            // The publisher's batch path (OutboxOptions.BatchPublish), for the stall clause of plan item C1. Off: the default path.
            args.Contains("--batch-publish"), Settings.ParseCompletion(Arg("--completion", "mark")));
        if (Arg("--child", "") is { Length: > 0 } arm)
        {
            var result = await Child(int.Parse(arm), settings, Arg("--amqp", ""), Arg("--container", ""), Arg("--child-output", ""), Arg("--run", ""));
            Console.WriteLine("E3RESULT " + JsonSerializer.Serialize(result));
            return 0;
        }
        await Orchestrate(args, settings, int.Parse(Arg("--reps", "5")), Arg("--arms", "4,16,32,64").Split(',').Select(int.Parse).ToArray(),
            TimeSpan.FromMinutes(double.Parse(Arg("--budget-minutes", "14"), CultureInfo.InvariantCulture)),
            Path.GetFullPath(Arg("--output", Path.Combine(SourceDir(), "results"))));
        return 0;
    }

    // ---------------------------------------------------------------- orchestrator

    private static async Task Orchestrate(string[] args, Settings settings, int reps, int[] arms, TimeSpan budget, string output)
    {
        if (settings.StallSeconds <= settings.PublishTimeoutSeconds)
            Console.WriteLine("warning: stall <= publish timeout, so no retry can be charged during the stall.");
        Directory.CreateDirectory(output);
        var started = Stopwatch.GetTimestamp();
        await using var admin = NpgsqlDataSource.Create(ConnectionString);
        var database = await PrepareDatabase(admin);

        await using var rabbit = new RabbitMqBuilder("rabbitmq:4-alpine").Build();
        await rabbit.StartAsync();
        var amqp = rabbit.GetConnectionString();
        string rabbitVersion;
        await using (var probe = await new ConnectionFactory { Uri = new Uri(amqp) }.CreateConnectionAsync())
            rabbitVersion = probe.ServerProperties?.TryGetValue("version", out var v) == true && v is byte[] b ? Encoding.UTF8.GetString(b) : "?";

        var environment = new
        {
            Utc = DateTimeOffset.UtcNow, Cpu = CpuModel(), LogicalCores = Environment.ProcessorCount,
            Os = System.Runtime.InteropServices.RuntimeInformation.OSDescription, Runtime = Environment.Version.ToString(),
            Docker = await Run("docker", ["info", "--format", "{{.ServerVersion}} {{.OperatingSystem}} ncpu={{.NCPU}} mem={{.MemTotal}}"]),
            RabbitImage = await Run("docker", ["inspect", "--format", "{{.Config.Image}} {{.Image}}", rabbit.Id]),
            RabbitVersion = rabbitVersion,
            RabbitContainerLimits = await Run("docker", ["inspect", "--format", "nanocpus={{.HostConfig.NanoCpus}} memory={{.HostConfig.Memory}}", rabbit.Id]),
            Postgres = database,
            GitHead = await Run("git", ["rev-parse", "HEAD"]),
            GitDirtyFiles = (await Run("git", ["status", "--porcelain"])).Split('\n', StringSplitOptions.RemoveEmptyEntries).Length,
            LibrarySha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(typeof(OutboxDispatcher).Assembly.Location))),
            Settings = settings, Reps = reps, Arms = arms, BatchSize = 100, ConcurrentBatches = 1, RabbitChannels = 4,
            RetryIntervals = "5 x 1 s", QueueType = "classic durable, persistent mandatory confirmed publishes",
        };
        await File.WriteAllTextAsync(Path.Combine(output, "environment.json"), JsonSerializer.Serialize(environment, Json));

        Console.WriteLine("Discarded warm-up process (p" + arms[0] + ")...");
        await RunChild(args, arms[0], amqp, rabbit.Id, output, $"warmup-p{arms[0]}");

        var rows = new List<Row>();
        var order = new Random(20261108);
        var stoppedEarly = false;
        for (var rep = 1; rep <= reps; rep++)
        {
            var elapsed = Stopwatch.GetElapsedTime(started);
            if (rep > 3 && elapsed + elapsed / (rep - 1) > budget) { stoppedEarly = true; break; }
            var position = 0;
            foreach (var p in arms.OrderBy(_ => order.Next()))
            {
                var at = DateTimeOffset.UtcNow;
                var (result, error) = await RunChild(args, p, amqp, rabbit.Id, output, $"rep{rep}-p{p}");
                rows.Add(new Row(rep, ++position, at, p, result, error));
                Console.WriteLine(result is null ? $"rep {rep} p{p}: FAILED {error}"
                    : $"rep {rep} p{p}: {result.MessagesPerSecond:F0} msg/s, confirm p99 {result.ConfirmP99:F2} ms, stall retries {result.StallRetriesCharged}, duplicates {result.StallDuplicates}");
                await WriteResults(output, rows, arms, environment, stoppedEarly, Stopwatch.GetElapsedTime(started));
            }
        }
        await WriteResults(output, rows, arms, environment, stoppedEarly, Stopwatch.GetElapsedTime(started));
        Console.WriteLine($"Done in {Stopwatch.GetElapsedTime(started):mm\\:ss}. Results: {output}");
    }

    private static async Task<object> PrepareDatabase(NpgsqlDataSource admin)
    {
        if (await Scalar(admin, "SHOW synchronous_commit") != "on" || await Scalar(admin, "SHOW fsync") != "on")
            ThrowHelper.ThrowInvalidOperationException("E3 requires synchronous_commit=on and fsync=on.");
        await using var context = new OutboxDbContext(new DbContextOptionsBuilder<OutboxDbContext>().UseNpgsql(admin).Options);
        var applied = (await context.Database.GetAppliedMigrationsAsync()).ToArray();
        if (!string.IsNullOrEmpty(await Scalar(admin, "SELECT to_regclass('outbox.outbox_messages')::text")) && applied.Length == 0)
            ThrowHelper.ThrowInvalidOperationException("outbox.outbox_messages has no migration history; use a disposable database.");
        await context.Database.MigrateAsync();
        await Sql(admin, $"""
            INSERT INTO outbox.outbox_message_types(id, assembly_qualified_type_name)
            VALUES ({WarmupType}, 'E3.Warmup'), ({ThroughputType}, 'E3.Throughput'), ({StallType}, 'E3.Stall') ON CONFLICT DO NOTHING
            """);
        return new
        {
            Version = await Scalar(admin, "SELECT version()"),
            Settings = JsonDocument.Parse((await Scalar(admin, """
                SELECT json_object_agg(name, setting || coalesce(unit, '')) FROM pg_settings WHERE name IN
                ('synchronous_commit','fsync','full_page_writes','wal_level','shared_buffers','max_connections',
                 'idle_in_transaction_session_timeout','autovacuum','max_wal_size','checkpoint_timeout')
                """))!).RootElement,
            Migrations = (await context.Database.GetAppliedMigrationsAsync()).ToArray(),
        };
    }

    private static async Task<(ChildResult?, string?)> RunChild(string[] args, int parallelism, string amqp, string container, string output, string run)
    {
        var start = new ProcessStartInfo(Environment.ProcessPath!) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        if (Path.GetFileNameWithoutExtension(Environment.ProcessPath) == "dotnet") start.ArgumentList.Add(typeof(Program).Assembly.Location);
        foreach (var a in args) start.ArgumentList.Add(a);
        foreach (var a in new[] { "--child", parallelism.ToString(CultureInfo.InvariantCulture), "--amqp", amqp, "--container", container, "--child-output", output, "--run", run })
            start.ArgumentList.Add(a);
        using var process = Process.Start(start)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(4));
        try { await process.WaitForExitAsync(timeout.Token); }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            // A child killed mid-stall leaves the broker frozen.
            try { await Run("docker", ["unpause", container]); } catch (InvalidOperationException) { }
            return (null, "timed out after 4 minutes");
        }
        var line = (await stdout).Split('\n').FirstOrDefault(l => l.StartsWith("E3RESULT ", StringComparison.Ordinal));
        return line is null
            ? (null, $"exit {process.ExitCode}: {(await stderr).Trim().Split('\n').FirstOrDefault()}")
            : (JsonSerializer.Deserialize<ChildResult>(line["E3RESULT ".Length..]), null);
    }

    // ---------------------------------------------------------------- child process (one arm)

    private static async Task<ChildResult> Child(int parallelism, Settings s, string amqp, string container, string output, string run)
    {
        var adminBuilder = new NpgsqlDataSourceBuilder(ConnectionString);
        adminBuilder.ConnectionStringBuilder.ApplicationName = "e3-observer";
        adminBuilder.ConnectionStringBuilder.MaxPoolSize = 2;
        await using var admin = adminBuilder.Build();
        await Sql(admin, "TRUNCATE outbox.outbox_messages");
        var dispatchBuilder = new NpgsqlDataSourceBuilder(ConnectionString);
        dispatchBuilder.ConnectionStringBuilder.ApplicationName = "e3-dispatch";
        await using var dispatch = dispatchBuilder.UseOutboxDispatchSettings(concurrentBatches: 1, OutboxDispatchConnections.Pooled).Build();

        var factory = new ConnectionFactory { Uri = new Uri(amqp) };
        await using var publishConnection = await factory.CreateConnectionAsync("e3-publisher");
        await using var consumeConnection = await factory.CreateConnectionAsync("e3-consumer");
        await using var consumeChannel = await consumeConnection.CreateChannelAsync();
        var queue = (await consumeChannel.QueueDeclareAsync("e3-" + Guid.NewGuid().ToString("N"), durable: true, exclusive: false, autoDelete: false)).QueueName;
        var receipts = new Dictionary<string, Phase> { ["9300"] = new(), ["9301"] = new(), ["9302"] = new() };
        var consumer = new AsyncEventingBasicConsumer(consumeChannel);
        consumer.ReceivedAsync += (_, delivery) =>
        {
            if (delivery.BasicProperties.Type is { } type && receipts.TryGetValue(type, out var phase)) phase.Add(delivery.BasicProperties.MessageId!);
            return Task.CompletedTask;
        };
        await consumeChannel.BasicConsumeAsync(queue, autoAck: true, consumer);
        await using var rabbitPublisher = await RabbitMqOutboxPublisher.CreateAsync(publishConnection, new RabbitMqOutboxPublisherOptions { RoutingKey = queue });
        var publisher = new TimedPublisher(rabbitPublisher, s.Messages * 2);

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IOutboxSerializer>(new SystemTextJsonOutboxSerializer(new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        services.AddSingleton<IOutboxPublisher>(publisher);
        services.AddNpgsqlOutboxServices(dispatch);
        services.AddOutboxCompletion(s.Completion); // --completion; MarkProcessed by default, as every run before 2026-12-02.
        services.AddOutboxProcessorBackgroundService();
        services.Configure<OutboxOptions>(o =>
        {
            o.PublishParallelism = parallelism;
            o.BatchPublish = s.BatchPublish;
            o.BatchSize = 100;
            o.ConcurrentBatches = 1;
            o.PollInterval = TimeSpan.FromSeconds(1);
            o.PublishBatchTimeout = TimeSpan.FromSeconds(s.PublishTimeoutSeconds);
            // Short delays so charged rows come back, and their duplicates arrive, inside the run.
            o.RetryIntervals = Enumerable.Repeat(TimeSpan.FromSeconds(1), 5).ToArray();
        });
        await using var provider = services.BuildServiceProvider();
        var notifier = provider.GetRequiredService<IOutboxNotifier>();
        var workers = provider.GetServices<IHostedService>().ToArray();

        // Warm-up: connections, prepared statements, JIT, channel pools.
        await Seed(admin, WarmupType, WarmupMessages, s.Payload);
        foreach (var worker in workers) await worker.StartAsync(CancellationToken.None);
        await receipts["9300"].WaitFor(WarmupMessages, TimeSpan.FromSeconds(60));
        // Children run one at a time, so the reset never overlaps another run on this database.
        var statements = await PgDiagnostics.ResetStatementsAsync(admin);

        // Throughput: seed commit -> last distinct receipt at the consumer.
        await Seed(admin, ThroughputType, s.Messages, s.Payload);
        publisher.Recording = true;
        var cpu = Process.GetCurrentProcess().TotalProcessorTime;
        var t0 = Stopwatch.GetTimestamp();
        notifier.SignalNewMessages();
        var throughput = receipts["9301"];
        await throughput.WaitFor(s.Messages, TimeSpan.FromSeconds(180));
        var seconds = Stopwatch.GetElapsedTime(t0, throughput.ReachedAt).TotalSeconds;
        var cpuMs = (Process.GetCurrentProcess().TotalProcessorTime - cpu).TotalMilliseconds;
        publisher.Recording = false;
        if (!await WaitUntil(async () => await Count(admin, ThroughputType, "processed_on_utc IS NULL") == 0, TimeSpan.FromSeconds(30)))
            ThrowHelper.ThrowInvalidOperationException("Throughput rows were delivered but not completed.");
        var throughputRetries = await Count(admin, ThroughputType, "true", "coalesce(sum(retry_count), 0)");
        var latencies = publisher.Sorted();

        // Stall: pause the broker once a fifth of the stall rows has arrived, so a batch is mid-flight.
        await Seed(admin, StallType, s.StallMessages, s.Payload);
        notifier.SignalNewMessages();
        var stall = receipts["9302"];
        await stall.WaitFor(s.StallMessages / 5, TimeSpan.FromSeconds(60));
        var beforePause = Volatile.Read(ref stall.Distinct);
        var pausedAt = Stopwatch.GetTimestamp();
        long resumedAt;
        await Run("docker", ["pause", container]);
        try { await Task.Delay(TimeSpan.FromSeconds(s.StallSeconds)); }
        finally
        {
            await Run("docker", ["unpause", container]);
            resumedAt = Stopwatch.GetTimestamp();
        }
        var complete = await WaitUntil(async () =>
            await Count(admin, StallType, "processed_on_utc IS NULL AND failed_permanently_on_utc IS NULL") == 0 &&
            Volatile.Read(ref stall.Distinct) + await Count(admin, StallType, "failed_permanently_on_utc IS NOT NULL") >= s.StallMessages,
            TimeSpan.FromSeconds(120));
        var recovery = Stopwatch.GetElapsedTime(resumedAt).TotalSeconds;
        await Task.Delay(TimeSpan.FromSeconds(2)); // late duplicates
        foreach (var worker in workers) await worker.StopAsync(CancellationToken.None);
        await consumeChannel.QueueDeleteAsync(queue);
        await PgDiagnostics.DumpStatementsAsync(admin, statements, Path.Combine(output, "statements.csv"), run);
        await PgDiagnostics.DumpRelationsAsync(admin, Path.Combine(output, "relations.csv"), run, "outbox");

        return new ChildResult(parallelism, s.Messages / seconds, seconds, cpuMs / s.Messages,
            throughputRetries, Volatile.Read(ref throughput.Duplicates), latencies.Length,
            Percentile(latencies, .50), Percentile(latencies, .90), Percentile(latencies, .99), Percentile(latencies, .999),
            latencies.Length == 0 ? double.NaN : latencies[^1], Histogram(latencies),
            beforePause, Stopwatch.GetElapsedTime(pausedAt, resumedAt).TotalSeconds,
            await Count(admin, StallType, "true", "coalesce(sum(retry_count), 0)"),
            await Count(admin, StallType, "retry_count > 0"),
            await Count(admin, StallType, "failed_permanently_on_utc IS NOT NULL"),
            Volatile.Read(ref stall.Duplicates), recovery, complete);
    }

    /// <summary>Same rows for every arm: one INSERT, distinct id times in insertion order.</summary>
    private static async Task Seed(NpgsqlDataSource source, int type, int count, int payload)
    {
        await using var command = source.CreateCommand("""
            INSERT INTO outbox.outbox_messages (id, type_id, content, content_format, content_encoding)
            SELECT (lpad(to_hex(floor(extract(epoch FROM clock_timestamp()) * 1000)::bigint), 12, '0') || substr(replace(gen_random_uuid()::text, '-', ''), 13))::uuid, $1, convert_to('{"t":"' || repeat('x', $2) || '"}', 'UTF8'), 1, 0
            FROM generate_series(1, $3)
            """);
        command.Parameters.Add(new NpgsqlParameter<int> { TypedValue = type });
        command.Parameters.Add(new NpgsqlParameter<int> { TypedValue = Math.Max(0, payload - 8) });
        command.Parameters.Add(new NpgsqlParameter<int> { TypedValue = count });
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<int> Count(NpgsqlDataSource source, int type, string where, string what = "count(*)") =>
        int.Parse((await Scalar(source, $"SELECT ({what})::int FROM outbox.outbox_messages WHERE type_id = {type} AND {where}"))!, CultureInfo.InvariantCulture);

    private sealed class Phase
    {
        private readonly ConcurrentDictionary<string, byte> _seen = new();
        private readonly TaskCompletionSource _reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _target = int.MaxValue;
        public int Distinct, Duplicates;
        public long ReachedAt;

        public void Add(string id)
        {
            if (!_seen.TryAdd(id, 0)) { Interlocked.Increment(ref Duplicates); return; }
            if (Interlocked.Increment(ref Distinct) >= Volatile.Read(ref _target)) Reach();
        }

        private void Reach()
        {
            if (Interlocked.CompareExchange(ref ReachedAt, Stopwatch.GetTimestamp(), 0) == 0) _reached.TrySetResult();
        }

        /// <summary>Call once per phase.</summary>
        public Task WaitFor(int count, TimeSpan timeout)
        {
            Volatile.Write(ref _target, count);
            if (Volatile.Read(ref Distinct) >= count) Reach();
            return _reached.Task.WaitAsync(timeout);
        }
    }

    /// <summary>Time from PublishAsync to its broker confirm, as the dispatcher sees it (includes waiting for one of the 4 channels).</summary>
    private sealed class TimedPublisher(IOutboxPublisher inner, int capacity) : IOutboxPublisher
    {
        private readonly double[] _samples = new double[capacity];
        private int _count;
        public volatile bool Recording;

        // Forwarded, so the inner publisher's isolation still applies to interrupted messages.
        public ValueTask<OutboxPublishResult> PublishAloneAsync(OutboxStoredMessage message, CancellationToken ct = default) =>
            inner.PublishAloneAsync(message, ct);

        public async ValueTask<OutboxPublishResult> PublishAsync(OutboxStoredMessage message, CancellationToken ct = default)
        {
            var start = Stopwatch.GetTimestamp();
            var result = await inner.PublishAsync(message, ct);
            if (!Recording) return result;
            var index = Interlocked.Increment(ref _count) - 1;
            if (index < _samples.Length) _samples[index] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            return result;
        }

        public double[] Sorted()
        {
            var copy = _samples[..Math.Min(Volatile.Read(ref _count), _samples.Length)];
            Array.Sort(copy);
            return copy;
        }
    }

    // ---------------------------------------------------------------- statistics and output

    private const double HistogramBase = 0.05, HistogramFactor = 1.25;
    private const int HistogramBuckets = 60; // 0.05 ms .. ~32 s

    private static double BucketUpper(int i) => HistogramBase * Math.Pow(HistogramFactor, i);

    private static long[] Histogram(double[] values)
    {
        var buckets = new long[HistogramBuckets + 1];
        foreach (var v in values)
            buckets[v <= HistogramBase ? 0 : Math.Min(HistogramBuckets, (int)Math.Ceiling(Math.Log(v / HistogramBase, HistogramFactor)))]++;
        return buckets;
    }

    private static double Percentile(double[] sorted, double p) =>
        sorted.Length == 0 ? double.NaN : sorted[Math.Clamp((int)Math.Ceiling(p * sorted.Length) - 1, 0, sorted.Length - 1)];

    private static double Median(double[] sorted) => sorted.Length == 0 ? double.NaN
        : sorted.Length % 2 == 1 ? sorted[sorted.Length / 2] : (sorted[sorted.Length / 2 - 1] + sorted[sorted.Length / 2]) / 2;

    private static async Task WriteResults(string output, List<Row> rows, int[] arms, object environment, bool stoppedEarly, TimeSpan elapsed)
    {
        static string F(double v) => double.IsNaN(v) ? "" : v.ToString("0.###", CultureInfo.InvariantCulture);
        var csv = new StringBuilder("rep,order,started_utc,parallelism,msg_per_s,throughput_s,cpu_ms_per_msg,throughput_retries,throughput_duplicates," +
            "confirm_samples,confirm_p50_ms,confirm_p90_ms,confirm_p99_ms,confirm_p999_ms,confirm_max_ms,stall_received_before_pause,stall_paused_s," +
            "stall_retries_charged,stall_rows_charged,stall_dead_lettered,stall_duplicates,stall_recovery_s,stall_complete,error\n");
        var histogram = new StringBuilder("rep,parallelism,bucket_upper_ms,count\n");
        foreach (var row in rows)
        {
            var r = row.Result;
            csv.AppendLine(string.Join(',', row.Rep, row.Order, row.StartedUtc.ToString("O"), row.Parallelism,
                r is null ? ",,,,,,,,,,,,,,,,,," : string.Join(',', F(r.MessagesPerSecond), F(r.ThroughputSeconds), F(r.CpuMsPerMessage), r.ThroughputRetries,
                    r.ThroughputDuplicates, r.ConfirmSamples, F(r.ConfirmP50), F(r.ConfirmP90), F(r.ConfirmP99), F(r.ConfirmP999), F(r.ConfirmMax),
                    r.StallReceivedBeforePause, F(r.StallPausedSeconds), r.StallRetriesCharged, r.StallRowsCharged, r.StallDeadLettered,
                    r.StallDuplicates, F(r.StallRecoverySeconds), r.StallComplete),
                "\"" + row.Error?.Replace("\"", "'") + "\""));
            if (r is null) continue;
            for (var i = 0; i < r.ConfirmHistogram.Length; i++)
                if (r.ConfirmHistogram[i] > 0)
                    histogram.AppendLine(string.Join(',', row.Rep, row.Parallelism, i == HistogramBuckets ? "inf" : F(BucketUpper(i)), r.ConfirmHistogram[i]));
        }
        await File.WriteAllTextAsync(Path.Combine(output, "runs.csv"), csv.ToString());
        await File.WriteAllTextAsync(Path.Combine(output, "confirm-histogram.csv"), histogram.ToString());

        var md = new StringBuilder();
        md.AppendLine("# E3 publish parallelism sweep").AppendLine();
        md.AppendLine("Row-lock dispatcher (OutboxBackgroundService, pooled store, batch 100, ConcurrentBatches 1), RabbitMQ confirms on 4 channels, " +
            "classic durable queue. Each cell is one fresh process; arm order is shuffled per repetition. Baseline: p4.").AppendLine();
        md.AppendLine("| p | ok procs | msg/s min / median / max | median vs p4 | confirm p99 ms min / median / max | stall retries charged min / median / max | stall duplicates min / median / max | recovery s median |");
        md.AppendLine("|---|---|---|---|---|---|---|---|");
        var baseline = Median(rows.Where(r => r.Parallelism == arms[0] && r.Result is not null).Select(r => r.Result!.MessagesPerSecond).Order().ToArray());
        string Mmm(double[] v) => v.Length == 0 ? "-" : $"{F(v[0])} / {F(Median(v))} / {F(v[^1])}";
        foreach (var p in arms)
        {
            var ok = rows.Where(r => r.Parallelism == p && r.Result is not null).Select(r => r.Result!).ToArray();
            double[] Of(Func<ChildResult, double> f) => ok.Select(f).Order().ToArray();
            var rate = Of(r => r.MessagesPerSecond);
            md.AppendLine($"| {p} | {ok.Length}/{rows.Count(r => r.Parallelism == p)} | {Mmm(rate)} | {(rate.Length == 0 ? "-" : F(Median(rate) / baseline) + "x")} | " +
                $"{Mmm(Of(r => r.ConfirmP99))} | {Mmm(Of(r => r.StallRetriesCharged))} | {Mmm(Of(r => r.StallDuplicates))} | {F(Median(Of(r => r.StallRecoverySeconds)))} |");
        }
        md.AppendLine().AppendLine("## Distribution (every process, sorted)").AppendLine();
        md.AppendLine("| p | msg/s | confirm p50 ms | confirm p99 ms | confirm p99.9 ms | stall retries charged | stall duplicates | stall rows charged |");
        md.AppendLine("|---|---|---|---|---|---|---|---|");
        foreach (var p in arms)
        {
            var ok = rows.Where(r => r.Parallelism == p && r.Result is not null).Select(r => r.Result!).ToArray();
            string All(Func<ChildResult, double> f) => string.Join(", ", ok.Select(f).Order().Select(F));
            md.AppendLine($"| {p} | {All(r => r.MessagesPerSecond)} | {All(r => r.ConfirmP50)} | {All(r => r.ConfirmP99)} | {All(r => r.ConfirmP999)} | " +
                $"{All(r => r.StallRetriesCharged)} | {All(r => r.StallDuplicates)} | {All(r => r.StallRowsCharged)} |");
        }
        var failures = rows.Where(r => r.Result is null || !r.Result.StallComplete || r.Result.ThroughputRetries > 0 || r.Result.ThroughputDuplicates > 0).ToArray();
        md.AppendLine().AppendLine("## Validity").AppendLine();
        md.AppendLine(failures.Length == 0 ? "All processes completed; no throughput-phase retries or duplicates."
            : string.Join('\n', failures.Select(r => $"- rep {r.Rep} p{r.Parallelism}: {r.Error ?? $"stallComplete={r.Result!.StallComplete}, throughputRetries={r.Result.ThroughputRetries}, throughputDuplicates={r.Result.ThroughputDuplicates}"}")));
        if (stoppedEarly) md.AppendLine().AppendLine("Stopped before the requested repetitions to stay inside the wall-time budget.");
        md.AppendLine().AppendLine($"Wall time: {elapsed:mm\\:ss}. Raw rows: runs.csv; pooled-per-process confirm latency histograms: confirm-histogram.csv.").AppendLine();
        md.AppendLine("## Method notes").AppendLine();
        md.AppendLine("- msg/s: seed commit of N identical rows to the last distinct consumer receipt; client CPU is the whole process.");
        md.AppendLine("- confirm latency: PublishAsync start to broker confirm per successful publish in the throughput phase, including the wait for one of 4 shared channels.");
        md.AppendLine("- stall: `docker pause` of the broker for the stall seconds once 20% of the stall rows were received, with PublishBatchTimeout shortened so the stall exceeds it " +
            "(the scaled-down form of a 30 s timeout under a longer stall). Retries charged = sum(retry_count) on stall rows; duplicates = deliveries minus distinct ids. " +
            "Duplicates include uncharged ones (an outage batch whose sends reached the broker before the deadline).");
        md.AppendLine("- statements.csv and relations.csv are written per process, run = rep{n}-p{p} (warmup-p{p} for the discarded process): pg_stat_statements is reset after the in-process warm-up, relations are sampled at the end of the stall phase.");
        md.AppendLine().AppendLine("## Environment").AppendLine().AppendLine("```json").AppendLine(JsonSerializer.Serialize(environment, Json)).AppendLine("```");
        await File.WriteAllTextAsync(Path.Combine(output, "results.md"), md.ToString());
    }

    // ---------------------------------------------------------------- helpers

    private static string SourceDir([CallerFilePath] string path = "") => Path.GetDirectoryName(path)!;

    private static string CpuModel()
    {
        if (OperatingSystem.IsWindows() && Microsoft.Win32.Registry.GetValue(
                @"HKEY_LOCAL_MACHINE\HARDWARE\DESCRIPTION\System\CentralProcessor\0", "ProcessorNameString", null) is string name)
            return name.Trim();
        if (File.Exists("/proc/cpuinfo") && File.ReadLines("/proc/cpuinfo").FirstOrDefault(l => l.StartsWith("model name", StringComparison.Ordinal)) is { } line)
            return line.Split(':', 2)[1].Trim();
        return Environment.GetEnvironmentVariable("PROCESSOR_IDENTIFIER") ?? "unknown";
    }

    private static async Task<string> Run(string file, string[] arguments)
    {
        var start = new ProcessStartInfo(file) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, WorkingDirectory = SourceDir() };
        foreach (var a in arguments) start.ArgumentList.Add(a);
        using var process = Process.Start(start)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        if (process.ExitCode != 0) ThrowHelper.ThrowInvalidOperationException($"{file} {string.Join(' ', arguments)}: {(await stderr).Trim()}");
        return (await stdout).Trim();
    }

    private static async Task<bool> WaitUntil(Func<Task<bool>> condition, TimeSpan timeout)
    {
        var start = Stopwatch.GetTimestamp();
        while (Stopwatch.GetElapsedTime(start) < timeout)
        {
            if (await condition()) return true;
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
}
