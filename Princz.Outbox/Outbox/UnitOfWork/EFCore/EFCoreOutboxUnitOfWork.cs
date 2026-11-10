using System.Runtime.CompilerServices;
using Princz.Outbox.Outbox.Database;
using Princz.Outbox.Outbox.Interface;
using Princz.Outbox.Serialization;
using Princz.Outbox.Utils;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Princz.Outbox.Outbox.BackgroundService;

namespace Princz.Outbox.Outbox.UnitOfWork.EFCore
{
    public sealed class EFCoreOutboxUnitOfWork<T> : IOutboxUnitOfWork
        where T : DbContext, IOutboxDbContext
    {
        private readonly IDbContextTransaction _dbTransaction;
        private readonly T _context;
        private readonly IOutboxSerializer _outboxSerializer;
        private readonly TimeProvider _timeProvider;
        private readonly TimeSpan _maxIdClockSkew;
        private readonly TimeSpan? _maxIdAge;

        // State tracking
        private readonly OutboxWriterLifetime _lifetime = new();
        private readonly IOutboxNotifier? _notifier;
        private int _messages;
        private readonly string? _notifySql;

        public EFCoreOutboxUnitOfWork(
            T dbContext,
            IDbContextTransaction dbTransaction,
            IOutboxSerializer serializer,
            TimeProvider timeProvider,
            IOutboxNotifier? notifier = null,
            TimeSpan? maxIdClockSkew = null,
            TimeSpan? maxIdAge = null,
            string? notifySql = null)
        {
            _notifySql = notifySql;
            _context = dbContext;
            _dbTransaction = dbTransaction;
            _outboxSerializer = serializer;
            _timeProvider = timeProvider;
            _notifier = notifier;
            _maxIdClockSkew = maxIdClockSkew ?? Options.OutboxOptions.DefaultMaxIdClockSkew;
            _maxIdAge = maxIdAge;
        }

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

        public async Task CommitAsync(CancellationToken ct = default)
        {
            await _lifetime.Operation.WaitAsync(ct);
            try
            {
                _lifetime.BeginCommit();
                try
                {
                    await _context.SaveChangesAsync(ct);
                    // Delivered to listeners at commit; one round trip more than the commit alone.
                    if (_notifySql is not null && _messages > 0) await _context.Database.ExecuteSqlRawAsync(_notifySql, ct);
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
                if (!_lifetime.BeginDispose()) return;
                try { await _dbTransaction.DisposeAsync(); }
                finally { await _context.DisposeAsync(); }
            }
            finally { _lifetime.Operation.Release(); }
        }
    }
}
