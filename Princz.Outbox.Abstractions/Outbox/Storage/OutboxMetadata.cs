using System.Text.Json;

namespace Princz.Outbox;

/// <summary>What this version can do with a row's <c>metadata</c>.</summary>
internal enum OutboxMetadataState
{
    /// <summary>There is none, or this version understands it.</summary>
    Readable,
    /// <summary>It names a higher version than this one: the row waits for a newer dispatcher.</summary>
    NewerVersion,
    /// <summary>It is not a metadata text of any version.</summary>
    Invalid,
}

/// <summary>
/// The one place that knows the text of the <c>metadata</c> column: a JSON object whose first property is the format
/// version, <c>{"v":1,"messageId":"01890a5d-ac96-774b-bcce-b302099a8057"}</c>.
/// </summary>
/// <remarks>
/// The top-level names belong to the library; application headers get one name of their own (<c>headers</c>). A reader ignores a
/// name it does not know, so the version rises only when an older dispatcher would send the row wrongly, and a writer stores
/// the lowest version that fits the row. A row that needs no metadata stores NULL.
/// </remarks>
internal static class OutboxMetadata
{
    /// <summary>The highest version this library reads.</summary>
    internal const int Version = 1;

    /// <summary>The stored text for an outside message id. Every write path uses it, so the bytes are the same.</summary>
    internal static string Format(Guid messageId) => $$"""{"v":1,"messageId":"{{messageId:D}}"}""";

    /// <summary>
    /// Reads the text front to back and keeps no copy. <paramref name="messageId"/> is the outside message id when there is one.
    /// A higher version is recognized before the rest is looked at, because its rest can be anything.
    /// </summary>
    internal static OutboxMetadataState Read(ReadOnlySpan<byte> utf8, out Guid? messageId)
    {
        messageId = null;
        if (utf8.IsEmpty) return OutboxMetadataState.Readable;
        Guid? found = null;
        try
        {
            var reader = new Utf8JsonReader(utf8);
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject
                || !reader.Read() || reader.TokenType != JsonTokenType.PropertyName || !reader.ValueTextEquals("v"u8)
                || !reader.Read() || reader.TokenType != JsonTokenType.Number || !reader.TryGetInt32(out var version) || version < 1)
                return OutboxMetadataState.Invalid;
            if (version > Version) return OutboxMetadataState.NewerVersion;
            while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
            {
                var isMessageId = reader.ValueTextEquals("messageId"u8);
                reader.Read();
                if (!isMessageId)
                {
                    reader.Skip();
                    continue;
                }
                if (reader.TokenType != JsonTokenType.String || !reader.TryGetGuid(out var id) || id == Guid.Empty)
                    return OutboxMetadataState.Invalid;
                found = id;
            }
            // Anything after the object makes this read throw.
            reader.Read();
        }
        // InvalidOperationException: an escape that is no valid UTF-16.
        catch (Exception ex) when (ex is JsonException or InvalidOperationException) { return OutboxMetadataState.Invalid; }
        messageId = found;
        return OutboxMetadataState.Readable;
    }
}
