using BenchmarkDotNet.Attributes;
using EFCore.PostgresExtensions.Extensions;
using Princz.Outbox.Outbox.Database;
using Princz.Outbox.Outbox.GetUnprocessedMessages;
using Princz.Outbox.Outbox.Storage;
using Princz.Outbox.Test.ExampleServices.FirstMicroservice.Entities;
using Princz.Outbox.Test.ExampleServices.IntegrationEvents;
using Princz.Outbox.Test.TestUtils;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Npgsql;

namespace Princz.Outbox.Benchmark.Outbox.BackgroundService
{
    [MemoryDiagnoser]
    [ThreadingDiagnoser]
    [RankColumn]
    public class QueryUnprocessedOutboxMessagesBenchmark
    {
        private NpgsqlDataSource _dataSource;
        private NpgsqlOutboxStore _store;
        private IDbContextFactory<FirstMicroserviceDbContext> _contextFactory;
        private IOutboxDbService<FirstMicroserviceDbContext> _outboxDbService;
        private string _connectionString;

        private Guid[] _benchmarkReturn;

        [Params(1_000_000)]
        public int TotalItems { get; set; }

        [Params(10_000)]
        public int BatchSize { get; set; }

        public List<Product> EntitiesList { get; set; }

        public List<ProductAddedEvent> EventsList { get; set; }

        [GlobalSetup]
        public async Task Setup()
        {
            _benchmarkReturn = new Guid[BatchSize];

            var connectionStringBuilder = new NpgsqlConnectionStringBuilder();
            connectionStringBuilder.Host = "localhost";
            connectionStringBuilder.Port = 5432;
            connectionStringBuilder.Username = "postgres";
            connectionStringBuilder.Password = "postgres";
            connectionStringBuilder.MaxPoolSize = 100;
            connectionStringBuilder.MaxAutoPrepare = 10;
            connectionStringBuilder.Enlist = false;
            connectionStringBuilder.Database = $"outbox-benchmark";

            _connectionString = connectionStringBuilder.ConnectionString;

            var dataSourceBuilder = new NpgsqlDataSourceBuilder(_connectionString);
            _dataSource = dataSourceBuilder.Build();
            _store = new NpgsqlOutboxStore(_dataSource);

            var optionsBuilder = new DbContextOptionsBuilder<FirstMicroserviceDbContext>();

            optionsBuilder.UseNpgsql(_connectionString).UseQueryLocks();

            _contextFactory = new PooledDbContextFactory<FirstMicroserviceDbContext>(optionsBuilder.Options);
            _outboxDbService = new OutboxDbService<FirstMicroserviceDbContext>(
                _contextFactory,
                TestDataFactory.JsonOutboxSerializer,
                TimeProvider.System);

            // Setup schema and seed data
            var dbContext = _contextFactory.CreateDbContext();
            await dbContext.Database.EnsureDeletedAsync();
            await dbContext.Database.EnsureCreatedAsync();

            (EntitiesList, EventsList) = await TestDataFactory.CreateTestDataBulk(_outboxDbService, count: TotalItems);
        }

        [GlobalCleanup]
        public async Task Cleanup()
        {
            await _store.DisposeAsync();
            await _dataSource.DisposeAsync();
        }

        [IterationSetup]
        public void IterationSetup()
        {
            _benchmarkReturn = new Guid[BatchSize];
        }

        /// <summary>The production read: row locks in a transaction, pooled command, descriptors and payload slab.</summary>
        [Benchmark(Baseline = true)]
        public async Task<Guid[]> CurrentStoreReadBatch()
        {
            await using var batch = await _store.ReadBatchAsync(BatchSize);
            var messages = batch.Messages;
            for (var i = 0; i < messages.Count; i++)
                _benchmarkReturn[i] = messages[i].Id;
            return _benchmarkReturn;
        }

        [Benchmark]
        public async Task<Guid[]> EfCoreRawSqlAsyncEnumerable()
        {
            await using var dbContext = _outboxDbService.CreateDbContext();
            var index = 0;

            await using var transaction = await dbContext.Database.BeginTransactionAsync();

            await foreach (var item in GetUnprocessedMessagesService.QueryAsAsyncEnumerable(dbContext, BatchSize))
            {
                _benchmarkReturn[index++] = item.Id;
            }

            return _benchmarkReturn;
        }



        [Benchmark]
        public async Task<Guid[]> EfCoreRawSql()
        {
            await using var dbContext = _outboxDbService.CreateDbContext();

            using (var result = await OutboxDbMethods.QueryUnprocessedOutboxMessages(dbContext: dbContext, BatchSize, CancellationToken.None))
            {
                for (int j = 0; j < result.ActualCount; j++)
                {
                    _benchmarkReturn[j] = result.MemoryOwner.Span[j].Id;
                }
            }

            return _benchmarkReturn;
        }

        [Benchmark]
        public async Task<Guid[]> EfCoreLinq()
        {
            await using var dbContext = _outboxDbService.CreateDbContext();

            using (var result = await OutboxDbMethods.QueryUnprocessedOutboxMessagesLinq(dbContext, BatchSize, CancellationToken.None))
            {
                for (int j = 0; j < result.ActualCount; j++)
                {
                    _benchmarkReturn[j] = result.MemoryOwner.Span[j].Id;
                }
            }

            return _benchmarkReturn;
        }

        [Benchmark]
        public async Task<Guid[]> NpgSqlCommand()
        {
            using (var result = await OutboxDbMethods.QueryUnprocessedOutboxMessages(_dataSource, BatchSize, CancellationToken.None))
            {
                for (int j = 0; j < result.ActualCount; j++)
                {
                    _benchmarkReturn[j] = result.MemoryOwner.Span[j].Id;
                }
            }

            return _benchmarkReturn;
        }

    }
}
