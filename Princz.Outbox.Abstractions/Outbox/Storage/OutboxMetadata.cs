using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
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

/// <summary>What a metadata text says. <see cref="Headers"/> is the stored JSON object, a slice of the text that was read; empty
/// without one.</summary>
internal ref struct OutboxMetadataContent
{
    public Guid? MessageId;
    public Guid? ConversationId;
    public Guid? InitiatorId;
    /// <summary>The name of the queue; empty for a message that goes to the subscribers of its type.</summary>
    public ReadOnlySpan<byte> Queue;
    public ReadOnlySpan<byte> Headers;
}

/// <summary>
/// The one place that knows the text of the <c>metadata</c> column: a JSON object whose first property is the format
/// version, <c>{"v":1,"messageId":"01890a5d-ac96-774b-bcce-b302099a8057"}</c>.
/// </summary>
/// <remarks>
/// The top-level names belong to the library; application headers get one name of their own (<c>headers</c>). A reader ignores a
/// name it does not know, so the version rises only when an older dispatcher would send the row wrongly, and a writer stores
/// the lowest version that fits the row. A row that needs no metadata stores NULL.
/// <para>Version 1 has <c>messageId</c>. Version 2 adds <c>conversationId</c>, <c>initiatorId</c> and <c>headers</c>: a dispatcher
/// of version 1 would send such a row without them and count it as published, so it must leave the row alone.
/// Version 3 adds <c>queue</c>: a dispatcher of version 2 would send such a row to the subscribers of its type.</para>
/// </remarks>
internal static class OutboxMetadata
{
    /// <summary>The highest version this library reads.</summary>
    internal const int Version = 3;

    // The text goes into a text column and into message bodies, never into HTML.
    private static readonly JsonWriterOptions s_writer = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    // A buffer and its writer for each thread, so that a Send makes only the string. Taken while in use.
    [ThreadStatic] private static (ArrayBufferWriter<byte> Buffer, Utf8JsonWriter Writer) t_parked;

    // The last text with nothing but a queue, which is the same for every message to that queue.
    [ThreadStatic] private static (string? Queue, string? Text) t_ofQueue;

    // Above 4352 bytes, the size after the first time the writer needs more room: a few headers are enough for that.
    // A rare row with larger headers does not stay with its thread.
    private const int MaxParkedBytes = 8192;

    /// <summary>The stored text for an outside message id alone. Every write path uses it, so the bytes are the same.</summary>
    internal static string Format(Guid messageId) => $$"""{"v":1,"messageId":"{{messageId:D}}"}""";

    /// <summary>
    /// The stored text of a row, or null when there is nothing to store. The names have a fixed order and the headers are sorted,
    /// so equal values give equal bytes in whatever order they were set. The publishing call has checked the headers: each value is
    /// a <see cref="string"/>, <see cref="long"/>, <see cref="double"/>, <see cref="bool"/>, <see cref="Guid"/> or
    /// <see cref="DateTimeOffset"/>.
    /// </summary>
    internal static string? Format(Guid? messageId, Guid? conversationId, Guid? initiatorId, SortedDictionary<string, object>? headers, string? queue = null)
    {
        if (headers is { Count: 0 }) headers = null;
        if (conversationId is null && initiatorId is null && headers is null && queue is null)
            return messageId is { } only ? Format(only) : null;
        var onlyQueue = messageId is null && conversationId is null && initiatorId is null && headers is null;
        if (onlyQueue && t_ofQueue.Queue == queue) return t_ofQueue.Text;
        var (buffer, writer) = t_parked;
        t_parked = default;
        if (buffer is null) writer = new Utf8JsonWriter(buffer = new ArrayBufferWriter<byte>(256), s_writer);
        writer.WriteStartObject();
        writer.WriteNumber("v"u8, queue is null ? 2 : 3);
        if (messageId is { } message) writer.WriteString("messageId"u8, message);
        if (conversationId is { } conversation) writer.WriteString("conversationId"u8, conversation);
        if (initiatorId is { } initiator) writer.WriteString("initiatorId"u8, initiator);
        if (queue is not null) writer.WriteString("queue"u8, queue);
        if (headers is not null)
        {
            writer.WriteStartObject("headers"u8);
            foreach (var (name, value) in headers) WriteHeader(writer, name, value);
            writer.WriteEndObject();
        }
        writer.WriteEndObject();
        writer.Flush();
        var text = Encoding.UTF8.GetString(buffer.WrittenSpan);
        // Not after an exception above: that buffer and writer are dropped.
        if (buffer.Capacity <= MaxParkedBytes)
        {
            buffer.ResetWrittenCount();
            writer.Reset();
            t_parked = (buffer, writer);
        }
        if (onlyQueue) t_ofQueue = (queue, text);
        return text;
    }

    private static void WriteHeader(Utf8JsonWriter writer, string name, object value)
    {
        switch (value)
        {
            case string text: writer.WriteString(name, text); break;
            case long number: writer.WriteNumber(name, number); break;
            case bool flag: writer.WriteBoolean(name, flag); break;
            case Guid id: writer.WriteString(name, id); break;
            // ISO 8601 with the offset, as System.Text.Json writes it in a body.
            case DateTimeOffset time: writer.WriteString(name, time); break;
            case double number:
                // Always with a point or an exponent, which is how a reader tells it from a long.
                var digits = number.ToString("R", CultureInfo.InvariantCulture);
                writer.WritePropertyName(name);
                writer.WriteRawValue(digits.AsSpan().IndexOfAny('.', 'E') < 0 ? digits + ".0" : digits);
                break;
            default: throw new InvalidOperationException($"A header value of type {value.GetType()} was not refused by the publishing call.");
        }
    }

    /// <summary>As <see cref="ReadAll"/>, for a caller that needs only the outside id.</summary>
    internal static OutboxMetadataState Read(ReadOnlySpan<byte> utf8, out Guid? messageId)
    {
        var state = ReadAll(utf8, out OutboxMetadataContent content);
        messageId = content.MessageId;
        return state;
    }

    /// <summary>
    /// Reads the text front to back and keeps no copy. <paramref name="content"/> is empty unless the text is readable.
    /// A higher version is recognized before the rest is looked at, because its rest can be anything.
    /// </summary>
    internal static OutboxMetadataState ReadAll(ReadOnlySpan<byte> utf8, out OutboxMetadataContent content)
    {
        content = default;
        if (utf8.IsEmpty) return OutboxMetadataState.Readable;
        OutboxMetadataContent found = default;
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
                var valid = true;
                if (reader.ValueTextEquals("messageId"u8)) valid = TryReadId(ref reader, out found.MessageId);
                else if (reader.ValueTextEquals("conversationId"u8)) valid = TryReadId(ref reader, out found.ConversationId);
                else if (reader.ValueTextEquals("initiatorId"u8)) valid = TryReadId(ref reader, out found.InitiatorId);
                // Compared without unescaping, which throws for a short name that is no text. Only this library writes the name.
                else if (reader.ValueSpan.SequenceEqual("queue"u8))
                {
                    reader.Read();
                    if (reader.TokenType != JsonTokenType.String) return OutboxMetadataState.Invalid;
                    // Known limit: a name with a quote, a backslash or an emoji is escaped and makes a string and an array at each read.
                    // ! A string token is never null.
                    found.Queue = reader.ValueIsEscaped ? Encoding.UTF8.GetBytes(reader.GetString()!) : reader.ValueSpan;
                    valid = !found.Queue.IsEmpty;
                }
                else if (reader.ValueTextEquals("headers"u8))
                {
                    reader.Read();
                    var start = (int)reader.TokenStartIndex;
                    valid = TrySkipHeaders(ref reader);
                    if (valid) found.Headers = utf8[start..(int)reader.BytesConsumed];
                }
                else reader.Skip();
                if (!valid) return OutboxMetadataState.Invalid;
            }
            // Anything after the object makes this read throw.
            reader.Read();
        }
        // InvalidOperationException: an escape that is no valid UTF-16.
        catch (Exception ex) when (ex is JsonException or InvalidOperationException) { return OutboxMetadataState.Invalid; }
        content = found;
        return OutboxMetadataState.Readable;
    }

    private static bool TryReadId(ref Utf8JsonReader reader, out Guid? id)
    {
        reader.Read();
        id = null;
        if (reader.TokenType != JsonTokenType.String || !reader.TryGetGuid(out var value) || value == Guid.Empty) return false;
        id = value;
        return true;
    }

    // Checks every value, so ReadHeaders cannot fail for a row that the dispatcher let through.
    private static bool TrySkipHeaders(ref Utf8JsonReader reader)
    {
        if (reader.TokenType != JsonTokenType.StartObject) return false;
        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            if (reader.ValueIsEscaped) _ = reader.GetString();
            reader.Read();
            switch (reader.TokenType)
            {
                case JsonTokenType.String:
                    if (reader.ValueIsEscaped) _ = reader.GetString();
                    break;
                case JsonTokenType.Number:
                    if (IsDouble(reader.ValueSpan) ? !reader.TryGetDouble(out var number) || !double.IsFinite(number) : !reader.TryGetInt64(out _))
                        return false;
                    break;
                case JsonTokenType.True or JsonTokenType.False: break;
                default: return false;
            }
        }
        return true;
    }

    internal static bool IsDouble(ReadOnlySpan<byte> number) => number.IndexOfAny((byte)'.', (byte)'e', (byte)'E') >= 0;

    /// <summary>The names and values of <see cref="OutboxMetadataContent.Headers"/>, in stored order.</summary>
    internal static KeyValuePair<string, object>[] ReadHeaders(ReadOnlySpan<byte> headers)
    {
        if (headers.IsEmpty) return [];
        var found = new List<KeyValuePair<string, object>>();
        var reader = new Utf8JsonReader(headers);
        reader.Read();
        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            // ! A property name and a string token are never null.
            var name = reader.GetString()!;
            reader.Read();
            object value = reader.TokenType switch
            {
                JsonTokenType.String => reader.GetString()!,
                JsonTokenType.Number => IsDouble(reader.ValueSpan) ? reader.GetDouble() : (object)reader.GetInt64(),
                _ => reader.GetBoolean(),
            };
            found.Add(new(name, value));
        }
        return [.. found];
    }

    /// <summary>
    /// What makes two rows different messages when a call is repeated: the outside id, the queue or the headers. Null for the same message.
    /// The conversation and the initiator tell where a message came from, as the trace does, and are not compared.
    /// </summary>
    internal static string? Difference(string? stored, string? given)
    {
        if (stored == given) return null;
        ReadOnlySpan<byte> storedText = Encoding.UTF8.GetBytes(stored ?? ""), givenText = Encoding.UTF8.GetBytes(given ?? "");
        if (ReadAll(storedText, out OutboxMetadataContent a) != OutboxMetadataState.Readable
            || ReadAll(givenText, out OutboxMetadataContent b) != OutboxMetadataState.Readable) return "metadata";
        return a.MessageId != b.MessageId ? "message id" : !a.Queue.SequenceEqual(b.Queue) ? "queue" : a.Headers.SequenceEqual(b.Headers) ? null : "set of headers";
    }
}
