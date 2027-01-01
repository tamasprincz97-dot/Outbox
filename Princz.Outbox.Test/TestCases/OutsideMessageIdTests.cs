using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using Princz.Outbox.Persistence.EFCore;
using Princz.Outbox.Persistence.Npgsql;
using Princz.Outbox.Test.ExampleServices.FirstMicroservice.Entities;
using Princz.Outbox.Test.TestUtils;
using Princz.Outbox.Test.TestUtils.PostgreSql;
using Xunit;
using WriterEvent = Princz.Outbox.Test.TestCases.NpgsqlOutboxWriterTests.WriterEvent;

namespace Princz.Outbox.Test.TestCases;

// OutboxPublishOptions.MessageId from the publishing call to the row and back, on a real server and both layouts.
public sealed class OutsideMessageIdTests(LayoutDatabases databases) : IClassFixture<LayoutDatabases>
{
    private static readonly Guid Outside = Guid.Parse("5f2f3c1e-8c0a-4f0e-9a53-0d6a3e1f7b11");
    private const string Stored = """{"v":1,"messageId":"5f2f3c1e-8c0a-4f0e-9a53-0d6a3e1f7b11"}""";

    static OutsideMessageIdTests()
    {
        MessageTypeHelper.Add(9961, typeof(StockTaken));
        MessageTypeHelper.Add(9962, typeof(InvoiceIssued));
        MessageTypeHelper.Add(9871, typeof(WriterEvent));
    }

    public static TheoryData<OutboxStorageLayout> Layouts() => [OutboxStorageLayout.SingleTable, OutboxStorageLayout.Split];

    private string Cs(OutboxStorageLayout layout) => databases.Factory(layout).ConnectionString;

    private static IOutbox Outbox(OutboxStorageLayout layout) =>
        new OutboxService(new NpgsqlOutboxWriter(NpgsqlOutboxWriterTests.Serializer, TimeProvider.System, null, layout, schema: TestSchema.Current));

    private async Task<string?> MetadataAsync(OutboxStorageLayout layout, Guid id)
    {
        await using var db = databases.Factory(layout).CreateDbContext();
        return await db.OutboxMessages.Where(m => m.Id == id).Select(m => m.Metadata).SingleAsync();
    }

    private FirstMicroserviceDbContext Context(OutboxStorageLayout layout) =>
        databases.Factory(layout).CreateDbContext(o => o.AddInterceptors(new OutboxSaveChangesInterceptor(NpgsqlOutboxWriterTests.Serializer, TimeProvider.System)));

    // ------------------------------------------------------------------ every write path stores the same bytes

    /// <summary>Each path of the library that writes a row, by the statement it uses.</summary>
    private async Task WriteAsync(string path, OutboxStorageLayout layout, Guid[] ids)
    {
        var sql = OutboxLayoutSql.For(layout, TestSchema.Current);
        ReadOnlyMemory<byte> content = "{}{}{}"u8.ToArray();
        // The middle row has no outside id. A format of its own on the last row makes the unnest take a format per row.
        var rows = ids.Select((id, i) => new OutboxContentMetadata(id, 9962, i * 2, 2, OutboxContentEncoding.None,
            path.Contains("formats", StringComparison.Ordinal) && i == 2 ? OutboxContentFormat.Raw : OutboxContentFormat.Json)
        {
            Metadata = i == 1 ? null : OutboxMetadata.Format(Outside),
        }).ToArray();
        await using var connection = new NpgsqlConnection(Cs(layout));
        await connection.OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        var committed = false;
        switch (path)
        {
            case "insert":
            case "insert and commit":
                using (var buffer = new NpgsqlBatchWriteBuffer(sql))
                    await buffer.Bind(connection, transaction, rows, content, end: committed = path == "insert and commit").ExecuteNonQueryAsync();
                break;
            case "copy":
                await NpgsqlOutboxUnitOfWork.WriteCopyAsync(connection, sql, rows, content, default);
                break;
            default:
                using (var buffer = new NpgsqlArrayWriteBuffer(sql))
                {
                    foreach (var row in rows)
                        buffer.Add(row.MessageId, row.TypeId, row.Offset, row.Size, row.Encoding, row.Format, row.TraceParent, row.CorrelationId, row.Metadata);
                    if (path.EndsWith("batch", StringComparison.Ordinal))
                    {
                        await using var batch = new NpgsqlBatch(connection, transaction) { BatchCommands = { buffer.BindBatchCommand(content) } };
                        await batch.ExecuteNonQueryAsync();
                    }
                    else
                    {
                        committed = path.EndsWith("and commit", StringComparison.Ordinal);
                        await buffer.Bind(connection, transaction, content, end: committed).ExecuteNonQueryAsync();
                    }
                }
                break;
        }
        if (!committed) await transaction.CommitAsync();
    }

    public static TheoryData<string, OutboxStorageLayout> Paths()
    {
        var data = new TheoryData<string, OutboxStorageLayout>();
        foreach (var path in new[]
        {
            "insert", "insert and commit", "copy", "unnest", "unnest and commit", "unnest in a batch", "unnest formats",
            "unnest formats and commit", "unnest formats in a batch",
        })
        {
            data.Add(path, OutboxStorageLayout.SingleTable);
            data.Add(path, OutboxStorageLayout.Split);
        }
        return data;
    }

    [Theory]
    [MemberData(nameof(Paths))]
    public async Task EveryStatement_StoresTheSameText_AndNullWithoutAnOutsideId(string path, OutboxStorageLayout layout)
    {
        Guid[] ids = [OutboxMessageIds.New(), OutboxMessageIds.New(), OutboxMessageIds.New()];

        await WriteAsync(path, layout, ids);

        Assert.Equal([Stored, null, Stored], [await MetadataAsync(layout, ids[0]), await MetadataAsync(layout, ids[1]), await MetadataAsync(layout, ids[2])]);
    }

    [Theory]
    [MemberData(nameof(Layouts))]
    public async Task EveryPublishingCall_StoresTheOutsideId_AndReturnsTheEventId(OutboxStorageLayout layout)
    {
        var outbox = Outbox(layout);
        var ids = new List<Guid>();
        var chosen = OutboxMessageIds.New();
        await using (var connection = new NpgsqlConnection(Cs(layout)))
        {
            await connection.OpenAsync();
            await using var transaction = await connection.BeginTransactionAsync();
            await using var batch = new NpgsqlBatch(connection, transaction) { BatchCommands = { new NpgsqlBatchCommand("SELECT 1") } };
            ids.Add(await outbox.For(connection, transaction).InsertAsync(new InvoiceIssued("1"), options: new() { MessageId = Outside }));
            ids.Add(await outbox.For(connection, transaction).InsertAsync(new InvoiceIssued("2"), new OutboxPublishOptions { MessageId = Outside, EventId = chosen }));
            ids.Add(await outbox.For(batch).ExecuteAndInsertAsync(new StockTaken(Guid.NewGuid(), 1), options: new() { MessageId = Outside }));
            await outbox.CommitAsync(connection, transaction);
        }
        await using (var db = Context(layout))
        {
            ids.Add(outbox.For(db).Stage(new InvoiceIssued("3"), options: new() { MessageId = Outside }));
            await db.SaveChangesAsync();
        }

        Assert.Equal(chosen, ids[1]);
        Assert.Equal(4, ids.Distinct().Count());
        Assert.DoesNotContain(Outside, ids);
        foreach (var id in ids) Assert.Equal(Stored, await MetadataAsync(layout, id));
    }

    [Theory]
    [MemberData(nameof(Layouts))]
    public async Task OptionsWithoutAnOutsideId_StoreNoMetadata(OutboxStorageLayout layout)
    {
        var outbox = Outbox(layout);
        var own = new WriterEvent(OutboxMessageIds.New(), null, "own id");
        await using var connection = new NpgsqlConnection(Cs(layout));
        await connection.OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        var handle = outbox.For(connection, transaction);
        var plain = await handle.InsertAsync(new InvoiceIssued("1"), new OutboxPublishOptions());
        Assert.Equal(own.OutboxMessageId, await handle.InsertAsync(own, new OutboxPublishOptions { EventId = own.OutboxMessageId }));
        await outbox.CommitAsync(connection, transaction);

        Assert.Null(await MetadataAsync(layout, plain));
        Assert.Null(await MetadataAsync(layout, own.OutboxMessageId));
    }

    // Thrown by the call itself, before there is a task, and the transaction stays usable.
    [Fact]
    public async Task Mistakes_AreRefusedAtTheCall()
    {
        const OutboxStorageLayout layout = OutboxStorageLayout.SingleTable;
        var outbox = Outbox(layout);
        await using var connection = new NpgsqlConnection(Cs(layout));
        await connection.OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await using var batch = new NpgsqlBatch(connection, transaction);
        await using var db = Context(layout);
        var own = new WriterEvent(OutboxMessageIds.New(), null, "own id");
        var message = new InvoiceIssued("1");

        void Refused<T>(object value, OutboxPublishOptions? options) where T : Exception
        {
            Assert.Throws<T>(() => { _ = outbox.For(connection, transaction).InsertAsync(value, options!); });
            Assert.Throws<T>(() => { _ = outbox.For(batch).ExecuteAndInsertAsync(value, options!); });
            Assert.Throws<T>(() => { outbox.For(db).Stage(value, options!); });
        }

        Refused<ArgumentNullException>(message, null);
        Refused<ArgumentException>(message, new() { MessageId = Guid.Empty });
        Refused<ArgumentException>(message, new() { EventId = Guid.Empty });
        // An event has one id everywhere, so a second one is refused, even the same.
        Refused<ArgumentException>(own, new() { MessageId = Outside });
        Refused<ArgumentException>(own, new() { MessageId = own.OutboxMessageId });
        Refused<ArgumentException>(own, new() { EventId = OutboxMessageIds.New() });
        Assert.Empty(db.ChangeTracker.Entries<OutboxMessageEntity>());

        await outbox.For(connection, transaction).InsertAsync(message);
        await outbox.CommitAsync(connection, transaction);
    }

    // ------------------------------------------------------------------ read and dispatched

    private sealed class Seen : IOutboxPublisher
    {
        internal readonly List<(Guid Id, Guid WireId)> Messages = [];
        public ValueTask<OutboxPublishResult> PublishAsync(OutboxStoredMessage message, CancellationToken ct = default)
        {
            Messages.Add((message.Id, message.WireId));
            return new(OutboxPublishResult.Published);
        }
    }

    private async Task ExecuteAsync(OutboxStorageLayout layout, string sql, params object[] values)
    {
        await using var connection = new NpgsqlConnection(Cs(layout));
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var value in values) command.Parameters.AddWithValue(value);
        await command.ExecuteNonQueryAsync();
    }

    /// <summary>
    /// One batch with every kind of metadata: the publisher sees the outside id, a row from a newer version waits in both lanes
    /// without a retry, and a row with an invalid text is a dead letter at once, after its first look.
    /// </summary>
    [Theory]
    [MemberData(nameof(Layouts))]
    public async Task ABatchWithEveryKindOfMetadata_PublishesTheReadable_KeepsTheNewer_AndDeadLettersTheInvalid(OutboxStorageLayout layout)
    {
        var tables = OutboxTestTables.For(layout);
        await ExecuteAsync(layout, tables.Truncate);
        var ids = Enumerable.Range(0, 6).Select(i => OutboxMessageIds.New(DateTimeOffset.UtcNow.AddMinutes(-1).AddMilliseconds(i))).ToArray();
        await using (var db = databases.Factory(layout).CreateDbContext())
        {
            string?[] metadata = [null, Stored, """{"v":4,"messageId":7}""", "{", """{"v":1,"later":true}""", """{"v":1,"messageId":"x"}"""];
            for (var i = 0; i < ids.Length; i++)
            {
                db.OutboxMessages.Add(new OutboxMessageEntity
                {
                    Id = ids[i], TypeId = TestDataFactory.ProductAddedEventTypeId, ContentFormat = OutboxContentFormat.Raw,
                    ContentEncoding = OutboxContentEncoding.None, Content = [1], Metadata = metadata[i],
                });
            }
            await db.SaveChangesAsync();
        }
        await using var source = NpgsqlDataSource.Create(Cs(layout));
        using var store = new NpgsqlPooledOutboxStore(source) { Schema = TestSchema.Current, Layout = layout };
        var publisher = new Seen();
        var dispatcher = new OutboxDispatcher(store, publisher, Options.Create(new OutboxOptions { RetryIntervals = [TimeSpan.FromMinutes(1)] }),
            NullLogger<OutboxDispatcher>.Instance);

        await dispatcher.DispatchAsync();
        await dispatcher.DispatchAsync();

        Assert.Equal([(ids[0], ids[0]), (ids[1], Outside), (ids[4], ids[4])], publisher.Messages.Order());
        var dead = await store.GetDeadLettersAsync(10);
        Assert.Equal([ids[3], ids[5]], dead.Select(d => d.Id).Order());
        Assert.All(dead, d => Assert.Contains("metadata", d.Error, StringComparison.Ordinal));
        await using var check = databases.Factory(layout).CreateDbContext();
        var newer = await check.OutboxMessages.AsNoTracking().SingleAsync(m => m.Id == ids[2]);
        Assert.Equal((0, null, null), (newer.RetryCount, newer.ProcessedOnUtc, newer.FailedPermanentlyOnUtc));
        Assert.Equal("""{"v":4,"messageId":7}""", newer.Metadata);
    }

    // The due lane reads the same column, and a replayed row still has its outside id.
    [Theory]
    [MemberData(nameof(Layouts))]
    public async Task ARetriedRow_KeepsItsOutsideId_InTheDueLane(OutboxStorageLayout layout)
    {
        var tables = OutboxTestTables.For(layout);
        await ExecuteAsync(layout, tables.Truncate);
        var id = OutboxMessageIds.New(DateTimeOffset.UtcNow.AddMinutes(-1));
        await WriteAsync("insert", layout, [id, OutboxMessageIds.New(), OutboxMessageIds.New()]);
        await ExecuteAsync(layout, $"UPDATE {tables.State} SET retry_count = 1, next_retry_at = now() - interval '1 second' WHERE id = $1", id);
        await using var source = NpgsqlDataSource.Create(Cs(layout));
        using var store = new NpgsqlPooledOutboxStore(source) { Schema = TestSchema.Current, Layout = layout };

        await using var batch = await store.ReadBatchAsync(10, OutboxReadLane.Due);

        var row = Assert.Single(batch.Messages);
        Assert.Equal((id, Outside, Stored), (row.Id, row.WireId, Encoding.UTF8.GetString(row.Metadata.Span)));
    }
}
