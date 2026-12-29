using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using Princz.Outbox.Persistence.EFCore;
using Princz.Outbox.Persistence.Npgsql;
using Princz.Outbox.Test.ExampleServices.FirstMicroservice.Entities;
using Princz.Outbox.Test.TestContainers;
using Princz.Outbox.Test.TestUtils;
using Princz.Outbox.Test.TestUtils.PostgreSql;
using Xunit;

namespace Princz.Outbox.Test.TestCases;

/// <summary>
/// A host dispatches the one outbox its store reads. A second registration on another database, or with another layout,
/// saves messages that this host never sends, so a host with the worker logs an Error at start. Database A is the layout's
/// test database, where the store reads; B is an empty database made per test, reached as a role of its own so that the
/// log can be searched for its user name and password.
/// </summary>
public abstract class OutboxDispatchTargetCheckTests(LayoutDatabases databases, OutboxStorageLayout layout) : LayoutDbTestBase(databases, layout)
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(30);

    private string A => TestDbContextFactory.ConnectionString;

    private OutboxStorageLayout OtherLayout => Layout == OutboxStorageLayout.Split ? OutboxStorageLayout.SingleTable : OutboxStorageLayout.Split;

    private static string Database(string connectionString) => new NpgsqlConnectionStringBuilder(connectionString).Database!;

    /// <summary>An empty database on A's server, and a role with a password of its own.</summary>
    private async Task<(string ConnectionString, string User, string Password)> OtherDatabaseAsync()
    {
        var suffix = Guid.NewGuid().ToString("N")[..12];
        string name = "other_" + suffix, user = "u_" + suffix, password = "p_" + suffix;
        await using (var admin = new NpgsqlConnection(A))
        {
            await admin.OpenAsync();
            // CREATE DATABASE cannot share a batch: a batch runs in a transaction.
            await using (var create = new NpgsqlCommand($"CREATE DATABASE {name}", admin))
                await create.ExecuteNonQueryAsync();
            await using (var role = new NpgsqlCommand($"CREATE ROLE {user} LOGIN PASSWORD '{password}'", admin))
                await role.ExecuteNonQueryAsync();
        }
        return (new NpgsqlConnectionStringBuilder(A) { Database = name, Username = user, Password = password }.ConnectionString, user, password);
    }

    private ServiceCollection Services(LogSink log, bool worker = true)
    {
        var services = new ServiceCollection();
        services.AddLogging(l => l.AddProvider(log).SetMinimumLevel(LogLevel.Information));
        services.AddSingleton(TestDataFactory.JsonOutboxSerializer);
        services.AddSingleton<IOutboxPublisher>(new NoPublisher());
        if (worker) services.AddOutboxProcessorBackgroundService();
        return services;
    }

    // The EF registration of a context of the given layout. Two context types per layout let two contexts of one layout meet.
    private static void AddEf(IServiceCollection services, OutboxStorageLayout layout, string connectionString, bool second = false)
    {
        switch (layout, second)
        {
            case (OutboxStorageLayout.SingleTable, false):
                services.AddSingleton<IDbContextFactory<TestDbContext>>(new TestDbContextFactory<TestDbContext>(connectionString));
                services.AddOutboxServices<TestDbContext>();
                break;
            case (OutboxStorageLayout.Split, false):
                services.AddSingleton<IDbContextFactory<SplitTestDbContext>>(new TestDbContextFactory<SplitTestDbContext>(connectionString));
                services.AddOutboxServices<SplitTestDbContext>();
                break;
            case (OutboxStorageLayout.SingleTable, true):
                services.AddSingleton<IDbContextFactory<SecondSingleTableDbContext>>(new TestDbContextFactory<SecondSingleTableDbContext>(connectionString));
                services.AddOutboxServices<SecondSingleTableDbContext>();
                break;
            default:
                services.AddSingleton<IDbContextFactory<SecondSplitDbContext>>(new TestDbContextFactory<SecondSplitDbContext>(connectionString));
                services.AddOutboxServices<SecondSplitDbContext>();
                break;
        }
    }

    /// <summary>Runs the startup check as the host would, bounded; returns how long it took.</summary>
    private static async Task<TimeSpan> StartAsync(IServiceProvider provider)
    {
        using var bound = new CancellationTokenSource(Bound);
        var started = Stopwatch.StartNew();
        await provider.GetServices<IHostedService>().OfType<OutboxSchemaCheck>().Single().StartAsync(bound.Token);
        return started.Elapsed;
    }

    // A single host's outbox as the log names it.
    private static string Address(string connectionString)
    {
        var settings = new NpgsqlConnectionStringBuilder(connectionString);
        return $"{settings.Host}:{settings.Port}/{settings.Database}";
    }

    // The registration's outbox is named before 'this host dispatches', the dispatched one after it: swapped, the log
    // would send the operator to the wrong database.
    private static (string Registered, string Dispatched) Sides(LogEntry error)
    {
        var split = error.Message.IndexOf("but this host dispatches", StringComparison.Ordinal);
        Assert.True(split > 0, error.Message);
        return (error.Message[..split], error.Message[split..]);
    }

    private static LogEntry AssertOneError(LogSink log, string dispatched, string other, params string[] secrets)
    {
        var error = Assert.Single(log.Entries, e => e.Level >= LogLevel.Warning);
        Assert.Equal(LogLevel.Error, error.Level);
        var (registered, dispatching) = Sides(error);
        Assert.Contains(Address(other), registered);
        Assert.Contains(Address(dispatched), dispatching);
        foreach (var secret in secrets) Assert.DoesNotContain(secret, error.Message);
        Assert.DoesNotContain("Password", error.Message, StringComparison.OrdinalIgnoreCase);
        return error;
    }

    private static void AssertSilent(LogSink log) => Assert.DoesNotContain(log.Entries, e => e.Level >= LogLevel.Warning);

    /// <summary>One entry per host with the settings that decide how it wakes, publishes and cleans up.</summary>
    [Fact]
    public async Task StartedHost_LogsItsActiveSettingsOnce()
    {
        var log = new LogSink();
        await using var source = NpgsqlDataSource.Create(A);
        var services = Services(log);
        services.AddOutboxStorageLayout(Layout);
        services.AddOutboxCompletion(OutboxCompletion.DeleteMessage);
        services.AddTestSchema().AddNpgsqlOutboxServices(source);
        services.AddOutboxListenNotify(source);
        services.AddOutboxCleanupService();
        services.Configure<OutboxOptions>(o => o.ProcessedRetentionDuration = TimeSpan.FromDays(3));
        await using var provider = services.BuildServiceProvider();
        await StartAsync(provider);
        Assert.DoesNotContain(log.Entries, e => e.Message.StartsWith("Outbox settings:", StringComparison.Ordinal));
        await provider.GetServices<IHostedService>().OfType<IHostedLifecycleService>().Single(s => s.GetType().Name == nameof(OutboxSchemaCheck)).StartedAsync(default);

        var entry = Assert.Single(log.Entries, e => e.Message.StartsWith("Outbox settings:", StringComparison.Ordinal));
        Assert.Equal(LogLevel.Information, entry.Level);
        foreach (var expected in new[] { nameof(NpgsqlOutboxNotifier), "poll 00:00:05", "worker True", "cleanup True", "processed 3.00:00:00",
            "failed 30.00:00:00", "inbox 32.00:00:00", nameof(NoPublisher), "DeleteMessage", $"{Layout}", "partitioned False" })
            Assert.Contains(expected, entry.Message, StringComparison.Ordinal);
    }

    /// <summary>The entry names what is registered and builds none of it: a factory can block, or throw and stop the host.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StartedHost_NamesItsRegistrations_AndBuildsNoneOfThem(bool worker)
    {
        var built = 0;
        var log = new LogSink();
        await using var source = NpgsqlDataSource.Create(A);
        var services = Services(log);
        services.AddOutboxStorageLayout(Layout);
        services.AddTestSchema().AddNpgsqlOutboxServices(source);
        services.Replace(ServiceDescriptor.Singleton<IOutboxPublisher>(_ => Fail<IOutboxPublisher>()));
        if (!worker)
        {
            // With a store of its own, nothing in this host reads the notifier or the options before the entry does.
            services.Replace(ServiceDescriptor.Singleton<IOutboxStore>(new NpgsqlPooledOutboxStore(source) { Schema = TestSchema.Current, Layout = Layout }));
            foreach (var hosted in services.Where(static d => d.ImplementationType == typeof(OutboxBackgroundService)
                || d.ImplementationType == typeof(OutboxRetryService) || d.ServiceType == typeof(OutboxWorkerMarker)).ToArray())
                services.Remove(hosted);
            services.Replace(ServiceDescriptor.Singleton<IOutboxNotifier>(_ => Fail<IOutboxNotifier>()));
            services.Configure<OutboxOptions>(_ => Fail<OutboxOptions>());
        }

        await using var provider = services.BuildServiceProvider();
        await StartAsync(provider);
        await provider.GetServices<IHostedService>().OfType<OutboxSchemaCheck>().Single().StartedAsync(default);

        var entry = Assert.Single(log.Entries, e => e.Message.StartsWith("Outbox settings:", StringComparison.Ordinal)).Message;
        Assert.Contains(worker ? $"wake {nameof(OutboxNotifier)}, poll 00:00:05, publisher from a factory"
            : "wake from a factory, poll not used, publisher not used", entry, StringComparison.Ordinal);
        Assert.Equal(0, built);

        T Fail<T>()
        {
            built++;
            throw new InvalidOperationException("must not be built for a log entry");
        }
    }

    [Fact]
    public async Task TwoContexts_OnTwoDatabases_LogOneError()
    {
        var (b, user, password) = await OtherDatabaseAsync();
        var log = new LogSink();
        var services = Services(log);
        AddEf(services, Layout, A);
        AddEf(services, Layout, b, second: true);
        await using var provider = services.BuildServiceProvider();

        await StartAsync(provider);

        var error = AssertOneError(log, A, b, user, password);
        Assert.Contains($"AddOutboxServices<{(Layout == OutboxStorageLayout.Split ? nameof(SecondSplitDbContext) : nameof(SecondSingleTableDbContext))}>",
            error.Message);
    }

    [Fact]
    public async Task EfDispatcherOnA_NpgsqlWriterOnB_LogsOneError()
    {
        var (b, user, password) = await OtherDatabaseAsync();
        await using var sourceB = NpgsqlDataSource.Create(b);
        var log = new LogSink();
        var services = Services(log);
        AddEf(services, Layout, A);
        services.AddTestSchema().AddNpgsqlOutboxServices(sourceB);
        services.AddOutboxStorageLayout(Layout);
        await using var provider = services.BuildServiceProvider();

        await StartAsync(provider);

        Assert.Contains(nameof(IOutboxUnitOfWorkProvider), AssertOneError(log, A, b, user, password).Message);
    }

    // The one-line call saves on its own: to another database, its messages would never be sent.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StandaloneOutbox_OnAnotherDatabase_LogsOneError_AndOnTheSameNone(bool context)
    {
        var (b, user, password) = await OtherDatabaseAsync();
        foreach (var target in new[] { b, A })
        {
            await using var source = NpgsqlDataSource.Create(target);
            var log = new LogSink();
            var services = Services(log);
            AddEf(services, Layout, A);
            services.AddOutboxStorageLayout(Layout);
            if (!context) services.AddTestSchema().AddStandaloneOutbox(source);
            else if (Layout == OutboxStorageLayout.Split)
                services.AddDbContext<SecondSplitDbContext>(o => o.UseNpgsql(target)).AddStandaloneOutbox<SecondSplitDbContext>();
            else
                services.AddDbContext<SecondSingleTableDbContext>(o => o.UseNpgsql(target)).AddStandaloneOutbox<SecondSingleTableDbContext>();
            await using var provider = services.BuildServiceProvider();

            await StartAsync(provider);

            if (target == A) AssertSilent(log);
            else Assert.Contains("AddStandaloneOutbox", AssertOneError(log, A, b, user, password).Message);
        }
    }

    [Fact]
    public async Task NpgsqlDispatcherOnA_EfContextOnB_LogsOneError()
    {
        var (b, user, password) = await OtherDatabaseAsync();
        await using var sourceA = NpgsqlDataSource.Create(A);
        var log = new LogSink();
        var services = Services(log);
        services.AddTestSchema().AddNpgsqlOutboxServices(sourceA);
        services.AddOutboxStorageLayout(Layout);
        AddEf(services, Layout, b, second: true);
        await using var provider = services.BuildServiceProvider();

        await StartAsync(provider);

        AssertOneError(log, A, b, user, password);
    }

    [Fact]
    public async Task DispatchDataSource_OnAnotherDatabase_LogsOneError()
    {
        var (b, user, password) = await OtherDatabaseAsync();
        await using var sourceB = NpgsqlDataSource.Create(b);
        await using var dispatchA = NpgsqlDataSource.Create(A);
        var log = new LogSink();
        var services = Services(log);
        services.AddTestSchema().AddNpgsqlOutboxServices(sourceB, dispatchDataSource: dispatchA);
        services.AddOutboxStorageLayout(Layout);
        await using var provider = services.BuildServiceProvider();

        await StartAsync(provider);

        AssertOneError(log, A, b, user, password);
    }

    [Fact]
    public async Task OneDatabase_TwoLayouts_LogsOneError()
    {
        await using var sourceA = NpgsqlDataSource.Create(A);
        var log = new LogSink();
        var services = Services(log);
        services.AddTestSchema().AddNpgsqlOutboxServices(sourceA);
        services.AddOutboxStorageLayout(Layout);
        AddEf(services, OtherLayout, A, second: true);
        await using var provider = services.BuildServiceProvider();

        await StartAsync(provider);

        var error = Assert.Single(log.Entries, e => e.Level >= LogLevel.Warning);
        Assert.Equal(LogLevel.Error, error.Level);
        var (registered, dispatching) = Sides(error);
        Assert.Contains($"({OtherLayout})", registered);
        Assert.Contains($"({Layout})", dispatching);
    }

    [Fact]
    public async Task TheSameDatabaseName_OnAnotherServer_LogsOneError()
    {
        // A fresh server gives its first database the same oid as A's, so only the start time tells the servers apart.
        Assert.True(await ParallelTestHelper.ConcurrentDockerContainersSemaphore.WaitAsync(TimeSpan.FromMinutes(5)));
        var server = new SecondServer();
        try
        {
            await server.InitializeAsync();
            await using (var admin = new NpgsqlConnection(server.ConnectionString))
            {
                await admin.OpenAsync();
                await using var create = new NpgsqlCommand($"CREATE DATABASE {Database(A)}", admin);
                await create.ExecuteNonQueryAsync();
            }
            var b = new NpgsqlConnectionStringBuilder(server.ConnectionString) { Database = Database(A) }.ConnectionString;
            await using var sourceB = NpgsqlDataSource.Create(b);
            var log = new LogSink();
            var services = Services(log);
            AddEf(services, Layout, A);
            services.AddTestSchema().AddNpgsqlOutboxServices(sourceB);
            services.AddOutboxStorageLayout(Layout);
            await using var provider = services.BuildServiceProvider();

            await StartAsync(provider);

            AssertOneError(log, A, b);
        }
        finally
        {
            await server.DisposeAsync();
            ParallelTestHelper.ConcurrentDockerContainersSemaphore.Release();
        }
    }

    [Fact]
    public async Task ASecondNpgsqlCall_AddsNoWriter_AndIsSilent()
    {
        // The first call's writer is the one registered, so nothing is saved to B and nothing is stranded there.
        var (b, _, _) = await OtherDatabaseAsync();
        await using var sourceA = NpgsqlDataSource.Create(A);
        await using var sourceB = NpgsqlDataSource.Create(b);
        var log = new LogSink();
        var services = Services(log);
        services.AddTestSchema().AddNpgsqlOutboxServices(sourceA);
        services.AddTestSchema().AddNpgsqlOutboxServices(sourceB);
        services.AddOutboxStorageLayout(Layout);
        await using var provider = services.BuildServiceProvider();

        await StartAsync(provider);

        Assert.Single(services, d => d.ServiceType == typeof(IOutboxUnitOfWorkProvider));
        AssertSilent(log);
    }

    [Fact]
    public async Task RegistrationsReplacedByTheApplication_CompareOnlyTheNewWriter()
    {
        // A test host removes the production registrations and registers its own: the removed writer saves nothing.
        var (removed, _, _) = await OtherDatabaseAsync();
        await using var sourceRemoved = NpgsqlDataSource.Create(removed);
        await using var sourceA = NpgsqlDataSource.Create(A);
        var log = new LogSink();
        var services = Services(log);
        services.AddTestSchema().AddNpgsqlOutboxServices(sourceRemoved);
        services.AddOutboxStorageLayout(Layout);
        services.RemoveAll<IOutboxStore>();
        services.RemoveAll<IOutboxUnitOfWorkProvider>();
        services.RemoveAll<IOutboxRetention>();
        services.AddTestSchema().AddNpgsqlOutboxServices(sourceA);
        await using var provider = services.BuildServiceProvider();

        await StartAsync(provider);

        AssertSilent(log);
    }

    // The writer that is compared is the one the container resolves, however it got there.
    [Fact]
    public async Task AWriterReplacedByHand_IsSilent_WhenItSavesToTheDispatchedOutbox()
    {
        var (removed, _, _) = await OtherDatabaseAsync();
        await using var sourceRemoved = NpgsqlDataSource.Create(removed);
        await using var sourceA = NpgsqlDataSource.Create(A);
        var log = new LogSink();
        var services = Services(log);
        services.AddTestSchema().AddNpgsqlOutboxServices(sourceRemoved);
        services.AddOutboxStorageLayout(Layout);
        services.Replace(ServiceDescriptor.Singleton<IOutboxStore>(new NpgsqlPooledOutboxStore(sourceA) { Schema = TestSchema.Current, Layout = Layout }));
        services.Replace(ServiceDescriptor.Singleton<IOutboxUnitOfWorkProvider>(
            new NpgsqlOutboxUnitOfWorkProvider(sourceA, TestDataFactory.JsonOutboxSerializer, TimeProvider.System, layout: Layout, schema: TestSchema.Current)));
        await using var provider = services.BuildServiceProvider();

        await StartAsync(provider);

        AssertSilent(log);
    }

    [Fact]
    public async Task AWriterOfTheApplication_OnAnotherDatabase_LogsOneError()
    {
        var (b, user, password) = await OtherDatabaseAsync();
        await using var sourceA = NpgsqlDataSource.Create(A);
        await using var sourceB = NpgsqlDataSource.Create(b);
        var log = new LogSink();
        var services = Services(log);
        services.AddSingleton<IOutboxUnitOfWorkProvider>(
            new NpgsqlOutboxUnitOfWorkProvider(sourceB, TestDataFactory.JsonOutboxSerializer, TimeProvider.System, layout: Layout, schema: TestSchema.Current));
        services.AddTestSchema().AddNpgsqlOutboxServices(sourceA);
        services.AddOutboxStorageLayout(Layout);
        await using var provider = services.BuildServiceProvider();

        await StartAsync(provider);

        AssertOneError(log, A, b, user, password);
    }

    [Fact]
    public async Task AKeyedWriterRegisteredFirst_DoesNotHideTheLibrarysWriter()
    {
        var (b, user, password) = await OtherDatabaseAsync();
        await using var sourceB = NpgsqlDataSource.Create(b);
        await using var dispatchA = NpgsqlDataSource.Create(A);
        var log = new LogSink();
        var services = Services(log);
        services.AddKeyedSingleton<IOutboxUnitOfWorkProvider>("second",
            new NpgsqlOutboxUnitOfWorkProvider(dispatchA, TestDataFactory.JsonOutboxSerializer, TimeProvider.System, layout: Layout, schema: TestSchema.Current));
        services.AddTestSchema().AddNpgsqlOutboxServices(sourceB, dispatchDataSource: dispatchA);
        services.AddOutboxStorageLayout(Layout);
        await using var provider = services.BuildServiceProvider();

        await StartAsync(provider);

        AssertOneError(log, A, b, user, password);
    }

    [Fact]
    public async Task AHostWithoutASerializer_OnlyDispatches_AndIsSilent()
    {
        await using var sourceA = NpgsqlDataSource.Create(A);
        var log = new LogSink();
        var services = Services(log);
        services.RemoveAll<IOutboxSerializer>();
        services.AddTestSchema().AddNpgsqlOutboxServices(sourceA);
        services.AddOutboxStorageLayout(Layout);
        await using var provider = services.BuildServiceProvider();

        await StartAsync(provider);

        AssertSilent(log);
    }

    [Fact]
    public async Task AScopedServiceThatThrowsOnDispose_LogsOneWarning_AndTheHostStarts()
    {
        var log = new LogSink();
        var services = Services(log);
        AddEf(services, Layout, A);
        services.AddScoped<ThrowsOnDispose>();
        services.AddScoped<IDbContextFactory<SecondSingleTableDbContext>>(sp =>
        {
            sp.GetRequiredService<ThrowsOnDispose>();
            return new TestDbContextFactory<SecondSingleTableDbContext>(A);
        });
        services.AddOutboxServices<SecondSingleTableDbContext>();
        await using var provider = services.BuildServiceProvider(validateScopes: true);

        await StartAsync(provider);

        Assert.Single(log.Entries, e => e.Level == LogLevel.Warning && e.Exception is InvalidOperationException { Message: ThrowsOnDispose.Text });
    }

    // Host=db:5433 without Port: a data source takes the port out of the host, a context's connection keeps the text.
    private static string WithThePortInTheHost(string connectionString, string? password = null)
    {
        var settings = new NpgsqlConnectionStringBuilder(connectionString);
        settings.Host = $"{settings.Host}:{settings.Port}";
        settings.Remove("Port");
        if (password is not null) settings.Password = password;
        return settings.ConnectionString;
    }

    [Fact]
    public async Task APortInsideTheHost_IsTheSameAddress_AndOpensNothing()
    {
        // A wrong password: a connection opened for the comparison would fail and log a warning.
        await using var sourceA = NpgsqlDataSource.Create(WithThePortInTheHost(A, "wrong"));
        var log = new LogSink();
        var services = Services(log);
        AddEf(services, Layout, WithThePortInTheHost(A));
        services.AddTestSchema().AddNpgsqlOutboxServices(sourceA);
        services.AddOutboxStorageLayout(Layout);
        await using var provider = services.BuildServiceProvider();

        await StartAsync(provider);

        AssertSilent(log);
    }

    [Fact]
    public async Task APortInsideTheHost_IsLoggedOnce()
    {
        var (b, user, password) = await OtherDatabaseAsync();
        var log = new LogSink();
        var services = Services(log);
        AddEf(services, Layout, A);
        AddEf(services, Layout, WithThePortInTheHost(b), second: true);
        await using var provider = services.BuildServiceProvider();

        await StartAsync(provider);

        Assert.Contains($"at {Address(b)} (", Sides(AssertOneError(log, A, b, user, password)).Registered);
    }

    [Fact]
    public async Task AScopedFactory_UnderScopeValidation_IsSilent()
    {
        // AddDbContextFactory(..., Scoped), as multi-tenant applications use it; Development validates scopes.
        var log = new LogSink();
        var services = Services(log);
        AddEf(services, Layout, A);
        if (Layout == OutboxStorageLayout.SingleTable)
        {
            services.AddDbContextFactory<SecondSingleTableDbContext>(o => o.UseNpgsql(A), ServiceLifetime.Scoped);
            services.AddOutboxServices<SecondSingleTableDbContext>();
        }
        else
        {
            services.AddDbContextFactory<SecondSplitDbContext>(o => o.UseNpgsql(A), ServiceLifetime.Scoped);
            services.AddOutboxServices<SecondSplitDbContext>();
        }
        await using var provider = services.BuildServiceProvider(validateScopes: true);

        await StartAsync(provider);

        AssertSilent(log);
    }

    [Fact]
    public async Task ASlowFactory_DoesNotUseUpTheLimit()
    {
        // A large model can take seconds to build; the limit is for the servers' answers.
        var (b, user, password) = await OtherDatabaseAsync();
        var log = new LogSink();
        var services = Services(log);
        AddEf(services, Layout, A);
        if (Layout == OutboxStorageLayout.SingleTable)
        {
            services.AddSingleton<IDbContextFactory<SecondSingleTableDbContext>>(new SlowFactory<SecondSingleTableDbContext>(new(b)));
            services.AddOutboxServices<SecondSingleTableDbContext>();
        }
        else
        {
            services.AddSingleton<IDbContextFactory<SecondSplitDbContext>>(new SlowFactory<SecondSplitDbContext>(new(b)));
            services.AddOutboxServices<SecondSplitDbContext>();
        }
        await using var provider = services.BuildServiceProvider();

        await StartAsync(provider);

        AssertOneError(log, A, b, user, password);
    }

    [Fact]
    public async Task AMultiHostWriter_IsNamedAsConfigured()
    {
        var (b, user, password) = await OtherDatabaseAsync();
        var settings = new NpgsqlConnectionStringBuilder(b);
        var hosts = $"{settings.Host}:{settings.Port},{settings.Host}:{settings.Port}";
        settings.Host = hosts;
        settings.Remove("Port");
        await using var sourceB = NpgsqlDataSource.Create(settings.ConnectionString);
        var log = new LogSink();
        var services = Services(log);
        AddEf(services, Layout, A);
        services.AddTestSchema().AddNpgsqlOutboxServices(sourceB);
        services.AddOutboxStorageLayout(Layout);
        await using var provider = services.BuildServiceProvider();

        await StartAsync(provider);

        var error = Assert.Single(log.Entries, e => e.Level >= LogLevel.Warning);
        Assert.Equal(LogLevel.Error, error.Level);
        // Each host carries its own port; the default port that nobody configured is not added.
        Assert.Contains($"at {hosts}/{Database(b)} (", Sides(error).Registered);
        Assert.DoesNotContain(password, error.Message);
        Assert.DoesNotContain(user, error.Message);
    }

    [Fact]
    public async Task TheSameServer_UnderAnotherHostName_IsAsked()
    {
        // The host name is part of the address: another name for the same server is asked, which a wrong password fails.
        var direct = new NpgsqlConnectionStringBuilder(A);
        await using var renamed = NpgsqlDataSource.Create(new NpgsqlConnectionStringBuilder(A)
            { Host = direct.Host == "localhost" ? "127.0.0.1" : "localhost", Password = "wrong" }.ConnectionString);
        var log = new LogSink();
        var services = Services(log);
        AddEf(services, Layout, A);
        services.AddTestSchema().AddNpgsqlOutboxServices(renamed);
        services.AddOutboxStorageLayout(Layout);
        await using var provider = services.BuildServiceProvider();

        await StartAsync(provider);

        Assert.Equal(LogLevel.Warning, Assert.Single(log.Entries, e => e.Level >= LogLevel.Warning).Level);
    }

    [Fact]
    public async Task TheHostsOwnCancellation_PassesThrough_AndLogsNothing()
    {
        using var silent = new TcpListener(IPAddress.Loopback, 0);
        silent.Start();
        await using var nowhere = NpgsqlDataSource.Create(new NpgsqlConnectionStringBuilder(A)
            { Host = "127.0.0.1", Port = ((IPEndPoint)silent.LocalEndpoint).Port, Timeout = 7 }.ConnectionString);
        var log = new LogSink();
        var services = Services(log);
        AddEf(services, Layout, A);
        services.AddTestSchema().AddNpgsqlOutboxServices(nowhere);
        services.AddOutboxStorageLayout(Layout);
        await using var provider = services.BuildServiceProvider();
        using var stopping = new CancellationTokenSource(TimeSpan.FromSeconds(2));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            provider.GetServices<IHostedService>().OfType<OutboxSchemaCheck>().Single().StartAsync(stopping.Token));

        AssertSilent(log);
    }

    [Fact]
    public async Task TwoContexts_OnOneDatabase_AreSilent()
    {
        var log = new LogSink();
        var services = Services(log);
        AddEf(services, Layout, A);
        AddEf(services, Layout, A, second: true);
        await using var provider = services.BuildServiceProvider();

        await StartAsync(provider);

        AssertSilent(log);
    }

    [Fact]
    public async Task EfContextAndDataSource_OnOneDatabase_AreSilent_AndOpenNothing()
    {
        // A wrong password: a connection opened for the comparison would fail and log a warning.
        await using var sourceA = NpgsqlDataSource.Create(new NpgsqlConnectionStringBuilder(A) { Password = "wrong" }.ConnectionString);
        var log = new LogSink();
        var services = Services(log);
        AddEf(services, Layout, A);
        services.AddTestSchema().AddNpgsqlOutboxServices(sourceA);
        services.AddOutboxStorageLayout(Layout);
        await using var provider = services.BuildServiceProvider();

        await StartAsync(provider);

        AssertSilent(log);
    }

    [Fact]
    public async Task TheSameCalls_Repeated_AddNothing_AndAreSilent()
    {
        await using var sourceA = NpgsqlDataSource.Create(A);
        var log = new LogSink();
        var services = Services(log);
        AddEf(services, Layout, A);
        AddEf(services, Layout, A);
        services.AddTestSchema().AddNpgsqlOutboxServices(sourceA);
        services.AddTestSchema().AddNpgsqlOutboxServices(sourceA);
        services.AddOutboxStorageLayout(Layout);
        await using var provider = services.BuildServiceProvider();

        await StartAsync(provider);

        // One record per key: the context type, and the unit-of-work provider.
        Assert.Equal(2, services.Count(d => d.ServiceType.Name == "OutboxRegistration"));
        AssertSilent(log);
    }

    [Fact]
    public async Task DispatchDataSource_WithOtherPoolSettings_OnTheSameDatabase_IsSilent_AndOpensNothing()
    {
        await using var writer = NpgsqlDataSource.Create(new NpgsqlConnectionStringBuilder(A) { Password = "wrong", MaxPoolSize = 3 }.ConnectionString);
        await using var dispatch = NpgsqlDataSource.Create(new NpgsqlConnectionStringBuilder(A) { ApplicationName = "outbox-dispatcher", MaxPoolSize = 7 }.ConnectionString);
        var log = new LogSink();
        var services = Services(log);
        services.AddTestSchema().AddNpgsqlOutboxServices(writer, dispatchDataSource: dispatch);
        services.AddOutboxStorageLayout(Layout);
        await using var provider = services.BuildServiceProvider();

        await StartAsync(provider);

        AssertSilent(log);
    }

    [Fact]
    public async Task TheSameDatabase_UnderAnotherAddress_IsSilent()
    {
        var direct = new NpgsqlConnectionStringBuilder(A);
        await using var proxy = PausableTcpProxy.Start(direct.Host!, direct.Port);
        await using var throughProxy = NpgsqlDataSource.Create(new NpgsqlConnectionStringBuilder(A) { Host = "127.0.0.1", Port = proxy.Port }.ConnectionString);
        var log = new LogSink();
        var services = Services(log);
        AddEf(services, Layout, A);
        services.AddTestSchema().AddNpgsqlOutboxServices(throughProxy);
        services.AddOutboxStorageLayout(Layout);
        await using var provider = services.BuildServiceProvider();

        await StartAsync(provider);

        AssertSilent(log);
    }

    [Fact]
    public async Task WithoutTheWorker_TwoDatabases_AreSilent()
    {
        var (b, _, _) = await OtherDatabaseAsync();
        var log = new LogSink();
        var services = Services(log, worker: false);
        AddEf(services, Layout, A);
        AddEf(services, Layout, b, second: true);
        await using var provider = services.BuildServiceProvider();

        await StartAsync(provider);

        AssertSilent(log);
    }

    [Fact]
    public async Task AnUnansweringDatabase_LogsOneWarning_WithinTheLimit()
    {
        // Accepts the connection and never answers, so only the check's own limit ends the wait. The abandoned open fails
        // at its Timeout of 7 s, after the check returned; nobody may leave that fault unobserved.
        using var silent = new TcpListener(IPAddress.Loopback, 0);
        silent.Start();
        await using var nowhere = NpgsqlDataSource.Create(new NpgsqlConnectionStringBuilder(A)
            { Host = "127.0.0.1", Port = ((IPEndPoint)silent.LocalEndpoint).Port, Timeout = 7 }.ConnectionString);
        var log = new LogSink();
        var services = Services(log);
        AddEf(services, Layout, A);
        services.AddTestSchema().AddNpgsqlOutboxServices(nowhere);
        services.AddOutboxStorageLayout(Layout);
        await using var provider = services.BuildServiceProvider();
        var unobserved = new List<Exception>();
        EventHandler<UnobservedTaskExceptionEventArgs> record = (_, e) =>
        {
            if (e.Exception.ToString().Contains(nameof(OutboxRegistration), StringComparison.Ordinal))
                lock (unobserved) unobserved.Add(e.Exception);
        };
        TaskScheduler.UnobservedTaskException += record;
        try
        {
            var took = await StartAsync(provider);

            var warning = Assert.Single(log.Entries, e => e.Level >= LogLevel.Warning);
            Assert.Equal(LogLevel.Warning, warning.Level);
            Assert.NotNull(warning.Exception);
            Assert.InRange(took, TimeSpan.Zero, TimeSpan.FromSeconds(7));
            // Past the abandoned open's Timeout; a fault nobody observed is reported when its task is collected.
            await Task.Delay(TimeSpan.FromSeconds(10) - took);
            for (var i = 0; i < 3; i++)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
            }
            lock (unobserved) Assert.Empty(unobserved);
        }
        finally
        {
            TaskScheduler.UnobservedTaskException -= record;
        }
    }

    [Fact]
    public async Task AFactoryThatThrows_LogsOneWarning_AndTheNextRegistrationIsStillChecked()
    {
        var (b, _, _) = await OtherDatabaseAsync();
        await using var sourceB = NpgsqlDataSource.Create(b);
        var log = new LogSink();
        var services = Services(log);
        AddEf(services, Layout, A);
        services.AddSingleton<IDbContextFactory<SecondSingleTableDbContext>>(new ThrowingFactory());
        services.AddOutboxServices<SecondSingleTableDbContext>();
        services.AddTestSchema().AddNpgsqlOutboxServices(sourceB);
        services.AddOutboxStorageLayout(Layout);
        await using var provider = services.BuildServiceProvider();

        await StartAsync(provider);

        var warning = Assert.Single(log.Entries, e => e.Level == LogLevel.Warning);
        Assert.IsType<InvalidOperationException>(warning.Exception);
        Assert.Contains(Address(b), Sides(Assert.Single(log.Entries, e => e.Level >= LogLevel.Error)).Registered);
    }

    [Fact]
    public async Task ACustomStore_IsSilent()
    {
        var (b, _, _) = await OtherDatabaseAsync();
        var log = new LogSink();
        var services = Services(log);
        services.AddSingleton<IOutboxStore>(new MemoryOutboxStore(0));
        AddEf(services, Layout, A);
        AddEf(services, Layout, b, second: true);
        await using var provider = services.BuildServiceProvider();

        await StartAsync(provider);

        AssertSilent(log);
    }

    [Fact]
    public async Task NoFactoryForTheSecondContext_IsSilent_AndTheHostStarts()
    {
        var log = new LogSink();
        var services = Services(log);
        AddEf(services, Layout, A);
        services.AddOutboxServices<SecondSingleTableDbContext>();
        await using var provider = services.BuildServiceProvider();

        await StartAsync(provider);

        AssertSilent(log);
    }

    public sealed class SecondSingleTableDbContext(DbContextOptions<SecondSingleTableDbContext> options) : FirstMicroserviceDbContext(options)
    {
        protected override OutboxStorageLayout StorageLayout => OutboxStorageLayout.SingleTable;
    }

    public sealed class SecondSplitDbContext(DbContextOptions<SecondSplitDbContext> options) : FirstMicroserviceDbContext(options)
    {
        protected override OutboxStorageLayout StorageLayout => OutboxStorageLayout.Split;
    }

    private sealed class SecondServer : DbInDocker;

    private sealed class SlowFactory<T>(TestDbContextFactory<T> inner) : IDbContextFactory<T> where T : DbContext
    {
        private int _calls;

        public T CreateDbContext()
        {
            if (Interlocked.Increment(ref _calls) == 1) Thread.Sleep(TimeSpan.FromSeconds(6));
            return inner.CreateDbContext();
        }
    }

    private sealed class ThrowingFactory : IDbContextFactory<SecondSingleTableDbContext>
    {
        public SecondSingleTableDbContext CreateDbContext() => throw new InvalidOperationException("No tenant at startup.");
    }

    private sealed class ThrowsOnDispose : IDisposable
    {
        public const string Text = "No request at startup.";
        public void Dispose() => throw new InvalidOperationException(Text);
    }

    private sealed class NoPublisher : IOutboxPublisher
    {
        public ValueTask<OutboxPublishResult> PublishAsync(OutboxStoredMessage message, CancellationToken ct = default) => new(OutboxPublishResult.Published);
    }

    private sealed record LogEntry(LogLevel Level, string Message, Exception? Exception);

    private sealed class LogSink : ILogger, ILoggerProvider
    {
        private readonly List<LogEntry> _entries = [];
        public IReadOnlyList<LogEntry> Entries { get { lock (_entries) return [.. _entries]; } }
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel level) => level >= LogLevel.Information;
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? exception, Func<TState, Exception?, string> format)
        {
            if (IsEnabled(level)) lock (_entries) _entries.Add(new(level, format(state, exception), exception));
        }
        public ILogger CreateLogger(string category) => this;
        public void Dispose() { }
    }
}

/// <summary>The address the startup check compares and logs, without a server.</summary>
public sealed class OutboxDispatchTargetAddressTests
{
    [Theory]
    [InlineData("Host=db;Database=orders", "db:5432/orders")]
    [InlineData("Host=db;Port=5433;Database=orders", "db:5433/orders")]
    [InlineData("Host=db:5433;Database=orders", "db:5433/orders")]
    [InlineData("Host=db1:5433,db2:5434;Database=orders", "db1:5433,db2:5434/orders")]
    [InlineData("Host=db1,db2;Port=5433;Database=orders", "db1,db2:5433/orders")]
    [InlineData("Host=::1,::2;Port=5433;Database=orders", "::1,::2:5433/orders")]
    [InlineData("Host=[::1]:5433,[::2]:5434;Database=orders", "[::1]:5433,[::2]:5434/orders")]
    public void Address_NamesHostPortAndDatabaseOnly(string connectionString, string expected)
    {
        using var connection = new NpgsqlConnection(connectionString + ";Username=someone;Password=secret");

        Assert.Equal(expected, OutboxRegistration.Address(connection));
    }

    [Fact]
    public void Address_OfAConnectionWithoutAConnectionString_NamesTheCause()
    {
        // UseNpgsql() with the connection string set later, for example per tenant.
        using var connection = new NpgsqlConnection();

        Assert.Contains("connection string", Assert.Throws<InvalidOperationException>(() => OutboxRegistration.Address(connection)).Message);
    }
}

[Collection(Name)]
public sealed class SingleTableOutboxDispatchTargetCheckTests(LayoutDatabases databases) : OutboxDispatchTargetCheckTests(databases, OutboxStorageLayout.SingleTable)
{
    internal const string Name = "OutboxDispatchTargetCheckTests";
}

[Collection(SingleTableOutboxDispatchTargetCheckTests.Name)]
public sealed class SplitOutboxDispatchTargetCheckTests(LayoutDatabases databases) : OutboxDispatchTargetCheckTests(databases, OutboxStorageLayout.Split);

[CollectionDefinition(SingleTableOutboxDispatchTargetCheckTests.Name)]
public sealed class OutboxDispatchTargetCheckTestsCollection : ICollectionFixture<LayoutDatabases>;
