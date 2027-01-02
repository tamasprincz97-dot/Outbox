namespace Princz.Outbox.Test.TestUtils;

/// <summary>
/// The entry point of the test assembly when a test starts it as a child process (<c>dotnet exec Princz.Outbox.Test.dll
/// &lt;mode&gt; ...</c>), to measure something under process-wide settings such as the JIT's. The test runner does not use it.
/// </summary>
internal static class Program
{
    public static async Task<int> Main(string[] args) => args switch
    {
        [InboxWarmDeliveryProbe.Mode, var connectionString] => await InboxWarmDeliveryProbe.RunAsync(connectionString),
        [TestCases.OutboxWriterPerformanceContractTests.ArrayWriterMovementMode, var connectionString, var layout] =>
            await TestCases.OutboxWriterPerformanceContractTests.MeasureArrayWriterMovementAsync(connectionString, Enum.Parse<Persistence.Npgsql.OutboxStorageLayout>(layout)),
        [TestCases.RecordedSqlPoolTests.RetentionMode] => TestCases.RecordedSqlPoolTests.MeasureRetention(),
        [RecoveryHost.Mode, var broker, var database, var service, var held] => await RecoveryHost.RunAsync(broker, database, service, held),
        [RecoveryHost.Mode, var broker, var database, var service, var held, RecoveryHost.Faults] => await RecoveryHost.RunAsync(broker, database, service, held, faults: true),
        _ => 2,
    };
}
