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
using System.Diagnostics.Metrics;
using Xunit;

namespace Princz.Outbox.Test.TestUtils.PostgreSql
{
    /// <summary>
    /// Base class for inbox correctness tests against PostgreSQL. Uses <see cref="TestDbInDockerFixture"/>.
    /// </summary>
    public abstract class InboxDurableTestBase : IClassFixture<TestDbInDockerFixture>
    {
        private readonly TestDbInDockerFixture _fixture;

        protected TestDbContextFactory<FirstMicroserviceDbContext> TestDbContextFactory
            => _fixture.TestDbInDocker.TestDbContextFactory;

        protected InboxDurableTestBase(TestDbInDockerFixture fixture)
        {
            _fixture = fixture;
        }

        /// <summary>
        /// Builds a service provider with outbox + inbox services on the fixture's Postgres container. Uses AddInboxServices&lt;FirstMicroserviceDbContext&gt;
        /// so IInboxRepository is wired via factory without requiring OutboxDbContext in DI.
        /// </summary>
        protected ServiceProvider BuildInboxServiceProvider(
            Action<IBusRegistrationConfigurator>? configureMassTransit = null)
        {
            var services = new ServiceCollection();

            // Postgres — outbox + inbox need a real DbContext
            services.AddSingleton<IDbContextFactory<FirstMicroserviceDbContext>>(_fixture.TestDbInDocker.TestDbContextFactory);
            services.AddOutboxServices<FirstMicroserviceDbContext>();

            // Inbox — generic overload wires IInboxRepository via factory
            services.AddInboxServices<FirstMicroserviceDbContext>();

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
