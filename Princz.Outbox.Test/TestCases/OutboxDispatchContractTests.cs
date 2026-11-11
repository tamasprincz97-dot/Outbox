using Princz.Outbox.Utils;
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
    public abstract class OutboxDispatchContractTests(LayoutDatabases databases, OutboxStorageLayout layout)
        : LayoutDbTestBase(databases, layout)
    {

        /// <summary>
        /// T4 — A message that always fails publishing exhausts its retry budget and is dead-lettered.
        /// Two intervals allow two attempts: after the first the row waits, after the second it is dead-lettered
        /// (FailedPermanentlyOnUtc set, ProcessedOnUtc still null) and not read again.
        /// </summary>
        [Fact]
        public async Task PoisonMessage_ExhaustsRetries_IsDeadLettered()
        {
            // Arrange
            await using var services = TestDataFactory.BuildServiceProvider(TestDbContextFactory);
            var dbFactory = services.GetRequiredService<IDbContextFactory<FirstMicroserviceDbContext>>();
            using var dbContext = dbFactory.CreateDbContext();

            await dbContext.Database.ExecuteSqlRawAsync(Tables.Truncate);
            await dbContext.Database.ExecuteSqlRawAsync("TRUNCATE data.products");

            await TestDataFactory.CreateTestData(dbFactory, count: 1);

            var options = Options.Create(new OutboxOptions
            {
                BatchSize = 10,
                PollInterval = TimeSpan.FromSeconds(60),
                PublishParallelism = 1,
                RetryIntervals = [TimeSpan.FromMilliseconds(1), TimeSpan.FromMilliseconds(1)],
            });

            await using var store = CreateStore();
            var proc = new OutboxDispatcher(store, new AlwaysFailingPublisher(), options,
                NullLogger<OutboxDispatcher>.Instance);

            var ct = CancellationToken.None;
            int totalIterations = options.Value.MaxAttempts;

            // Act — each iteration: force next_retry_at to the past so the row is acquirable,
            // then run Execute; repeat until retry budget is exhausted.
            for (int i = 0; i < totalIterations; i++)
            {
                // Make sure any NextRetryAt guard is in the past before each Execute
                await dbContext.Database.ExecuteSqlRawAsync(
                    $"UPDATE {Tables.State} SET next_retry_at = NOW() - INTERVAL '1 second' WHERE next_retry_at IS NOT NULL");

                // The first attempt claims the fresh row; every later one finds it in the due lane.
                var result = await proc.DispatchAsync(i == 0 ? OutboxReadLane.Fresh : OutboxReadLane.Due, ct);
                Assert.Equal(1, result.Retried);
                using (var check = dbFactory.CreateDbContext())
                    Assert.Equal(i == totalIterations - 1, (await check.OutboxMessages.SingleAsync(ct)).FailedPermanentlyOnUtc is not null);

                // Clear the EF tracking cache so the next Execute sees fresh DB state
                dbContext.ChangeTracker.Clear();

                // A tiny delay so the 1 ms retry interval truly elapses
                await Task.Delay(TimeSpan.FromMilliseconds(10), ct);
            }

            // Assert — re-query with a fresh context for clean state
            using var verifyContext = dbFactory.CreateDbContext();
            var message = await verifyContext.OutboxMessages.SingleAsync(ct);

            Assert.NotNull(message.FailedPermanentlyOnUtc);
            Assert.Null(message.ProcessedOnUtc);
            Assert.Equal(totalIterations, message.RetryCount);
            await dbContext.Database.ExecuteSqlRawAsync(
                $"UPDATE {Tables.State} SET next_retry_at = NOW() - INTERVAL '1 second' WHERE next_retry_at IS NOT NULL");
            Assert.Equal(0, (await proc.DispatchAsync(OutboxReadLane.Due, ct)).Acquired);
        }

        /// <summary>
        /// T5 — Two processor instances running concurrently must publish each message exactly once.
        /// No double-publish is expected thanks to SELECT FOR UPDATE SKIP LOCKED.
        /// </summary>
        [Fact]
        public async Task MultiInstanceProcessor_NoDoublePublish()
        {
            // Arrange
            // Batches of 5 for 20 rows: both dispatchers keep claiming until the table is drained, so they contend.
            await using var services = TestDataFactory.BuildServiceProvider(TestDbContextFactory, o => o.BatchSize = 5);
            var dbFactory = services.GetRequiredService<IDbContextFactory<FirstMicroserviceDbContext>>();
            using var setupContext = dbFactory.CreateDbContext();

            await setupContext.Database.ExecuteSqlRawAsync(Tables.Truncate);
            await setupContext.Database.ExecuteSqlRawAsync("TRUNCATE data.products");

            await TestDataFactory.CreateTestData(dbFactory, count: 20);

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
                static async Task Drain(OutboxDispatcher dispatcher, CancellationToken ct)
                {
                    while ((await dispatcher.DispatchAsync(ct)).Acquired > 0) { }
                }
                await Task.WhenAll(Drain(proc1, ct), Drain(proc2, ct)).WaitAsync(TimeSpan.FromSeconds(30));

                // Assert — exactly 20 publishes, no duplicates
                var publishedCount = harness.Published.Count();
                Assert.Equal(20, publishedCount);

                // Verify all rows have been marked processed
                using var verifyContext = dbFactory.CreateDbContext();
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
        /// T7 — With BatchSize=1 the processor must always pick the oldest message (lowest id time), proving FIFO ordering
        /// is honoured by the fresh claim's ORDER BY id over time-ordered ids.
        /// </summary>
        [Fact]
        public async Task FifoOrdering_MessagesProcessedInIdTimeOrder()
        {
            // Arrange
            await using var services = TestDataFactory.BuildServiceProvider(TestDbContextFactory);
            var dbFactory = services.GetRequiredService<IDbContextFactory<FirstMicroserviceDbContext>>();
            using var dbContext = dbFactory.CreateDbContext();

            await dbContext.Database.ExecuteSqlRawAsync(Tables.Truncate);
            await dbContext.Database.ExecuteSqlRawAsync("TRUNCATE data.products");

            // Insert a single dummy entity so products table has at least one row
            var dummyProduct = TestDataFactory.CreateRandomTestEntity();
            dbContext.Products.Add(dummyProduct);
            await dbContext.SaveChangesAsync();

            var baseEvent = TestDataFactory.CreateTestEntityCreatedEvent(dummyProduct);

            // Retrieve the TypeId the fixture seeded
            var registeredType = await dbContext.OutboxMessageTypes.FirstAsync();
            int typeId = registeredType.Id;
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

            var serializedContent = TestDataFactory.JsonOutboxSerializer.Serialize(baseEvent).Content;

            var insertedEntities = new List<OutboxMessageEntity>();
            foreach (var ts in timestamps)
            {
                var entity = new OutboxMessageEntity
                {
                    Id = OutboxMessageIds.New(ts),
                    TypeId = typeId, ContentFormat = OutboxContentFormat.Json, ContentEncoding = OutboxContentEncoding.None,
                    Content = serializedContent,
                };
                dbContext.OutboxMessages.Add(entity);
                insertedEntities.Add(entity);
            }
            await dbContext.SaveChangesAsync();
            dbContext.ChangeTracker.Clear();

            // Sort expected processing order by id time ascending (oldest first)
            var expectedOrder = insertedEntities.OrderBy(e => OutboxMessageIds.GetTimestamp(e.Id)).Select(e => e.Id).ToList();

            var harness = services.GetRequiredService<ITestHarness>();
            await harness.Start();

            try
            {
                var options = Options.Create(new OutboxOptions
                {
                    BatchSize = 1,   // exactly one message per Execute call
                    PollInterval = TimeSpan.FromSeconds(60),
                    PublishParallelism = 1,
                });

                // Act — run Execute 5 times; after each call, record which message was just processed
                var actualOrder = new List<Guid>();
                var ct = CancellationToken.None;

                for (int i = 0; i < 5; i++)
                {
                    using var verifyContext = dbFactory.CreateDbContext();
                    await using var store = CreateStore();

                    // Obtain publish endpoint from the test harness bus
                    var publishEndpoint = services.GetRequiredService<IBus>();

                    var proc = new OutboxDispatcher(store,
                        new MassTransitOutboxPublisher(publishEndpoint, TestDataFactory.JsonOutboxSerializer),
                        options, NullLogger<OutboxDispatcher>.Instance);

                    await proc.DispatchAsync(ct);

                    // Find the message that was processed in this iteration
                    var justProcessed = await verifyContext.OutboxMessages
                        .Where(m => m.ProcessedOnUtc != null && !actualOrder.Contains(m.Id))
                        .Select(m => m.Id)
                        .SingleAsync(ct);

                    actualOrder.Add(justProcessed);
                }

                // Assert — processing order must match id time ascending order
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

        private NpgsqlPooledOutboxStore CreateStore()
        {
            return new NpgsqlPooledOutboxStore(TestDbContextFactory.CreateDbContext) { Layout = Layout };
        }

        private sealed class RecordingPublisher : IOutboxPublisher
        {
            public List<Guid> PublishedOutboxMessageIds { get; } = [];
            public ValueTask<OutboxPublishResult> PublishAsync(OutboxStoredMessage message, CancellationToken ct = default)
            {
                PublishedOutboxMessageIds.Add(message.Id);
                return new(OutboxPublishResult.Published);
            }
        }

        private sealed class AlwaysFailingPublisher : IOutboxPublisher
        {
            public ValueTask<OutboxPublishResult> PublishAsync(OutboxStoredMessage message, CancellationToken ct = default) =>
                new(OutboxPublishResult.Failed("Test: poison message"));
        }
    }

[Collection(Name)]
public sealed class SingleTableOutboxDispatchContractTests(LayoutDatabases databases) : OutboxDispatchContractTests(databases, OutboxStorageLayout.SingleTable)
{
    internal const string Name = "OutboxDispatchContractTests";
}

[Collection(SingleTableOutboxDispatchContractTests.Name)]
public sealed class SplitOutboxDispatchContractTests(LayoutDatabases databases) : OutboxDispatchContractTests(databases, OutboxStorageLayout.Split);

[CollectionDefinition(SingleTableOutboxDispatchContractTests.Name)]
public sealed class OutboxDispatchContractTestsCollection : ICollectionFixture<LayoutDatabases>;
}
