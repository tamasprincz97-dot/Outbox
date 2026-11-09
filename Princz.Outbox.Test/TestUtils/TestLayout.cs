using Princz.Outbox.Outbox.Storage;

namespace Princz.Outbox.Test.TestUtils;

/// <summary>
/// Tier 2: the layout that suites not parameterized over layouts run against. Set <c>OUTBOX_TEST_LAYOUT=Split</c> for the
/// second CI job; the default is <see cref="OutboxStorageLayout.SingleTable"/>.
/// </summary>
public static class TestLayout
{
    public static OutboxStorageLayout Current { get; } =
        Enum.TryParse<OutboxStorageLayout>(Environment.GetEnvironmentVariable("OUTBOX_TEST_LAYOUT"), ignoreCase: true, out var layout)
            && Enum.IsDefined(layout)
            ? layout
            : OutboxStorageLayout.SingleTable;

    /// <summary>The raw-SQL table names of <see cref="Current"/>.</summary>
    public static OutboxTestTables Tables => OutboxTestTables.For(Current);
}
