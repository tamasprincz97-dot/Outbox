using CommunityToolkit.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace Princz.Outbox;

/// <summary>
/// The rules for application headers: which names and values a publishing call accepts, and which headers of a consumed message
/// are copied. A header that the caller set is refused with an error; a copied one is left out, never refused.
/// </summary>
internal static class OutboxHeaders
{
    /// <summary>An AMQP header name is a short string.</summary>
    internal const int MaxNameBytes = 255;
    /// <summary>
    /// The most that all headers of a message may take as JSON. All properties of a RabbitMQ message must fit into one frame
    /// (128 KiB by default). A larger set closes the connection, and with it every other message in flight.
    /// </summary>
    internal const int MaxBytes = 32 * 1024;

    private static readonly UTF8Encoding s_strict = new(false, throwOnInvalidBytes: true);

    // Written by a publisher of this library or read by a framework that receives its messages, on any transport. CC and BCC make
    // RabbitMQ route a message to more queues.
    private static readonly HashSet<string> s_owned = new(StringComparer.OrdinalIgnoreCase)
    {
        "message-id", "type", "content-type", "content-encoding", "correlation-id", "traceparent", "message-type", "id", "parent-id",
        "MessageId", "CorrelationId", "ConversationId", "InitiatorId", "RequestId", "SourceAddress", "DestinationAddress",
        "ResponseAddress", "FaultAddress", "ExpirationTime", "SentTime", "CC", "BCC",
    };

    // What the transport and its client add to a message that arrives.
    private static readonly HashSet<string> s_transport = new(StringComparer.OrdinalIgnoreCase)
    {
        "RabbitMQ-ExchangeName", "RabbitMQ-RoutingKey", "RabbitMQ-DeliveryTag", "RabbitMQ-ConsumerTag", "x-dotnet-pub-seq-no",
        "x-death", "x-first-death-exchange", "x-first-death-queue", "x-first-death-reason", "x-last-death-exchange", "x-last-death-queue",
        "x-last-death-reason", "x-delivery-count", "x-delay",
    };

    // The names of what the outbox cannot do, for a clearer error than "reserved".
    private static readonly HashSet<string> s_unsupported = new(StringComparer.OrdinalIgnoreCase)
    {
        "RequestId", "ResponseAddress", "FaultAddress", "ExpirationTime", "MT-Request-Id", "MT-Response-Address", "MT-Fault-Address",
        "MT-Expiration-Time",
    };

    /// <summary>MT-Outbox-Seq, the publish number of the RabbitMQ publisher, is one of the MT- names.</summary>
    internal static bool IsOwned(string name) => s_owned.Contains(name)
        || name.StartsWith("MT-", StringComparison.OrdinalIgnoreCase) || name.StartsWith("Nats-", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The headers of one message: those the caller <paramref name="given"/>, over those <paramref name="copied"/> from a consumed
    /// message. Names that differ only in case are one header, and the last value counts. Null for none.
    /// </summary>
    /// <exception cref="ArgumentException">A header of the caller is refused.</exception>
    internal static SortedDictionary<string, object>? Collect(IEnumerable<KeyValuePair<string, object>>? given,
        SortedDictionary<string, object>? copied)
    {
        if (given is null) return copied;
        var headers = New();
        var most = AroundHeaders;
        foreach (var (name, value) in given)
        {
            if (NameError(name) is { } nameError) ThrowHelper.ThrowArgumentException(nameof(OutboxPublishOptions.Headers), nameError);
            if (s_unsupported.Contains(name))
                ThrowHelper.ThrowArgumentException(nameof(OutboxPublishOptions.Headers), $"The outbox cannot send the header '{name}'. It has "
                    + "no request id, response address, fault address or expiry, because it sends a message after the commit and perhaps "
                    + "much later. Send a request, or a message that expires, directly with the bus.");
            if (IsOwned(name))
                ThrowHelper.ThrowArgumentException(nameof(OutboxPublishOptions.Headers), $"The header name '{name}' belongs to the library, "
                    + "a framework or the broker. Give the header another name.");
            if (ValueError(value) is { } valueError)
                ThrowHelper.ThrowArgumentException(nameof(OutboxPublishOptions.Headers), $"The header '{name}' cannot be stored: {valueError}.");
            headers[name] = value;
            most += MostBytes(name, value);
        }
        if (most > MaxBytes && Size(headers) > MaxBytes)
            ThrowHelper.ThrowArgumentException(nameof(OutboxPublishOptions.Headers), $"The headers take more than {MaxBytes} bytes together. "
                + "Put large values into the message.");
        if (copied is not null)
        {
            var all = new SortedDictionary<string, object>(headers, StringComparer.OrdinalIgnoreCase);
            foreach (var (name, value) in copied)
            {
                all.TryAdd(name, value);
                most += MostBytes(name, value);
            }
            if (most <= MaxBytes || Size(all) <= MaxBytes) return all;
            // The copied ones never make a call fail.
            OutboxInstrumentation.CopiedHeadersDropped.Add(copied.Count);
        }
        return headers.Count == 0 ? null : headers;
    }

    /// <summary>
    /// The headers of a consumed message that a message published while it is handled takes over. Names of the library, the
    /// framework and the transport are left out. A name or a value that cannot be stored is left out and counted.
    /// </summary>
    internal static SortedDictionary<string, object>? Copy(IEnumerable<KeyValuePair<string, object>> consumed)
    {
        SortedDictionary<string, object>? headers = null;
        var dropped = 0;
        var most = AroundHeaders;
        foreach (var (name, value) in consumed)
        {
            if (name is not null && (IsOwned(name) || s_transport.Contains(name))) continue;
            // Smaller numbers, which other clients send, fit into the stored types without a loss.
            object? stored = value switch
            {
                int or short or sbyte or byte or ushort or uint => Convert.ToInt64(value, null),
                float single => (double)single,
                // What MassTransit's own serializer makes of a header in an envelope.
                JsonElement json => FromJson(json),
                _ => value,
            };
            if (NameError(name) is null && ValueError(stored) is null)
            {
                (headers ??= New())[name!] = stored!;
                most += MostBytes(name!, stored!);
            }
            else dropped++;
        }
        if (headers is not null && most > MaxBytes && Size(headers) > MaxBytes)
        {
            dropped += headers.Count;
            headers = null;
        }
        if (dropped > 0) OutboxInstrumentation.CopiedHeadersDropped.Add(dropped);
        return headers;
    }

    // What cannot be stored without a change stays a JsonElement, or is null; ValueError then refuses it.
    private static object? FromJson(JsonElement json)
    {
        switch (json.ValueKind)
        {
            case JsonValueKind.String:
                try { return json.GetString(); }
                catch (InvalidOperationException) { return null; } // Half of a surrogate pair.
            case JsonValueKind.True or JsonValueKind.False: return json.GetBoolean();
            case JsonValueKind.Number:
                if (json.TryGetInt64(out var number)) return number;
                // An integer beyond long would lose digits as a double.
                return OutboxMetadata.IsDouble(JsonMarshal.GetRawUtf8Value(json)) ? json.GetDouble() : json;
            default: return json;
        }
    }

    private static SortedDictionary<string, object> New() => new(StringComparer.OrdinalIgnoreCase);

    // Size makes the whole text, so it is asked only when this sum is above the limit. JSON writes a char as at most 6 bytes, and the
    // rest of a header, also a value that is not text, takes less than 64.
    private const long AroundHeaders = 64;

    private static long MostBytes(string name, object value) => 64 + (6L * (name.Length + ((value as string)?.Length ?? 0)));

    private static int Size(SortedDictionary<string, object> headers) =>
        Encoding.UTF8.GetByteCount(OutboxMetadata.Format(null, null, null, headers) ?? "");

    private static string? NameError(string? name)
    {
        if (string.IsNullOrEmpty(name)) return "A header name is empty.";
        foreach (var letter in name)
            if (char.IsControl(letter)) return $"The header name '{name}' has a control character.";
        return Utf8Length(name) switch
        {
            < 0 => "A header name is not valid text: it has half of a surrogate pair.",
            > MaxNameBytes => $"The header name '{name}' has more than {MaxNameBytes} bytes in UTF-8.",
            _ => null,
        };
    }

    private static string? ValueError(object? value) => value switch
    {
        string text => text.Contains('\0') ? "its text has the character U+0000"
            : Utf8Length(text) < 0 ? "its text has half of a surrogate pair" : null,
        double number => double.IsFinite(number) ? null : "it is not a finite number",
        long or bool or Guid or DateTimeOffset => null,
        null => "it is null",
        _ => $"its type is {value.GetType()}, and only string, long, double, bool, Guid and DateTimeOffset are supported",
    };

    // -1 for text that UTF-8 cannot hold, which would be stored changed.
    private static int Utf8Length(string text)
    {
        try { return s_strict.GetByteCount(text); }
        catch (EncoderFallbackException) { return -1; }
    }
}
