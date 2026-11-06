using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Logging;
using Npgsql;
using Princz.Outbox.Outbox.BackgroundService;
using Princz.Outbox.Outbox.Options;
using Princz.Outbox.Outbox.Storage;
using Princz.Outbox.Outbox.UnitOfWork;
using Princz.Outbox.Outbox.UnitOfWork.Npgsql;
using Princz.Outbox.Outbox.OutboxMessage.GenerateOutboxMessageId;
using Princz.Outbox.Serialization;
using Xunit;

namespace Princz.Outbox.Test.TestCases;

public class OutboxRegistrationCompatibilityTests
{
    [Fact]
    public void OriginalPublicEntryPoints_RemainAvailableToCompiledCallers()
    {
        Assert.NotNull(typeof(OutboxDispatcher).GetConstructor([
            typeof(IOutboxStore), typeof(IOutboxPublisher), typeof(IOptions<OutboxOptions>), typeof(ILogger<OutboxDispatcher>)]));
        Assert.NotNull(typeof(NpgsqlOutboxUnitOfWorkProvider).GetConstructor([
            typeof(NpgsqlDataSource), typeof(IOutboxSerializer), typeof(IOutboxMessageIdGenerator), typeof(TimeProvider),
            typeof(IOutboxNotifier), typeof(bool), typeof(bool)]));
        Assert.NotNull(typeof(ServiceCollectionExtensions).GetMethod(nameof(ServiceCollectionExtensions.AddNpgsqlOutboxServices), [
            typeof(IServiceCollection), typeof(NpgsqlDataSource), typeof(bool), typeof(bool), typeof(NpgsqlDataSource), typeof(bool)]));
        Assert.NotNull(typeof(NpgsqlOutboxStore).GetConstructor([typeof(NpgsqlDataSource)]));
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
}
