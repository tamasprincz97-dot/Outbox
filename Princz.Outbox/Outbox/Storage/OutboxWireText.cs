using System.Collections.Concurrent;
using System.Globalization;

namespace Princz.Outbox;

/// <summary>The text every transport puts on the wire for a stored message, kept in one place so the transports agree.</summary>
internal static class OutboxWireText
{
    // One entry per type id this process has published, for every publisher: the text depends on the id alone.
    private static readonly ConcurrentDictionary<int, string> s_typeNames = new();

    /// <summary>A message's type on the wire: its type id as invariant text, made once per type id, so a publish allocates none.</summary>
    internal static string TypeName(int typeId) => s_typeNames.GetOrAdd(typeId, static id => id.ToString(CultureInfo.InvariantCulture));

    // The same text as UTF-8, for the transports whose headers are bytes.
    private static readonly ConcurrentDictionary<int, byte[]> s_typeNameBytes = new();
    // Content types and encodings: a handful of distinct strings.
    private static readonly ConcurrentDictionary<string, byte[]> s_textBytes = new(StringComparer.Ordinal);

    /// <summary><see cref="TypeName"/> as UTF-8, made once per type id. The array is shared: nobody writes to it.</summary>
    internal static byte[] TypeNameUtf8(int typeId) =>
        s_typeNameBytes.GetOrAdd(typeId, static id => System.Text.Encoding.UTF8.GetBytes(id.ToString(CultureInfo.InvariantCulture)));

    /// <summary>A content type or encoding as UTF-8, made once per distinct text. The array is shared: nobody writes to it.</summary>
    internal static byte[] Utf8(string text) => s_textBytes.GetOrAdd(text, static text => System.Text.Encoding.UTF8.GetBytes(text));

    /// <summary>
    /// A message's content type: the publisher's override, else the stored format's, else the serializer's name for a custom
    /// format, else application/octet-stream.
    /// </summary>
    internal static string ContentType(string? fixedContentType, IOutboxSerializer? serializer, OutboxContentFormat format) =>
        fixedContentType ?? OutboxContentTypes.ContentType(format) ?? serializer?.GetContentType(format) ?? OutboxContentTypes.OctetStream;
}
