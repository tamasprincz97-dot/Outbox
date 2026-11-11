using Princz.Outbox.Inbox;
using Princz.Outbox.Inbox.Repository;
using Princz.Outbox.Outbox.BackgroundService;
using Princz.Outbox.Test.ExampleServices.FirstMicroservice.Entities;
using Princz.Outbox.Test.ExampleServices.IntegrationEvents;
using Princz.Outbox.Outbox.Options;
using Princz.Outbox.Test.TestUtils;
using Princz.Outbox.Test.TestUtils.PostgreSql;
using Princz.Outbox.Utils;
using MassTransit;
using MassTransit.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Princz.Outbox.Test.TestCases
{
    public class InboxIdempotencyTests : InboxDurableTestBase
    {
        public InboxIdempotencyTests(TestDbInDockerFixture fixture) : base(fixture)
        {
        }

        private sealed class CountingInboxConsumer(
            IInboxRepository inboxRepository,
            ILogger<InboxConsumer<ProductAddedEvent>> logger)
            : InboxConsumer<ProductAddedEvent>(inboxRepository, logger)
        {
            public static int CallCount;
            public static void Reset() => Interlocked.Exchange(ref CallCount, 0);
            protected override Task ConsumeMessage(ProductAddedEvent message, IInboxProcessingSession session, CancellationToken ct)
            {
                Interlocked.Increment(ref CallCount);
                return Task.CompletedTask;
            }
        }

        private sealed class FirstProductAddedInboxConsumer(
            IInboxRepository inboxRepository,
            ILogger<InboxConsumer<ProductAddedEvent>> logger)
            : InboxConsumer<ProductAddedEvent>(inboxRepository, logger)
        {
            public static int CallCount;
            public static void Reset() => Interlocked.Exchange(ref CallCount, 0);
            protected override Task ConsumeMessage(ProductAddedEvent message, IInboxProcessingSession session, CancellationToken ct)
            {
                Interlocked.Increment(ref CallCount);
                return Task.CompletedTask;
            }
        }

        private sealed class SecondProductAddedInboxConsumer(
            IInboxRepository inboxRepository,
            ILogger<InboxConsumer<ProductAddedEvent>> logger)
            : InboxConsumer<ProductAddedEvent>(inboxRepository, logger)
        {
            public static int CallCount;
            public static void Reset() => Interlocked.Exchange(ref CallCount, 0);
            protected override Task ConsumeMessage(ProductAddedEvent message, IInboxProcessingSession session, CancellationToken ct)
            {
                Interlocked.Increment(ref CallCount);
                return Task.CompletedTask;
            }
        }

        /// <summary>Throws on the first handler invocation, then succeeds — to exercise the
        /// "handler failed → processing transaction rolled back → redelivery reprocesses" path.</summary>
        private sealed class FailOnceInboxConsumer(
            IInboxRepository inboxRepository,
            ILogger<InboxConsumer<ProductAddedEvent>> logger)
            : InboxConsumer<ProductAddedEvent>(inboxRepository, logger)
        {
            public static int CallCount;
            public static void Reset() => Interlocked.Exchange(ref CallCount, 0);
            protected override Task ConsumeMessage(ProductAddedEvent message, IInboxProcessingSession session, CancellationToken ct)
            {
                var attempt = Interlocked.Increment(ref CallCount);
                if (attempt == 1)
                    throw new InvalidOperationException("Simulated transient handler failure on first attempt");
                return Task.CompletedTask;
            }
        }

        private sealed class FailOnceInboxConsumerDefinition : ConsumerDefinition<FailOnceInboxConsumer>
        {
            protected override void ConfigureConsumer(
                IReceiveEndpointConfigurator endpointConfigurator,
                IConsumerConfigurator<FailOnceInboxConsumer> consumerConfigurator,
                IRegistrationContext context)
            {
                // Immediate in-process retry so a transient handler failure is redelivered to the consumer.
                endpointConfigurator.UseMessageRetry(r => r.Immediate(3));
            }
        }

        [Fact]
        public async Task DuplicateDelivery_HandlerRunsExactlyOnce()
        {
            // Arrange
            await using var sp = BuildInboxServiceProvider(cfg => cfg.AddConsumer<CountingInboxConsumer>());
            CountingInboxConsumer.Reset();

            var harness = sp.GetRequiredService<ITestHarness>();
            await harness.Start();

            using var duplicates = ListenForDuplicates();

            var outboxMessageId = Guid.NewGuid();
            var evt = new ProductAddedEvent
            {
                Id = Random.Shared.Next(1, int.MaxValue),
                Name = "duplicate-test",
                CreationDate = DateTime.UtcNow,
                OutboxMessageId = outboxMessageId
            };

            // Act — publish the same event twice
            await harness.Bus.Publish(evt);
            await harness.Bus.Publish(evt);

            // Deterministically wait until the duplicate has been detected-and-rejected.
            // (Bus inactivity can resolve after only the first delivery, before the second
            // is consumed — which would pass the assertion for the wrong reason.)
            var detected = await duplicates.WaitForAtLeastAsync(1, TimeSpan.FromSeconds(15));
            Assert.True(detected, "Expected the duplicate delivery to be detected and rejected.");

            // Assert — handler ran exactly once despite two deliveries
            Assert.Equal(1, CountingInboxConsumer.CallCount);

            // Assert — exactly one dedup record in DB
            using var dbContext = TestDbContextFactory.CreateDbContext();
            var consumerId = InboxConsumerId.Of(typeof(CountingInboxConsumer));
            var rows = await dbContext.InboxMessages
                .Where(x => x.MessageId == outboxMessageId && x.ConsumerId == consumerId)
                .ToListAsync();
            Assert.Single(rows);
        }

        [Fact]
        public async Task SameEventType_DifferentConcreteConsumers_BothHandlersRun()
        {
            // Arrange
            await using var sp = BuildInboxServiceProvider(cfg =>
            {
                cfg.AddConsumer<FirstProductAddedInboxConsumer>();
                cfg.AddConsumer<SecondProductAddedInboxConsumer>();
            });
            FirstProductAddedInboxConsumer.Reset();
            SecondProductAddedInboxConsumer.Reset();

            var harness = sp.GetRequiredService<ITestHarness>();
            await harness.Start();

            var outboxMessageId = Guid.NewGuid();
            var evt = new ProductAddedEvent
            {
                Id = Random.Shared.Next(1, int.MaxValue),
                Name = "two-consumers-test",
                CreationDate = DateTime.UtcNow,
                OutboxMessageId = outboxMessageId
            };

            // Act
            await harness.Bus.Publish(evt);
            Assert.True(await harness.GetConsumerHarness<FirstProductAddedInboxConsumer>().Consumed
                .Any<ProductAddedEvent>(x => x.Context.Message.OutboxMessageId == outboxMessageId));
            Assert.True(await harness.GetConsumerHarness<SecondProductAddedInboxConsumer>().Consumed
                .Any<ProductAddedEvent>(x => x.Context.Message.OutboxMessageId == outboxMessageId));

            // Assert
            Assert.Equal(1, FirstProductAddedInboxConsumer.CallCount);
            Assert.Equal(1, SecondProductAddedInboxConsumer.CallCount);

            using var dbContext = TestDbContextFactory.CreateDbContext();
            var rows = await dbContext.InboxMessages
                .Where(x => x.MessageId == outboxMessageId)
                .Select(x => x.ConsumerId)
                .OrderBy(x => x)
                .ToListAsync();

            Assert.Equal(new[] { InboxConsumerId.Of(typeof(FirstProductAddedInboxConsumer)), InboxConsumerId.Of(typeof(SecondProductAddedInboxConsumer)) }.Order(), rows);
        }

        [Fact]
        public async Task SecondDelivery_AfterFirstProcessed_HandlerRunsOnce()
        {
            // Arrange
            await using var sp = BuildInboxServiceProvider(cfg => cfg.AddConsumer<CountingInboxConsumer>());
            CountingInboxConsumer.Reset();

            var harness = sp.GetRequiredService<ITestHarness>();
            await harness.Start();

            var outboxMessageId = Guid.NewGuid();
            var evt = new ProductAddedEvent
            {
                Id = Random.Shared.Next(1, int.MaxValue),
                Name = "redelivery-test",
                CreationDate = DateTime.UtcNow,
                OutboxMessageId = outboxMessageId
            };

            // Act — first delivery
            await harness.Bus.Publish(evt);
            Assert.True(await harness.GetConsumerHarness<CountingInboxConsumer>().Consumed
                .Any<ProductAddedEvent>(x => x.Context.Message.OutboxMessageId == outboxMessageId));

            // Assert — handler ran once after first delivery
            Assert.Equal(1, CountingInboxConsumer.CallCount);

            // Act — second delivery (redelivery of the same message)
            using var duplicates = ListenForDuplicates();
            await harness.Bus.Publish(evt);

            // Wait until the redelivery is detected as a duplicate; the first delivery's Consumed record
            // would already match, so it cannot tell the second one apart.
            var detected = await duplicates.WaitForAtLeastAsync(1, TimeSpan.FromSeconds(15));
            Assert.True(detected, "Expected the redelivery to be detected and rejected as a duplicate.");

            // Assert — call count is still 1; DB dedup record is still exactly one row
            Assert.Equal(1, CountingInboxConsumer.CallCount);

            using var dbContext = TestDbContextFactory.CreateDbContext();
            var consumerId = InboxConsumerId.Of(typeof(CountingInboxConsumer));
            var rows = await dbContext.InboxMessages
                .Where(x => x.MessageId == outboxMessageId && x.ConsumerId == consumerId)
                .ToListAsync();
            Assert.Single(rows);
        }

        [Fact]
        public async Task HandlerFailure_RollsBackDedupRecord_AllowsReprocessing()
        {
            // Arrange — consumer fails the first handler attempt, succeeds on retry
            await using var sp = BuildInboxServiceProvider(cfg =>
                cfg.AddConsumer<FailOnceInboxConsumer, FailOnceInboxConsumerDefinition>());
            FailOnceInboxConsumer.Reset();

            var harness = sp.GetRequiredService<ITestHarness>();
            await harness.Start();

            var outboxMessageId = Guid.NewGuid();
            var evt = new ProductAddedEvent
            {
                Id = Random.Shared.Next(1, int.MaxValue),
                Name = "handler-failure-test",
                CreationDate = DateTime.UtcNow,
                OutboxMessageId = outboxMessageId
            };

            // The first handler attempt throws. Its uncommitted marker must roll back so
            // the immediate retry can claim and process the delivery again.
            await harness.Bus.Publish(evt);

            var deadline = DateTimeOffset.UtcNow.AddSeconds(15);
            while (DateTimeOffset.UtcNow < deadline && Volatile.Read(ref FailOnceInboxConsumer.CallCount) < 2)
                await Task.Delay(50);

            // Assert — handler ran twice (failed once, then reprocessed): at-least-once preserved.
            Assert.Equal(2, FailOnceInboxConsumer.CallCount);

            // Assert — exactly one durable dedup row remains, from the successful attempt.
            using var dbContext = TestDbContextFactory.CreateDbContext();
            var consumerId = InboxConsumerId.Of(typeof(FailOnceInboxConsumer));
            var rows = await dbContext.InboxMessages
                .Where(x => x.MessageId == outboxMessageId && x.ConsumerId == consumerId)
                .ToListAsync();
            Assert.Single(rows);
        }
    }
}
