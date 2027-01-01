using Npgsql;
using Princz.Messaging;
using Princz.Outbox.Test.TestUtils;
using Princz.Outbox.Test.TestUtils.PostgreSql;
using Xunit;

namespace Princz.Outbox.Test.TestCases;

// How many round trips a group costs that is not all new and healthy. WarmGroup_IsOneRoundTrip counts the other groups.
public sealed partial class GroupProcessorTests
{
    // Each round trip takes a connection from the pool, so each has one reset, and that is the only Query.
    [Theory]
    // Scheduling and cancelling are statements of the same batch.
    [InlineData("new, and schedules", 1)]
    // The batch fails on a marker, and the read of the markers finds all four. Nothing is left to send.
    [InlineData("all done before", 2)]
    // As above, and then the batch of the two that are new.
    [InlineData("two done before", 3)]
    // The batch fails on the statement, the batch of the other three commits, and a read looks for a marker of the failed message.
    [InlineData("one statement fails", 3)]
    // Its handler throws before anything is sent: the batch of the other three, and the read.
    [InlineData("one handler throws", 2)]
    public async Task WarmGroup_WithADuplicateOrAFailure_IsAFixedNumberOfRoundTrips(string group, int expected)
    {
        var frames = new PostgresFrames();
        var database = new NpgsqlConnectionStringBuilder(TestDbContextFactory.ConnectionString);
        await using var proxy = PausableTcpProxy.Start(database.Host!, database.Port, frames);
        await using var source = DefaultSource(port: proxy.Port);
        using var processor = Processor(source, (work, context) =>
        {
            if (work.Number < 0 && group == "one handler throws") throw new InvalidOperationException("Not this one.");
            // The table refuses a negative number.
            Record(work, context);
            if (group == "new, and schedules")
                context.CancelScheduled(context.Schedule(new WorkDone(context.MessageId, work.Number), DateTimeOffset.MaxValue));
        });
        var fails = group.StartsWith("one ", StringComparison.Ordinal);
        for (var i = 0; i < 24; i++)
        {
            var deliveries = Group(4, fails ? -1 : 0);
            if (group.Contains("done before", StringComparison.Ordinal)) await processor.ProcessAsync(group == "all done before" ? deliveries : deliveries[..2], default);
            var before = frames.Sent;
            await processor.ProcessAsync(deliveries, default);
            var sent = frames.Sent - before;

            AssertSettled(deliveries, fails ? Settlement.Reject : Settlement.Acknowledge, Settlement.Acknowledge, Settlement.Acknowledge, Settlement.Acknowledge);
            Assert.Equal(group switch { "all done before" => 4, "two done before" => 2, _ => 0 }, deliveries.Count(delivery => delivery.Duplicate));
            // The first four warm up.
            if (i >= 4) Assert.Equal(new(Syncs: expected, Queries: expected), sent);
        }
    }
}
