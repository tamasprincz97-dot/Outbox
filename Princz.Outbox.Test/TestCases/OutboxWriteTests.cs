using Princz.Outbox.EFCore;
using Princz.Outbox.Outbox.BackgroundService;
using Princz.Outbox.Outbox.Database;
using Princz.Outbox.Outbox.OutboxMessage.GenerateOutboxMessageId;
using Princz.Outbox.Test.ExampleServices.FirstMicroservice.Entities;
using Princz.Outbox.Test.ExampleServices.IntegrationEvents;
using Princz.Outbox.Test.TestUtils;
using Princz.Outbox.Test.TestUtils.PostgreSql;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Princz.Outbox.Test.TestCases
{
    public class OutboxWriteTests : TestDbTestBase
    {
        public OutboxWriteTests(TestDbInDockerFixture testDbInDockerFixture) : base(testDbInDockerFixture)
        {
        }

        private async Task TruncateTablesAsync(IOutboxDbService<FirstMicroserviceDbContext> dbService)
        {
            using var dbContext = dbService.CreateDbContext();
            await dbContext.Database.ExecuteSqlRawAsync("TRUNCATE outbox.outbox_messages CASCADE");
            await dbContext.Database.ExecuteSqlRawAsync("TRUNCATE data.products CASCADE");
        }

        private FirstMicroserviceDbContext CreateDbContextWithOutboxInterceptor()
        {
            var interceptor = new OutboxSaveChangesInterceptor(
                TestDataFactory.JsonOutboxSerializer,
                TimeProvider.System,
                new CysharpUlidMessageIdGenerator());

            var options = new DbContextOptionsBuilder<FirstMicroserviceDbContext>()
                .UseNpgsql($"{TestDbContextFactory.ConnectionString};Application Name=UnitTest.OutboxSaveChangesInterceptor")
                .AddInterceptors(interceptor)
                .Options;

            return new FirstMicroserviceDbContext(options);
        }

        private static ProductAddedEvent CreatePendingEvent(string name)
        {
            return new ProductAddedEvent
            {
                Id = Random.Shared.Next(1, int.MaxValue),
                Name = name,
                CreationDate = DateTime.UtcNow,
                OutboxMessageId = Guid.NewGuid(),
            };
        }

        [Fact]
        public async Task AddOutboxMessage_MoreThan16Messages_DoesNotThrow()
        {
            // Arrange
            var services = TestDataFactory.BuildServiceProvider(TestDbContextFactory);
            var dbService = services.GetRequiredService<IOutboxDbService<FirstMicroserviceDbContext>>();
            await TruncateTablesAsync(dbService);

            // Act
            using var dbContext = dbService.CreateDbContext();
            using var tx = await dbContext.Database.BeginTransactionAsync();

            for (int i = 0; i < 20; i++)
            {
                var entity = TestDataFactory.CreateRandomTestEntity();
                var evt = TestDataFactory.CreateTestEntityCreatedEvent(entity);
                dbService.AddOutboxMessage(dbContext, evt);
            }

            await dbContext.SaveChangesAsync();
            await tx.CommitAsync();

            // Assert
            var count = await dbContext.OutboxMessages.CountAsync();
            Assert.Equal(20, count);
        }

        [Fact]
        public async Task AddOutboxMessage_ExactlyOneMessage_DoesNotThrow()
        {
            // Arrange
            var services = TestDataFactory.BuildServiceProvider(TestDbContextFactory);
            var dbService = services.GetRequiredService<IOutboxDbService<FirstMicroserviceDbContext>>();
            await TruncateTablesAsync(dbService);

            // Act
            using var dbContext = dbService.CreateDbContext();
            using var tx = await dbContext.Database.BeginTransactionAsync();

            var entity = TestDataFactory.CreateRandomTestEntity();
            var evt = TestDataFactory.CreateTestEntityCreatedEvent(entity);
            dbService.AddOutboxMessage(dbContext, evt);

            await dbContext.SaveChangesAsync();
            await tx.CommitAsync();

            // Assert
            var count = await dbContext.OutboxMessages.CountAsync();
            Assert.Equal(1, count);
        }

        [Fact]
        public async Task OutboxSaveChangesInterceptor_SyncSaveChanges_WritesPendingMessage()
        {
            // Arrange
            var services = TestDataFactory.BuildServiceProvider(TestDbContextFactory);
            var dbService = services.GetRequiredService<IOutboxDbService<FirstMicroserviceDbContext>>();
            await TruncateTablesAsync(dbService);

            using var dbContext = CreateDbContextWithOutboxInterceptor();
            dbContext.Products.Add(TestDataFactory.CreateRandomTestEntity());
            OutboxSaveChangesInterceptor.AddPendingMessage(CreatePendingEvent("sync-save"));

            // Act
#pragma warning disable CA1849, S6966 // This regression explicitly verifies synchronous SaveChanges.
            dbContext.SaveChanges();
#pragma warning restore CA1849, S6966

            // Assert
            using var assertContext = dbService.CreateDbContext();
            var count = await assertContext.OutboxMessages.CountAsync();
            Assert.Equal(1, count);
        }

        [Fact]
        public async Task OutboxSaveChangesInterceptor_NonGenericOverload_WritesPendingMessage()
        {
            // Arrange
            var services = TestDataFactory.BuildServiceProvider(TestDbContextFactory);
            var dbService = services.GetRequiredService<IOutboxDbService<FirstMicroserviceDbContext>>();
            await TruncateTablesAsync(dbService);

            using var dbContext = CreateDbContextWithOutboxInterceptor();
            dbContext.Products.Add(TestDataFactory.CreateRandomTestEntity());

            var pendingEvent = CreatePendingEvent("non-generic-overload");
            OutboxSaveChangesInterceptor.AddPendingMessage(typeof(ProductAddedEvent), pendingEvent);

            // Act
            await dbContext.SaveChangesAsync();

            // Assert
            using var assertContext = dbService.CreateDbContext();
            var count = await assertContext.OutboxMessages.CountAsync();
            Assert.Equal(1, count);
        }

        [Fact]
        public void OutboxSaveChangesInterceptor_NonGenericOverload_NonOutboxEvent_Throws()
        {
            // Arrange
            var notAnOutboxEvent = new object();

            // Act / Assert
            var ex = Assert.Throws<ArgumentException>(
                () => OutboxSaveChangesInterceptor.AddPendingMessage(typeof(object), notAnOutboxEvent));
            Assert.Equal("message", ex.ParamName);
        }

        [Fact]
        public async Task OutboxSaveChangesInterceptor_FailedSave_RetainsPendingMessageForRetry()
        {
            // Arrange
            var services = TestDataFactory.BuildServiceProvider(TestDbContextFactory);
            var dbService = services.GetRequiredService<IOutboxDbService<FirstMicroserviceDbContext>>();
            await TruncateTablesAsync(dbService);

            const int duplicateProductId = 123456;
            using (var seedContext = dbService.CreateDbContext())
            {
                seedContext.Products.Add(new Product { Id = duplicateProductId, Name = "existing" });
                await seedContext.SaveChangesAsync();
            }

            var pendingEvent = CreatePendingEvent("failed-save-retry");

            using (var failingContext = CreateDbContextWithOutboxInterceptor())
            {
                failingContext.Products.Add(new Product { Id = duplicateProductId, Name = "duplicate" });
                OutboxSaveChangesInterceptor.AddPendingMessage(pendingEvent);

                await Assert.ThrowsAsync<DbUpdateException>(() => failingContext.SaveChangesAsync());
            }

            // Act
            using (var retryContext = CreateDbContextWithOutboxInterceptor())
            {
                retryContext.Products.Add(TestDataFactory.CreateRandomTestEntity());
                await retryContext.SaveChangesAsync();
            }

            // Assert
            using var assertContext = dbService.CreateDbContext();
            var count = await assertContext.OutboxMessages.CountAsync();
            Assert.Equal(1, count);
        }
    }
}
