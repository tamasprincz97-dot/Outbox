using System.Text.Json;
using System.Text.Json.Serialization;

namespace Princz.Messaging;

/// <summary>
/// A handler gave up on a <typeparamref name="T"/>, which is now in the dead-letter queue of that handler. A service sends it when it calls
/// <see cref="MessagingBuilder.PublishFaults"/>; any service handles it with <c>IHandle&lt;Faulted&lt;T&gt;&gt;</c>.
/// </summary>
/// <remarks>
/// <para>It says that one queue gave up now, not that the message is never done: somebody can send it again from the dead-letter queue. Then
/// it can fail again, which is another <see cref="Faulted{T}"/> with the same <see cref="FaultedMessageId"/>.</para>
/// <para>Its name on the wire is that of <typeparamref name="T"/> with <c>.faulted</c>. A handler of it that gives up causes no further one.
/// Source generated JSON needs <c>[JsonSerializable(typeof(Faulted&lt;T&gt;))]</c>.</para>
/// </remarks>
/// <typeparam name="T">A type with a <see cref="Princz.Outbox.MessageAttribute"/>, whose name has at most 119 bytes.</typeparam>
public sealed record Faulted<T>
{
    // The names are fixed, because the sender writes them without the serializer of the application.

    /// <summary>The id of the message that failed. A subscriber that must act once for each message uses it as its key.</summary>
    [JsonPropertyName("faultedMessageId")]
    public required Guid FaultedMessageId { get; init; }

    /// <summary>The message as it was sent. The default of <typeparamref name="T"/> when its body could not be read.</summary>
    [JsonPropertyName("message")]
    public T? Message { get; init; }

    /// <summary>The queue of the handler that gave up, such as <c>shipping.ship-order</c>.</summary>
    [JsonPropertyName("queue")]
    public required string Queue { get; init; }

    /// <summary>Why it gave up.</summary>
    [JsonPropertyName("reason")]
    public required FaultReason Reason { get; init; }

    /// <summary>The full name of the type of the last error, or null. Never its text, which can hold what a customer wrote.</summary>
    [JsonPropertyName("exceptionType")]
    public string? ExceptionType { get; init; }

    /// <summary>How many deliveries counted, the last one included, as the broker tells it.</summary>
    [JsonPropertyName("attempts")]
    public required int Attempts { get; init; }

    /// <summary>When it gave up.</summary>
    [JsonPropertyName("faultedAt")]
    public required DateTimeOffset FaultedAt { get; init; }
}

/// <summary>Why a handler gave up on a message. Sent as text.</summary>
[JsonConverter(typeof(FaultReasonConverter))]
public enum FaultReason
{
    /// <summary>A reason that this version does not know: the sender is newer.</summary>
    Unknown = 0,

    /// <summary>The handler, or a statement that it recorded, failed at the last attempt.</summary>
    Failed = 1,

    /// <summary>The handler was over its time at the last attempt.</summary>
    TimedOut,

    /// <summary>The body is not the JSON of the message. No attempt can read it.</summary>
    Unreadable,

    /// <summary>The handler ended the transaction of the runtime, so its data may be committed.</summary>
    TransactionEnded,

    /// <summary>The message came once more after its last attempt. The process or its connection to the broker ended during that attempt, or the
    /// handler failed and its fault could not be stored then. The error is not known any more.</summary>
    ConnectionLost,
}

/// <summary>Writes a <see cref="FaultReason"/> as text, and reads one that it does not know as <see cref="FaultReason.Unknown"/>.</summary>
/// <remarks>Public, because source generated JSON of an application names it.</remarks>
public sealed class FaultReasonConverter : JsonConverter<FaultReason>
{
    /// <inheritdoc />
    public override FaultReason Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.String) throw new JsonException();
        var text = reader.GetString();
        return Enum.TryParse<FaultReason>(text, out var reason) && Enum.IsDefined(reason) && reason.ToString() == text
            ? reason : FaultReason.Unknown;
    }

    /// <inheritdoc />
    public override void Write(Utf8JsonWriter writer, FaultReason value, JsonSerializerOptions options) => writer.WriteStringValue(value.ToString());
}
