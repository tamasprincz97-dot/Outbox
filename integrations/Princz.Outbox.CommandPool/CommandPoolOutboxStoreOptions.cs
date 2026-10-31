using global::NpgsqlCommandPool;

namespace Princz.Outbox.Outbox.Storage;

/// <summary>Bounds the optional adapter's retained prepared connections and batch storage.</summary>
public sealed class CommandPoolOutboxStoreOptions
{
    public int MaxRetainedPerCommand { get; init; } = 1;
    public int MinRetainedPerCommand { get; init; }
    public TimeSpan IdleTimeout { get; init; } = TimeSpan.FromMinutes(1);
    public int MaxRetainedBatchCapacity { get; init; } = 1024;

    /// <summary>
    /// Shared budget across pools. Defaults to CommandPool's data-source-wide quarter-pool
    /// budget, or zero for a one-connection data source. Must leave one business connection free.
    /// </summary>
    public RetentionBudget? RetentionBudget { get; init; }
}
