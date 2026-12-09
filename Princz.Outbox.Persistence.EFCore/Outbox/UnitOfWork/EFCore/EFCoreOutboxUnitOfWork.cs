using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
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
    private readonly IDbContextTransaction _dbTransaction = dbTransaction;
    private readonly T _context = dbContext;
    private readonly IOutboxSerializer _outboxSerializer = serializer;
    private readonly TimeProvider _timeProvider = timeProvider;
    private readonly TimeSpan _maxIdClockSkew = maxIdClockSkew ?? OutboxOptions.DefaultMaxIdClockSkew;
    private readonly TimeSpan? _maxIdAge = maxIdAge;

    // State tracking
    private readonly OutboxWriterLifetime _lifetime = new();
    private readonly IOutboxNotifier? _notifier = notifier;
    private int _messages;
    private long _idUpperMs;

    public void AddOutboxMessage<TK>(TK message) where TK : IOutboxEvent
    {
        _lifetime.EnsureActive();
        var outboxMessage = CreateOutboxMessageObject(message);
        _context.OutboxMessages.Add(outboxMessage);
        _messages++;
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
    /// Saves and commits once. A second commit, concurrent or later, throws at once; a commit canceled before it starts leaves
    /// the unit open.
    /// </summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    [RuntimeAsyncMethodGeneration(OutboxAsyncLowering.PooledRuntimeAsync)]
    public async ValueTask CommitAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        _lifetime.BeginCommit();
        try
        {
            await _context.SaveChangesAsync(ct);
            await _dbTransaction.CommitAsync(ct);
            _lifetime.Committed(_notifier, _messages);
        }
        catch { _lifetime.CommitFailed(); throw; }
    }

    /// <summary>Waits for a running commit to end, then releases the transaction and the context once.</summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    [RuntimeAsyncMethodGeneration(OutboxAsyncLowering.PooledRuntimeAsync)]
    public async ValueTask DisposeAsync()
    {
        if (!await _lifetime.BeginDisposeAsync()) return;
        try { await _dbTransaction.DisposeAsync(); }
        finally { await _context.DisposeAsync(); }
    }
}
