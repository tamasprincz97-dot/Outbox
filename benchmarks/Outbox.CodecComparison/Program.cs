using CommunityToolkit.Diagnostics;
using System.Buffers;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using MemoryPack;
using MessagePack;
using MessagePack.Resolvers;
using Microsoft.Extensions.DependencyInjection;
using Princz.Outbox.Serialization.MessagePack;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using Princz.Outbox;
using Princz.Outbox.Serialization.MemoryPack;
using Princz.Outbox.Transport.RabbitMq;

namespace Outbox.CodecComparison;

internal static class Program
{
    private static readonly JsonSerializerOptions ReportJson = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    public static async Task Main(string[] args)
    {
        string Arg(string name, string fallback) => Array.IndexOf(args, name) is var i && i >= 0 ? args[i + 1] : fallback;
        var name = Arg("--codec", "json");
        var mode = Arg("--mode", "micro");
        var target = Arg("--json-bytes", "");
        var jsonTarget = target.Length == 0 ? (int?)null : int.Parse(target);
        if (jsonTarget is < 512 or > 16384 || (jsonTarget.HasValue && args.Contains("--chars")))
            ThrowHelper.ThrowArgumentException("Use --json-bytes in the range 512–16384 or specify --chars.");
        var chars = jsonTarget is { } size ? size - ReferenceJsonBytes("") : int.Parse(Arg("--chars", "8192"));
        var entropy = args.Contains("--entropy");
        var iterations = int.Parse(Arg("--iterations", mode == "broker" ? "2048" : Math.Clamp(64 * 1024 * 1024 / chars, 512, 100000).ToString()));
        var concurrency = int.Parse(Arg("--concurrency", "32"));
        var minimumMilliseconds = int.Parse(Arg("--minimum-ms", "200"));
        var sample = int.Parse(Arg("--sample", "0"));
        var output = Path.GetFullPath(Arg("--output", "artifacts/codec-streaming/codec.json"));
        if (chars < 1 || iterations < 1 || minimumMilliseconds < 0 || concurrency is < 1 or > 64) ThrowHelper.ThrowArgumentOutOfRangeException(nameof(args));
        var text = Text(chars, entropy);
        if (jsonTarget.HasValue) text = text.Replace('+', '-').Replace('/', '_');
        var jsonBytes = ReferenceJsonBytes(text);
        if (jsonTarget is { } expectedSize && jsonBytes != expectedSize)
            ThrowHelper.ThrowInvalidOperationException($"Reference JSON was {jsonBytes} bytes, expected {expectedSize}.");
        var (codec, expectedEncoding) = CreateCodec(name, text);
        using var writer = new ReusableWriter();
        codec.Write(writer);
        var wire = writer.WrittenMemory.ToArray();
        Validate(codec.Decode(wire), text);
        // The arm name must match what is measured: a library default change cannot silently turn an LZ4 arm plain.
        if (expectedEncoding is { } expected && codec.Encoding != expected)
            ThrowHelper.ThrowInvalidOperationException($"Codec {name} wrote {codec.Encoding}, expected {expected}.");
        var encoding = codec.Encoding.ToString();
        var checks = new List<string> { "generic-buffer-writer-encode;runtime-type-memory-decode;exact-guid-number-and-full-text-roundtrip;content-encoding-matches-arm" };
        object metrics = mode switch
        {
            "micro" => Micro(codec, writer, wire, text, iterations, minimumMilliseconds),
            "broker" => await Broker(codec, text, wire, iterations, concurrency, checks),
            _ => ThrowHelper.ThrowArgumentException<object>("mode must be micro or broker"),
        };
        var assemblies = new[] { Assembly.GetExecutingAssembly(), typeof(IOutboxSerializer).Assembly,
            typeof(MemoryPackSerializer).Assembly, typeof(MessagePackSerializer).Assembly,
            typeof(MessagePackOutboxSerializer).Assembly, typeof(ConnectionFactory).Assembly };
        var report = new
        {
            mode, codec = name, encoding, chars, entropy, iterations, concurrency, minimumMilliseconds, sample, jsonBytes, payloadBytes = wire.Length,
            payloadSha256 = Convert.ToHexString(SHA256.HashData(wire)), checks, metrics,
            runtime = RuntimeInformation.FrameworkDescription, os = RuntimeInformation.OSDescription,
            processors = Environment.ProcessorCount, serverGc = System.Runtime.GCSettings.IsServerGC,
            assemblies = assemblies.Distinct().Select(a => new { name = a.GetName().Name,
                version = a.GetName().Version?.ToString(), sha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(a.Location))) }),
            scope = "Micro: warmed generic IBufferWriter serialization and runtime-Type ReadOnlyMemory decoding, no payload copy in measured decode. Broker: serialization, production raw RabbitMQ publisher, persistent mandatory confirmed sends, consumer full decode/identity verification and awaited acknowledgements; no database work. Three independent process samples recommended."
        };
        Directory.CreateDirectory(Path.GetDirectoryName(output)!);
        await File.WriteAllTextAsync(output, JsonSerializer.Serialize(report, ReportJson));
        Console.WriteLine(JsonSerializer.Serialize(new { mode, codec = name, encoding, chars, entropy, jsonBytes, payloadBytes = wire.Length, metrics }));
    }

    private static object Micro(ICodec codec, ReusableWriter writer, byte[] wire, string text, int iterations, int minimumMilliseconds)
    {
        var warm = Stopwatch.GetTimestamp();
        var warmCount = 0;
        do
        {
            for (var i = 0; i < 256; i++) { writer.Reset(); codec.Write(writer); Validate(codec.Decode(wire), text); }
            warmCount += 256;
        } while (Stopwatch.GetElapsedTime(warm).TotalMilliseconds < 250);
        var warmMilliseconds = Stopwatch.GetElapsedTime(warm).TotalMilliseconds;
        object Measure(Action operation)
        {
            GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
            var allocated = GC.GetAllocatedBytesForCurrentThread();
            var start = Stopwatch.GetTimestamp();
            var completed = 0;
            do
            {
                var count = Math.Min(iterations, 1024);
                for (var i = 0; i < count; i++) operation();
                completed += count;
            } while (completed < iterations || Stopwatch.GetElapsedTime(start).TotalMilliseconds < minimumMilliseconds);
            var elapsed = Stopwatch.GetElapsedTime(start);
            var bytes = GC.GetAllocatedBytesForCurrentThread() - allocated;
            return new { nanosecondsPerMessage = elapsed.TotalNanoseconds / completed,
                allocatedBytesPerMessage = (double)bytes / completed, elapsedMilliseconds = elapsed.TotalMilliseconds, completed };
        }
        var checksum = 0L;
        var encode = Measure(() => { writer.Reset(); codec.Write(writer); checksum += writer.WrittenMemory.Length; });
        var decode = Measure(() => { var value = codec.Decode(wire); checksum += value.Text.Length + value.Number; });
        var roundtrip = Measure(() => { writer.Reset(); codec.Write(writer); var value = codec.Decode(writer.WrittenMemory); checksum += value.Text.Length + value.Number; });
        Validate(codec.Decode(writer.WrittenMemory), text);
        GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
        var liveManagedBytesAfter = GC.GetTotalMemory(true);
        GC.KeepAlive(codec); GC.KeepAlive(writer); GC.KeepAlive(wire);
        return new { encode, decode, roundtrip, checksum, warmCount, warmMilliseconds, retainedWriterBytes = writer.Capacity, liveManagedBytesAfter };
    }

    private static async Task<object> Broker(ICodec codec, string text, byte[] wire, int iterations, int concurrency, List<string> checks)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var ct = deadline.Token;
        await using var connection = await new ConnectionFactory
        { Uri = new Uri(Environment.GetEnvironmentVariable("OUTBOX_COMPARISON_AMQP") ?? "amqp://compare:compare@127.0.0.1:55672/") }.CreateConnectionAsync(ct);
        await using var receiver = await connection.CreateChannelAsync(cancellationToken: ct);
        var queue = (await receiver.QueueDeclareAsync("outbox-codec-" + Guid.NewGuid().ToString("N"),
            durable: true, exclusive: false, autoDelete: false,
            arguments: new Dictionary<string, object?> { ["x-queue-type"] = "classic" }, cancellationToken: ct)).QueueName;
        string? consumerTag = null;
        try
        {
            await receiver.BasicQosAsync(0, 256, false, ct);
            var contentType = codec.ContentType;
            var contentEncoding = OutboxContentTypes.ContentEncoding(codec.Encoding);
            var expected = new HashSet<Guid>();
            var seen = new HashSet<Guid>();
            var drained = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var expectedCount = 0;
            var consumer = new AsyncEventingBasicConsumer(receiver);
            consumer.ReceivedAsync += async (_, delivery) =>
            {
                try
                {
                    if (delivery.BasicProperties.ContentType != contentType || delivery.BasicProperties.ContentEncoding != contentEncoding || !delivery.BasicProperties.Persistent ||
                        !Guid.TryParse(delivery.BasicProperties.MessageId, out var id) || !expected.Contains(id) || !seen.Add(id))
                        ThrowHelper.ThrowInvalidOperationException("Wrong content type, content encoding, persistence, identity or duplicate receipt.");
                    if (seen.Count == 1 && !delivery.Body.Span.SequenceEqual(wire)) ThrowHelper.ThrowInvalidOperationException("Wire bytes changed.");
                    Validate(codec.Decode(delivery.Body), text);
                    await receiver.BasicAckAsync(delivery.DeliveryTag, false, ct);
                    if (seen.Count == expectedCount) drained.TrySetResult();
                }
                catch (Exception ex) { drained.TrySetException(ex); }
            };
            consumerTag = await receiver.BasicConsumeAsync(queue, false, consumer, ct);
            await using var publisher = await RabbitMqOutboxPublisher.CreateAsync(connection,
                new RabbitMqOutboxPublisherOptions { RoutingKey = queue, ChannelCount = 4, ContentType = contentType }, ct);
            var writers = Enumerable.Range(0, concurrency).Select(_ => new ReusableWriter()).ToArray();
            try
            {
                foreach (var writer in writers) { codec.Write(writer); writer.Reset(); }
                async Task Phase(int count)
                {
                    expected.Clear(); seen.Clear(); expectedCount = count;
                    drained = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    var ids = Enumerable.Range(0, count).Select(_ => Guid.NewGuid()).ToArray();
                    foreach (var id in ids) expected.Add(id);
                    var jobs = new Task[concurrency];
                    for (var worker = 0; worker < concurrency; worker++)
                    {
                        var workerIndex = worker;
                        jobs[worker] = PublishRange(workerIndex);
                    }
                    await Task.WhenAll(jobs);
                    await drained.Task.WaitAsync(ct);
                    if (seen.Count != expected.Count) ThrowHelper.ThrowInvalidOperationException("Missing receipt.");
                    async Task PublishRange(int workerIndex)
                    {
                        var writer = writers[workerIndex];
                        for (var i = workerIndex; i < count; i += concurrency)
                        {
                            writer.Reset(); codec.Write(writer);
                            await publisher.PublishAsync(new OutboxStoredMessage(ids[i], 9110, writer.WrittenMemory, 0, OutboxContentFormat.Raw, codec.Encoding), ct);
                        }
                    }
                }
                await Phase(Math.Max(128, concurrency * 8));
                checks.Add("warm-and-measured-durable-classic-queue;persistent-mandatory-confirmed;first-delivery-exact-wire-body;all-content-types-content-encodings-and-unique-header-ids;all-full-consumer-decode;awaited-consumer-ack");
                using var process = Process.GetCurrentProcess();
                var before = GC.GetTotalAllocatedBytes(true);
                process.Refresh();
                var cpu = process.TotalProcessorTime;
                var start = Stopwatch.GetTimestamp();
                await Phase(iterations);
                var elapsed = Stopwatch.GetElapsedTime(start);
                var allocation = GC.GetTotalAllocatedBytes(true) - before;
                process.Refresh();
                var cpuMs = (process.TotalProcessorTime - cpu).TotalMilliseconds;
                var queueState = await receiver.QueueDeclarePassiveAsync(queue, ct);
                if (queueState.MessageCount != 0) ThrowHelper.ThrowInvalidOperationException("Queue was not drained.");
                var liveManagedBytesAfter = GC.GetTotalMemory(true);
                return new { messagesPerSecond = iterations / elapsed.TotalSeconds,
                    allocatedBytesPerMessage = (double)allocation / iterations,
                    cpuMillisecondsPerMessage = cpuMs / iterations, elapsedMilliseconds = elapsed.TotalMilliseconds,
                    outstandingMessages = queueState.MessageCount, publisherChannels = 4,
                    retainedWriterBytes = writers.Sum(w => w.Capacity), liveManagedBytesAfter, measuredIncludesIdentityAndReceiptBookkeeping = true };
            }
            finally { foreach (var writer in writers) writer.Dispose(); }
        }
        finally
        {
            if (consumerTag is not null) await receiver.BasicCancelAsync(consumerTag, cancellationToken: CancellationToken.None);
            await receiver.QueueDeleteAsync(queue, false, false, CancellationToken.None);
        }
    }

    // Every -lz4 arm passes lz4MinBytes: 0, so LZ4 applies at every payload size, including the 512-character cells.
    // rabbitmq-default is exactly what AddRabbitMqOutboxSerializer() registers (plain MessagePack);
    // rabbitmq-lz4 is the useLz4 opt-in with the library's 1024-byte threshold.
    private static (ICodec Codec, OutboxContentEncoding? Expected) CreateCodec(string name, string text)
    {
        var payload = CreatePayload(text);
        var plain = new PlainPayload { Id = payload.Id, Number = payload.Number, Text = payload.Text };
        const OutboxContentEncoding None = OutboxContentEncoding.None, Lz4 = OutboxContentEncoding.MessagePackLz4BlockArray;
        return name switch
        {
            "json" => (new Codec<EventPayload>(new SystemTextJsonOutboxSerializer(new JsonSerializerOptions(JsonSerializerDefaults.Web)), payload, "application/json"), None),
            "json-generated" => (new Codec<EventPayload>(SystemTextJsonOutboxSerializer.CreateSourceGenerated(
                new JsonSerializerOptions(JsonSerializerDefaults.Web), PayloadJsonContext.Default), payload, "application/json"), None),
            "memorypack" => (new Codec<EventPayload>(new MemoryPackOutboxSerializer(), payload, "application/x-memorypack"), None),
            "messagepack" => (new Codec<EventPayload>(new MessagePackOutboxSerializer(useLz4: false), payload, MessagePackOutboxSerializer.ContentType), None),
            "messagepack-lz4" => (new Codec<EventPayload>(new MessagePackOutboxSerializer(useLz4: true, lz4MinBytes: 0), payload, MessagePackOutboxSerializer.ContentType), Lz4),
            "contractless" => (new Codec<PlainPayload>(new MessagePackOutboxSerializer(useLz4: false,
                options: ContractlessStandardResolver.Options), plain, MessagePackOutboxSerializer.ContentType), None),
            "contractless-lz4" => (new Codec<PlainPayload>(new MessagePackOutboxSerializer(useLz4: true,
                options: ContractlessStandardResolver.Options, lz4MinBytes: 0), plain, MessagePackOutboxSerializer.ContentType), Lz4),
            "contractless-lz4-pooled" => (RabbitMq(plain, s => s.AddRabbitMqOutboxSerializer(useLz4: true, lz4MinBytes: 0)), Lz4),
            "rabbitmq-default" => (RabbitMq(plain, s => s.AddRabbitMqOutboxSerializer()), None),
            // Plain below 1024 serialized bytes, LZ4 from there: the encoding depends on the payload size.
            "rabbitmq-lz4" => (RabbitMq(plain, s => s.AddRabbitMqOutboxSerializer(useLz4: true)), null),
            _ => ThrowHelper.ThrowArgumentException<(ICodec, OutboxContentEncoding?)>("Unknown codec " + name)
        };
    }

    private static ICodec RabbitMq(PlainPayload payload, Action<IServiceCollection> register)
    {
        var services = new ServiceCollection();
        register(services);
        using var provider = services.BuildServiceProvider();
        return new Codec<PlainPayload>(provider.GetRequiredService<IOutboxSerializer>(), payload, MessagePackOutboxSerializer.ContentType);
    }

    private static EventPayload CreatePayload(string text) => new()
    {
        Id = Guid.Parse("a1b2c3d4-e5f6-7890-abcd-ef1234567890"), Text = text, Number = 42
    };

    private static int ReferenceJsonBytes(string text) =>
        JsonSerializer.SerializeToUtf8Bytes(CreatePayload(text), PayloadJsonContext.Default.EventPayload).Length;

    private static void Validate(IPayload payload, string text)
    {
        if (payload.Id != Guid.Parse("a1b2c3d4-e5f6-7890-abcd-ef1234567890") || payload.Number != 42 || payload.Text != text)
            ThrowHelper.ThrowInvalidOperationException("Decoded data differs.");
    }
    private static string Text(int chars, bool entropy)
    {
        if (!entropy) return new string('x', chars);
        var bytes = new byte[(chars * 3 + 3) / 4];
        new Random(91017).NextBytes(bytes);
        return Convert.ToBase64String(bytes)[..chars];
    }
    private interface ICodec
    {
        string ContentType { get; }
        OutboxContentEncoding Encoding { get; }
        void Write(IBufferWriter<byte> writer);
        IPayload Decode(ReadOnlyMemory<byte> bytes);
    }
    private sealed class Codec<T>(IOutboxSerializer serializer, T payload, string contentType) : ICodec where T : IPayload
    {
        public string ContentType => contentType;
        // The payload is fixed, so every write applies the same encoding.
        private OutboxContentEncoding _encoding;
        public OutboxContentEncoding Encoding => _encoding;
        public void Write(IBufferWriter<byte> writer) => _encoding = serializer.Serialize(payload, writer);
        public IPayload Decode(ReadOnlyMemory<byte> bytes) => (IPayload)serializer.DeserializeMemory(bytes, typeof(T), serializer.Format, _encoding)!;
    }
    private sealed class ReusableWriter : IBufferWriter<byte>, IDisposable
    {
        private byte[] _buffer = ArrayPool<byte>.Shared.Rent(256);
        private int _written;
        public ReadOnlyMemory<byte> WrittenMemory => _buffer.AsMemory(0, _written);
        public int Capacity => _buffer.Length;
        public void Reset() => _written = 0;
        public void Advance(int count) { if ((uint)count > (uint)(_buffer.Length - _written)) ThrowHelper.ThrowArgumentOutOfRangeException(nameof(count)); _written += count; }
        public Memory<byte> GetMemory(int sizeHint = 0) { Ensure(sizeHint); return _buffer.AsMemory(_written); }
        public Span<byte> GetSpan(int sizeHint = 0) { Ensure(sizeHint); return _buffer.AsSpan(_written); }
        private void Ensure(int sizeHint)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(sizeHint);
            var required = checked(_written + Math.Max(1, sizeHint));
            if (required <= _buffer.Length) return;
            var next = ArrayPool<byte>.Shared.Rent(Math.Max(required, checked(_buffer.Length * 2)));
            _buffer.AsSpan(0, _written).CopyTo(next);
            ArrayPool<byte>.Shared.Return(_buffer); _buffer = next;
        }
        public void Dispose() { ArrayPool<byte>.Shared.Return(_buffer); _buffer = []; _written = 0; }
    }
}

public interface IPayload { Guid Id { get; } string Text { get; } int Number { get; } }
[MemoryPackable, MessagePackObject]
public partial class EventPayload : IPayload
{
    [Key(0)] public Guid Id { get; set; }
    [Key(1)] public string Text { get; set; } = "";
    [Key(2)] public int Number { get; set; }
}
public sealed class PlainPayload : IPayload
{
    public Guid Id { get; set; }
    public string Text { get; set; } = "";
    public int Number { get; set; }
}

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(EventPayload))]
internal partial class PayloadJsonContext : JsonSerializerContext;
