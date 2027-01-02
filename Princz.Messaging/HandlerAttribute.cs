using System.Data;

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
    /// make the handlers of its group run again. An <see cref="IHandleInTransaction{T}"/> class has one transaction for each message, so it is always 1.</summary>
    public int GroupSize
    {
        get => OwnGroupSize ?? 16;
        set => OwnGroupSize = value;
    }

    internal int? OwnGroupSize { get; private set; }

    /// <summary>The isolation level of an <see cref="IHandleInTransaction{T}"/> class, <see cref="IsolationLevel.ReadCommitted"/> by default. With
    /// a stricter one the handler runs again after a serialization failure.</summary>
    public IsolationLevel IsolationLevel
    {
        get => OwnIsolationLevel ?? IsolationLevel.ReadCommitted;
        set => OwnIsolationLevel = value;
    }

    internal IsolationLevel? OwnIsolationLevel { get; private set; }

    /// <summary>How many groups run at the same time in this process, 8 by default. Each needs a database connection while it commits.</summary>
    public int Concurrency { get; set; } = 8;

    /// <summary>How many messages the broker sends ahead and waits for, from 1 to 65535. By default <see cref="Concurrency"/> times
    /// <see cref="GroupSize"/>, or times 2 for groups of one. For an <see cref="IHandleInTransaction{T}"/> class with a key it is
    /// <see cref="Concurrency"/> times 16, because messages that wait for a key count too. All of them are in memory: a smaller one saves memory
    /// with large messages and makes smaller groups, a larger one helps when the broker is far away.</summary>
    public int Prefetch
    {
        get => OwnPrefetch ?? 0;
        set => OwnPrefetch = value;
    }

    internal int? OwnPrefetch { get; private set; }

    /// <summary>
    /// How many seconds the handler may take for one message, instead of the time of the host, which is 30 s by default. -1 for no limit.
    /// After it the token of the handler is canceled, nothing of the message is committed, and the attempt counts.
    /// </summary>
    /// <remarks>Pass the token on to everything that waits. A handler that ignores it is left behind after a few seconds: it may run on beside a
    /// repeated delivery of its message, and the receiver stops when too many do. A handler without a limit can hold up its queue.</remarks>
    public int TimeoutSeconds
    {
        get => OwnTimeoutSeconds ?? 0;
        set => OwnTimeoutSeconds = value;
    }

    internal int? OwnTimeoutSeconds { get; private set; }

    /// <summary>Null for the time of the host.</summary>
    internal TimeSpan? OwnTimeout => OwnTimeoutSeconds switch
    {
        null => null,
        -1 => Timeout.InfiniteTimeSpan,
        { } seconds => TimeSpan.FromSeconds(seconds),
    };
}
