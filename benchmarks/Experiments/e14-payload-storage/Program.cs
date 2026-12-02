// E14: does STORAGE EXTERNAL on the outbox payload column (content) pay, and does lz4 TOAST compression?
// Arms: extended (the default: pglz when the row passes 2 kB, then out of line), lz4 (the same with COMPRESSION lz4),
// external (out of line when the row passes 2 kB, never compressed by the server).
// Cells: payload size x kind. Kind "json" is an order with line items (text the server can compress); kind "random" is
// base64 of random bytes, standing for a payload the application already compressed.
// Each run: set the column, TRUNCATE, CHECKPOINT, producers write for a window (3 messages per commit), then the
// library's dispatcher drains with a publisher that does nothing (MarkProcessed, pinned: it was the default) for a bounded time.
// One PostgreSQL container for the whole run with fsync=on and synchronous_commit=on. Rounds rotate the arm order.
// Writes results/<stamp>/summary.md + raw.csv.
using CommunityToolkit.Diagnostics;
using System.Diagnostics;
using System.Globalization;
using System.Runtime;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using Princz.Outbox;
using Princz.Outbox.Persistence.EFCore;
using Princz.Outbox.Persistence.Npgsql;
using Testcontainers.PostgreSql;

namespace E14.PayloadStorage;

public sealed class Line
{
    public string Sku { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public int Quantity { get; set; }
    public decimal Price { get; set; }
    public Guid ProductId { get; set; }
}

public sealed class Event : IOutboxEvent
{
    public Guid OutboxMessageId { get; set; }
    public Line[] Lines { get; set; } = [];
    public string? Blob { get; set; }
}

internal sealed class NoopPublisher : IOutboxPublisher
{
    public ValueTask<OutboxPublishResult> PublishAsync(OutboxStoredMessage message, CancellationToken ct = default) => new(OutboxPublishResult.Published);
}

internal sealed record Run(int Round, int Order, string Kind, int Size, string Arm, double WriteRate, double WriteWalPerMessage,
    double DispatchRate, double DispatchWalPerMessage, long Rows, double RawBytes, double StoredBytes, double TableBytesPerRow);

internal static class Program
{
    private const int TypeId = 9114;
    private const string Table = "outbox.outbox_messages";
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    private static readonly string[] Arms = ["extended", "lz4", "external"];
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly string[] Words = ["wireless", "ergonomic", "keyboard", "steel", "bottle", "organic", "cotton", "shirt", "ceramic", "mug",
        "bamboo", "desk", "lamp", "leather", "wallet", "running", "shoes", "travel", "backpack", "noise", "cancelling", "headphones"];

    public static async Task<int> Main(string[] args)
    {
        string Arg(string name, string fallback) => Array.IndexOf(args, name) is var i && i >= 0 ? args[i + 1] : fallback;
        int IntArg(string name, int fallback) => int.Parse(Arg(name, fallback.ToString(Inv)), Inv);
        var (producers, perTx, rounds) = (IntArg("--producers", 32), IntArg("--per-tx", 3), IntArg("--rounds", 3));
        var (seconds, warmup, drain) = (IntArg("--seconds", 8), IntArg("--warmup", 2), IntArg("--drain", 10));
        var sizes = Arg("--sizes", "512,3072,16384").Split(',').Select(s => int.Parse(s, Inv)).ToArray();
        var kinds = Arg("--kinds", "json,random").Split(',');
        var image = Arg("--image", "postgres:17.11-alpine");
        var output = Path.Combine(Arg("--output", Path.Combine(ProjectDirectory(), "results")), DateTime.UtcNow.ToString("yyyyMMdd-HHmmss", Inv));

        // The Testcontainers module turns fsync, synchronous_commit and full_page_writes off; later -c flags win, and SHOW checks it.
        await using var container = new PostgreSqlBuilder(image)
            .WithCommand("-c", "fsync=on", "-c", "synchronous_commit=on", "-c", "full_page_writes=on", "-c", $"max_connections={producers + 50}")
            .Build();
        await container.StartAsync();
        var cs = container.GetConnectionString();
        await using var admin = Source(cs, "e14-admin", 2);
        var environment = new List<(string Key, string Value)>
        {
            ("OS", RuntimeInformation.OSDescription), ("CPU", Environment.GetEnvironmentVariable("PROCESSOR_IDENTIFIER") ?? "unknown"),
            ("Logical cores", Environment.ProcessorCount.ToString(Inv)), (".NET", RuntimeInformation.FrameworkDescription),
            ("Server GC", GCSettings.IsServerGC.ToString()), ("Image", image),
            ("Producers", producers.ToString(Inv)), ("Messages per commit", perTx.ToString(Inv)),
            ("Run", $"{seconds} s write window after {warmup} s warm-up, then at most {drain} s dispatch; {rounds} rounds, arm order rotated"),
        };
        foreach (var name in new[] { "server_version", "fsync", "synchronous_commit", "full_page_writes", "shared_buffers", "default_toast_compression" })
            environment.Add((name, await Scalar(admin, $"SHOW {name}")));
        if (environment.Any(s => s is ("fsync" or "synchronous_commit", not "on")))
            ThrowHelper.ThrowInvalidOperationException("E14 needs fsync=on and synchronous_commit=on.");

        await using (var context = new OutboxDbContext(new DbContextOptionsBuilder<OutboxDbContext>().UseNpgsql(admin).Options))
            await context.Database.MigrateAsync();
        await Exec(admin, $"INSERT INTO outbox.outbox_message_types(id, assembly_qualified_type_name) VALUES ({TypeId}, 'E14.PayloadStorage.Event')");
        MessageTypeHelper.Add(TypeId, typeof(Event));

        var runs = new List<Run>();
        foreach (var kind in kinds)
        foreach (var size in sizes)
        {
            var templates = Templates(kind, size);
            for (var round = 0; round < rounds; round++)
            for (var order = 0; order < Arms.Length; order++)
            {
                var run = await RunArm(cs, admin, Arms[(round + order) % Arms.Length], kind, size, templates, round + 1, order + 1,
                    producers, perTx, seconds, warmup, drain);
                runs.Add(run);
                Console.WriteLine(string.Create(Inv,
                    $"{run.Kind,-6} {run.Size,6} B  round {run.Round} #{run.Order} {run.Arm,-8} write {run.WriteRate,7:F0} msg/s  wal {run.WriteWalPerMessage,6:F0} B/msg  dispatch {run.DispatchRate,7:F0} msg/s  wal {run.DispatchWalPerMessage,5:F0} B/msg  stored {run.StoredBytes,6:F0} of {run.RawBytes,6:F0} B  table {run.TableBytesPerRow,6:F0} B/row"));
            }
        }

        Directory.CreateDirectory(output);
        var csv = new StringBuilder("round,order,kind,size,arm,write_msg_per_s,write_wal_bytes_per_msg,dispatch_msg_per_s,dispatch_wal_bytes_per_msg,rows,raw_bytes,stored_bytes,table_bytes_per_row\n");
        foreach (var r in runs)
            csv.Append(Inv, $"{r.Round},{r.Order},{r.Kind},{r.Size},{r.Arm},{r.WriteRate:F1},{r.WriteWalPerMessage:F1},{r.DispatchRate:F1},{r.DispatchWalPerMessage:F1},{r.Rows},{r.RawBytes:F0},{r.StoredBytes:F0},{r.TableBytesPerRow:F0}\n");
        await File.WriteAllTextAsync(Path.Combine(output, "raw.csv"), csv.ToString());
        var summary = Report(environment, runs);
        await File.WriteAllTextAsync(Path.Combine(output, "summary.md"), summary);
        Console.WriteLine();
        Console.WriteLine(summary);
        Console.WriteLine("Written to " + output);
        return 0;
    }

    // 256 different events of about the target size as JSON, so the server compresses varied text, not one value.
    private static Event[] Templates(string kind, int size)
    {
        var random = new Random(size * 31 + kind.Length);
        return Enumerable.Range(0, 256).Select(_ =>
        {
            if (kind == "random")
                return new Event { Blob = Convert.ToBase64String(RandomNumberGenerator.GetBytes(Math.Max(1, (size - 80) * 3 / 4))) };
            var lines = new List<Line>();
            var template = new Event();
            do
            {
                lines.Add(new Line
                {
                    Sku = "SKU-" + random.Next(10_000, 99_999).ToString(Inv),
                    Name = string.Join(' ', Enumerable.Range(0, 3).Select(_ => Words[random.Next(Words.Length)])),
                    Quantity = random.Next(1, 9), Price = random.Next(100, 99_999) / 100m, ProductId = Guid.NewGuid(),
                });
                template.Lines = [.. lines];
            }
            while (JsonSerializer.SerializeToUtf8Bytes(template, Json).Length < size);
            return template;
        }).ToArray();
    }

    private static async Task<Run> RunArm(string cs, NpgsqlDataSource admin, string arm, string kind, int size, Event[] templates,
        int round, int order, int producers, int perTx, int seconds, int warmup, int drain)
    {
        await Exec(admin, arm == "external"
            ? $"ALTER TABLE {Table} ALTER COLUMN content SET STORAGE EXTERNAL"
            : $"ALTER TABLE {Table} ALTER COLUMN content SET STORAGE EXTENDED, ALTER COLUMN content SET COMPRESSION {(arm == "lz4" ? "lz4" : "pglz")}");
        await Exec(admin, $"TRUNCATE {Table}");
        await Exec(admin, "CHECKPOINT");
        await using var source = Source(cs, "e14", producers + 10);
        var services = new ServiceCollection();
        services.AddLogging(b => b.SetMinimumLevel(LogLevel.Warning));
        services.AddSingleton<IOutboxSerializer>(new SystemTextJsonOutboxSerializer(Json));
        services.AddSingleton<IOutboxPublisher>(new NoopPublisher());
        services.AddNpgsqlOutboxServices(source);
        services.AddOutboxCompletion(OutboxCompletion.MarkProcessed); // MarkProcessed was the default when this ran; pinned so reruns measure the same.
        await using var provider = services.BuildServiceProvider();
        var units = provider.GetRequiredService<IOutboxUnitOfWorkProvider>();

        using var stop = new CancellationTokenSource();
        var measuring = false;
        long messages = 0;

        async Task Produce(int index)
        {
            for (var next = index; !stop.IsCancellationRequested;)
            {
                await using (var unit = await units.CreateUnitOfWorkAsync())
                {
                    for (var m = 0; m < perTx; m++)
                    {
                        var template = templates[next++ % templates.Length];
                        unit.AddOutboxMessage(new Event { OutboxMessageId = OutboxMessageIds.New(), Lines = template.Lines, Blob = template.Blob });
                    }
                    await unit.CommitAsync();
                }
                if (Volatile.Read(ref measuring)) Interlocked.Add(ref messages, perTx);
            }
        }

        var tasks = Enumerable.Range(0, producers).Select(i => Task.Run(() => Produce(i))).ToArray();
        await Task.Delay(TimeSpan.FromSeconds(warmup));
        var walBefore = await Wal(admin);
        var started = Stopwatch.GetTimestamp();
        Volatile.Write(ref measuring, true);
        await Task.Delay(TimeSpan.FromSeconds(seconds));
        var written = Interlocked.Read(ref messages);
        var window = Stopwatch.GetElapsedTime(started).TotalSeconds;
        var walAfter = await Wal(admin);
        await stop.CancelAsync();
        await Task.WhenAll(tasks);

        var stats = (await Scalar(admin, $"SELECT count(*) || ' ' || coalesce(avg(octet_length(content)), 0)::bigint || ' ' || coalesce(avg(pg_column_size(content)), 0)::bigint || ' ' || pg_table_size('{Table}') FROM {Table}"))
            .Split(' ').Select(v => double.Parse(v, Inv)).ToArray();

        // The dispatcher's side: the read detoasts the payload, and MarkProcessed writes a new row version.
        var pipeline = provider.GetRequiredService<OutboxPipeline>();
        await Exec(admin, "CHECKPOINT");
        var dispatchWalBefore = await Wal(admin);
        var dispatchStarted = Stopwatch.GetTimestamp();
        long dispatched = 0;
        while (Stopwatch.GetElapsedTime(dispatchStarted).TotalSeconds < drain)
        {
            var result = await pipeline.DispatchAsync();
            if (result.Acquired == 0) break;
            if (result.Acknowledged != result.Acquired) ThrowHelper.ThrowInvalidOperationException($"Dispatch did not acknowledge every message: {result}.");
            dispatched += result.Acknowledged;
        }
        var dispatchSeconds = Stopwatch.GetElapsedTime(dispatchStarted).TotalSeconds;
        var dispatchWal = await Wal(admin) - dispatchWalBefore;

        return new Run(round, order, kind, size, arm, written / window, (double)(walAfter - walBefore) / Math.Max(1, written),
            dispatched / dispatchSeconds, (double)dispatchWal / Math.Max(1, dispatched), (long)stats[0], stats[1], stats[2], stats[3] / Math.Max(1, stats[0]));
    }

    private static async Task<decimal> Wal(NpgsqlDataSource admin) => decimal.Parse(await Scalar(admin, "SELECT pg_wal_lsn_diff(pg_current_wal_lsn(), '0/0')"), Inv);

    private static string Report(List<(string Key, string Value)> environment, List<Run> runs)
    {
        static string F(double v) => v.ToString("F0", Inv);
        var report = new StringBuilder("# E14: payload column storage\n\n");
        report.Append("Medians over the rounds. Rates in messages/s, WAL in bytes per message, sizes in bytes per row. ")
            .Append("\"Stored\" is the average pg_column_size of the payload, \"raw\" its octet_length, \"table\" is pg_table_size (heap and TOAST) per row after the write window.\n\n");
        report.Append("| Kind | Payload | Arm | Write | vs extended | Write WAL | Dispatch | vs extended | Dispatch WAL | Stored / raw | Table |\n");
        report.Append("|---|---:|---|---:|---:|---:|---:|---:|---:|---:|---:|\n");
        foreach (var cell in runs.GroupBy(r => (r.Kind, r.Size)))
        {
            var baseline = cell.Where(r => r.Arm == Arms[0]).ToArray();
            var (baseWrite, baseDispatch) = (Median(baseline.Select(r => r.WriteRate)), Median(baseline.Select(r => r.DispatchRate)));
            foreach (var arm in Arms)
            {
                var of = cell.Where(r => r.Arm == arm).ToArray();
                var (write, dispatch) = (Median(of.Select(r => r.WriteRate)), Median(of.Select(r => r.DispatchRate)));
                report.Append(Inv, $"| {cell.Key.Kind} | {cell.Key.Size} | {arm} | {F(write)} ({F(of.Min(r => r.WriteRate))} to {F(of.Max(r => r.WriteRate))}) | {write / baseWrite:F2}x | {F(Median(of.Select(r => r.WriteWalPerMessage)))} | ")
                    .Append(Inv, $"{F(dispatch)} ({F(of.Min(r => r.DispatchRate))} to {F(of.Max(r => r.DispatchRate))}) | {dispatch / baseDispatch:F2}x | {F(Median(of.Select(r => r.DispatchWalPerMessage)))} | ")
                    .Append(Inv, $"{F(Median(of.Select(r => r.StoredBytes)))} / {F(Median(of.Select(r => r.RawBytes)))} | {F(Median(of.Select(r => r.TableBytesPerRow)))} |\n");
            }
        }
        report.Append("\n## Environment\n\n| | |\n|---|---|\n");
        foreach (var (key, value) in environment) report.Append(Inv, $"| {key} | {value} |\n");
        return report.ToString();
    }

    private static double Median(IEnumerable<double> values)
    {
        var sorted = values.Order().ToArray();
        return sorted.Length % 2 == 1 ? sorted[sorted.Length / 2] : (sorted[sorted.Length / 2 - 1] + sorted[sorted.Length / 2]) / 2;
    }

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
