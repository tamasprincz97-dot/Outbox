using Princz.Outbox.Persistence.Npgsql;

namespace Princz.Outbox.Test.TestUtils;

/// <summary>
/// Tier 2: the layout that suites not parameterized over layouts run against. Set <c>OUTBOX_TEST_LAYOUT=Split</c> for the
/// second CI job; the default is <see cref="OutboxStorageLayout.SingleTable"/>. A value that is not a layout throws, so a
/// misspelled variable cannot run the default layout twice.
/// </summary>
public static class TestLayout
{
    public static OutboxStorageLayout Current { get; } = Parse(Environment.GetEnvironmentVariable("OUTBOX_TEST_LAYOUT"));

    private static OutboxStorageLayout Parse(string? value) =>
        string.IsNullOrEmpty(value) ? OutboxStorageLayout.SingleTable
        : Enum.TryParse<OutboxStorageLayout>(value, ignoreCase: true, out var layout) && Enum.IsDefined(layout) ? layout
        : throw new InvalidOperationException($"OUTBOX_TEST_LAYOUT='{value}' is not an OutboxStorageLayout.");

    /// <summary>The raw-SQL table names of <see cref="Current"/>.</summary>
    public static OutboxTestTables Tables => OutboxTestTables.For(Current);
}
