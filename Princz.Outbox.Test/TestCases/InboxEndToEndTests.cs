using Princz.Outbox.Inbox;
using Princz.Outbox.Inbox.Repository;
using Princz.Outbox.Outbox.BackgroundService;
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
        public InboxEndToEndTests(TestDbInDockerFixture fixture) : base(fixture)
        {
        }

        private sealed class E2EInboxConsumer(
            IInboxRepository inboxRepository,
            ILogger<InboxConsumer<ProductAddedEvent>> logger)
            : InboxConsumer<ProductAddedEvent>(inboxRepository, logger)
        {
            public static readonly List<int> ReceivedIds = new();
            public static void Reset() { lock (ReceivedIds) ReceivedIds.Clear(); }
            protected override Task ConsumeMessage(ProductAddedEvent message, IInboxProcessingSession session, CancellationToken ct)
            {
                lock (ReceivedIds) ReceivedIds.Add(message.Id);
                return Task.CompletedTask;
            }
        }

        [Fact]
        public async Task InboxConsumer_EndToEnd_ThroughMassTransitHarness()
        {
            // Arrange
            await using var sp = BuildInboxServiceProvider(cfg => cfg.AddConsumer<E2EInboxConsumer>());

            E2EInboxConsumer.Reset();

            var dbFactory = sp.GetRequiredService<IDbContextFactory<FirstMicroserviceDbContext>>();

            using var setupContext = dbFactory.CreateDbContext();
            await setupContext.Database.ExecuteSqlRawAsync(TestLayout.Tables.Truncate);
            await setupContext.Database.ExecuteSqlRawAsync("TRUNCATE outbox.inbox_messages");
            await setupContext.Database.ExecuteSqlRawAsync("TRUNCATE data.products");

            var (entities, events) = await TestDataFactory.CreateTestData(dbFactory, count: 3);
            _ = entities; // suppress unused warning

            var harness = sp.GetRequiredService<ITestHarness>();
            await harness.Start();

            try
            {
                // Act — dispatch acquired messages to MassTransit
                using var scope = sp.CreateScope();
                var outboxProcessor = scope.ServiceProvider.GetRequiredService<OutboxDispatcher>();
                var publishedCount = await outboxProcessor.DispatchAsync(CancellationToken.None);

                Assert.Equal(3, publishedCount.Acknowledged);

                // Wait until the consumer has finished each message.
                var consumer = harness.GetConsumerHarness<E2EInboxConsumer>();
                foreach (var e in events)
                    Assert.True(await consumer.Consumed.Any<ProductAddedEvent>(x => x.Context.Message.Id == e.Id));

                // Assert — all 3 messages received exactly once by E2EInboxConsumer
                int receivedCount;
                lock (E2EInboxConsumer.ReceivedIds)
                {
                    receivedCount = E2EInboxConsumer.ReceivedIds.Count;
                }
                Assert.Equal(3, receivedCount);

                // All 3 outbox messages must have ProcessedOnUtc set
                using var assertContext = dbFactory.CreateDbContext();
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
