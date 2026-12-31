using System.Diagnostics; using System.Text.Json; using System.Text.Json.Serialization; using System.Threading.Channels; using Hot; using Contracts; using MassTransit; using Microsoft.Extensions.DependencyInjection; using Microsoft.Extensions.Hosting; using Microsoft.Extensions.Logging; using Npgsql; using NpgsqlTypes; using Princz.Outbox; using Princz.Outbox.Persistence.Npgsql; using RabbitMQ.Client; using Host = Hot.Host;
var W = args[0]; var mode = args[1]; var n = int.Parse(args[2]); var size = int.Parse(args[3]); var rounds = int.Parse(args[4]); var arms = args[5].Split(','); const int Warm = 3000, Workers = 8; const string Q = "hot";
await using var db = NpgsqlDataSource.Create("Host=127.0.0.1;Port=56732;Username=postgres;Password=probe;Maximum Pool Size=60;Max Auto Prepare=50;Auto Prepare Min Usages=2;No Reset On Close=true;Include Failed Batched Command=true");
async Task Sql(string s) { await using var c = db.CreateCommand(s); await c.ExecuteNonQueryAsync(); } async Task<long> Count(string s) { await using var c = db.CreateCommand(s); return Convert.ToInt64(await c.ExecuteScalarAsync()); }
await Sql(File.ReadAllText(W + "/Princz.Outbox.Persistence.Npgsql/outbox.sql")); await Sql("CREATE TABLE IF NOT EXISTS shipments (message_id uuid, order_id bigint)");
MessageTypeHelper.Add(1, typeof(OrderPlaced)); MessageTypeHelper.Add(2, typeof(ShipmentRequested));
var services = new ServiceCollection(); services.AddLogging(); services.AddNpgsqlInboxServices(db); services.AddSingleton<IOutboxSerializer>(SystemTextJsonOutboxSerializer.CreateSourceGenerated(new(JsonSerializerDefaults.Web), Json.Default)); services.AddNpgsqlOutboxServices(db); await using var sp = services.BuildServiceProvider(); var outbox = sp.GetRequiredService<IOutbox>(); 
var f = new ConnectionFactory { Uri = new("amqp://guest:guest@127.0.0.1:56720") }; await using var conn = await f.CreateConnectionAsync(); await using var pub = await f.CreateConnectionAsync();
var ch = await pub.CreateChannelAsync(new CreateChannelOptions(true, true));
async Task<Guid[]> Fill(string q, int count, Guid[]? ids = null)
{
    await ch.QueueDeleteAsync(q); await ch.QueueDeclareAsync(q, true, false, false, new Dictionary<string, object?> { ["x-queue-type"] = "quorum" }); return await Send(q, count, ids);
}
async Task<Guid[]> Send(string q, int count, Guid[]? ids)
{
    ids ??= Enumerable.Range(0, count).Select(_ => OutboxMessageIds.New()).ToArray(); var note = new string('x', Math.Max(0, size - 90)); var list = new List<Task>();
    for (var i = 0; i < count; i++) { list.Add(ch.BasicPublishAsync("", q, false, new BasicProperties { MessageId = ids[i].ToString(), Type = "orders.placed.v1", ContentType = "application/json", DeliveryMode = DeliveryModes.Persistent }, JsonSerializer.SerializeToUtf8Bytes(new OrderPlaced(ids[i], i, note), Json.Default.OrderPlaced)).AsTask()); if (list.Count == 1000) { await Task.WhenAll(list); list.Clear(); } }
    await Task.WhenAll(list); return ids;
}
Route Ship() => new Route<OrderPlaced>(new ShipOrder(), Json.Default.OrderPlaced) { Type = "orders.placed.v1", Consumer = 101 };
if (mode == "check") // correctness: duplicates within and between queues, two hosts at once, one consumer number
{
    await Sql("TRUNCATE shipments, outbox.inbox_messages, outbox.outbox_messages"); var ids = await Fill(Q, n); await Fill(Q + "2", n, ids); await Send(Q, n / 10, ids[..(n / 10)]); var total = 2 * n + n / 10; var seen = 0; var done = new TaskCompletionSource();
    var hosts = new[] { new Host(conn, db, 16, Workers, Ship()), new Host(conn, db, 16, Workers, Ship()) }; foreach (var h in hosts) h.OnCommitted = k => { if (Interlocked.Add(ref seen, k) == total) done.TrySetResult(); };
    await Task.WhenAll(hosts[0].StartAsync(Q), hosts[1].StartAsync(Q + "2")); await done.Task.WaitAsync(TimeSpan.FromSeconds(100)); foreach (var h in hosts) await h.StopAsync();
    Console.WriteLine($"deliveries {total}, markers {await Count("SELECT count(*) FROM outbox.inbox_messages")}, effects {await Count("SELECT count(*) FROM shipments")}, distinct {await Count("SELECT count(DISTINCT message_id) FROM shipments")}, events {await Count("SELECT count(*) FROM outbox.outbox_messages")}, expected {n}; groups {hosts.Sum(h => h.Groups)}, fallbacks {hosts.Sum(h => h.Fallbacks)}"); return;
}
if (mode == "poison") // 1% handlers that throw, 1% statements that fail, 5% repeated, delivery limit 3
{
    await Sql("DROP TABLE IF EXISTS shipments; CREATE TABLE shipments (message_id uuid, order_id bigint CHECK (order_id % 100 <> 98)); TRUNCATE outbox.inbox_messages, outbox.outbox_messages");
    await ch.QueueDeleteAsync(Q); await ch.QueueDeleteAsync(Q + "dead"); await ch.QueueDeclareAsync(Q + "dead", true, false, false); await ch.QueueDeclareAsync(Q, true, false, false, new Dictionary<string, object?> { ["x-queue-type"] = "quorum", ["x-delivery-limit"] = 3, ["x-dead-letter-exchange"] = "", ["x-dead-letter-routing-key"] = Q + "dead" });
    ShipOrder.Poison = true; var ids = await Send(Q, n, null); await Send(Q, n / 20, ids[..(n / 20)]); var h = new Host(conn, db, 16, Workers, Ship()); await h.StartAsync(Q); uint left = 1; var idle = 0;
    for (var i = 0; i < 80 && idle < 3; i++) { await Task.Delay(500); left = await ch.MessageCountAsync(Q); idle = left == 0 ? idle + 1 : 0; } await h.StopAsync();
    Console.WriteLine($"effects {await Count("SELECT count(*) FROM shipments")} distinct {await Count("SELECT count(DISTINCT message_id) FROM shipments")} expected {n * 98 / 100}; events {await Count("SELECT count(*) FROM outbox.outbox_messages")}; markers {await Count("SELECT count(*) FROM outbox.inbox_messages")}; dead {await ch.MessageCountAsync(Q + "dead")}, left {await ch.MessageCountAsync(Q)}; groups {h.Groups}, batches {h.Batches}, with claim first {h.Fallbacks}, rejected {h.Rejected}");
    await Sql("DROP TABLE shipments"); return;
}
for (var round = 0; round < rounds; round++) for (var a = 0; a < arms.Length; a++)
{
    var arm = arms[(a + round) % arms.Length]; await Fill(Q, n + Warm); await Sql("TRUNCATE shipments, outbox.inbox_messages, outbox.outbox_messages"); GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
    M.Reset(Warm, n); Func<Task> stop;
    switch (arm)
    {
        case "floor": case "floord": { var c = await conn.CreateChannelAsync(); await c.BasicQosAsync(0, 128, false); await c.BasicConsumeAsync(Q, false, arm == "floor" ? new Floor(c) : new FloorD(c)); stop = () => c.CloseAsync(); break; }
        case "new1": case "new16": { var h = new Host(conn, db, arm.EndsWith("16") ? 16 : 1, Workers, Ship()) { OnCommitted = M.Tick }; await h.StartAsync(Q); stop = h.StopAsync; break; }
        case "raw1": case "raw16": { var h = new Host(conn, db, arm == "raw16" ? 16 : 1, Workers, Ship()) { OnCommitted = M.Tick }; await h.StartRawAsync(56720, Q); stop = h.StopRawAsync; break; }
        case "floorr": { Raw raw = null!; raw = new((tag, _, _, _, _) => { raw.Ack(tag); _ = raw.FlushAsync(); M.Tick(1); }); await raw.StartAsync(56720, Q, 128); stop = raw.StopAsync; break; }
        case "loop1": case "loop16": stop = await Loop.StartAsync(conn, Q, arm == "loop1" ? 1 : 16, sp.GetRequiredService<IInboxRepository>(), outbox); break;
        case "mt": 
        {
            var b = Microsoft.Extensions.Hosting.Host.CreateApplicationBuilder(); b.Logging.ClearProviders(); b.Services.AddNpgsqlInboxServices(db); b.Services.AddSingleton(outbox);
            b.Services.AddMassTransit(x => { x.AddConsumer<MtShip>(); x.UsingRabbitMq((ctx, cfg) => { cfg.Host(new Uri("amqp://guest:guest@127.0.0.1:56720")); cfg.ReceiveEndpoint(Q, e => { e.SetQuorumQueue(); e.ConfigureConsumeTopology = false; e.PrefetchCount = 16; e.ConcurrentMessageLimit = Workers; e.UseRawJsonDeserializer(RawSerializerOptions.AnyMessageType, isDefault: true); e.ConfigureConsumer<MtShip>(ctx); }); }); });
            var host = b.Build(); await host.StartAsync(); stop = async () => { await host.StopAsync(); host.Dispose(); }; break;
        }
        default: throw new(arm);
    }
    var (bytes, time, g0) = await M.Done.Task.WaitAsync(TimeSpan.FromSeconds(25)); await stop(); await Task.Delay(300);
    var eff = arm.StartsWith("floor") ? 0 : await Count("SELECT count(DISTINCT message_id) FROM shipments"); var ev = arm.StartsWith("floor") ? 0 : await Count("SELECT count(*) FROM outbox.outbox_messages");
    Console.WriteLine($"{arm,-7} round {round} {size,5} B: {bytes / (double)n,8:F0} B/msg {n / time.TotalSeconds,8:F0} msg/s gen0 {g0,3} effects {eff} events {ev}");
}
[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)][JsonSerializable(typeof(OrderPlaced))][JsonSerializable(typeof(ShipmentRequested))] partial class Json : JsonSerializerContext;
static class M
{
    static int _seen, _warm, _n; static long _b, _t; static int _g; public static TaskCompletionSource<(long, TimeSpan, int)> Done = new();
    public static void Reset(int warm, int n) { _seen = 0; _warm = warm; _n = n; Done = new(TaskCreationOptions.RunContinuationsAsynchronously); }
    public static void Tick(int k)
    {
        var now = Interlocked.Add(ref _seen, k);
        if (now >= _warm && now - k < _warm) { _g = GC.CollectionCount(0); _t = Stopwatch.GetTimestamp(); _b = GC.GetTotalAllocatedBytes(true); }
        if (now >= _warm + _n && now - k < _warm + _n) { var t = Stopwatch.GetElapsedTime(_t); Done.TrySetResult((GC.GetTotalAllocatedBytes(true) - _b, t, GC.CollectionCount(0) - _g)); }
    }
}
sealed class FloorD(IChannel c) : AsyncDefaultBasicConsumer(c) { public override async Task HandleBasicDeliverAsync(string t, ulong tag, bool r, string e, string k, IReadOnlyBasicProperties p, ReadOnlyMemory<byte> b, CancellationToken ct = default) { GC.KeepAlive(JsonSerializer.Deserialize(b.Span, Json.Default.OrderPlaced)); await Channel.BasicAckAsync(tag, false, ct); M.Tick(1); } }
sealed class Floor(IChannel c) : AsyncDefaultBasicConsumer(c) { public override async Task HandleBasicDeliverAsync(string t, ulong tag, bool r, string e, string k, IReadOnlyBasicProperties p, ReadOnlyMemory<byte> b, CancellationToken ct = default) { await Channel.BasicAckAsync(tag, false, ct); M.Tick(1); } }
// The new API: the handler records its writes and its event.
sealed class ShipOrder : IHandle<OrderPlaced>
{
    public static bool Poison;
    public ValueTask HandleAsync(OrderPlaced m, Hot.MessageContext x, CancellationToken ct)
    {
        if (Poison && m.OrderId % 100 == 99) { x.Execute($"INSERT INTO shipments (message_id, order_id) VALUES ({x.MessageId}, {m.OrderId})"); throw new InvalidOperationException("poison"); }
        x.Execute($"INSERT INTO shipments (message_id, order_id) VALUES ({x.MessageId}, {m.OrderId})"); x.Publish(new ShipmentRequested(m.OrderId), Json.Default.ShipmentRequested, 2); return ValueTask.CompletedTask;
    }
}
sealed class MtShip(IInboxRepository inbox, ILogger<Princz.Outbox.Transport.MassTransit.InboxConsumer<OrderPlaced>> log, IOutbox outbox) : Princz.Outbox.Transport.MassTransit.InboxConsumer<OrderPlaced>(inbox, log)
{
    protected override async Task ConsumeMessage(OrderPlaced m, IInboxProcessingSession session, CancellationToken ct)
    {
        await using var b = new NpgsqlBatch { BatchCommands = { new("INSERT INTO shipments (message_id, order_id) VALUES ($1, $2)") { Parameters = { new NpgsqlParameter<Guid> { TypedValue = m.OutboxMessageId }, new NpgsqlParameter<long> { TypedValue = m.OrderId } } } } };
        await outbox.For(session, b).ExecuteAndInsertAsync(new ShipmentRequested(m.OrderId), ct); M.Tick(1);
    }
}
// Today's recipe: RabbitMQ.Client, a buffer, workers, ProcessBatchAsync, set-based SQL by hand.
static class Loop
{
    readonly record struct D(ulong Tag, OrderPlaced M);
    public static async Task<Func<Task>> StartAsync(IConnection conn, string q, int size, IInboxRepository inbox, IOutbox outbox)
    {
        var c = await conn.CreateChannelAsync(); await c.BasicQosAsync(0, (ushort)(8 * Math.Max(2, size)), false); var buffer = Channel.CreateUnbounded<D>(); var consumer = new RabbitMQ.Client.Events.AsyncEventingBasicConsumer(c);
        consumer.ReceivedAsync += (_, d) => { buffer.Writer.TryWrite(new(d.DeliveryTag, JsonSerializer.Deserialize(d.Body.Span, Json.Default.OrderPlaced)!)); return Task.CompletedTask; };
        var work = Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(async () =>
        {
            var taken = new List<D>(size);
            while (await buffer.Reader.WaitToReadAsync())
            {
                taken.Clear(); while (taken.Count < size && buffer.Reader.TryRead(out var d)) taken.Add(d); if (taken.Count == 0) continue;
                await InboxProcessor.ProcessBatchAsync(inbox, taken.Select(d => d.M.OutboxMessageId).ToArray(), 101, static async (s, session, ct) =>
                {
                    var fresh = s.taken.Where(d => session.NewMessageIds.Contains(d.M.OutboxMessageId)).DistinctBy(d => d.M.OutboxMessageId).ToArray();
                    await using var b = new NpgsqlBatch { BatchCommands = { new("INSERT INTO shipments (message_id, order_id) SELECT * FROM unnest($1, $2)") { Parameters = { new NpgsqlParameter<Guid[]> { TypedValue = fresh.Select(d => d.M.OutboxMessageId).ToArray() }, new NpgsqlParameter<long[]> { TypedValue = fresh.Select(d => d.M.OrderId).ToArray() } } } } };
                    await s.outbox.For(session, b).ExecuteAndInsertManyAsync(fresh.Select(d => (object)new ShipmentRequested(d.M.OrderId)).ToArray(), ct);
                }, (taken, outbox));
                foreach (var d in taken) await c.BasicAckAsync(d.Tag, false); M.Tick(taken.Count);
            }
        })));
        await c.BasicConsumeAsync(q, false, consumer); return async () => { buffer.Writer.TryComplete(); await work; await c.CloseAsync(); };
    }
}
