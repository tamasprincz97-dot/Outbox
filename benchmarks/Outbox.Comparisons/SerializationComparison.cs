using System.Buffers;
using System.Diagnostics;
using System.IO.Compression;
using System.Text.Json;
using System.Threading.Channels;
using MemoryPack;
using MessagePack;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using Princz.Outbox.Outbox.BackgroundService;
using Princz.Outbox.Outbox.Interface;
using Princz.Outbox.Outbox.Options;
using Princz.Outbox.Outbox.Storage;
using Princz.Outbox.Outbox.UnitOfWork.Npgsql;
using Princz.Outbox.Serialization;
using Princz.Outbox.Utils;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;

namespace Outbox.Comparisons;

[MemoryPackable, MessagePackObject]
public sealed partial class OrderLine
{
    [Key(0)] public string Sku { get; set; } = "";
    [Key(1)] public string Name { get; set; } = "";
    [Key(2)] public int Quantity { get; set; }
    [Key(3)] public decimal UnitPrice { get; set; }
}

/// <summary>A structured business event. Field names and repeated text are what JSON pays for and compression recovers.</summary>
[MemoryPackable, MessagePackObject]
public sealed partial class OrderPlaced : IOutboxEvent
{
    [Key(0)] public Guid OutboxMessageId { get; set; }
    [Key(1)] public Guid CustomerId { get; set; }
    [Key(2)] public DateTime PlacedAtUtc { get; set; }
    [Key(3)] public string Status { get; set; } = "";
    [Key(4)] public string Currency { get; set; } = "";
    [Key(5)] public decimal Total { get; set; }
    [Key(6)] public string ShippingAddress { get; set; } = "";
    [Key(7)] public OrderLine[] Lines { get; set; } = [];
}

/// <summary>What each storage format costs to save, hold, send and decode. Not in run-ci.sh: it informs a design choice and nothing gates on it.</summary>
internal static class SerializationComparison
{
    private const string Queue = "outbox-comparison-serialization";
    private const int TypeId = 9_101, DecodeLoops = 2_000, SizeRows = 2_000, WarmOperations = 5;
    private const string Limitations = "One structured payload shape with seeded data, so compression ratios and format savings apply to data like it and not to already compressed or random content. Compressed rows store a 4 byte length prefix, which a production format would also need to mark itself. Decoding MessagePack copies the input, because IOutboxSerializer passes a span and its non-generic API takes memory. Dispatch uses the direct RabbitMQ publisher with a consumer that does not decode, so consumer decode cost is reported separately. Rows run in a new random order per sample within one process, each after warm-up operations. json, json-column-lz4 and json-column-uncompressed store identical bytes at 512 B, so their spread there is this lane's noise floor. Absolute rates are local to this machine.";

    private sealed record Row(string Name, IOutboxSerializer Serializer, string Column);

    public sealed record Sample(string Library, int PayloadBytes, int BatchSize, int SampleNumber, int Iterations, double SaveMessagesPerSecond, double SaveAllocatedBytesPerOperation, double DispatchMessagesPerSecond, double DispatchAllocatedBytesPerOperation);
    public sealed record Footprint(string Library, int PayloadBytes, int JsonBytes, double ContentBytes, double StoredBytes, double TableBytesPerRow, double DecodeMessagesPerSecond, double DecodeAllocatedBytes, bool RoundTrips);

    internal static async Task Run(int samples, int iterations, string output)
    {
        Directory.CreateDirectory(output);
        MessageTypeHelper.Add(TypeId, typeof(OrderPlaced));
        await using var db = NpgsqlDataSource.Create(Program.ConnectionString);
        await new PrinczAdapter(db).Initialize();
        await using (var type = db.CreateCommand($"insert into outbox.outbox_message_types(id,assembly_qualified_type_name) values({TypeId},$1) on conflict do nothing"))
        {
            type.Parameters.Add(new NpgsqlParameter<string> { TypedValue = typeof(OrderPlaced).AssemblyQualifiedName! });
            await type.ExecuteNonQueryAsync();
        }
        var json = new SystemTextJsonOutboxSerializer(Program.Json);
        var memoryPack = new MemoryPackOutboxSerializer();
        var messagePack = new MessagePackOutboxSerializer(MessagePackSerializerOptions.Standard);
        const string pglz = "SET STORAGE EXTENDED, ALTER COLUMN content SET COMPRESSION pglz", lz4 = "SET STORAGE EXTENDED, ALTER COLUMN content SET COMPRESSION lz4", uncompressed = "SET STORAGE EXTERNAL";
        Row[] rows =
        [
            new("json", json, pglz),
            new("json-column-lz4", json, lz4),
            new("json-column-uncompressed", json, uncompressed),
            new("json-zlib", new CompressingSerializer(json, Codec.ZLib), uncompressed),
            new("json-brotli", new CompressingSerializer(json, Codec.Brotli), uncompressed),
            new("memorypack", memoryPack, pglz),
            new("memorypack-zlib", new CompressingSerializer(memoryPack, Codec.ZLib), uncompressed),
            new("memorypack-brotli", new CompressingSerializer(memoryPack, Codec.Brotli), uncompressed),
            new("messagepack", messagePack, pglz),
            new("messagepack-lz4", new MessagePackOutboxSerializer(MessagePackSerializerOptions.Standard.WithCompression(MessagePackCompression.Lz4BlockArray)), uncompressed),
        ];

        await using var connection = await new ConnectionFactory { Uri = new Uri(BrokerComparison.AmqpUri) }.CreateConnectionAsync();
        await using var reader = await connection.CreateChannelAsync();
        await reader.QueueDeclareAsync(Queue, durable: true, exclusive: false, autoDelete: false);
        await reader.QueuePurgeAsync(Queue);
        var received = Channel.CreateUnbounded<bool>(new UnboundedChannelOptions { SingleReader = true });
        var consumer = new AsyncEventingBasicConsumer(reader);
        consumer.ReceivedAsync += async (_, _) => await received.Writer.WriteAsync(true);
        await reader.BasicConsumeAsync(Queue, autoAck: true, consumer);
        await using var publisher = await RabbitMqOutboxPublisher.CreateAsync(connection, new RabbitMqOutboxPublisherOptions { RoutingKey = Queue, ChannelCount = 4 });
        var store = new NpgsqlPooledOutboxStore(db);
        var raw = new List<Sample>(); var footprints = new List<Footprint>();
        try
        {
            foreach (var payloadBytes in new[] { 512, 8192 })
            {
                foreach (var row in rows) footprints.Add(await Measure(db, row, payloadBytes));
                foreach (var batchSize in new[] { 1, 100 })
                {
                    var dispatcher = new OutboxDispatcher(store, publisher, Options.Create(new OutboxOptions { OutboxProcessorBatchSize = batchSize, OutboxProcessorMaxParalleism = 64 }), NullLogger<OutboxDispatcher>.Instance);
                    for (var sample = 0; sample < samples; sample++)
                        foreach (var row in rows.OrderBy(_ => Random.Shared.Next()))
                        {
                            await Prepare(db, row);
                            var provider = new NpgsqlOutboxUnitOfWorkProvider(db, row.Serializer, TimeProvider.System);
                            double saveTicks = 0, dispatchTicks = 0; long saveAllocated = 0, dispatchAllocated = 0;
                            // The rows at 512 B store identical bytes, yet whichever ran first after a cell changed measured up to 1.17x slower.
                            for (var i = -WarmOperations; i < iterations; i++)
                            {
                                if (i == 0) { saveTicks = dispatchTicks = 0; saveAllocated = dispatchAllocated = 0; }
                                var messages = Enumerable.Range(0, batchSize).Select(_ => CreateOrder(payloadBytes)).ToArray();
                                var before = GC.GetTotalAllocatedBytes(true); var start = Stopwatch.GetTimestamp();
                                await using (var unit = await provider.CreateUnitOfWork())
                                {
                                    foreach (var message in messages) unit.AddOutboxMessage(message);
                                    await unit.CommitAsync();
                                }
                                saveTicks += Stopwatch.GetElapsedTime(start).TotalSeconds; saveAllocated += GC.GetTotalAllocatedBytes(true) - before;

                                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                                before = GC.GetTotalAllocatedBytes(true); start = Stopwatch.GetTimestamp();
                                var result = await dispatcher.DispatchAsync(timeout.Token);
                                for (var arrived = 0; arrived < batchSize; arrived++) await received.Reader.ReadAsync(timeout.Token);
                                dispatchTicks += Stopwatch.GetElapsedTime(start).TotalSeconds; dispatchAllocated += GC.GetTotalAllocatedBytes(true) - before;
                                Program.Assert(result.Acknowledged == batchSize, $"{row.Name}: acknowledged {result.Acknowledged} of {batchSize}");
                            }
                            var line = new Sample(row.Name, payloadBytes, batchSize, sample, iterations, iterations * batchSize / saveTicks, (double)saveAllocated / iterations, iterations * batchSize / dispatchTicks, (double)dispatchAllocated / iterations);
                            raw.Add(line); Console.WriteLine(line);
                            await Save(output, "samples.json", raw);
                        }
                }
            }
            await Task.Delay(TimeSpan.FromSeconds(2));
            Program.Assert(!received.Reader.TryRead(out _), "Unexpected duplicate delivery after benchmark");
            await Save(output, "footprint.json", footprints);
            await Save(output, "environment.json", new { completedAtUtc = DateTimeOffset.UtcNow, samples, iterations, decodeLoops = DecodeLoops, sizeRows = SizeRows, limitations = Limitations });
        }
        finally { await Prepare(db, rows[0]); await reader.QueueDeleteAsync(Queue); }
    }

    private static async Task<Footprint> Measure(NpgsqlDataSource db, Row row, int payloadBytes)
    {
        await Prepare(db, row);
        var provider = new NpgsqlOutboxUnitOfWorkProvider(db, row.Serializer, TimeProvider.System);
        for (var saved = 0; saved < SizeRows; saved += 100)
        {
            await using var unit = await provider.CreateUnitOfWork();
            for (var i = 0; i < 100; i++) unit.AddOutboxMessage(CreateOrder(payloadBytes));
            await unit.CommitAsync();
        }
        await using var checkpoint = db.CreateCommand("VACUUM outbox.outbox_messages"); await checkpoint.ExecuteNonQueryAsync();
        await using var sizes = db.CreateCommand("select avg(octet_length(content))::float8, avg(pg_column_size(content))::float8, pg_table_size('outbox.outbox_messages')::float8 / count(*) from outbox.outbox_messages");
        await using var reader = await sizes.ExecuteReaderAsync(); await reader.ReadAsync();
        var (content, stored, table) = (reader.GetDouble(0), reader.GetDouble(1), reader.GetDouble(2));

        var order = CreateOrder(payloadBytes);
        var (bytes, encoding) = row.Serializer.Serialize(order);
        var format = row.Serializer.Format;
        var decoded = (OrderPlaced)row.Serializer.Deserialize(bytes, typeof(OrderPlaced), format, encoding)!;
        var roundTrips = JsonSerializer.Serialize(decoded, Program.Json) == JsonSerializer.Serialize(order, Program.Json);
        Program.Assert(roundTrips, $"{row.Name}: payload changed in a round trip");
        // Earlier rows would otherwise pay to tier up the JIT code that later rows share.
        for (var i = 0; i < 20 * DecodeLoops; i++) row.Serializer.Deserialize(bytes, typeof(OrderPlaced), format, encoding);
        var before = GC.GetTotalAllocatedBytes(true); var start = Stopwatch.GetTimestamp();
        for (var i = 0; i < DecodeLoops; i++) row.Serializer.Deserialize(bytes, typeof(OrderPlaced), format, encoding);
        var seconds = Stopwatch.GetElapsedTime(start).TotalSeconds; var allocated = GC.GetTotalAllocatedBytes(true) - before;
        var jsonBytes = JsonSerializer.SerializeToUtf8Bytes(order, Program.Json).Length;
        var result = new Footprint(row.Name, payloadBytes, jsonBytes, content, stored, table, DecodeLoops / seconds, (double)allocated / DecodeLoops, roundTrips);
        Console.WriteLine(result);
        return result;
    }

    private static async Task Prepare(NpgsqlDataSource db, Row row)
    {
        await using var truncate = db.CreateCommand("truncate table outbox.outbox_messages cascade"); await truncate.ExecuteNonQueryAsync();
        await using var column = db.CreateCommand($"alter table outbox.outbox_messages alter column content {row.Column}"); await column.ExecuteNonQueryAsync();
    }

    private static readonly string[] Products = ["Stainless steel widget 42mm", "Organic cotton t-shirt, navy, large", "Wireless ergonomic keyboard", "Replacement filter cartridge, pack of 3", "Insulated travel mug 500ml", "Heavy duty storage box with lid"];

    private static OrderPlaced CreateOrder(int payloadBytes)
    {
        var random = new Random(17893 + payloadBytes);
        var order = new OrderPlaced { OutboxMessageId = Princz.Outbox.Utils.OutboxMessageIds.New(), CustomerId = new Guid(random.NextInt64().ToString("x32")), PlacedAtUtc = new DateTime(2026, 11, 3, 12, 0, 0, DateTimeKind.Utc), Status = "PaymentAuthorized", Currency = "EUR", Total = 1234.56m, ShippingAddress = "Example Street 12, 1051 Budapest, Hungary" };
        var lines = new List<OrderLine>();
        // Lines are added until the JSON form reaches the requested size, so every format encodes the same event.
        while (JsonSerializer.SerializeToUtf8Bytes(order, Program.Json).Length < payloadBytes)
        {
            lines.Add(new OrderLine { Sku = random.NextInt64().ToString("X12"), Name = Products[random.Next(Products.Length)], Quantity = random.Next(1, 9), UnitPrice = random.Next(100, 99_999) / 100m });
            order.Lines = lines.ToArray();
        }
        return order;
    }

    private static Task Save(string directory, string name, object value) => File.WriteAllTextAsync(Path.Combine(directory, name), JsonSerializer.Serialize(value, new JsonSerializerOptions { WriteIndented = true }));

    private sealed class MessagePackOutboxSerializer(MessagePackSerializerOptions options) : IOutboxSerializer
    {
        // The options carry the compression, so the encoding column stays None for this comparison codec.
        public OutboxContentFormat Format => OutboxContentFormat.MessagePack;
        public OutboxSerializedContent Serialize<T>(T payload) => new(MessagePackSerializer.Serialize(payload, options), OutboxContentEncoding.None);
        public OutboxContentEncoding Serialize<T>(T payload, IBufferWriter<byte> writer) { MessagePackSerializer.Serialize(writer, payload, options); return OutboxContentEncoding.None; }
        public OutboxSerializedContent Serialize(object message, Type type) => new(MessagePackSerializer.Serialize(type, message, options), OutboxContentEncoding.None);
        public object? Deserialize(ReadOnlySpan<byte> data, Type type, OutboxContentFormat format, OutboxContentEncoding encoding) => MessagePackSerializer.Deserialize(type, data.ToArray(), options);
    }

    private enum Codec { ZLib, Brotli }

    /// <summary>Compresses another serializer's bytes after a 4 byte uncompressed length.</summary>
    private sealed class CompressingSerializer(IOutboxSerializer inner, Codec codec) : IOutboxSerializer
    {
        // A custom format (>= 1000): the compression is part of the body, not a stored encoding.
        public OutboxContentFormat Format => (OutboxContentFormat)(1000 + (int)codec);
        public OutboxSerializedContent Serialize<T>(T payload) { var writer = new ArrayBufferWriter<byte>(); Serialize(payload, writer); return new(writer.WrittenSpan.ToArray(), OutboxContentEncoding.None); }
        public OutboxSerializedContent Serialize(object message, Type type) => new(Compress(inner.Serialize(message, type).Content), OutboxContentEncoding.None);
        public OutboxContentEncoding Serialize<T>(T payload, IBufferWriter<byte> writer)
        {
            var plain = new ArrayBufferWriter<byte>();
            inner.Serialize(payload, plain);
            writer.Write(Compress(plain.WrittenSpan));
            return OutboxContentEncoding.None;
        }
        private byte[] Compress(ReadOnlySpan<byte> plain)
        {
            using var output = new MemoryStream();
            output.Write(BitConverter.GetBytes(plain.Length));
            if (codec == Codec.ZLib) { using var zlib = new ZLibStream(output, CompressionLevel.Fastest, leaveOpen: true); zlib.Write(plain); }
            else { using var brotli = new BrotliStream(output, CompressionLevel.Fastest, leaveOpen: true); brotli.Write(plain); }
            return output.ToArray();
        }
        public object? Deserialize(ReadOnlySpan<byte> data, Type type, OutboxContentFormat format, OutboxContentEncoding encoding)
        {
            var length = BitConverter.ToInt32(data);
            var buffer = ArrayPool<byte>.Shared.Rent(length);
            try
            {
                using var input = new MemoryStream(data[4..].ToArray());
                using Stream decoder = codec == Codec.ZLib ? new ZLibStream(input, CompressionMode.Decompress) : new BrotliStream(input, CompressionMode.Decompress);
                decoder.ReadExactly(buffer, 0, length);
                return inner.Deserialize(buffer.AsSpan(0, length), type, inner.Format, OutboxContentEncoding.None);
            }
            finally { ArrayPool<byte>.Shared.Return(buffer); }
        }
    }
}
