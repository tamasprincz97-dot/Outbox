using Princz.Outbox.Inbox;
using Princz.Outbox.Outbox.BackgroundService;
using Princz.Outbox.Outbox.Options;
using Princz.Outbox.Telemetry;
using Princz.Outbox.Test.ExampleServices.FirstMicroservice.Entities;
using Princz.Outbox.Test.TestContainers;
using Princz.Outbox.Test.TestUtils;
using MassTransit;
using MassTransit.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using StackExchange.Redis;
using System.Diagnostics.Metrics;
using Xunit;

namespace Princz.Outbox.Test.TestUtils.PostgreSql
{
    /// <summary>
    /// Base class for inbox correctness tests that require both PostgreSQL (durable dedup)
    /// and Redis (optional fast-path). Uses <see cref="CombinedDbRedisFixture"/>.
    /// </summary>
    public abstract class InboxDurableTestBase : IClassFixture<CombinedDbRedisFixture>
    {
        private readonly CombinedDbRedisFixture _fixture;

        protected TestDbContextFactory<FirstMicroserviceDbContext> TestDbContextFactory
            => _fixture.TestDb.TestDbContextFactory;

        protected InboxDurableTestBase(CombinedDbRedisFixture fixture)
        {
            _fixture = fixture;
        }

        /// <summary>
        /// Builds a service provider with outbox + inbox services, using the combined fixture's
        /// Postgres and Redis containers. Uses AddInboxServices&lt;FirstMicroserviceDbContext&gt;
        /// so IInboxRepository is wired via factory without requiring OutboxDbContext in DI.
        /// </summary>
        protected ServiceProvider BuildInboxServiceProvider(
            Action<IBusRegistrationConfigurator>? configureMassTransit = null)
        {
            var mux = ConnectionMultiplexer.Connect(_fixture.RedisConnectionString);

            var services = new ServiceCollection();

            // Postgres — outbox + inbox need a real DbContext
            services.AddSingleton<IDbContextFactory<FirstMicroserviceDbContext>>(_fixture.TestDb.TestDbContextFactory);
            services.AddOutboxServices<FirstMicroserviceDbContext>();

            // Inbox — generic overload wires IInboxRepository via factory
            services.AddInboxServices<FirstMicroserviceDbContext>(mux);

            services.AddSingleton(TimeProvider.System);
            services.AddSystemTextJsonSerializer(TestDataFactory.OutboxJsonSerializerOptions);

            services.Configure<OutboxOptions>(opts =>
            {
                opts.OutboxProcessorBatchSize = 100;
                opts.OutboxProcessorFrequencySeconds = 5;
                opts.OutboxProcessorMaxParalleism = 4;
            });

            services.AddMassTransitTestHarness(cfg =>
            {
                configureMassTransit?.Invoke(cfg);
                cfg.SetTestTimeouts(TimeSpan.FromSeconds(30));
            });

            return services.BuildServiceProvider();
        }

        /// <summary>
        /// Starts listening for the <c>inbox.duplicates_detected</c> metric. Lets a test wait
        /// deterministically until a duplicate has actually been detected-and-rejected, instead
        /// of inferring it from bus inactivity (which can resolve before the duplicate delivery
        /// is even consumed, passing the assertion for the wrong reason).
        /// </summary>
        protected static DuplicateDetectionListener ListenForDuplicates() => new();

        protected sealed class DuplicateDetectionListener : IDisposable
        {
            private readonly MeterListener _listener;
            private long _count;

            public DuplicateDetectionListener()
            {
                _listener = new MeterListener();
                _listener.InstrumentPublished = (instrument, listener) =>
                {
                    if (instrument.Meter.Name == OutboxInstrumentation.MeterName
                        && instrument.Name == "inbox.duplicates_detected")
                    {
                        listener.EnableMeasurementEvents(instrument);
                    }
                };
                _listener.SetMeasurementEventCallback<long>(
                    (instrument, measurement, tags, state) => Interlocked.Add(ref _count, measurement));
                _listener.Start();
            }

            public long Count => Interlocked.Read(ref _count);

            /// <summary>Polls until at least <paramref name="target"/> duplicates are observed, or the timeout elapses.</summary>
            public async Task<bool> WaitForAtLeastAsync(long target, TimeSpan timeout)
            {
                var deadline = DateTimeOffset.UtcNow + timeout;
                while (DateTimeOffset.UtcNow < deadline)
                {
                    if (Count >= target)
                        return true;
                    await Task.Delay(50);
                }
                return Count >= target;
            }

            public void Dispose() => _listener.Dispose();
        }
    }
}
