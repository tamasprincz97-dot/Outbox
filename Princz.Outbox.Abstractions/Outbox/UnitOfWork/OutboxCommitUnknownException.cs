namespace Princz.Outbox;

/// <summary>
/// A commit that the library sent has an unknown outcome: the transaction may have committed, or may still commit. The answer
/// to the COMMIT was lost, the server stayed silent until the time limit, or a cancellation arrived after the transaction had
/// ended. It is not transient on purpose: a loop that repeats transient errors would repeat work that may be stored. Repeat only
/// when a unique business key or the event ids stop a second effect, and look for the first one otherwise. The original error is
/// the <see cref="Exception.InnerException"/>.
/// </summary>
/// <remarks>The constructor is public, so that an application can test its own retry loop.</remarks>
#pragma warning disable CA1032 // The event ids belong to every instance; a constructor without them would invite an empty list by mistake.
public sealed class OutboxCommitUnknownException : Exception
#pragma warning restore CA1032
{
    /// <summary>Creates the exception for a commit whose outcome is unknown.</summary>
    /// <param name="eventIds">The ids of the events of the commit, where the call knows them; empty otherwise.</param>
    /// <param name="innerException">The error that made the outcome unknown.</param>
    public OutboxCommitUnknownException(IReadOnlyList<Guid> eventIds, Exception? innerException)
        : base("The outcome of the commit is unknown: the transaction may have committed, or may still commit. Repeat the work only "
            + "when a unique business key or the event ids stop a second effect.", innerException)
    {
        ArgumentNullException.ThrowIfNull(eventIds);
        EventIds = eventIds;
    }

    /// <summary>
    /// The ids of the events of the commit. Empty after <c>outbox.CommitAsync</c> and the units of work, which do not report what
    /// was inserted.
    /// </summary>
    public IReadOnlyList<Guid> EventIds { get; }
}
