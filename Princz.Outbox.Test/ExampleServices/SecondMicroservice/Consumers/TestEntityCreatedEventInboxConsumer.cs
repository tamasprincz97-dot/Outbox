using Princz.Outbox.Inbox;
using Princz.Outbox.Inbox.Repository;
using Princz.Outbox.Test.ExampleServices.IntegrationEvents;
using Princz.Outbox.Test.ExampleServices.SecondMicroservice.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Princz.Outbox.Test.ExampleServices.SecondMicroservice.Consumers
{
    internal class TestEntityCreatedEventInboxConsumer : InboxConsumer<ProductAddedEvent>
    {
        private readonly IDbContextFactory<SecondMicroserviceDbContext> _secondMicroserviceDbContextFactory;

        public TestEntityCreatedEventInboxConsumer(
            IInboxRepository inboxRepository,
            IDbContextFactory<SecondMicroserviceDbContext> secondMicroserviceDbContextFactory,
            ILogger<TestEntityCreatedEventInboxConsumer> logger)
            : base(inboxRepository, logger)
        {
            _secondMicroserviceDbContextFactory = secondMicroserviceDbContextFactory;
        }

        protected override async Task ConsumeMessage(ProductAddedEvent message, IInboxProcessingSession session, CancellationToken ct)
        {
            using var dbContext = _secondMicroserviceDbContextFactory.CreateDbContext();

            var product = new ProductReplica()
            {
                Name = message.Name,
                OriginalEntityId = message.Id
            };
            dbContext.ReplicaProducts.Add(product);

            await dbContext.SaveChangesAsync();
        }
    }
}
