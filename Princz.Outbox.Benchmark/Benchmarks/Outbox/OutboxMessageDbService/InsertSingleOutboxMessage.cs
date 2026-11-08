using BenchmarkDotNet.Attributes;
using Bogus;
using DotNext.Buffers;
using Princz.Outbox.Outbox.Database;
using Princz.Outbox.Outbox.OutboxMessage.GenerateOutboxMessageId;
using Princz.Outbox.Test.ExampleServices.FirstMicroservice.Entities;
using Princz.Outbox.Test.ExampleServices.IntegrationEvents;
using Princz.Outbox.Test.TestUtils;
using Princz.Outbox.Utils;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Npgsql;
using NpgsqlTypes;
using System.Buffers;

namespace Princz.Outbox.Benchmark.Benchmarks.Outbox.OutboxMessageDbService
{
    [MemoryDiagnoser]
    // One invocation per iteration, so IterationSetup can empty the table between writes of the same events.
    [InvocationCount(1)]
    [GcServer(true)]
    public class InsertSingleOutboxMessage
    {
        private NpgsqlDataSource _dataSource, _dataSourceMultiplex;
        private NpgsqlConnection _connection, _connectionMultiplex;
        private NpgsqlCommand _insertCommand, _insertCommandMultiplex;

        private const string _insertSql = "INSERT INTO outbox.outbox_messages " +
                "(id, occurred_on_utc, type_id, content) " +
                "VALUES($1, $2, $3, $4);";

        private IDbContextFactory<FirstMicroserviceDbContext> _contextFactory;
        private IOutboxDbService<FirstMicroserviceDbContext> _outboxDbServiceJson;
        private IOutboxDbService<FirstMicroserviceDbContext> _outboxDbServiceMemoryPack;
        private string _connectionString, _connectionStringMultiplex;

        private readonly byte[] _pooledBuffer = new byte[2048];

        private static PoolingArrayBufferWriter<byte> _poolingArrayBufferWriter;

        [Params(1000)]
        public int TotalItems { get; set; }

        public List<ProductAddedEvent> EventsList { get; set; }



        public static readonly ByteAetherUlidMessageIdGenerator _byteAetherGenerator = new ByteAetherUlidMessageIdGenerator();

        public static int Index;

        private static readonly Faker<ProductAddedEvent> _eventFaker = new Faker<ProductAddedEvent>()
            .RuleFor(x => x.Id, f => ++Index)
            .RuleFor(x => x.OutboxMessageId, f => _byteAetherGenerator.GenerateNewMessageId())
            .RuleFor(x => x.Name, f => f.Random.String2(256))
            .RuleFor(x => x.CreationDate, f => DateTime.UtcNow);

        [GlobalSetup]
        public async Task Setup()
        {
            MessageTypeHelper.ClearCache();
            MessageTypeHelper.Add(1, typeof(ProductAddedEvent));

            _poolingArrayBufferWriter = new PoolingArrayBufferWriter<byte>(ArrayPool<byte>.Shared);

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

            connectionStringBuilder.Multiplexing = true;
            connectionStringBuilder.MaxPoolSize = 10;
            connectionStringBuilder.WriteCoalescingBufferThresholdBytes = 1000;
            _connectionStringMultiplex = new string(connectionStringBuilder.ConnectionString.ToCharArray());

            _dataSource = new NpgsqlDataSourceBuilder(_connectionString).Build();
            _dataSourceMultiplex = new NpgsqlDataSourceBuilder(_connectionStringMultiplex).Build();

            var optionsBuilder = new DbContextOptionsBuilder<FirstMicroserviceDbContext>();

            optionsBuilder.UseNpgsql(_dataSource);

            _contextFactory = new PooledDbContextFactory<FirstMicroserviceDbContext>(optionsBuilder.Options, 128);
            _outboxDbServiceJson = new OutboxDbService<FirstMicroserviceDbContext>(
                _contextFactory,
                TestDataFactory.JsonOutboxSerializer,
                TimeProvider.System);

            _outboxDbServiceMemoryPack = new OutboxDbService<FirstMicroserviceDbContext>(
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

            await dbContext.SaveChangesAsync();

            dbContext.Database.ExecuteSqlRaw("VACUUM ANALYZE;");
            dbContext.Database.ExecuteSqlRaw("CHECKPOINT;");
            dbContext.Database.ExecuteSqlRaw("DISCARD ALL;");

            EventsList = new List<ProductAddedEvent>(TotalItems);

            for (int i = 0; i < TotalItems; i++)
            {
                EventsList.Add(_eventFaker.Generate());
            }

            _connection = _dataSource.OpenConnection();
            _connectionMultiplex = _dataSourceMultiplex.OpenConnection();

            _insertCommand = new NpgsqlCommand(_insertSql, _connection);
            _insertCommand.Parameters.Add(new NpgsqlParameter<Guid> { NpgsqlDbType = NpgsqlDbType.Uuid });
            _insertCommand.Parameters.Add(new NpgsqlParameter<DateTimeOffset> { NpgsqlDbType = NpgsqlDbType.TimestampTz });
            _insertCommand.Parameters.Add(new NpgsqlParameter<int> { NpgsqlDbType = NpgsqlDbType.Integer });
            _insertCommand.Parameters.Add(new NpgsqlParameter<byte[]> { NpgsqlDbType = NpgsqlDbType.Bytea });
            _insertCommand.Prepare();

            _insertCommandMultiplex = new NpgsqlCommand(_insertSql, _connection);
            _insertCommandMultiplex.Parameters.Add(new NpgsqlParameter<Guid> { NpgsqlDbType = NpgsqlDbType.Uuid });
            _insertCommandMultiplex.Parameters.Add(new NpgsqlParameter<DateTimeOffset> { NpgsqlDbType = NpgsqlDbType.TimestampTz });
            _insertCommandMultiplex.Parameters.Add(new NpgsqlParameter<int> { NpgsqlDbType = NpgsqlDbType.Integer });
            _insertCommandMultiplex.Parameters.Add(new NpgsqlParameter<byte[]> { NpgsqlDbType = NpgsqlDbType.Bytea });
            _insertCommandMultiplex.Prepare();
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
            _connectionMultiplex.Close();
            _connectionMultiplex.Dispose();
            _connection.Close();
            _connection.Dispose();
            _dataSource.Dispose();
            _dataSourceMultiplex.Dispose();
        }

        [Benchmark]
        public async Task NpgsqlInsertCommandPoolMessagePack()
        {
            for (int i = 0; i < TotalItems; i++)
            {
                var timestamp = TimeProvider.System.GetUtcNow();
                var id = _byteAetherGenerator.GenerateNewMessageId();
                var typeId = MessageTypeHelper.GetIdFromType<ProductAddedEvent>();
                var content = TestDataFactory.MemoryPackOutboxSerializer.Serialize(EventsList[i]);

                ((NpgsqlParameter<Guid>)_insertCommand.Parameters[0]).TypedValue = id;
                ((NpgsqlParameter<DateTimeOffset>)_insertCommand.Parameters[1]).TypedValue = timestamp;
                ((NpgsqlParameter<int>)_insertCommand.Parameters[2]).TypedValue = typeId;
                ((NpgsqlParameter<byte[]>)_insertCommand.Parameters[3]).TypedValue = content;

                await _insertCommand.ExecuteNonQueryAsync();
            }
        }

        [Benchmark]
        public async Task NpgsqlInsertMessagePack()
        {
            const string insertSql = "INSERT INTO outbox.outbox_messages " +
                "(id, occurred_on_utc, type_id, content) " +
                "VALUES($1, $2, $3, $4);";

            for (int i = 0; i < TotalItems; i++)
            {
                await using var connection = await _dataSource.OpenConnectionAsync();
                await using var cmd = new NpgsqlCommand(insertSql, connection);

                var timestamp = TimeProvider.System.GetUtcNow();
                var id = _byteAetherGenerator.GenerateNewMessageId();
                var typeId = MessageTypeHelper.GetIdFromType<ProductAddedEvent>();
                var content = TestDataFactory.MemoryPackOutboxSerializer.Serialize(EventsList[i]);

                cmd.Parameters.Add(new NpgsqlParameter<Guid> { NpgsqlDbType = NpgsqlDbType.Uuid, TypedValue = id });
                cmd.Parameters.Add(new NpgsqlParameter<DateTimeOffset> { NpgsqlDbType = NpgsqlDbType.TimestampTz, TypedValue = timestamp });
                cmd.Parameters.Add(new NpgsqlParameter<int> { NpgsqlDbType = NpgsqlDbType.Integer, TypedValue = typeId });
                cmd.Parameters.Add(new NpgsqlParameter<byte[]> { NpgsqlDbType = NpgsqlDbType.Bytea, TypedValue = content });

                await cmd.PrepareAsync();

                await cmd.ExecuteNonQueryAsync();
            }
        }

        [Benchmark]
        public async Task NpgsqlInsertCommandPoolMultiplexMessagePack()
        {
            for (int i = 0; i < TotalItems; i++)
            {
                var timestamp = TimeProvider.System.GetUtcNow();
                var id = _byteAetherGenerator.GenerateNewMessageId();
                var typeId = MessageTypeHelper.GetIdFromType<ProductAddedEvent>();
                var content = TestDataFactory.MemoryPackOutboxSerializer.Serialize(EventsList[i]);

                ((NpgsqlParameter<Guid>)_insertCommandMultiplex.Parameters[0]).TypedValue = id;
                ((NpgsqlParameter<DateTimeOffset>)_insertCommandMultiplex.Parameters[1]).TypedValue = timestamp;
                ((NpgsqlParameter<int>)_insertCommandMultiplex.Parameters[2]).TypedValue = typeId;
                ((NpgsqlParameter<byte[]>)_insertCommandMultiplex.Parameters[3]).TypedValue = content;

                await _insertCommandMultiplex.ExecuteNonQueryAsync();
            }
        }

        [Benchmark]
        public async Task NpgsqlInsertMultiplexMessagePack()
        {
            const string insertSql = "INSERT INTO outbox.outbox_messages " +
                "(id, occurred_on_utc, type_id, content) " +
                "VALUES($1, $2, $3, $4);";

            for (int i = 0; i < TotalItems; i++)
            {
                await using var connection = await _dataSourceMultiplex.OpenConnectionAsync();
                await using var cmd = new NpgsqlCommand(insertSql, connection);

                var timestamp = TimeProvider.System.GetUtcNow();
                var id = _byteAetherGenerator.GenerateNewMessageId();
                var typeId = MessageTypeHelper.GetIdFromType<ProductAddedEvent>();
                var content = TestDataFactory.MemoryPackOutboxSerializer.Serialize(EventsList[i]);

                cmd.Parameters.Add(new NpgsqlParameter<Guid> { NpgsqlDbType = NpgsqlDbType.Uuid, TypedValue = id });
                cmd.Parameters.Add(new NpgsqlParameter<DateTimeOffset> { NpgsqlDbType = NpgsqlDbType.TimestampTz, TypedValue = timestamp });
                cmd.Parameters.Add(new NpgsqlParameter<int> { NpgsqlDbType = NpgsqlDbType.Integer, TypedValue = typeId });
                cmd.Parameters.Add(new NpgsqlParameter<byte[]> { NpgsqlDbType = NpgsqlDbType.Bytea, TypedValue = content });

                await cmd.ExecuteNonQueryAsync();
            }
        }

        [Benchmark]
        public async Task NpgsqlInsertMultiplexContentPoolMessagePack()
        {
            const string insertSql = "INSERT INTO outbox.outbox_messages " +
                "(id, occurred_on_utc, type_id, content) " +
                "VALUES($1, $2, $3, $4);";

            for (int i = 0; i < TotalItems; i++)
            {
                await using var connection = await _dataSourceMultiplex.OpenConnectionAsync();
                await using var cmd = new NpgsqlCommand(insertSql, connection);

                _poolingArrayBufferWriter.Clear(reuseBuffer: true);
                var timestamp = TimeProvider.System.GetUtcNow();
                var id = _byteAetherGenerator.GenerateNewMessageId();
                var typeId = MessageTypeHelper.GetIdFromType<ProductAddedEvent>();
                TestDataFactory.MemoryPackOutboxSerializer.Serialize(EventsList[i], _poolingArrayBufferWriter);

                cmd.Parameters.Add(new NpgsqlParameter<Guid> { NpgsqlDbType = NpgsqlDbType.Uuid, TypedValue = id });
                cmd.Parameters.Add(new NpgsqlParameter<DateTimeOffset> { NpgsqlDbType = NpgsqlDbType.TimestampTz, TypedValue = timestamp });
                cmd.Parameters.Add(new NpgsqlParameter<int> { NpgsqlDbType = NpgsqlDbType.Integer, TypedValue = typeId });
                cmd.Parameters.Add(new NpgsqlParameter<ArraySegment<byte>> { NpgsqlDbType = NpgsqlDbType.Bytea, TypedValue = _poolingArrayBufferWriter.WrittenArray });

                await cmd.ExecuteNonQueryAsync();
            }
        }

        //[Benchmark]
        //public async Task NpgsqlInsertMultiplexJson()
        //{
        //    const string insertSql = "INSERT INTO outbox.outbox_messages " +
        //        "(id, occurred_on_utc, type_id, content) " +
        //        "VALUES($1, $2, $3, $4);";

        //    for (int i = 0; i < TotalItems; i++)
        //    {
        //        await using var connection = await _dataSourceMultiplex.OpenConnectionAsync();
        //        await using var cmd = new NpgsqlCommand(insertSql, connection);

        //        var timestamp = TimeProvider.System.GetUtcNow();
        //        var id = _byteAetherGenerator.GenerateNewMessageId();
        //        var typeId = MessageTypeHelper.GetIdFromType<ProductAddedEvent>();
        //        var content = TestDataFactory.JsonOutboxSerializer.Serialize(EventsList[i]);

        //        cmd.Parameters.Add(new NpgsqlParameter<Guid> { NpgsqlDbType = NpgsqlDbType.Uuid, TypedValue = id });
        //        cmd.Parameters.Add(new NpgsqlParameter<DateTimeOffset> { NpgsqlDbType = NpgsqlDbType.TimestampTz, TypedValue = timestamp });
        //        cmd.Parameters.Add(new NpgsqlParameter<int> { NpgsqlDbType = NpgsqlDbType.Integer, TypedValue = typeId });
        //        cmd.Parameters.Add(new NpgsqlParameter<byte[]> { NpgsqlDbType = NpgsqlDbType.Bytea, TypedValue = content });

        //        await cmd.ExecuteNonQueryAsync();
        //    }
        //}

        //[Benchmark]
        //public async Task NpgsqlInsertJson()
        //{
        //    const string insertSql = "INSERT INTO outbox.outbox_messages " +
        //        "(id, occurred_on_utc, type_id, content) " +
        //        "VALUES($1, $2, $3, $4);";

        //    for (int i = 0; i < TotalItems; i++)
        //    {
        //        await using var connection = await _dataSource.OpenConnectionAsync();
        //        await using var cmd = new NpgsqlCommand(insertSql, connection);

        //        var timestamp = TimeProvider.System.GetUtcNow();
        //        var id = _byteAetherGenerator.GenerateNewMessageId();
        //        var typeId = MessageTypeHelper.GetIdFromType<ProductAddedEvent>();
        //        var content = TestDataFactory.JsonOutboxSerializer.Serialize(EventsList[i]);

        //        cmd.Parameters.Add(new NpgsqlParameter<Guid> { NpgsqlDbType = NpgsqlDbType.Uuid, TypedValue = id });
        //        cmd.Parameters.Add(new NpgsqlParameter<DateTimeOffset> { NpgsqlDbType = NpgsqlDbType.TimestampTz, TypedValue = timestamp });
        //        cmd.Parameters.Add(new NpgsqlParameter<int> { NpgsqlDbType = NpgsqlDbType.Integer, TypedValue = typeId });
        //        cmd.Parameters.Add(new NpgsqlParameter<byte[]> { NpgsqlDbType = NpgsqlDbType.Bytea, TypedValue = content });

        //        await cmd.PrepareAsync();

        //        await cmd.ExecuteNonQueryAsync();
        //    }
        //}



        //[Benchmark]
        //public async Task EfCoreInsertJson()
        //{
        //    for (int i = 0; i < TotalItems; i++)
        //    {
        //        await using var dbContext = _outboxDbServiceJson.CreateDbContext();
        //        _outboxDbServiceJson.AddOutboxMessage(dbContext, EventsList[i]);
        //        await dbContext.SaveChangesAsync();
        //    }
        //}

        [Benchmark]
        public async Task EfCoreInsertMemoryPack()
        {
            for (int i = 0; i < TotalItems; i++)
            {
                await using var dbContext = _outboxDbServiceMemoryPack.CreateDbContext();
                _outboxDbServiceJson.AddOutboxMessage(dbContext, EventsList[i]);
                await dbContext.SaveChangesAsync();
            }
        }
    }
}
