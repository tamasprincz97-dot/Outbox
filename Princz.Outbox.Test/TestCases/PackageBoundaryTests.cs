using System.Reflection;
using MassTransit;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Princz.Outbox.Test.TestUtils;
using Xunit;
using Princz.Outbox.Inbox.Wolverine;
using Princz.Outbox.Persistence.EFCore;
using Princz.Outbox.Persistence.Npgsql;
using Princz.Outbox.Compression.Zstd;
using Princz.Outbox.Diagnostics.HealthChecks;
using Princz.Outbox.Serialization.MemoryPack;
using Princz.Outbox.Serialization.MessagePack;
using Princz.Outbox.Transport.Kafka;
using Princz.Outbox.Transport.KafkaDekaf;
using Princz.Outbox.Transport.MassTransit;
using Princz.Outbox.Transport.Nats;
using Princz.Outbox.Transport.RabbitMq;
using Princz.Outbox.Transport.RabbitMqAmqp10;
using Princz.Outbox.Transport.Wolverine;

namespace Princz.Outbox.Test.TestCases;

/// <summary>The package split: what each assembly may reference, and what a host now registers itself.</summary>
public class PackageBoundaryTests
{
    private const string AbstractionsName = "Princz.Outbox.Abstractions";
    private const string RuntimeName = "Princz.Outbox";
    private const string NpgsqlName = "Princz.Outbox.Persistence.Npgsql";

    private static readonly Assembly Abstractions = typeof(IOutboxStore).Assembly;
    private static readonly Assembly Runtime = typeof(OutboxDispatcher).Assembly;
    private static readonly Assembly PersistenceNpgsql = typeof(NpgsqlOutboxStore).Assembly;
    private static readonly Assembly PersistenceEFCore = typeof(OutboxDbContext).Assembly;
    private static readonly Assembly TransportRabbitMq = typeof(RabbitMqOutboxPublisher).Assembly;
    private static readonly Assembly TransportMassTransit = typeof(MassTransitOutboxPublisher).Assembly;
    private static readonly Assembly TransportWolverine = typeof(WolverineOutboxPublisher).Assembly;
    private static readonly Assembly InboxWolverine = typeof(WolverineInboxExtensions).Assembly;
    private static readonly Assembly TransportKafka = typeof(KafkaOutboxPublisher).Assembly;
    private static readonly Assembly TransportNats = typeof(NatsOutboxPublisher).Assembly;
    private static readonly Assembly TransportRabbitMqAmqp10 = typeof(RabbitMqAmqp10OutboxPublisherOptions).Assembly;
    private static readonly Assembly TransportKafkaDekaf = typeof(KafkaDekafOutboxPublisherOptions).Assembly;
    private static readonly Assembly SerializationMemoryPack = typeof(MemoryPackOutboxSerializer).Assembly;
    private static readonly Assembly SerializationMessagePack = typeof(MessagePackOutboxSerializer).Assembly;
    private static readonly Assembly CompressionZstd = typeof(ZstdDictionaryOutboxSerializer).Assembly;
    private static readonly Assembly DiagnosticsHealthChecks = typeof(OutboxHealthCheckOptions).Assembly;

    // A reference whose name starts with one of these is a storage, a broker client, a codec or another package of this library.
    private static readonly string[] Specific =
        [
            "Npgsql", "Microsoft.EntityFrameworkCore", "MassTransit", "Wolverine", "JasperFx", "RabbitMQ.Client", "RabbitMQ.AMQP.Client", "Amqp.Net", "Confluent.Kafka", "Dekaf", "NATS",
            "MemoryPack", "MessagePack", "ZstdSharp", "Princz.Outbox",
        ];

    private static string[] SpecificReferences(Assembly assembly) =>
    [
        .. assembly.GetReferencedAssemblies().Select(reference => reference.Name!)
            .Where(name => Specific.Any(prefix => name.StartsWith(prefix, StringComparison.Ordinal)))
            .Order(StringComparer.Ordinal),
    ];

    private static void AssertOnly(Assembly assembly, params string[] allowedPrefixes) =>
        Assert.All(SpecificReferences(assembly), name =>
            Assert.True(allowedPrefixes.Any(prefix => name == prefix || name.StartsWith(prefix + ".", StringComparison.Ordinal)), name));

    [Fact]
    public void EachPackage_IsItsOwnAssembly_NamedByCategoryAndTechnology()
    {
        Assembly[] assemblies =
        [
            Abstractions, Runtime, PersistenceNpgsql, PersistenceEFCore, TransportRabbitMq, TransportMassTransit,
            TransportKafka, TransportNats, TransportRabbitMqAmqp10, TransportKafkaDekaf, TransportWolverine, SerializationMemoryPack, SerializationMessagePack,
            CompressionZstd, DiagnosticsHealthChecks, InboxWolverine,
        ];
        Assert.Equal(
            [
                AbstractionsName, RuntimeName, NpgsqlName, "Princz.Outbox.Persistence.EFCore", "Princz.Outbox.Transport.RabbitMq",
                "Princz.Outbox.Transport.MassTransit", "Princz.Outbox.Transport.Kafka", "Princz.Outbox.Transport.Nats",
                "Princz.Outbox.Transport.RabbitMqAmqp10", "Princz.Outbox.Transport.KafkaDekaf", "Princz.Outbox.Transport.Wolverine",
                "Princz.Outbox.Serialization.MemoryPack",
                "Princz.Outbox.Serialization.MessagePack",
                "Princz.Outbox.Compression.Zstd", "Princz.Outbox.Diagnostics.HealthChecks", "Princz.Outbox.Inbox.Wolverine",
            ],
            assemblies.Select(assembly => assembly.GetName().Name));
    }

    [Fact]
    public void EachPackage_DeclaresItsTypesInItsOwnNamespace()
    {
        // The two contract-and-runtime packages share the root namespace; every other package's namespace is its name.
        (Assembly Assembly, string Namespace)[] expected =
        [
            (Abstractions, RuntimeName), (Runtime, RuntimeName), (PersistenceNpgsql, NpgsqlName),
            (PersistenceEFCore, "Princz.Outbox.Persistence.EFCore"), (TransportRabbitMq, "Princz.Outbox.Transport.RabbitMq"),
            (TransportMassTransit, "Princz.Outbox.Transport.MassTransit"),
            (TransportWolverine, "Princz.Outbox.Transport.Wolverine"),
            (TransportKafka, "Princz.Outbox.Transport.Kafka"), (TransportNats, "Princz.Outbox.Transport.Nats"),
            (TransportRabbitMqAmqp10, "Princz.Outbox.Transport.RabbitMqAmqp10"), (TransportKafkaDekaf, "Princz.Outbox.Transport.KafkaDekaf"),
            (SerializationMemoryPack, "Princz.Outbox.Serialization.MemoryPack"),
            (SerializationMessagePack, "Princz.Outbox.Serialization.MessagePack"), (CompressionZstd, "Princz.Outbox.Compression.Zstd"),
            (DiagnosticsHealthChecks, "Princz.Outbox.Diagnostics.HealthChecks"), (InboxWolverine, "Princz.Outbox.Inbox.Wolverine"),
        ];
        Assert.All(expected, package => Assert.All(
            package.Assembly.GetExportedTypes().Where(type => !type.IsNested),
            type => Assert.True(
                type.Namespace == package.Namespace
                    || type.Namespace!.StartsWith(package.Namespace + ".Migrations", StringComparison.Ordinal),
                $"{type.FullName} is in {package.Assembly.GetName().Name}")));
    }

    [Fact]
    public void Abstractions_ReferencesNoOtherPackageAndNoHosting()
    {
        Assert.Empty(SpecificReferences(Abstractions));
        Assert.DoesNotContain(Abstractions.GetReferencedAssemblies(),
            reference => reference.Name!.StartsWith("Microsoft.Extensions", StringComparison.Ordinal));
    }

    [Fact]
    public void Runtime_ReferencesOnlyTheAbstractions() => Assert.Equal([AbstractionsName], SpecificReferences(Runtime));

    [Fact]
    public void DiagnosticsHealthChecks_ReferencesOnlyTheRuntime() =>
        Assert.Equal([RuntimeName], SpecificReferences(DiagnosticsHealthChecks));

    [Fact]
    public void PersistenceNpgsql_ReferencesOnlyNpgsql() =>
        Assert.Equal(["Npgsql", RuntimeName, AbstractionsName], SpecificReferences(PersistenceNpgsql));

    [Fact]
    public void PersistenceEFCore_ReferencesOnlyEfNpgsqlAndThePersistencePackage()
    {
        Assert.Contains(NpgsqlName, SpecificReferences(PersistenceEFCore));
        AssertOnly(PersistenceEFCore, "Microsoft.EntityFrameworkCore", "Npgsql", NpgsqlName, RuntimeName, AbstractionsName);
        Assert.DoesNotContain(SpecificReferences(PersistenceEFCore), name => name.StartsWith("Princz.Outbox.Transport", StringComparison.Ordinal));
    }

    [Fact]
    public void TransportRabbitMq_ReferencesOnlyTheRabbitMqClient() =>
        Assert.Equal([RuntimeName, AbstractionsName, "RabbitMQ.Client"], SpecificReferences(TransportRabbitMq));

    [Fact]
    public void TransportKafka_ReferencesOnlyTheKafkaClient() =>
        Assert.Equal(["Confluent.Kafka", RuntimeName, AbstractionsName], SpecificReferences(TransportKafka));

    [Fact]
    public void TransportNats_ReferencesOnlyTheNatsClient() =>
        Assert.Equal(["NATS.Client.Abstractions", "NATS.Client.Core", "NATS.Client.JetStream", RuntimeName, AbstractionsName], SpecificReferences(TransportNats));

    [Fact]
    public void TransportRabbitMqAmqp10_ReferencesOnlyTheAmqp10Client() =>
        Assert.Equal(["Amqp.Net", RuntimeName, AbstractionsName, "RabbitMQ.AMQP.Client"], SpecificReferences(TransportRabbitMqAmqp10));

    /// <summary>The Dekaf package must not need the Confluent one: a host that chose it ships no native library.</summary>
    [Fact]
    public void TransportKafkaDekaf_ReferencesOnlyTheDekafClient() =>
        Assert.Equal(["Dekaf", "Dekaf.Abstractions", RuntimeName, AbstractionsName], SpecificReferences(TransportKafkaDekaf));

    [Fact]
    public void TransportWolverine_ReferencesOnlyWolverineItsClientAndTheCore() =>
        AssertOnly(TransportWolverine, "Wolverine", "Wolverine.RabbitMQ", "RabbitMQ.Client", RuntimeName, AbstractionsName);

    /// <summary>The inbox works with any Wolverine transport, so a host must not get a broker client from it.</summary>
    [Fact]
    public void InboxWolverine_ReferencesWolverineAndEfCore_ButNoTransport()
    {
        AssertOnly(InboxWolverine, "Wolverine", "JasperFx", "Microsoft.EntityFrameworkCore", "Princz.Outbox.Persistence.EFCore", RuntimeName, AbstractionsName);
        Assert.DoesNotContain(SpecificReferences(InboxWolverine), name => name.Contains("Rabbit", StringComparison.Ordinal)
            || name.StartsWith("Princz.Outbox.Transport", StringComparison.Ordinal));
    }

    [Fact]
    public void TransportMassTransit_ReferencesOnlyMassTransit()
    {
        AssertOnly(TransportMassTransit, "MassTransit", RuntimeName, AbstractionsName);
        Assert.DoesNotContain(SpecificReferences(TransportMassTransit), name => name.StartsWith("Princz.Outbox.", StringComparison.Ordinal) && name != AbstractionsName);
    }

    [Fact]
    public void SerializationMemoryPack_ReferencesOnlyMemoryPackAndTheAbstractions()
    {
        AssertOnly(SerializationMemoryPack, "MemoryPack", AbstractionsName);
        Assert.DoesNotContain(RuntimeName, SpecificReferences(SerializationMemoryPack));
    }

    [Fact]
    public void CompressionZstd_ReferencesOnlyZstdAndTheAbstractions()
    {
        AssertOnly(CompressionZstd, "ZstdSharp", AbstractionsName);
        Assert.DoesNotContain(RuntimeName, SpecificReferences(CompressionZstd));
    }

    [Fact]
    public void SerializationMessagePack_ReferencesOnlyMessagePack() =>
        AssertOnly(SerializationMessagePack, "MessagePack", RuntimeName, AbstractionsName);

    [Fact]
    public void Dispatcher_WithoutARegisteredPublisher_FailsNamingThePublisher()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IOutboxStore>(new MemoryOutboxStore(0));
        services.AddOutboxDispatcher();
        using var provider = services.BuildServiceProvider();

        var error = Assert.Throws<InvalidOperationException>(() => provider.GetRequiredService<OutboxDispatcher>());

        Assert.Contains(nameof(IOutboxPublisher), error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AddMassTransitOutboxPublisher_RegistersThePublisherOverTheBus()
    {
        var services = new ServiceCollection();
        services.AddSystemTextJsonSerializer(TestDataFactory.OutboxJsonSerializerOptions);
        services.AddMassTransit(bus => bus.UsingInMemory());
        services.AddMassTransitOutboxPublisher();
        await using var provider = services.BuildServiceProvider();

        Assert.IsType<MassTransitOutboxPublisher>(provider.GetRequiredService<IOutboxPublisher>());
    }

    [Fact]
    public void AddMassTransitOutboxPublisher_AfterAnotherPublisher_KeepsTheFirst()
    {
        var first = new NullPublisher();
        var services = new ServiceCollection();
        services.AddSingleton<IOutboxPublisher>(first);
        services.AddMassTransitOutboxPublisher();
        using var provider = services.BuildServiceProvider();

        Assert.Same(first, provider.GetRequiredService<IOutboxPublisher>());
    }

    [Fact]
    public void InboxSession_ThatIsNotAnEfSession_HasNoDbContext()
    {
        IInboxProcessingSession session = new PlainSession();

        Assert.Null(session.DbContext);
    }

    [Fact]
    public void InboxRegistrations_LiveInTheirOwnPackages()
    {
        Assert.Same(PersistenceNpgsql, typeof(NpgsqlInboxServiceCollectionExtensions).Assembly);
        Assert.Same(PersistenceEFCore, typeof(EFCoreInboxServiceCollectionExtensions).Assembly);
        Assert.NotNull(typeof(NpgsqlInboxServiceCollectionExtensions).GetMethod(
            nameof(NpgsqlInboxServiceCollectionExtensions.AddNpgsqlInboxServices), [typeof(IServiceCollection), typeof(NpgsqlDataSource)]));
    }

    private sealed class NullPublisher : IOutboxPublisher
    {
        public ValueTask<OutboxPublishResult> PublishAsync(OutboxStoredMessage message, CancellationToken ct) => default;
    }

    private sealed class PlainSession : IInboxProcessingSession
    {
        public System.Data.Common.DbTransaction Transaction => null!;
        public ValueTask CommitAsync(CancellationToken ct = default) => ValueTask.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
