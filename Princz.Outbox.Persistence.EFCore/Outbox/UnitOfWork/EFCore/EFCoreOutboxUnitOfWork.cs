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

    public void AddOutboxMessage<TK>(TK message) where TK : IOutboxEvent
    {
        _lifetime.EnsureActive();
        var outboxMessage = CreateOutboxMessageObject(message);
        _context.OutboxMessages.Add(outboxMessage);
        _messages++;
    }

    public OutboxMessageEntity CreateOutboxMessageObject<TK>(TK message) where TK : IOutboxEvent
    {
        var id = OutboxEventId.ForEnqueue(message, _timeProvider.GetUtcNow(), _maxIdClockSkew, _maxIdAge);
        var (content, encoding) = _outboxSerializer.Serialize(message);
        return new OutboxMessageEntity()
        {
            Id = id,
            TypeId = MessageTypeHelper.GetIdFromType<TK>(),
            Content = content,
            ContentFormat = _outboxSerializer.Format,
            ContentEncoding = encoding,
            TraceParent = OutboxEventId.CurrentTraceParent(),
            CorrelationId = OutboxEventId.CorrelationOf(message),
        };
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    public async ValueTask CommitAsync(CancellationToken ct = default)
    {
        await _lifetime.Operation.WaitAsync(ct);
        try
        {
            _lifetime.BeginCommit();
            try
            {
                await _context.SaveChangesAsync(ct);
                await _dbTransaction.CommitAsync(ct);
                _lifetime.Committed(_notifier, _messages);
            }
            catch { _lifetime.CommitFailed(); throw; }
        }
        finally { _lifetime.Operation.Release(); }
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    public async ValueTask DisposeAsync()
    {
        await _lifetime.Operation.WaitAsync();
        try
        {
#pragma warning disable CA1849, S6966, VSTHRD103 // This writer holds Operation, so no commit runs beside it and there is nothing to wait for.
            if (!_lifetime.BeginDispose()) return;
#pragma warning restore CA1849, S6966, VSTHRD103
            try { await _dbTransaction.DisposeAsync(); }
            finally { await _context.DisposeAsync(); }
        }
        finally { _lifetime.Operation.Release(); }
    }
}
