using CommunityToolkit.Diagnostics;
using System.Buffers.Text;
using System.Collections.Concurrent;
using System.Globalization;
using System.Text;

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
    // The stored formats' content types and the stored encodings, as UTF-8. Shared: nobody writes to them.
    private static readonly byte[] s_json = Encoding.UTF8.GetBytes(OutboxContentTypes.Json);
    private static readonly byte[] s_messagePack = Encoding.UTF8.GetBytes(OutboxContentTypes.MessagePack);
    private static readonly byte[] s_memoryPack = Encoding.UTF8.GetBytes(OutboxContentTypes.MemoryPack);
    private static readonly byte[] s_octetStream = Encoding.UTF8.GetBytes(OutboxContentTypes.OctetStream);
    private static readonly byte[] s_messagePackNative = Encoding.UTF8.GetBytes(OutboxContentTypes.MessagePackNative);
    private static readonly byte[] s_lz4BlockArray = Encoding.UTF8.GetBytes(OutboxContentTypes.MessagePackLz4BlockArrayEncoding);
    private static readonly byte[] s_zstdDictionary = Encoding.UTF8.GetBytes(OutboxContentTypes.ZstdDictionaryEncoding);

    /// <summary>
    /// <see cref="TypeName"/> as UTF-8, made once per type id straight from the int, without the string. The array is
    /// shared: nobody writes to it.
    /// </summary>
    internal static byte[] TypeNameUtf8(int typeId) => s_typeNameBytes.GetOrAdd(typeId, static id =>
    {
        // "-2147483648" is the longest.
        Span<byte> buffer = stackalloc byte[11];
        return Utf8Formatter.TryFormat(id, buffer, out var written) ? buffer[..written].ToArray() : ThrowHelper.ThrowInvalidOperationException<byte[]>();
    });

    /// <summary>A content type or encoding as UTF-8, made once per distinct text. The array is shared: nobody writes to it.</summary>
    internal static byte[] Utf8(string text) => s_textBytes.GetOrAdd(text, static text => Encoding.UTF8.GetBytes(text));

    /// <summary>
    /// A message's content type: the publisher's override, else the stored format's, else the serializer's name for a custom
    /// format, else application/octet-stream.
    /// </summary>
    internal static string ContentType(string? fixedContentType, IOutboxSerializer? serializer, OutboxContentFormat format) =>
        fixedContentType ?? OutboxContentTypes.ContentType(format) ?? serializer?.GetContentType(format) ?? OutboxContentTypes.OctetStream;

    /// <summary>
    /// <see cref="ContentType"/> as UTF-8. A stored format's bytes come from a switch on the format, so the common case does
    /// no text lookup; it must name what <see cref="OutboxContentTypes.ContentType"/> names.
    /// </summary>
    internal static byte[] ContentTypeUtf8(string? fixedContentType, IOutboxSerializer? serializer, OutboxContentFormat format) =>
        fixedContentType is null
            ? format switch
            {
                OutboxContentFormat.Json => s_json,
                OutboxContentFormat.MessagePack => s_messagePack,
                OutboxContentFormat.MemoryPack => s_memoryPack,
                OutboxContentFormat.Raw => s_octetStream,
                OutboxContentFormat.MessagePackNative => s_messagePackNative,
                _ => Utf8(ContentType(null, serializer, format)),
            }
            : Utf8(fixedContentType);

    /// <summary>An application header's value for a broker with typed headers. A bool goes as the text True or False, as
    /// MassTransit sends it; a string, a long and a double as they are.</summary>
    internal static object HeaderValue(object value) => value is bool flag ? flag ? bool.TrueString : bool.FalseString : value;

    /// <summary>An application header's value for a broker whose headers are text.</summary>
    internal static string HeaderText(object value) => value as string ?? Convert.ToString(value, CultureInfo.InvariantCulture) ?? "";

    /// <summary>The text of one of the ids that only the row's metadata holds; null when the row has none.</summary>
    internal static string? StoredId(OutboxWireValue value, in OutboxStoredMessage message)
    {
        var metadata = message.ReadMetadata();
        return (value switch
        {
            OutboxWireValue.ConversationId => metadata.ConversationId ?? metadata.MessageId ?? message.Id,
            OutboxWireValue.StoredConversationId => metadata.ConversationId,
            OutboxWireValue.InitiatorId => metadata.InitiatorId,
            _ => ThrowHelper.ThrowArgumentOutOfRangeException<Guid?>(nameof(value)),
        })?.ToString("D");
    }

    /// <summary><see cref="OutboxContentTypes.ContentEncoding"/> as UTF-8, by a switch on the encoding; null for none.</summary>
    internal static byte[]? ContentEncodingUtf8(OutboxContentEncoding encoding) => encoding switch
    {
        OutboxContentEncoding.MessagePackLz4BlockArray => s_lz4BlockArray,
        OutboxContentEncoding.ZstdDictionary => s_zstdDictionary,
        _ => null,
    };
}
