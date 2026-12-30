using Princz.Outbox.Test.TestUtils;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Logging;
using Npgsql;
using Princz.Outbox.Test.ExampleServices.FirstMicroservice.Entities;
using Princz.Outbox.Test.TestContainers;
using Princz.Outbox.Test.TestUtils.PostgreSql;
using Microsoft.Extensions.Hosting;
using System.Reflection;
using Xunit;
using Princz.Outbox.Persistence.EFCore;
using Princz.Outbox.Persistence.Npgsql;

namespace Princz.Outbox.Test.TestCases;

public class OutboxRegistrationCompatibilityTests
{
    [Fact]
    public void PublicEntryPoints_Exist()
    {
        Assert.NotNull(typeof(OutboxDispatcher).GetConstructor([
            typeof(IOutboxStore), typeof(IOutboxPublisher), typeof(IOptions<OutboxOptions>), typeof(ILogger<OutboxDispatcher>), typeof(TimeProvider)]));
        Assert.NotNull(typeof(NpgsqlOutboxServiceCollectionExtensions).GetMethod(nameof(NpgsqlOutboxServiceCollectionExtensions.AddNpgsqlOutboxServices), [
            typeof(IServiceCollection), typeof(NpgsqlDataSource), typeof(OutboxWriterMode), typeof(NpgsqlDataSource),
            typeof(OutboxDispatchConnections)]));
        Assert.Equal(typeof(IServiceCollection), typeof(NpgsqlOutboxServiceCollectionExtensions).GetMethod(nameof(NpgsqlOutboxServiceCollectionExtensions.AddNpgsqlOutboxServices))!.ReturnType);
        Assert.NotNull(typeof(NpgsqlPooledOutboxStore).GetConstructor([typeof(NpgsqlDataSource)]));
    }

    [Fact]
    public void InboxRegistration_AllowsTheSameConfigurationAndRejectsConflicts()
    {
        using var source = NpgsqlDataSource.Create(Unused);
        using var other = NpgsqlDataSource.Create(Unused);

        var direct = new ServiceCollection();
        direct.AddTestSchema().AddNpgsqlInboxServices(source);
        direct.AddTestSchema().AddNpgsqlInboxServices(source, lockWaitTimeout: null);
        Assert.Single(direct, static service => service.ServiceType == typeof(IInboxRepository));
        Assert.Throws<InvalidOperationException>(() => direct.AddTestSchema().AddNpgsqlInboxServices(other));
        Assert.Throws<InvalidOperationException>(() => direct.AddTestSchema().AddNpgsqlInboxServices(source, TimeSpan.FromSeconds(1)));
        Assert.Throws<InvalidOperationException>(() => direct.AddInboxServices<FirstMicroserviceDbContext>());

        var ef = new ServiceCollection();
        ef.AddInboxServices<FirstMicroserviceDbContext>();
        ef.AddInboxServices<FirstMicroserviceDbContext>();
        Assert.Single(ef, static service => service.ServiceType == typeof(IInboxRepository));
        Assert.Throws<InvalidOperationException>(() => ef.AddInboxServices());
        Assert.Throws<InvalidOperationException>(() => ef.AddTestSchema().AddNpgsqlInboxServices(source));
        Assert.Throws<InvalidOperationException>(() => ef.AddInboxServicesOnSharedContext<FirstMicroserviceDbContext>());
        Assert.Throws<ArgumentOutOfRangeException>(() => new ServiceCollection().AddInboxServices(TimeSpan.Zero));

        var shared = new ServiceCollection();
        shared.AddInboxServicesOnSharedContext<FirstMicroserviceDbContext>(TimeSpan.FromSeconds(1));
        shared.AddInboxServicesOnSharedContext<FirstMicroserviceDbContext>(TimeSpan.FromSeconds(1));
        Assert.Single(shared, static service => service.ServiceType == typeof(IInboxRepository));
        Assert.Throws<InvalidOperationException>(() => shared.AddInboxServicesOnSharedContext<FirstMicroserviceDbContext>());
        Assert.Throws<InvalidOperationException>(() => shared.AddInboxServicesOnSharedContext<OutboxDbContext>(TimeSpan.FromSeconds(1)));
        Assert.Throws<InvalidOperationException>(() => shared.AddInboxServices<FirstMicroserviceDbContext>(TimeSpan.FromSeconds(1)));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new ServiceCollection().AddInboxServicesOnSharedContext<OutboxDbContext>(TimeSpan.Zero));

        // The older form checks less, so it does not stand in for the new one.
        var older = new ServiceCollection();
        older.AddInboxServices();
        Assert.Throws<InvalidOperationException>(() => older.AddInboxServicesOnSharedContext<OutboxDbContext>());
    }

    // With a transient context the inbox would commit its marker on one object and lose the handler's work on another.
    [Fact]
    public async Task InboxOnTheSharedContext_RefusesATransientContext_AddInboxServicesDoesNot()
    {
        var shared = new ServiceCollection();
        shared.AddDbContext<FirstMicroserviceDbContext>(o => o.UseNpgsql(Unused), ServiceLifetime.Transient);
        shared.AddInboxServicesOnSharedContext<FirstMicroserviceDbContext>();
        await using var provider = shared.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var error = Assert.Throws<InvalidOperationException>(() => scope.ServiceProvider.GetRequiredService<IInboxRepository>());
        Assert.Contains("scoped", error.Message, StringComparison.Ordinal);

        var older = new ServiceCollection();
        older.AddDbContext<OutboxDbContext, FirstMicroserviceDbContext>(o => o.UseNpgsql(Unused), ServiceLifetime.Transient);
        older.AddInboxServices();
        await using var olderProvider = older.BuildServiceProvider();
        await using var olderScope = olderProvider.CreateAsyncScope();
        Assert.NotNull(olderScope.ServiceProvider.GetRequiredService<IInboxRepository>());
    }

    [Fact]
    public void DispatcherRegistration_RejectsAPreexistingScopedDispatcher()
    {
        var services = new ServiceCollection();
        services.AddScoped<OutboxDispatcher>();
        var exception = Assert.Throws<InvalidOperationException>(() => services.AddOutboxDispatcher());
        Assert.Contains("OutboxDispatcher must be registered as a singleton", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Pipeline_RejectsAScopedDispatcher_EvenWithoutContainerScopeValidation()
    {
        await using var source = NpgsqlDataSource.Create("Host=localhost;Database=unused;Username=unused");
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IOutboxSerializer>(new SystemTextJsonOutboxSerializer(new()));
        services.AddTestSchema().AddNpgsqlOutboxServices(source);
        services.AddSingleton<IOutboxPublisher, UnusedPublisher>();
        services.AddScoped<OutboxDispatcher>();
        await using var provider = services.BuildServiceProvider();
        var pipeline = provider.GetRequiredService<OutboxPipeline>();

        var error = await Assert.ThrowsAsync<InvalidOperationException>(async () => await pipeline.DispatchAsync());
        Assert.Contains("OutboxDispatcher must be registered as a singleton", error.Message, StringComparison.Ordinal);
    }

    private sealed class UnusedPublisher : IOutboxPublisher
    {
        public ValueTask<OutboxPublishResult> PublishAsync(OutboxStoredMessage message, CancellationToken ct = default) =>
            throw new NotSupportedException();
    }

    [Fact]
    public async Task ProducerAndStore_DefaultRegistrationDoesNotRequireExplicitOptionsConfiguration()
    {
        using var source = NpgsqlDataSource.Create("Host=localhost;Database=unused;Username=unused");
        var services = new ServiceCollection();
        services.AddSingleton<IOutboxSerializer>(new SystemTextJsonOutboxSerializer(new()));
        services.AddTestSchema().AddNpgsqlOutboxServices(source);
        await using var provider = services.BuildServiceProvider();
        Assert.NotNull(provider.GetRequiredService<IOutboxUnitOfWorkProvider>());
        Assert.NotNull(provider.GetRequiredService<IOutboxStore>());
        Assert.Equal(100, provider.GetRequiredService<IOptions<OutboxOptions>>().Value.BatchSize);
    }

    // null: no AddOutboxCompletion call, so the default (MarkProcessed, since 0.1.1). DeleteMessage was the 0.1.0 default.
#pragma warning disable CS0618 // Verify compatibility with existing Lanes configurations.
    public static TheoryData<OutboxDispatchConnections, Type, OutboxCompletion?> ConnectionsAndCompletion() => new()
    {
        { OutboxDispatchConnections.Pooled, typeof(NpgsqlPooledOutboxStore), null },
        { OutboxDispatchConnections.Lanes, typeof(NpgsqlLaneOutboxStore), null },
        { OutboxDispatchConnections.Pooled, typeof(NpgsqlPooledOutboxStore), OutboxCompletion.DeleteMessage },
        { OutboxDispatchConnections.Lanes, typeof(NpgsqlLaneOutboxStore), OutboxCompletion.DeleteMessage },
        { OutboxDispatchConnections.Pooled, typeof(NpgsqlPooledOutboxStore), OutboxCompletion.DeleteInline },
        { OutboxDispatchConnections.Lanes, typeof(NpgsqlLaneOutboxStore), OutboxCompletion.DeleteInline },
    };

#pragma warning restore CS0618

    [Theory]
    [MemberData(nameof(ConnectionsAndCompletion))]
    public async Task DispatchConnections_SelectTheStore(OutboxDispatchConnections connections, Type expected, OutboxCompletion? completion)
    {
        using var source = NpgsqlDataSource.Create("Host=localhost;Database=unused;Username=unused");
        var services = new ServiceCollection();
        services.AddSingleton<IOutboxSerializer>(new SystemTextJsonOutboxSerializer(new()));
        services.AddTestSchema().AddNpgsqlOutboxServices(source, connections: connections);
        // After the store registration: the opt-in is read when the store is built.
        if (completion is { } chosen) services.AddOutboxCompletion(chosen);
        await using var provider = services.BuildServiceProvider();
        var store = (NpgsqlOutboxStore)provider.GetRequiredService<IOutboxStore>();
        Assert.IsType(expected, store);
        Assert.Equal(completion ?? OutboxCompletion.MarkProcessed, store.Completion);
    }

    [Theory]
    [MemberData(nameof(ConnectionsAndCompletion))]
    public async Task DispatchConnections_SelectTheStore_ForADbContext(OutboxDispatchConnections connections, Type expected, OutboxCompletion? completion)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        if (completion is { } chosen) services.AddOutboxCompletion(chosen);
        services.AddSingleton<IDbContextFactory<FirstMicroserviceDbContext>>(
            new TestDbContextFactory<FirstMicroserviceDbContext>("Host=localhost;Database=unused;Username=unused"));
        services.AddOutboxServices<FirstMicroserviceDbContext>(connections);
        await using var provider = services.BuildServiceProvider();
        var store = (NpgsqlOutboxStore)provider.GetRequiredService<IOutboxStore>();
        Assert.IsType(expected, store);
        Assert.Equal(completion ?? OutboxCompletion.MarkProcessed, store.Completion);
    }

    [Fact]
    public void Completion_DefaultsToMarkProcessed_OnAStoreBuiltDirectly()
    {
        using var source = NpgsqlDataSource.Create(Unused);
        using var pooled = new NpgsqlPooledOutboxStore(source) { Schema = TestSchema.Current };
        using var lanes = new NpgsqlLaneOutboxStore(source, lanes: 2) { Schema = TestSchema.Current };
        using var deleting = new NpgsqlPooledOutboxStore(source) { Schema = TestSchema.Current, Completion = OutboxCompletion.DeleteMessage };
        Assert.Equal(OutboxCompletion.MarkProcessed, pooled.Completion);
        Assert.Equal(OutboxCompletion.MarkProcessed, lanes.Completion);
        Assert.Equal(OutboxCompletion.DeleteMessage, deleting.Completion);
        // The enum's numbers stay as they were: configuration may store them.
        Assert.Equal(0, (int)OutboxCompletion.MarkProcessed);
        Assert.Equal(1, (int)OutboxCompletion.DeleteMessage);
        Assert.Equal(2, (int)OutboxCompletion.DeleteInline);
    }

    // §6 test 9 ----------------------------------------------------------------------------------------------------------

    private const string Unused = "Host=localhost;Database=unused;Username=unused";

    private static OutboxLayoutSql SqlOf(object owner, string member) => (OutboxLayoutSql)(owner.GetType()
        .GetField(member, BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(owner)
        ?? typeof(NpgsqlOutboxStore).GetProperty(member, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(owner)!);

    [Theory]
    [InlineData(OutboxDispatchConnections.Pooled)]
#pragma warning disable CS0618 // Verify compatibility with existing Lanes configurations.
    [InlineData(OutboxDispatchConnections.Lanes)]
#pragma warning restore CS0618
    public async Task NpgsqlPath_WithTheLayoutMarker_GivesTheStoreWriterAndRetentionTheSplitStatements(OutboxDispatchConnections connections)
    {
        using var source = NpgsqlDataSource.Create(Unused);
        var services = new ServiceCollection();
        services.AddSingleton<IOutboxSerializer>(new SystemTextJsonOutboxSerializer(new()));
        services.AddTestSchema().AddNpgsqlOutboxServices(source, connections: connections);
        services.AddOutboxStorageLayout(OutboxStorageLayout.Split);
        await using var provider = services.BuildServiceProvider();
        var store = provider.GetRequiredService<IOutboxStore>();
        Assert.Same(OutboxLayoutSql.For(OutboxStorageLayout.Split, TestSchema.Current), SqlOf(store, "Sql"));
        Assert.Same(OutboxLayoutSql.For(OutboxStorageLayout.Split, TestSchema.Current), SqlOf(provider.GetRequiredService<IOutboxUnitOfWorkProvider>(), "_sql"));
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
        Assert.Same(OutboxLayoutSql.For(OutboxStorageLayout.Split, TestSchema.Current), SqlOf(store, "Sql"));
        Assert.Same(store, provider.GetRequiredService<IOutboxRetention>());
    }

    [Fact]
    public async Task CleanupService_ResolvesOnTheNpgsqlOnlyPath()
    {
        using var source = NpgsqlDataSource.Create(Unused);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IOutboxSerializer>(new SystemTextJsonOutboxSerializer(new()));
        services.AddTestSchema().AddNpgsqlOutboxServices(source);
        services.AddOutboxCleanupService();
        await using var provider = services.BuildServiceProvider();
        Assert.Single(provider.GetServices<IHostedService>().OfType<OutboxCleanupService>());
    }

    [Fact]
    public async Task CleanupService_RegisteredAlone_ValidatesItsOptions()
    {
        var services = new ServiceCollection();
        services.AddOutboxCleanupService();
        services.Configure<OutboxOptions>(static options => options.ProcessedRetentionDuration = TimeSpan.Zero);
        await using var provider = services.BuildServiceProvider();

        var error = Assert.Throws<OptionsValidationException>(() => provider.GetRequiredService<IOptions<OutboxOptions>>().Value);

        Assert.Contains(nameof(OutboxOptions.ProcessedRetentionDuration), error.Message);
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
        services.AddTestSchema().AddNpgsqlOutboxServices(source);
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
