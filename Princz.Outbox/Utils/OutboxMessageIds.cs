using ByteAether.Ulid;
using Ulid = ByteAether.Ulid.Ulid;

namespace Princz.Outbox.Utils;

/// <summary>
/// Creates event ids. A ULID converted to a <see cref="Guid"/> sorts by creation time as a PostgreSQL uuid, so rows land at
/// the end of the primary-key index.
/// </summary>
public static class OutboxMessageIds
{
    // Non-monotonic: ids made in the same millisecond need not sort among themselves, which saves the shared counter.
    private static readonly Ulid.GenerationOptions Options = new()
    {
        Monotonicity = Ulid.GenerationOptions.MonotonicityOptions.NonMonotonic,
        InitialRandomSource = new PseudoRandomProvider()
    };

    public static Guid New() => Ulid.New(Options);
}
