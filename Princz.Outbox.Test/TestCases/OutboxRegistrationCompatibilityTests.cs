using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Logging;
using Npgsql;
using Princz.Outbox.Outbox.BackgroundService;
using Princz.Outbox.Outbox.Options;
using Princz.Outbox.Outbox.Storage;
using Princz.Outbox.Outbox.UnitOfWork;
using Princz.Outbox.Outbox.UnitOfWork.Npgsql;
using Princz.Outbox.Serialization;
using Princz.Outbox.Test.ExampleServices.FirstMicroservice.Entities;
using Princz.Outbox.Test.TestContainers;
using Princz.Outbox.Test.TestUtils.PostgreSql;
using Princz.Outbox.Outbox.Cleanup;
using Microsoft.Extensions.Hosting;
using System.Reflection;
using Xunit;

namespace Princz.Outbox.Test.TestCases;

public class OutboxRegistrationCompatibilityTests
{
    [Fact]
    public void PublicEntryPoints_Exist()
    {
        Assert.NotNull(typeof(OutboxDispatcher).GetConstructor([
            typeof(IOutboxStore), typeof(IOutboxPublisher), typeof(IOptions<OutboxOptions>), typeof(ILogger<OutboxDispatcher>), typeof(TimeProvider)]));
        Assert.NotNull(typeof(OutboxServiceCollectionExtensions).GetMethod(nameof(OutboxServiceCollectionExtensions.AddNpgsqlOutboxServices), [
            typeof(IServiceCollection), typeof(NpgsqlDataSource), typeof(OutboxWriterMode), typeof(NpgsqlDataSource),
            typeof(OutboxDispatchConnections)]));
        Assert.Equal(typeof(IServiceCollection), typeof(OutboxServiceCollectionExtensions).GetMethod(nameof(OutboxServiceCollectionExtensions.AddNpgsqlOutboxServices))!.ReturnType);
        Assert.NotNull(typeof(NpgsqlPooledOutboxStore).GetConstructor([typeof(NpgsqlDataSource)]));
    }

    [Fact]
    public async Task ProducerAndStore_DefaultRegistrationDoesNotRequireExplicitOptionsConfiguration()
    {
        using var source = NpgsqlDataSource.Create("Host=localhost;Database=unused;Username=unused");
        var services = new ServiceCollection();
        services.AddSingleton<IOutboxSerializer>(new SystemTextJsonOutboxSerializer(new()));
        services.AddNpgsqlOutboxServices(source);
        await using var provider = services.BuildServiceProvider();
        Assert.NotNull(provider.GetRequiredService<IOutboxUnitOfWorkProvider>());
        Assert.NotNull(provider.GetRequiredService<IOutboxStore>());
        Assert.Equal(100, provider.GetRequiredService<IOptions<OutboxOptions>>().Value.BatchSize);
    }

    [Theory]
    [InlineData(OutboxDispatchConnections.Pooled, typeof(NpgsqlPooledOutboxStore), false)]
    [InlineData(OutboxDispatchConnections.Lanes, typeof(NpgsqlLaneOutboxStore), false)]
    [InlineData(OutboxDispatchConnections.Pooled, typeof(NpgsqlPooledOutboxStore), true)]
    [InlineData(OutboxDispatchConnections.Lanes, typeof(NpgsqlLaneOutboxStore), true)]
    public async Task DispatchConnections_SelectTheStore(OutboxDispatchConnections connections, Type expected, bool deleteOnComplete)
    {
        using var source = NpgsqlDataSource.Create("Host=localhost;Database=unused;Username=unused");
        var services = new ServiceCollection();
        services.AddSingleton<IOutboxSerializer>(new SystemTextJsonOutboxSerializer(new()));
        services.AddNpgsqlOutboxServices(source, connections: connections);
        // After the store registration: the opt-in is read when the store is built.
        if (deleteOnComplete) services.AddOutboxCompletion(OutboxCompletion.DeleteMessage);
        await using var provider = services.BuildServiceProvider();
        var store = (NpgsqlOutboxStore)provider.GetRequiredService<IOutboxStore>();
        Assert.IsType(expected, store);
        Assert.Equal(deleteOnComplete ? OutboxCompletion.DeleteMessage : OutboxCompletion.MarkProcessed, store.Completion);
    }

    [Fact]
    public void AddOutboxCompletion_DeleteState_RequiresSplit_AtRegistrationOrResolve()
    {
        // Layout registered first: the completion call throws.
        var services = new ServiceCollection();
        services.AddOutboxStorageLayout(OutboxStorageLayout.SingleTable);
        Assert.Throws<ArgumentException>(() => services.AddOutboxCompletion(OutboxCompletion.DeleteState));
        // Completion first: the layout call throws.
        services = new ServiceCollection();
        services.AddOutboxCompletion(OutboxCompletion.DeleteState);
        Assert.Throws<ArgumentException>(() => services.AddOutboxStorageLayout(OutboxStorageLayout.SingleTable));
        // No layout registered (SingleTable by default): the store throws when it is built.
        using var source = NpgsqlDataSource.Create("Host=localhost;Database=unused;Username=unused");
        services = new ServiceCollection();
        services.AddSingleton<IOutboxSerializer>(new SystemTextJsonOutboxSerializer(new()));
        services.AddOutboxCompletion(OutboxCompletion.DeleteState);
        services.AddNpgsqlOutboxServices(source);
        using (var provider = services.BuildServiceProvider())
            Assert.Throws<ArgumentException>(() => provider.GetRequiredService<IOutboxStore>());
        // Split: accepted.
        services = new ServiceCollection();
        services.AddSingleton<IOutboxSerializer>(new SystemTextJsonOutboxSerializer(new()));
        services.AddOutboxCompletion(OutboxCompletion.DeleteState);
        services.AddOutboxStorageLayout(OutboxStorageLayout.Split);
        services.AddNpgsqlOutboxServices(source);
        using (var provider = services.BuildServiceProvider())
            Assert.Equal(OutboxCompletion.DeleteState, ((NpgsqlOutboxStore)provider.GetRequiredService<IOutboxStore>()).Completion);
    }

    [Theory]
    [InlineData(OutboxDispatchConnections.Pooled, typeof(NpgsqlPooledOutboxStore), false)]
    [InlineData(OutboxDispatchConnections.Lanes, typeof(NpgsqlLaneOutboxStore), false)]
    [InlineData(OutboxDispatchConnections.Pooled, typeof(NpgsqlPooledOutboxStore), true)]
    [InlineData(OutboxDispatchConnections.Lanes, typeof(NpgsqlLaneOutboxStore), true)]
    public async Task DispatchConnections_SelectTheStore_ForADbContext(OutboxDispatchConnections connections, Type expected, bool deleteOnComplete)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        if (deleteOnComplete) services.AddOutboxCompletion(OutboxCompletion.DeleteMessage);
        services.AddSingleton<IDbContextFactory<FirstMicroserviceDbContext>>(
            new TestDbContextFactory<FirstMicroserviceDbContext>("Host=localhost;Database=unused;Username=unused"));
        services.AddOutboxServices<FirstMicroserviceDbContext>(connections);
        await using var provider = services.BuildServiceProvider();
        var store = (NpgsqlOutboxStore)provider.GetRequiredService<IOutboxStore>();
        Assert.IsType(expected, store);
        Assert.Equal(deleteOnComplete ? OutboxCompletion.DeleteMessage : OutboxCompletion.MarkProcessed, store.Completion);
    }

    // §6 test 9 ----------------------------------------------------------------------------------------------------------

    private const string Unused = "Host=localhost;Database=unused;Username=unused";

    private static OutboxLayoutSql SqlOf(object owner, string member) => (OutboxLayoutSql)(owner.GetType()
        .GetField(member, BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(owner)
        ?? typeof(NpgsqlOutboxStore).GetProperty(member, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(owner)!);

    [Theory]
    [InlineData(OutboxDispatchConnections.Pooled)]
    [InlineData(OutboxDispatchConnections.Lanes)]
    public async Task NpgsqlPath_WithTheLayoutMarker_GivesTheStoreWriterAndRetentionTheSplitStatements(OutboxDispatchConnections connections)
    {
        using var source = NpgsqlDataSource.Create(Unused);
        var services = new ServiceCollection();
        services.AddSingleton<IOutboxSerializer>(new SystemTextJsonOutboxSerializer(new()));
        services.AddNpgsqlOutboxServices(source, connections: connections);
        services.AddOutboxStorageLayout(OutboxStorageLayout.Split);
        await using var provider = services.BuildServiceProvider();
        var store = provider.GetRequiredService<IOutboxStore>();
        Assert.Same(OutboxLayoutSql.Split, SqlOf(store, "Sql"));
        Assert.Same(OutboxLayoutSql.Split, SqlOf(provider.GetRequiredService<IOutboxUnitOfWorkProvider>(), "_sql"));
        Assert.Same(store, provider.GetRequiredService<IOutboxRetention>());
    }

    [Fact]
    public async Task EfPath_WithASplitContext_IsSplitWithoutAMarker()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IDbContextFactory<FirstMicroserviceDbContext>>(
            new TestDbContextFactory<FirstMicroserviceDbContext>(Unused, implementation: typeof(SplitTestDbContext)));
        services.AddOutboxServices<FirstMicroserviceDbContext>();
        await using var provider = services.BuildServiceProvider();
        var store = provider.GetRequiredService<IOutboxStore>();
        Assert.Same(OutboxLayoutSql.Split, SqlOf(store, "Sql"));
        Assert.Same(store, provider.GetRequiredService<IOutboxRetention>());
    }

    [Fact]
    public async Task CleanupService_ResolvesOnTheNpgsqlOnlyPath()
    {
        using var source = NpgsqlDataSource.Create(Unused);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IOutboxSerializer>(new SystemTextJsonOutboxSerializer(new()));
        services.AddNpgsqlOutboxServices(source);
        services.AddOutboxCleanupService();
        await using var provider = services.BuildServiceProvider();
        Assert.Single(provider.GetServices<IHostedService>().OfType<OutboxCleanupService>());
    }

    [Fact]
    public async Task CustomStoreAndRetention_RegisteredFirst_Win()
    {
        using var source = NpgsqlDataSource.Create(Unused);
        var custom = new CustomStore();
        var services = new ServiceCollection();
        services.AddSingleton<IOutboxSerializer>(new SystemTextJsonOutboxSerializer(new()));
        services.AddSingleton<IOutboxStore>(custom);
        services.AddSingleton<IOutboxRetention>(custom);
        services.AddNpgsqlOutboxServices(source);
        services.AddOutboxStorageLayout(OutboxStorageLayout.Split);
        await using var provider = services.BuildServiceProvider();
        Assert.Same(custom, provider.GetRequiredService<IOutboxStore>());
        Assert.Same(custom, provider.GetRequiredService<IOutboxRetention>());
    }

    private sealed class CustomStore : IOutboxStore, IOutboxRetention
    {
        public ValueTask<IOutboxReadBatch> ReadBatchAsync(int batchSize, OutboxReadLane lane = OutboxReadLane.Fresh, CancellationToken ct = default) => throw new NotSupportedException();
        public ValueTask<IReadOnlyList<OutboxDeadLetter>> GetDeadLettersAsync(int limit, CancellationToken ct = default) => throw new NotSupportedException();
        public ValueTask<int> ReplayAsync(Guid id, CancellationToken ct = default) => throw new NotSupportedException();
        public ValueTask<OutboxBacklog> GetBacklogAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public ValueTask<OutboxPurged> PurgeAsync(DateTime processedBefore, DateTime failedBefore, DateTime inboxBefore, int batchSize, CancellationToken ct = default) => throw new NotSupportedException();
    }
}
