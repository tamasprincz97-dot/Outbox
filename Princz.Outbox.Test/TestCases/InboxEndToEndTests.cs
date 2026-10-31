using Princz.Outbox.Inbox;
using Princz.Outbox.Inbox.Repository;
using Princz.Outbox.Outbox.BackgroundService;
using Princz.Outbox.Outbox.Database;
using Princz.Outbox.Test.ExampleServices.FirstMicroservice.Entities;
using Princz.Outbox.Test.ExampleServices.IntegrationEvents;
using Princz.Outbox.Test.TestUtils;
using Princz.Outbox.Test.TestUtils.PostgreSql;
using MassTransit;
using MassTransit.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Princz.Outbox.Test.TestCases
{
    public class InboxEndToEndTests : InboxDurableTestBase
    {
        public InboxEndToEndTests(CombinedDbRedisFixture fixture) : base(fixture)
        {
        }

        private sealed class E2EInboxConsumer(
            IInboxService inboxService,
            IInboxRepository inboxRepository,
            ILogger<InboxConsumer<ProductAddedEvent>> logger)
            : InboxConsumer<ProductAddedEvent>(inboxService, inboxRepository, logger)
        {
            public static readonly List<int> ReceivedIds = new();
            public static void Reset() { lock (ReceivedIds) ReceivedIds.Clear(); }
            protected override Task ConsumeMessage(ProductAddedEvent message)
            {
                lock (ReceivedIds) ReceivedIds.Add(message.Id);
                return Task.CompletedTask;
            }
        }

        [Fact]
        public async Task InboxConsumer_EndToEnd_ThroughMassTransitHarness()
        {
            // Arrange
            var sp = BuildInboxServiceProvider(cfg => cfg.AddConsumer<E2EInboxConsumer>());

            E2EInboxConsumer.Reset();

            var dbService = sp.GetRequiredService<IOutboxDbService<FirstMicroserviceDbContext>>();

            using var setupContext = dbService.CreateDbContext();
            await setupContext.Database.ExecuteSqlRawAsync("TRUNCATE outbox.outbox_messages CASCADE");
            await setupContext.Database.ExecuteSqlRawAsync("TRUNCATE outbox.inbox_messages");
            await setupContext.Database.ExecuteSqlRawAsync("TRUNCATE data.products");

            var (entities, events) = await TestDataFactory.CreateTestData(dbService, count: 3);
            _ = entities; // suppress unused warning

            var harness = sp.GetRequiredService<ITestHarness>();
            await harness.Start();

            try
            {
                // Act — run OutboxProcessor to acquire leases and publish to MassTransit
                using var scope = sp.CreateScope();
                var outboxProcessor = scope.ServiceProvider.GetRequiredService<OutboxProcessor>();
                var publishedCount = await outboxProcessor.Execute("e2e-instance", CancellationToken.None);

                Assert.Equal(3, publishedCount);

                // Wait for all consumers to finish processing
                await harness.InactivityTask;

                // Assert — all 3 messages received exactly once by E2EInboxConsumer
                int receivedCount;
                lock (E2EInboxConsumer.ReceivedIds)
                {
                    receivedCount = E2EInboxConsumer.ReceivedIds.Count;
                }
                Assert.Equal(3, receivedCount);

                // All 3 outbox messages must have ProcessedOnUtc set
                using var assertContext = dbService.CreateDbContext();
                var outboxMessages = await assertContext.OutboxMessages.ToListAsync();
                Assert.Equal(3, outboxMessages.Count);
                Assert.True(outboxMessages.All(m => m.ProcessedOnUtc != null),
                    "All outbox messages should have ProcessedOnUtc set after processing.");

                // inbox_messages table must have 3 dedup rows
                var inboxRows = await assertContext.InboxMessages.ToListAsync();
                Assert.Equal(3, inboxRows.Count);
            }
            finally
            {
                await harness.Stop();
            }
        }
    }
}
