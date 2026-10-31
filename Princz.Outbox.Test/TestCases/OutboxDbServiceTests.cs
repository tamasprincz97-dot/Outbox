using Princz.Outbox.Outbox.Database;
using Princz.Outbox.Serialization;
using Princz.Outbox.Test.ExampleServices.FirstMicroservice.Entities;
using Princz.Outbox.Test.ExampleServices.IntegrationEvents;
using Princz.Outbox.Test.TestUtils;
using Princz.Outbox.Test.TestUtils.PostgreSql;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Princz.Outbox.Test.TestCases
{
    public class OutboxDbServiceTests : TestDbTestBase
    {
        public OutboxDbServiceTests(TestDbInDockerFixture testDbInDockerFixture) : base(testDbInDockerFixture)
        {
        }

        [Fact]
        public void DependecyInjection_Should_Work()
        {
            // Arrange
            var services = TestDataFactory.BuildServiceProvider(TestDbContextFactory);

            // Act
            var dbService = services.GetRequiredService<IOutboxDbService<FirstMicroserviceDbContext>>();

            // Assert
            Assert.NotNull(dbService);
        }

        [Fact]
        public async Task DbService_Should_CreateOutboxMessages()
        {
            // Arrange
            var services = TestDataFactory.BuildServiceProvider(TestDbContextFactory);
            var dbService = services.GetRequiredService<IOutboxDbService<FirstMicroserviceDbContext>>();
            var serializer = services.GetRequiredService<IOutboxSerializer>();
            var testEntity = TestDataFactory.CreateRandomTestEntity();

            // Act
            using var dbContext = dbService.CreateDbContext();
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
            Assert.Equivalent(testEntityIntegrationEvent, deserializedIntegrationEvent);
        }

        [Fact]
        public async Task DbService_Rollback_ShouldDeleteOutboxMessages()
        {
            // Arrange
            var services = TestDataFactory.BuildServiceProvider(TestDbContextFactory);
            var dbService = services.GetRequiredService<IOutboxDbService<FirstMicroserviceDbContext>>();
            var testEntity = TestDataFactory.CreateRandomTestEntity();
            var testEntityIntegrationEvent = TestDataFactory.CreateTestEntityCreatedEvent(testEntity);

            // Act
            using var dbContext = dbService.CreateDbContext();
            using var transaction = await dbContext.Database.BeginTransactionAsync();
            dbContext.Products.Add(testEntity);

            // Save entity to populate ID by database
            await dbContext.SaveChangesAsync();

            var outboxMessage = dbService.AddOutboxMessage(dbContext, testEntityIntegrationEvent);
            await dbContext.SaveChangesAsync();

            await transaction.RollbackAsync();

            // Assert
            using var testDbContext = dbService.CreateDbContext();

            var savedTestEntity = await testDbContext.Products.FirstOrDefaultAsync(x => x.Id == testEntity.Id);
            Assert.Null(savedTestEntity);

            var integrationEvent = await testDbContext.OutboxMessages.FirstOrDefaultAsync(x => x.Id == outboxMessage.Id);
            Assert.Null(integrationEvent);
        }
    }
}