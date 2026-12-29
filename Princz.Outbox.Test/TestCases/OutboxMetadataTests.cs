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
    [InlineData("""{"v":3,"messageId":17}""")]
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
    public void Read_OfAnythingElse_IsInvalid_AndDoesNotThrow(string text) =>
        Assert.Equal((OutboxMetadataState.Invalid, null), Read(text));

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
        Assert.Throws<InvalidOperationException>(() => row.WithMetadata("""{"v":3}""").WireId);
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
