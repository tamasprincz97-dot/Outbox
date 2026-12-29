using System.Buffers;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Text.Json;
using DotNext.Buffers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;
using Princz.Outbox.Serialization.MessagePack;
using Princz.Outbox.Test.ExampleServices.IntegrationEvents;
using Princz.Outbox.Test.TestUtils;
using Princz.Outbox.Test.TestUtils.PostgreSql;
using Xunit;
using Princz.Outbox.Persistence.EFCore;
using Princz.Outbox.Persistence.Npgsql;

namespace Princz.Outbox.Test.TestCases;

/// <summary>
/// REVISION 2 and 5: every writer stores content_format, content_encoding, traceparent and correlation_id, in both layouts, and
/// both claims return them. Each layout gets its own database in the shared container, built by its migration set.
/// </summary>
public sealed class OutboxContentColumnsTests(TestDbInDockerFixture fixture) : TestDbTestBase(fixture), IAsyncLifetime
{
    // LZ4 from 1024 bytes: the small message stays plain, the large one is compressed.
    private static readonly MessagePackOutboxSerializer Serializer = MessagePackOutboxSerializer.CreateRabbitMqDefault(useLz4: true);
    private readonly Dictionary<OutboxStorageLayout, string> _databases = new();
    private readonly List<string> _created = new();

    public async Task InitializeAsync()
    {
        foreach (var layout in new[] { OutboxStorageLayout.SingleTable, OutboxStorageLayout.Split })
            _databases[layout] = await CreateDatabaseAsync(layout);
    }

    /// <summary>A new database built by <paramref name="layout"/>'s migration set, with the test message type.</summary>
    private async Task<string> CreateDatabaseAsync(OutboxStorageLayout layout)
    {
        await using var administrator = new NpgsqlConnection(TestDbContextFactory.ConnectionString);
        await administrator.OpenAsync();
        var name = "content_" + layout.ToString().ToLowerInvariant() + "_" + Guid.NewGuid().ToString("N");
        await using (var create = new NpgsqlCommand($"CREATE DATABASE {name}", administrator))
            await create.ExecuteNonQueryAsync();
        var connectionString = new NpgsqlConnectionStringBuilder(TestDbContextFactory.ConnectionString) { Database = name }.ConnectionString;
        _created.Add(connectionString);
        await using var context = CreateContext(layout, connectionString);
        await context.Database.MigrateAsync();
        await context.Database.ExecuteSqlRawAsync(
            TestSchema.In("INSERT INTO outbox.outbox_message_types (id, assembly_qualified_type_name) VALUES ({0}, {1})"),
            TestDataFactory.ProductAddedEventTypeId, typeof(ProductAddedEvent).AssemblyQualifiedName!);
        return connectionString;
    }

    public async Task DisposeAsync()
    {
        NpgsqlConnection.ClearAllPools();
        await using var administrator = new NpgsqlConnection(TestDbContextFactory.ConnectionString);
        await administrator.OpenAsync();
        foreach (var connectionString in _created)
        {
            await using var drop = new NpgsqlCommand(
                $"DROP DATABASE {new NpgsqlConnectionStringBuilder(connectionString).Database} WITH (FORCE)", administrator);
            await drop.ExecuteNonQueryAsync();
        }
    }

    internal static OutboxDbContext CreateContext(OutboxStorageLayout layout, string connectionString, IInterceptor? interceptor = null)
    {
        DbContextOptionsBuilder Configure(DbContextOptionsBuilder builder)
        {
            builder.UseNpgsql(connectionString);
            if (interceptor is not null) builder.AddInterceptors(interceptor);
            return builder;
        }
        return layout == OutboxStorageLayout.Split
            ? new OutboxSplitDbContext((DbContextOptions<OutboxSplitDbContext>)Configure(new DbContextOptionsBuilder<OutboxSplitDbContext>()).Options)
            : new OutboxDbContext((DbContextOptions<OutboxDbContext>)Configure(new DbContextOptionsBuilder<OutboxDbContext>()).Options);
    }

    internal sealed class Factory<T>(Func<T> create) : IDbContextFactory<T> where T : DbContext
    {
        public T CreateDbContext() => create();
    }

    private static async Task<IOutboxUnitOfWork> CreateWriterAsync(string writer, OutboxStorageLayout layout, string connectionString,
        NpgsqlDataSource source, IOutboxSerializer? serializer = null)
    {
        serializer ??= Serializer;
        switch (writer)
        {
            case "ef" when layout == OutboxStorageLayout.Split:
                return await new EFCoreOutboxUnitOfWorkProvider<OutboxSplitDbContext>(
                    new Factory<OutboxSplitDbContext>(() => (OutboxSplitDbContext)CreateContext(layout, connectionString)),
                    serializer, TimeProvider.System).CreateUnitOfWorkAsync();
            case "ef":
                return await new EFCoreOutboxUnitOfWorkProvider<OutboxDbContext>(
                    new Factory<OutboxDbContext>(() => CreateContext(layout, connectionString)),
                    serializer, TimeProvider.System).CreateUnitOfWorkAsync();
            case "v1" or "v1-onetrip" or "array" or "array-onetrip" or "copy":
                var mode = writer.StartsWith("array", StringComparison.Ordinal) ? OutboxWriterMode.Array
                    : writer == "copy" ? OutboxWriterMode.Copy : OutboxWriterMode.Batch;
                return await new NpgsqlOutboxUnitOfWorkProvider(source, serializer, TimeProvider.System, writerMode: mode,
                    commitWithInsert: writer.EndsWith("-onetrip", StringComparison.Ordinal), layout: layout, schema: TestSchema.Current).CreateUnitOfWorkAsync();
            default:
                throw new ArgumentOutOfRangeException(nameof(writer));
        }
    }

    private static ProductAddedEvent Message(int length) => new()
    {
        Id = length, Name = new string('n', length), CreationDate = DateTime.UtcNow, OutboxMessageId = OutboxMessageIds.New(),
    };

    public static TheoryData<OutboxStorageLayout, string> Writers()
    {
        var data = new TheoryData<OutboxStorageLayout, string>();
        foreach (var layout in new[] { OutboxStorageLayout.SingleTable, OutboxStorageLayout.Split })
        {
            foreach (var writer in new[] { "v1", "v1-onetrip", "array", "array-onetrip", "copy", "ef", "interceptor" })
            data.Add(layout, writer);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Writers))]
    public async Task EveryWriter_StoresTheSerializersFormatAndEachMessagesEncoding_AndBothClaimsReturnThem(OutboxStorageLayout layout, string writer)
    {
        var connectionString = _databases[layout];
        await using var source = NpgsqlDataSource.Create(connectionString);
        var small = Message(16);
        var large = Message(8192);
        if (writer == "interceptor")
        {
            await using var context = CreateContext(layout, connectionString, new OutboxSaveChangesInterceptor(Serializer, TimeProvider.System));
            OutboxSaveChangesInterceptor.AddPendingMessage(context, small);
            OutboxSaveChangesInterceptor.AddPendingMessage(context, large);
            await context.SaveChangesAsync();
        }
        else
        {
            await using var unit = await CreateWriterAsync(writer, layout, connectionString, source);
            unit.AddOutboxMessage(small);
            unit.AddOutboxMessage(large);
            await unit.CommitAsync();
        }

        var records = layout == OutboxStorageLayout.Split ? TestSchema.In("outbox.outbox_message_records") : TestSchema.In("outbox.outbox_messages");
        var stored = new Dictionary<Guid, (short Format, short Encoding)>();
        await using (var select = source.CreateCommand($"SELECT id, content_format, content_encoding FROM {records} WHERE id = ANY($1)"))
        {
            select.Parameters.AddWithValue(new[] { small.OutboxMessageId, large.OutboxMessageId });
            await using var reader = await select.ExecuteReaderAsync();
            while (await reader.ReadAsync()) stored[reader.GetGuid(0)] = (reader.GetInt16(1), reader.GetInt16(2));
        }
        Assert.Equal(((short)OutboxContentFormat.MessagePack, (short)OutboxContentEncoding.None), stored[small.OutboxMessageId]);
        Assert.Equal(((short)OutboxContentFormat.MessagePack, (short)OutboxContentEncoding.MessagePackLz4BlockArray), stored[large.OutboxMessageId]);

        // The large message waits in the due lane, so each claim returns one of them.
        var state = layout == OutboxStorageLayout.Split ? TestSchema.In("outbox.outbox_message_state") : TestSchema.In("outbox.outbox_messages");
        await using (var due = source.CreateCommand($"UPDATE {state} SET next_retry_at = now() - interval '1 minute' WHERE id = $1"))
        {
            due.Parameters.AddWithValue(large.OutboxMessageId);
            Assert.Equal(1, await due.ExecuteNonQueryAsync());
        }
        using var store = new NpgsqlPooledOutboxStore(source) { Schema = TestSchema.Current, Layout = layout };
        await AssertClaimAsync(store, OutboxReadLane.Fresh, small, OutboxContentEncoding.None);
        await AssertClaimAsync(store, OutboxReadLane.Due, large, OutboxContentEncoding.MessagePackLz4BlockArray);

        await using var clear = source.CreateCommand($"DELETE FROM {records}");
        await clear.ExecuteNonQueryAsync();
    }

    private static async Task AssertClaimAsync(NpgsqlOutboxStore store, OutboxReadLane lane, ProductAddedEvent expected, OutboxContentEncoding encoding)
    {
        await using var batch = await store.ReadBatchAsync(10, lane);
        var message = Assert.Single(batch.Messages);
        Assert.Equal(expected.OutboxMessageId, message.Id);
        Assert.Equal(OutboxContentFormat.MessagePack, message.Format);
        Assert.Equal(encoding, message.Encoding);
        var decoded = Assert.IsType<ProductAddedEvent>(
            Serializer.DeserializeMemory(message.Content, typeof(ProductAddedEvent), message.Format, message.Encoding));
        Assert.Equal(expected.Name, decoded.Name);
    }

    /// <summary>
    /// Per-type serializers: in one commit <see cref="ProductAddedEvent"/> stays MessagePack and <see cref="CorrelatedEvent"/>
    /// is JSON. Every writer stores each row's own format (the Array writer through its per-row statement), and the
    /// composite reads each row back by its stored format.
    /// </summary>
    [Theory]
    [MemberData(nameof(Writers))]
    public async Task EveryWriter_StoresEachTypesOwnFormat_WithPerTypeSerializers(OutboxStorageLayout layout, string writer)
    {
        var serializers = new OutboxSerializers(Serializer, s => s.For<CorrelatedEvent>(new SystemTextJsonOutboxSerializer(new JsonSerializerOptions())));
        var connectionString = _databases[layout];
        await using var source = NpgsqlDataSource.Create(connectionString);
        await using (var type = source.CreateCommand(
            TestSchema.In("INSERT INTO outbox.outbox_message_types (id, assembly_qualified_type_name) VALUES ($1, $2) ON CONFLICT DO NOTHING")))
        {
            type.Parameters.AddWithValue(CorrelatedEventTypeId);
            type.Parameters.AddWithValue(typeof(CorrelatedEvent).AssemblyQualifiedName!);
            await type.ExecuteNonQueryAsync();
        }
        var product = Message(16);
        var json = new CorrelatedEvent(OutboxMessageIds.New(), null, "json");
        if (writer == "interceptor")
        {
            await using var context = CreateContext(layout, connectionString, new OutboxSaveChangesInterceptor(serializers, TimeProvider.System));
            OutboxSaveChangesInterceptor.AddPendingMessage(context, product);
            OutboxSaveChangesInterceptor.AddPendingMessage(context, json);
            await context.SaveChangesAsync();
        }
        else
        {
            await using var unit = await CreateWriterAsync(writer, layout, connectionString, source, serializers);
            unit.AddOutboxMessage(product);
            unit.AddOutboxMessage(json);
            await unit.CommitAsync();
        }

        using var store = new NpgsqlPooledOutboxStore(source) { Schema = TestSchema.Current, Layout = layout };
        await using (var batch = await store.ReadBatchAsync(10, OutboxReadLane.Fresh))
        {
            Assert.Equal(2, batch.Messages.Count);
            var stored = batch.Messages.ToDictionary(m => m.Id);
            Assert.Equal(OutboxContentFormat.MessagePack, stored[product.OutboxMessageId].Format);
            Assert.Equal(OutboxContentFormat.Json, stored[json.OutboxMessageId].Format);
            var row = stored[json.OutboxMessageId];
            Assert.Equal("json", Assert.IsType<CorrelatedEvent>(
                serializers.DeserializeMemory(row.Content, typeof(CorrelatedEvent), row.Format, row.Encoding)).Text);
            row = stored[product.OutboxMessageId];
            Assert.Equal(product.Name, Assert.IsType<ProductAddedEvent>(
                serializers.DeserializeMemory(row.Content, typeof(ProductAddedEvent), row.Format, row.Encoding)).Name);
        }

        var records = layout == OutboxStorageLayout.Split ? TestSchema.In("outbox.outbox_message_records") : TestSchema.In("outbox.outbox_messages");
        await using var clear = source.CreateCommand($"DELETE FROM {records}");
        await clear.ExecuteNonQueryAsync();
    }

    /// <summary>REVISION 5: an event that opts in to business correlation.</summary>
    public sealed record CorrelatedEvent(Guid OutboxMessageId, Guid? CorrelationId, string Text) : IOutboxEvent, IOutboxCorrelated;

    private const int CorrelatedEventTypeId = 9501;

    static OutboxContentColumnsTests() => MessageTypeHelper.Add(CorrelatedEventTypeId, typeof(CorrelatedEvent));

    /// <summary>Starts an Activity with W3C ids, recorded or not, without any listener; disposing it restores the previous one.</summary>
    private static Activity StartActivity(bool recorded)
    {
        var activity = new Activity("enqueue").SetIdFormat(ActivityIdFormat.W3C);
        activity.ActivityTraceFlags = recorded ? ActivityTraceFlags.Recorded : ActivityTraceFlags.None;
        return activity.Start();
    }

    [Theory]
    [MemberData(nameof(Writers))]
    public async Task EveryWriter_StoresTraceparentOnlyUnderARecordedActivity_AndCorrelationOnlyForCorrelatedEvents_AndBothClaimsReturnThem(
        OutboxStorageLayout layout, string writer)
    {
        var connectionString = _databases[layout];
        await using var source = NpgsqlDataSource.Create(connectionString);
        await using (var type = source.CreateCommand(
            TestSchema.In("INSERT INTO outbox.outbox_message_types (id, assembly_qualified_type_name) VALUES ($1, $2) ON CONFLICT DO NOTHING")))
        {
            type.Parameters.AddWithValue(CorrelatedEventTypeId);
            type.Parameters.AddWithValue(typeof(CorrelatedEvent).AssemblyQualifiedName!);
            await type.ExecuteNonQueryAsync();
        }
        Activity.Current = null;
        var correlation = Guid.NewGuid();
        // Traced and uncorrelated; untraced (Activity not recorded) and correlated; neither.
        var traced = new CorrelatedEvent(OutboxMessageIds.New(), null, "traced");
        var correlated = new CorrelatedEvent(OutboxMessageIds.New(), correlation, "correlated");
        var plain = Message(32);
        string tracedParent;
        using var enqueued = new MeasuredCounter("outbox.messages_enqueued");

        if (writer == "interceptor")
        {
            await using var context = CreateContext(layout, connectionString, new OutboxSaveChangesInterceptor(Serializer, TimeProvider.System));
            using (var activity = StartActivity(recorded: true))
            {
                tracedParent = activity.Id!;
                OutboxSaveChangesInterceptor.AddPendingMessage(context, traced);
            }
            using (StartActivity(recorded: false)) OutboxSaveChangesInterceptor.AddPendingMessage(context, correlated);
            OutboxSaveChangesInterceptor.AddPendingMessage(context, plain);
            // The save runs under another recorded Activity: the traceparent is the one captured when the message was added.
            using (StartActivity(recorded: true)) await context.SaveChangesAsync();
        }
        else
        {
            await using var unit = await CreateWriterAsync(writer, layout, connectionString, source);
            using (var activity = StartActivity(recorded: true))
            {
                tracedParent = activity.Id!;
                unit.AddOutboxMessage(traced);
            }
            using (StartActivity(recorded: false)) unit.AddOutboxMessage(correlated);
            unit.AddOutboxMessage(plain);
            await unit.CommitAsync();
        }
        Assert.Equal(55, tracedParent.Length);
        Assert.Equal(3, enqueued.Total);

        var records = layout == OutboxStorageLayout.Split ? TestSchema.In("outbox.outbox_message_records") : TestSchema.In("outbox.outbox_messages");
        var stored = new Dictionary<Guid, (string? TraceParent, Guid? Correlation)>();
        await using (var select = source.CreateCommand($"SELECT id, traceparent, correlation_id FROM {records}"))
        await using (var reader = await select.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
                stored[reader.GetGuid(0)] = (reader.IsDBNull(1) ? null : reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetGuid(2));
        }
        var expected = new Dictionary<Guid, (string?, Guid?)>
        {
            [traced.OutboxMessageId] = (tracedParent, null),
            [correlated.OutboxMessageId] = (null, correlation),
            [plain.OutboxMessageId] = (null, null),
        };
        Assert.Equal(expected, stored);

        // The correlated row waits in the due lane, so each claim returns its own share.
        var state = layout == OutboxStorageLayout.Split ? TestSchema.In("outbox.outbox_message_state") : TestSchema.In("outbox.outbox_messages");
        await using (var due = source.CreateCommand($"UPDATE {state} SET next_retry_at = now() - interval '1 minute' WHERE id = $1"))
        {
            due.Parameters.AddWithValue(correlated.OutboxMessageId);
            Assert.Equal(1, await due.ExecuteNonQueryAsync());
        }
        using var store = new NpgsqlPooledOutboxStore(source) { Schema = TestSchema.Current, Layout = layout };
        var claimed = new Dictionary<Guid, (string?, Guid?)>();
        foreach (var lane in new[] { OutboxReadLane.Fresh, OutboxReadLane.Due })
        {
            await using var batch = await store.ReadBatchAsync(10, lane);
            foreach (var message in batch.Messages) claimed[message.Id] = (message.TraceParent.IsEmpty ? null : System.Text.Encoding.UTF8.GetString(message.TraceParent.Span), message.CorrelationId);
        }
        Assert.Equal(expected, claimed);

        await using var clear = source.CreateCommand($"DELETE FROM {records}");
        await clear.ExecuteNonQueryAsync();
    }

    [Theory]
    [InlineData(OutboxStorageLayout.SingleTable)]
    [InlineData(OutboxStorageLayout.Split)]
    public async Task Schema_HasNoDefaultsForTheContentColumns_AndChecksTheTraceparentLength(OutboxStorageLayout layout)
    {
        var connectionString = _databases[layout];
        await using var source = NpgsqlDataSource.Create(connectionString);
        var records = layout == OutboxStorageLayout.Split ? "outbox_message_records" : "outbox_messages";
        var columns = new Dictionary<string, (string Nullable, string? Default)>();
        await using (var command = source.CreateCommand(
            TestSchema.In("SELECT column_name, is_nullable, column_default FROM information_schema.columns WHERE table_schema = 'outbox' AND table_name = $1")))
        {
            command.Parameters.AddWithValue(records);
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
                columns[reader.GetString(0)] = (reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2));
        }
        Assert.Equal(("NO", null), columns["content_format"]);
        Assert.Equal(("NO", null), columns["content_encoding"]);
        Assert.Equal(("YES", null), columns["traceparent"]);
        Assert.Equal(("YES", null), columns["correlation_id"]);

        // A writer must name both content columns, and a traceparent must be a whole W3C value.
        var insert = layout == OutboxStorageLayout.Split
            ? TestSchema.In("INSERT INTO outbox.outbox_message_records (id, type_id, content, content_format, content_encoding, traceparent) VALUES ($1, $2, $3, 1, 0, $4)")
            : TestSchema.In("INSERT INTO outbox.outbox_messages (id, type_id, content, content_format, content_encoding, traceparent) VALUES ($1, $2, $3, 1, 0, $4)");
        await using (var bad = source.CreateCommand(insert))
        {
            bad.Parameters.AddWithValue(OutboxMessageIds.New());
            bad.Parameters.AddWithValue(TestDataFactory.ProductAddedEventTypeId);
            bad.Parameters.AddWithValue(new byte[] { 1 });
            bad.Parameters.AddWithValue("00-short");
            var error = await Assert.ThrowsAsync<PostgresException>(() => bad.ExecuteNonQueryAsync());
            Assert.Equal(PostgresErrorCodes.CheckViolation, error.SqlState);
        }
        await using (var missing = source.CreateCommand(TestSchema.In($"INSERT INTO outbox.{records} (id, type_id, content) VALUES ($1, $2, $3)")))
        {
            missing.Parameters.AddWithValue(OutboxMessageIds.New());
            missing.Parameters.AddWithValue(TestDataFactory.ProductAddedEventTypeId);
            missing.Parameters.AddWithValue(new byte[] { 1 });
            var error = await Assert.ThrowsAsync<PostgresException>(() => missing.ExecuteNonQueryAsync());
            Assert.Equal(PostgresErrorCodes.NotNullViolation, error.SqlState);
        }
    }

    [Theory]
    [InlineData(OutboxStorageLayout.SingleTable)]
    [InlineData(OutboxStorageLayout.Split)]
    public async Task Backlog_CountsDeadLettersBesideTheOldestPending(OutboxStorageLayout layout)
    {
        var connectionString = _databases[layout];
        await using var source = NpgsqlDataSource.Create(connectionString);
        await using (var unit = await CreateWriterAsync("v1", layout, connectionString, source))
        {
            unit.AddOutboxMessage(Message(8));
            unit.AddOutboxMessage(Message(8));
            unit.AddOutboxMessage(Message(8));
            await unit.CommitAsync();
        }
        var state = layout == OutboxStorageLayout.Split ? TestSchema.In("outbox.outbox_message_state") : TestSchema.In("outbox.outbox_messages");
        await using (var dead = source.CreateCommand(
            $"UPDATE {state} SET failed_permanently_on_utc = now() WHERE id IN (SELECT id FROM {state} ORDER BY id DESC LIMIT 2)"))
        {
            Assert.Equal(2, await dead.ExecuteNonQueryAsync());
        }

        using var store = new NpgsqlPooledOutboxStore(source) { Schema = TestSchema.Current, Layout = layout };

        var backlog = await store.GetBacklogAsync();

        Assert.Equal(2, backlog.DeadLetters);
        Assert.NotNull(backlog.OldestPending);
        var records = layout == OutboxStorageLayout.Split ? TestSchema.In("outbox.outbox_message_records") : TestSchema.In("outbox.outbox_messages");
        await using var clear = source.CreateCommand($"DELETE FROM {records}");
        await clear.ExecuteNonQueryAsync();
    }

    /// <summary>Sums one long counter's measurements while it lives.</summary>
    internal sealed class MeasuredCounter : IDisposable
    {
        private readonly MeterListener _listener = new();
        private long _total;
        public long Total => Interlocked.Read(ref _total);

        public MeasuredCounter(string instrument)
        {
            _listener.InstrumentPublished = (published, listener) =>
            {
                if (published.Name == instrument) listener.EnableMeasurementEvents(published);
            };
            _listener.SetMeasurementEventCallback<long>((_, value, _, _) => Interlocked.Add(ref _total, value));
            _listener.Start();
        }

        public void Dispose() => _listener.Dispose();
    }
}
