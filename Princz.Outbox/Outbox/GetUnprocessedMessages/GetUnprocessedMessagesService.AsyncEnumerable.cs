using EFCore.PostgresExtensions.Enums;
using EFCore.PostgresExtensions.Extensions;
using Princz.Outbox.Outbox.Database;
using Princz.Outbox.Outbox.OutboxMessage;
using Microsoft.EntityFrameworkCore;

namespace Princz.Outbox.Outbox.GetUnprocessedMessages
{
    public static partial class GetUnprocessedMessagesService
    {
        public static IAsyncEnumerable<OutboxMessageDto> QueryAsAsyncEnumerable(
            OutboxDbContext dbContext,
            int batchSize)
            => dbContext.Database.SqlQuery<OutboxMessageDto>(SqlQueryBatched(batchSize)).AsAsyncEnumerable();

        public static IAsyncEnumerable<OutboxMessageDto> QueryAsAsyncEnumerableWithLocking(
            OutboxDbContext dbContext,
            int batchSize)
        {
            return dbContext.Database.SqlQuery<OutboxMessageDto>(
                    SqlQueryBatchedWithLocking(batchSize))
                    .AsAsyncEnumerable();
        }

        public static readonly Func<OutboxDbContext, int, IAsyncEnumerable<OutboxMessageDto>> QueryAsAsyncEnumerableCompiledQuery
            = EF.CompileAsyncQuery(
                static (OutboxDbContext context, int batchSize)
                    => context.OutboxMessages
                        .Where(x => x.ProcessedOnUtc == null)
                        .OrderBy(x => x.OccurredOnUtc)
                        .Select(x => new OutboxMessageDto()
                        {
                            Id = x.Id,
                            TypeId = x.TypeId,
                            ByteArrayContent = x.Content
                        })
                        .Take(batchSize));

        public static readonly Func<OutboxDbContext, int, IAsyncEnumerable<OutboxMessageDto>> QueryAsAsyncEnumerableWithLockingCompiledQuery
        = EF.CompileAsyncQuery(
            static (OutboxDbContext context, int batchSize)
                => context.OutboxMessages
                    .ForUpdate(LockBehavior.SkipLocked)
                    .Where(x => x.ProcessedOnUtc == null)
                    .OrderBy(x => x.OccurredOnUtc)
                    .Select(x => new OutboxMessageDto()
                    {
                        Id = x.Id,
                        TypeId = x.TypeId,
                        ByteArrayContent = x.Content
                    })
                    .Take(batchSize));

        public static IAsyncEnumerable<OutboxMessageDto> QueryAsAsyncEnumerableForUpdateLinq(
            OutboxDbContext dbContext,
            int batchSize)
        {
            return dbContext.OutboxMessages
                    .ForUpdate(LockBehavior.SkipLocked)
                    .Where(x => x.ProcessedOnUtc == null)
                    .OrderBy(x => x.OccurredOnUtc)
                    .Select(static x => new OutboxMessageDto()
                    {
                        Id = x.Id,
                        TypeId = x.TypeId,
                        ByteArrayContent = x.Content
                    })
                    .Take(batchSize)
                    .AsAsyncEnumerable();
        }
    }
}
