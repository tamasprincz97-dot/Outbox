using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Princz.Outbox.Persistence.EFCore;
using Princz.Outbox.Persistence.Npgsql;
using Princz.Outbox.Test.ExampleServices.FirstMicroservice.Entities;
using Princz.Outbox.Test.TestUtils;
using Princz.Outbox.Test.TestUtils.PostgreSql;
using Xunit;
using WriterEvent = Princz.Outbox.Test.TestCases.NpgsqlOutboxWriterTests.WriterEvent;

namespace Princz.Outbox.Test.TestCases;

// Headers, the correlation id and what a message takes over from a consumed one, through every way to publish, on a real server
// and both layouts: each stores the same text.
public sealed class MessageHeadersPathTests(LayoutDatabases databases) : IClassFixture<LayoutDatabases>
{
    private static readonly Guid Outside = Guid.Parse("5f2f3c1e-8c0a-4f0e-9a53-0d6a3e1f7b11");
    private static readonly Guid Conversation = Guid.Parse("aaaaaaaa-0000-4000-8000-000000000001");
    private static readonly Guid Initiator = Guid.Parse("aaaaaaaa-0000-4000-8000-000000000002");
    private const string Headers = "\"headers\":{\"attempt\":1,\"ratio\":2.0,\"tenant\":\"\u00e9szak\"}}";
    private const string Origin = "\"conversationId\":\"aaaaaaaa-0000-4000-8000-000000000001\",\"initiatorId\":\"aaaaaaaa-0000-4000-8000-000000000002\",";
    private static readonly SystemTextJsonOutboxSerializer Native = SystemTextJsonOutboxSerializer.CreateMassTransit();

    static MessageHeadersPathTests()
    {
        MessageTypeHelper.Add(9961, typeof(StockTaken));
        MessageTypeHelper.Add(9962, typeof(InvoiceIssued));
        MessageTypeHelper.Add(9871, typeof(WriterEvent));
    }

    public static TheoryData<OutboxStorageLayout> Layouts() => [OutboxStorageLayout.SingleTable, OutboxStorageLayout.Split];

    private string Cs(OutboxStorageLayout layout) => databases.Factory(layout).ConnectionString;

    private static Dictionary<string, object> Given(bool reversed = false)
    {
        KeyValuePair<string, object>[] all = [new("tenant", "\u00e9szak"), new("attempt", 1L), new("ratio", 2.0)];
        return new(reversed ? all.Reverse() : all);
    }

    private static OutboxPublishOptions Options(bool reversed) => new() { MessageId = Outside, CorrelationId = Initiator, Headers = Given(reversed) };

    private async Task<(string? Metadata, Guid? CorrelationId)> RowAsync(OutboxStorageLayout layout, Guid id)
    {
        await using var db = databases.Factory(layout).CreateDbContext();
        var row = await db.OutboxMessages.Where(m => m.Id == id).Select(m => new { m.Metadata, m.CorrelationId }).SingleAsync();
        return (row.Metadata, row.CorrelationId);
    }

    private FirstMicroserviceDbContext Context(OutboxStorageLayout layout, IOutboxSerializer serializer) =>
        databases.Factory(layout).CreateDbContext(o => o.AddInterceptors(new OutboxSaveChangesInterceptor(serializer, TimeProvider.System)));

    private static ServiceProvider Standalone(NpgsqlDataSource source, IOutboxSerializer serializer, OutboxStorageLayout layout) =>
        new ServiceCollection().AddSingleton(serializer).AddOutboxStorageLayout(layout).AddTestSchema().AddStandaloneOutbox(source).BuildServiceProvider();

    private async Task<List<Guid>> PublishAsync(OutboxStorageLayout layout, IOutboxSerializer serializer)
    {
        IOutbox outbox = new OutboxService(new NpgsqlOutboxWriter(serializer, TimeProvider.System, null, layout, schema: TestSchema.Current));
        var ids = new List<Guid>();
        await using (var connection = new NpgsqlConnection(Cs(layout)))
        {
            await connection.OpenAsync();
            await using var transaction = await connection.BeginTransactionAsync();
            await using var batch = new NpgsqlBatch(connection, transaction) { BatchCommands = { new NpgsqlBatchCommand("SELECT 1") } };
            ids.Add(await outbox.For(connection, transaction).InsertAsync(new InvoiceIssued("1"), options: Options(false)));
            ids.Add(await outbox.For(batch).ExecuteAndInsertAsync(new StockTaken(Guid.NewGuid(), 1), options: Options(true)));
            await outbox.CommitAsync(connection, transaction);
        }
        await using (var db = Context(layout, serializer))
        {
            ids.Add(outbox.For(db).Stage(new InvoiceIssued("3"), options: Options(false)));
            await db.SaveChangesAsync();
        }
        await using var source = NpgsqlDataSource.Create(Cs(layout));
        await using var services = Standalone(source, serializer, layout);
        var standalone = services.GetRequiredService<IStandaloneOutbox>();
        ids.Add((await standalone.PublishInNewTransactionAsync(new InvoiceIssued("4"), options: Options(true))).EventId);
        return ids;
    }

    [Theory]
    [MemberData(nameof(Layouts))]
    public async Task EveryPublishingCall_StoresTheSameText_WhateverTheOrder(OutboxStorageLayout layout)
    {
        foreach (var id in await PublishAsync(layout, NpgsqlOutboxWriterTests.Serializer))
            Assert.Equal(("""{"v":2,"messageId":"5f2f3c1e-8c0a-4f0e-9a53-0d6a3e1f7b11",""" + Headers, Initiator), await RowAsync(layout, id));
    }

    [Theory]
    [MemberData(nameof(Layouts))]
    public async Task AnEventWithItsOwnId_TakesHeadersAndACorrelationId(OutboxStorageLayout layout)
    {
        IOutbox outbox = new OutboxService(new NpgsqlOutboxWriter(NpgsqlOutboxWriterTests.Serializer, TimeProvider.System, null, layout, schema: TestSchema.Current));
        var own = new WriterEvent(OutboxMessageIds.New(), Guid.NewGuid(), "own");
        await using var connection = new NpgsqlConnection(Cs(layout));
        await connection.OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await outbox.For(connection, transaction).InsertAsync(own, options: new() { CorrelationId = Initiator, Headers = Given() });
        await outbox.CommitAsync(connection, transaction);

        Assert.Equal(("""{"v":2,""" + Headers, Initiator), await RowAsync(layout, own.OutboxMessageId));
    }

    /// <summary>While a consumer handles a message: every call above, and every way that takes no options.</summary>
    [Theory]
    [MemberData(nameof(Layouts))]
    public async Task InsideAConsumer_EveryWayToPublish_StoresTheConversationTheInitiatorAndTheHeaders(OutboxStorageLayout layout)
    {
        OutboxConsumedMessage.SetCurrent(new(new OutboxConsumedMessage.Content(Conversation, Initiator,
            [new("attempt", 1), new("ratio", 2.0), new("tenant", "\u00e9szak"),
            new("MT-Outbox-Seq", 9L), new("traceparent", "x")])));
        foreach (var id in await PublishAsync(layout, Native))
            Assert.Equal("""{"v":2,"messageId":"5f2f3c1e-8c0a-4f0e-9a53-0d6a3e1f7b11",""" + Origin + Headers, (await RowAsync(layout, id)).Metadata);

        var events = Enumerable.Range(0, 7).Select(static i => new WriterEvent(OutboxMessageIds.New(), null, $"{i}")).ToArray();
        await using var connection = new NpgsqlConnection(Cs(layout));
        await connection.OpenAsync();
        var writer = new NpgsqlOutboxWriter(Native, TimeProvider.System, null, layout, schema: TestSchema.Current);
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await writer.InsertAsync(connection, transaction, (IReadOnlyCollection<IOutboxEvent>)[events[0], events[1]]);
            await transaction.CommitAsync();
        }
        var sql = OutboxLayoutSql.For(layout, TestSchema.Current);
        await using (var unit = new NpgsqlArrayOutboxUnitOfWork(connection, await connection.BeginTransactionAsync(), Native, TimeProvider.System, null, null, sql))
        {
            unit.AddOutboxMessage(events[2]);
            await unit.CommitAsync();
        }
        foreach (var (e, copy) in new[] { (events[3], false), (events[4], true) })
        {
            await using var own = new NpgsqlConnection(Cs(layout));
            await own.OpenAsync();
            await using var unit = new NpgsqlOutboxUnitOfWork(own, await own.BeginTransactionAsync(), Native, new DotNext.Buffers.PoolingArrayBufferWriter<byte>(), TimeProvider.System, null) { Sql = sql, UseBinaryCopy = copy };
            unit.AddOutboxMessage(e);
            await unit.CommitAsync();
        }
        await using (var db = Context(layout, Native))
        {
            OutboxSaveChangesInterceptor.AddPendingMessage(db, events[5]);
            await db.SaveChangesAsync();
        }
        var context = databases.Factory(layout).CreateDbContext();
        await using (var unit = new EFCoreOutboxUnitOfWork<FirstMicroserviceDbContext>(context, await context.Database.BeginTransactionAsync(), Native, TimeProvider.System))
        {
            unit.AddOutboxMessage(events[6]);
            await unit.CommitAsync();
        }

        foreach (var e in events) Assert.Equal("""{"v":2,""" + Origin + Headers, (await RowAsync(layout, e.OutboxMessageId)).Metadata);
    }

    /// <summary>What a message takes over can fail to be read. The unit then has no row for it, and goes on with the next one.</summary>
    [Theory]
    [InlineData(OutboxStorageLayout.SingleTable, false)]
    [InlineData(OutboxStorageLayout.SingleTable, true)]
    [InlineData(OutboxStorageLayout.Split, false)]
    [InlineData(OutboxStorageLayout.Split, true)]
    public async Task AMessageThatCannotBeAdded_LeavesNoRowInTheUnit(OutboxStorageLayout layout, bool copy)
    {
        var fails = true;
        OutboxConsumedMessage.SetCurrent(new(new object(), _ => fails ? throw new InvalidOperationException("unreadable") : new(Conversation, null, [])));
        var (refused, stored) = (new WriterEvent(OutboxMessageIds.New(), null, "refused"), new WriterEvent(OutboxMessageIds.New(), null, "stored"));
        await using var own = new NpgsqlConnection(Cs(layout));
        await own.OpenAsync();
        await using var unit = new NpgsqlOutboxUnitOfWork(own, await own.BeginTransactionAsync(), Native, new DotNext.Buffers.PoolingArrayBufferWriter<byte>(),
            TimeProvider.System, null) { Sql = OutboxLayoutSql.For(layout, TestSchema.Current), UseBinaryCopy = copy };

        Assert.Throws<InvalidOperationException>(() => unit.AddOutboxMessage(refused));
        fails = false;
        unit.AddOutboxMessage(stored);
        await unit.CommitAsync();

        await using var db = databases.Factory(layout).CreateDbContext();
        var rows = await db.OutboxMessages.Where(m => m.Id == refused.OutboxMessageId || m.Id == stored.OutboxMessageId || m.Id == Guid.Empty).ToListAsync();
        var row = Assert.Single(rows);
        Assert.Equal(stored.OutboxMessageId, row.Id);
        Assert.Contains("\"stored\"", System.Text.Encoding.UTF8.GetString(row.Content));
    }

    // Present users: a consumer that publishes with any other serializer stores what it stored before.
    [Theory]
    [MemberData(nameof(Layouts))]
    public async Task InsideAConsumer_AnotherSerializer_TakesNothingOver(OutboxStorageLayout layout)
    {
        OutboxConsumedMessage.SetCurrent(new(new OutboxConsumedMessage.Content(Conversation, Initiator, [new("tenant", "north")])));
        await using var db = Context(layout, NpgsqlOutboxWriterTests.Serializer);
        var id = new OutboxService(new NpgsqlOutboxWriter(NpgsqlOutboxWriterTests.Serializer, TimeProvider.System, null, layout, schema: TestSchema.Current)).For(db).Stage(new InvoiceIssued("1"));
        await db.SaveChangesAsync();
        Assert.Equal((null, null), await RowAsync(layout, id));
    }

    [Theory]
    [MemberData(nameof(Layouts))]
    public async Task ARepeatedStandaloneCall_IsTheSameMessage_OnlyWithTheSameHeaders(OutboxStorageLayout layout)
    {
        await using var source = NpgsqlDataSource.Create(Cs(layout));
        await using var services = Standalone(source, NpgsqlOutboxWriterTests.Serializer, layout);
        var outbox = services.GetRequiredService<IStandaloneOutbox>();
        var id = OutboxMessageIds.New();
        Task<OutboxPublishReceipt> Call(Dictionary<string, object>? headers) =>
            outbox.PublishInNewTransactionAsync(new InvoiceIssued("same"), options: new() { EventId = id, Headers = headers });

        Assert.Equal(OutboxStoreResult.Stored, (await Call(Given())).Result);
        Assert.Equal(OutboxStoreResult.AlreadyStored, (await Call(Given(reversed: true))).Result);
        Assert.Contains("the set of headers differs", (await Assert.ThrowsAsync<InvalidOperationException>(() => Call(null))).Message);
        Assert.Contains("the set of headers differs",
            (await Assert.ThrowsAsync<InvalidOperationException>(() => Call(new(Given()) { ["attempt"] = 2L }))).Message);
    }

    /// <summary>A queue is part of the same text: every call above stores it, and a repeated call that names another one is another message.</summary>
    [Theory]
    [MemberData(nameof(Layouts))]
    public async Task EveryPublishingCall_StoresTheQueue(OutboxStorageLayout layout)
    {
        OutboxQueues.Add("paths.pay", "paths.ship");
        const string Expected = """{"v":3,"queue":"paths.pay"}""";
        var options = new OutboxPublishOptions { Queue = "paths.pay" };
        IOutbox outbox = new OutboxService(new NpgsqlOutboxWriter(NpgsqlOutboxWriterTests.Serializer, TimeProvider.System, null, layout, schema: TestSchema.Current));
        var ids = new List<Guid>();
        await using (var connection = new NpgsqlConnection(Cs(layout)))
        {
            await connection.OpenAsync();
            await using var transaction = await connection.BeginTransactionAsync();
            await using var batch = new NpgsqlBatch(connection, transaction) { BatchCommands = { new NpgsqlBatchCommand("SELECT 1") } };
            ids.Add(await outbox.For(connection, transaction).InsertAsync(new InvoiceIssued("1"), options: options));
            ids.Add(await outbox.For(batch).ExecuteAndInsertAsync(new InvoiceIssued("2"), options: options));
            var scheduled = await outbox.For(connection, transaction).ScheduleAsync(new InvoiceIssued("3"), DateTimeOffset.UtcNow.AddHours(1), options);
            await using (var read = new NpgsqlCommand(TestSchema.In("SELECT metadata FROM outbox.scheduled_messages WHERE id = $1"), connection, transaction) { Parameters = { new() { Value = scheduled } } })
                Assert.Equal($$"""{"v":3,"messageId":"{{scheduled}}","queue":"paths.pay"}""", await read.ExecuteScalarAsync());
            await outbox.CommitAsync(connection, transaction);
        }
        await using (var db = Context(layout, NpgsqlOutboxWriterTests.Serializer))
        {
            ids.Add(outbox.For(db).Stage(new InvoiceIssued("4"), options: options));
            await db.SaveChangesAsync();
        }
        await using var source = NpgsqlDataSource.Create(Cs(layout));
        await using var services = Standalone(source, NpgsqlOutboxWriterTests.Serializer, layout);
        var standalone = services.GetRequiredService<IStandaloneOutbox>();
        var id = OutboxMessageIds.New();
        Task<OutboxPublishReceipt> Call(string? queue) => standalone.PublishInNewTransactionAsync(new InvoiceIssued("5"), options: new() { EventId = id, Queue = queue });
        Assert.Equal(OutboxStoreResult.Stored, (await Call("paths.pay")).Result);
        ids.Add(id);

        foreach (var each in ids) Assert.Equal(Expected, (await RowAsync(layout, each)).Metadata);
        Assert.Equal(OutboxStoreResult.AlreadyStored, (await Call("paths.pay")).Result);
        Assert.Contains("the queue differs", (await Assert.ThrowsAsync<InvalidOperationException>(() => Call("paths.ship"))).Message);
        Assert.Contains("the queue differs", (await Assert.ThrowsAsync<InvalidOperationException>(() => Call(null))).Message);
    }

    // The call throws before it has a task, so nobody can forget to await the refusal.
    [Theory]
    [InlineData("paths.unlisted", "SendsTo(\"paths.unlisted\")")]
    [InlineData("amq.direct", "amq.")]
    [InlineData("", "empty")]
    [InlineData("a\tb", "control character")]
    public async Task ARefusedQueue_IsAnErrorOfTheCall_AndTheTransactionStaysUsable(string queue, string reason)
    {
        const OutboxStorageLayout layout = OutboxStorageLayout.SingleTable;
        IOutbox outbox = new OutboxService(new NpgsqlOutboxWriter(NpgsqlOutboxWriterTests.Serializer, TimeProvider.System, null, layout, schema: TestSchema.Current));
        await using var connection = new NpgsqlConnection(Cs(layout));
        await connection.OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await using var db = Context(layout, NpgsqlOutboxWriterTests.Serializer);
        var options = new OutboxPublishOptions { Queue = queue };
        Action[] calls =
        [
            () => _ = outbox.For(connection, transaction).InsertAsync(new InvoiceIssued("1"), options: options),
            () => _ = outbox.For(connection, transaction).ScheduleAsync(new InvoiceIssued("1"), DateTimeOffset.UtcNow.AddHours(1), options),
            () => outbox.For(db).Stage(new InvoiceIssued("1"), options: options),
        ];
        foreach (var call in calls) Assert.Contains(reason, Assert.Throws<ArgumentException>(call).Message, StringComparison.Ordinal);
        Assert.Empty(db.ChangeTracker.Entries<OutboxMessageEntity>());

        var id = await outbox.For(connection, transaction).InsertAsync(new InvoiceIssued("1"));
        await outbox.CommitAsync(connection, transaction);
        Assert.Null((await RowAsync(layout, id)).Metadata);
    }

    [Fact]
    public async Task ARefusedHeaderOrCorrelationId_IsAnErrorOfTheCall_AndTheTransactionStaysUsable()
    {
        const OutboxStorageLayout layout = OutboxStorageLayout.SingleTable;
        IOutbox outbox = new OutboxService(new NpgsqlOutboxWriter(NpgsqlOutboxWriterTests.Serializer, TimeProvider.System, null, layout, schema: TestSchema.Current));
        await using var connection = new NpgsqlConnection(Cs(layout));
        await connection.OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await using var db = Context(layout, NpgsqlOutboxWriterTests.Serializer);
        foreach (var options in new OutboxPublishOptions[]
        {
            new() { CorrelationId = Guid.Empty }, new() { Headers = new Dictionary<string, object> { ["MT-Response-Address"] = "x" } },
            new() { Headers = new Dictionary<string, object> { ["count"] = 1 } },
        })
        {
            Assert.Throws<ArgumentException>(() => { _ = outbox.For(connection, transaction).InsertAsync(new InvoiceIssued("1"), options: options); });
            Assert.Throws<ArgumentException>(() => { outbox.For(db).Stage(new InvoiceIssued("1"), options: options); });
        }
        Assert.Empty(db.ChangeTracker.Entries<OutboxMessageEntity>());
        await outbox.For(connection, transaction).InsertAsync(new InvoiceIssued("1"));
        await outbox.CommitAsync(connection, transaction);
    }

    // The call copies the headers: what the caller changes afterwards is not sent.
    [Fact]
    public async Task HeadersChangedAfterTheCall_AreNotStored()
    {
        const OutboxStorageLayout layout = OutboxStorageLayout.SingleTable;
        await using var db = Context(layout, NpgsqlOutboxWriterTests.Serializer);
        var headers = Given();
        var id = new OutboxService(new NpgsqlOutboxWriter(NpgsqlOutboxWriterTests.Serializer, TimeProvider.System, null, layout, schema: TestSchema.Current)).For(db)
            .Stage(new InvoiceIssued("1"), options: new() { Headers = headers });
        headers["tenant"] = "changed";
        headers.Add("later", true);
        await db.SaveChangesAsync();
        Assert.Equal("""{"v":2,""" + Headers, (await RowAsync(layout, id)).Metadata);
    }
}
