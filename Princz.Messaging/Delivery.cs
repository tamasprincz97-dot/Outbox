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

    /// <summary>It can never be read.</summary>
    DeadLetter,
}

/// <summary>One delivery. A receiver keeps its own data in a derived class and may use the object again after the group.</summary>
internal class Delivery
{
    internal Guid MessageId { get; set; }

    internal HandlerRoute Route { get; set; } = null!;

    /// <summary>Valid until the group is settled.</summary>
    internal ReadOnlyMemory<byte> Body { get; set; }

    /// <summary>Decided by <see cref="GroupProcessor.ProcessAsync"/>.</summary>
    internal Settlement Settlement { get; set; }

    /// <summary>Whether a marker, or another copy in the group, showed that the message is done.</summary>
    internal bool Duplicate { get; set; }

    /// <summary>The first delivery of the same message in the group, whose settlement this copy takes over.</summary>
    internal Delivery? Original { get; set; }

    /// <summary>Why the message failed, until its marker was looked for.</summary>
    internal Exception? Failure { get; set; }

    internal void Begin(Delivery? original)
    {
        Settlement = Settlement.Pending;
        Duplicate = false;
        Original = original;
        Failure = null;
    }
}
