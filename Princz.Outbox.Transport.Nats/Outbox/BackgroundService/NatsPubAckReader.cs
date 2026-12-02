using System.Buffers;
using System.Text.Json;
using NATS.Client.Core;
using NATS.Client.JetStream;
using NATS.Client.JetStream.Models;

namespace Princz.Outbox.Transport.Nats;

/// <summary>
/// Reads a PubAck without allocating when it reports a stored message: such a reply becomes <see cref="Stored"/>, one
/// instance for every message, instead of a new <see cref="PubAckResponse"/> and its stream name. Any other reply (an
/// error, a missing or blank stream, a zero sequence, an escaped or non-ASCII stream name, unreadable JSON) is read by the
/// client's own serializer, as before, so <see cref="NatsOutboxPublisher.Classify(in NatsMsg{PubAckResponse})"/> sees it
/// unchanged.
/// </summary>
internal sealed class NatsPubAckReader : INatsDeserialize<PubAckResponse>
{
    internal static readonly NatsPubAckReader Default = new();

    /// <summary>
    /// What a stored message's PubAck reads as. Shared: the publisher only classifies it, by its stream and sequence, and
    /// hands it to no one.
    /// </summary>
    internal static readonly PubAckResponse Stored = new() { Stream = "stored", Seq = 1 };

    private static readonly INatsDeserialize<PubAckResponse> Full = NatsJSJsonSerializer<PubAckResponse>.Default;

    public PubAckResponse? Deserialize(in ReadOnlySequence<byte> buffer) => IsStored(buffer) ? Stored : Full.Deserialize(buffer);

    /// <summary>
    /// True for a JSON object alone with a non-blank ASCII "stream", a "seq" above zero, no "error", and a "duplicate"
    /// and "domain" of the types the client's serializer accepts.
    /// </summary>
    internal static bool IsStored(in ReadOnlySequence<byte> buffer)
    {
        if (buffer.IsEmpty) return false;
        try
        {
            var reader = new Utf8JsonReader(buffer);
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject) return false;
            bool stream = false, seq = false;
            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.EndObject) break;
                if (reader.TokenType != JsonTokenType.PropertyName) return false;
                if (reader.ValueTextEquals("error"u8)) return false;
                if (reader.ValueTextEquals("stream"u8))
                {
                    if (!reader.Read() || reader.TokenType != JsonTokenType.String || reader.ValueIsEscaped || reader.HasValueSequence) return false;
                    stream = IsNonBlankAscii(reader.ValueSpan);
                    if (!stream) return false;
                }
                else if (reader.ValueTextEquals("seq"u8))
                {
                    if (!reader.Read() || reader.TokenType != JsonTokenType.Number || !reader.TryGetUInt64(out var value)) return false;
                    seq = value != 0;
                    if (!seq) return false;
                }
                // The other fields the client's serializer reads: a type it would reject must reach it, not read as stored.
                else if (reader.ValueTextEquals("duplicate"u8))
                {
                    if (!reader.Read() || reader.TokenType is not (JsonTokenType.True or JsonTokenType.False)) return false;
                }
                else if (reader.ValueTextEquals("domain"u8))
                {
                    if (!reader.Read() || reader.TokenType is not (JsonTokenType.String or JsonTokenType.Null)) return false;
                }
                else
                {
                    reader.Skip();
                }
            }
            // Anything after the object makes the reply unreadable to the client's serializer too (Read throws, caught below).
            return stream && seq && !reader.Read();
        }
        catch (JsonException)
        {
            return false;
        }
    }

    // ASCII only, so the answer is the one string.IsNullOrWhiteSpace gives the decoded name.
    private static bool IsNonBlankAscii(ReadOnlySpan<byte> value)
    {
        var nonBlank = false;
        foreach (var b in value)
        {
            if (b >= 0x80) return false;
            if (!char.IsWhiteSpace((char)b)) nonBlank = true;
        }
        return nonBlank;
    }
}
