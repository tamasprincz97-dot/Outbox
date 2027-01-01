using System.Data.Common;
using System.Diagnostics;
using System.Transactions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Princz.Outbox.Compression.Zstd;
using Princz.Outbox.Persistence.EFCore;
using Princz.Outbox.Persistence.Npgsql;
using Princz.Outbox.Serialization;
using Princz.Outbox.Serialization.MessagePack;
using Princz.Outbox.Test.ExampleServices.FirstMicroservice.Entities;
using Princz.Outbox.Test.TestUtils;
using Princz.Outbox.Test.TestUtils.PostgreSql;
using Xunit;
using CountingNotifier = Princz.Outbox.Test.TestCases.NpgsqlOutboxWriterTests.CountingNotifier;
using WriterEvent = Princz.Outbox.Test.TestCases.NpgsqlOutboxWriterTests.WriterEvent;

namespace Princz.Outbox.Test.TestCases;

/// <summary>The message of the guide's sample "One message without business data".</summary>
public sealed record RefreshSearchIndex(Guid ShopId);

// IStandaloneOutbox with both registrations, on a real server and both layouts: what each outcome says, and that no answer is
// given without proof (Q7, Q10).
public sealed class StandaloneOutboxTests(LayoutDatabases databases) : IClassFixture<LayoutDatabases>
{
    public enum Via { DataSource, Context }

    static StandaloneOutboxTests()
    {
        MessageTypeHelper.Add(9871, typeof(WriterEvent));
        MessageTypeHelper.Add(9961, typeof(StockTaken));
        MessageTypeHelper.Add(9962, typeof(InvoiceIssued));
        MessageTypeHelper.Add(9963, typeof(RefreshSearchIndex));
    }

    public static TheoryData<OutboxStorageLayout> Layouts() => [OutboxStorageLayout.SingleTable, OutboxStorageLayout.Split];

    public static TheoryData<OutboxStorageLayout, Via> Cases() => new()
    {
        { OutboxStorageLayout.SingleTable, Via.DataSource }, { OutboxStorageLayout.SingleTable, Via.Context },
        { OutboxStorageLayout.Split, Via.DataSource }, { OutboxStorageLayout.Split, Via.Context },
    };

    /// <summary>One registration in a container of its own.</summary>
    private sealed class Host(ServiceProvider provider, CountingNotifier notifier) : IAsyncDisposable
    {
        public IStandaloneOutbox Outbox { get; } = provider.GetRequiredService<IStandaloneOutbox>();
        public IServiceProvider Services => provider;
        public int Woken => notifier.Calls;
        public ValueTask DisposeAsync() => provider.DisposeAsync();
    }

    private string Cs(OutboxStorageLayout layout) => databases.Factory(layout).ConnectionString;

    private static Host Start(OutboxStorageLayout layout, Via via, string connectionString, IOutboxSerializer? serializer = null)
    {
        var services = new ServiceCollection();
        if (via == Via.DataSource)
        {
            var source = NpgsqlDataSource.Create(connectionString);
            // The registration takes the instance; the factory lets the container dispose it.
            services.AddSingleton(_ => source).AddOutboxStorageLayout(layout).AddTestSchema().AddStandaloneOutbox(source);
        }
        else if (layout == OutboxStorageLayout.Split)
            services.AddDbContext<SplitTestDbContext>(o => o.UseNpgsql(connectionString)).AddStandaloneOutbox<SplitTestDbContext>();
        else
            services.AddDbContext<TestDbContext>(o => o.UseNpgsql(connectionString)).AddStandaloneOutbox<TestDbContext>();
        return Start(services, serializer);
    }

    private static Host Start(IServiceCollection services, IOutboxSerializer? serializer = null)
    {
        var notifier = new CountingNotifier();
        services.AddSingleton(serializer ?? NpgsqlOutboxWriterTests.Serializer).AddSingleton<IOutboxNotifier>(notifier);
        return new(services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true }), notifier);
    }

    private async Task<long> CountAsync(OutboxStorageLayout layout, params Guid[] ids)
    {
        await using var db = databases.Factory(layout).CreateDbContext();
        return await db.OutboxMessages.LongCountAsync(m => ids.Contains(m.Id));
    }

    // One statement, as the dispatcher and the cleanup delete.
    private static string DeleteSql(OutboxStorageLayout layout) => layout == OutboxStorageLayout.Split
        ? TestSchema.In("WITH s AS (DELETE FROM outbox.outbox_message_state WHERE id = $1 RETURNING id) DELETE FROM outbox.outbox_message_records r USING s WHERE r.id = s.id")
        : TestSchema.In("DELETE FROM outbox.outbox_messages WHERE id = $1");

    private static async Task<int> DeleteAsync(NpgsqlDataSource source, OutboxStorageLayout layout, Guid id)
    {
        await using var delete = source.CreateCommand(DeleteSql(layout));
        delete.Parameters.AddWithValue(id);
        return await delete.ExecuteNonQueryAsync();
    }

    private static async Task<T> ScalarAsync<T>(NpgsqlDataSource source, string sql, params object[] values)
    {
        await using var command = source.CreateCommand(sql);
        foreach (var value in values) command.Parameters.AddWithValue(value);
        return (T)(await command.ExecuteScalarAsync())!;
    }

    private static async Task WaitAsync(NpgsqlDataSource source, string condition, params object[] values)
    {
        for (var attempt = 0; attempt < 1000; attempt++)
        {
            if (await ScalarAsync<long>(source, "SELECT count(*) FROM pg_stat_activity WHERE " + condition, values) > 0) return;
            await Task.Delay(10);
        }
        throw new TimeoutException("No session reached: " + condition);
    }

    private PausableTcpProxy Proxy(OutboxStorageLayout layout)
    {
        var server = new NpgsqlConnectionStringBuilder(Cs(layout));
        return PausableTcpProxy.Start(server.Host!, server.Port);
    }

    private string Through(OutboxStorageLayout layout, PausableTcpProxy proxy, out string name, int commandTimeout = 30) =>
        PoolSessions.Named(new NpgsqlConnectionStringBuilder(Cs(layout))
        {
            Host = "127.0.0.1", Port = proxy.Port, CommandTimeout = commandTimeout,
        }.ConnectionString, out name, maxPoolSize: 1);

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task Publish_Stores_ThenTheSameIdAndMessage_IsAlreadyStored_AndBothWake(OutboxStorageLayout layout, Via via)
    {
        await using var host = Start(layout, via, Cs(layout));
        var message = new RefreshSearchIndex(Guid.CreateVersion7());

        var fresh = await host.Outbox.PublishInNewTransactionAsync(message);
        var other = await host.Outbox.PublishInNewTransactionAsync(message);
        Assert.Equal(2, host.Woken);
        // The trace is not part of the message: a repeated call can run in another one.
        using var activity = new Activity("repeat").Start();
        var repeated = await host.Outbox.PublishInNewTransactionAsync(message, fresh.EventId);

        Assert.Equal(OutboxStoreResult.Stored, fresh.Result);
        Assert.Equal(OutboxStoreResult.Stored, other.Result);
        Assert.NotEqual(fresh.EventId, other.EventId);
        Assert.Equal(new(fresh.EventId, OutboxStoreResult.AlreadyStored), repeated);
        Assert.Equal((2L, 3), (await CountAsync(layout, fresh.EventId, other.EventId), host.Woken));
        await using var db = databases.Factory(layout).CreateDbContext();
        var row = await db.OutboxMessages.AsNoTracking().SingleAsync(m => m.Id == fresh.EventId);
        Assert.Equal(message, NpgsqlOutboxWriterTests.Serializer.Deserialize(row.Content, typeof(RefreshSearchIndex), row.ContentFormat, row.ContentEncoding));
    }

    // Consumers recognise a repeat by the message id, so a repeated call with another one is another message.
    [Theory]
    [MemberData(nameof(Cases))]
    public async Task AnOutsideMessageId_IsStored_AndIsPartOfTheComparison(OutboxStorageLayout layout, Via via)
    {
        await using var host = Start(layout, via, Cs(layout));
        var message = new InvoiceIssued("outside");
        Guid eventId = OutboxMessageIds.New(), messageId = Guid.NewGuid(), plainId = OutboxMessageIds.New();
        Task<OutboxPublishReceipt> Call(Guid id, Guid? outside) =>
            host.Outbox.PublishInNewTransactionAsync(message, options: new() { EventId = id, MessageId = outside });

        Assert.Equal(new(eventId, OutboxStoreResult.Stored), await Call(eventId, messageId));
        Assert.Equal(new(eventId, OutboxStoreResult.AlreadyStored), await Call(eventId, messageId));
        Assert.Equal(new(plainId, OutboxStoreResult.Stored), await Call(plainId, null));
        Assert.Equal(new(plainId, OutboxStoreResult.AlreadyStored), await host.Outbox.PublishInNewTransactionAsync(message, plainId));
        var errors = new[]
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => Call(eventId, Guid.NewGuid())),
            await Assert.ThrowsAsync<InvalidOperationException>(() => host.Outbox.PublishInNewTransactionAsync(message, eventId)),
            await Assert.ThrowsAsync<InvalidOperationException>(() => Call(plainId, messageId)),
        };

        Assert.All(errors, static ex => Assert.Contains("the message id differs", ex.Message));
        Assert.Equal(2, await CountAsync(layout, eventId, plainId));
        await using var db = databases.Factory(layout).CreateDbContext();
        Assert.Contains(messageId.ToString(), (await db.OutboxMessages.AsNoTracking().SingleAsync(m => m.Id == eventId)).Metadata);
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task AStoredId_WithAnotherMessage_IsAnError_ThatNamesTheDifference(OutboxStorageLayout layout, Via via)
    {
        await using var host = Start(layout, via, Cs(layout));
        await using var messagePack = Start(layout, via, Cs(layout), MessagePackOutboxSerializer.CreateRabbitMqDefault());
        var id = (await host.Outbox.PublishInNewTransactionAsync(new InvoiceIssued("A-1"))).EventId;

        var content = await Assert.ThrowsAsync<InvalidOperationException>(() => host.Outbox.PublishInNewTransactionAsync(new InvoiceIssued("A-2"), id));
        var type = await Assert.ThrowsAsync<InvalidOperationException>(() => host.Outbox.PublishInNewTransactionAsync(new StockTaken(Guid.Empty, 1), id));
        var format = await Assert.ThrowsAsync<InvalidOperationException>(() => messagePack.Outbox.PublishInNewTransactionAsync(new InvoiceIssued("A-1"), id));

        Assert.Contains("the content differs", content.Message);
        Assert.Contains("the type differs", type.Message);
        Assert.Contains("the format differs", format.Message);
        Assert.All([content, type, format], ex =>
        {
            Assert.Contains(id.ToString(), ex.Message);
            // "Use a new id" alone would make a caller send the event twice.
            Assert.Contains("the same message serialized to other bytes", ex.Message);
            Assert.Contains("a new id stores a second message", ex.Message);
        });
        Assert.Equal((1, 0), (host.Woken, messagePack.Woken));
        // Nothing was changed: the first message is still the one that compares equal.
        Assert.Equal(OutboxStoreResult.AlreadyStored, (await host.Outbox.PublishInNewTransactionAsync(new InvoiceIssued("A-1"), id)).Result);
    }

    // The bytes differ, the message does not: a deployment that switches compression on must not turn a repeat into an error.
    [Theory]
    [MemberData(nameof(Layouts))]
    public async Task AnotherCompression_OfTheSameMessage_IsAlreadyStored(OutboxStorageLayout layout)
    {
        IOutboxSerializer Zstd(byte[] dictionary, params byte[][] previous) =>
            new ZstdDictionaryOutboxSerializer(MessagePackOutboxSerializer.CreateRabbitMqDefault(), dictionary, previous);
        var (first, second) = (PayloadFormats.StandardDictionary.Value, PayloadFormats.OtherDictionary.Value);
        await using var plain = Start(layout, Via.DataSource, Cs(layout), MessagePackOutboxSerializer.CreateRabbitMqDefault());
        await using var lz4 = Start(layout, Via.DataSource, Cs(layout), new OutboxSerializers(MessagePackOutboxSerializer.CreateRabbitMqDefault(useLz4: true), static _ => { }));
        await using var zstd = Start(layout, Via.DataSource, Cs(layout), Zstd(first));
        await using var newDictionary = Start(layout, Via.DataSource, Cs(layout), Zstd(second, first));
        var message = new InvoiceIssued(string.Concat(Enumerable.Repeat("a long invoice number ", 200)));
        var changed = new InvoiceIssued(message.Number + "!");

        foreach (var (before, after) in new[] { (plain, lz4), (lz4, plain), (lz4, zstd), (zstd, newDictionary) })
        {
            var id = (await before.Outbox.PublishInNewTransactionAsync(message)).EventId;

            Assert.Equal(OutboxStoreResult.AlreadyStored, (await after.Outbox.PublishInNewTransactionAsync(message, id)).Result);
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => after.Outbox.PublishInNewTransactionAsync(changed, id));
            Assert.Contains("the content differs", ex.Message);
        }

        // The encodings really differed.
        await using var db = databases.Factory(layout).CreateDbContext();
        Assert.Equal(3, await db.OutboxMessages.Where(m => m.TypeId == 9962).Select(m => m.ContentEncoding).Distinct().CountAsync());
    }

    [Theory]
    [MemberData(nameof(Layouts))]
    public async Task AStoredMessage_ThatCannotBeDecompressed_IsAnError_NotAlreadyStored(OutboxStorageLayout layout)
    {
        var inner = MessagePackOutboxSerializer.CreateRabbitMqDefault();
        await using var zstd = Start(layout, Via.DataSource, Cs(layout), new ZstdDictionaryOutboxSerializer(inner, PayloadFormats.StandardDictionary.Value));
        await using var plain = Start(layout, Via.DataSource, Cs(layout), inner);
        await using var selector = Start(layout, Via.DataSource, Cs(layout),
            new OutboxSerializers(new ZstdDictionaryOutboxSerializer(inner, PayloadFormats.OtherDictionary.Value), static _ => { }));
        var message = new InvoiceIssued(string.Concat(Enumerable.Repeat("a long invoice number ", 200)));
        var id = (await zstd.Outbox.PublishInNewTransactionAsync(message)).EventId;

        foreach (var host in new[] { plain, selector })
        {
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => host.Outbox.PublishInNewTransactionAsync(message, id));
            Assert.Contains("cannot be compared", ex.Message);
            Assert.Equal(0, host.Woken);
        }
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task AMessageWithItsOwnId_KeepsIt(OutboxStorageLayout layout, Via via)
    {
        await using var host = Start(layout, via, Cs(layout));
        var message = new WriterEvent(OutboxMessageIds.New(), Guid.CreateVersion7(), "own id");

        Assert.Equal(new(message.OutboxMessageId, OutboxStoreResult.Stored), await host.Outbox.PublishInNewTransactionAsync(message));
        Assert.Equal(new(message.OutboxMessageId, OutboxStoreResult.AlreadyStored), await host.Outbox.PublishInNewTransactionAsync(message));
        Assert.Equal(OutboxStoreResult.AlreadyStored, (await host.Outbox.PublishInNewTransactionAsync(message, message.OutboxMessageId)).Result);
        _ = Assert.Throws<ArgumentException>(() => { _ = host.Outbox.PublishInNewTransactionAsync(message, OutboxMessageIds.New()); });
    }

    // The lambdas do not await: each mistake is thrown by the call itself, before there is a task and before a connection.
    [Theory]
    [InlineData(Via.DataSource)]
    [InlineData(Via.Context)]
    public async Task Mistakes_AreThrownBeforeThereIsATask(Via via)
    {
        await using var host = Start(OutboxStorageLayout.SingleTable, via, "Host=127.0.0.1;Port=1;Timeout=2");
        var message = new RefreshSearchIndex(Guid.Empty);

        _ = Assert.Throws<ArgumentNullException>(() => { _ = host.Outbox.PublishInNewTransactionAsync<RefreshSearchIndex>(null!); });
        _ = Assert.ThrowsAny<ArgumentException>(() => { _ = host.Outbox.PublishInNewTransactionAsync(message, Guid.Empty); });
        _ = Assert.ThrowsAny<ArgumentException>(() => { _ = host.Outbox.PublishInNewTransactionAsync(message, OutboxMessageIds.New(DateTimeOffset.UtcNow.AddDays(400))); });
        _ = Assert.Throws<ArgumentNullException>(() => { _ = host.Outbox.PublishInNewTransactionAsync(message, options: null!); });
        _ = Assert.ThrowsAny<ArgumentException>(() => { _ = host.Outbox.PublishInNewTransactionAsync(message, options: new() { MessageId = Guid.Empty }); });
        _ = Assert.Throws<InvalidOperationException>(() => { _ = host.Outbox.PublishInNewTransactionAsync("not registered"); });
        var list = Assert.Throws<InvalidOperationException>(() => { _ = host.Outbox.PublishInNewTransactionAsync(new[] { message }); });
        Assert.Contains("InsertManyAsync", list.Message);
        using (new TransactionScope(TransactionScopeAsyncFlowOption.Enabled))
        {
            var scope = Assert.Throws<InvalidOperationException>(() => { _ = host.Outbox.PublishInNewTransactionAsync(message); });
            Assert.Contains("TransactionScope", scope.Message);
        }

        var canceled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => host.Outbox.PublishInNewTransactionAsync(message, new CancellationToken(true)));
        Assert.True(canceled.CancellationToken.IsCancellationRequested);
        Assert.Equal(0, host.Woken);
    }

    // Both must throw the same types, so that one retry loop works with both: EF Core alone would wrap this error.
    [Theory]
    [InlineData(Via.DataSource, false)]
    [InlineData(Via.Context, false)]
    [InlineData(Via.Context, true)]
    public async Task AnUnreachableServer_IsATransientDbException(Via via, bool retryingStrategy)
    {
        const string away = "Host=127.0.0.1;Port=1;Timeout=2";
        var services = new ServiceCollection();
        await using var source = NpgsqlDataSource.Create(away);
        if (via == Via.DataSource) services.AddTestSchema().AddStandaloneOutbox(source);
        else services.AddDbContext<TestDbContext>(o => o.UseNpgsql(away, n => { if (retryingStrategy) n.EnableRetryOnFailure(); })).AddStandaloneOutbox<TestDbContext>();
        await using var host = Start(services);

        var ex = await Assert.ThrowsAnyAsync<Exception>(() => host.Outbox.PublishInNewTransactionAsync(new RefreshSearchIndex(Guid.Empty)));

        Assert.True(Assert.IsAssignableFrom<DbException>(ex).IsTransient);
        Assert.IsType<NpgsqlException>(ex);
        Assert.Equal(0, host.Woken);
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task ALostAnswer_IsUnknownWithTheId_AndTheRepeatIsAlreadyStored(OutboxStorageLayout layout, Via via)
    {
        await using var proxy = Proxy(layout);
        await using var host = Start(layout, via, Through(layout, proxy, out _));
        await host.Outbox.PublishInNewTransactionAsync(new RefreshSearchIndex(Guid.Empty));
        var message = new RefreshSearchIndex(Guid.CreateVersion7());

        proxy.CutServerAfter(0);
        var ex = await Assert.ThrowsAsync<OutboxCommitUnknownException>(() => host.Outbox.PublishInNewTransactionAsync(message));
        proxy.CutServerAfter(long.MaxValue);

        var id = Assert.Single(ex.EventIds);
        Assert.NotNull(ex.InnerException);
        // The first byte can be the answer to the pool's reset, which goes in front of the insert. Then the server still runs the insert.
        for (var wait = 0; await CountAsync(layout, id) == 0 && wait < 1_000; wait++) await Task.Delay(10);
        Assert.Equal((1L, 1), (await CountAsync(layout, id), host.Woken));
        Assert.Equal(new(id, OutboxStoreResult.AlreadyStored), await host.Outbox.PublishInNewTransactionAsync(message, id));
        Assert.Equal(2, host.Woken);
    }

    // The connection breaks while the statement is prepared: the insert was never sent, so this is an ordinary error.
    [Theory]
    [MemberData(nameof(Layouts))]
    public async Task ALostConnection_BeforeTheInsertIsSent_IsNotUnknown(OutboxStorageLayout layout)
    {
        await using var proxy = Proxy(layout);
        await using var host = Start(layout, Via.DataSource, Through(layout, proxy, out _));
        await ScalarAsync<int>(host.Services.GetRequiredService<NpgsqlDataSource>(), "SELECT 1");
        var id = OutboxMessageIds.New();

        proxy.CutServerAfter(0);
        var ex = await Assert.ThrowsAnyAsync<NpgsqlException>(() => host.Outbox.PublishInNewTransactionAsync(new RefreshSearchIndex(Guid.Empty), id));

        Assert.True(ex.IsTransient);
        Assert.Equal(0L, await CountAsync(layout, id));
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task ACancellation_WhileTheInsertRuns_IsUnknown(OutboxStorageLayout layout, Via via)
    {
        await using var host = Start(layout, via, PoolSessions.Named(Cs(layout), out var name, maxPoolSize: 1));
        await using var source = NpgsqlDataSource.Create(Cs(layout));
        await using var locker = await source.OpenConnectionAsync();
        // On a new connection the lock would already hold the preparation, before the insert is sent.
        await host.Outbox.PublishInNewTransactionAsync(new RefreshSearchIndex(Guid.Empty));
        var id = OutboxMessageIds.New();
        using var cancel = new CancellationTokenSource();
        OutboxCommitUnknownException ex;
        await using (var transaction = await locker.BeginTransactionAsync())
        {
            await using (var hold = new NpgsqlCommand($"LOCK TABLE {OutboxTestTables.For(layout).FirstInsert} IN SHARE MODE", locker, transaction))
                await hold.ExecuteNonQueryAsync();
            var call = host.Outbox.PublishInNewTransactionAsync(new RefreshSearchIndex(Guid.Empty), id, cancel.Token);
            await WaitAsync(source, "application_name = $1 AND wait_event_type = 'Lock' AND query LIKE '%ON CONFLICT%'", name);
            await cancel.CancelAsync();
            ex = await Assert.ThrowsAsync<OutboxCommitUnknownException>(() => call);
        }

        Assert.Equal([id], ex.EventIds);
        Assert.IsAssignableFrom<OperationCanceledException>(ex.InnerException);
        Assert.Equal(1, host.Woken);
        // The one connection of the pool is back and usable.
        Assert.Equal(OutboxStoreResult.Stored, (await host.Outbox.PublishInNewTransactionAsync(new RefreshSearchIndex(Guid.Empty), id)).Result);
    }

    // On a new connection the lock already holds the preparation: the insert was never sent, so this is a plain cancellation.
    [Theory]
    [MemberData(nameof(Cases))]
    public async Task ACancellation_BeforeTheInsertIsSent_StoresNothing(OutboxStorageLayout layout, Via via)
    {
        // 0: the library's own time limit runs beside the token.
        var cs = new NpgsqlConnectionStringBuilder(PoolSessions.Named(Cs(layout), out var name, maxPoolSize: 1)) { CommandTimeout = 0 };
        await using var host = Start(layout, via, cs.ConnectionString);
        await using var source = NpgsqlDataSource.Create(Cs(layout));
        await using var locker = await source.OpenConnectionAsync();
        var id = OutboxMessageIds.New();
        using var cancel = new CancellationTokenSource();
        await using (var transaction = await locker.BeginTransactionAsync())
        {
            await using (var hold = new NpgsqlCommand($"LOCK TABLE {OutboxTestTables.For(layout).FirstInsert} IN SHARE MODE", locker, transaction))
                await hold.ExecuteNonQueryAsync();
            var call = host.Outbox.PublishInNewTransactionAsync(new RefreshSearchIndex(Guid.Empty), id, cancel.Token);
            await WaitAsync(source, "application_name = $1 AND wait_event_type = 'Lock' AND query LIKE '%ON CONFLICT%'", name);
            await cancel.CancelAsync();
            var ex = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call);
            Assert.Equal(cancel.Token, ex.CancellationToken);
        }

        Assert.Equal((0L, 0), (await CountAsync(layout, id), host.Woken));
        Assert.Equal(OutboxStoreResult.Stored, (await host.Outbox.PublishInNewTransactionAsync(new RefreshSearchIndex(Guid.Empty), id)).Result);
    }

    // Command Timeout=0 would wait for ever; the call uses 30 s, as the commit of outbox.CommitAsync does.
    [Theory]
    [MemberData(nameof(Layouts))]
    public async Task ASilentServer_IsUnknownAfter30Seconds(OutboxStorageLayout layout)
    {
        await using var proxy = Proxy(layout);
        await using var host = Start(layout, Via.DataSource, Through(layout, proxy, out _, commandTimeout: 0));
        await host.Outbox.PublishInNewTransactionAsync(new RefreshSearchIndex(Guid.Empty));
        proxy.Pause();
        proxy.RefuseNewConnections(TimeSpan.FromMinutes(1));
        // The read in progress still forwards the next bytes, so these go first and the insert is held.
        await ScalarAsync<int>(host.Services.GetRequiredService<NpgsqlDataSource>(), "SELECT 1");

        var clock = Stopwatch.StartNew();
        var call = host.Outbox.PublishInNewTransactionAsync(new RefreshSearchIndex(Guid.Empty));
        Assert.Same(call, await Task.WhenAny(call, Task.Delay(TimeSpan.FromSeconds(50))));

        Assert.Single((await Assert.ThrowsAsync<OutboxCommitUnknownException>(() => call)).EventIds);
        Assert.InRange(clock.Elapsed, TimeSpan.FromSeconds(29), TimeSpan.FromSeconds(40));
    }

    // The statement is new on this connection, and the server goes silent while it is prepared: the insert was never sent.
    [Theory]
    [MemberData(nameof(Layouts))]
    public async Task ASilentServer_WhileTheInsertIsPrepared_FailsAfter30Seconds_AndStoresNothing(OutboxStorageLayout layout)
    {
        await using var proxy = Proxy(layout);
        await using var host = Start(layout, Via.DataSource, Through(layout, proxy, out _, commandTimeout: 0));
        var source = host.Services.GetRequiredService<NpgsqlDataSource>();
        await ScalarAsync<int>(source, "SELECT 1");
        proxy.Pause();
        proxy.RefuseNewConnections(TimeSpan.FromMinutes(1));
        await ScalarAsync<int>(source, "SELECT 1");
        var id = OutboxMessageIds.New();

        var ex = await FailsAfter30SecondsAsync(host.Outbox.PublishInNewTransactionAsync(new RefreshSearchIndex(Guid.Empty), id));

        Assert.True(ex.IsTransient);
        Assert.Contains("not sent", ex.Message);
        proxy.Resume();
        proxy.RefuseNewConnections(TimeSpan.Zero);
        Assert.Equal((0L, 0), (await CountAsync(layout, id), host.Woken));
        // The pool has one connection, and it is not a broken one.
        Assert.Equal(OutboxStoreResult.Stored, (await host.Outbox.PublishInNewTransactionAsync(new RefreshSearchIndex(Guid.Empty), id)).Result);
    }

    // The insert finds the row, and the server goes silent before the comparison: this call stored nothing, and says nothing else.
    [Theory]
    [MemberData(nameof(Layouts))]
    public async Task ASilentServer_DuringTheComparison_FailsAfter30Seconds(OutboxStorageLayout layout)
    {
        await using var proxy = Proxy(layout);
        await using var host = Start(layout, Via.DataSource, Through(layout, proxy, out _, commandTimeout: 0));
        var message = new RefreshSearchIndex(Guid.CreateVersion7());
        var id = (await host.Outbox.PublishInNewTransactionAsync(message)).EventId;
        await host.Outbox.PublishInNewTransactionAsync(message, id);
        proxy.Pause();
        proxy.RefuseNewConnections(TimeSpan.FromMinutes(1));

        Assert.True((await FailsAfter30SecondsAsync(host.Outbox.PublishInNewTransactionAsync(message, id))).IsTransient);

        proxy.Resume();
        proxy.RefuseNewConnections(TimeSpan.Zero);
        Assert.Equal(OutboxStoreResult.AlreadyStored, (await host.Outbox.PublishInNewTransactionAsync(message, id)).Result);
    }

    private static async Task<NpgsqlException> FailsAfter30SecondsAsync(Task call)
    {
        var clock = Stopwatch.StartNew();
        Assert.Same(call, await Task.WhenAny(call, Task.Delay(TimeSpan.FromSeconds(50))));
        var ex = await Assert.ThrowsAsync<NpgsqlException>(() => call);
        Assert.IsType<TimeoutException>(ex.InnerException);
        Assert.InRange(clock.Elapsed, TimeSpan.FromSeconds(29), TimeSpan.FromSeconds(40));
        return ex;
    }

    // The insert finds the row, and the row is gone before the comparison: only a second insert can answer.
    [Theory]
    [MemberData(nameof(Cases))]
    public async Task ARowDeletedBeforeTheComparison_IsStoredAgain(OutboxStorageLayout layout, Via via)
    {
        await using var proxy = Proxy(layout);
        await using var host = Start(layout, via, Through(layout, proxy, out var name));
        await using var source = NpgsqlDataSource.Create(Cs(layout));
        var message = new RefreshSearchIndex(Guid.CreateVersion7());
        var id = (await host.Outbox.PublishInNewTransactionAsync(message)).EventId;
        // Once more, so that the SELECT is the only statement that the paused proxy can hold.
        await host.Outbox.PublishInNewTransactionAsync(message, id);

        var before = await ScalarAsync<DateTime>(source, "SELECT clock_timestamp()");
        proxy.Pause();
        var call = host.Outbox.PublishInNewTransactionAsync(message, id);
        await WaitAsync(source, "application_name = $1 AND state = 'idle' AND query LIKE '%ON CONFLICT%' AND query_start > $2", name, before);
        Assert.Equal(1, await DeleteAsync(source, layout, id));
        Assert.False(call.IsCompleted);
        proxy.Resume();

        Assert.Equal(new(id, OutboxStoreResult.Stored), await call);
        Assert.Equal((1L, 3), (await CountAsync(layout, id), host.Woken));
    }

    [Theory]
    [MemberData(nameof(Layouts))]
    public async Task BesideConstantDeletes_EveryStoredIsOneRow(OutboxStorageLayout layout)
    {
        await using var host = Start(layout, Via.DataSource, Cs(layout));
        await using var source = NpgsqlDataSource.Create(Cs(layout));
        var message = new RefreshSearchIndex(Guid.CreateVersion7());
        var id = OutboxMessageIds.New();
        using var stop = new CancellationTokenSource();
        var deleting = Task.Run(async () =>
        {
            var deleted = 0;
            while (!stop.IsCancellationRequested) deleted += await DeleteAsync(source, layout, id);
            return deleted;
        });

        var results = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(async () =>
        {
            var seen = new List<OutboxPublishReceipt>();
            for (var i = 0; i < 250; i++) seen.Add(await host.Outbox.PublishInNewTransactionAsync(message, id));
            return seen;
        })));
        await stop.CancelAsync();
        var rows = await deleting + await CountAsync(layout, id);

        var all = results.SelectMany(static r => r).ToList();
        Assert.All(all, r => Assert.Equal(id, r.EventId));
        Assert.Equal(rows, all.Count(static r => r.Result == OutboxStoreResult.Stored));
        Assert.Equal(all.Count - rows, all.Count(static r => r.Result == OutboxStoreResult.AlreadyStored));
    }

    // Under a stricter default isolation the insert that waited fails with 40001, which the call repeats once.
    [Theory]
    [InlineData(OutboxStorageLayout.SingleTable, true, false)]
    [InlineData(OutboxStorageLayout.SingleTable, false, false)]
    [InlineData(OutboxStorageLayout.SingleTable, true, true)]
    [InlineData(OutboxStorageLayout.Split, true, false)]
    [InlineData(OutboxStorageLayout.Split, false, false)]
    [InlineData(OutboxStorageLayout.Split, true, true)]
    public async Task TheSameId_InAnOpenTransaction_IsWaitedFor(OutboxStorageLayout layout, bool commits, bool repeatableRead)
    {
        var cs = PoolSessions.Named(Cs(layout), out var name);
        if (repeatableRead)
            cs = new NpgsqlConnectionStringBuilder(cs) { Options = @"-c default_transaction_isolation=repeatable\ read" }.ConnectionString;
        await using var host = Start(layout, Via.DataSource, cs);
        await using var source = NpgsqlDataSource.Create(Cs(layout));
        var writer = new NpgsqlOutboxWriter(NpgsqlOutboxWriterTests.Serializer, TimeProvider.System, null, layout, schema: TestSchema.Current);
        var message = new WriterEvent(OutboxMessageIds.New(), null, "twice");
        await using var connection = await source.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await new OutboxService(writer).For(connection, transaction).InsertAsync(message);

        var call = host.Outbox.PublishInNewTransactionAsync(message);
        await WaitAsync(source, "application_name = $1 AND wait_event = 'transactionid'", name);
        Assert.False(call.IsCompleted);
        if (commits) await transaction.CommitAsync();
        else await transaction.RollbackAsync();

        Assert.Equal(commits ? OutboxStoreResult.AlreadyStored : OutboxStoreResult.Stored, (await call).Result);
        Assert.Equal(1L, await CountAsync(layout, message.OutboxMessageId));
    }

    // One connection in the pool: a call that kept it would make the next one fail.
    [Theory]
    [MemberData(nameof(Cases))]
    public async Task TheConnectionIsReturned_AfterEveryOutcome(OutboxStorageLayout layout, Via via)
    {
        var cs = new NpgsqlConnectionStringBuilder(PoolSessions.Named(Cs(layout), out var name, maxPoolSize: 1)) { Timeout = 3 }.ConnectionString;
        await using var host = Start(layout, via, cs);
        await using var source = NpgsqlDataSource.Create(Cs(layout));
        var id = (await host.Outbox.PublishInNewTransactionAsync(new InvoiceIssued("1"))).EventId;

        for (var i = 0; i < 3; i++)
        {
            Assert.Equal(OutboxStoreResult.AlreadyStored, (await host.Outbox.PublishInNewTransactionAsync(new InvoiceIssued("1"), id)).Result);
            await Assert.ThrowsAsync<InvalidOperationException>(() => host.Outbox.PublishInNewTransactionAsync(new InvoiceIssued("2"), id));
            await WithTriggerAsync(source, layout, "RAISE EXCEPTION 'refused' USING ERRCODE = '23514'", async refused =>
            {
                var ex = await Assert.ThrowsAsync<PostgresException>(() => host.Outbox.PublishInNewTransactionAsync(new InvoiceIssued("3"), refused));
                Assert.Equal("23514", ex.SqlState);
            });
        }

        Assert.Equal(OutboxStoreResult.Stored, (await host.Outbox.PublishInNewTransactionAsync(new InvoiceIssued("4"))).Result);
        Assert.Equal((1, 0), await PoolSessions.CountAsync(Cs(layout), name));
        Assert.Equal(5, host.Woken);
    }

    // A trigger for one id only, so that the other tests on this database do not meet it.
    private static async Task WithTriggerAsync(NpgsqlDataSource source, OutboxStorageLayout layout, string body, Func<Guid, Task> test)
    {
        var id = OutboxMessageIds.New();
        var (name, table) = ("t_" + id.ToString("N"), OutboxTestTables.For(layout).FirstInsert);
        await using (var create = source.CreateCommand($"""
            CREATE FUNCTION {name}() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN {body}; END $$;
            CREATE TRIGGER {name} BEFORE INSERT ON {table} FOR EACH ROW WHEN (NEW.id = '{id}') EXECUTE FUNCTION {name}();
            """))
            await create.ExecuteNonQueryAsync();
        try { await test(id); }
        finally
        {
            await using var drop = source.CreateCommand($"DROP TRIGGER {name} ON {table}; DROP FUNCTION {name}();");
            await drop.ExecuteNonQueryAsync();
        }
    }

    [Theory]
    [MemberData(nameof(Layouts))]
    public async Task ARowThatStaysHidden_EndsWithAnError(OutboxStorageLayout layout)
    {
        await using var host = Start(layout, Via.DataSource, Cs(layout));
        await using var source = NpgsqlDataSource.Create(Cs(layout));

        await WithTriggerAsync(source, layout, "RETURN NULL", async id =>
        {
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => host.Outbox.PublishInNewTransactionAsync(new RefreshSearchIndex(Guid.Empty), id));
            Assert.Contains("was not stored", ex.Message);
        });
        Assert.Equal(0, host.Woken);
    }

    private sealed class ThrowingLease(NpgsqlDataSource source, NpgsqlOutboxWriter writer) : StandaloneOutbox(writer)
    {
        protected override async ValueTask<(NpgsqlConnection Connection, IAsyncDisposable Lease)> OpenAsync(CancellationToken ct)
        {
            var connection = await source.OpenConnectionAsync(ct);
            return (connection, new Lease(connection));
        }

        private sealed class Lease(NpgsqlConnection connection) : IAsyncDisposable
        {
            public async ValueTask DisposeAsync()
            {
                await connection.DisposeAsync();
                throw new IOException("The connection failed while it was closed.");
            }
        }
    }

    // After the commit is known nothing may turn it into an error, which would make the caller send the message again.
    [Theory]
    [MemberData(nameof(Layouts))]
    public async Task AFailureAfterTheCommit_DoesNotHideIt(OutboxStorageLayout layout)
    {
        await using var source = NpgsqlDataSource.Create(Cs(layout));
        var notifier = new CountingNotifier { Throw = true };
        var outbox = new ThrowingLease(source, new NpgsqlOutboxWriter(NpgsqlOutboxWriterTests.Serializer, TimeProvider.System, notifier, layout, schema: TestSchema.Current));

        using var listener = new ThrowingMetricsListenerTests.ThrowingListener();
        var receipt = await outbox.PublishInNewTransactionAsync(new InvoiceIssued("1"));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => outbox.PublishInNewTransactionAsync(new InvoiceIssued("2"), receipt.EventId));

        Assert.Equal(OutboxStoreResult.Stored, receipt.Result);
        Assert.Contains("the content differs", error.Message);
        Assert.Equal((1L, 1), (await CountAsync(layout, receipt.EventId), notifier.Calls));
        Assert.Equal(1, listener.Thrown);
    }

    /// <summary>A factory that an application wrote: nothing else registers the context, and nobody but the caller disposes it.</summary>
    private sealed class HandWrittenFactory<TContext>(Func<TContext> create) : IDbContextFactory<TContext> where TContext : DbContext
    {
        public List<TContext> Created { get; } = [];

        public TContext CreateDbContext()
        {
            var context = create();
            Created.Add(context);
            return context;
        }
    }

    private static void AddFactory<TContext>(IServiceCollection services, string cs, Func<DbContextOptions<TContext>, TContext> create,
        out HandWrittenFactory<TContext> factory) where TContext : DbContext, IOutboxDbContext
    {
        var options = new DbContextOptionsBuilder<TContext>().UseNpgsql(cs).Options;
        factory = new(() => create(options));
        services.AddSingleton<IDbContextFactory<TContext>>(factory);
    }

    [Theory]
    [MemberData(nameof(Layouts))]
    public async Task AContextThatOnlyAHandWrittenFactoryGives_Works_AndIsDisposed(OutboxStorageLayout layout)
    {
        var services = new ServiceCollection();
        Func<IEnumerable<DbContext>> created;
        var cs = PoolSessions.Named(Cs(layout), out _, maxPoolSize: 1);
        if (layout == OutboxStorageLayout.Split)
        {
            AddFactory<SplitTestDbContext>(services, cs, static o => new(o), out var factory);
            services.AddStandaloneOutbox<SplitTestDbContext>();
            created = () => factory.Created;
        }
        else
        {
            AddFactory<TestDbContext>(services, cs, static o => new(o), out var factory);
            services.AddStandaloneOutbox<TestDbContext>();
            created = () => factory.Created;
        }
        await using var host = Start(services);

        var id = (await host.Outbox.PublishInNewTransactionAsync(new InvoiceIssued("1"))).EventId;
        await Assert.ThrowsAsync<InvalidOperationException>(() => host.Outbox.PublishInNewTransactionAsync(new InvoiceIssued("2"), id));

        Assert.Equal(1L, await CountAsync(layout, id));
        // One to read the layout, and one for each call.
        Assert.Equal(3, created().Count());
        Assert.All(created(), context => Assert.Throws<ObjectDisposedException>(() => context.Model));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task APooledContext_GoesBackToItsPool_AfterEveryOutcome(bool pooledFactoryOnly)
    {
        var cs = Cs(OutboxStorageLayout.SingleTable);
        var services = new ServiceCollection();
        if (pooledFactoryOnly) services.AddPooledDbContextFactory<TestDbContext>(o => o.UseNpgsql(cs), poolSize: 1);
        else services.AddDbContextPool<TestDbContext>(o => o.UseNpgsql(cs), poolSize: 1);
        await using var host = Start(services.AddStandaloneOutbox<TestDbContext>());
        async Task<TestDbContext> TakeAndReturnAsync()
        {
            await using var scope = host.Services.CreateAsyncScope();
            return scope.ServiceProvider.GetRequiredService<TestDbContext>();
        }

        var first = await TakeAndReturnAsync();
        var id = (await host.Outbox.PublishInNewTransactionAsync(new InvoiceIssued("1"))).EventId;
        await host.Outbox.PublishInNewTransactionAsync(new InvoiceIssued("1"), id);
        await Assert.ThrowsAsync<InvalidOperationException>(() => host.Outbox.PublishInNewTransactionAsync(new InvoiceIssued("2"), id));

        // A context that was kept would have left the pool empty, and this would be another instance.
        Assert.Same(first, await TakeAndReturnAsync());
    }

    [Fact]
    public async Task AContextWithAnOpenConnectionOfTheApplication_IsRefused()
    {
        var layout = OutboxStorageLayout.SingleTable;
        await using var connection = new NpgsqlConnection(Cs(layout));
        await connection.OpenAsync();
        var services = new ServiceCollection();
        services.AddDbContext<TestDbContext>(o => o.UseNpgsql(connection)).AddStandaloneOutbox<TestDbContext>();
        await using var host = Start(services);
        var id = OutboxMessageIds.New();
        await using (await connection.BeginTransactionAsync())
        {
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => host.Outbox.PublishInNewTransactionAsync(new InvoiceIssued("1"), id));
            Assert.Contains("open connection", ex.Message);
        }

        Assert.Equal(System.Data.ConnectionState.Open, connection.State);
        Assert.Equal((0L, 0), (await CountAsync(layout, id), host.Woken));
    }

    [Fact]
    public async Task ASecondRegistration_IsRefused_AndEachWorksAlone()
    {
        await using var source = NpgsqlDataSource.Create(Cs(OutboxStorageLayout.SingleTable));
        Action<IServiceCollection> dataSource = s => s.AddTestSchema().AddStandaloneOutbox(source);
        Action<IServiceCollection> context = s => s.AddStandaloneOutbox<TestDbContext>();
        foreach (var (first, second) in new[] { (dataSource, dataSource), (dataSource, context), (context, dataSource), (context, context) })
        {
            var services = new ServiceCollection();
            first(services);
            Assert.Contains("already registered", Assert.Throws<InvalidOperationException>(() => second(services)).Message);
            Assert.Single(services, static d => d.ServiceType == typeof(IStandaloneOutbox));
        }
        Assert.Throws<ArgumentNullException>(() => new ServiceCollection().AddTestSchema().AddStandaloneOutbox(null!));

        // Only a serializer: no worker, no writer, no notifier.
        var alone = new ServiceCollection().AddSingleton(NpgsqlOutboxWriterTests.Serializer);
        dataSource(alone);
        await using var provider = alone.BuildServiceProvider();
        var receipt = await provider.GetRequiredService<IStandaloneOutbox>().PublishInNewTransactionAsync(new InvoiceIssued("alone"));
        Assert.Equal(1L, await CountAsync(OutboxStorageLayout.SingleTable, receipt.EventId));
    }
}
