using Microsoft.EntityFrameworkCore;
using Npgsql;
using Princz.Outbox.Persistence.EFCore;
using Princz.Outbox.Persistence.Npgsql;
using Princz.Outbox.Test.TestUtils;
using Princz.Outbox.Test.TestUtils.PostgreSql;
using Princz.Outbox.Transport.RabbitMq;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using Xunit;
using static Princz.Outbox.Test.TestCases.RabbitMqPublisherFastPathTests;

namespace Princz.Outbox.Test.TestCases;

/// <summary>
/// A destination whose messages the broker does not answer, as a quorum queue without a majority does. Past 32 unanswered
/// messages for one queue on one channel, RabbitMQ stops reading the whole connection, so the publisher must stop sending
/// there first. The fake channel holds every confirm back; the test answers the ones it wants.
/// </summary>
public sealed class RabbitMqStalledDestinationTests
{
    internal const int Sick = 1, Well = 2, SickByAnotherKey = 3;

    private static OutboxStoredMessage Message(int type) =>
        new(Guid.NewGuid(), type, new byte[] { 1 }, 0, OutboxContentFormat.Raw, OutboxContentEncoding.None);

    /// <summary>One publisher on one fake channel that holds every confirm back. Disposal first closes the channel, which ends
    /// every send still waiting.</summary>
    internal sealed class Setup(FakeConnection connection, ConfirmingChannel channel, RabbitMqOutboxPublisher publisher) : IAsyncDisposable
    {
        internal ConfirmingChannel Channel => channel;
        internal FakeConnection Connection => connection;
        internal RabbitMqOutboxPublisher Publisher => publisher;

        public async ValueTask DisposeAsync()
        {
            await channel.ShutDownAsync(new ShutdownEventArgs(ShutdownInitiator.Application, 200, "The test is over."));
            await publisher.DisposeAsync();
            connection.Dispose();
        }
    }

    internal static async Task<Setup> CreateAsync()
    {
        var connection = new FakeConnection(capacity: 1_000);
        var publisher = await RabbitMqOutboxPublisher.CreateAsync(connection.Proxy, new RabbitMqOutboxPublisherOptions
        {
            RoutingKey = "well",
            RoutingKeyForType = static type => type switch { Sick => "sick", SickByAnotherKey => "sick-too", _ => "well" },
            ChannelCount = 1,
        });
        var channel = connection.Channels.Single();
        channel.Paused = true;
        return new Setup(connection, channel, publisher);
    }

    /// <summary>Sends <paramref name="count"/> messages and lets each pass its deadline before the broker answers it.</summary>
    internal static async Task TimeOutAsync(RabbitMqOutboxPublisher publisher, int type, int count)
    {
        for (var i = 0; i < count; i++)
        {
            using var deadline = new CancellationTokenSource();
            var publish = publisher.PublishAsync(Message(type), deadline.Token).AsTask();
            await deadline.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => publish);
        }
    }

    private static Task<OutboxPublishResult> Within(ValueTask<OutboxPublishResult> publish) => publish.AsTask().WaitAsync(TimeSpan.FromSeconds(30));

    [Fact]
    public async Task SixteenTimedOutSends_RefuseTheNextToThatDestination_UntilTheBrokerAnswers()
    {
        await using var setup = await CreateAsync();
        var (channel, publisher) = (setup.Channel, setup.Publisher);
        await TimeOutAsync(publisher, Sick, 16);
        Assert.Equal(16, channel.Published);

        var refused = publisher.PublishAsync(Message(Sick));
        Assert.True(refused.IsCompleted, "A send to the destination with 16 unanswered sends past their deadline is refused at once.");
        var result = await refused;
        Assert.Equal(OutboxPublishStatus.Unavailable, result.Status);
        Assert.Contains("'sick'", result.Error);
        Assert.Equal(16, channel.Published);

        // Another destination on the same channel still goes out.
        var healthy = publisher.PublishAsync(Message(Well));
        Assert.Equal(17, channel.Published);
        await channel.AckAsync(17);
        Assert.Equal(OutboxPublishStatus.Published, (await Within(healthy)).Status);

        // A late answer gives the destination back.
        await channel.AckAsync(16, multiple: true);
        var again = publisher.PublishAsync(Message(Sick));
        Assert.Equal(18, channel.Published);
        await channel.AckAsync(18);
        Assert.Equal(OutboxPublishStatus.Published, (await Within(again)).Status);
    }

    [Fact]
    public async Task OneTimedOutSend_CapsTheDestinationAt31Unanswered()
    {
        await using var setup = await CreateAsync();
        var (channel, publisher) = (setup.Channel, setup.Publisher);
        await TimeOutAsync(publisher, Sick, 1);
        var waiting = Enumerable.Range(0, 30).Select(_ => publisher.PublishAsync(Message(Sick)).AsTask()).ToArray();
        Assert.Equal(31, channel.Published);

        var result = await Within(publisher.PublishAsync(Message(Sick)));
        Assert.Equal(OutboxPublishStatus.Unavailable, result.Status);
        Assert.Equal(31, channel.Published);

        await channel.AckAsync(31, multiple: true);
        Assert.All(await Task.WhenAll(waiting).WaitAsync(TimeSpan.FromSeconds(30)), each => Assert.Equal(OutboxPublishStatus.Published, each.Status));
    }

    [Fact]
    public async Task TwoKeysOfOneQueue_ShareTheLimitOf16TimedOutSendsOnTheChannel()
    {
        await using var setup = await CreateAsync();
        var (channel, publisher) = (setup.Channel, setup.Publisher);
        await TimeOutAsync(publisher, Sick, 10);
        await TimeOutAsync(publisher, SickByAnotherKey, 6);
        Assert.Equal(16, channel.Published);

        Assert.Equal(OutboxPublishStatus.Unavailable, (await Within(publisher.PublishAsync(Message(Sick)))).Status);
        Assert.Equal(OutboxPublishStatus.Unavailable, (await Within(publisher.PublishAsync(Message(SickByAnotherKey)))).Status);
        Assert.Equal(16, channel.Published);
    }

    [Fact]
    public async Task ADestinationWithManyInFlightAndNoneTimedOut_IsNeverRefused()
    {
        await using var setup = await CreateAsync();
        var (channel, publisher) = (setup.Channel, setup.Publisher);
        // Beside a destination that is refused.
        await TimeOutAsync(publisher, Sick, 16);
        var healthy = Enumerable.Range(0, 200).Select(_ => publisher.PublishAsync(Message(Well)).AsTask()).ToArray();
        Assert.Equal(216, channel.Published);
        for (ulong tag = 17; tag <= 216; tag++) await channel.AckAsync(tag);
        Assert.All(await Task.WhenAll(healthy).WaitAsync(TimeSpan.FromSeconds(30)), each => Assert.Equal(OutboxPublishStatus.Published, each.Status));
    }

    [Fact]
    public async Task ABatch_RefusesTheStalledDestination_AndSendsTheRest()
    {
        await using var setup = await CreateAsync();
        var (channel, publisher) = (setup.Channel, setup.Publisher);
        await TimeOutAsync(publisher, Sick, 16);
        OutboxStoredMessage[] batch = [Message(Sick), Message(Well), Message(Sick), Message(Well)];
        var results = Enumerable.Repeat(OutboxPublishResult.NotSent, batch.Length).ToArray();

        var publishing = publisher.PublishBatchAsync(batch, results, maxInFlight: 16).AsTask();
        await Polling.WaitUntil(() => channel.Published == 18, "both healthy messages are sent");
        await channel.AckAsync(17);
        await channel.AckAsync(18);
        await publishing.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal([OutboxPublishStatus.Unavailable, OutboxPublishStatus.Published, OutboxPublishStatus.Unavailable, OutboxPublishStatus.Published],
            results.Select(each => each.Status));
        Assert.Equal(18, channel.Published);
    }

    [Fact]
    public async Task ABatch_StopsAtTheStalledDestination_WhenTheConnectionIsDown()
    {
        await using var setup = await CreateAsync();
        var (channel, publisher) = (setup.Channel, setup.Publisher);
        await TimeOutAsync(publisher, Sick, 16);
        var connection = (ConnectionProxy)(object)setup.Connection.Proxy;
        OutboxStoredMessage[] batch = [Message(Sick), Message(Well)];
        var results = Enumerable.Repeat(OutboxPublishResult.NotSent, batch.Length).ToArray();

        connection.Open = false;
        try { await publisher.PublishBatchAsync(batch, results, maxInFlight: 16).AsTask().WaitAsync(TimeSpan.FromSeconds(30)); }
        finally { connection.Open = true; }

        // No message can be sent: the run ends at the outage, and the rest is read again.
        Assert.Equal([OutboxPublishStatus.Outage, OutboxPublishStatus.NotSent], results.Select(each => each.Status));
        Assert.Equal(16, channel.Published);
    }
}

/// <summary>
/// No destination answers, as when two of three nodes are down and no quorum queue has a majority. Every send is refused, so
/// for the dispatcher this is an outage like any other: the retry lane must not spend the attempts of rows that failed before.
/// </summary>
public sealed class RabbitMqStalledDestinationDispatchTests(TestDbInDockerFixture fixture) : TestDbTestBase(fixture)
{
    [Fact]
    public async Task WhenNoDestinationAnswers_TheRetryLaneSpendsNoAttempt()
    {
        await using var setup = await RabbitMqStalledDestinationTests.CreateAsync();
        // 16 sends past their deadline on the one channel, to both destinations: from now on both are refused.
        await RabbitMqStalledDestinationTests.TimeOutAsync(setup.Publisher, RabbitMqStalledDestinationTests.Sick, 8);
        await RabbitMqStalledDestinationTests.TimeOutAsync(setup.Publisher, RabbitMqStalledDestinationTests.Well, 8);

        // 20 rows of both types; the first 10 failed once before and are due.
        await using (var db = TestDbContextFactory.CreateDbContext())
        {
            await db.Database.ExecuteSqlRawAsync(TestLayout.Tables.Truncate);
            var now = DateTimeOffset.UtcNow;
            for (var i = 0; i < 20; i++)
            {
                db.OutboxMessages.Add(new OutboxMessageEntity
                {
                    Id = OutboxMessageIds.New(now.AddSeconds(i)), TypeId = 1 + i % 2,
                    ContentFormat = OutboxContentFormat.Raw, ContentEncoding = OutboxContentEncoding.None, Content = [1]
                });
            }
            await db.SaveChangesAsync();
            var due = await db.OutboxMessages.OrderBy(m => m.Id).Select(m => m.Id).Take(10).ToArrayAsync();
            await db.Database.ExecuteSqlRawAsync(
                $"UPDATE {TestLayout.Tables.State} SET retry_count = 1, next_retry_at = now() - interval '1 minute' WHERE id = ANY({{0}})", due);
        }
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        using var store = new NpgsqlPooledOutboxStore(source) { Schema = TestSchema.Current, Layout = TestLayout.Current, Completion = OutboxCompletion.MarkProcessed };
        var dispatcher = Dispatcher(store, setup.Publisher, TimeSpan.FromSeconds(30), options =>
        {
            options.BatchSize = 10;
            options.RetryIntervals = [.. Enumerable.Repeat(TimeSpan.FromMinutes(1), 4)];
        });

        await dispatcher.DispatchAsync(OutboxReadLane.Fresh);
        await dispatcher.DispatchAsync(OutboxReadLane.Due);

        Assert.Equal(16, setup.Channel.Published);
        await using var check = TestDbContextFactory.CreateDbContext();
        var rows = await check.OutboxMessages.AsNoTracking().OrderBy(m => m.Id).ToListAsync();
        Assert.Equal(Enumerable.Repeat(1, 10).Concat(Enumerable.Repeat(0, 10)), rows.Select(row => row.RetryCount));
        Assert.All(rows, row => Assert.Null(row.ProcessedOnUtc));
        Assert.All(rows, row => Assert.Null(row.FailedPermanentlyOnUtc));
    }
}
