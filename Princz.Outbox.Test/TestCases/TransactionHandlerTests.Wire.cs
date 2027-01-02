using Npgsql;
using Princz.Messaging;
using Princz.Outbox.Test.TestUtils;
using Princz.Outbox.Test.TestUtils.PostgreSql;
using Xunit;

namespace Princz.Outbox.Test.TestCases;

public sealed partial class TransactionHandlerTests
{
    // The claim with BEGIN, the handler's statement, and the end: the events travel with the COMMIT.
    [Theory]
    [InlineData(0, false)]
    [InlineData(1, false)]
    [InlineData(3, false)]
    [InlineData(1, true)]
    public async Task WarmMessage_IsThreeRoundTrips_WithAndWithoutEvents(int events, bool key)
    {
        const int Messages = 20;
        var frames = new PostgresFrames();
        var database = new NpgsqlConnectionStringBuilder(TestDbContextFactory.ConnectionString);
        await using var proxy = PausableTcpProxy.Start(database.Host!, database.Port, frames);
        var settings = MessagingBuilder.WithDefaults(TestDbContextFactory.ConnectionString);
        (settings.Host, settings.Port, settings.SslMode, settings.GssEncryptionMode) = ("127.0.0.1", proxy.Port, SslMode.Disable, GssEncryptionMode.Disable);
        await using var source = NpgsqlDataSource.Create(settings);
        using var processor = Processor(source, async (job, context, ct) =>
        {
            await using var insert = new NpgsqlCommand("INSERT INTO tx_effects VALUES ($1, $2)", context.Connection, context.Transaction)
            {
                Parameters = { new NpgsqlParameter<Guid> { TypedValue = context.MessageId }, new NpgsqlParameter<int> { TypedValue = job.Number } },
            };
            await insert.ExecuteNonQueryAsync(ct);
            for (var i = 0; i < events; i++) context.Publish(new JobDone(context.MessageId));
        }, keys: key ? new() : null);
        for (var i = 0; i < 4; i++) await processor.ProcessAsync(Keyed(Group(1), key ? i : null), default);

        var parsed = frames['P'];
        // A null key must not be another statement.
        for (var i = 0; i < Messages; i++)
        {
            var group = Keyed(Group(1), key && i % 2 == 0 ? i : null);
            var before = frames.Sent;
            await processor.ProcessAsync(group, default);
            // The reset of the pool and BEGIN travel in front of the claim.
            Assert.Equal(new(Syncs: 3, Queries: 2), frames.Sent - before);
            AssertSettled(group, Settlement.Acknowledge);
            Assert.Equal((1, 1, events), await StoredAsync(group[0]));
        }
        Assert.Equal(0, frames['P'] - parsed);
    }

    [Fact]
    public async Task HandlerThatCatchesARefusedEvent_CommitsItsRow_WithoutAnEvent()
    {
        await using var source = Source();
        using var processor = Processor(source, async (job, context, ct) =>
        {
            await SqlAsync(context, $"INSERT INTO tx_effects VALUES ('{context.MessageId}', {job.Number})", ct);
            Assert.ThrowsAny<Exception>(() => context.Publish(new JobDone(context.MessageId), new() { EventId = Guid.Empty }));
        });
        var group = Group(1);
        await processor.ProcessAsync(group, default);
        AssertSettled(group, Settlement.Acknowledge);
        Assert.Equal((1, 1, 0), await StoredAsync(group[0]));
    }

    // The code says "the role lacks a grant", which for the insert of the events is a fault of the deployment. Here the commit failed, and only
    // this message makes it fail.
    [Fact]
    public async Task TriggerThatRefusesTheCommit_CountsItsMessage_WhateverItsCode()
    {
        await ExecuteAsync("""
            CREATE OR REPLACE FUNCTION tx_refuse() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN RAISE insufficient_privilege; END $$;
            CREATE CONSTRAINT TRIGGER tx_refuse AFTER INSERT ON tx_effects DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION tx_refuse();
            """);
        try
        {
            await using var source = Source();
            using var processor = Processor(source, WriteAsync);
            var group = Group(1);
            await processor.ProcessAsync(group, default);
            AssertSettled(group, Settlement.Reject);
            await AssertStoredAsync(group, 0);
        }
        finally
        {
            await ExecuteAsync("DROP TRIGGER tx_refuse ON tx_effects; DROP FUNCTION tx_refuse();");
        }
    }
}
