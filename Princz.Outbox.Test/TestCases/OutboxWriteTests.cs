using Princz.Outbox.EFCore;
using Princz.Outbox.Outbox.BackgroundService;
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

        private async Task TruncateTablesAsync(IDbContextFactory<FirstMicroserviceDbContext> dbFactory)
        {
            using var dbContext = dbFactory.CreateDbContext();
            await dbContext.Database.ExecuteSqlRawAsync("TRUNCATE outbox.outbox_messages CASCADE");
            await dbContext.Database.ExecuteSqlRawAsync("TRUNCATE data.products CASCADE");
        }

        private FirstMicroserviceDbContext CreateDbContextWithOutboxInterceptor()
        {
            var interceptor = new OutboxSaveChangesInterceptor(
                TestDataFactory.JsonOutboxSerializer,
                TimeProvider.System);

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
        public async Task OutboxSaveChangesInterceptor_SyncSaveChanges_WritesPendingMessage()
        {
            // Arrange
            var services = TestDataFactory.BuildServiceProvider(TestDbContextFactory);
            var dbFactory = services.GetRequiredService<IDbContextFactory<FirstMicroserviceDbContext>>();
            await TruncateTablesAsync(dbFactory);

            using var dbContext = CreateDbContextWithOutboxInterceptor();
            dbContext.Products.Add(TestDataFactory.CreateRandomTestEntity());
            OutboxSaveChangesInterceptor.AddPendingMessage(CreatePendingEvent("sync-save"));

            // Act
#pragma warning disable CA1849, S6966 // This regression explicitly verifies synchronous SaveChanges.
            dbContext.SaveChanges();
#pragma warning restore CA1849, S6966

            // Assert
            using var assertContext = dbFactory.CreateDbContext();
            var count = await assertContext.OutboxMessages.CountAsync();
            Assert.Equal(1, count);
        }

        [Fact]
        public async Task OutboxSaveChangesInterceptor_NonGenericOverload_WritesPendingMessage()
        {
            // Arrange
            var services = TestDataFactory.BuildServiceProvider(TestDbContextFactory);
            var dbFactory = services.GetRequiredService<IDbContextFactory<FirstMicroserviceDbContext>>();
            await TruncateTablesAsync(dbFactory);

            using var dbContext = CreateDbContextWithOutboxInterceptor();
            dbContext.Products.Add(TestDataFactory.CreateRandomTestEntity());

            var pendingEvent = CreatePendingEvent("non-generic-overload");
            OutboxSaveChangesInterceptor.AddPendingMessage(typeof(ProductAddedEvent), pendingEvent);

            // Act
            await dbContext.SaveChangesAsync();

            // Assert
            using var assertContext = dbFactory.CreateDbContext();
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
            var dbFactory = services.GetRequiredService<IDbContextFactory<FirstMicroserviceDbContext>>();
            await TruncateTablesAsync(dbFactory);

            const int duplicateProductId = 123456;
            using (var seedContext = dbFactory.CreateDbContext())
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
            using var assertContext = dbFactory.CreateDbContext();
            var count = await assertContext.OutboxMessages.CountAsync();
            Assert.Equal(1, count);
        }
    }
}
