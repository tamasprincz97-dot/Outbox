using System.Data;
using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using Princz.Messaging;
using Princz.Messaging.RabbitMq;
using Princz.Outbox.Persistence.Npgsql;
using Xunit;

namespace Princz.Outbox.Test.TestCases;

[Message("registration.first.v1")]
public sealed record FirstRegistered(int Number);

[Message("registration.second.v1")]
public sealed record SecondRegistered(int Number);

public sealed record NamelessMessage(int Number);

/// <summary>What <c>AddMessaging</c> refuses, and the names and numbers that it derives. The whole path is in <see cref="MessagingHostTests"/>.</summary>
public sealed class MessagingRegistrationTests
{
    private const string Database = "Host=nowhere;Database=none;Username=none";

    public class Handles<T> : IHandle<T>
    {
        public ValueTask HandleAsync(T message, MessageContext context, CancellationToken ct) => ValueTask.CompletedTask;
    }

    public sealed class ShipOrder : Handles<FirstRegistered>, IHandle<SecondRegistered>
    {
        public ValueTask HandleAsync(SecondRegistered message, MessageContext context, CancellationToken ct) => ValueTask.CompletedTask;
    }

    public static class Elsewhere
    {
        public sealed class ShipOrder : Handles<FirstRegistered>;

        [Handler(Queue = "elsewhere.ship-order")]
        public sealed class RenamedQueue : Handles<FirstRegistered>;
    }

    [Handler(ConsumerId = 101, Queue = "old.queue", GroupSize = 1, Concurrency = 2, Prefetch = 7, TimeoutSeconds = 90)]
    public sealed class Configured : Handles<FirstRegistered>;

    [Handler(ConsumerId = 101)]
    public sealed class SameNumber : Handles<SecondRegistered>;

    public sealed class HandlesNameless : Handles<NamelessMessage>;

    public class HandlesInTransaction<T> : IHandleInTransaction<T>
    {
        public ValueTask HandleAsync(T message, TransactionContext context, CancellationToken ct) => ValueTask.CompletedTask;
    }

    public sealed class Transactional : HandlesInTransaction<FirstRegistered>;

    [Handler(IsolationLevel = IsolationLevel.Serializable, GroupSize = 1)]
    public sealed class Strict(IServiceProvider services) : HandlesInTransaction<FirstRegistered>
    {
        public IServiceProvider Services => services;
    }

    [Handler(GroupSize = 4)]
    public sealed class TransactionalGroup : HandlesInTransaction<FirstRegistered>;

    [Handler(IsolationLevel = IsolationLevel.Chaos)]
    public sealed class UnknownLevel : HandlesInTransaction<FirstRegistered>;

    [Handler(IsolationLevel = IsolationLevel.Serializable)]
    public sealed class LevelWithoutTransaction : Handles<FirstRegistered>;

    public sealed class Both : HandlesInTransaction<FirstRegistered>, IHandle<SecondRegistered>
    {
        public ValueTask HandleAsync(SecondRegistered message, MessageContext context, CancellationToken ct) => ValueTask.CompletedTask;
    }

    [Handler(GroupSize = 0)]
    public sealed class EmptyGroups : Handles<FirstRegistered>;

    [Handler(TimeoutSeconds = -1)]
    public sealed class Unlimited : Handles<FirstRegistered>;

    [Handler(Prefetch = 0)]
    public sealed class UnlimitedPrefetch : Handles<FirstRegistered>;

    [Handler(Prefetch = 65_536)]
    public sealed class TooLargePrefetch : Handles<FirstRegistered>;

    [Handler(TimeoutSeconds = 0)]
    public sealed class NoTime : Handles<FirstRegistered>;

    [Handler(Queue = "")]
    public sealed class NoQueue : Handles<FirstRegistered>;

    private static MessagingBuilder Complete(MessagingBuilder builder) => builder.ForService("Shipping.Service").UseNpgsql(Database).UseRabbitMq("amqp://nowhere");

    private static ServiceProvider Build(Action<MessagingBuilder> configure)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddMessaging(configure);
        return services.BuildServiceProvider(validateScopes: true);
    }

    private static HandlerEndpoint[] Endpoints(IServiceProvider services) => [.. services.GetRequiredService<HandlerEndpoints>().All];

    [Fact]
    public async Task Handler_GetsAQueueANumberAndARouteForEachMessage()
    {
        await using var services = Build(m => Complete(m).AddHandler<ShipOrder>().AddHandler<Configured>());

        var endpoints = Endpoints(services);

        Assert.Equal(["shipping-service.ship-order", "old.queue"], endpoints.Select(e => e.Queue));
        Assert.Equal([InboxConsumerId.Of(typeof(ShipOrder)), 101], endpoints.Select(e => e.ConsumerId));
        Assert.Equal(["registration.first.v1", "registration.second.v1"], endpoints[0].Routes.Keys.Order());
        Assert.Equal((16, 8), (endpoints[0].GroupSize, endpoints[0].Concurrency));
        Assert.Equal((1, 2), (endpoints[1].GroupSize, endpoints[1].Concurrency));
        Assert.Equal([null, TimeSpan.FromSeconds(90)], endpoints.Select(e => e.Timeout));
        Assert.Equal([0, 7], endpoints.Select(e => (int)e.Prefetch));
    }

    // What the caller writes wins, in every spelling that Npgsql knows.
    [Theory]
    [InlineData("", 50, 2)]
    [InlineData(";Max Auto Prepare=0", 0, 2)]
    [InlineData(";maxautoprepare=0", 0, 2)]
    [InlineData(";MAX AUTO PREPARE=7", 7, 2)]
    [InlineData(";Auto Prepare Min Usages=9", 50, 9)]
    [InlineData(";AutoPrepareMinUsages=9;MaxAutoPrepare=8", 8, 9)]
    public async Task ConnectionString_PreparesTheStatements_UnlessItSaysOtherwise(string more, int prepared, int usages)
    {
        await using var services = Build(m => m.ForService("s").UseNpgsql(Database + more).UseRabbitMq("amqp://nowhere"));
        var settings = new Npgsql.NpgsqlConnectionStringBuilder(services.GetRequiredService<Npgsql.NpgsqlDataSource>().ConnectionString);
        Assert.Equal((prepared, usages, true), (settings.MaxAutoPrepare, settings.AutoPrepareMinUsages, settings.IncludeFailedBatchedCommand));
    }

    // ShipOrder runs 8 at a time and the dispatcher needs 4. Strict has a transaction and can read beside it, so it counts twice.
    [Theory]
    [InlineData(typeof(ShipOrder), ";Maximum Pool Size=11", true)]
    [InlineData(typeof(ShipOrder), ";Maximum Pool Size=12", false)]
    [InlineData(typeof(Strict), ";Maximum Pool Size=19", true)]
    [InlineData(typeof(Strict), ";Maximum Pool Size=20", false)]
    [InlineData(typeof(ShipOrder), ";Maximum Pool Size=1;Pooling=false", false)]
    [InlineData(typeof(ShipOrder), "", false)]
    public async Task PoolThatIsSmallerThanTheHandlersNeed_IsInTheLog(Type handler, string more, bool warns)
    {
        var lines = await LinesOfTheStartAsync(m => typeof(MessagingBuilder).GetMethod(nameof(MessagingBuilder.AddHandler), 1, [])!.MakeGenericMethod(handler).Invoke(m.UseNpgsql(Nowhere + more), null));
        Assert.Equal(warns ? 1 : 0, lines.Count(static line => line.Contains("Maximum Pool Size", StringComparison.Ordinal)));
    }

    // Who passes a data source sets it up. Who writes 0 into the string means it.
    [Theory]
    [InlineData(true, "", true)]
    [InlineData(true, ";Max Auto Prepare=5", false)]
    [InlineData(false, "", false)]
    [InlineData(false, ";Max Auto Prepare=0", false)]
    public async Task DataSourceThatPreparesNothing_IsInTheLog(bool given, string more, bool logs)
    {
        await using var source = Npgsql.NpgsqlDataSource.Create(Nowhere + more + ";Include Failed Batched Command=true");
        var lines = await LinesOfTheStartAsync(m => _ = given ? m.UseNpgsql(source) : m.UseNpgsql(Nowhere + more));
        Assert.Equal(logs ? 1 : 0, lines.Count(static line => line.Contains("Max Auto Prepare", StringComparison.Ordinal)));
    }

    // Nobody listens there, and the check goes on without an answer.
    private const string Nowhere = "Host=127.0.0.1;Port=1;Database=none;Username=none;Timeout=1";

    private static async Task<IReadOnlyCollection<string>> LinesOfTheStartAsync(Action<MessagingBuilder> configure)
    {
        var services = new ServiceCollection();
        var lines = new Lines();
        services.AddLogging(logging => logging.AddProvider(lines));
        services.AddMessaging(m => configure(m.ForService("s").UseRabbitMq("amqp://nowhere")));
        await using var provider = services.BuildServiceProvider();
        // Twice, as the host does.
        for (var i = 0; i < 2; i++) await provider.GetRequiredService<MessagingStorage>().CheckAsync(default);
        return lines.All;
    }

    private sealed class Lines : ILoggerProvider, ILogger
    {
        internal System.Collections.Concurrent.ConcurrentQueue<string> All { get; } = new();

        public ILogger CreateLogger(string categoryName) => this;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) => All.Enqueue(formatter(state, exception));

        public void Dispose() { }
    }

    [Fact]
    public async Task HandlerWithoutALimit_HasNone()
    {
        await using var services = Build(m => Complete(m).AddHandler<Unlimited>());
        Assert.Equal(Timeout.InfiniteTimeSpan, Assert.Single(Endpoints(services)).Timeout);
    }

    [Theory]
    [InlineData("ShipOrder", "ship-order")]
    [InlineData("Shipping.Service", "shipping-service")]
    [InlineData("shipping", "shipping")]
    [InlineData("SendSMSMessage", "send-sms-message")]
    [InlineData("OrderV2Handler", "order-v2-handler")]
    [InlineData("Order_Api worker", "order-api-worker")]
    [InlineData("ÁruházRendelés", "áruház-rendelés")]
    public void Names_AreInKebabCase(string name, string expected) => Assert.Equal(expected, MessagingNames.Kebab(name));

    [Fact]
    public void Assembly_GivesItsHandlersAndItsNamedMessages_OnceEach()
    {
        MessagingBuilder? builder = null;
        var assembly = new TypesOnly(typeof(ShipOrder), typeof(Elsewhere.RenamedQueue), typeof(Handles<>), typeof(SecondRegistered), typeof(NamelessMessage));
        using var services = Build(m => builder = Complete(m).AddHandlers(assembly).AddHandlers(assembly).AddHandler<ShipOrder>().AddMessages(assembly));
        Assert.Equal([typeof(ShipOrder), typeof(Elsewhere.RenamedQueue)], builder!.Handlers);
        Assert.Equal([typeof(FirstRegistered), typeof(SecondRegistered)], builder.Messages.OrderBy(type => type.Name));
    }

    private sealed class TypesOnly(params Type[] types) : Assembly
    {
        public override Type[] GetTypes() => types;
    }

    [Fact]
    public void Service_IsNamedByTheHost_OrMustBeNamed()
    {
        var builder = Microsoft.Extensions.Hosting.Host.CreateEmptyApplicationBuilder(new() { ApplicationName = "Billing.Api" });
        builder.Services.AddMessaging(m => m.UseNpgsql(Database).UseRabbitMq("amqp://nowhere").AddHandler<ShipOrder>());
        using var host = builder.Build();
        Assert.Equal("billing-api.ship-order", Assert.Single(Endpoints(host.Services)).Queue);

        using var services = Build(m => m.UseNpgsql(Database).UseRabbitMq("amqp://nowhere").AddHandler<ShipOrder>());
        Assert.Contains("ForService", Assert.Throws<InvalidOperationException>(() => Endpoints(services)).Message, StringComparison.Ordinal);
    }

    // One would skip what the other processed, or take its messages.
    [Fact]
    public void HandlersThatShareANumberOrAQueue_FailTheRegistration()
    {
        var number = Assert.Throws<InvalidOperationException>(() => Build(m => Complete(m).AddHandler<Configured>().AddHandler<SameNumber>()));
        Assert.Contains(nameof(Configured), number.Message, StringComparison.Ordinal);
        Assert.Contains(nameof(SameNumber), number.Message, StringComparison.Ordinal);
        Assert.Contains("101", number.Message, StringComparison.Ordinal);

        using (Build(m => Complete(m).AddHandler<ShipOrder>().AddHandler<Elsewhere.RenamedQueue>())) { }
        using var services = Build(m => Complete(m).AddHandler<ShipOrder>().AddHandler<Elsewhere.ShipOrder>());
        var queue = Assert.Throws<InvalidOperationException>(() => Endpoints(services));
        Assert.Contains("shipping-service.ship-order", queue.Message, StringComparison.Ordinal);
        Assert.Contains("[Handler(Queue", queue.Message, StringComparison.Ordinal);
    }

    // 242 bytes with ".dead-letters" are the 255 of AMQP.
    private const string Bytes242 = "ééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééé";

    [Handler(Queue = Bytes242)]
    public sealed class LongestQueue : Handles<FirstRegistered>;

    [Handler(Queue = Bytes242 + "x")]
    public sealed class TooLongQueue : Handles<FirstRegistered>;

    [Handler(Queue = "amq.orders")]
    public sealed class ReservedQueue : Handles<FirstRegistered>;

    [Handler(Queue = "old.queue.dead-letters")]
    public sealed class DeadLettersOfAnother : Handles<SecondRegistered>;

    // The broker would refuse the first two, and the last would take the dead letters of the other as its messages.
    [Fact]
    public void QueueNamesThatTheBrokerRefuses_OrThatMeetADeadLetterQueue_FailTheStart()
    {
        using (var longest = Build(m => Complete(m).AddHandler<LongestQueue>())) Assert.Equal(242, System.Text.Encoding.UTF8.GetByteCount(Assert.Single(Endpoints(longest)).Queue));
        Assert.Contains("242", Refused(m => m.AddHandler<TooLongQueue>()), StringComparison.Ordinal);
        Assert.Contains("amq.", Refused(m => m.AddHandler<ReservedQueue>()), StringComparison.Ordinal);
        foreach (var message in new[] { Refused(m => m.AddHandler<Configured>().AddHandler<DeadLettersOfAnother>()), Refused(m => m.AddHandler<DeadLettersOfAnother>().AddHandler<Configured>()) })
        {
            Assert.Contains("old.queue.dead-letters", message, StringComparison.Ordinal);
            Assert.Contains(nameof(Configured), message, StringComparison.Ordinal);
            Assert.Contains(nameof(DeadLettersOfAnother), message, StringComparison.Ordinal);
        }

        static string Refused(Action<MessagingBuilder> handlers)
        {
            using var services = Build(m => handlers(Complete(m)));
            return Assert.Throws<InvalidOperationException>(() => Endpoints(services)).Message;
        }
    }

    [Fact]
    public void SendsTo_NamesTheQueuesOfTheHost_AndRefusesAWrongNameAtOnce()
    {
        using var services = Build(m => Complete(m).SendsTo("registration.a", "registration.b").SendsTo("registration.c"));
        foreach (var queue in new[] { "registration.a", "registration.b", "registration.c" })
            Assert.True(OutboxQueues.TryGet(System.Text.Encoding.UTF8.GetBytes(queue), out _));
        Assert.Contains("amq.", Assert.Throws<ArgumentException>(() => Build(m => Complete(m).SendsTo("amq.orders"))).Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TransactionalHandler_GetsGroupsOfOne_AndItsIsolationLevel()
    {
        await using var services = Build(m => Complete(m).AddHandler<Transactional>().AddHandler<Strict>());

        var endpoints = Endpoints(services);

        Assert.Equal([1, 1], endpoints.Select(e => e.GroupSize));
        var routes = endpoints.Select(e => e.Routes["registration.first.v1"]).ToArray();
        Assert.IsType<TransactionRoute<FirstRegistered>>(routes[0]);
        Assert.IsType<ScopedTransactionRoute<FirstRegistered>>(routes[1]);
        Assert.Equal([IsolationLevel.ReadCommitted, IsolationLevel.Serializable], routes.Select(route => ((TransactionRoute)route).IsolationLevel));
    }

    private const string Name119 = "registration.longest.aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";

    [Message(Name119)] public sealed record LongestName;

    [Message(Name119 + "a")] public sealed record TooLongName;

    public sealed class HandlesLongestAndAFault : IHandle<LongestName>, IHandle<Faulted<SecondRegistered>>
    {
        public ValueTask HandleAsync(LongestName message, MessageContext context, CancellationToken ct) => ValueTask.CompletedTask;

        public ValueTask HandleAsync(Faulted<SecondRegistered> message, MessageContext context, CancellationToken ct) => ValueTask.CompletedTask;
    }

    // Who sends faults needs an exchange for each message that it handles, and none for the faults of faults.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Faults_AreRegisteredForEachHandledMessage_OnlyOnRequest(bool faults)
    {
        Assert.Equal(119, System.Text.Encoding.UTF8.GetByteCount(Name119));
        try
        {
            using var services = Build(m =>
            {
                if (faults) m.PublishFaults();
                Complete(m).AddHandler<HandlesLongestAndAFault>();
            });
            var builder = services.GetRequiredService<MessagingBuilder>();
            var second = MessagingNames.Of(typeof(SecondRegistered)) + ".faulted";
            string[] expected = faults ? [Name119, Name119 + ".faulted", second] : [Name119, second];
            Assert.Equal(expected.Order(StringComparer.Ordinal), builder.Messages.Select(MessagingNames.Of).Order(StringComparer.Ordinal));
            var endpoint = Assert.Single(services.GetRequiredService<HandlerEndpoints>().All);
            Assert.Equal(faults ? new(MessageTypeHelper.GetIdFromType<Faulted<LongestName>>(), endpoint.Queue) : null, endpoint.Routes[Name119].Fault);
            Assert.Null(endpoint.Routes[second].Fault);
            Assert.True(MessageTypeHelper.AllowsNoSubscribers(MessageTypeHelper.GetIdFromType<Faulted<SecondRegistered>>()));
            Assert.Equal(InboxConsumerId.Of(second), MessageTypeHelper.GetIdFromType<Faulted<SecondRegistered>>());
        }
        finally
        {
            MessageTypeHelper.ForgetNoSubscribers();
        }
    }

    [Fact]
    public void WhatIsMissingOrWrong_FailsTheRegistration_WithTheRemedy()
    {
        Assert.Contains("GroupSize", Refused(m => Complete(m).AddHandler<TransactionalGroup>()), StringComparison.Ordinal);
        Assert.Contains("IsolationLevel", Refused(m => Complete(m).AddHandler<UnknownLevel>()), StringComparison.Ordinal);
        Assert.Contains("IHandleInTransaction<T>", Refused(m => Complete(m).AddHandler<LevelWithoutTransaction>()), StringComparison.Ordinal);
        Assert.Contains("two classes", Refused(m => Complete(m).AddHandler<Both>()), StringComparison.Ordinal);
        Assert.Contains("[Message(", Refused(m => Complete(m).AddHandler<HandlesNameless>()), StringComparison.Ordinal);
        Assert.Contains("GroupSize", Refused(m => Complete(m).AddHandler<EmptyGroups>()), StringComparison.Ordinal);
        Assert.Contains("TimeoutSeconds", Refused(m => Complete(m).AddHandler<NoTime>()), StringComparison.Ordinal);
        Assert.Contains("Prefetch", Refused(m => Complete(m).AddHandler<UnlimitedPrefetch>()), StringComparison.Ordinal);
        Assert.Contains("Prefetch", Refused(m => Complete(m).AddHandler<TooLargePrefetch>()), StringComparison.Ordinal);
        Assert.Contains("Queue", Refused(m => Complete(m).AddHandler<NoQueue>()), StringComparison.Ordinal);
        Assert.Contains("IHandle<T>", Refused(m => Complete(m).AddHandler<NamelessMessage>()), StringComparison.Ordinal);
        Assert.Contains("UseNpgsql", Refused(m => m.UseRabbitMq("amqp://nowhere")), StringComparison.Ordinal);
        Assert.Contains("UseRabbitMq", Refused(m => m.UseNpgsql(Database)), StringComparison.Ordinal);
        Assert.Contains("UseNpgsql", Refused(m => Complete(m).UseNpgsql(Database)), StringComparison.Ordinal);
        Assert.Contains("Host", Refused(m => m.UseNpgsql("Database=none").UseRabbitMq("amqp://nowhere")), StringComparison.Ordinal);
        Assert.Contains("[Message(", Refused(m => Complete(m).AddMessage<Faulted<string>>()), StringComparison.Ordinal);
        Assert.Contains("no further one", Refused(m => Complete(m).AddMessage<Faulted<Faulted<LongestName>>>()), StringComparison.Ordinal);
        Assert.Contains("119 bytes", Refused(m => Complete(m).AddMessage<Faulted<TooLongName>>()), StringComparison.Ordinal);
        Assert.Contains("DeliveryLimit", Refused(m => m.UseRabbitMq(new Uri("amqp://nowhere"), options => options.DeliveryLimit = int.MaxValue)), StringComparison.Ordinal);
        using var plain = NpgsqlDataSource.Create(Database);
        Assert.Contains("Include Failed Batched Command", Refused(m => m.UseNpgsql(plain).UseRabbitMq("amqp://nowhere")), StringComparison.Ordinal);

        var services = new ServiceCollection().AddMessaging(m => Complete(m));
        Assert.Contains("AddMessaging", Assert.Throws<InvalidOperationException>(() => services.AddMessaging(m => Complete(m))).Message, StringComparison.Ordinal);

        static string Refused(Action<MessagingBuilder> configure) => Assert.ThrowsAny<Exception>(() => Build(configure)).Message;
    }

    // A number, a queue and a JSON shape come from the registration and not from its order.
    [Fact]
    public async Task OrderOfTheCalls_ChangesNothing()
    {
        await using var one = Build(m => m.ForService("s").UseNpgsql(Database).UseRabbitMq("amqp://nowhere").AddHandler<ShipOrder>());
        await using var other = Build(m => m.AddHandler<ShipOrder>().UseRabbitMq("amqp://nowhere").UseNpgsql(Database).ForService("s"));
        Assert.Equal(Endpoints(one).Select(e => (e.Queue, e.ConsumerId)), Endpoints(other).Select(e => (e.Queue, e.ConsumerId)));
        var connection = new NpgsqlConnectionStringBuilder(other.GetRequiredService<NpgsqlDataSource>().ConnectionString);
        Assert.True(connection.IncludeFailedBatchedCommand);
    }

    // A container that ends must not take the pool of another one with it.
    [Fact]
    public async Task EachContainer_HasAPoolOfItsOwn_ThatAllItsServicesShare()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddMessaging(m => Complete(m).AddHandler<ShipOrder>());
        await using var one = services.BuildServiceProvider();
        await using var other = services.BuildServiceProvider();

        var source = one.GetRequiredService<MessagingDataSource>().Source;

        Assert.NotSame(source, other.GetRequiredService<MessagingDataSource>().Source);
        Assert.Same(source, one.GetRequiredService<NpgsqlDataSource>());
        Assert.Same(source, Assert.IsType<NpgsqlOutboxUnitOfWorkProvider>(one.GetRequiredService<IOutboxUnitOfWorkProvider>()).DataSource);
        // The store does not show its source, but a source that has ended opens nothing, not even toward a host that does not exist.
        var store = Assert.IsAssignableFrom<NpgsqlOutboxStore>(one.GetRequiredService<IOutboxStore>());
        await source.DisposeAsync();
        await using var connection = store.CreateUnopenedConnection();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => connection.OpenAsync());
    }

    // The id is in every outbox row, so a producer and a dispatcher that register in opposite orders must agree. The registry
    // is static; each load context has one of its own, as each process does.
    [Fact]
    public void TwoProcessesThatRegisterInOppositeOrders_GiveTheSameIds()
    {
        var producer = IdsInAnotherProcess(reverse: false);
        var dispatcher = IdsInAnotherProcess(reverse: true);
        Assert.Equal(producer, dispatcher);
        Assert.Equal([InboxConsumerId.Of("registration.first.v1"), InboxConsumerId.Of("registration.second.v1")], producer);
    }

    private static int[] IdsInAnotherProcess(bool reverse)
    {
        var context = new AssemblyLoadContext("process", isCollectible: true);
        try
        {
            var folder = AppContext.BaseDirectory;
            // Only this library is loaded again. Everything else comes from the default context.
            context.Resolving += (own, name) => name.Name!.StartsWith("Princz.", StringComparison.Ordinal)
                ? own.LoadFromAssemblyPath(Path.Combine(folder, name.Name + ".dll")) : null;
            foreach (var file in Directory.GetFiles(folder, "Princz.*.dll")) context.LoadFromAssemblyPath(file);
            var type = context.Assemblies.Single(a => a.GetName().Name == typeof(MessagingRegistrationTests).Assembly.GetName().Name)
                .GetType(typeof(MessagingRegistrationTests).FullName!)!;
            Assert.NotSame(typeof(MessagingRegistrationTests), type);
            return (int[])type.GetMethod(nameof(RegisterAndRead), BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, [reverse])!;
        }
        finally
        {
            context.Unload();
        }
    }

    private static int[] RegisterAndRead(bool reverse)
    {
        Assert.False(MessageTypeHelper.TryGetTypeFromId(InboxConsumerId.Of("registration.first.v1"), out _));
        Type[] types = reverse ? [typeof(SecondRegistered), typeof(FirstRegistered)] : [typeof(FirstRegistered), typeof(SecondRegistered)];
        using (Build(m => Complete(m).AddMessages(new TypesOnly(types)))) { }
        return [MessageTypeHelper.GetIdFromType<FirstRegistered>(), MessageTypeHelper.GetIdFromType<SecondRegistered>()];
    }

    [Fact]
    public void Json_IsThatOfTheWeb_UnlessTheApplicationHasASerializer()
    {
        using var services = Build(m => Complete(m));
        Assert.Equal(JsonNamingPolicy.CamelCase, Assert.IsType<SystemTextJsonOutboxSerializer>(services.GetRequiredService<IOutboxSerializer>()).Options.PropertyNamingPolicy);

        var own = new ServiceCollection();
        own.AddSystemTextJsonSerializer(new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower });
        own.AddMessaging(m => Complete(m));
        using var other = own.BuildServiceProvider();
        Assert.Equal(JsonNamingPolicy.SnakeCaseLower, Assert.IsType<SystemTextJsonOutboxSerializer>(other.GetRequiredService<IOutboxSerializer>()).Options.PropertyNamingPolicy);
    }

    public class PassingFilter : IHandlerFilter
    {
        public ValueTask InvokeAsync<T>(T message, FilterContext context, HandlerNext next, CancellationToken ct) => next.InvokeAsync();
    }

    public sealed class OuterFilter : PassingFilter, IDisposable
    {
        public bool IsDisposed { get; private set; }

        public void Dispose() => IsDisposed = true;
    }

    public sealed class ScopedFilter(ScopedService service) : PassingFilter
    {
        public ScopedService Service => service;
    }

    public sealed class ScopedService;

    [Fact]
    public async Task Filters_AreAroundEveryHandler_InTheOrderOfTheirFirstCall()
    {
        OuterFilter outer;
        await using (var services = Build(m =>
        {
            Complete(m).Use<OuterFilter>().AddHandler<ShipOrder>().AddHandler<Transactional>().Use<ScopedFilter>().Use<OuterFilter>();
            m.Services.AddScoped<ScopedService>();
        }))
        {
            var filters = Endpoints(services).SelectMany(e => e.Routes.Values.Select(route => (e.Queue, route.Filters))).ToArray();

            Assert.Equal(3, filters.Length);
            Assert.All(filters, f => Assert.Equal(f.Queue, f.Filters!.Queue));
            Assert.All(filters, f => Assert.Equal([typeof(OuterFilter), typeof(ScopedFilter)], f.Filters!.All.Select(filter => filter.Type)));
            // One instance for the process, as a handler that allows it. The other one comes from the scope.
            outer = Assert.IsType<OuterFilter>(Assert.Single(filters.Select(f => f.Filters!.All[0].Instance).Distinct()));
            Assert.All(filters, f => Assert.Null(f.Filters!.All[1].Instance));
            await services.GetRequiredService<HandlerEndpoints>().CheckHandlersAsync();
        }
        Assert.True(outer.IsDisposed);

        await using var without = Build(m => Complete(m).AddHandler<ShipOrder>());
        Assert.All(Assert.Single(Endpoints(without)).Routes.Values, route => Assert.Null(route.Filters));
    }

    // At the start, and not at each message.
    [Fact]
    public async Task ServiceThatAFilterLacks_FailsTheStart()
    {
        await using var services = Build(m => Complete(m).AddHandler<ShipOrder>().Use<ScopedFilter>());
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => services.GetRequiredService<HandlerEndpoints>().CheckHandlersAsync());
        Assert.Contains(nameof(ScopedService), error.Message, StringComparison.Ordinal);
    }
}
