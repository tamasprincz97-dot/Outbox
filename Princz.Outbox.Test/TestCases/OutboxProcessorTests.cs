using Princz.Outbox.Outbox.BackgroundService;
using Princz.Outbox.Outbox.UnitOfWork.EFCore;
using Princz.Outbox.Serialization;
using Princz.Outbox.Test.ExampleServices.FirstMicroservice.Entities;
using Princz.Outbox.Test.ExampleServices.IntegrationEvents;
using Princz.Outbox.Test.ExampleServices.SecondMicroservice.Consumers;
using Princz.Outbox.Test.TestUtils;
using Princz.Outbox.Test.TestUtils.PostgreSql;
using MassTransit.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Princz.Outbox.Test.TestCases
{
    public class OutboxProcessorTests : TestDbTestBase
    {
        public OutboxProcessorTests(TestDbInDockerFixture testDbInDockerFixture) : base(testDbInDockerFixture)
        {
        }

        [Fact]
        public async Task OutboxProcessor_Should_ProcessOutboxMessages()
        {
            // Arrange
            var services = TestDataFactory.BuildServiceProvider(TestDbContextFactory);
            var dbFactory = services.GetRequiredService<IDbContextFactory<FirstMicroserviceDbContext>>();
            var serializer = services.GetRequiredService<IOutboxSerializer>();
            using var dbContext = dbFactory.CreateDbContext();
            await dbContext.Database.ExecuteSqlRawAsync(TestLayout.Tables.Truncate);
            await dbContext.Database.ExecuteSqlRawAsync("TRUNCATE data.products");

            var testEntity = TestDataFactory.CreateRandomTestEntity();


            // Act
            using var transaction = await dbContext.Database.BeginTransactionAsync();
            dbContext.Products.Add(testEntity);

            // Save entity to populate ID by database
            await dbContext.SaveChangesAsync();
            var testEntityIntegrationEvent = TestDataFactory.CreateTestEntityCreatedEvent(testEntity);
            // The unit of work saves the outbox row on this context and commits the transaction.
            await using (var unitOfWork = new EFCoreOutboxUnitOfWork<FirstMicroserviceDbContext>(dbContext, transaction, serializer, TimeProvider.System))
            {
                unitOfWork.AddOutboxMessage(testEntityIntegrationEvent);
                await unitOfWork.CommitAsync();
            }

            // Assert
            using var testDbContext = dbFactory.CreateDbContext();

            var savedTestEntity = await testDbContext.Products.SingleOrDefaultAsync(x => x.Id == testEntity.Id);
            Assert.NotNull(savedTestEntity);
            Assert.Equivalent(testEntity, savedTestEntity);

            var integrationEvent = await testDbContext.OutboxMessages.SingleOrDefaultAsync();
            Assert.NotNull(integrationEvent);
            var deserializedIntegrationEvent = serializer.Deserialize(integrationEvent!.Content, typeof(ProductAddedEvent),
                integrationEvent.ContentFormat, integrationEvent.ContentEncoding);
            Assert.Equal(serializer.Format, integrationEvent.ContentFormat);

            Assert.NotNull(deserializedIntegrationEvent);
            Assert.Equivalent(testEntity, savedTestEntity);
            Assert.Equivalent(deserializedIntegrationEvent, testEntityIntegrationEvent);
        }

        [Theory]
        [InlineData(1)]
        [InlineData(10)]
        [InlineData(100)]
        public async Task OutboxProcessor_Should_PublishUnprocessedOutboxMessages(int eventCount)
        {
            // Arrange
            var services = TestDataFactory.BuildServiceProvider(TestDbContextFactory);
            var dbFactory = services.GetRequiredService<IDbContextFactory<FirstMicroserviceDbContext>>();
            using var dbContext = dbFactory.CreateDbContext();
            await dbContext.Database.ExecuteSqlRawAsync(TestLayout.Tables.Truncate);
            await dbContext.Database.ExecuteSqlRawAsync("TRUNCATE data.products");
            var (entities, events) = await TestDataFactory.CreateTestData(dbFactory, count: eventCount);
            var harness = services.GetRequiredService<ITestHarness>();
            await harness.Start();
            var consumerHarness = harness.GetConsumerHarness<LogProductAddedEventConsumer>();

            // Act â€” Execute drives the full lease-based dispatch cycle
            using var scope = services.CreateScope();
            var outboxProcessor = scope.ServiceProvider.GetRequiredService<OutboxDispatcher>();
            var processedCount = await outboxProcessor.DispatchAsync(CancellationToken.None);

            // Assert
            Assert.Equal(eventCount, processedCount.Acknowledged);

            var sentEvents = new List<ProductAddedEvent>();
            await foreach (var item in harness.Published.SelectAsync<ProductAddedEvent>())
            {
                sentEvents.Add(item.Context.Message);
            }

            var consumedEvents = new List<ProductAddedEvent>();
            await foreach (var item in consumerHarness.Consumed.SelectAsync<ProductAddedEvent>())
            {
                consumedEvents.Add(item.Context.Message);
            }

            Assert.Equal(eventCount, sentEvents.Count);
            Assert.Equal(eventCount, consumedEvents.Count);

            foreach (var createdEvent in events)
            {
                var sentEvent = sentEvents.SingleOrDefault(x => x.Id == createdEvent.Id);
                Assert.NotNull(sentEvent);
                Assert.Equivalent(createdEvent, sentEvent);

                var consumedEvent = consumedEvents.SingleOrDefault(x => x.Id == createdEvent.Id);
                Assert.NotNull(consumedEvent);
                Assert.Equivalent(createdEvent, consumedEvent);
            }
        }

        [Theory]
        [InlineData(1)]
        [InlineData(10)]
        [InlineData(100)]
        public async Task OutboxProcessor_Should_UpdatePublishedOutboxMessagesState(int eventCount)
        {
            // Arrange
            var services = TestDataFactory.BuildServiceProvider(TestDbContextFactory);
            var dbFactory = services.GetRequiredService<IDbContextFactory<FirstMicroserviceDbContext>>();
            using var setupContext = dbFactory.CreateDbContext();
            await setupContext.Database.ExecuteSqlRawAsync(TestLayout.Tables.Truncate);
            await setupContext.Database.ExecuteSqlRawAsync("TRUNCATE data.products");
            var (entities, events) = await TestDataFactory.CreateTestData(dbFactory, count: eventCount);
            var harness = services.GetRequiredService<ITestHarness>();
            await harness.Start();

            // Act â€” Execute drives acquire â†’ publish â†’ mark-processed in one call
            using var scope = services.CreateScope();
            var outboxProcessor = scope.ServiceProvider.GetRequiredService<OutboxDispatcher>();
            await outboxProcessor.DispatchAsync(CancellationToken.None);

            // Assert â€” all messages must have ProcessedOnUtc set
            using var testDbContext = dbFactory.CreateDbContext();
            var messagesInDb = await testDbContext.OutboxMessages.ToListAsync();
            Assert.Equal(eventCount, messagesInDb.Count);
            Assert.True(messagesInDb.All(x => x.ProcessedOnUtc != null));
        }
    }
}
