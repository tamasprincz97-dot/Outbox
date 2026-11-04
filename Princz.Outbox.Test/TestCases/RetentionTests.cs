using Princz.Outbox.Outbox.BackgroundService;
using Princz.Outbox.Outbox.Cleanup;
using Princz.Outbox.Outbox.Database;
using Princz.Outbox.Outbox.Options;
using Princz.Outbox.Test.ExampleServices.FirstMicroservice.Entities;
using Princz.Outbox.Test.TestUtils;
using Princz.Outbox.Test.TestUtils.PostgreSql;
using MassTransit.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Princz.Outbox.Test.TestCases
{
    public class RetentionTests : TestDbTestBase
    {
        public RetentionTests(TestDbInDockerFixture testDbInDockerFixture) : base(testDbInDockerFixture)
        {
        }

        [Fact]
        public async Task CleanupService_DeletesProcessedRowsPastRetention_LeavesRecentRows()
        {
            // Arrange
            var sp = TestDataFactory.BuildServiceProvider(TestDbContextFactory);
            var dbService = sp.GetRequiredService<IOutboxDbService<FirstMicroserviceDbContext>>();

            using var setupContext = dbService.CreateDbContext();
            await setupContext.Database.ExecuteSqlRawAsync("TRUNCATE outbox.outbox_messages CASCADE");
            await setupContext.Database.ExecuteSqlRawAsync("TRUNCATE data.products CASCADE");

            // Create 10 messages and process them
            var (_, _) = await TestDataFactory.CreateTestData(dbService, count: 10);

            var harness = sp.GetRequiredService<ITestHarness>();
            await harness.Start();

            using var processorScope = sp.CreateScope();
            var outboxProcessor = processorScope.ServiceProvider.GetRequiredService<OutboxDispatcher>();
            await outboxProcessor.DispatchAsync("retention-test-instance", CancellationToken.None);

            // Insert 5 more messages that remain unprocessed
            var (_, _) = await TestDataFactory.CreateTestData(dbService, count: 5);

            // Backdate ProcessedOnUtc on the first 10 to exceed retention cutoff
            using var backdateContext = dbService.CreateDbContext();
            var cutoff = DateTime.UtcNow.AddDays(-8);
            await backdateContext.Database.ExecuteSqlRawAsync(
                "UPDATE outbox.outbox_messages SET processed_on_utc = {0} WHERE processed_on_utc IS NOT NULL",
                cutoff);

            // Act
            var cleanupOptions = Options.Create(new OutboxOptions
            {
                OutboxProcessorBatchSize = 100,
                OutboxProcessorFrequencySeconds = 60,
                OutboxProcessorMaxParalleism = 1,
                ProcessedRetentionDuration = TimeSpan.FromDays(7),
                FailedRetentionDuration = TimeSpan.FromDays(30),
                InboxRetentionDuration = TimeSpan.FromDays(7),
            });

            var cleanup = new OutboxCleanupService<FirstMicroserviceDbContext>(
                sp.GetRequiredService<IServiceScopeFactory>(),
                cleanupOptions,
                TimeProvider.System,
                NullLogger<OutboxCleanupService<FirstMicroserviceDbContext>>.Instance);

            await cleanup.CleanupAsync(CancellationToken.None);

            // Assert — only 5 unprocessed messages remain
            using var assertContext = dbService.CreateDbContext();
            var remaining = await assertContext.OutboxMessages.CountAsync();
            Assert.Equal(5, remaining);

            var allUnprocessed = await assertContext.OutboxMessages
                .AllAsync(m => m.ProcessedOnUtc == null);
            Assert.True(allUnprocessed);
        }

        [Fact]
        public async Task CleanupService_DeletesInboxRowsPastRetention()
        {
            // Arrange
            var sp = TestDataFactory.BuildServiceProvider(TestDbContextFactory);
            var dbService = sp.GetRequiredService<IOutboxDbService<FirstMicroserviceDbContext>>();

            using var setupContext = dbService.CreateDbContext();
            await setupContext.Database.ExecuteSqlRawAsync("TRUNCATE outbox.inbox_messages");

            var pastCutoff = DateTime.UtcNow.AddDays(-8);
            var recent = DateTime.UtcNow.AddMinutes(-30);

            await setupContext.Database.ExecuteSqlRawAsync(
                "INSERT INTO outbox.inbox_messages (message_id, consumer_type, processed_on_utc) VALUES ({0}, 'TestConsumer', {1})",
                Guid.NewGuid().ToString(), pastCutoff);

            await setupContext.Database.ExecuteSqlRawAsync(
                "INSERT INTO outbox.inbox_messages (message_id, consumer_type, processed_on_utc) VALUES ({0}, 'TestConsumer', {1})",
                Guid.NewGuid().ToString(), recent);

            // Act
            var cleanupOptions = Options.Create(new OutboxOptions
            {
                OutboxProcessorBatchSize = 100,
                OutboxProcessorFrequencySeconds = 60,
                OutboxProcessorMaxParalleism = 1,
                ProcessedRetentionDuration = TimeSpan.FromDays(7),
                FailedRetentionDuration = TimeSpan.FromDays(30),
                InboxRetentionDuration = TimeSpan.FromDays(7),
            });

            var cleanup = new OutboxCleanupService<FirstMicroserviceDbContext>(
                sp.GetRequiredService<IServiceScopeFactory>(),
                cleanupOptions,
                TimeProvider.System,
                NullLogger<OutboxCleanupService<FirstMicroserviceDbContext>>.Instance);

            await cleanup.CleanupAsync(CancellationToken.None);

            // Assert — only 1 inbox_messages row remains (the recent one)
            using var assertContext = dbService.CreateDbContext();
            var remaining = await assertContext.InboxMessages.CountAsync();
            Assert.Equal(1, remaining);
        }
    }
}
