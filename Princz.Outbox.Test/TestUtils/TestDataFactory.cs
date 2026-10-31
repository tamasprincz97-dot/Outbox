using EFCore.BulkExtensions;
using Princz.Outbox.Outbox.BackgroundService;
using Princz.Outbox.Outbox.Options;
using Princz.Outbox.Outbox.Database;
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
        public static readonly IOutboxSerializer JsonOutboxSerializer = new SystemTextJsonOutboxSerializer(OutboxJsonSerializerOptions!);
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
                OutboxMessageId = Guid.NewGuid(),
            };
        }

        public static async Task<(List<Product> testEntities, List<ProductAddedEvent> testEvents)> CreateTestDataBulk(
            IOutboxDbService<FirstMicroserviceDbContext> dbService,
            int count = 100_000,
            int batchSize = 10_000)
        {
            using var dbContext = dbService.CreateDbContext();
            using var transaction = await dbContext.Database.BeginTransactionAsync();

            var type = new OutboxMessageEntityType()
            {
                AssemblyQualifiedTypeName = typeof(ProductAddedEvent).AssemblyQualifiedName
            };

            dbContext.OutboxMessageTypes.Add(type);

            await dbContext.SaveChangesAsync();

            var objectType = MessageTypeHelper.GetTypeFromName(type.AssemblyQualifiedTypeName);

            MessageTypeHelper.Add(id: type.Id, type: objectType);

            List<Product> testEntities = new(count);
            List<ProductAddedEvent> testEvents = new(count);
            List<OutboxMessageEntity> testOutboxMessages = new(count);

            for (int i = 0; i < count; i++)
            {
                var entity = TestDataFactory.CreateRandomTestEntity();
                testEntities.Add(entity);
            }

            await dbContext.BulkInsertAsync(
                testEntities,
                new BulkConfig()
                {
                    BatchSize = batchSize,
                    PreserveInsertOrder = false,
                    SetOutputIdentity = true,
                });

            for (int i = 0; i < count; i++)
            {
                var testEvent = TestDataFactory.CreateTestEntityCreatedEvent(testEntities[i]);
                testEvents.Add(testEvent);
                var outboxMessage = dbService.CreateOutboxMessageObject(dbContext, testEvent);
                testOutboxMessages.Add(outboxMessage);
                dbContext.OutboxMessages.Add(outboxMessage);
            }

            await dbContext.BulkSaveChangesAsync();
            await transaction.CommitAsync();

            return (testEntities, testEvents);
        }


        public static async Task<(List<Product> testEntities, List<ProductAddedEvent> testEvents)> CreateTestData(IOutboxDbService<FirstMicroserviceDbContext> dbService, int count = 100)
        {
            using var dbContext = dbService.CreateDbContext();
            using var transaction = await dbContext.Database.BeginTransactionAsync();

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
                var outboxMessage = dbService.AddOutboxMessage(dbContext, testEvent);

            }

            await dbContext.SaveChangesAsync();
            await transaction.CommitAsync();

            return (testEntities, testEvents);
        }

        public static readonly JsonSerializerOptions OutboxJsonSerializerOptions = new()
        {
            WriteIndented = false,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            TypeInfoResolver = TestOutboxSerializerContext.Default
        };


        public static ServiceProvider BuildServiceProvider(TestDbContextFactory<FirstMicroserviceDbContext> TestDbContextFactory)
        {
            var serviceCollection = new ServiceCollection();

            // First microservice config
            serviceCollection.AddSingleton<IDbContextFactory<FirstMicroserviceDbContext>>(TestDbContextFactory);
            serviceCollection.AddOutboxServices<FirstMicroserviceDbContext>();
            serviceCollection.AddSystemTextJsonSerializer(OutboxJsonSerializerOptions);
            serviceCollection.AddSingleton(TimeProvider.System);

            // OutboxOptions — must be non-zero or AcquireLeaseAsync runs LIMIT 0.
            serviceCollection.Configure<OutboxOptions>(opts =>
            {
                opts.OutboxProcessorBatchSize = 100;
                opts.OutboxProcessorFrequencySeconds = 5;
                opts.OutboxProcessorMaxParalleism = 4;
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
