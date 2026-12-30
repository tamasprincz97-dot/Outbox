using System.Diagnostics.Metrics;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Princz.Outbox.Persistence.EFCore;
using Princz.Outbox.Persistence.Npgsql;
using Princz.Outbox.Test.ExampleServices.IntegrationEvents;
using Princz.Outbox.Test.TestUtils;
using Princz.Outbox.Test.TestUtils.PostgreSql;
using Xunit;
using CountingNotifier = Princz.Outbox.Test.TestCases.NpgsqlOutboxWriterTests.CountingNotifier;
using WriterEvent = Princz.Outbox.Test.TestCases.NpgsqlOutboxWriterTests.WriterEvent;

namespace Princz.Outbox.Test.TestCases;

// .NET runs a metrics listener inside the call that records. What it throws must not turn a known commit into an error (Q10):
// the caller would repeat a stored event, and the dispatcher would not be woken.
public sealed class ThrowingMetricsListenerTests(LayoutDatabases databases) : IClassFixture<LayoutDatabases>
{
    static ThrowingMetricsListenerTests() => MessageTypeHelper.Add(9871, typeof(WriterEvent));

    /// <summary>Throws for every producer metric recorded in the flow that created it; other tests run beside this one.</summary>
    internal sealed class ThrowingListener : IDisposable
    {
        private readonly AsyncLocal<bool> _mine = new() { Value = true };
        private readonly MeterListener _listener = new();
        private int _thrown;

        internal ThrowingListener()
        {
            _listener.InstrumentPublished = static (instrument, listener) =>
            {
                if (instrument.Name is "outbox.commit_duration" or "outbox.messages_enqueued") listener.EnableMeasurementEvents(instrument);
            };
            _listener.SetMeasurementEventCallback<double>((_, _, _, _) => Throw());
            _listener.SetMeasurementEventCallback<long>((_, _, _, _) => Throw());
            _listener.Start();
        }

        /// <summary>How often it threw, so that a test cannot pass because nothing was recorded.</summary>
        internal int Thrown => Volatile.Read(ref _thrown);

        private void Throw()
        {
            if (!_mine.Value) return;
            Interlocked.Increment(ref _thrown);
            throw new InvalidOperationException("the metrics listener failed");
        }

        public void Dispose() => _listener.Dispose();
    }

    private string Cs(OutboxStorageLayout layout) => databases.Factory(layout).ConnectionString;

    private async Task<long> CountAsync(OutboxStorageLayout layout, Guid id)
    {
        await using var db = databases.Factory(layout).CreateDbContext();
        return await db.OutboxMessages.LongCountAsync(m => m.Id == id);
    }

    [Theory]
    [InlineData(OutboxStorageLayout.SingleTable, OutboxWriterMode.Array, false)]
    [InlineData(OutboxStorageLayout.SingleTable, OutboxWriterMode.Array, true)]
    [InlineData(OutboxStorageLayout.SingleTable, OutboxWriterMode.Batch, false)]
    [InlineData(OutboxStorageLayout.Split, OutboxWriterMode.Array, false)]
    [InlineData(OutboxStorageLayout.Split, OutboxWriterMode.Batch, true)]
    public async Task NpgsqlUnitOfWork_Commits_AndWakes(OutboxStorageLayout layout, OutboxWriterMode mode, bool commitWithInsert)
    {
        var notifier = new CountingNotifier();
        await using var source = NpgsqlDataSource.Create(Cs(layout));
        var provider = new NpgsqlOutboxUnitOfWorkProvider(source, NpgsqlOutboxWriterTests.Serializer, TimeProvider.System, notifier,
            writerMode: mode, commitWithInsert: commitWithInsert, layout: layout, schema: TestSchema.Current);
        var message = new WriterEvent(OutboxMessageIds.New(), null, "metrics");
        using var listener = new ThrowingListener();

        await using (var unit = await provider.CreateUnitOfWorkAsync())
        {
            unit.AddOutboxMessage(message);
            await unit.CommitAsync();
        }

        Assert.Equal((2, 1), (listener.Thrown, notifier.Calls));
        Assert.Equal(1L, await CountAsync(layout, message.OutboxMessageId));
    }

    [Theory]
    [InlineData(OutboxStorageLayout.SingleTable)]
    [InlineData(OutboxStorageLayout.Split)]
    public async Task TransactionOutbox_InsertAndCommit_Succeed(OutboxStorageLayout layout)
    {
        var notifier = new CountingNotifier();
        var outbox = new OutboxService(new NpgsqlOutboxWriter(NpgsqlOutboxWriterTests.Serializer, TimeProvider.System, notifier, layout, schema: TestSchema.Current));
        await using var source = NpgsqlDataSource.Create(Cs(layout));
        await using var connection = await source.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        using var listener = new ThrowingListener();

        var id = await outbox.For(connection, transaction).InsertAsync(new WriterEvent(OutboxMessageIds.New(), null, "metrics"));
        await outbox.CommitAsync(connection, transaction);

        Assert.Equal((1, 1), (listener.Thrown, notifier.Calls));
        Assert.Equal(1L, await CountAsync(layout, id));
    }

    // The interceptor lets go of its pending events after it has counted them, so an error there stored them a second time
    // with the next save, or failed it.
    [Theory]
    [InlineData(OutboxStorageLayout.SingleTable, false)]
    [InlineData(OutboxStorageLayout.SingleTable, true)]
    [InlineData(OutboxStorageLayout.Split, false)]
    [InlineData(OutboxStorageLayout.Split, true)]
    public async Task EFCoreSave_Succeeds_AndTheNextSaveStoresNothingAgain(OutboxStorageLayout layout, bool stage)
    {
        var notifier = new CountingNotifier();
        await using var db = databases.Factory(layout).CreateDbContext(o => o.AddInterceptors(EFCoreRetryTests.Interceptor(notifier)));
        var message = new ProductAddedEvent { Id = 1, Name = "metrics", CreationDate = DateTime.UtcNow, OutboxMessageId = OutboxMessageIds.New() };
        if (stage) new OutboxService().For(db).Stage(message);
        else OutboxSaveChangesInterceptor.AddPendingMessage(db, message);
        using var listener = new ThrowingListener();

        await db.SaveChangesAsync();
        Assert.Equal((2, 1), (listener.Thrown, notifier.Calls));

        Assert.Equal(0, await db.SaveChangesAsync());
        Assert.Equal(1L, await CountAsync(layout, message.OutboxMessageId));
    }
}
