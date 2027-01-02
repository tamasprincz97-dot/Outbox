using System.Text;
using Princz.Outbox.Test.TestUtils;
using Xunit;

namespace Princz.Outbox.Test.TestCases;

/// <summary>The text of the metadata column: what is written, and what a reader makes of a text it did not write.</summary>
public sealed class OutboxMetadataTests
{
    private const string Id = "01890a5d-ac96-774b-bcce-b302099a8057";

    private static (OutboxMetadataState State, Guid? MessageId) Read(string text) =>
        (OutboxMetadata.Read(Encoding.UTF8.GetBytes(text), out var id), id);

    [Fact]
    public void Format_IsTheDocumentedText_AndReadsBack()
    {
        var text = OutboxMetadata.Format(Guid.Parse(Id));

        Assert.Equal($$"""{"v":1,"messageId":"{{Id}}"}""", text);
        Assert.Equal((OutboxMetadataState.Readable, Guid.Parse(Id)), Read(text));
    }

    [Theory]
    [InlineData("")]
    [InlineData("""{"v":1}""")]
    [InlineData("""{"v":1,"headers":{"messageId":"x"},"later":[1,{"v":9}]}""")]
    [InlineData(""" { "v" : 1 } """)]
    [InlineData("""{"v":1,"\ud800":1}""")]
    public void Read_WithoutAMessageId_IsReadable_AndIgnoresNamesItDoesNotKnow(string text) =>
        Assert.Equal((OutboxMetadataState.Readable, null), Read(text));

    [Fact]
    public void Read_FindsTheMessageId_AfterNamesItDoesNotKnow() =>
        Assert.Equal((OutboxMetadataState.Readable, Guid.Parse(Id)), Read($$$"""{"v":1,"headers":{"messageId":"other"},"messageId":"{{{Id}}}"}"""));

    // The rest of a newer text can be anything, so it is not looked at.
    [Theory]
    [InlineData("""{"v":4,"messageId":17}""")]
    [InlineData("""{"v":2147483647}""")]
    public void Read_OfAHigherVersion_IsNewer(string text) =>
        Assert.Equal((OutboxMetadataState.NewerVersion, null), Read(text));

    [Theory]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("""{"messageId":"01890a5d-ac96-774b-bcce-b302099a8057","v":1}""")]
    [InlineData("""{"v":0}""")]
    [InlineData("""{"v":-1}""")]
    [InlineData("""{"v":1.5}""")]
    [InlineData("""{"v":"1"}""")]
    [InlineData("""{"v":99999999999}""")]
    [InlineData("""{"v":1,"messageId":null}""")]
    [InlineData("""{"v":1,"messageId":"no guid"}""")]
    [InlineData("""{"v":1,"messageId":"00000000-0000-0000-0000-000000000000"}""")]
    [InlineData("""{"v":1,"messageId":{}}""")]
    [InlineData("""{"v":1""")]
    [InlineData("""{"v":1} {}""")]
    [InlineData("""{"v":1,"messageId":"\ud800"}""")]
    [InlineData("not json")]
    [InlineData("""{"v":3,"queue":""}""")]
    [InlineData("""{"v":3,"queue":null}""")]
    [InlineData("""{"v":3,"queue":["a"]}""")]
    [InlineData("""{"v":3,"queue":"\ud800"}""")]
    public void Read_OfAnythingElse_IsInvalid_AndDoesNotThrow(string text) =>
        Assert.Equal((OutboxMetadataState.Invalid, null), Read(text));

    private static OutboxStoredMessage Row() =>
        new(OutboxMessageIds.New(), 1, "{}"u8.ToArray(), 0, OutboxContentFormat.Json, OutboxContentEncoding.None);

    /// <summary>Only a row with a queue needs a dispatcher that knows queues: every other row keeps its bytes.</summary>
    [Fact]
    public void AQueue_MakesVersion3_AndNothingElseDoes()
    {
        var id = Guid.Parse(Id);
        var headers = new SortedDictionary<string, object>(StringComparer.Ordinal) { ["a"] = 1L };
        Assert.Null(OutboxMetadata.Format(null, null, null, null, null));
        Assert.Equal($$"""{"v":1,"messageId":"{{Id}}"}""", OutboxMetadata.Format(id, null, null, null, null));
        Assert.Equal($$$"""{"v":2,"messageId":"{{{Id}}}","headers":{"a":1}}""", OutboxMetadata.Format(id, null, null, headers, null));

        Assert.Equal("""{"v":3,"queue":"billing.pay"}""", OutboxMetadata.Format(null, null, null, null, "billing.pay"));
        var all = OutboxMetadata.Format(id, id, id, headers, "billing.pay")!;
        Assert.Equal($$$"""{"v":3,"messageId":"{{{Id}}}","conversationId":"{{{Id}}}","initiatorId":"{{{Id}}}","queue":"billing.pay","headers":{"a":1}}""", all);
        Assert.Equal((OutboxMetadataState.Readable, id), Read(all));
        Assert.Equal("billing.pay", Row().WithMetadata(all).ReadQueue());
        Assert.Null(Row().ReadQueue());
        Assert.Null(Row().WithOutsideId(id).ReadQueue());
    }

    // The buffer stays with its thread. A longer text, one too long to keep and a header that fails leave nothing in the next text.
    [Fact]
    public void Format_AfterAnotherText_OnTheSameThread_HasNothingOfIt()
    {
        static string? Headers(object value) => OutboxMetadata.Format(null, null, null, new() { ["a"] = value }, "q");
        for (var i = 0; i < 2; i++)
        {
            foreach (var length in new[] { 1000, 20_000 })
            {
                var text = new string('x', length);
                Assert.Equal($$$"""{"v":3,"queue":"q","headers":{"a":"{{{text}}}"}}""", Headers(text));
                Assert.Equal("""{"v":3,"queue":"q","headers":{"a":1}}""", Headers(1L));
            }
            Assert.Throws<InvalidOperationException>(() => Headers(new object()));
        }
    }

    [Theory]
    [InlineData("a \"quoted\" \\ name")]
    [InlineData("árvíz-\U0001F4E6")]
    public void AQueueNameOfAnyText_ReadsBack(string queue) =>
        Assert.Equal(queue, Row().WithMetadata(OutboxMetadata.Format(null, null, null, null, queue)!).ReadQueue());

    [Fact]
    public void AnotherQueue_IsAnotherMessage()
    {
        string first = OutboxMetadata.Format(null, null, null, null, "a")!, second = OutboxMetadata.Format(null, null, null, null, "b")!;
        Assert.Equal("queue", OutboxMetadata.Difference(first, second));
        Assert.Equal("queue", OutboxMetadata.Difference(first, null));
        Assert.Equal("queue", OutboxMetadata.Difference(null, first));
        Assert.Null(OutboxMetadata.Difference(first, OutboxMetadata.Format(null, Guid.NewGuid(), null, null, "a")));
    }

    [Fact]
    public void Read_DoesNotAllocate()
    {
        var text = Encoding.UTF8.GetBytes(OutboxMetadata.Format(Guid.Parse(Id)));
        OutboxMetadata.Read(text, out _);
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 100; i++) OutboxMetadata.Read(text, out _);
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    [Fact]
    public void WireId_IsTheOutsideId_ElseTheRowId()
    {
        var row = new OutboxStoredMessage(OutboxMessageIds.New(), 1, "{}"u8.ToArray(), 0, OutboxContentFormat.Json, OutboxContentEncoding.None);

        Assert.Equal(row.Id, row.WireId);
        Assert.Equal(row.Id, row.WithMetadata("""{"v":1}""").WireId);
        Assert.Equal(Guid.Parse(Id), row.WithOutsideId(Guid.Parse(Id)).WireId);
        Assert.Throws<InvalidOperationException>(() => row.WithMetadata("{}").WireId);
        Assert.Throws<InvalidOperationException>(() => row.WithMetadata("""{"v":4}""").WireId);
    }

    // The batch owns its memory, so nothing it hands out points to the source.
    [Fact]
    public void ABatch_CopiesTheMetadata_BesideTraceParentAndContent()
    {
        var trace = "00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01"u8.ToArray();
        var rows = Enumerable.Range(0, 40).Select(i => new OutboxStoredMessage(OutboxMessageIds.New(), 1, new[] { (byte)i }, 0,
            OutboxContentFormat.Raw, OutboxContentEncoding.None, i % 2 == 0 ? trace : default)).ToArray();
        var outside = Guid.NewGuid();
        for (var i = 0; i < rows.Length; i += 3) rows[i] = rows[i].WithOutsideId(outside);

        using var batch = OutboxMessageBatch.CopyFrom(rows);

        for (var i = 0; i < rows.Length; i++)
        {
            Assert.Equal(i % 3 == 0 ? outside : rows[i].Id, batch[i].WireId);
            Assert.Equal(rows[i].Metadata.ToArray(), batch[i].Metadata.ToArray());
            Assert.Equal(rows[i].TraceParent.ToArray(), batch[i].TraceParent.ToArray());
            Assert.Equal((byte)i, Assert.Single(batch[i].Content.ToArray()));
        }
    }
}
