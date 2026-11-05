using System.Runtime.CompilerServices;
using Princz.Outbox.Outbox.Database;
using Princz.Outbox.Outbox.Interface;
using Princz.Outbox.Outbox.OutboxMessage.GenerateOutboxMessageId;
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
        private readonly IOutboxMessageIdGenerator _outboxMessageIdGenerator;
        private readonly TimeProvider _timeProvider;

        // State tracking
        private readonly OutboxWriterLifetime _lifetime = new();
        private readonly IOutboxNotifier? _notifier;
        private bool _hasMessages;

        public EFCoreOutboxUnitOfWork(
            T dbContext,
            IDbContextTransaction dbTransaction,
            IOutboxSerializer serializer,
            IOutboxMessageIdGenerator idGenerator,
            TimeProvider timeProvider,
            IOutboxNotifier? notifier = null)
        {
            _context = dbContext;
            _dbTransaction = dbTransaction;
            _outboxSerializer = serializer;
            _outboxMessageIdGenerator = idGenerator;
            _timeProvider = timeProvider;
            _notifier = notifier;
        }

        public void AddOutboxMessage<TK>(TK message) where TK : IOutboxEvent
        {
            _lifetime.EnsureActive();
            var outboxMessage = CreateOutboxMessageObject(message);
            _context.OutboxMessages.Add(outboxMessage);
            _hasMessages = true;
        }

        public OutboxMessageEntity CreateOutboxMessageObject<TK>(TK message) where TK : IOutboxEvent
        {
            return new OutboxMessageEntity()
            {
                Id = _outboxMessageIdGenerator.GenerateNewMessageId(),
                OccurredOnUtc = _timeProvider.GetUtcNow().UtcDateTime,
                TypeId = MessageTypeHelper.GetIdFromType<TK>(),
                Content = _outboxSerializer.Serialize(message)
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
                    await _dbTransaction.CommitAsync(ct);
                    _lifetime.Committed(_notifier, _hasMessages);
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
