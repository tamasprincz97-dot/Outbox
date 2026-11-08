using BenchmarkDotNet.Attributes;
using Bogus;
using DotNext.Buffers;
using Princz.Outbox.Outbox.Database;
using Princz.Outbox.Outbox.OutboxMessage.GenerateOutboxMessageId;
using Princz.Outbox.Outbox.UnitOfWork.EFCore;
using Princz.Outbox.Outbox.UnitOfWork.Npgsql;
using Princz.Outbox.Test.ExampleServices.FirstMicroservice.Entities;
using Princz.Outbox.Test.ExampleServices.IntegrationEvents;
using Princz.Outbox.Test.TestUtils;
using Princz.Outbox.Utils;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Npgsql;
using NpgsqlTypes;

namespace Princz.Outbox.Benchmark.Benchmarks.Outbox.OutboxMessageDbService
{
    [MemoryDiagnoser]
    // One invocation per iteration, so IterationSetup can empty the table between writes of the same events.
    [InvocationCount(1)]
    [GcServer(true)]
    public class InsertOutboxMessageBatch
    {
        private NpgsqlDataSource _dataSource;
        private NpgsqlConnection _connection;
        private NpgsqlCommand _insertCommand;

        private NpgsqlOutboxUnitOfWorkProvider _npgsqlOutboxUnitOfWorkProvider;
        private EFCoreOutboxUnitOfWorkProvider<FirstMicroserviceDbContext> _eFCoreOutboxUnitOfWorkProvider;

        private const string _insertSql = "INSERT INTO outbox.outbox_messages " +
                "(id, occurred_on_utc, type_id, content) " +
                "VALUES($1, $2, $3, $4);";

        private IDbContextFactory<FirstMicroserviceDbContext> _contextFactory;

        private string _connectionString;

        [Params(1000)]
        public int TotalItems { get; set; }

        [Params(10)]
        public int BatchSize { get; set; }

        public static int TestIndex { get; set; }

        public List<ProductAddedEvent> EventsList { get; set; }

        public static readonly ByteAetherUlidMessageIdGenerator _byteAetherGenerator = new ByteAetherUlidMessageIdGenerator();
        private static readonly MemoryAllocator<byte> _unmanagedMemoryAllocator = UnmanagedMemoryPool<byte>.Shared.ToAllocator();

        private static readonly Faker<ProductAddedEvent> _eventFaker = new Faker<ProductAddedEvent>()
            .RuleFor(x => x.Id, f => ++TestIndex)
            .RuleFor(x => x.OutboxMessageId, f => _byteAetherGenerator.GenerateNewMessageId())
            .RuleFor(x => x.Name, f => f.Random.String2(256))
            .RuleFor(x => x.CreationDate, f => DateTime.UtcNow);

        [GlobalSetup]
        public void Setup()
        {


            MessageTypeHelper.ClearCache();
            MessageTypeHelper.Add(1, typeof(ProductAddedEvent));

            var connectionStringBuilder = new NpgsqlConnectionStringBuilder
            {
                Host = "localhost",
                Port = 5432,
                Username = "postgres",
                Password = "postgres",
                MaxPoolSize = 100,
                MaxAutoPrepare = 10,
                Enlist = false,
                Database = $"outbox-benchmark",

                CommandTimeout = 300, // 5 minutes
                Timeout = 60
            };

            _connectionString = new string(connectionStringBuilder.ConnectionString.ToCharArray());
            _dataSource = new NpgsqlDataSourceBuilder(_connectionString).Build();

            _npgsqlOutboxUnitOfWorkProvider = new NpgsqlOutboxUnitOfWorkProvider(
                _dataSource,
                TestDataFactory.MemoryPackOutboxSerializer,
                TimeProvider.System);

            var optionsBuilder = new DbContextOptionsBuilder<FirstMicroserviceDbContext>();

            optionsBuilder.UseNpgsql(_dataSource);

            _contextFactory = new PooledDbContextFactory<FirstMicroserviceDbContext>(optionsBuilder.Options, 128);

            _eFCoreOutboxUnitOfWorkProvider = new EFCoreOutboxUnitOfWorkProvider<FirstMicroserviceDbContext>(
                _contextFactory,
                TestDataFactory.MemoryPackOutboxSerializer,
                TimeProvider.System);

            // Setup schema and seed data
            var dbContext = _contextFactory.CreateDbContext();
            dbContext.Database.EnsureDeleted();
            dbContext.Database.EnsureCreated();

            dbContext.OutboxMessageTypes.Add(new OutboxMessageEntityType()
            {
                Id = 1,
                AssemblyQualifiedTypeName = typeof(ProductAddedEvent).AssemblyQualifiedName
            });

            dbContext.SaveChanges();

            dbContext.Database.ExecuteSqlRaw("VACUUM ANALYZE;");
            dbContext.Database.ExecuteSqlRaw("CHECKPOINT;");
            dbContext.Database.ExecuteSqlRaw("DISCARD ALL;");

            EventsList = new List<ProductAddedEvent>(TotalItems);

            for (int i = 0; i < TotalItems; i++)
            {
                EventsList.Add(_eventFaker.Generate());
            }

            _connection = _dataSource.OpenConnection();

            _insertCommand = new NpgsqlCommand(_insertSql, _connection);
            _insertCommand.Parameters.Add(new NpgsqlParameter<Guid> { NpgsqlDbType = NpgsqlDbType.Uuid });
            _insertCommand.Parameters.Add(new NpgsqlParameter<DateTimeOffset> { NpgsqlDbType = NpgsqlDbType.TimestampTz });
            _insertCommand.Parameters.Add(new NpgsqlParameter<int> { NpgsqlDbType = NpgsqlDbType.Integer });
            _insertCommand.Parameters.Add(new NpgsqlParameter<ReadOnlyMemory<byte>> { NpgsqlDbType = NpgsqlDbType.Bytea });
            _insertCommand.Prepare();
        }

        // Every invocation writes the same events, and an event's id is its row id.
        [IterationSetup]
        public void ClearMessages()
        {
            using var command = _dataSource.CreateCommand("TRUNCATE outbox.outbox_messages");
            command.ExecuteNonQuery();
        }

        [GlobalCleanup]
        public void Cleanup()
        {
            _connection.Close();
            _connection.Dispose();
            _dataSource.Dispose();
        }

        //[Benchmark]
        //public async Task EfCoreOutboxUnitOfWork()
        //{
        //    int index = 0;

        //    for (int i = 0; i < (TotalItems / BatchSize); i++)
        //    {
        //        await using var unitOfWork = await _eFCoreOutboxUnitOfWorkProvider.CreateUnitOfWork();

        //        for (int j = index; j < index + BatchSize; j++)
        //        {
        //            unitOfWork.AddOutboxMessage<ProductAddedEvent>(EventsList[j]);
        //        }
        //        index += BatchSize;

        //        await unitOfWork.CommitAsync();
        //    }
        //}

        //[Benchmark]
        //public async Task NpgsqlOutboxUnitOfWork()
        //{
        //    int index = 0;

        //    for (int i = 0; i < (TotalItems / BatchSize); i++)
        //    {
        //        await using var unitOfWork = await _npgsqlOutboxUnitOfWorkProvider.CreateUnitOfWork();

        //        for (int j = index; j < index + BatchSize; j++)
        //        {
        //            unitOfWork.AddOutboxMessage<ProductAddedEvent>(EventsList[j]);
        //        }
        //        index += BatchSize;

        //        await unitOfWork.CommitAsync();
        //    }
        //}

        [Benchmark]
        public async Task NpgsqlOutboxUnitOfWork_UnmanagerBufferWriter()
        {
            int index = 0;

            for (int i = 0; i < (TotalItems / BatchSize); i++)
            {
                await using var unitOfWork = await _npgsqlOutboxUnitOfWorkProvider.CreateUnitOfWork();

                for (int j = index; j < index + BatchSize; j++)
                {
                    unitOfWork.AddOutboxMessage<ProductAddedEvent>(EventsList[j]);
                }
                index += BatchSize;

                await unitOfWork.CommitAsync();
            }
        }
    }
}
