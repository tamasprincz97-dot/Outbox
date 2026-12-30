using Npgsql;
using Princz.Outbox.Persistence.Npgsql;

namespace Princz.Outbox.Test.TestUtils;

/// <summary>
/// Measures the bytes one warm delivery through the direct Npgsql inbox repository allocates (begin, commit, dispose), in a
/// child process that <c>InboxProcessingTests</c> starts with fixed JIT settings, so the result does not depend on when
/// tiered compilation promotes the path in the test host.
/// </summary>
internal static class InboxWarmDeliveryProbe
{
    internal const string Mode = "inbox-warm-delivery";
    internal const int WarmUpDeliveries = 200;
    internal const int MeasuredDeliveries = 50;

    /// <summary>Writes one line: the bytes of each measured delivery, comma-separated.</summary>
    internal static async Task<int> RunAsync(string connectionString)
    {
        await using var source = NpgsqlDataSource.Create(connectionString + ";Maximum Pool Size=1");
        var repository = new NpgsqlInboxRepository(source, schema: TestSchema.Current);

        // Each delivery has an id of its own: a repeated id is a dedup hit, which is another path.
        async Task<long> DeliverAsync()
        {
            var messageId = Guid.NewGuid();
            var before = GC.GetTotalAllocatedBytes(precise: true);
            await using (var session = await repository.BeginProcessingAsync(messageId, 11))
                await session!.CommitAsync();
            return GC.GetTotalAllocatedBytes(precise: true) - before;
        }

        // Opens the pooled connection and fills the caches that a first delivery fills.
        for (var i = 0; i < WarmUpDeliveries; i++) await DeliverAsync();
        var measured = new long[MeasuredDeliveries];
        for (var i = 0; i < measured.Length; i++) measured[i] = await DeliverAsync();
        await Console.Out.WriteLineAsync(string.Join(',', measured));
        return 0;
    }
}
