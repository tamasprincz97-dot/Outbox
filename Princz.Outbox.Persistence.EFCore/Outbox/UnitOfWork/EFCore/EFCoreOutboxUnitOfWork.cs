using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.ObjectPool;
using Npgsql;
using Princz.Outbox.Persistence.Npgsql;

namespace Princz.Outbox.Persistence.EFCore;

public sealed class EFCoreOutboxUnitOfWork<T>(
    T dbContext,
    IDbContextTransaction dbTransaction,
    IOutboxSerializer serializer,
    TimeProvider timeProvider,
    IOutboxNotifier? notifier = null,
    TimeSpan? maxIdClockSkew = null,
    TimeSpan? maxIdAge = null) : IOutboxUnitOfWork
    where T : DbContext, IOutboxDbContext
{
    // The Npgsql array writer's buffers, one pool per layout; a unit takes the pool of its model's layout. Tracked entities
    // cost several KB per row, the array insert about 2 KB per commit. Each context type has its own pools.
#pragma warning disable S2743
    private static readonly ObjectPool<NpgsqlArrayWriteBuffer>[] Buffers =
    [
        NpgsqlOutboxUnitOfWorkProvider.ArrayBufferPool(OutboxLayoutSql.For(OutboxStorageLayout.SingleTable)),
        NpgsqlOutboxUnitOfWorkProvider.ArrayBufferPool(OutboxLayoutSql.For(OutboxStorageLayout.Split)),
    ];
#pragma warning restore S2743

    private readonly IDbContextTransaction _dbTransaction = dbTransaction;
    private readonly T _context = dbContext;
    private readonly IOutboxSerializer _outboxSerializer = serializer;
    private readonly TimeProvider _timeProvider = timeProvider;
    private readonly TimeSpan _maxIdClockSkew = maxIdClockSkew ?? OutboxOptions.DefaultMaxIdClockSkew;
    private readonly TimeSpan? _maxIdAge = maxIdAge;

    // State tracking
    private readonly OutboxWriterLifetime _lifetime = new();
    private readonly IOutboxNotifier? _notifier = notifier;
    // Rented by the first message, so a unit without messages takes none.
    private ObjectPool<NpgsqlArrayWriteBuffer>? _pool;
#pragma warning disable CA2213 // Returned to its pool on disposal, which resets it; the pool disposes what it does not keep.
    private NpgsqlArrayWriteBuffer? _buffer;
#pragma warning restore CA2213
    private long _idUpperMs;

    public void AddOutboxMessage<TK>(TK message) where TK : IOutboxEvent
    {
        _lifetime.EnsureActive();
        MessageTypeHelper.EnsureExactType(message);
        var id = OutboxEventId.ForEnqueue(message, _timeProvider, _maxIdClockSkew, _maxIdAge, ref _idUpperMs);
        if (_buffer is null)
        {
            _pool = Buffers[(int)OutboxModelLayout.Of(_context.Model)];
            _buffer = _pool.Get();
        }
        _buffer.Add(message, id, _outboxSerializer);
    }

    public OutboxMessageEntity CreateOutboxMessageObject<TK>(TK message) where TK : IOutboxEvent
    {
        MessageTypeHelper.EnsureExactType(message);
        var id = OutboxEventId.ForEnqueue(message, _timeProvider, _maxIdClockSkew, _maxIdAge, ref _idUpperMs);
        var serializer = _outboxSerializer.For(typeof(TK));
        var (content, encoding) = serializer.Serialize(message);
        return new OutboxMessageEntity()
        {
            Id = id,
            TypeId = MessageTypeHelper.GetIdFromType<TK>(),
            Content = content,
            ContentFormat = serializer.Format,
            ContentEncoding = encoding,
            TraceParent = OutboxEventId.CurrentTraceParent(),
            CorrelationId = OutboxEventId.CorrelationOf(message),
        };
    }

    /// <summary>
    /// Inserts the added messages with one array insert on the context's connection, saves the context, and commits once. A
    /// second commit, concurrent or later, throws at once; a commit canceled before it starts leaves the unit open.
    /// </summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    public async ValueTask CommitAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        _lifetime.BeginCommit();
        try
        {
            var database = _context.Database;
            // The insert runs before the save: a save that succeeded has already marked OutboxSaveChangesInterceptor's
            // pending messages as written and counted, so an insert failing after it would lose them for a retry.
            if (_buffer is { Count: > 0 } buffer)
            {
                var transaction = (NpgsqlTransaction)_dbTransaction.GetDbTransaction();
                // ! An open transaction has its connection.
                var connection = transaction.Connection!;
                try { await buffer.InsertAsync(connection, transaction, end: false, database.GetCommandTimeout() ?? connection.CommandTimeout, ct); }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    // The type a failed save of tracked rows threw, so callers that catch it still do.
                    throw new DbUpdateException("An error occurred while saving the outbox messages. See the inner exception for details.", e);
                }
            }
            // The save always runs, also without tracked changes: the context's interceptors (OutboxSaveChangesInterceptor's
            // pending messages, the application's own) add their rows there, and a save with nothing to write sends nothing.
            // A failed save ends this unit and rolls the transaction back, so EF Core's savepoint around the save would
            // protect nothing and cost two round trips. Saves that the caller makes keep the context's own policy.
            var savepoints = database.AutoSavepointsEnabled;
            database.AutoSavepointsEnabled = false;
            try { await _context.SaveChangesAsync(ct); }
            finally { database.AutoSavepointsEnabled = savepoints; }
            await _dbTransaction.CommitAsync(ct);
            _lifetime.Committed(_notifier, _buffer?.Count ?? 0);
        }
        catch { _lifetime.CommitFailed(); throw; }
    }

    /// <summary>Waits for a running commit to end, then releases the transaction, the context and the buffer once.</summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    public async ValueTask DisposeAsync()
    {
        if (!await _lifetime.BeginDisposeAsync()) return;
        try { await _dbTransaction.DisposeAsync(); }
        finally
        {
            try { await _context.DisposeAsync(); }
            // The reset drops the command's hold on the connection and the payloads before it returns their memory.
            finally { if (_buffer is not null) _pool?.Return(_buffer); }
        }
    }
}
