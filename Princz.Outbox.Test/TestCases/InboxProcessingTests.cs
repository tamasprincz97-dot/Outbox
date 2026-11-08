using System.Reflection;
using MassTransit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.DependencyInjection;
using Princz.Outbox.Inbox;
using Princz.Outbox.Inbox.Repository;
using Princz.Outbox.Inbox.Repository.EFCore;
using Princz.Outbox.Inbox.Repository.Npgsql;
using Princz.Outbox.Test.ExampleServices.FirstMicroservice.Entities;
using Princz.Outbox.Test.ExampleServices.IntegrationEvents;
using Princz.Outbox.Test.TestUtils.PostgreSql;
using RedLockNet;
using Npgsql;
using Xunit;

namespace Princz.Outbox.Test.TestCases;

public class InboxProcessingTests(TestDbInDockerFixture fixture) : TestDbTestBase(fixture)
{
    [Fact]
    public async Task EmptyMessageId_FailsTheDelivery_InsteadOfDeduplicatingOnIt()
    {
        var message = CreateMessage() with { OutboxMessageId = Guid.Empty };
        await using var repository = await CreateRepositoryAsync(directNpgsql: true);
        var handled = false;
        var consumer = new TestConsumer(repository.Repository, _ => { handled = true; return Task.CompletedTask; });

        await Assert.ThrowsAsync<ArgumentException>(() => consumer.Consume(CreateContext(message)));

        Assert.False(handled);
        await using var verification = TestDbContextFactory.CreateDbContext();
        Assert.False(await verification.InboxMessages.AnyAsync(x => x.MessageId == Guid.Empty.ToString()));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RunningHandler_DoesNotExposeCompletedMarkerBeforeSuccess(bool directNpgsql)
    {
        var message = CreateMessage();
        await using var repository = await CreateRepositoryAsync(directNpgsql);
        var consumer = new TestConsumer(repository.Repository, async _ =>
        {
            // A process crash here must leave the delivery eligible for another attempt.
            await using var observer = TestDbContextFactory.CreateDbContext();
            Assert.False(await observer.InboxMessages.AnyAsync(x => x.MessageId == message.OutboxMessageId.ToString()));
        });

        await consumer.Consume(CreateContext(message));

        await using var verification = TestDbContextFactory.CreateDbContext();
        Assert.Single(await verification.InboxMessages.Where(x => x.MessageId == message.OutboxMessageId.ToString()).ToListAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConcurrentDelivery_DoesNotAcknowledgeAnUnfinishedFirstAttempt(bool directNpgsql)
    {
        var message = CreateMessage();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        await using var firstRepository = await CreateRepositoryAsync(directNpgsql);
        await using var secondRepository = await CreateRepositoryAsync(directNpgsql);
        var first = new TestConsumer(firstRepository.Repository, async _ =>
        {
            Interlocked.Increment(ref calls);
            entered.SetResult();
            await release.Task;
        }).Consume(CreateContext(message));
        await Task.WhenAny(entered.Task, first).WaitAsync(TimeSpan.FromSeconds(10));
        if (first.IsCompleted)
            await first;
        var second = new TestConsumer(secondRepository.Repository, _ =>
        {
            Interlocked.Increment(ref calls);
            return Task.CompletedTask;
        }).Consume(CreateContext(message));

        try
        {
            var winner = await Task.WhenAny(second, Task.Delay(300));
            Assert.NotSame(second, winner);
        }
        finally
        {
            release.TrySetResult();
            await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(10));
        }
        Assert.Equal(1, calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HandlerFailure_LeavesNoMarker_AndRedeliveryRunsHandler(bool directNpgsql)
    {
        var message = CreateMessage();
        await using (var repository = await CreateRepositoryAsync(directNpgsql))
        {
            var consumer = new TestConsumer(repository.Repository, _ => throw new InvalidOperationException("handler failure"));
            await Assert.ThrowsAsync<InvalidOperationException>(() => consumer.Consume(CreateContext(message)));
        }
        await using (var observer = TestDbContextFactory.CreateDbContext())
            Assert.False(await observer.InboxMessages.AnyAsync(x => x.MessageId == message.OutboxMessageId.ToString()));

        var calls = 0;
        await using var retryRepository = await CreateRepositoryAsync(directNpgsql);
        await new TestConsumer(retryRepository.Repository, _ =>
        {
            calls++;
            return Task.CompletedTask;
        }).Consume(CreateContext(message));
        Assert.Equal(1, calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CompletedDelivery_IsDeduplicatedByDatabaseWithoutRedis(bool directNpgsql)
    {
        var message = CreateMessage();
        var calls = 0;
        for (var attempt = 0; attempt < 2; attempt++)
        {
            await using var repository = await CreateRepositoryAsync(directNpgsql);
            await new TestConsumer(repository.Repository, _ =>
            {
                calls++;
                return Task.CompletedTask;
            }).Consume(CreateContext(message));
        }
        Assert.Equal(1, calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AbandonedSession_RollsBackDatabaseBusinessWrites_AndAllowsRetry(bool directNpgsql)
    {
        var id = Guid.NewGuid().ToString();
        var productName = $"rollback-{id}";
        await using var repository = await CreateRepositoryAsync(directNpgsql);
        await using (var session = await repository.Repository.BeginProcessingAsync(id, "abandoned"))
        {
            Assert.NotNull(session);
            await using var command = session.Transaction.Connection!.CreateCommand();
            command.Transaction = session.Transaction;
            command.CommandText = "INSERT INTO data.products (name) VALUES (@name)";
            var parameter = command.CreateParameter();
            parameter.ParameterName = "name";
            parameter.Value = productName;
            command.Parameters.Add(parameter);
            await command.ExecuteNonQueryAsync();
            // Disposing without commit models a lost delivery/process connection.
        }

        await using var observer = TestDbContextFactory.CreateDbContext();
        Assert.False(await observer.Products.AnyAsync(x => x.Name == productName));
        Assert.False(await observer.InboxMessages.AnyAsync(x => x.MessageId == id));
        await using var retry = await repository.Repository.BeginProcessingAsync(id, "abandoned");
        Assert.NotNull(retry);
        await retry.CommitAsync();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnfinishedClaim_CancellationFailsDelivery_AndRollbackLetsWaiterProcess(bool directNpgsql)
    {
        var id = Guid.NewGuid().ToString();
        await using var first = await CreateRepositoryAsync(directNpgsql);
        await using var second = await CreateRepositoryAsync(directNpgsql);
        var session = await first.Repository.BeginProcessingAsync(id, "waiter");
        Assert.NotNull(session);
        try
        {
            using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                await second.Repository.BeginProcessingAsync(id, "waiter", cancellation.Token));

            var waiting = second.Repository.BeginProcessingAsync(id, "waiter");
            await session.DisposeAsync();
            await using var winner = await waiting.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.NotNull(winner);
            await winner.CommitAsync();
        }
        finally
        {
            await session.DisposeAsync();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DatabaseOnlyRegistration_ProcessesAndDeduplicatesWithoutRedis(bool directNpgsql)
    {
        var services = new ServiceCollection();
        await using var dataSource = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        if (directNpgsql)
            services.AddNpgsqlInboxServices(dataSource);
        else
        {
            services.AddSingleton<IDbContextFactory<FirstMicroserviceDbContext>>(TestDbContextFactory);
            services.AddInboxServices<FirstMicroserviceDbContext>();
        }

        await using var provider = services.BuildServiceProvider();
        var message = CreateMessage();
        var calls = 0;
        for (var attempt = 0; attempt < 2; attempt++)
        {
            await using var scope = provider.CreateAsyncScope();
            var repository = scope.ServiceProvider.GetRequiredService<IInboxRepository>();
            var cache = scope.ServiceProvider.GetRequiredService<IInboxService>();
            await new TestConsumer(repository, _ =>
            {
                calls++;
                return Task.CompletedTask;
            }, cache).Consume(CreateContext(message));
        }
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task ExplicitNpgsqlRegistration_UsesItsPassedDatasource_WhenAnotherIsAlreadyRegistered()
    {
        await using var sourceA = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        await using var administrator = await sourceA.OpenConnectionAsync();
        var databaseName = "inbox_explicit_" + Guid.NewGuid().ToString("N");
        await using (var createDatabase = new NpgsqlCommand($"CREATE DATABASE {databaseName}", administrator))
            await createDatabase.ExecuteNonQueryAsync();
        try
        {
            var sourceBString = new NpgsqlConnectionStringBuilder(TestDbContextFactory.ConnectionString) { Database = databaseName }.ConnectionString;
            await using var sourceB = NpgsqlDataSource.Create(sourceBString);
            await using (var setup = sourceB.CreateCommand("""
                CREATE SCHEMA outbox;
                CREATE TABLE outbox.inbox_messages (
                    message_id text NOT NULL, consumer_type text NOT NULL,
                    processed_on_utc timestamptz NOT NULL,
                    PRIMARY KEY (message_id, consumer_type));
                """))
                await setup.ExecuteNonQueryAsync();

            var services = new ServiceCollection();
            services.AddSingleton(sourceA);
            services.AddNpgsqlInboxServices(sourceB);
            var messageId = Guid.NewGuid().ToString();
            await using (var provider = services.BuildServiceProvider())
            await using (var scope = provider.CreateAsyncScope())
            {
                var repository = scope.ServiceProvider.GetRequiredService<IInboxRepository>();
                await using var session = await repository.BeginProcessingAsync(messageId, "explicit-source");
                Assert.NotNull(session);
                await session.CommitAsync();
            }

            // Disposing the provider must leave both caller-owned sources usable.
            await using var countA = sourceA.CreateCommand("SELECT count(*) FROM outbox.inbox_messages WHERE message_id = $1");
            countA.Parameters.AddWithValue(messageId);
            await using var countB = sourceB.CreateCommand("SELECT count(*) FROM outbox.inbox_messages WHERE message_id = $1");
            countB.Parameters.AddWithValue(messageId);
            Assert.Equal(0L, await countA.ExecuteScalarAsync());
            Assert.Equal(1L, await countB.ExecuteScalarAsync());
        }
        finally
        {
            await using var dropDatabase = new NpgsqlCommand($"DROP DATABASE {databaseName} WITH (FORCE)", administrator);
            await dropDatabase.ExecuteNonQueryAsync();
        }
    }

    [Fact]
    public async Task SessionAwareHandler_SavesDatabaseBusinessChangesAtomically_AndRollsBackFailure()
    {
        var failedMessage = CreateMessage();
        var successMessage = CreateMessage();
        var failedName = $"failed-{failedMessage.OutboxMessageId}";
        var successName = $"success-{successMessage.OutboxMessageId}";
        await using var repository = await CreateRepositoryAsync(false);
        var failed = new SessionConsumer(repository.Repository, async session =>
        {
            var context = Assert.IsType<FirstMicroserviceDbContext>(session.DbContext);
            context.Products.Add(new Product { Name = failedName });
            await context.SaveChangesAsync();
            throw new InvalidOperationException("after business save");
        });
        await Assert.ThrowsAsync<InvalidOperationException>(() => failed.Consume(CreateContext(failedMessage)));

        var success = new SessionConsumer(repository.Repository, session =>
        {
            var context = Assert.IsType<FirstMicroserviceDbContext>(session.DbContext);
            context.Products.Add(new Product { Name = successName });
            // CommitAsync must include pending EF changes without a separate handler SaveChanges.
            return Task.CompletedTask;
        });
        await success.Consume(CreateContext(successMessage));

        await using var observer = TestDbContextFactory.CreateDbContext();
        Assert.False(await observer.Products.AnyAsync(x => x.Name == failedName));
        Assert.True(await observer.Products.AnyAsync(x => x.Name == successName));
        Assert.False(await observer.InboxMessages.AnyAsync(x => x.MessageId == failedMessage.OutboxMessageId.ToString()));
        Assert.True(await observer.InboxMessages.AnyAsync(x => x.MessageId == successMessage.OutboxMessageId.ToString()));
    }

    private FirstMicroserviceDbContext CreateRetryingContext() => new(new DbContextOptionsBuilder<FirstMicroserviceDbContext>()
        .UseNpgsql(TestDbContextFactory.ConnectionString, npgsql => npgsql.EnableRetryOnFailure()).Options);

    [Fact]
    public async Task RetryingStrategy_CommitsTrackedBusinessChangesAndMarker()
    {
        var message = CreateMessage();
        var name = $"retrying-{message.OutboxMessageId}";
        await using var repository = new EFCoreInboxRepository<FirstMicroserviceDbContext>(CreateRetryingContext());
        var consumer = new SessionConsumer(repository, session =>
        {
            Assert.IsType<FirstMicroserviceDbContext>(session.DbContext).Products.Add(new Product { Name = name });
            return Task.CompletedTask;
        });

        await consumer.Consume(CreateContext(message));

        await using var observer = TestDbContextFactory.CreateDbContext();
        Assert.Equal(1, await observer.Products.CountAsync(x => x.Name == name));
        Assert.True(await observer.InboxMessages.AnyAsync(x => x.MessageId == message.OutboxMessageId.ToString()));
    }

    [Fact]
    public async Task RetryingStrategy_TransientFailure_ReplaysHandlerWithoutRepeatingItsWrites()
    {
        var message = CreateMessage();
        var name = $"replayed-{message.OutboxMessageId}";
        var calls = 0;
        await using var repository = new EFCoreInboxRepository<FirstMicroserviceDbContext>(CreateRetryingContext());
        var consumer = new SessionConsumer(repository, session =>
        {
            Assert.IsType<FirstMicroserviceDbContext>(session.DbContext).Products.Add(new Product { Name = name });
            return ++calls == 1 ? throw new NpgsqlException("transient", new TimeoutException()) : Task.CompletedTask;
        });

        await consumer.Consume(CreateContext(message));

        Assert.Equal(2, calls);
        await using var observer = TestDbContextFactory.CreateDbContext();
        Assert.Equal(1, await observer.Products.CountAsync(x => x.Name == name));
        Assert.Equal(1, await observer.InboxMessages.CountAsync(x => x.MessageId == message.OutboxMessageId.ToString()));
    }

    [Fact]
    public async Task RetryingStrategy_NonTransientFailure_IsNotReplayedAndLeavesNoMarker()
    {
        var message = CreateMessage();
        var calls = 0;
        await using var repository = new EFCoreInboxRepository<FirstMicroserviceDbContext>(CreateRetryingContext());
        var consumer = new SessionConsumer(repository, _ =>
        {
            calls++;
            throw new InvalidOperationException("handler failure");
        });

        await Assert.ThrowsAsync<InvalidOperationException>(() => consumer.Consume(CreateContext(message)));

        Assert.Equal(1, calls);
        await using var observer = TestDbContextFactory.CreateDbContext();
        Assert.False(await observer.InboxMessages.AnyAsync(x => x.MessageId == message.OutboxMessageId.ToString()));
    }

    [Fact]
    public async Task CompletedHandler_ReleasesDatabaseConnectionBeforeOptionalCacheUpdate()
    {
        var connectionString = new NpgsqlConnectionStringBuilder(TestDbContextFactory.ConnectionString) { MaxPoolSize = 1 }.ConnectionString;
        await using var dataSource = NpgsqlDataSource.Create(connectionString);
        using var firstRepository = new NpgsqlInboxRepository(dataSource);
        using var secondRepository = new NpgsqlInboxRepository(dataSource);
        var cache = new BlockingCompletionCache();
        var consume = new TestConsumer(firstRepository, _ => Task.CompletedTask, cache).Consume(CreateContext(CreateMessage()));
        await cache.MarkEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        try
        {
            // Cache latency must not occupy the only database pool slot after commit.
            using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(1));
            Assert.True(await secondRepository.TryAddAsync(Guid.NewGuid().ToString(), "cache-independent", cancellation.Token));
        }
        finally
        {
            cache.ReleaseMark.TrySetResult();
            await consume.WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

    private Task<RepositoryLease> CreateRepositoryAsync(bool directNpgsql)
    {
        if (!directNpgsql)
            return Task.FromResult(new RepositoryLease(new EFCoreInboxRepository<FirstMicroserviceDbContext>(TestDbContextFactory.CreateDbContext())));
        var dataSource = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        return Task.FromResult(new RepositoryLease(new NpgsqlInboxRepository(dataSource), dataSource));
    }

    private sealed class RepositoryLease(IInboxRepository repository, NpgsqlDataSource? dataSource = null) : IAsyncDisposable
    {
        public IInboxRepository Repository => repository;
        public async ValueTask DisposeAsync()
        {
            if (repository is IAsyncDisposable asyncDisposable)
                await asyncDisposable.DisposeAsync();
            else if (repository is IDisposable disposable)
                disposable.Dispose();
            if (dataSource is not null)
                await dataSource.DisposeAsync();
        }
    }

    private static ProductAddedEvent CreateMessage() => new()
    {
        Id = 1, Name = "inbox-transaction", CreationDate = DateTime.UtcNow, OutboxMessageId = Guid.NewGuid()
    };

    private static ConsumeContext<ProductAddedEvent> CreateContext(ProductAddedEvent message, CancellationToken ct = default)
    {
        var context = DispatchProxy.Create<ConsumeContext<ProductAddedEvent>, MessageContextProxy>();
        var proxy = (MessageContextProxy)(object)context;
        proxy.Message = message;
        proxy.CancellationToken = ct;
        return context;
    }

    public class MessageContextProxy : DispatchProxy
    {
        public ProductAddedEvent Message { get; set; } = null!;
        public CancellationToken CancellationToken { get; set; }
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => targetMethod?.Name switch
        {
            "get_Message" => Message,
            "get_CancellationToken" => CancellationToken,
            _ => throw new NotSupportedException(targetMethod?.Name)
        };
    }

    private sealed class TestConsumer(IInboxRepository repository, Func<ProductAddedEvent, Task> handler, IInboxService? cache = null)
        : InboxConsumer<ProductAddedEvent>(cache ?? new NoCache(), repository, NullLogger<InboxConsumer<ProductAddedEvent>>.Instance)
    {
        protected override Task ConsumeMessage(ProductAddedEvent message) => handler(message);
    }

    private sealed class SessionConsumer(IInboxRepository repository, Func<IInboxProcessingSession, Task> handler)
        : InboxConsumer<ProductAddedEvent>(new NoCache(), repository, NullLogger<InboxConsumer<ProductAddedEvent>>.Instance)
    {
        protected override Task ConsumeMessage(ProductAddedEvent message, IInboxProcessingSession session, CancellationToken ct) => handler(session);
    }

    private sealed class NoCache : IInboxService
    {
        public ValueTask<bool> IsMessageAlreadyProcessed(string type, string messageId, CancellationToken ct = default) => ValueTask.FromResult(false);
        public Task<IRedLock> LockMessageForProcessing(string messageId) => Task.FromResult<IRedLock>(null!);
        public ValueTask<bool> MarkMessageAsProcessed(string type, string messageId, CancellationToken ct = default) => ValueTask.FromResult(false);
    }

    private sealed class BlockingCompletionCache : IInboxService
    {
        public TaskCompletionSource MarkEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseMark { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ValueTask<bool> IsMessageAlreadyProcessed(string type, string messageId, CancellationToken ct = default) => ValueTask.FromResult(false);
        public Task<IRedLock> LockMessageForProcessing(string messageId) => Task.FromResult<IRedLock>(null!);
        public async ValueTask<bool> MarkMessageAsProcessed(string type, string messageId, CancellationToken ct = default)
        {
            MarkEntered.SetResult();
            await ReleaseMark.Task;
            return true;
        }
    }
}
