using System.Diagnostics.Metrics;
using System.Text;
using System.Text.Json;
using Princz.Outbox.Test.TestUtils;
using Xunit;

namespace Princz.Outbox.Test.TestCases;

/// <summary>Which headers a publishing call takes, what it stores for them, and what is copied from a consumed message.</summary>
public sealed class OutboxHeadersTests
{
    private static readonly Guid Id = Guid.Parse("01890a5d-ac96-774b-bcce-b302099a8057");
    private static readonly DateTimeOffset Time = new(2020, 1, 2, 3, 4, 5, 678, TimeSpan.FromHours(2));

    private static KeyValuePair<string, object> H(string name, object value) => new(name, value);

    private static string? Stored(params KeyValuePair<string, object>[] headers) =>
        OutboxMetadata.Format(null, null, null, OutboxHeaders.Collect(headers, null));

    private static KeyValuePair<string, object>[] Read(string metadata)
    {
        Assert.Equal(OutboxMetadataState.Readable, OutboxMetadata.ReadAll(Encoding.UTF8.GetBytes(metadata), out var content));
        return OutboxMetadata.ReadHeaders(content.Headers);
    }

    [Fact]
    public void EveryValueType_IsStoredInOneText_WhateverTheOrder_AndReadsBack()
    {
        KeyValuePair<string, object>[] headers =
        [
            H("x-text", "Kov\u00e1cs \"q\" <\ud83d\ude00>\n"), H("x-long", long.MaxValue), H("x-double", 2.0), H("X-Small", 1e-300), H("x-bool", true),
            H("x-guid", Id), H("x-time", Time),
        ];

        var text = Stored(headers);

        Assert.Equal("""{"v":2,"headers":{"x-bool":true,"x-double":2.0,"x-guid":"01890a5d-ac96-774b-bcce-b302099a8057","x-long":9223372036854775807,"""
            + "\"X-Small\":1E-300,\"x-text\":\"Kov\u00e1cs \\\"q\\\" <\\uD83D\\uDE00>\\n\",\"x-time\":\"2020-01-02T03:04:05.678+02:00\"}}", text);
        Assert.Equal(text, Stored([.. headers.Reverse()]));
        Assert.Equal([H("x-bool", true), H("x-double", 2.0), H("x-guid", Id.ToString()), H("x-long", long.MaxValue), H("X-Small", 1e-300),
            H("x-text", headers[0].Value), H("x-time", "2020-01-02T03:04:05.678+02:00")], Read(text!));
    }

    [Theory]
    [InlineData(0.0)]
    [InlineData(-0.0)]
    [InlineData(0.1)]
    [InlineData(1e15)]
    [InlineData(1e16)]
    [InlineData(double.MaxValue)]
    [InlineData(double.Epsilon)]
    public void ADouble_StaysADouble(double value) =>
        Assert.Equal(value, Assert.IsType<double>(Assert.Single(Read(Stored(H("x", value))!)).Value));

    // Version 1 stays for what a dispatcher of version 1 sends rightly.
    [Fact]
    public void TheVersion_IsTheLowestThatFits()
    {
        Assert.Null(OutboxMetadata.Format(null, null, null, null));
        Assert.Null(Stored());
        Assert.Equal(OutboxMetadata.Format(Id), OutboxMetadata.Format(Id, null, null, null));
        Assert.StartsWith("""{"v":1,""", OutboxMetadata.Format(Id));
        Assert.Equal($$$"""{"v":2,"conversationId":"{{{Id}}}"}""", OutboxMetadata.Format(null, Id, null, null));
        Assert.Equal($$$"""{"v":2,"messageId":"{{{Id}}}","conversationId":"{{{Id}}}","initiatorId":"{{{Id}}}","headers":{"a":1}}""",
            OutboxMetadata.Format(Id, Id, Id, OutboxHeaders.Collect([H("a", 1L)], null)));
    }

    [Fact]
    public void NamesThatDifferOnlyInCase_AreOneHeader_AndTheLastValueCounts() =>
        Assert.Equal("""{"v":2,"headers":{"Tenant":"c"}}""", Stored(H("Tenant", "a"), H("tenant", "b"), H("TENANT", "c")));

    public static TheoryData<string> OwnedNames =>
    [
        "message-id", "Type", "content-type", "content-encoding", "correlation-id", "traceparent", "TraceParent", "message-type", "id", "parent-id",
        "MessageId", "CorrelationId", "ConversationId", "InitiatorId", "RequestId", "SourceAddress", "DestinationAddress", "ResponseAddress",
        "FaultAddress", "ExpirationTime", "SentTime", "CC", "bcc", "MT-Outbox-Seq", "mt-anything", "MT-Host-Info", "Nats-Msg-Id", "nats-ttl",
    ];

    [Theory]
    [MemberData(nameof(OwnedNames))]
    public void ANameOfTheLibrary_IsRefused_AndNotCopied(string name)
    {
        Assert.Contains(name, Assert.Throws<ArgumentException>("Headers", () => Stored(H(name, "x"))).Message);
        Assert.Equal((null, 0L), Copy(H(name, "x")));
    }

    [Theory]
    [InlineData("RequestId")]
    [InlineData("ResponseAddress")]
    [InlineData("MT-Response-Address")]
    [InlineData("MT-Fault-Address")]
    [InlineData("ExpirationTime")]
    public void WhatTheOutboxCannotDo_IsRefused_WithTheReason(string name) =>
        Assert.Contains("no request id, response address, fault address or expiry", Assert.Throws<ArgumentException>(() => Stored(H(name, "x"))).Message);

    [Fact]
    public void ANameThatNoBrokerTakes_IsRefused()
    {
        foreach (var name in new[] { "", "a\nb", "a\u007f", "a\u0085", new string('x', 256), new string('\u00e1', 128), "a\ud800" })
        {
            Assert.Throws<ArgumentException>("Headers", () => Stored(H(name, "x")));
            Assert.Equal((null, 1L), Copy(H(name, "x")));
        }
        Assert.NotNull(Stored(H(new string('x', 255), "x"), H(new string('\u00e1', 127), "x"), H("with space: and colon", "x")));
    }

    [Fact]
    public void AValueThatCannotBeStored_IsRefused_AndCountedWhenCopied()
    {
        foreach (var value in new object?[]
        {
            null, double.NaN, double.PositiveInfinity, double.NegativeInfinity, "a\0b", "a\ud800", 1.5m, DateTime.UtcNow, ulong.MaxValue, new byte[] { 1 },
            new[] { "a" }, 'c', DayOfWeek.Monday, new Uri("http://localhost"),
        })
        {
            Assert.Contains("'x'", Assert.Throws<ArgumentException>("Headers", () => Stored(H("x", value!))).Message);
            Assert.Equal((null, 1L), Copy(H("x", value!)));
        }
        // An int is a mistake that the error explains.
        Assert.Contains("only string, long", Assert.Throws<ArgumentException>(() => Stored(H("x", 1))).Message);
    }

    [Fact]
    public void MoreThan32KiB_IsRefused_AndCopiedHeadersNeverMakeACallFail()
    {
        Assert.NotNull(Stored(H("x", new string('x', 32_000))));
        Assert.Contains("32768", Assert.Throws<ArgumentException>("Headers", () => Stored(H("x", new string('x', 33_000)))).Message);

        var copied = OutboxHeaders.Copy([H("copied", new string('x', 20_000)), H("two", 2L)]);
        var collected = default(SortedDictionary<string, object>);
        var dropped = Counted(() => collected = OutboxHeaders.Collect([H("own", new string('x', 20_000))], copied));
        Assert.Equal("own", Assert.Single(collected!).Key);
        Assert.Equal(2, dropped);
        // A sequence that can be read only once.
        var once = new Queue<KeyValuePair<string, object>>([H("own", new string('x', 20_000))]);
        IEnumerable<KeyValuePair<string, object>> Once() { while (once.TryDequeue(out var header)) yield return header; }
        Assert.Equal("own", Assert.Single(OutboxHeaders.Collect(Once(), copied)!).Key);
        Assert.Throws<ArgumentException>("Headers", () => OutboxHeaders.Collect([H("own", new string('x', 33_000))], copied));
    }

    // The limit counts the bytes of the stored text. Its size is asked only for headers that could be above it, so characters and
    // values that take the most room must still be refused at the same byte.
    [Theory]
    [InlineData("x")]
    [InlineData("\"")]
    [InlineData("\u0001")]
    [InlineData("\u007f")]
    [InlineData("\u00e9")]
    [InlineData("\u20ac")]
    [InlineData("\ud83d\ude00")]
    public void TheLimit_IsTheSameToTheByte_ForEveryText(string fill)
    {
        static int Size(params KeyValuePair<string, object>[] headers) =>
            Encoding.UTF8.GetByteCount(OutboxMetadata.Format(null, null, null, new(headers.ToDictionary()))!);
        static KeyValuePair<string, object>[] Copied(params KeyValuePair<string, object>[] headers) => [.. OutboxHeaders.Copy(headers) ?? []];

        var other = H("b", "c" + fill);
        string Filled(int room)
        {
            var times = Math.DivRem(room, Size(H("a", fill)) - Size(H("a", "")), out var rest);
            return string.Concat(Enumerable.Repeat(fill, times)) + new string('x', rest);
        }
        var full = Filled(OutboxHeaders.MaxBytes - Size(H("a", "")));
        var shared = Filled(OutboxHeaders.MaxBytes - Size(H("a", ""), other));
        Assert.Equal(OutboxHeaders.MaxBytes, Size(H("a", full)));
        Assert.Equal(OutboxHeaders.MaxBytes, Size(H("a", shared), other));

        Assert.Equal(full, Assert.Single(OutboxHeaders.Collect([H("a", full)], null)!).Value);
        Assert.Contains("32768", Assert.Throws<ArgumentException>("Headers", () => OutboxHeaders.Collect([H("a", full + "x")], null)).Message);
        Assert.Single(Copied(H("a", full)));
        Assert.Empty(Copied(H("a", full + "x")));
        // A copied header goes along only when both fit.
        Assert.Equal(2, OutboxHeaders.Collect([H("a", shared)], new(new[] { other }.ToDictionary()))!.Count);
        Assert.Single(OutboxHeaders.Collect([H("a", shared + "x")], new(new[] { other }.ToDictionary()))!);
    }

    [Fact]
    public void TheLimit_IsTheSame_ForManySmallHeaders()
    {
        object[] values = ["", "\u0001", long.MinValue, -double.MaxValue, false, Id, new DateTimeOffset(9999, 12, 31, 23, 59, 59, TimeSpan.FromMinutes(61)).AddTicks(9_999_999)];
        foreach (var value in values)
        {
            KeyValuePair<string, object>[] Headers(int count) => [.. Enumerable.Range(0, count).Select(i => H($"{i:D4}", value))];
            int Size(int count) => Encoding.UTF8.GetByteCount(OutboxMetadata.Format(null, null, null, new(Headers(count).ToDictionary()))!);
            var fits = 1 + ((OutboxHeaders.MaxBytes - Size(1)) / (Size(2) - Size(1)));
            Assert.InRange(Size(fits), 0, OutboxHeaders.MaxBytes);
            Assert.Equal(fits, OutboxHeaders.Collect(Headers(fits), null)!.Count);
            Assert.Throws<ArgumentException>("Headers", () => OutboxHeaders.Collect(Headers(fits + 1), null));
        }
    }

    // 312 B, which is the sorted dictionary. With the text that only measured the size it was 632 B.
    [Fact]
    public async Task AFewHeaders_AreCollectedWithoutTheirText()
    {
        KeyValuePair<string, object>[] headers = [H("tenant", "north"), H("attempt", 7L), H("trace-note", "a short text of forty characters or so..")];
        const int Limit = 450;
        var allocated = await WarmAllocation.MeasureAsync(() =>
        {
            for (var i = 0; i < 200; i++) OutboxHeaders.Collect(headers, null);
            var before = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 0; i < 200; i++) OutboxHeaders.Collect(headers, null);
            return Task.FromResult((GC.GetAllocatedBytesForCurrentThread() - before) / 200.0);
        }, Limit);
        Assert.True(allocated < Limit, $"Three headers allocated {allocated:F0} B.");
    }

    [Fact]
    public void ACopy_LeavesOutTheTransport_KeepsTheRest_AndWidensSmallNumbers()
    {
        var json = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>("""{"text":"a","long":4,"double":1.5,"yes":true,"no":false,"null":null,"list":[1]}""")!;
        var (copied, dropped) = Copy([
            H("RabbitMQ-ExchangeName", "e"), H("rabbitmq-routingkey", "r"), H("RabbitMQ-DeliveryTag", 1UL), H("RabbitMQ-ConsumerTag", "c"),
            H("x-dotnet-pub-seq-no", 5L), H("traceparent", "t"), H("MT-Outbox-Seq", 9L), H("tenant", "north"), H("int", 5), H("float", 0.5f),
            H("bytes", new byte[] { 1 }), .. json.Select(p => H("json-" + p.Key, p.Value))]);

        Assert.Equal([H("float", 0.5), H("int", 5L), H("json-double", 1.5), H("json-long", 4L), H("json-no", false), H("json-text", "a"),
            H("json-yes", true), H("tenant", "north")], copied);
        Assert.Equal(3, dropped);
    }

    // Another program can send these. The publish goes on without them, and a number never arrives as another one.
    [Theory]
    [InlineData("""{"x":"\ud800"}""")]
    [InlineData("""{"x":9223372036854775809}""")]
    [InlineData("""{"x":1e999}""")]
    public void AJsonValueThatCannotBeStored_IsLeftOutAndCounted(string json)
    {
        using var document = JsonDocument.Parse(json);
        Assert.Equal((null, 1L), Copy(H("x", document.RootElement.GetProperty("x"))));
    }

    // RabbitMQ adds them to a delivery. x-delay on a new message could hold it back.
    [Fact]
    public void WhatRabbitMqAddsToARedeliveredMessage_IsNotCopied() =>
        Assert.Equal((null, 0L), Copy(H("x-death", new List<object>()), H("x-delivery-count", 2L), H("x-delay", 5000), H("x-first-death-exchange", "e"),
            H("x-first-death-queue", "q"), H("x-first-death-reason", "rejected"), H("x-last-death-exchange", "e"), H("x-last-death-queue", "q"),
            H("x-last-death-reason", "rejected")));

    [Fact]
    public void TheCallersHeaders_WinOverCopiedOnes_WhichStayAsTheyAre()
    {
        var copied = OutboxHeaders.Copy([H("tenant", "north"), H("other", 1L)])!;
        Assert.Equal([H("other", 1L), H("Tenant", "south")], OutboxHeaders.Collect([H("Tenant", "south")], copied)!.Select(h => H(h.Key, h.Value)));
        Assert.Equal("north", copied["tenant"]);
        Assert.Same(copied, OutboxHeaders.Collect(null, copied));
    }

    [Theory]
    [InlineData("""{"v":2,"headers":7}""")]
    [InlineData("""{"v":2,"headers":{"a":null}}""")]
    [InlineData("""{"v":2,"headers":{"a":{}}}""")]
    [InlineData("""{"v":2,"headers":{"a":[1]}}""")]
    [InlineData("""{"v":2,"headers":{"a":99999999999999999999}}""")]
    [InlineData("""{"v":2,"headers":{"a":1e999}}""")]
    [InlineData("""{"v":2,"headers":{"a":"\ud800"}}""")]
    [InlineData("""{"v":2,"headers":{"\ud800":1}}""")]
    [InlineData("""{"v":2,"headers":{"a":1}""")]
    [InlineData("""{"v":2,"conversationId":"x"}""")]
    [InlineData("""{"v":2,"initiatorId":1}""")]
    public void HeadersThatNoWriterStores_AreInvalid(string text)
    {
        Assert.Equal(OutboxMetadataState.Invalid, OutboxMetadata.ReadAll(Encoding.UTF8.GetBytes(text), out var content));
        Assert.True(content.Headers.IsEmpty);
        Assert.Null(content.ConversationId);
    }

    [Fact]
    public void Difference_ComparesTheIdAndTheHeaders_NotWhereAMessageCameFrom()
    {
        var headers = OutboxHeaders.Collect([H("a", 1L)], null);
        var plain = OutboxMetadata.Format(Id, null, null, headers);
        Assert.Null(OutboxMetadata.Difference(null, null));
        Assert.Null(OutboxMetadata.Difference(plain, OutboxMetadata.Format(Id, Guid.NewGuid(), Guid.NewGuid(), headers)));
        Assert.Null(OutboxMetadata.Difference(null, OutboxMetadata.Format(null, Guid.NewGuid(), null, null)));
        Assert.Equal("message id", OutboxMetadata.Difference(plain, OutboxMetadata.Format(null, null, null, headers)));
        Assert.Equal("set of headers", OutboxMetadata.Difference(plain, OutboxMetadata.Format(Id)));
        Assert.Equal("metadata", OutboxMetadata.Difference("""{"v":9}""", null));
    }

    private static (SortedDictionary<string, object>? Copied, long Dropped) Copy(params KeyValuePair<string, object>[] headers)
    {
        SortedDictionary<string, object>? copied = null;
        var dropped = Counted(() => copied = OutboxHeaders.Copy(headers));
        return (copied, dropped);
    }

    private static long Counted(Action action)
    {
        var thread = Environment.CurrentManagedThreadId;
        long count = 0;
        using var listener = new MeterListener
        {
            InstrumentPublished = static (instrument, l) => { if (instrument.Name == "outbox.copied_headers_dropped") l.EnableMeasurementEvents(instrument); },
        };
        listener.SetMeasurementEventCallback<long>((_, value, _, _) => { if (Environment.CurrentManagedThreadId == thread) count += value; });
        listener.Start();
        action();
        return count;
    }

    /// <summary>A handler can start work and not await it, for example a singleton's loop. What that publishes later belongs to no delivery.</summary>
    [Fact]
    public async Task WorkThatOutlivesTheDelivery_TakesNothingOver()
    {
        var serializer = SystemTextJsonOutboxSerializer.CreateMassTransit();
        var ended = new TaskCompletionSource();
        var conversation = Guid.NewGuid();
        Task<OutboxConsumedMessage.Content?>? late = null;
        async Task<OutboxConsumedMessage.Content?> LateAsync()
        {
            await ended.Task;
            return OutboxConsumedMessage.For(serializer);
        }
        async Task DeliverAsync()
        {
            using var consumed = new OutboxConsumedMessage(new OutboxConsumedMessage.Content(conversation, null, [new("tenant", "north")]));
            OutboxConsumedMessage.SetCurrent(consumed);
            late = LateAsync();
            await Task.Yield();
            Assert.Equal(conversation, OutboxConsumedMessage.For(serializer)?.ConversationId);
        }

        await DeliverAsync();
        ended.SetResult();

        Assert.Null(await late!);
    }

    /// <summary>Such work can run as long as the process, and a delivery holds its message and its service scope.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WorkThatOutlivesTheDelivery_DoesNotKeepItInMemory(bool published)
    {
        var serializer = SystemTextJsonOutboxSerializer.CreateMassTransit();
        var end = new TaskCompletionSource();
        Task? late = null;
        async Task<WeakReference> DeliverAsync()
        {
            var delivery = new object();
            using var consumed = new OutboxConsumedMessage(delivery, static _ => new(Guid.NewGuid(), null, []));
            OutboxConsumedMessage.SetCurrent(consumed);
            late = Task.Run(async () => await end.Task);
            await Task.Yield();
            if (published) Assert.NotNull(OutboxConsumedMessage.For(serializer));
            return new WeakReference(delivery);
        }

        var delivery = await DeliverAsync();
        for (var i = 0; delivery.IsAlive && i < 20; i++)
        {
            await Task.Delay(10);
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }

        Assert.False(delivery.IsAlive);
        Assert.False(late!.IsCompleted);
        end.SetResult();
        await late;
    }

    // The writer reserves three bytes for each char of a header, so the second case outgrows the first 256 bytes of the buffer.
    // Its allowance is for the enumerator of the sorted headers.
    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 128)]
    public void TextOfARow_ReusesItsBuffer_OnAWarmThread(bool withHeaders, int allowance)
    {
        // Always one, because a text with nothing but a queue is kept as it is (OutboxQueueTests).
        var conversation = Guid.NewGuid();
        var headers = withHeaders ? new SortedDictionary<string, object> { ["tenant-id"] = new string('t', 100) } : null;
        string Text() => OutboxMetadata.Format(null, conversation, conversation, headers, "allocation.queue")!;
        var text = "";
        for (var i = 0; i < 50; i++) text = Text();
        // A string of n chars takes 22 + 2n bytes, rounded up to 8.
        var stringBytes = (22 + (2 * text.Length) + 7) / 8 * 8;

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 200; i++) Text();
        var perText = (GC.GetAllocatedBytesForCurrentThread() - before) / 200.0;

        Assert.True(perText <= stringBytes + allowance, $"A warm text allocated {perText:F1} bytes, and the string takes {stringBytes}.");
    }
}
