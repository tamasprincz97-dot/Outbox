using CommunityToolkit.Diagnostics;
using BenchmarkDotNet.Attributes;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Princz.Outbox.Persistence.EFCore;

namespace Princz.Outbox.Benchmark.Outbox.OutboxDatabase;

/// <summary>
/// One <c>SaveChanges</c> that inserts <see cref="Rows"/> outbox rows of 150 B through EF and commits, on a pooled context,
/// as the interceptor and the EF unit of work do. ReadBack is the mapping before fcb2f73: retry_count is
/// store-generated, so EF reads every row's value back with RETURNING. Sent is the shipped mapping, which leaves the five
/// dispatch-state columns out of the INSERT (O-6) and reads nothing. SentState is the mapping before O-6, which sends those
/// five columns with every row. All run in one build against one table, so each pair differs in one mapping setting. Every
/// save commits new ids; the reset before each iteration deletes them.
/// </summary>
[MemoryDiagnoser]
[MeasuredRun(WarmupCount = 3, IterationCount = 15, InvocationCount = OutboxDatabaseBenchmarkBase.Invocations)]
public class EfInsertOutboxMessagesBenchmark
{
    private const int TypeId = 2;
    private readonly byte[] _payload = new byte[150];
    private PooledDbContextFactory<OutboxDbContext> _sent = null!;
    private PooledDbContextFactory<ReadBackContext> _readBack = null!;
    private PooledDbContextFactory<SentStateContext> _sentState = null!;

    // Events per SaveChanges: a business transaction usually writes 5 or fewer; 100 is the batch import case.
    [Params(1, 5, 10, 100)]
    public int Rows { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        var database = OutboxDatabaseBenchmarkBase.Database().ConnectionString;
        _sent = new(new DbContextOptionsBuilder<OutboxDbContext>().UseNpgsql(database).Options);
        _readBack = new(new DbContextOptionsBuilder<ReadBackContext>().UseNpgsql(database).Options);
        _sentState = new(new DbContextOptionsBuilder<SentStateContext>().UseNpgsql(database).Options);
        Random.Shared.NextBytes(_payload);
        using (var db = _sent.CreateDbContext())
        {
            db.Database.Migrate();
            db.Database.ExecuteSqlRaw($"INSERT INTO outbox.outbox_message_types (id, assembly_qualified_type_name) VALUES ({TypeId}, 'benchmark insert') ON CONFLICT DO NOTHING");
        }
        // Each context type builds its model on first use; that belongs to neither measurement. The arms must differ in
        // these settings, or the benchmark compares a mapping with itself.
        using var sent = _sent.CreateDbContext();
        using var readBack = _readBack.CreateDbContext();
        using var sentState = _sentState.CreateDbContext();
        if (Generated(sent) != ValueGenerated.Never || Generated(sentState) != ValueGenerated.Never || Generated(readBack) != ValueGenerated.OnAdd)
            ThrowHelper.ThrowInvalidOperationException("retry_count must be ValueGenerated.Never in OutboxDbContext and SentState, and OnAdd in ReadBack.");
        if (Inserted(sent) != PropertySaveBehavior.Ignore || Inserted(sentState) != PropertySaveBehavior.Save || Inserted(readBack) != PropertySaveBehavior.Save)
            ThrowHelper.ThrowInvalidOperationException("The dispatch state must be left out of the INSERT in OutboxDbContext only.");
    }

    private static ValueGenerated Generated(DbContext db) =>
        db.Model.FindEntityType(typeof(OutboxMessageEntity))!.FindProperty(nameof(OutboxMessageEntity.RetryCount))!.ValueGenerated;

    private static PropertySaveBehavior Inserted(DbContext db) =>
        db.Model.FindEntityType(typeof(OutboxMessageEntity))!.FindProperty(nameof(OutboxMessageEntity.ProcessedOnUtc))!.GetBeforeSaveBehavior();

    [IterationSetup]
    public void Reset()
    {
        using var db = _sent.CreateDbContext();
        db.Database.ExecuteSqlRaw($"DELETE FROM outbox.outbox_messages WHERE type_id = {TypeId}");
    }

    [Benchmark(Baseline = true)] public Task<int> ReadBack() => InsertAsync(_readBack);
    [Benchmark] public Task<int> Sent() => InsertAsync(_sent);
    [Benchmark] public Task<int> SentState() => InsertAsync(_sentState);

    private async Task<int> InsertAsync<T>(IDbContextFactory<T> contexts) where T : OutboxDbContext
    {
        await using var db = await contexts.CreateDbContextAsync();
        for (var i = 0; i < Rows; i++)
        {
            db.OutboxMessages.Add(new OutboxMessageEntity
            {
                Id = OutboxMessageIds.New(),
                TypeId = TypeId,
                Content = _payload,
                ContentFormat = OutboxContentFormat.Raw,
                ContentEncoding = OutboxContentEncoding.None,
            });
        }

        return await db.SaveChangesAsync();
    }

    /// <summary>The mapping before O-6: every column, the dispatch state included, is written on insert.</summary>
    private static void SendDispatchState(ModelBuilder modelBuilder)
    {
        foreach (var property in modelBuilder.Entity<OutboxMessageEntity>().Metadata.GetProperties())
        {
            if (property.GetBeforeSaveBehavior() == PropertySaveBehavior.Ignore)
                property.SetBeforeSaveBehavior(PropertySaveBehavior.Save);
        }
    }

    /// <summary>The control: the whole mapping before fcb2f73, with retry_count generated by the store on insert.</summary>
    private sealed class ReadBackContext(DbContextOptions<ReadBackContext> options) : OutboxDbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);
            SendDispatchState(modelBuilder);
            modelBuilder.Entity<OutboxMessageEntity>().Property(e => e.RetryCount).ValueGeneratedOnAdd();
        }
    }

    /// <summary>The control for O-6: the dispatch state sent with every row.</summary>
    private sealed class SentStateContext(DbContextOptions<SentStateContext> options) : OutboxDbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);
            SendDispatchState(modelBuilder);
        }
    }
}
