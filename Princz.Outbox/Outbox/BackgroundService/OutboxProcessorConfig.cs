using EFCore.BulkExtensions;
using Princz.Outbox.Outbox.Database;
using System.Data.Common;

namespace Princz.Outbox.Outbox.BackgroundService
{
    internal static class OutboxProcessorConfig
    {
        public const string QueriedUnprocessedMessagesLog = "Queried unprocessed outbox messages";
        public const string PublishOutboxMessagesLog = "Published unprocessed outbox messages";
        public const string UpdatedProcessedOutboxMessagesLog = "Updated processed messages state in database";

        public static BulkConfig GetUpdateConfig(DbTransaction dbTransaction)
        {
            return new BulkConfig()
            {
                PropertiesToIncludeOnUpdate = [
                    nameof(OutboxMessageEntity.ProcessedOnUtc),
                    nameof(OutboxMessageEntity.Error)
                ],
                UnderlyingTransaction = _ => dbTransaction,
                PreserveInsertOrder = false
            };
        }
    }
}
