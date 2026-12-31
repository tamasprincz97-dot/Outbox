namespace Princz.Messaging;

/// <summary>Sets for one handler class what the conventions would choose. Every property is optional.</summary>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class HandlerAttribute : Attribute
{
    /// <summary>The queue, instead of <c>service.handler-class</c>. Set it to the present name before a class is renamed: messages
    /// that wait in the old queue would stay there.</summary>
    public string? Queue { get; set; }

    /// <summary>
    /// The consumer half of the inbox marker, instead of <see cref="Princz.Outbox.InboxConsumerId.Of(Type)"/>. Set it to the present
    /// number before a class is renamed or moved: with a new number a repeated delivery is processed again.
    /// </summary>
    public int ConsumerId
    {
        get => OwnConsumerId ?? 0;
        set => OwnConsumerId = value;
    }

    // An attribute has no nullable properties, and 0 is a number like any other.
    internal int? OwnConsumerId { get; private set; }

    /// <summary>The most messages of one commit, 16 by default. Set 1 for a handler that calls other systems: a message that fails can
    /// make the handlers of its group run again.</summary>
    public int GroupSize { get; set; } = 16;

    /// <summary>How many groups run at the same time in this process, 8 by default. Each needs a database connection while it commits.</summary>
    public int Concurrency { get; set; } = 8;
}
