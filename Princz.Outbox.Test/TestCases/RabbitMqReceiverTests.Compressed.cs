using System.Text.Json;
using Npgsql;
using Princz.Messaging;
using Princz.Messaging.RabbitMq;
using Princz.Outbox.Compression.Zstd;
using Princz.Outbox.Test.TestUtils;
using Princz.Outbox.Test.TestUtils.PostgreSql;
using Xunit;

namespace Princz.Outbox.Test.TestCases;

// Messages with content-encoding x-zstd-dictionary.
public sealed partial class RabbitMqReceiverTests
{
    private const string Zstd = OutboxContentTypes.ZstdDictionaryEncoding;

    private HandlerRoute<Job> Route(IOutboxSerializer? compressed) =>
        new(new Handler<Job>((job, context, _) => Record(job, context)), Json) { Decoder = (IOutboxContentDecoder?)compressed };

    private static byte[] Compress(byte[] dictionary, int number) => JsonZstd.Serializer(dictionary).Serialize(new Job(number)).Content;

    private async Task<Guid> PublishCompressedAsync(byte[] body, string? encoding = Zstd, Guid? id = null)
    {
        var message = id ?? OutboxMessageIds.New();
        await PublishRawAsync(message.ToString("D"), _name, body, encoding: encoding);
        return message;
    }

    [Fact]
    public async Task CompressedAndPlainMessages_OfTwoDictionaries_AreCommittedTogether()
    {
        await using var source = Source();
        await using var receiver = Create(source, Route(JsonZstd.Serializer(JsonZstd.Current, [JsonZstd.Old])), workers: 2, group: 16);
        await DeclareAsync();
        var ids = new List<Guid>();
        for (var i = 0; i < 12; i++)
        {
            ids.Add(await PublishCompressedAsync(Compress(JsonZstd.Current, i * 10)));
            ids.Add(await PublishCompressedAsync(Compress(JsonZstd.Old, (i * 10) + 1)));
            // Not an encoding of the body, so it is read as before.
            ids.Add(await PublishCompressedAsync(JsonSerializer.SerializeToUtf8Bytes(new Job((i * 10) + 2), Json), encoding: (i % 4) switch { 0 => null, 1 => "", 2 => "UTF-8", _ => "identity" }));
        }
        await receiver.StartAsync(default);

        await CommittedAsync([.. ids]);
        await receiver.StopAsync(default);
        await AssertStoredOnceAsync([.. ids]);
        await AssertQueuesAsync(waiting: 0, dead: 0);
        Assert.Equal(ids.Select((_, i) => ((i / 3) * 10) + (i % 3)).ToHashSet(), await NumbersAsync(ids));
    }

    private async Task<HashSet<int>> NumbersAsync(IEnumerable<Guid> ids)
    {
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        await using var command = source.CreateCommand("SELECT number FROM receiver_effects WHERE message_id = ANY($1)");
        command.Parameters.Add(new() { Value = ids.ToArray() });
        await using var reader = await command.ExecuteReaderAsync();
        var numbers = new HashSet<int>();
        while (await reader.ReadAsync()) numbers.Add(reader.GetInt32(0));
        return numbers;
    }

    public static TheoryData<string> Corrupt => ["text", "empty", "header", "truncated", "changed", "followed", "without a size", "without a dictionary", "size too small", "not json"];

    [Theory]
    [MemberData(nameof(Corrupt))]
    public async Task CorruptMessage_IsADeadLetterAtOnce_AndItsNeighboursAreCommitted(string what)
    {
        var good = Compress(JsonZstd.Current, 7);
        var plain = JsonSerializer.SerializeToUtf8Bytes(new Job(7), Json);
        var body = what switch
        {
            "text" => "{\"Number\":7}"u8.ToArray(),
            "empty" => [],
            "header" => good[..6],
            "truncated" => good[..^1],
            // The magic number, the descriptor and a dictionary id of 4 bytes stay; the block header does not.
            "changed" => [.. good[..^4], 0xFF, 0xFF, 0xFF, 0xFF],
            "followed" => [.. good, 1, 2, 3],
            "without a size" => JsonZstd.WithoutSize(plain, JsonZstd.Current),
            "without a dictionary" => new ZstdSharp.Compressor().Wrap(plain).ToArray(),
            // Two frames: the first says 12 bytes, and there are 24.
            "size too small" => [.. good, .. good],
            _ => JsonZstd.Serializer(JsonZstd.Current).Serialize("a text").Content,
        };
        var log = new ListLogger();
        await using var source = Source();
        await using var receiver = Create(source, Route(JsonZstd.Serializer(JsonZstd.Current)), workers: 1, group: 16, logger: log);
        await DeclareAsync();
        var before = await PublishCompressedAsync(good);
        var bad = await PublishCompressedAsync(body);
        var after = await PublishCompressedAsync(good, "X-Zstd-Dictionary");
        await receiver.StartAsync(default);

        var dead = await GetAsync(Queue.DeadLetterName);
        Assert.Equal((bad.ToString("D"), "rejected"), (dead.BasicProperties.MessageId, ReasonOf(dead)));
        Assert.Equal(body, dead.Body.ToArray());
        await CommittedAsync([before, after]);
        await receiver.StopAsync(default);
        await AssertStoredOnceAsync([before, after]);
        await AssertQueuesAsync(waiting: 0, dead: 0);
        Assert.Contains(log.Lines, line => line.Contains(bad.ToString("D"), StringComparison.Ordinal));
    }

    // A publisher was deployed first. Its messages wait for an instance that can read them, and do not use up their attempts.
    [Theory]
    [InlineData("no decoder")]
    [InlineData("no dictionary")]
    [InlineData("another encoding")]
    public async Task ContentThatOnlyANewerInstanceReads_GoesBackUncounted_UntilThatOneComes_OrItIsTooOld(string missing)
    {
        var log = new ListLogger();
        var clock = new MovedClock();
        await using var source = Source();
        await using (var old = Create(source, Route(missing == "no decoder" ? null : JsonZstd.Serializer(JsonZstd.Current)), workers: 1, group: 16, logger: log, time: clock))
        {
            await old.StartAsync(default);
            var id = await PublishCompressedAsync(Compress(JsonZstd.Next, 5), missing == "another encoding" ? "x-zstd-dictionary-2" : Zstd);
            await Polling.WaitUntil(() => old.ReturnedUnknown > 2 * Queue.DeliveryLimit);
            await AssertQueuesAsync(waiting: 1, dead: 0);
            Assert.Single(log.Lines, line => line.Contains(id.ToString("D"), StringComparison.Ordinal));

            if (missing == "another encoding")
            {
                clock.Ahead = TimeSpan.FromDays(1);
                Assert.Equal("delivery_limit", ReasonOf(await GetAsync(Queue.DeadLetterName)));
            }
            else
            {
                await using var next = Create(source, Route(JsonZstd.Serializer(JsonZstd.Current, [JsonZstd.Next])), workers: 1, group: 16);
                await next.StartAsync(default);
                await CommittedAsync([id]);
                await next.StopAsync(default);
                await AssertStoredOnceAsync([id]);
            }
            await old.StopAsync(default);
        }
        await AssertQueuesAsync(waiting: 0, dead: 0);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MessageThatIsTooLargeWhenItIsDecompressed_IsADeadLetter_AndNeedsNoArray(bool limitOfTheReceiver)
    {
        const int Limit = 1_024;
        var bodies = new CountingPool();
        var tooLarge = Listen("inbox.messages_too_large", out var listener);
        using var _ = listener;
        var compressed = JsonZstd.Serializer(JsonZstd.Current, limit: limitOfTheReceiver ? 1 << 20 : Limit);
        await using var source = Source();
        var route = new HandlerRoute<Padded>(new Handler<Padded>((message, context, _) => Record(new(message.Number), context)), PaddedJson) { Decoder = compressed };
        await using var receiver = Create(source, route, workers: 1, group: 1, bodies: bodies, most: limitOfTheReceiver ? 3 : null, maxMessage: Limit);
        await DeclareAsync();
        var overhead = JsonSerializer.SerializeToUtf8Bytes(new Padded(1, ""), PaddedJson).Length;
        var fits = await PublishCompressedAsync(compressed.Serialize(new Padded(1, new string('x', Limit - overhead))).Content);
        var body = compressed.Serialize(new Padded(1, new string('x', Limit - overhead + 1))).Content;
        Assert.True(body.Length < Limit);
        var large = await PublishCompressedAsync(body);
        await receiver.StartAsync(default);

        Assert.Equal(large.ToString("D"), (await GetAsync(Queue.DeadLetterName)).BasicProperties.MessageId);
        await CommittedAsync([fits]);
        await receiver.StopAsync(default);
        Assert.Equal(1, tooLarge());
        Assert.Equal((1, 1), (bodies.Rented, bodies.Returned));
        await AssertQueuesAsync(waiting: 0, dead: 0);
    }

    private sealed class CountingPool : System.Buffers.ArrayPool<byte>
    {
        private int _rented, _returned;

        public int Rented => Volatile.Read(ref _rented);

        public int Returned => Volatile.Read(ref _returned);

        public override byte[] Rent(int minimumLength)
        {
            Interlocked.Increment(ref _rented);
            return Shared.Rent(minimumLength);
        }

        public override void Return(byte[] array, bool clearArray = false)
        {
            Interlocked.Increment(ref _returned);
            Shared.Return(array, clearArray);
        }
    }

    // One array for each worker that decompresses comes out of the same bytes.
    [Fact]
    public async Task MaxBufferedBytes_CoversTheDecompressedMessages()
    {
        await using var source = Source();
        await using (var plain = Create(source, Route(null), workers: 3, group: 1, prefetch: 50, most: 10)) Assert.Equal(10, plain.Prefetch);
        await using (var compressed = Create(source, Route(JsonZstd.Serializer(JsonZstd.Current)), workers: 3, group: 1, prefetch: 50, most: 10)) Assert.Equal(7, compressed.Prefetch);
        var error = Assert.Throws<InvalidOperationException>(() => Create(source, Route(JsonZstd.Serializer(JsonZstd.Current)), workers: 3, group: 1, most: 3));
        Assert.Contains("MaxBufferedBytes", error.Message, StringComparison.Ordinal);
    }

    // The same gates as for a plain message, and without the decoded object, which both have.
    [Theory]
    [InlineData(16, 512, 1_300)]
    [InlineData(1, 512, 2_400)]
    [InlineData(16, 4_096, 1_300)]
    [InlineData(16, 8_192, 1_300)]
    public async Task WarmReceiverOfCompressedMessages_StaysInsideTheGateOfPlainOnes(int size, int bytes, int gate)
    {
        const int Messages = 3_000, First = 1_000;
        await using var source = Source(maxAutoPrepare: 20);
        var compressed = JsonZstd.Serializer(JsonZstd.Current);
        var message = new Padded(1, string.Concat(Enumerable.Range(0, bytes).Select(i => $"order{i * 7919 % 1000} "))[..(bytes - 24)]);
        var plain = JsonSerializer.SerializeToUtf8Bytes(message, PaddedJson);
        var body = compressed.Serialize(message).Content;
        await DeclareAsync();
        var committed = 0;
        var route = new HandlerRoute<Padded>(new Handler<Padded>((padded, context, _) =>
        {
            context.Execute($"INSERT INTO receiver_effects VALUES ({context.MessageId}, {padded.Number})");
            context.Publish(new JobDone(context.MessageId, padded.Number));
            Interlocked.Increment(ref committed);
            return ValueTask.CompletedTask;
        }), PaddedJson) { Decoder = compressed };
        var allocated = await WarmAllocation.MeasureAsync(async () =>
        {
            await using var receiver = Create(source, route, workers: size == 1 ? 8 : 4, group: size);
            committed = 0;
            for (var i = 0; i < Messages; i++) await PublishRawAsync(OutboxMessageIds.New().ToString("D"), _name, body, confirm: false, encoding: Zstd);
            var before = GC.GetTotalAllocatedBytes(precise: true);
            for (var i = 0; i < First; i++) JsonSerializer.Deserialize(plain, PaddedJson);
            var decoded = (GC.GetTotalAllocatedBytes(precise: true) - before) / (double)First;
            await receiver.StartAsync(default);
            await Polling.WaitUntil(() => Volatile.Read(ref committed) >= First);
            var first = Volatile.Read(ref committed);
            before = GC.GetTotalAllocatedBytes(precise: true);
            await Polling.WaitUntil(() => Volatile.Read(ref committed) >= Messages && receiver.Session!.OutstandingCount == 0);
            var used = GC.GetTotalAllocatedBytes(precise: true) - before;
            await receiver.StopAsync(default);
            return (used / (double)(Messages - first)) - decoded;
        }, gate);
        output.WriteLine($"{plain.Length} B of JSON, {body.Length} B compressed: {allocated:F0} B for each message in groups of up to {size}");
        Assert.InRange(allocated, 0, gate);
    }
}
