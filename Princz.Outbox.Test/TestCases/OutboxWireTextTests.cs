using System.Text;
using Xunit;

namespace Princz.Outbox.Test.TestCases;

/// <summary>The bytes the Kafka transports put on the wire agree with the text the other transports send. No broker.</summary>
public sealed class OutboxWireTextTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(4321)]
    [InlineData(-8)]
    [InlineData(int.MaxValue)]
    [InlineData(int.MinValue)]
    public void TypeNameUtf8_IsTheTypeNameAsUtf8_MadeOncePerTypeId(int typeId)
    {
        Assert.Equal(Encoding.UTF8.GetBytes(OutboxWireText.TypeName(typeId)), OutboxWireText.TypeNameUtf8(typeId));
        Assert.Same(OutboxWireText.TypeNameUtf8(typeId), OutboxWireText.TypeNameUtf8(typeId));
    }

    /// <summary>Pins the switch on the stored format to <see cref="OutboxContentTypes.ContentType"/>, for every format and one that is not stored.</summary>
    [Fact]
    public void ContentTypeUtf8_ForEveryFormat_IsTheContentTypeAsUtf8()
    {
        foreach (var format in Enum.GetValues<OutboxContentFormat>().Append((OutboxContentFormat)99))
        {
            var expected = OutboxWireText.ContentType(null, null, format);
            Assert.Equal(Encoding.UTF8.GetBytes(expected), OutboxWireText.ContentTypeUtf8(null, null, format));
            Assert.Same(OutboxWireText.ContentTypeUtf8(null, null, format), OutboxWireText.ContentTypeUtf8(null, null, format));
        }
        Assert.Equal("text/plain"u8.ToArray(), OutboxWireText.ContentTypeUtf8("text/plain", null, OutboxContentFormat.Json));
    }

    /// <summary>Pins the switch on the stored encoding to <see cref="OutboxContentTypes.ContentEncoding"/>.</summary>
    [Fact]
    public void ContentEncodingUtf8_ForEveryEncoding_IsTheContentEncodingAsUtf8()
    {
        foreach (var encoding in Enum.GetValues<OutboxContentEncoding>().Append((OutboxContentEncoding)99))
        {
            var expected = OutboxContentTypes.ContentEncoding(encoding);
            Assert.Equal(expected is null ? null : Encoding.UTF8.GetBytes(expected), OutboxWireText.ContentEncodingUtf8(encoding));
        }
    }
}
