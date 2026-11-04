using Princz.Outbox.Outbox.BackgroundService;
using Princz.Outbox.Outbox.Database;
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
            var dbService = services.GetRequiredService<IOutboxDbService<FirstMicroserviceDbContext>>();
            var serializer = services.GetRequiredService<IOutboxSerializer>();
            using var dbContext = dbService.CreateDbContext();
            await dbContext.Database.ExecuteSqlRawAsync("TRUNCATE outbox.outbox_messages");
            await dbContext.Database.ExecuteSqlRawAsync("TRUNCATE data.products");

            var testEntity = TestDataFactory.CreateRandomTestEntity();


            // Act
            using var transaction = await dbContext.Database.BeginTransactionAsync();
            dbContext.Products.Add(testEntity);

            // Save entity to populate ID by database
            await dbContext.SaveChangesAsync();
            var testEntityIntegrationEvent = TestDataFactory.CreateTestEntityCreatedEvent(testEntity);
            var outboxMessage = dbService.AddOutboxMessage(dbContext, testEntityIntegrationEvent);
            await dbContext.SaveChangesAsync();
            await transaction.CommitAsync();

            // Assert
            using var testDbContext = dbService.CreateDbContext();

            var savedTestEntity = await testDbContext.Products.SingleOrDefaultAsync(x => x.Id == testEntity.Id);
            Assert.NotNull(savedTestEntity);
            Assert.Equivalent(testEntity, savedTestEntity);

            var integrationEvent = await testDbContext.OutboxMessages.SingleOrDefaultAsync();
            Assert.NotNull(integrationEvent);
            var deserializedIntegrationEvent = serializer.Deserialize(integrationEvent!.Content, typeof(ProductAddedEvent));

            Assert.NotNull(deserializedIntegrationEvent);
            Assert.Equivalent(testEntity, savedTestEntity);
            Assert.Equivalent(deserializedIntegrationEvent, testEntityIntegrationEvent);
        }

        [Fact]
        public async Task OutboxProcessor_Should_QueryUnprocessedOutboxMessages()
        {
            // Arrange
            var services = TestDataFactory.BuildServiceProvider(TestDbContextFactory);
            var dbService = services.GetRequiredService<IOutboxDbService<FirstMicroserviceDbContext>>();
            using var dbContext = dbService.CreateDbContext();
            await dbContext.Database.ExecuteSqlRawAsync("TRUNCATE outbox.outbox_messages");
            await dbContext.Database.ExecuteSqlRawAsync("TRUNCATE data.products");
            var (entities, events) = await TestDataFactory.CreateTestData(dbService, count: 100);

            // Act
            using var messages = await OutboxDbMethods.QueryUnprocessedOutboxMessages(dbContext, 100, CancellationToken.None);
            var messagesArray = messages.GetArrayWithActualContent();

            Assert.Equal(100, messagesArray.Count);
        }

        [Fact]
        public async Task OutboxProcessor_Should_QueryDistinctMessagesInParallel()
        {
            // Arrange
            var services = TestDataFactory.BuildServiceProvider(TestDbContextFactory);
            var dbService = services.GetRequiredService<IOutboxDbService<FirstMicroserviceDbContext>>();
            using var dbContext = dbService.CreateDbContext();
            await dbContext.Database.ExecuteSqlRawAsync("TRUNCATE outbox.outbox_messages");
            await dbContext.Database.ExecuteSqlRawAsync("TRUNCATE data.products");
            var (entities, events) = await TestDataFactory.CreateTestData(dbService, count: 100);

            // Act
            using var dbContext1 = dbService.CreateDbContext();
            // We need to use separate transactions for 'SELECT FOR UPDATE SKIP LOCKED' to work properly
            await using var transaction1 = await dbContext1.Database.BeginTransactionAsync();
            var task1 = OutboxDbMethods.QueryUnprocessedOutboxMessages(dbContext1, batchSize: 50, CancellationToken.None);
            using var dbContext2 = dbService.CreateDbContext();
            await using var transaction2 = await dbContext2.Database.BeginTransactionAsync();
            var task2 = OutboxDbMethods.QueryUnprocessedOutboxMessages(dbContext2, batchSize: 50, CancellationToken.None);

            // Simulate mulitple processes querying messages
            await Task.WhenAll(task1, task2);
            await transaction1.CommitAsync();
            await transaction2.CommitAsync();
            using var messages1 = await task1;
            using var messages2 = await task2;

            var messagesArray1 = messages1.GetArrayWithActualContent();
            var messagesArray2 = messages2.GetArrayWithActualContent();

            // Assert
            Assert.Equal(50, messagesArray1.Count);
            Assert.Equal(50, messagesArray2.Count);

            var idList1 = messagesArray1.Select(x => x.Id).ToList();
            var idList2 = messagesArray2.Select(x => x.Id).ToList();

            Assert.Empty(idList1.Intersect(idList2).ToList());
        }

        [Theory]
        [InlineData(1)]
        [InlineData(10)]
        [InlineData(100)]
        public async Task OutboxProcessor_Should_PublishUnprocessedOutboxMessages(int eventCount)
        {
            // Arrange
            var services = TestDataFactory.BuildServiceProvider(TestDbContextFactory);
            var dbService = services.GetRequiredService<IOutboxDbService<FirstMicroserviceDbContext>>();
            using var dbContext = dbService.CreateDbContext();
            await dbContext.Database.ExecuteSqlRawAsync("TRUNCATE outbox.outbox_messages");
            await dbContext.Database.ExecuteSqlRawAsync("TRUNCATE data.products");
            var (entities, events) = await TestDataFactory.CreateTestData(dbService, count: eventCount);
            var harness = services.GetRequiredService<ITestHarness>();
            await harness.Start();
            var consumerHarness = harness.GetConsumerHarness<LogProductAddedEventConsumer>();

            // Act — Execute drives the full lease-based dispatch cycle
            using var scope = services.CreateScope();
            var outboxProcessor = scope.ServiceProvider.GetRequiredService<OutboxDispatcher>();
            var processedCount = await outboxProcessor.DispatchAsync("test-instance", CancellationToken.None);

            // Assert
            Assert.Equal(eventCount, processedCount.Published);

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
            var dbService = services.GetRequiredService<IOutboxDbService<FirstMicroserviceDbContext>>();
            using var setupContext = dbService.CreateDbContext();
            await setupContext.Database.ExecuteSqlRawAsync("TRUNCATE outbox.outbox_messages");
            await setupContext.Database.ExecuteSqlRawAsync("TRUNCATE data.products");
            var (entities, events) = await TestDataFactory.CreateTestData(dbService, count: eventCount);
            var harness = services.GetRequiredService<ITestHarness>();
            await harness.Start();

            // Act — Execute drives acquire → publish → mark-processed in one call
            using var scope = services.CreateScope();
            var outboxProcessor = scope.ServiceProvider.GetRequiredService<OutboxDispatcher>();
            await outboxProcessor.DispatchAsync("test-instance", CancellationToken.None);

            // Assert — all messages must have ProcessedOnUtc set
            using var testDbContext = dbService.CreateDbContext();
            var messagesInDb = await testDbContext.OutboxMessages.ToListAsync();
            Assert.Equal(eventCount, messagesInDb.Count);
            Assert.True(messagesInDb.All(x => x.ProcessedOnUtc != null));
        }
    }
}
