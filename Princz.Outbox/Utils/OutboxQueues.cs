using System.Collections.Frozen;
using System.Diagnostics.CodeAnalysis;
using System.Text;
using CommunityToolkit.Diagnostics;

namespace Princz.Outbox;

/// <summary>The queues that a message may name with <see cref="OutboxPublishOptions.Queue"/>. Static, as the type ids are.</summary>
public static class OutboxQueues
{
    /// <summary>The longest name that AMQP 0.9.1 can send.</summary>
    private const int MaxBytes = 255;

    private static readonly UTF8Encoding s_strict = new(false, throwOnInvalidBytes: true);
    private static readonly Lock s_gate = new();
    // Replaced as a whole. The name is kept as one string, so a lookup by the bytes of a row makes none.
    private static volatile FrozenDictionary<byte[], string> s_names = FrozenDictionary.ToFrozenDictionary<byte[], string>([], Utf8Comparer.Instance);

    internal static bool HasNames => s_names.Count != 0;

    /// <summary>
    /// Allows <paramref name="queues"/>. Call it at startup in every process that writes a message for a queue and in every process
    /// that dispatches one. A publishing call refuses another name, and a dispatcher leaves a row for another queue waiting.
    /// </summary>
    /// <remarks>This creates no queue. A name that was added stays for the life of the process.</remarks>
    /// <param name="queues">Each name has 1 to 255 bytes in UTF-8, no control character, and does not begin with <c>amq.</c>.</param>
    /// <exception cref="ArgumentException">A name is not valid. None of them was added.</exception>
    public static void Add(params string[] queues)
    {
        ArgumentNullException.ThrowIfNull(queues);
        foreach (var queue in queues)
            if (Error(queue) is { } error) ThrowHelper.ThrowArgumentException(nameof(queues), error);
        lock (s_gate) s_names = s_names.Values.Union(queues, StringComparer.Ordinal).ToFrozenDictionary(Encoding.UTF8.GetBytes, Utf8Comparer.Instance);
    }

    private static string? Error(string? queue)
    {
        if (string.IsNullOrEmpty(queue)) return "A queue name is empty.";
        int bytes;
        try { bytes = s_strict.GetByteCount(queue); }
        catch (EncoderFallbackException) { return "A queue name holds half of a surrogate pair."; }
        if (bytes > MaxBytes) return $"The queue name '{queue}' has more than {MaxBytes} bytes.";
        if (queue.Any(char.IsControl)) return "A queue name holds a control character.";
        return queue.StartsWith("amq.", StringComparison.Ordinal) ? $"The queue name '{queue}' begins with 'amq.', which the broker keeps for itself." : null;
    }

    /// <summary>For a publishing call, before anything is stored.</summary>
    /// <param name="queue">The name that the call gives.</param>
    /// <param name="unlisted">Takes also a name that was not added, for a test of a handler.</param>
    internal static void EnsureAllowed(string queue, bool unlisted)
    {
        if (Error(queue) is { } error) ThrowHelper.ThrowArgumentException(nameof(OutboxPublishOptions.Queue), error);
        if (unlisted) return;
        Span<byte> utf8 = stackalloc byte[MaxBytes];
        var length = Encoding.UTF8.GetBytes(queue, utf8);
        if (!TryGet(utf8[..length], out _))
            ThrowHelper.ThrowArgumentException(nameof(OutboxPublishOptions.Queue), $"The queue '{queue}' is not registered, so a wrong name cannot "
                + $"leave a message without a receiver. Call SendsTo(\"{queue}\") in AddMessaging, or OutboxQueues.Add(\"{queue}\") at startup without it. The dispatchers need the same call.");
    }

    /// <summary>The name for the bytes of a row, or false for a queue that this process does not know. Allocates nothing.</summary>
    internal static bool TryGet(ReadOnlySpan<byte> utf8, [NotNullWhen(true)] out string? queue) =>
        s_names.GetAlternateLookup<ReadOnlySpan<byte>>().TryGetValue(utf8, out queue);

    /// <summary>The queue that <paramref name="message"/> names, or null without one. False for a queue that this process does not know.</summary>
    /// <remarks>Metadata that cannot be read names none: the dispatcher hands out no such row, and a publisher refuses it later.</remarks>
    internal static bool TryRead(in OutboxStoredMessage message, out string? queue)
    {
        queue = null;
        return message.Metadata.IsEmpty || OutboxMetadata.ReadAll(message.Metadata.Span, out var content) != OutboxMetadataState.Readable
            || content.Queue.IsEmpty || TryGet(content.Queue, out queue);
    }

    private sealed class Utf8Comparer : IEqualityComparer<byte[]>, IAlternateEqualityComparer<ReadOnlySpan<byte>, byte[]>
    {
        internal static readonly Utf8Comparer Instance = new();

        public bool Equals(byte[]? x, byte[]? y) => x.AsSpan().SequenceEqual(y);

        public int GetHashCode(byte[] obj) => GetHashCode(obj.AsSpan());

        public bool Equals(ReadOnlySpan<byte> alternate, byte[] other) => alternate.SequenceEqual(other);

        public int GetHashCode(ReadOnlySpan<byte> alternate)
        {
            var hash = new HashCode();
            hash.AddBytes(alternate);
            return hash.ToHashCode();
        }

        public byte[] Create(ReadOnlySpan<byte> alternate) => alternate.ToArray();
    }
}
