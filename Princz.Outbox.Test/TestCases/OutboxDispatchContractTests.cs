using Princz.Outbox.Outbox.BackgroundService;
using Princz.Outbox.Outbox.Database;
using Princz.Outbox.Outbox.Options;
using Princz.Outbox.Outbox.Storage;
using Npgsql;
using Princz.Outbox.Serialization;
using Princz.Outbox.Test.ExampleServices.FirstMicroservice.Entities;
using Princz.Outbox.Test.ExampleServices.IntegrationEvents;
using Princz.Outbox.Test.TestUtils;
using Princz.Outbox.Test.TestUtils.PostgreSql;
using MassTransit;
using MassTransit.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Princz.Outbox.Test.TestCases
{
    public class OutboxDispatchContractTests : TestDbTestBase
    {
        public OutboxDispatchContractTests(TestDbInDockerFixture testDbInDockerFixture)
            : base(testDbInDockerFixture)
        {
        }

        /// <summary>
        /// T4 — A message that always fails publishing exhausts its retry budget and is dead-lettered.
        /// After MaxRetries+1 Execute calls the message must have FailedPermanentlyOnUtc set and
        /// ProcessedOnUtc still null.
        /// </summary>
        [Fact]
        public async Task PoisonMessage_ExhaustsRetries_IsDeadLettered()
        {
            // Arrange
            var services = TestDataFactory.BuildServiceProvider(TestDbContextFactory);
            var dbService = services.GetRequiredService<IOutboxDbService<FirstMicroserviceDbContext>>();
            using var dbContext = dbService.CreateDbContext();

            await dbContext.Database.ExecuteSqlRawAsync("TRUNCATE outbox.outbox_messages CASCADE");
            await dbContext.Database.ExecuteSqlRawAsync("TRUNCATE data.products");

            await TestDataFactory.CreateTestData(dbService, count: 1);

            var options = Options.Create(new OutboxOptions
            {
                OutboxProcessorBatchSize = 10,
                OutboxProcessorFrequencySeconds = 60,
                OutboxProcessorMaxParalleism = 1,
                LeaseDuration = TimeSpan.FromSeconds(30),
                RetryIntervals = [TimeSpan.FromMilliseconds(1), TimeSpan.FromMilliseconds(1)],
                // MaxRetries == 2
            });

            await using var store = CreateStore();
            var proc = new OutboxDispatcher(store, new AlwaysFailingPublisher(), options,
                NullLogger<OutboxDispatcher>.Instance);

            var ct = CancellationToken.None;
            int totalIterations = options.Value.MaxRetries + 1; // 3 iterations to exhaust 2 retries

            // Act — each iteration: force next_retry_at to the past so the row is acquirable,
            // then run Execute; repeat until retry budget is exhausted.
            for (int i = 0; i < totalIterations; i++)
            {
                // Make sure any NextRetryAt guard is in the past before each Execute
                await dbContext.Database.ExecuteSqlRawAsync(
                    "UPDATE outbox.outbox_messages SET next_retry_at = NOW() - INTERVAL '1 second' WHERE next_retry_at IS NOT NULL");

                await proc.DispatchAsync("test-poison", ct);

                // Clear the EF tracking cache so the next Execute sees fresh DB state
                dbContext.ChangeTracker.Clear();

                // A tiny delay so the 1 ms retry interval truly elapses
                await Task.Delay(TimeSpan.FromMilliseconds(10), ct);
            }

            // Assert — re-query with a fresh context for clean state
            using var verifyContext = dbService.CreateDbContext();
            var message = await verifyContext.OutboxMessages.SingleAsync(ct);

            Assert.NotNull(message.FailedPermanentlyOnUtc);
            Assert.Null(message.ProcessedOnUtc);
        }

        /// <summary>
        /// T5 — Two processor instances running concurrently must publish each message exactly once.
        /// No double-publish is expected thanks to SELECT FOR UPDATE SKIP LOCKED.
        /// </summary>
        [Fact]
        public async Task MultiInstanceProcessor_NoDoublePublish()
        {
            // Arrange
            var services = TestDataFactory.BuildServiceProvider(TestDbContextFactory);
            var dbService = services.GetRequiredService<IOutboxDbService<FirstMicroserviceDbContext>>();
            using var setupContext = dbService.CreateDbContext();

            await setupContext.Database.ExecuteSqlRawAsync("TRUNCATE outbox.outbox_messages CASCADE");
            await setupContext.Database.ExecuteSqlRawAsync("TRUNCATE data.products");

            await TestDataFactory.CreateTestData(dbService, count: 20);

            var harness = services.GetRequiredService<ITestHarness>();
            await harness.Start();

            try
            {
                // Act — two scopes, two processor instances running concurrently
                using var scope1 = services.CreateScope();
                using var scope2 = services.CreateScope();

                var proc1 = scope1.ServiceProvider.GetRequiredService<OutboxDispatcher>();
                var proc2 = scope2.ServiceProvider.GetRequiredService<OutboxDispatcher>();

                var ct = CancellationToken.None;
                await Task.WhenAll(
                    proc1.DispatchAsync("inst-1", ct).AsTask(),
                    proc2.DispatchAsync("inst-2", ct).AsTask());

                // Assert — exactly 20 publishes, no duplicates
                var publishedCount = harness.Published.Count();
                Assert.Equal(20, publishedCount);

                // Verify all rows have been marked processed
                using var verifyContext = dbService.CreateDbContext();
                var messages = await verifyContext.OutboxMessages.ToListAsync(ct);
                Assert.Equal(20, messages.Count);
                Assert.True(messages.All(m => m.ProcessedOnUtc != null),
                    "Every outbox message must have ProcessedOnUtc set after successful publish.");
            }
            finally
            {
                await harness.Stop();
            }
        }

        /// <summary>
        /// T7 — With BatchSize=1 the processor must always pick the oldest (lowest OccurredOnUtc) message,
        /// proving FIFO ordering is honoured by the SQL ORDER BY occurred_on_utc clause.
        /// </summary>
        [Fact]
        public async Task Execute_DoesNotPublishPreviouslyLeasedRowsOwnedBySameInstance()
        {
            // Arrange
            var services = TestDataFactory.BuildServiceProvider(TestDbContextFactory);
            var dbService = services.GetRequiredService<IOutboxDbService<FirstMicroserviceDbContext>>();
            using var dbContext = dbService.CreateDbContext();

            await dbContext.Database.ExecuteSqlRawAsync("TRUNCATE outbox.outbox_messages CASCADE");
            await dbContext.Database.ExecuteSqlRawAsync("TRUNCATE data.products");

            const string instanceId = "same-instance";
            var staleMessageId = Guid.NewGuid();
            var freshMessageId = Guid.NewGuid();
            var now = DateTime.UtcNow;

            var staleEvent = new ProductAddedEvent
            {
                Id = 1,
                Name = "stale-leased",
                CreationDate = now,
                OutboxMessageId = staleMessageId
            };
            var freshEvent = new ProductAddedEvent
            {
                Id = 2,
                Name = "fresh-acquired",
                CreationDate = now,
                OutboxMessageId = freshMessageId
            };

            await dbContext.OutboxMessages.AddRangeAsync(
                new OutboxMessageEntity
                {
                    Id = staleMessageId,
                    TypeId = TestDataFactory.ProductAddedEventTypeId,
                    Content = TestDataFactory.JsonOutboxSerializer.Serialize(staleEvent),
                    OccurredOnUtc = now.AddMinutes(-10),
                    LockedBy = instanceId,
                    LeasedUntil = DateTimeOffset.UtcNow.AddMinutes(10)
                },
                new OutboxMessageEntity
                {
                    Id = freshMessageId,
                    TypeId = TestDataFactory.ProductAddedEventTypeId,
                    Content = TestDataFactory.JsonOutboxSerializer.Serialize(freshEvent),
                    OccurredOnUtc = now.AddMinutes(-5)
                });

            await dbContext.SaveChangesAsync();
            dbContext.ChangeTracker.Clear();

            var options = Options.Create(new OutboxOptions
            {
                OutboxProcessorBatchSize = 1,
                OutboxProcessorFrequencySeconds = 60,
                OutboxProcessorMaxParalleism = 1,
                LeaseDuration = TimeSpan.FromSeconds(30),
            });

            var publishEndpoint = new RecordingPublisher();
            await using var store = CreateStore();
            var proc = new OutboxDispatcher(store, publishEndpoint, options,
                NullLogger<OutboxDispatcher>.Instance);

            // Act
            var processedCount = await proc.DispatchAsync(instanceId, CancellationToken.None);

            // Assert
            Assert.Equal(1, processedCount.Published);
            Assert.Equal([freshMessageId], publishEndpoint.PublishedOutboxMessageIds);

            dbContext.ChangeTracker.Clear();
            var staleRow = await dbContext.OutboxMessages.SingleAsync(m => m.Id == staleMessageId);
            var freshRow = await dbContext.OutboxMessages.SingleAsync(m => m.Id == freshMessageId);

            Assert.Null(staleRow.ProcessedOnUtc);
            Assert.Equal(instanceId, staleRow.LockedBy);
            Assert.NotNull(freshRow.ProcessedOnUtc);
        }

        [Fact]
        public async Task FifoOrdering_MessagesProcessedByOccurredOnUtc()
        {
            // Arrange
            var services = TestDataFactory.BuildServiceProvider(TestDbContextFactory);
            var dbService = services.GetRequiredService<IOutboxDbService<FirstMicroserviceDbContext>>();
            using var dbContext = dbService.CreateDbContext();

            await dbContext.Database.ExecuteSqlRawAsync("TRUNCATE outbox.outbox_messages CASCADE");
            await dbContext.Database.ExecuteSqlRawAsync("TRUNCATE data.products");

            // Insert a single dummy entity so products table has at least one row
            var dummyProduct = TestDataFactory.CreateRandomTestEntity();
            dbContext.Products.Add(dummyProduct);
            await dbContext.SaveChangesAsync();

            // Use AddOutboxMessage once to register the type and get a valid TypeId
            var baseEvent = TestDataFactory.CreateTestEntityCreatedEvent(dummyProduct);
            dbService.AddOutboxMessage(dbContext, baseEvent);
            await dbContext.SaveChangesAsync();

            // Retrieve the TypeId that was registered
            var registeredType = await dbContext.OutboxMessageTypes.FirstAsync();
            int typeId = registeredType.Id;

            // Now truncate the outbox messages (the registration inserted one row); start clean
            await dbContext.Database.ExecuteSqlRawAsync("TRUNCATE outbox.outbox_messages CASCADE");
            dbContext.ChangeTracker.Clear();

            // Define 5 timestamps in deliberately shuffled insertion order
            var baseTime = DateTime.UtcNow.AddHours(-10);
            var timestamps = new DateTime[]
            {
                baseTime.AddHours(3),   // 3rd oldest
                baseTime.AddHours(1),   // 1st oldest (should be processed first)
                baseTime.AddHours(5),   // 5th oldest (processed last)
                baseTime.AddHours(2),   // 2nd oldest
                baseTime.AddHours(4),   // 4th oldest
            };

            var serializedContent = TestDataFactory.JsonOutboxSerializer.Serialize(baseEvent);

            var insertedEntities = new List<OutboxMessageEntity>();
            foreach (var ts in timestamps)
            {
                var entity = new OutboxMessageEntity
                {
                    Id = Guid.NewGuid(),
                    TypeId = typeId,
                    Content = serializedContent,
                    OccurredOnUtc = ts,
                };
                dbContext.OutboxMessages.Add(entity);
                insertedEntities.Add(entity);
            }
            await dbContext.SaveChangesAsync();
            dbContext.ChangeTracker.Clear();

            // Sort expected processing order by OccurredOnUtc ascending (oldest first)
            var expectedOrder = insertedEntities.OrderBy(e => e.OccurredOnUtc).Select(e => e.Id).ToList();

            var harness = services.GetRequiredService<ITestHarness>();
            await harness.Start();

            try
            {
                var options = Options.Create(new OutboxOptions
                {
                    OutboxProcessorBatchSize = 1,   // exactly one message per Execute call
                    OutboxProcessorFrequencySeconds = 60,
                    OutboxProcessorMaxParalleism = 1,
                    LeaseDuration = TimeSpan.FromSeconds(30),
                });

                // Act — run Execute 5 times; after each call, record which message was just processed
                var actualOrder = new List<Guid>();
                var ct = CancellationToken.None;

                for (int i = 0; i < 5; i++)
                {
                    using var verifyContext = dbService.CreateDbContext();
                    await using var store = CreateStore();

                    // Obtain publish endpoint from the test harness bus
                    var publishEndpoint = services.GetRequiredService<IBus>();

                    var proc = new OutboxDispatcher(store,
                        new MassTransitOutboxPublisher(publishEndpoint, TestDataFactory.JsonOutboxSerializer),
                        options, NullLogger<OutboxDispatcher>.Instance);

                    await proc.DispatchAsync($"fifo-{i}", ct);

                    // Find the message that was processed in this iteration
                    var justProcessed = await verifyContext.OutboxMessages
                        .Where(m => m.ProcessedOnUtc != null && !actualOrder.Contains(m.Id))
                        .Select(m => m.Id)
                        .SingleAsync(ct);

                    actualOrder.Add(justProcessed);
                }

                // Assert — processing order must match OccurredOnUtc ascending order
                Assert.Equal(expectedOrder, actualOrder);
            }
            finally
            {
                await harness.Stop();
            }
        }

        // ---------------------------------------------------------------------------
        // Private helpers
        // ---------------------------------------------------------------------------

        private NpgsqlOutboxStore CreateStore()
        {
            var context = TestDbContextFactory.CreateDbContext();
            return new NpgsqlOutboxStore((NpgsqlConnection)context.Database.GetDbConnection(), context);
        }

        private sealed class RecordingPublisher : IOutboxPublisher
        {
            public List<Guid> PublishedOutboxMessageIds { get; } = [];
            public ValueTask PublishAsync(OutboxLeasedMessage message, CancellationToken ct = default)
            {
                PublishedOutboxMessageIds.Add(message.Id);
                return ValueTask.CompletedTask;
            }
        }

        private sealed class AlwaysFailingPublisher : IOutboxPublisher
        {
            public ValueTask PublishAsync(OutboxLeasedMessage message, CancellationToken ct = default) =>
                ValueTask.FromException(new InvalidOperationException("Test: poison message"));
        }
    }
}
