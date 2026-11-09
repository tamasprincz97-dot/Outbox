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
using Xunit;

namespace Princz.Outbox.Test.TestCases;

public class OutboxRegistrationCompatibilityTests
{
    [Fact]
    public void PublicEntryPoints_Exist()
    {
        Assert.NotNull(typeof(OutboxDispatcher).GetConstructor([
            typeof(IOutboxStore), typeof(IOutboxPublisher), typeof(IOptions<OutboxOptions>), typeof(ILogger<OutboxDispatcher>)]));
        Assert.NotNull(typeof(ServiceCollectionExtensions).GetMethod(nameof(ServiceCollectionExtensions.AddNpgsqlOutboxServices), [
            typeof(IServiceCollection), typeof(NpgsqlDataSource), typeof(bool), typeof(bool), typeof(NpgsqlDataSource), typeof(bool),
            typeof(OutboxDispatchConnections)]));
        Assert.NotNull(typeof(NpgsqlPooledOutboxStore).GetConstructor([typeof(NpgsqlDataSource)]));
    }

    [Fact]
    public void ProducerAndStore_DefaultRegistrationDoesNotRequireExplicitOptionsConfiguration()
    {
        using var source = NpgsqlDataSource.Create("Host=localhost;Database=unused;Username=unused");
        var services = new ServiceCollection();
        services.AddSingleton<IOutboxSerializer>(new SystemTextJsonOutboxSerializer(new()));
        services.AddNpgsqlOutboxServices(source);
        using var provider = services.BuildServiceProvider();
        Assert.NotNull(provider.GetRequiredService<IOutboxUnitOfWorkProvider>());
        Assert.NotNull(provider.GetRequiredService<IOutboxStore>());
        Assert.Equal(100, provider.GetRequiredService<IOptions<OutboxOptions>>().Value.OutboxProcessorBatchSize);
    }

    [Theory]
    [InlineData(OutboxDispatchConnections.Pooled, typeof(NpgsqlPooledOutboxStore), false)]
    [InlineData(OutboxDispatchConnections.Lanes, typeof(NpgsqlLaneOutboxStore), false)]
    [InlineData(OutboxDispatchConnections.Pooled, typeof(NpgsqlPooledOutboxStore), true)]
    [InlineData(OutboxDispatchConnections.Lanes, typeof(NpgsqlLaneOutboxStore), true)]
    public void DispatchConnections_SelectTheStore(OutboxDispatchConnections connections, Type expected, bool deleteOnComplete)
    {
        using var source = NpgsqlDataSource.Create("Host=localhost;Database=unused;Username=unused");
        var services = new ServiceCollection();
        services.AddSingleton<IOutboxSerializer>(new SystemTextJsonOutboxSerializer(new()));
        services.AddNpgsqlOutboxServices(source, connections: connections);
        // After the store registration: the opt-in is read when the store is built.
        if (deleteOnComplete) services.AddOutboxDeleteOnComplete();
        using var provider = services.BuildServiceProvider();
        var store = (NpgsqlOutboxStore)provider.GetRequiredService<IOutboxStore>();
        Assert.IsType(expected, store);
        Assert.Equal(deleteOnComplete, store.DeleteOnComplete);
    }

    [Theory]
    [InlineData(OutboxDispatchConnections.Pooled, typeof(NpgsqlPooledOutboxStore), false)]
    [InlineData(OutboxDispatchConnections.Lanes, typeof(NpgsqlLaneOutboxStore), false)]
    [InlineData(OutboxDispatchConnections.Pooled, typeof(NpgsqlPooledOutboxStore), true)]
    [InlineData(OutboxDispatchConnections.Lanes, typeof(NpgsqlLaneOutboxStore), true)]
    public void DispatchConnections_SelectTheStore_ForADbContext(OutboxDispatchConnections connections, Type expected, bool deleteOnComplete)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        if (deleteOnComplete) services.AddOutboxDeleteOnComplete();
        services.AddSingleton<IDbContextFactory<FirstMicroserviceDbContext>>(
            new TestDbContextFactory<FirstMicroserviceDbContext>("Host=localhost;Database=unused;Username=unused"));
        services.AddOutboxServices<FirstMicroserviceDbContext>(connections);
        using var provider = services.BuildServiceProvider();
        var store = (NpgsqlOutboxStore)provider.GetRequiredService<IOutboxStore>();
        Assert.IsType(expected, store);
        Assert.Equal(deleteOnComplete, store.DeleteOnComplete);
    }
}
