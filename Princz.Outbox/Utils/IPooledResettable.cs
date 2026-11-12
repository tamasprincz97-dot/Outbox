namespace Princz.Outbox;

/// <summary>A pooled object, such as a command or a message batch. The pool disposes one it drops or still retains when disposed.</summary>
internal interface IPooledResettable : IDisposable
{
    /// <summary>Readies it for the next renter, for example by unbinding a connection and clearing values. False when it grew too large to keep.</summary>
    bool TryReset();
}
