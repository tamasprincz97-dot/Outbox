using System.Diagnostics;

namespace Princz.Outbox;

/// <summary>
/// The W3C traceparent kept as the UTF-8 bytes PostgreSQL stores and AMQP carries, so the read-to-publish path never makes a
/// string of it.
/// </summary>
internal static class TraceParentUtf8
{
    /// <summary>Length of a version-00 traceparent: <c>00-{32 hex trace id}-{16 hex span id}-{2 hex flags}</c>.</summary>
    internal const int Version00Length = 55;

    /// <summary>
    /// Parses a stored traceparent into the remote context a batch span links to. False for anything that is not a valid
    /// traceparent, so a malformed row is published without a link instead of failing its batch.
    /// </summary>
    internal static bool TryParse(ReadOnlySpan<byte> utf8, out ActivityContext context)
    {
        context = default;
        // Same rules as the runtime's string parser: exactly 55 bytes, any lowercase-hex version but ff, lowercase-hex ids
        // that are not all zeros, lowercase-hex flags.
        if (utf8.Length != Version00Length || !IsLowerHex(utf8[..2]) || utf8[..2].SequenceEqual("ff"u8)) return false;
        var traceId = utf8.Slice(3, 32);
        var spanId = utf8.Slice(36, 16);
        var flags = utf8.Slice(53, 2);
        if (!IsLowerHex(traceId) || !IsLowerHex(spanId) || !IsLowerHex(flags) || IsAllZeros(traceId) || IsAllZeros(spanId)) return false;
        context = new ActivityContext(ActivityTraceId.CreateFromUtf8String(traceId), ActivitySpanId.CreateFromUtf8String(spanId),
            (ActivityTraceFlags)(HexValue(flags[0]) << 4 | HexValue(flags[1])), traceState: null, isRemote: true);
        return true;
    }

    private static bool IsLowerHex(ReadOnlySpan<byte> span) => !span.ContainsAnyExcept("0123456789abcdef"u8);

    private static bool IsAllZeros(ReadOnlySpan<byte> span) => !span.ContainsAnyExcept((byte)'0');

    private static int HexValue(byte c) => c <= '9' ? c - '0' : c - 'a' + 10;
}
