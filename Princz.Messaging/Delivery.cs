using System.Diagnostics;
using Princz.Outbox;

namespace Princz.Messaging;

/// <summary>What the receiver tells the broker about a delivery.</summary>
internal enum Settlement
{
    /// <summary>Not decided yet.</summary>
    Pending = 0,

    /// <summary>It is done: committed now or before.</summary>
    Acknowledge,

    /// <summary>It failed. The broker counts the attempt and delivers it again, or makes it a dead letter at the limit.</summary>
    Reject,

    /// <summary>It is not its fault. The broker delivers it again and does not count.</summary>
    Return,

    /// <summary>It has failed for the last time, or can never be read.</summary>
    DeadLetter,
}

/// <summary>One delivery. A receiver keeps its own data in a derived class and may use the object again after the group.</summary>
internal class Delivery
{
    internal Guid MessageId { get; set; }

    internal HandlerRoute Route { get; set; } = null!;

    /// <summary>Valid until the group is settled.</summary>
    internal ReadOnlyMemory<byte> Body { get; set; }

    /// <summary>How large the body is when it is decoded, or 0 for a plain one. The receiver has checked it against its limit.</summary>
    internal int DecodedBytes { get; set; }

    /// <summary>The traceparent header as it came, or null. Nothing has checked it.</summary>
    internal byte[]? TraceParent { get; set; }

    /// <summary>Goes on to the events of the handler that have none of their own.</summary>
    internal Guid? CorrelationId { get; set; }

    /// <summary>How many earlier deliveries counted as failed.</summary>
    internal int Counted { get; set; }

    /// <summary>Whether a failure of this delivery makes the message a dead letter.</summary>
    internal bool IsLast { get; set; }

    /// <summary>Whether the last attempt ended with its process or its connection. The handler does not run again. Also <see cref="IsLast"/>.</summary>
    internal bool IsSpare { get; set; }

    /// <summary>Whether the message was a dead letter before, here or in another queue. It then gets no spare delivery.</summary>
    internal bool IsReplayed { get; set; }

    /// <summary>Differs each time the message comes back from the dead-letter queue; zero before the first time.</summary>
    internal (long Count, long Time) Round { get; set; }

    /// <summary>The trace of the publisher, while somebody listens and when the header was valid.</summary>
    internal ActivityContext Trace { get; private set; }

    private string? _eventTraceParent;

    /// <summary>Decided by <see cref="GroupProcessor.ProcessAsync"/>.</summary>
    internal Settlement Settlement { get; set; }

    /// <summary>Whether a marker, or another copy in the group, showed that the message is done.</summary>
    internal bool Duplicate { get; set; }

    /// <summary>The first delivery of the same message in the group, whose settlement this copy takes over.</summary>
    internal Delivery? Original { get; set; }

    /// <summary>Why the message failed, until its marker was looked for.</summary>
    internal Exception? Failure { get; set; }

    /// <summary>The hash of the key, or null for a message that waits for no other. Two keys with one hash wait for each other.</summary>
    internal int? Key { get; set; }

    /// <summary>The message, decoded for its key. For the first run of the handler only.</summary>
    internal object? Message { get; set; }

    /// <summary>Why there is no key. Each run of the handler fails with it.</summary>
    internal Exception? KeyFailure { get; set; }

    /// <summary>Why a filter left the message out the last time that its handler was to run, or null.</summary>
    internal string? SkipReason { get; set; }

    internal void Begin(Delivery? original)
    {
        SkipReason = null;
        Settlement = Settlement.Pending;
        Duplicate = false;
        Original = original;
        Failure = null;
        (Trace, _eventTraceParent) = (default, null);
    }

    /// <summary>The traceparent of an event that the handler publishes now.</summary>
    /// <remarks>An activity counts as the parent only in the trace of this message. The span of a group has another trace, and so can have
    /// what the handler starts.</remarks>
    internal string? EventTraceParent()
    {
        if (Trace == default) return OutboxEventId.CurrentTraceParent();
        if (Activity.Current is { IdFormat: ActivityIdFormat.W3C } current && current.TraceId == Trace.TraceId) return current.Id;
        // Not the header as it came: the parser takes other versions and separators.
        return _eventTraceParent ??= $"00-{Trace.TraceId}-{Trace.SpanId}-{((Trace.TraceFlags & ActivityTraceFlags.Recorded) != 0 ? "01" : "00")}";
    }

    /// <summary>Sets <see cref="Trace"/>. Costs two strings, so only for a listener.</summary>
    internal void ReadTrace() => Trace = TraceParentUtf8.TryParse(TraceParent, out var trace) ? trace : default;
}
