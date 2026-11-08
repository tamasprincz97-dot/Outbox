using BenchmarkDotNet.Attributes;
using Princz.Outbox.Outbox.Database;
using Princz.Outbox.Outbox.OutboxMessage;
using Princz.Outbox.Outbox.Storage;
using Princz.Outbox.Utils;
using Princz.Outbox.Test.ExampleServices.FirstMicroservice.Entities;
using Princz.Outbox.Test.ExampleServices.IntegrationEvents;
using Princz.Outbox.Test.TestUtils;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Npgsql;
using System.Buffers;
using System.Data;
using System.Runtime.CompilerServices;

namespace Princz.Outbox.Benchmark.Outbox.BackgroundService
{
    [MemoryDiagnoser]
    [GcServer(true)]
    public class DataAccessModesBenchmark
    {
        private NpgsqlDataSource _dataSource;
        private NpgsqlOutboxStore _store;
        private NpgsqlConnection _connection;
        private IDbContextFactory<FirstMicroserviceDbContext> _contextFactory;
        private IOutboxDbService<FirstMicroserviceDbContext> _outboxDbService;
        private string _connectionString;

        public const string SqlQuery = "SELECT id, type_id, content FROM outbox.outbox_messages WHERE processed_on_utc IS NULL ORDER BY occurred_on_utc LIMIT $1";
        public const string SqlQueryPooling = "SELECT id, type_id, length(content), content FROM outbox.outbox_messages WHERE processed_on_utc IS NULL ORDER BY occurred_on_utc LIMIT $1";

        private Guid[] _benchmarkReturn;

        // 100 000 rows / 50 000 per batch reproduces Results/DataAccessModesBenchmark.md (the pooling entry);
        // 100 is the production default (OutboxProcessorBatchSize).
        [Params(100_000)]
        public int TotalItems { get; set; }

        [Params(100, 50_000)]
        public int BatchSize { get; set; }

        public List<Product> EntitiesList { get; set; }

        public List<ProductAddedEvent> EventsList { get; set; }

        [GlobalSetup]
        public void Setup()
        {
            _benchmarkReturn = new Guid[BatchSize];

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

            _connectionString = connectionStringBuilder.ConnectionString;

            var dataSourceBuilder = new NpgsqlDataSourceBuilder(_connectionString);
            _dataSource = dataSourceBuilder.Build();
            _store = new NpgsqlOutboxStore(_dataSource);

            var optionsBuilder = new DbContextOptionsBuilder<FirstMicroserviceDbContext>();

            optionsBuilder.UseNpgsql(_connectionString);

            _contextFactory = new PooledDbContextFactory<FirstMicroserviceDbContext>(optionsBuilder.Options);
            _outboxDbService = new OutboxDbService<FirstMicroserviceDbContext>(
                _contextFactory,
                TestDataFactory.JsonOutboxSerializer,
                TimeProvider.System);

            // Setup schema and seed data
            var dbContext = _contextFactory.CreateDbContext();
            dbContext.Database.EnsureDeleted();
            dbContext.Database.EnsureCreated();

            (EntitiesList, EventsList) = TestDataFactory.CreateTestDataBulk(_outboxDbService, count: TotalItems).GetAwaiter().GetResult();

            dbContext.Database.ExecuteSqlRaw("VACUUM ANALYZE;");
            dbContext.Database.ExecuteSqlRaw("CHECKPOINT;");
            dbContext.Database.ExecuteSqlRaw("DISCARD ALL;");
        }

        [GlobalCleanup]
        public void Cleanup()
        {
            _connection.Close();
            _connection.Dispose();
            _store.Dispose();
            _dataSource.Dispose();
        }

        [IterationSetup]
        public void IterationSetup()
        {
            _connection = _dataSource.OpenConnection();
            _benchmarkReturn = new Guid[BatchSize];
        }

        [IterationCleanup]
        public void IterationCleanup()
        {
            _connection.Close();
            _connection.Dispose();
        }

        [Benchmark]
        public async Task<Guid[]> EfCoreRawSqlAsyncEnumerable()
        {
            await using var dbContext = _outboxDbService.CreateDbContext();
            var index = 0;

            var asyncEnumerable = dbContext.Database.SqlQuery<OutboxMessageRow>(
                    $"SELECT id AS \"Id\", type_id AS \"TypeId\", content AS \"Content\" FROM outbox.outbox_messages WHERE processed_on_utc IS NULL ORDER BY occurred_on_utc LIMIT {BatchSize}")
                    .AsAsyncEnumerable();

            await foreach (var item in asyncEnumerable)
            {
                _benchmarkReturn[index++] = item.Id;
            }

            return _benchmarkReturn;
        }

        [Benchmark]
        public async Task<Guid[]> EfCoreLinqAsyncEnumerable()
        {
            await using var dbContext = _outboxDbService.CreateDbContext();
            var index = 0;

            var asyncEnumerable = dbContext.OutboxMessages
                    .Where(x => x.ProcessedOnUtc == null)
                    .OrderBy(x => x.OccurredOnUtc)
                    .Select(static x => new OutboxMessageDto
                    {
                        Id = x.Id,
                        TypeId = x.TypeId,
                        ByteArrayContent = x.Content
                    })
                    .Take(BatchSize)
                    .AsAsyncEnumerable();

            await foreach (var item in asyncEnumerable)
            {
                _benchmarkReturn[index++] = item.Id;
            }

            return _benchmarkReturn;
        }


        /// <summary>The production read path: row locks, pooled prepared command, pooled descriptors and payload slab.</summary>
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
        public async Task<Guid[]> NpgSqlCommand()
        {
            await using var command = _dataSource.CreateCommand(SqlQuery);

            command.Parameters.AddWithValue(BatchSize);

            await using (var reader = await command.ExecuteReaderAsync())
            {
                int index = 0;

                while (await reader.ReadAsync())
                {
                    var message = new OutboxMessageDto()
                    {
                        Id = reader.GetGuid(0),
                        TypeId = reader.GetInt32(1),
                        ByteArrayContent = reader.GetFieldValue<byte[]>(2)
                    };

                    _benchmarkReturn[index++] = message.Id;
                }
            }

            return _benchmarkReturn;
        }

        [Benchmark]
        public async Task<Guid[]> NpgSqlCommandPrepare()
        {
            await using var command = new NpgsqlCommand(SqlQuery, _connection)
            {
                Parameters =
                {
                    new() { Value = BatchSize }
                }
            };

            await command.PrepareAsync();

            await using (var reader = await command.ExecuteReaderAsync())
            {
                int index = 0;

                while (await reader.ReadAsync())
                {
                    var message = new OutboxMessageDto()
                    {
                        Id = reader.GetGuid(0),
                        TypeId = reader.GetInt32(1),
                        ByteArrayContent = reader.GetFieldValue<byte[]>(2)
                    };

                    _benchmarkReturn[index++] = message.Id;
                }
            }

            return _benchmarkReturn;
        }

        [Benchmark]
        public async Task<Guid[]> NpgSqlCommandPreparePooling()
        {
            await using var command = new NpgsqlCommand(SqlQueryPooling, _connection)
            {
                Parameters =
                    {
                        new() { Value = BatchSize }
                    }
            };

            await command.PrepareAsync();

            await using (var reader = await command.ExecuteReaderAsync(CommandBehavior.SequentialAccess))
            {
                int index = 0;

                while (await reader.ReadAsync())
                {
                    var guid = reader.GetGuid(0);
                    var typeId = reader.GetInt32(1);
                    var contentLength = reader.GetInt32(2);
                    using var contentBuffer = new PooledArray<byte>(contentLength);
                    reader.GetBytes(3, 0, contentBuffer.Array, 0, contentLength);

                    var message = new PooledOutboxMessageDto
                    {
                        Id = guid,
                        TypeId = typeId,
                        PooledArrayContent = contentBuffer
                    };

                    _benchmarkReturn[index++] = message.Id;
                }
            }

            return _benchmarkReturn;
        }

        [Benchmark]
        public async Task<Guid[]> NpgSqlCommandPreparePoolingV2()
        {
            await using var command = new NpgsqlCommand(
                SqlQueryPooling,
                _connection)
            {
                Parameters =
                    {
                        new() { Value = BatchSize }
                    },
            };

            await command.PrepareAsync();

            await using (var reader = await command.ExecuteReaderAsync(CommandBehavior.SequentialAccess))
            {
                int index = 0;

                while (await reader.ReadAsync())
                {
                    // Index: 0
                    // Column: Id
                    // Type: Guid
                    var guid = reader.GetGuid(0);

                    // Index: 1
                    // Column: TypeId
                    // Type: int
                    var typeId = reader.GetInt32(1);

                    // Index: 2
                    // Column: ContentLength
                    // Type: int
                    var contentLength = reader.GetInt32(2);

                    // Index: 3
                    // Column: Content
                    // Type: byte[]
                    using var contentBuffer = new PooledArray<byte>(contentLength);
                    reader.GetBytes(3, 0, contentBuffer.Array, 0, contentLength);

                    var message = new PooledOutboxMessageDto
                    {
                        Id = guid,
                        TypeId = typeId,
                        PooledArrayContent = contentBuffer
                    };

                    _benchmarkReturn[index++] = message.Id;
                }
            }

            return _benchmarkReturn;
        }

        [Benchmark]
        public async Task<Guid[]> NpgSqlCommandPreparePoolingV3()
        {
            await using var command = new NpgsqlCommand(
                SqlQueryPooling,
                _connection)
            {
                Parameters =
                    {
                        new() { Value = BatchSize }
                    },
            };

            await command.PrepareAsync();

            await using (var reader = await command.ExecuteReaderAsync(CommandBehavior.SequentialAccess))
            {
                int index = 0;

                while (await reader.ReadAsync())
                {
                    // Index: 0
                    // Column: Id
                    // Type: Guid
                    var guid = reader.GetGuid(0);

                    // Index: 1
                    // Column: TypeId
                    // Type: int
                    var typeId = reader.GetInt32(1);

                    // Index: 2
                    // Column: ContentLength
                    // Type: int
                    var contentLength = reader.GetInt32(2);

                    // Index: 3
                    // Column: Content
                    // Type: byte[]
                    using var contentBuffer = new PooledArray<byte>(contentLength);
                    reader.GetBytes(3, 0, contentBuffer.Array, 0, contentLength);

                    var message = new PooledOutboxMessageDto
                    {
                        Id = guid,
                        TypeId = typeId,
                        PooledArrayContent = contentBuffer
                    };

                    _benchmarkReturn[index++] = message.Id;
                }
            }

            return _benchmarkReturn;
        }

        [Benchmark]
        public async Task<Guid[]> NpgSqlCommandPreparePoolingV4()
        {
            await using var command = new NpgsqlCommand(
                SqlQueryPooling,
                _connection)
            {
                Parameters =
                    {
                        new() { Value = BatchSize }
                    },
            };

            await command.PrepareAsync();

            await using (var reader = await command.ExecuteReaderAsync(CommandBehavior.SequentialAccess))
            {
                int index = 0;

                while (await reader.ReadAsync())
                {
                    // Index: 0
                    // Column: Id
                    // Type: Guid
                    var guid = reader.GetGuid(0);

                    // Index: 1
                    // Column: TypeId
                    // Type: int
                    var typeId = reader.GetInt32(1);

                    // Index: 2
                    // Column: ContentLength
                    // Type: int
                    var contentLength = reader.GetInt32(2);

                    // Index: 4
                    // Column: Content
                    // Type: byte[]
                    using var contentBuffer = new PooledArray<byte>(contentLength);
                    reader.GetBytes(3, 0, contentBuffer.Array, 0, contentLength);

                    Process();

                    void Process()
                    {
                        using var message = new PooledOutboxMessageStructDto(guid, typeId, contentBuffer);
                        _benchmarkReturn[index++] = message.Id;
                    }
                }
            }

            return _benchmarkReturn;
        }

        [Benchmark]
        [SkipLocalsInit]
        public async Task<Guid[]> NpgSqlCommandPreparePoolingV5()
        {
            await using var command = new NpgsqlCommand(
                SqlQuery,
                _connection)
            {
                Parameters =
                    {
                        new() { Value = BatchSize }
                    },
            };

            await command.PrepareAsync();

            await using (var reader = await command.ExecuteReaderAsync(CommandBehavior.SequentialAccess))
            {
                int index = 0;

                while (reader.Read())
                {
                    _benchmarkReturn[index++] = ProcessRowV5(reader);
                }
            }

            return _benchmarkReturn;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Guid ProcessRowV5(NpgsqlDataReader reader) // Passed in as argument
        {
            // Index: 0
            // Column: Id
            // Type: Guid
            var guid = reader.GetGuid(0);

            // Index: 1
            // Column: TypeId
            // Type: int
            var typeId = reader.GetInt32(1);

            // Calling NpgsSqlDataReader.GetBytes with 'null' as buffer returns the size of the column
            var contentLength = (int)reader.GetBytes(2, 0, buffer: null, 0, 0);

            Span<byte> contentBuffer = stackalloc byte[contentLength];
            var contentStream = reader.GetStream(2);
#pragma warning disable CA2022 // Avoid inexact read with 'Stream.Read'
#pragma warning disable MA0060 // The value returned by Stream.Read/Stream.ReadAsync is not used
            contentStream.Read(contentBuffer);
#pragma warning restore MA0060 // The value returned by Stream.Read/Stream.ReadAsync is not used
#pragma warning restore CA2022 // Avoid inexact read with 'Stream.Read'
            using var message = new PooledOutboxMessageStructDto(guid, typeId, contentBuffer);

            return guid;
        }

        [Benchmark]
        public async Task<Guid[]> NpgSqlCommandPreparePoolingV6()
        {
            await using var command = new NpgsqlCommand(
                SqlQuery,
                _connection)
            {
                Parameters = { new NpgsqlParameter<int> { Value = BatchSize } }
            };

            await command.PrepareAsync();

            await using (var reader = await command.ExecuteReaderAsync(CommandBehavior.SequentialAccess))
            {
                int index = 0;

                var contentBuffer = ArrayPool<byte>.Shared.Rent(1024);

                while (reader.Read())
                {
                    ProcessRow(reader, ref contentBuffer, ref index, _benchmarkReturn);
                }

                ArrayPool<byte>.Shared.Return(contentBuffer);
            }

            return _benchmarkReturn;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void ProcessRow(
            NpgsqlDataReader reader,
            ref byte[] sharedBuffer,
            ref int index,
            Guid[] returnArray) // Passed in as argument
        {
            // Index: 0
            // Column: Id
            // Type: Guid
            var guid = reader.GetGuid(0);

            // Index: 1
            // Column: TypeId
            // Type: int
            var typeId = reader.GetInt32(1);

            // Calling NpgsSqlDataReader.GetBytes with 'null' as buffer returns the size of the column
            var contentLength = (int)reader.GetBytes(2, 0, buffer: null, 0, 0);

            if (contentLength > sharedBuffer.Length)
            {
                ArrayPool<byte>.Shared.Return(sharedBuffer);
                sharedBuffer = ArrayPool<byte>.Shared.Rent(contentLength);
            }

            reader.GetBytes(2, 0, sharedBuffer, 0, contentLength);

            var contentSpan = sharedBuffer.AsSpan(0, contentLength);

            // Using ref struct safely in static sync context
            using var message = new PooledOutboxMessageStructDto(guid, typeId, contentSpan);

            // Writing to the passed array
            returnArray[index++] = message.Id;
        }
    }

    /// <summary>Row type for the EF raw-SQL variant; SqlQuery maps columns by alias.</summary>
    public sealed class OutboxMessageRow
    {
        public Guid Id { get; set; }
        public int TypeId { get; set; }
        public byte[] Content { get; set; } = [];
    }
}
