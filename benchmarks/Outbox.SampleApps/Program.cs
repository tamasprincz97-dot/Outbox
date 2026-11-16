using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Npgsql;
using RabbitMQ.Client;

namespace Outbox.SampleApps;

// One HTTP request the generator made. Times are UTC; Scheduled is when an open-loop request was due (closed loop: Start).
internal sealed record Req(string Phase, int Round, string Op, Guid[] OrderIds, DateTime Scheduled, DateTime Start, DateTime End,
    int Status, Guid MessageId, string? Error);

// One event delivered through the samples, joined from the databases after its phase drained.
internal sealed record Msg(string Phase, int Round, string Kind, Guid MessageId, Guid OrderId, DateTime ReqScheduled, DateTime ReqStart,
    DateTime Enqueued, DateTime? Published, DateTime? Shipping, DateTime? Billing);

// One order through the whole flow: placed, billed, captured, marked paid.
internal sealed record Life(int Round, Guid OrderId, DateTime Scheduled, DateTime PlaceEnd, DateTime PaymentSeen, DateTime CaptureStart,
    DateTime CaptureEnd, DateTime PaidSeen);

internal sealed record PhaseInfo(string Name, int Round, string Kind, double TargetRate, int Concurrency, DateTime Start, DateTime End,
    DateTime Drained, int Missing, double SchedulerMaxLagMs, Dictionary<string, double> AppCpuSeconds, double HostBusySeconds);

internal static class Program
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private static string[] _args = [];
    private static string Arg(string name, string fallback) => Array.IndexOf(_args, name) is var i and >= 0 && i + 1 < _args.Length ? _args[i + 1] : fallback;
    private static double Num(string name, double fallback) => double.Parse(Arg(name, fallback.ToString(CultureInfo.InvariantCulture)), CultureInfo.InvariantCulture);

    private static readonly string Pg = Environment.GetEnvironmentVariable("SAMPLE_PG") ?? "Host=127.0.0.1;Port=55442;Username=postgres;Password=sample";
    private static readonly string Api = Environment.GetEnvironmentVariable("SAMPLE_API") ?? "http://127.0.0.1:5080";
    private static readonly string BillingApi = Environment.GetEnvironmentVariable("SAMPLE_BILLING") ?? "http://127.0.0.1:5081";
    private static readonly HttpClient Http = new(new SocketsHttpHandler { MaxConnectionsPerServer = 512, PooledConnectionLifetime = TimeSpan.FromMinutes(10) })
        { Timeout = TimeSpan.FromSeconds(30) };

    private static NpgsqlDataSource _orders = null!, _shipping = null!, _billing = null!;
    private static readonly List<Req> Requests = [];
    private static readonly List<Msg> Messages = [];
    private static readonly List<Life> Lives = [];
    private static readonly List<PhaseInfo> Phases = [];
    private static int _seq;

    public static async Task<int> Main(string[] args)
    {
        _args = args;
        CultureInfo.DefaultThreadCurrentCulture = CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        var runDir = Path.GetFullPath(Arg("--run", "results/manual"));
        Directory.CreateDirectory(runDir);
        if (args.FirstOrDefault() == "report") { Report.Write(runDir); return 0; }

        _orders = NpgsqlDataSource.Create(Pg + ";Database=orders;Application Name=bench");
        _shipping = NpgsqlDataSource.Create(Pg + ";Database=shipping;Application Name=bench");
        _billing = NpgsqlDataSource.Create(Pg + ";Database=billing;Application Name=bench");

        var rounds = (int)Num("--rounds", 3);
        var duration = TimeSpan.FromSeconds(Num("--duration", 20));
        var rates = Arg("--rates", "20,50,100").Split(',').Select(double.Parse).ToArray();
        var closed = (int)Num("--closed", 8);
        var bulkSize = (int)Num("--bulk-size", 10);
        var bulkRate = Num("--bulk-rate", 10);
        var cancelRate = Num("--cancel-rate", 50);
        var captureRate = Num("--capture-rate", 50);
        var lifeRate = Num("--lifecycle-rate", 10);

        await File.WriteAllTextAsync(Path.Combine(runDir, "environment.json"), JsonSerializer.Serialize(await Environment_(), Json));

        Console.WriteLine("floors: database commit and broker confirm, outside the samples");
        await Floors(runDir);

        // Every operation once warm (JIT, connection pools, prepared statements, MassTransit's publish topology), not reported.
        Console.WriteLine("warmup");
        var warm = await RunPhase("warmup", 0, "closed", 0, closed,
            async () => await ClosedLoop("warmup", 0, closed, TimeSpan.FromSeconds(10), Place), placedKind: true);
        var warmPool = new Queue<Guid>(warm.Where(r => r.Status is >= 200 and < 300).SelectMany(r => r.OrderIds));
        await RunPhase("warmup-bulk", 0, "open", 5, 0, async () => await OpenLoop("warmup-bulk", 0, 5, TimeSpan.FromSeconds(3),
            (p, r, s) => Bulk(p, r, s, bulkSize)), placedKind: true);
        await RunPhase("warmup-cancel", 0, "open", 20, 0, async () => await OpenLoop("warmup-cancel", 0, 20, TimeSpan.FromSeconds(3),
            (p, r, s) => Cancel(p, r, s, Take(warmPool))), cancelKind: true);
        await RunPhase("warmup-capture", 0, "open", 20, 0, async () => await OpenLoop("warmup-capture", 0, 20, TimeSpan.FromSeconds(3),
            (p, r, s) => Capture(p, r, s, Take(warmPool))), captureKind: true);
        await RunPhase("warmup-lifecycle", 0, "open", 5, 0, async () => await Lifecycle(0, 5, TimeSpan.FromSeconds(3)),
            placedKind: true, captureKind: true);

        for (var round = 1; round <= rounds; round++)
        {
            var pool = new List<Guid>();
            foreach (var rate in rates)
            {
                var reqs = await RunPhase($"place-open-{rate}", round, "open", rate, 0,
                    async () => await OpenLoop($"place-open-{rate}", round, rate, duration, Place), placedKind: true);
                pool.AddRange(reqs.Where(r => r.Status is >= 200 and < 300).SelectMany(r => r.OrderIds));
            }
            await RunPhase($"place-closed-{closed}", round, "closed", 0, closed,
                async () => await ClosedLoop($"place-closed-{closed}", round, closed, duration, Place), placedKind: true);
            await RunPhase($"bulk-{bulkSize}", round, "open", bulkRate, 0,
                async () => await OpenLoop($"bulk-{bulkSize}", round, bulkRate, duration, (p, r, s) => Bulk(p, r, s, bulkSize)), placedKind: true);

            var cancelN = Math.Min((int)(cancelRate * duration.TotalSeconds), pool.Count / 2);
            var toCancel = new Queue<Guid>(pool.Take(cancelN));
            var toCapture = new Queue<Guid>(pool.Skip(cancelN));
            await RunPhase("cancel", round, "open", cancelRate, 0,
                async () => await OpenLoop("cancel", round, cancelN / duration.TotalSeconds, duration, (p, r, s) => Cancel(p, r, s, Take(toCancel))),
                cancelKind: true);
            var captureN = Math.Min((int)(captureRate * duration.TotalSeconds), toCapture.Count);
            await RunPhase("capture", round, "open", captureRate, 0,
                async () => await OpenLoop("capture", round, captureN / duration.TotalSeconds, duration, (p, r, s) => Capture(p, r, s, Take(toCapture))),
                captureKind: true);
            await RunPhase("lifecycle", round, "open", lifeRate, 0, async () => await Lifecycle(round, lifeRate, duration),
                placedKind: true, captureKind: true);
        }

        await WriteCsv(runDir);
        await File.WriteAllTextAsync(Path.Combine(runDir, "phases.json"), JsonSerializer.Serialize(Phases, Json));
        Console.WriteLine($"load done: {Requests.Count} requests, {Messages.Count} messages; stop the apps, then run `report`");
        return Phases.Any(p => p.Missing > 0) || Requests.Any(r => r.Status is < 200 or >= 300) ? 2 : 0;
    }

    private static Guid Take(Queue<Guid> queue) { lock (queue) return queue.Dequeue(); }

    // ---------------------------------------------------------------- phases

    private static async Task<List<Req>> RunPhase(string name, int round, string kind, double rate, int concurrency, Func<Task<List<Req>>> load,
        bool placedKind = false, bool cancelKind = false, bool captureKind = false)
    {
        var cpu0 = Cpu.Sample();
        var start = DateTime.UtcNow;
        _lag = 0;
        var reqs = await load();
        var end = DateTime.UtcNow;
        lock (Requests) Requests.AddRange(reqs);
        var expected = new List<(Guid OrderId, Req Req, int Type)>();
        foreach (var r in reqs.Where(r => r.Status is >= 200 and < 300))
        {
            if (placedKind && r.Op is "place" or "bulk") expected.AddRange(r.OrderIds.Select(o => (o, r, 1)));
            if (cancelKind && r.Op == "cancel") expected.Add((r.OrderIds[0], r, 2));
        }
        var captures = captureKind ? reqs.Where(r => r.Op == "capture" && r.Status is >= 200 and < 300).ToList() : [];
        var missing = await Drain(name, round, expected, captures);
        var drained = DateTime.UtcNow;
        var cpu1 = Cpu.Sample();
        var info = new PhaseInfo(name, round, kind, rate, concurrency, start, end, drained, missing, _lag,
            cpu1.Apps.ToDictionary(a => a.Key, a => a.Value - cpu0.Apps.GetValueOrDefault(a.Key)), cpu1.HostBusy - cpu0.HostBusy);
        Phases.Add(info);
        var ok = reqs.Count(r => r.Status is >= 200 and < 300);
        var lat = reqs.Select(r => (r.End - r.Start).TotalMilliseconds).Order().ToArray();
        Console.WriteLine($"[{DateTime.Now:HH:mm:ss}] r{round} {name}: {ok}/{reqs.Count} ok, {ok / (end - start).TotalSeconds:F0} req/s, " +
                          $"p50={P(lat, .5):F1} p99={P(lat, .99):F1} ms, drained in {(drained - end).TotalSeconds:F1} s, missing={missing}, lag={_lag:F0} ms");
        return reqs;
    }

    private static double _lag;

    private static async Task<List<Req>> OpenLoop(string phase, int round, double rate, TimeSpan duration, Func<string, int, DateTime, Task<Req>> op)
    {
        var n = (int)Math.Round(rate * duration.TotalSeconds);
        var tasks = new List<Task<Req>>(n);
        var clock = Stopwatch.StartNew();
        var t0 = DateTime.UtcNow;
        for (var i = 0; i < n; i++)
        {
            var due = TimeSpan.FromSeconds(i / rate);
            var wait = due - clock.Elapsed;
            if (wait > TimeSpan.FromMilliseconds(1)) await Task.Delay(wait);
            _lag = Math.Max(_lag, (clock.Elapsed - due).TotalMilliseconds);
            var scheduled = t0 + due;
            tasks.Add(Task.Run(() => op(phase, round, scheduled)));
        }
        return [.. await Task.WhenAll(tasks)];
    }

    private static async Task<List<Req>> ClosedLoop(string phase, int round, int concurrency, TimeSpan duration, Func<string, int, DateTime, Task<Req>> op)
    {
        var deadline = DateTime.UtcNow + duration;
        var workers = Enumerable.Range(0, concurrency).Select(_ => Task.Run(async () =>
        {
            var mine = new List<Req>();
            while (DateTime.UtcNow < deadline) mine.Add(await op(phase, round, DateTime.UtcNow));
            return mine;
        }));
        return [.. (await Task.WhenAll(workers)).SelectMany(x => x)];
    }

    // ---------------------------------------------------------------- operations

    private static async Task<Req> Send(string phase, int round, string op, DateTime scheduled, HttpMethod method, string url, string? body,
        Func<JsonElement, (Guid[] Orders, Guid Message)> parse, Guid[]? known = null)
    {
        var start = DateTime.UtcNow;
        try
        {
            using var request = new HttpRequestMessage(method, url);
            if (body is not null) request.Content = new StringContent(body, Encoding.UTF8, "application/json");
            using var response = await Http.SendAsync(request);
            var text = await response.Content.ReadAsStringAsync();
            var end = DateTime.UtcNow;
            if (!response.IsSuccessStatusCode)
                return new Req(phase, round, op, known ?? [], scheduled, start, end, (int)response.StatusCode, Guid.Empty, text.Length > 200 ? text[..200] : text);
            // The parsers copy the ids out, so the document's pooled buffers go back here.
            using var document = JsonDocument.Parse(text);
            var (orders, message) = parse(document.RootElement);
            return new Req(phase, round, op, known ?? orders, scheduled, start, end, (int)response.StatusCode, message, null);
        }
        catch (Exception e)
        {
            return new Req(phase, round, op, known ?? [], scheduled, start, DateTime.UtcNow, -1, Guid.Empty, e.GetType().Name + ": " + e.Message);
        }
    }

    private static string OrderJson() => $$"""{"customer":"bench-{{Interlocked.Increment(ref _seq)}}","total":12.5}""";

    private static Task<Req> Place(string phase, int round, DateTime scheduled) =>
        Send(phase, round, "place", scheduled, HttpMethod.Post, $"{Api}/orders", OrderJson(), e => ([e.GetProperty("id").GetGuid()], Guid.Empty));

    private static Task<Req> Bulk(string phase, int round, DateTime scheduled, int size) =>
        Send(phase, round, "bulk", scheduled, HttpMethod.Post, $"{Api}/orders/bulk",
            "[" + string.Join(",", Enumerable.Range(0, size).Select(_ => OrderJson())) + "]",
            e => ([.. e.EnumerateArray().Select(o => o.GetProperty("id").GetGuid())], Guid.Empty));

    private static Task<Req> Cancel(string phase, int round, DateTime scheduled, Guid order) =>
        Send(phase, round, "cancel", scheduled, HttpMethod.Post, $"{Api}/orders/{order}/cancel", """{"reason":"bench"}""",
            _ => ([order], Guid.Empty), [order]);

    private static Task<Req> Capture(string phase, int round, DateTime scheduled, Guid order) =>
        Send(phase, round, "capture", scheduled, HttpMethod.Post, $"{BillingApi}/payments/{order}/capture", null,
            e => ([order], e.GetProperty("messageId").GetGuid()), [order]);

    // The whole flow per order: place; wait until billing holds its pending payment; capture; wait until shipping marks it paid.
    // The waits poll the databases every 5 ms for all orders in flight together, so each observation is late by up to 5 ms
    // plus one query.
    private static async Task<List<Req>> Lifecycle(int round, double rate, TimeSpan duration)
    {
        using var watcher = new Watcher();
        var lives = new ConcurrentBag<Life>();
        var captures = new ConcurrentBag<Req>();
        var reqs = await OpenLoop("lifecycle", round, rate, duration, async (phase, r, scheduled) =>
        {
            var place = await Place(phase, r, scheduled);
            if (place.Status is < 200 or >= 300) return place;
            var order = place.OrderIds[0];
            var paymentSeen = await watcher.Wait(watcher.Pending, order);
            var capture = await Capture(phase, r, DateTime.UtcNow, order);
            captures.Add(capture);
            if (capture.Status is >= 200 and < 300)
            {
                var paidSeen = await watcher.Wait(watcher.Paid, order);
                lives.Add(new Life(r, order, scheduled, place.End, paymentSeen, capture.Start, capture.End, paidSeen));
            }
            return place;
        });
        lock (Lives) Lives.AddRange(lives);
        return [.. reqs, .. captures];
    }

    private sealed class Watcher : IDisposable
    {
        public readonly ConcurrentDictionary<Guid, TaskCompletionSource<DateTime>> Pending = new(), Paid = new();
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _loop;

        public Watcher() => _loop = Task.Run(Loop);

        public Task<DateTime> Wait(ConcurrentDictionary<Guid, TaskCompletionSource<DateTime>> set, Guid order) =>
            set.GetOrAdd(order, _ => new TaskCompletionSource<DateTime>(TaskCreationOptions.RunContinuationsAsynchronously)).Task
                .WaitAsync(TimeSpan.FromSeconds(120));

        private async Task Loop()
        {
            while (!_stop.IsCancellationRequested)
            {
                await Poll(Pending, _billing, "SELECT order_id FROM payments WHERE order_id = ANY($1) AND status = 'pending'");
                await Poll(Paid, _shipping, "SELECT order_id FROM shipments WHERE order_id = ANY($1) AND paid_at IS NOT NULL");
                try { await Task.Delay(5, _stop.Token); } catch (OperationCanceledException) { }
            }
        }

        private static async Task Poll(ConcurrentDictionary<Guid, TaskCompletionSource<DateTime>> set, NpgsqlDataSource db, string sql)
        {
            var waiting = set.Where(p => !p.Value.Task.IsCompleted).Select(p => p.Key).ToArray();
            if (waiting.Length == 0) return;
            await using var command = db.CreateCommand(sql);
            command.Parameters.Add(new NpgsqlParameter { Value = waiting });
            await using var reader = await command.ExecuteReaderAsync();
            var now = DateTime.UtcNow;
            while (await reader.ReadAsync()) set[reader.GetGuid(0)].TrySetResult(now);
        }

        public void Dispose() { _stop.Cancel(); _loop.Wait(); }
    }

    // ---------------------------------------------------------------- joining the delivery timestamps

    // Waits until every expected event has its inbox marker in each consumer that receives it, then records one Msg per event.
    private static async Task<int> Drain(string phase, int round, List<(Guid OrderId, Req Req, int Type)> expected, List<Req> captures)
    {
        // The order events' ids are the outbox rows' ids; the producer does not return them, so find them by correlation id.
        var rows = new Dictionary<(Guid, int), (Guid Id, DateTime? Published)>();
        var deadline = DateTime.UtcNow.AddSeconds(180);
        var shipping = new Dictionary<Guid, DateTime>();
        var billing = new Dictionary<Guid, DateTime>();
        while (true)
        {
            rows = await OrderRows(expected.Select(e => e.OrderId).Distinct().ToArray());
            var ids = expected.Where(e => rows.ContainsKey((e.OrderId, e.Type))).Select(e => rows[(e.OrderId, e.Type)].Id)
                .Concat(captures.Select(c => c.MessageId)).ToArray();
            shipping = await Receipts(_shipping, ids);
            billing = await Receipts(_billing, expected.Where(e => e.Type == 1 && rows.ContainsKey((e.OrderId, 1))).Select(e => rows[(e.OrderId, 1)].Id).ToArray());
            var placed = expected.Count(e => e.Type == 1);
            var done = expected.All(e => rows.ContainsKey((e.OrderId, e.Type))) && shipping.Count >= expected.Count + captures.Count && billing.Count >= placed;
            if (done && rows.Values.All(r => r.Published is not null)) break;
            if (DateTime.UtcNow > deadline) break;
            await Task.Delay(200);
        }
        var missing = 0;
        lock (Messages)
        {
            foreach (var (order, req, type) in expected)
            {
                if (!rows.TryGetValue((order, type), out var row)) { missing++; continue; }
                var ship = shipping.TryGetValue(row.Id, out var s) ? s : (DateTime?)null;
                var bill = type == 1 ? billing.TryGetValue(row.Id, out var b) ? b : (DateTime?)null : null;
                // A row the consumers received but whose outcome was not saved by the deadline has no publish sample.
                if (ship is null || (type == 1 && bill is null) || row.Published is null) missing++;
                Messages.Add(new Msg(phase, round, type == 1 ? "OrderPlaced" : "OrderCancelled", row.Id, order, req.Scheduled, req.Start,
                    V7(row.Id), row.Published, ship, bill));
            }
            foreach (var c in captures)
            {
                var ship = shipping.TryGetValue(c.MessageId, out var s) ? s : (DateTime?)null;
                if (ship is null) missing++;
                Messages.Add(new Msg(phase, round, "PaymentCaptured", c.MessageId, c.OrderIds[0], c.Scheduled, c.Start, V7(c.MessageId), null, ship, null));
            }
        }
        return missing;
    }

    private static async Task<Dictionary<(Guid, int), (Guid, DateTime?)>> OrderRows(Guid[] orders)
    {
        var rows = new Dictionary<(Guid, int), (Guid, DateTime?)>();
        if (orders.Length == 0) return rows;
        await using var command = _orders.CreateCommand(
            "SELECT correlation_id, type_id, id, processed_on_utc FROM outbox.outbox_messages WHERE correlation_id = ANY($1)");
        command.Parameters.Add(new NpgsqlParameter { Value = orders });
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
            rows[(reader.GetGuid(0), reader.GetInt32(1))] = (reader.GetGuid(2), reader.IsDBNull(3) ? null : reader.GetFieldValue<DateTime>(3));
        return rows;
    }

    private static async Task<Dictionary<Guid, DateTime>> Receipts(NpgsqlDataSource db, Guid[] ids)
    {
        var receipts = new Dictionary<Guid, DateTime>();
        if (ids.Length == 0) return receipts;
        await using var command = db.CreateCommand("SELECT message_id, processed_on_utc FROM outbox.inbox_messages WHERE message_id = ANY($1)");
        command.Parameters.Add(new NpgsqlParameter { Value = ids });
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync()) receipts[reader.GetGuid(0)] = reader.GetFieldValue<DateTime>(1);
        return receipts;
    }

    /// <summary>The creation time a version 7 UUID carries: its first 48 bits, Unix milliseconds.</summary>
    internal static DateTime V7(Guid id) =>
        DateTime.UnixEpoch.AddMilliseconds(long.Parse(id.ToString("N")[..12], NumberStyles.HexNumber));

    // ---------------------------------------------------------------- floors and environment

    // What the hardware gives without the samples: one autocommitted INSERT (a WAL flush), and one persistent publish
    // with its broker confirm. The sample operations cannot be faster than these.
    private static async Task Floors(string runDir)
    {
        var lines = new List<string> { "floor,i,ms" };
        await using (var setup = _orders.CreateCommand("CREATE TABLE IF NOT EXISTS bench_commit_floor (id uuid PRIMARY KEY, body text)"))
            await setup.ExecuteNonQueryAsync();
        await using (var connection = await _orders.OpenConnectionAsync())
            for (var i = 0; i < 1100; i++)
            {
                await using var insert = new NpgsqlCommand("INSERT INTO bench_commit_floor VALUES ($1, 'x')", connection) { Parameters = { new() { Value = Guid.CreateVersion7() } } };
                var t = Stopwatch.GetTimestamp();
                await insert.ExecuteNonQueryAsync();
                if (i >= 100) lines.Add(FormattableString.Invariant($"db-commit,{i},{Stopwatch.GetElapsedTime(t).TotalMilliseconds:R}"));
            }
        await using (var drop = _orders.CreateCommand("DROP TABLE bench_commit_floor")) await drop.ExecuteNonQueryAsync();

        var factory = new ConnectionFactory
        {
            HostName = Environment.GetEnvironmentVariable("SAMPLE_RABBIT_HOST") ?? "127.0.0.1",
            Port = int.Parse(Environment.GetEnvironmentVariable("SAMPLE_RABBIT_PORT") ?? "55673", CultureInfo.InvariantCulture),
            UserName = "sample", Password = "sample",
        };
        await using (var connection = await factory.CreateConnectionAsync("bench-floor"))
        await using (var channel = await connection.CreateChannelAsync(new CreateChannelOptions(publisherConfirmationsEnabled: true, publisherConfirmationTrackingEnabled: true)))
        {
            await channel.QueueDeclareAsync("bench.floor", durable: true, exclusive: false, autoDelete: false);
            var body = new byte[200];
            var props = new BasicProperties { Persistent = true };
            for (var i = 0; i < 1100; i++)
            {
                var t = Stopwatch.GetTimestamp();
                await channel.BasicPublishAsync("", "bench.floor", mandatory: true, props, body);
                if (i >= 100) lines.Add(FormattableString.Invariant($"broker-confirm,{i},{Stopwatch.GetElapsedTime(t).TotalMilliseconds:R}"));
            }
            await channel.QueueDeleteAsync("bench.floor");
        }
        await File.WriteAllLinesAsync(Path.Combine(runDir, "floors.csv"), lines);
    }

    private static async Task<Dictionary<string, object?>> Environment_()
    {
        var env = new Dictionary<string, object?>
        {
            ["utc"] = DateTime.UtcNow.ToString("O"), ["host"] = Environment.MachineName, ["cpus"] = Environment.ProcessorCount,
            ["os"] = System.Runtime.InteropServices.RuntimeInformation.OSDescription, ["dotnet"] = Environment.Version.ToString(),
            ["memory_total_kb"] = File.ReadLines("/proc/meminfo").First().Split(' ', StringSplitOptions.RemoveEmptyEntries)[1],
            ["args"] = string.Join(' ', _args), ["commit"] = Environment.GetEnvironmentVariable("SAMPLE_COMMIT"),
        };
        await using var command = _orders.CreateCommand("SELECT name, setting FROM pg_settings WHERE name = ANY(ARRAY['fsync','synchronous_commit','wal_level','shared_buffers','server_version'])");
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync()) env["pg." + reader.GetString(0)] = reader.GetString(1);
        return env;
    }

    private static async Task WriteCsv(string runDir)
    {
        static string T(DateTime? t) => t?.ToString("O") ?? "";
        await File.WriteAllLinesAsync(Path.Combine(runDir, "requests.csv"), Requests.Select(r =>
                $"{r.Phase},{r.Round},{r.Op},{r.OrderIds.Length},{T(r.Scheduled)},{T(r.Start)},{T(r.End)},{r.Status},{r.MessageId}")
            .Prepend("phase,round,op,orders,scheduled,start,end,status,message_id"));
        await File.WriteAllLinesAsync(Path.Combine(runDir, "messages.csv"), Messages.Select(m =>
                $"{m.Phase},{m.Round},{m.Kind},{m.MessageId},{m.OrderId},{T(m.ReqScheduled)},{T(m.ReqStart)},{T(m.Enqueued)},{T(m.Published)},{T(m.Shipping)},{T(m.Billing)}")
            .Prepend("phase,round,kind,message_id,order_id,req_scheduled,req_start,enqueued,published,shipping_received,billing_received"));
        await File.WriteAllLinesAsync(Path.Combine(runDir, "lifecycle.csv"), Lives.Select(l =>
                $"{l.Round},{l.OrderId},{T(l.Scheduled)},{T(l.PlaceEnd)},{T(l.PaymentSeen)},{T(l.CaptureStart)},{T(l.CaptureEnd)},{T(l.PaidSeen)}")
            .Prepend("round,order_id,scheduled,place_end,payment_seen,capture_start,capture_end,paid_seen"));
        var errors = Requests.Where(r => r.Error is not null).GroupBy(r => (r.Op, r.Status, r.Error)).Select(g => $"{g.Count()} x {g.Key}");
        await File.WriteAllLinesAsync(Path.Combine(runDir, "errors.txt"), errors);
    }

    internal static double P(double[] sorted, double q) => sorted.Length == 0 ? double.NaN : sorted[Math.Clamp((int)Math.Ceiling(q * sorted.Length) - 1, 0, sorted.Length - 1)];
}

/// <summary>CPU seconds of each sample app (SAMPLE_PIDS="api=123,worker=456") and of the whole host, from /proc.</summary>
internal static class Cpu
{
    private static readonly double Hz = 100; // USER_HZ, 100 on Linux x86-64 and arm64

    public static (Dictionary<string, double> Apps, double HostBusy) Sample()
    {
        var apps = new Dictionary<string, double>();
        foreach (var pair in (Environment.GetEnvironmentVariable("SAMPLE_PIDS") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            var (name, pid) = (pair.Split('=')[0], pair.Split('=')[1]);
            try
            {
                var stat = File.ReadAllText($"/proc/{pid}/stat");
                var fields = stat[(stat.LastIndexOf(')') + 2)..].Split(' ');
                apps[name] = (double.Parse(fields[11]) + double.Parse(fields[12])) / Hz; // utime, stime
            }
            catch (IOException) { }
        }
        var cpu = File.ReadLines("/proc/stat").First().Split(' ', StringSplitOptions.RemoveEmptyEntries).Skip(1).Select(double.Parse).ToArray();
        var busy = cpu.Sum() - cpu[3] - cpu[4]; // minus idle and iowait
        return (apps, busy / Hz);
    }
}
