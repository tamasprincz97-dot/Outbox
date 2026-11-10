using Princz.Outbox.Outbox.BackgroundService;
using Princz.Outbox.Outbox.Options;
using Princz.Outbox.Outbox.Database;
using Princz.Outbox.Outbox.UnitOfWork.EFCore;
using Princz.Outbox.Serialization;
using Princz.Outbox.Test.ExampleServices.FirstMicroservice.Entities;
using Princz.Outbox.Test.ExampleServices.IntegrationEvents;
using Princz.Outbox.Test.ExampleServices.SecondMicroservice.Consumers;
using Princz.Outbox.Test.TestContainers;
using Princz.Outbox.Utils;
using MassTransit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Princz.Outbox.Test.TestUtils
{
    [JsonSourceGenerationOptions(
        WriteIndented = true,
        UseStringEnumConverter = true,
        PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        GenerationMode = JsonSourceGenerationMode.Default)]
    [JsonSerializable(typeof(ProductAddedEvent))]
    internal partial class TestOutboxSerializerContext : JsonSerializerContext
    {
    }


    public static class TestDataFactory
    {
        // Declared before the serializer that uses it: static fields initialize in declaration order.
        public static readonly JsonSerializerOptions OutboxJsonSerializerOptions = new()
        {
            WriteIndented = false,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            TypeInfoResolver = TestOutboxSerializerContext.Default
        };

        public static readonly IOutboxSerializer JsonOutboxSerializer = new SystemTextJsonOutboxSerializer(OutboxJsonSerializerOptions);
        public static readonly IOutboxSerializer MemoryPackOutboxSerializer = new MemoryPackOutboxSerializer();

        /// <summary>
        /// Fixed type ID used in tests. Matches the row inserted by SeedOutboxMessageTypesAsync.
        /// </summary>
        public const int ProductAddedEventTypeId = 1;

        /// <summary>
        /// Seeds the OutboxMessageEntityType table for ProductAddedEvent and initialises
        /// the static MessageTypeHelper type→id cache.  Must be called once per container
        /// (i.e. from each fixture's InitializeAsync, after EnsureCreatedAsync).
        /// MessageTypeHelper.Add uses TryAdd, so repeated calls across test classes in the
        /// same process are safe (idempotent no-ops after the first).
        /// </summary>
        public static async Task SeedOutboxMessageTypesAsync(TestDbContextFactory<FirstMicroserviceDbContext> factory)
        {
            using var dbContext = factory.CreateDbContext();

            // Each fixture owns a fresh container, so the table is always empty here.
            dbContext.OutboxMessageTypes.Add(new OutboxMessageEntityType
            {
                Id = ProductAddedEventTypeId,
                AssemblyQualifiedTypeName = typeof(ProductAddedEvent).AssemblyQualifiedName!
            });
            await dbContext.SaveChangesAsync();

            // Populate the static cache so GetIdFromType<ProductAddedEvent>() works.
            MessageTypeHelper.Add(ProductAddedEventTypeId, typeof(ProductAddedEvent));
        }

        public static Product CreateRandomTestEntity()
        {
            return new Product()
            {
                Name = Random.Shared.Next(1_000_000, 10_000_000).ToString(),
            };
        }

        public static ProductAddedEvent CreateTestEntityCreatedEvent(Product testEntity)
        {
            return new ProductAddedEvent()
            {
                Name = testEntity.Name,
                CreationDate = DateTime.UtcNow,
                Id = testEntity.Id,
                OutboxMessageId = OutboxMessageIds.New(),
            };
        }

        /// <summary>Saves products and their events' outbox rows in one transaction, through the EF Core unit of work.</summary>
        public static async Task<(List<Product> testEntities, List<ProductAddedEvent> testEvents)> CreateTestData(IDbContextFactory<FirstMicroserviceDbContext> dbFactory, int count = 100)
        {
            var dbContext = dbFactory.CreateDbContext();
            // The unit of work owns the context and transaction: it saves, commits and disposes them.
            await using var unitOfWork = new EFCoreOutboxUnitOfWork<FirstMicroserviceDbContext>(
                dbContext, await dbContext.Database.BeginTransactionAsync(), JsonOutboxSerializer, TimeProvider.System);

            List<Product> testEntities = new(count);
            List<ProductAddedEvent> testEvents = new(count);

            for (int i = 0; i < count; i++)
            {
                var entity = TestDataFactory.CreateRandomTestEntity();
                testEntities.Add(entity);
            }

            dbContext.Products.AddRange(testEntities);

            // Save entity to populate ID by database
            await dbContext.SaveChangesAsync();

            for (int i = 0; i < count; i++)
            {
                var testEvent = TestDataFactory.CreateTestEntityCreatedEvent(testEntities[i]);
                testEvents.Add(testEvent);
                unitOfWork.AddOutboxMessage(testEvent);
            }

            await unitOfWork.CommitAsync();

            return (testEntities, testEvents);
        }


        public static ServiceProvider BuildServiceProvider(TestDbContextFactory<FirstMicroserviceDbContext> TestDbContextFactory,
            Action<OutboxOptions>? configure = null)
        {
            var serviceCollection = new ServiceCollection();

            // First microservice config
            serviceCollection.AddSingleton<IDbContextFactory<FirstMicroserviceDbContext>>(TestDbContextFactory);
            serviceCollection.AddOutboxServices<FirstMicroserviceDbContext>();
            serviceCollection.AddSystemTextJsonSerializer(OutboxJsonSerializerOptions);
            serviceCollection.AddSingleton(TimeProvider.System);

            // OutboxOptions: the batch size must be non-zero or the read claims LIMIT 0.
            serviceCollection.Configure<OutboxOptions>(opts =>
            {
                opts.OutboxProcessorBatchSize = 100;
                opts.OutboxProcessorFrequencySeconds = 5;
                opts.OutboxProcessorMaxParalleism = 4;
                configure?.Invoke(opts);
            });

            // Second microservice config
            serviceCollection.AddMassTransitTestHarness(cfg =>
            {
                cfg.AddConsumer<LogProductAddedEventConsumer>();
                cfg.SetTestTimeouts(TimeSpan.FromSeconds(120), TimeSpan.FromSeconds(30));
            });

            return serviceCollection.BuildServiceProvider();
        }
    }
}
