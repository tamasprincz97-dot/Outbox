using System.Text.Json;
using Confluent.Kafka;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Princz.Outbox.Inbox.Wolverine;
using Princz.Outbox.Persistence.EFCore;
using Princz.Outbox.Test.ExampleServices.FirstMicroservice.Entities;
using Princz.Outbox.Test.TestUtils;
using Princz.Outbox.Test.TestUtils.PostgreSql;
using Wolverine;
using Wolverine.EntityFrameworkCore;
using Wolverine.Kafka;
using Wolverine.Postgresql;
using Xunit;

namespace Princz.Outbox.Test.TestCases;

/// <summary>A Kafka record that carries no id. Wolverine makes one up, except on a durable listener, where it is the record's place in the topic.</summary>
[Collection(KafkaPublisherFixture.Collection)]
public sealed class WolverineInboxKafkaTests(KafkaPublisherFixture kafka, TestDbInDockerFixture database) : IClassFixture<TestDbInDockerFixture>
{
    [Theory]
    [InlineData(false, true)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task RecordWithoutAnId_FailsBeforeTheHandler_UnlessTheListenerIsDurable(bool durable, bool rawJson)
    {
        var topic = await kafka.CreateTopicAsync();
        var connectionString = database.TestDbInDocker.TestDbContextFactory.ConnectionString;
        var name = $"wolverine-inbox-kafka-{Guid.NewGuid():N}";
        using (var producer = new ProducerBuilder<string, byte[]>(new ProducerConfig { BootstrapServers = kafka.BootstrapServers }).Build())
            await producer.ProduceAsync(topic, new Message<string, byte[]> { Key = "k", Value = JsonSerializer.SerializeToUtf8Bytes(new WolverineInboxOrder(name)) });
        var recorder = new WolverineInboxTests.Recorder();
        var log = new WolverineInboxTests.LogProbe();
        using var host = Host.CreateDefaultBuilder()
            .ConfigureLogging(logging => logging.ClearProviders().AddProvider(log))
            .ConfigureServices(services => services.AddSingleton(recorder).AddDbContext<FirstMicroserviceDbContext>(options => options
                .UseNpgsql(connectionString).AddInterceptors(new OutboxSaveChangesInterceptor(TestDataFactory.JsonOutboxSerializer, TimeProvider.System))))
            .UseWolverine(options =>
            {
                options.ApplicationAssembly = typeof(WolverineInboxTests).Assembly;
                options.UseRuntimeCompilation();
                options.Discovery.DisableConventionalDiscovery().IncludeType(typeof(WolverineInboxTests.OrderHandler));
                options.Durability.Mode = DurabilityMode.Solo;
                options.PersistMessagesWithPostgresql(connectionString, "wolverine_inbox_kafka");
                options.UseEntityFrameworkCoreTransactions();
                options.UseHandlerInbox<FirstMicroserviceDbContext>();
                options.UseKafka(kafka.BootstrapServers).ConfigureConsumers(consumer => consumer.GroupId = topic);
                var listener = options.ListenToKafkaTopic(topic).BeginAtEarliest();
                if (rawJson) listener.ReceiveRawJson<WolverineInboxOrder>();
                else listener.DefaultIncomingMessage<WolverineInboxOrder>();
                if (durable) listener.UseDurableInbox();
                else listener.ProcessInline();
            }).Build();
        var markersBefore = await MarkersAsync();
        await host.StartAsync();
        await Polling.WaitUntil(() => durable ? !recorder.Handled.IsEmpty : log.Entries.Any(static entry => entry.Contains("made up a new one", StringComparison.Ordinal)), "the record was read");
        await host.StopAsync();

        await using var db = database.TestDbInDocker.TestDbContextFactory.CreateDbContext();
        var effects = await db.Products.CountAsync(product => product.Name == name);
        Assert.Equal(durable ? 1 : 0, effects);
        Assert.Equal(durable ? 1 : 0, await MarkersAsync() - markersBefore);
    }

    private async Task<int> MarkersAsync()
    {
        await using var db = database.TestDbInDocker.TestDbContextFactory.CreateDbContext();
        var consumer = InboxConsumerId.Of(typeof(WolverineInboxTests.OrderHandler));
        return await db.InboxMessages.CountAsync(marker => marker.ConsumerId == consumer);
    }
}
