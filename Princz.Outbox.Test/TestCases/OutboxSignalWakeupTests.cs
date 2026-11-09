using Princz.Outbox.Outbox.BackgroundService;
using Princz.Outbox.Outbox.Database;
using Princz.Outbox.Outbox.Options;
using Princz.Outbox.Test.ExampleServices.FirstMicroservice.Entities;
using Princz.Outbox.Test.ExampleServices.IntegrationEvents;
using Princz.Outbox.Test.ExampleServices.SecondMicroservice.Consumers;
using Princz.Outbox.Test.TestUtils;
using Princz.Outbox.Test.TestUtils.PostgreSql;
using MassTransit;
using MassTransit.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Xunit;

namespace Princz.Outbox.Test.TestCases
{
    public class OutboxSignalWakeupTests : TestDbTestBase
    {
        public OutboxSignalWakeupTests(TestDbInDockerFixture testDbInDockerFixture) : base(testDbInDockerFixture)
        {
        }

        [Fact]
        public async Task SignalWakeup_TriggersProcessorWithinThreshold()
        {
            // Arrange
            var services = TestDataFactory.BuildServiceProvider(TestDbContextFactory);
            var dbFactory = services.GetRequiredService<IDbContextFactory<FirstMicroserviceDbContext>>();
            using var dbContext = dbFactory.CreateDbContext();
            await dbContext.Database.ExecuteSqlRawAsync("TRUNCATE outbox.outbox_messages CASCADE");
            await dbContext.Database.ExecuteSqlRawAsync("TRUNCATE data.products");

            var (_, _) = await TestDataFactory.CreateTestData(dbFactory, count: 1);

            // Build a dedicated service provider with a 1-hour timer so the periodic tick never fires
            var services2 = new ServiceCollection();
            services2.AddSingleton<IDbContextFactory<FirstMicroserviceDbContext>>(TestDbContextFactory);
            services2.AddOutboxServices<FirstMicroserviceDbContext>();
            services2.AddSystemTextJsonSerializer(TestDataFactory.OutboxJsonSerializerOptions);
            services2.AddSingleton(TimeProvider.System);
            services2.Configure<OutboxOptions>(o =>
            {
                o.OutboxProcessorFrequencySeconds = 3600;
                o.OutboxProcessorBatchSize = 10;
                o.OutboxProcessorMaxParalleism = 1;
            });
            services2.AddMassTransitTestHarness(cfg =>
            {
                cfg.AddConsumer<LogProductAddedEventConsumer>();
                cfg.SetTestTimeouts(TimeSpan.FromSeconds(30));
            });
            services2.AddLogging();
            await using var sp2 = services2.BuildServiceProvider();

            var harness2 = sp2.GetRequiredService<ITestHarness>();
            await harness2.Start();

            // Create and start the background service directly
            var notifier = sp2.GetRequiredService<OutboxNotifier>();
            var backgroundService = new OutboxBackgroundService(
                sp2.GetRequiredService<IOptions<OutboxOptions>>(),
                sp2.GetRequiredService<ILogger<OutboxBackgroundService>>(),
                notifier, sp2.GetRequiredService<OutboxPipeline>());

            using var cts = new CancellationTokenSource();
            _ = backgroundService.StartAsync(cts.Token);

            // Give it a moment to enter the wait loop
            await Task.Delay(50);

            // Act — signal that new messages are available
            notifier.SignalNewMessages();

            // Wait up to 2 seconds for the message to be processed
            var deadline = DateTimeOffset.UtcNow.AddSeconds(2);
            OutboxMessageEntity? processed = null;
            while (DateTimeOffset.UtcNow < deadline)
            {
                await Task.Delay(50);
                using var ctx = TestDbContextFactory.CreateDbContext();
                processed = await ctx.OutboxMessages.FirstOrDefaultAsync(m => m.ProcessedOnUtc != null);
                if (processed != null) break;
            }

            // Assert — the message was processed within 2 seconds of the signal
            Assert.NotNull(processed);

            // Cleanup
            await cts.CancelAsync();
            try { await backgroundService.StopAsync(CancellationToken.None); } catch { }
        }
    }
}
