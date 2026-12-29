using System.Reflection;
using MassTransit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.DependencyInjection;
using Princz.Outbox.Test.ExampleServices.FirstMicroservice.Entities;
using Princz.Outbox.Test.ExampleServices.IntegrationEvents;
using Princz.Outbox.Test.TestUtils;
using Princz.Outbox.Test.TestUtils.PostgreSql;
using Npgsql;
using Xunit;
using Xunit.Abstractions;
using Princz.Outbox.Persistence.EFCore;
using Princz.Outbox.Persistence.Npgsql;
using Princz.Outbox.Transport.MassTransit;

namespace Princz.Outbox.Test.TestCases;

public class InboxProcessingTests(TestDbInDockerFixture fixture, ITestOutputHelper output) : TestDbTestBase(fixture)
{
    // The id is part of every stored dedup key: changing the hash re-admits every message still inside the retention window.
    [Fact]
    public void ConsumerId_IsAStableFnv1aHashOfTheFullTypeName()
    {
        Assert.Equal(-1759429197, InboxConsumerId.Of("Consumer"));
        Assert.Equal(InboxConsumerId.Of(typeof(TestConsumer).FullName!), InboxConsumerId.Of(typeof(TestConsumer)));
        // A closed generic's FullName carries each argument's assembly version; the stable name does not.
        Assert.Equal("System.Collections.Generic.List`1[System.Collections.Generic.KeyValuePair`2[System.String,System.Int32]]",
            InboxConsumerId.StableName(typeof(List<KeyValuePair<string, int>>)));
        Assert.Equal(InboxConsumerId.Of(InboxConsumerId.StableName(typeof(List<int>))), InboxConsumerId.Of(typeof(List<int>)));
    }

    // MassTransit builds a consumer per message, so the id of its type is looked up per delivery.
#if DEBUG
    [Fact(Skip = "Allocation bound is measured on Release builds only.")]
#else
    [Fact]
#endif
    public void ConsumerId_OfAGenericConsumerType_AllocatesNothingAfterTheFirst()
    {
        var type = typeof(Dictionary<string, List<int>>);
        var expected = InboxConsumerId.Of(InboxConsumerId.StableName(type));
        Assert.Equal(expected, InboxConsumerId.Of(type));

        var before = GC.GetAllocatedBytesForCurrentThread();
        var id = InboxConsumerId.Of(type);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(expected, id);
        Assert.Equal(0, allocated);
    }

    [Fact]
    public async Task InboxInsert_ReportsTheMarkerInserted_AndNotInsertedOnceItIsCommitted()
    {
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        var messageId = Guid.NewGuid();
        foreach (var inserted in new[] { true, false })
        {
            await using var connection = await source.OpenConnectionAsync();
            await using var transaction = await connection.BeginTransactionAsync();
            Assert.Equal(inserted, await NpgsqlInboxInsert.TryInsertAsync(connection, transaction, messageId, 12, CancellationToken.None));
            await transaction.CommitAsync();
        }
    }

    [Fact]
    public async Task NpgsqlRegistration_SharesOneStatelessRepositoryAcrossScopes()
    {
        var services = new ServiceCollection();
        await using var dataSource = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        services.AddNpgsqlInboxServices(dataSource);
        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        await using var first = provider.CreateAsyncScope();
        await using var second = provider.CreateAsyncScope();

        Assert.Same(first.ServiceProvider.GetRequiredService<IInboxRepository>(), second.ServiceProvider.GetRequiredService<IInboxRepository>());
    }

    [Fact]
    public async Task NpgsqlSession_SecondCommit_Throws()
    {
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        await using var session = await new NpgsqlInboxRepository(source).BeginProcessingAsync(Guid.NewGuid(), 13);
        Assert.NotNull(session);
        await session.CommitAsync();

        await Assert.ThrowsAsync<InvalidOperationException>(() => session.CommitAsync().AsTask());
    }

    /// <summary>
    /// A warm delivery through the direct Npgsql repository (begin, commit, dispose): 1,984 B before the insert became a
    /// pooled ValueTask on the reader and the session's commit lost its state machine; 1,288 B on 2026-12-02 (shared Linux
    /// VM, Npgsql 10.0.3, .NET 10), the same as a tier-1 measurement in the test host after a 2 s warm-up; 1,528 B on
    /// 2026-12-26, against 1,304 B just before, since the session sends a check in front of its COMMIT and reads both results.
    /// What remains is mostly Npgsql's: the connection object, its open and execute boxes, the transaction, and the session. In some
    /// child processes on the same VM nearly every delivery took 416 B instead (3 of 13 runs); the bound is an upper bound.
    /// </summary>
    // Measured in a child process with tiered compilation off, so every method is fully optimized from its first call. In
    // the test host the result depended on whether tiering promoted Npgsql's path within the warm-up: until it does, Npgsql
    // 10.0.3 boxes in Enum.HasFlag (576 B per delivery, 1,864 B in all), and on GitHub's runners 2 s were not enough.
#if DEBUG
    [Fact(Skip = "Allocation bound is measured on Release builds only.")]
#else
    [Fact]
#endif
    public async Task NpgsqlRepository_WarmDelivery_StaysUnderItsAllocationBound()
    {
        var start = new System.Diagnostics.ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            Environment = { ["DOTNET_TieredCompilation"] = "0" },
        };
        foreach (var argument in new[] { "exec", typeof(InboxWarmDeliveryProbe).Assembly.Location, InboxWarmDeliveryProbe.Mode, TestDbContextFactory.ConnectionString })
            start.ArgumentList.Add(argument);
        using var child = System.Diagnostics.Process.Start(start)!;
        var stdout = child.StandardOutput.ReadToEndAsync();
        var stderr = child.StandardError.ReadToEndAsync();
        try { await child.WaitForExitAsync().WaitAsync(TimeSpan.FromMinutes(2)); }
        catch (TimeoutException)
        {
            // Disposing the Process object does not end the child: kill it and whatever it started, then fail.
            child.Kill(entireProcessTree: true);
            await child.WaitForExitAsync();
            Assert.Fail($"The probe did not exit within 2 minutes and was killed: {await stderr}");
        }
        Assert.True(child.ExitCode == 0, $"The probe exited with {child.ExitCode}: {await stderr}");

        var measured = (await stdout).Trim().Split(',').Select(long.Parse).Order().ToArray();
        output.WriteLine($"Measured {measured.Length} deliveries after {InboxWarmDeliveryProbe.WarmUpDeliveries}: {string.Join(", ", measured)} B.");
        Assert.Equal(InboxWarmDeliveryProbe.MeasuredDeliveries, measured.Length);
        // The median: a delivery now and then also pays for something of Npgsql's own (184 or 448 B more).
        var median = measured[measured.Length / 2];
        Assert.True(median < 1_600, $"A warm delivery allocated {median} B (median of {measured.Length}).");
    }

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
        Assert.False(await verification.InboxMessages.AnyAsync(x => x.MessageId == Guid.Empty));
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
            Assert.False(await observer.InboxMessages.AnyAsync(x => x.MessageId == message.OutboxMessageId));
        });

        await consumer.Consume(CreateContext(message));

        await using var verification = TestDbContextFactory.CreateDbContext();
        Assert.Single(await verification.InboxMessages.Where(x => x.MessageId == message.OutboxMessageId).ToListAsync());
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
            Assert.False(await observer.InboxMessages.AnyAsync(x => x.MessageId == message.OutboxMessageId));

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
    public async Task CompletedDelivery_IsDeduplicatedByDatabase(bool directNpgsql)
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
        var id = Guid.NewGuid();
        var productName = $"rollback-{id}";
        await using var repository = await CreateRepositoryAsync(directNpgsql);
        await using (var session = await repository.Repository.BeginProcessingAsync(id, 1))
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
        await using var retry = await repository.Repository.BeginProcessingAsync(id, 1);
        Assert.NotNull(retry);
        await retry.CommitAsync();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnfinishedClaim_CancellationFailsDelivery_AndRollbackLetsWaiterProcess(bool directNpgsql)
    {
        var id = Guid.NewGuid();
        await using var first = await CreateRepositoryAsync(directNpgsql);
        await using var second = await CreateRepositoryAsync(directNpgsql);
        var session = await first.Repository.BeginProcessingAsync(id, 2);
        Assert.NotNull(session);
        try
        {
            using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                await second.Repository.BeginProcessingAsync(id, 2, cancellation.Token));

            var waiting = second.Repository.BeginProcessingAsync(id, 2).AsTask();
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
    public async Task Registration_ProcessesAndDeduplicates(bool directNpgsql)
    {
        var services = new ServiceCollection();
        await using var dataSource = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        if (directNpgsql)
        {
            services.AddNpgsqlInboxServices(dataSource);
        }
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
            await new TestConsumer(repository, _ =>
            {
                calls++;
                return Task.CompletedTask;
            }).Consume(CreateContext(message));
        }
        Assert.Equal(1, calls);
    }

    // A pool of one hands the failed attempt's context to the next delivery.
    [Theory]
    [InlineData("handler")]
    [InlineData("canceled")]
    [InlineData("final save")]
    [InlineData("commit")]
    public async Task PooledContextFactory_AfterAFailedOrCanceledAttempt_TheNextLeaseSavesOnlyItsOwnRow(string failure)
    {
        var services = new ServiceCollection();
        var failCommit = new FailNextCommit();
        services.AddPooledDbContextFactory<FirstMicroserviceDbContext>(
            o => o.UseNpgsql(TestDbContextFactory.ConnectionString).AddInterceptors(failCommit), poolSize: 1);
        services.AddInboxServices<FirstMicroserviceDbContext>();
        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        var id = OutboxMessageIds.New();
        var abandonedName = $"pooled-abandoned-{id}";
        var ownName = $"pooled-own-{id}";
        using var cancellation = new CancellationTokenSource();
        var existing = new Product { Name = $"pooled-existing-{id}" };
        await using (var setup = TestDbContextFactory.CreateDbContext())
        {
            setup.Products.Add(existing);
            await setup.SaveChangesAsync();
        }

        FirstMicroserviceDbContext? firstLease = null;
        var attempt = DeliverAsync(id, async (context, ct) =>
        {
            firstLease = context;
            Assert.True(context.Database.AutoSavepointsEnabled);
            // The duplicate key fails the save that the commit runs, after the handler returned.
            context.Products.Add(new Product { Id = failure == "final save" ? existing.Id : 0, Name = abandonedName });
            failCommit.Armed = failure == "commit";
            if (failure == "handler")
                throw new InvalidOperationException("handler failed");
            if (failure != "canceled")
                return;
            await cancellation.CancelAsync();
            await Task.Delay(Timeout.Infinite, ct);
        }, cancellation.Token);
        if (failure == "canceled")
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => attempt);
        else if (failure == "final save")
            await Assert.ThrowsAsync<DbUpdateException>(() => attempt);
        else
            Assert.Equal($"{failure} failed", (await Assert.ThrowsAsync<InvalidOperationException>(() => attempt)).Message);

        await DeliverAsync(id, (context, _) =>
        {
            AssertCleanLease(context);
            context.Products.Add(new Product { Name = ownName });
            return Task.CompletedTask;
        });
        // The commit turns automatic savepoints off for its own save: the lease after a commit has them on again.
        await DeliverAsync(OutboxMessageIds.New(), (context, _) =>
        {
            AssertCleanLease(context);
            return Task.CompletedTask;
        });

        await using var observer = TestDbContextFactory.CreateDbContext();
        Assert.False(await observer.Products.AnyAsync(x => x.Name == abandonedName));
        Assert.Equal(1, await observer.Products.CountAsync(x => x.Name == ownName));
        Assert.Equal(1, await observer.InboxMessages.CountAsync(x => x.MessageId == id));

        void AssertCleanLease(FirstMicroserviceDbContext context)
        {
            Assert.Same(firstLease, context);
            Assert.Empty(context.ChangeTracker.Entries());
            Assert.True(context.Database.AutoSavepointsEnabled);
        }

        async Task DeliverAsync(Guid messageId, Func<FirstMicroserviceDbContext, CancellationToken, Task> handler, CancellationToken ct = default)
        {
            await using var scope = provider.CreateAsyncScope();
            await InboxProcessor.ProcessAsync(scope.ServiceProvider.GetRequiredService<IInboxRepository>(), messageId, 28,
                static (run, session, token) => new ValueTask(run(Assert.IsType<FirstMicroserviceDbContext>(session.DbContext), token)),
                handler, NullLogger.Instance, ct);
        }
    }

    // EF Core does not reset a field the application added, so every delivery has to set it, also when it has no tenant.
    [Fact]
    public async Task PooledContextFactory_KeepsATenantField_UntilTheNextDeliverySetsIt()
    {
        var services = new ServiceCollection();
        services.AddPooledDbContextFactory<TenantDbContext>(o => o.UseNpgsql(TestDbContextFactory.ConnectionString), poolSize: 1);
        services.AddInboxServices<TenantDbContext>();
        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        var seen = new List<(string? OnEntry, string? Set)>();

        foreach (var tenant in new[] { "A", null, "B" })
        {
            await using var scope = provider.CreateAsyncScope();
            await InboxProcessor.ProcessAsync(scope.ServiceProvider.GetRequiredService<IInboxRepository>(), OutboxMessageIds.New(), 29,
                (current, session, _) =>
                {
                    var context = Assert.IsType<TenantDbContext>(session.DbContext);
                    var onEntry = context.Tenant;
                    context.Tenant = current;
                    seen.Add((onEntry, context.Tenant));
                    return ValueTask.CompletedTask;
                }, tenant, NullLogger.Instance);
        }

        Assert.Equal([(null, "A"), ("A", null), (null, "B")], seen);
    }

    // AddDbContextPool pools the scoped context only; the dedicated inbox context needs AddPooledDbContextFactory.
    [Fact]
    public async Task AddDbContextPool_DoesNotRegisterTheFactoryTheInboxNeeds()
    {
        var services = new ServiceCollection();
        services.AddDbContextPool<FirstMicroserviceDbContext>(o => o.UseNpgsql(TestDbContextFactory.ConnectionString));
        services.AddInboxServices<FirstMicroserviceDbContext>();
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();

        var error = Assert.Throws<InvalidOperationException>(() => scope.ServiceProvider.GetRequiredService<IInboxRepository>());

        Assert.Contains("IDbContextFactory", error.Message, StringComparison.Ordinal);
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
                    message_id uuid NOT NULL, consumer_id integer NOT NULL,
                    processed_on_utc timestamptz NOT NULL DEFAULT clock_timestamp(),
                    PRIMARY KEY (message_id, consumer_id));
                """))
            {
                await setup.ExecuteNonQueryAsync();
            }

            var services = new ServiceCollection();
            services.AddSingleton(sourceA);
            services.AddNpgsqlInboxServices(sourceB);
            var messageId = Guid.NewGuid();
            await using (var provider = services.BuildServiceProvider())
            await using (var scope = provider.CreateAsyncScope())
            {
                var repository = scope.ServiceProvider.GetRequiredService<IInboxRepository>();
                await using var session = await repository.BeginProcessingAsync(messageId, 3);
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
        Assert.False(await observer.InboxMessages.AnyAsync(x => x.MessageId == failedMessage.OutboxMessageId));
        Assert.True(await observer.InboxMessages.AnyAsync(x => x.MessageId == successMessage.OutboxMessageId));
    }

    private FirstMicroserviceDbContext CreateRetryingContext() => new(new DbContextOptionsBuilder<FirstMicroserviceDbContext>()
        .UseNpgsql(TestDbContextFactory.ConnectionString, npgsql => npgsql.EnableRetryOnFailure()).Options);

    private sealed class TenantDbContext(DbContextOptions<TenantDbContext> options) : FirstMicroserviceDbContext(options)
    {
        public string? Tenant { get; set; }
    }

    private sealed class FailNextCommit : Microsoft.EntityFrameworkCore.Diagnostics.DbTransactionInterceptor
    {
        public bool Armed { get; set; }

        public override ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult> TransactionCommittingAsync(
            System.Data.Common.DbTransaction transaction, Microsoft.EntityFrameworkCore.Diagnostics.TransactionEventData eventData,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult result, CancellationToken cancellationToken = default)
        {
            if (!Armed)
                return ValueTask.FromResult(result);
            Armed = false;
            throw new InvalidOperationException("commit failed");
        }
    }

    internal sealed class SavepointCounter : Microsoft.EntityFrameworkCore.Diagnostics.DbTransactionInterceptor
    {
        public int Count;

        public override ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult> CreatingSavepointAsync(
            System.Data.Common.DbTransaction transaction, Microsoft.EntityFrameworkCore.Diagnostics.TransactionEventData eventData,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult result, CancellationToken cancellationToken = default)
        {
            Count++;
            return ValueTask.FromResult(result);
        }
    }

    [Fact]
    public async Task Commit_SavesTrackedChangesWithoutSavepoint()
    {
        var message = CreateMessage();
        var name = $"no-savepoint-{message.OutboxMessageId}";
        var savepoints = new SavepointCounter();
        var context = new FirstMicroserviceDbContext(new DbContextOptionsBuilder<FirstMicroserviceDbContext>()
            .UseNpgsql(TestDbContextFactory.ConnectionString).AddInterceptors(savepoints).Options);
        await using var repository = new EFCoreInboxRepository<FirstMicroserviceDbContext>(context);
        var consumer = new SessionConsumer(repository, session =>
        {
            Assert.IsType<FirstMicroserviceDbContext>(session.DbContext).Products.Add(new Product { Name = name });
            return Task.CompletedTask;
        });

        await consumer.Consume(CreateContext(message));

        Assert.Equal(0, savepoints.Count);
        Assert.True(context.Database.AutoSavepointsEnabled);
        await using var observer = TestDbContextFactory.CreateDbContext();
        Assert.Equal(1, await observer.Products.CountAsync(x => x.Name == name));
    }

    [Fact]
    public async Task Commit_WhenTrackedSaveFails_RollsBackTheMarkerAndBusinessWritesBeforeRedelivery()
    {
        var message = CreateMessage();
        var rolledBackName = $"rolled-back-{message.OutboxMessageId}";
        var replayedName = $"replayed-save-{message.OutboxMessageId}";
        await using var observer = TestDbContextFactory.CreateDbContext();
        var existing = new Product { Name = $"existing-{message.OutboxMessageId}" };
        observer.Products.Add(existing);
        await observer.SaveChangesAsync();

        await using var context = TestDbContextFactory.CreateDbContext();
        await using var repository = new EFCoreInboxRepository<FirstMicroserviceDbContext>(context, ownsContext: false);
        var failing = new SessionConsumer(repository, async session =>
        {
            await InsertProductAsync(session, rolledBackName, CancellationToken.None);
            context.Products.Add(new Product { Id = existing.Id, Name = rolledBackName });
        });

        var error = await Assert.ThrowsAsync<DbUpdateException>(() => failing.Consume(CreateContext(message)));
        Assert.Equal(PostgresErrorCodes.UniqueViolation, Assert.IsType<PostgresException>(error.InnerException).SqlState);
        Assert.True(context.Database.AutoSavepointsEnabled);
        Assert.Null(context.Database.CurrentTransaction);
        Assert.False(await observer.Products.AnyAsync(x => x.Name == rolledBackName));
        Assert.False(await observer.InboxMessages.AnyAsync(x => x.MessageId == message.OutboxMessageId));

        var replay = new SessionConsumer(repository, _ =>
        {
            context.Products.Add(new Product { Name = replayedName });
            return Task.CompletedTask;
        });
        await replay.Consume(CreateContext(message));

        Assert.Equal(1, await observer.Products.CountAsync(x => x.Name == replayedName));
        Assert.Equal(1, await observer.InboxMessages.CountAsync(x => x.MessageId == message.OutboxMessageId));
    }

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
        Assert.True(await observer.InboxMessages.AnyAsync(x => x.MessageId == message.OutboxMessageId));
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
        Assert.Equal(1, await observer.InboxMessages.CountAsync(x => x.MessageId == message.OutboxMessageId));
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
        Assert.False(await observer.InboxMessages.AnyAsync(x => x.MessageId == message.OutboxMessageId));
    }

    [Fact]
    public async Task ProcessAsync_EmptyMessageId_ThrowsBeforeAnyDatabaseWork()
    {
        await using var repository = await CreateRepositoryAsync(directNpgsql: true);
        var handled = new HandledFlag();

        var exception = Assert.Throws<ArgumentException>(() => InboxProcessor.ProcessAsync(repository.Repository, Guid.Empty, 21,
            static (flag, _, _) => { flag.Value = true; return ValueTask.CompletedTask; }, handled, NullLogger.Instance));

        Assert.Equal("messageId", exception.ParamName);
        Assert.False(handled.Value);
        await using var verification = TestDbContextFactory.CreateDbContext();
        Assert.False(await verification.InboxMessages.AnyAsync(x => x.MessageId == Guid.Empty));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProcessAsync_WithTheIdOfAnInboxConsumerType_SharesThatConsumersMarkers(bool directNpgsql)
    {
        var message = CreateMessage();
        await using var repository = await CreateRepositoryAsync(directNpgsql);
        var calls = new CallCount();
        await InboxProcessor.ProcessAsync(repository.Repository, message.OutboxMessageId, InboxConsumerId.Of(typeof(TestConsumer)),
            static (count, _, _) => { count.Value++; return ValueTask.CompletedTask; }, calls, NullLogger.Instance);

        var consumerRan = false;
        await new TestConsumer(repository.Repository, _ => { consumerRan = true; return Task.CompletedTask; }).Consume(CreateContext(message));

        Assert.Equal(1, calls.Value);
        Assert.False(consumerRan);
        await using var observer = TestDbContextFactory.CreateDbContext();
        Assert.Equal([InboxConsumerId.Of(typeof(TestConsumer))],
            await observer.InboxMessages.Where(x => x.MessageId == message.OutboxMessageId).Select(x => x.ConsumerId).ToArrayAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProcessAsync_HandlerFailsAfterAnEnlistedWrite_RollsBackBoth_AndTheRedeliveryRuns(bool directNpgsql)
    {
        var id = OutboxMessageIds.New();
        var name = $"processor-{id}";
        await using var repository = await CreateRepositoryAsync(directNpgsql);

        await Assert.ThrowsAsync<InvalidOperationException>(() => InboxProcessor.ProcessAsync(repository.Repository, id, 22,
            static async (name, session, ct) =>
            {
                await InsertProductAsync(session, name, ct);
                throw new InvalidOperationException("handler failed");
            }, name, NullLogger.Instance).AsTask());

        await using (var observer = TestDbContextFactory.CreateDbContext())
        {
            Assert.False(await observer.Products.AnyAsync(x => x.Name == name));
            Assert.False(await observer.InboxMessages.AnyAsync(x => x.MessageId == id));
        }

        await InboxProcessor.ProcessAsync(repository.Repository, id, 22, static (name, session, ct) => InsertProductAsync(session, name, ct),
            name, NullLogger.Instance);
        await using var verification = TestDbContextFactory.CreateDbContext();
        Assert.Equal(1, await verification.Products.CountAsync(x => x.Name == name));
    }

    [Fact]
    public async Task ProcessAsync_RetryingStrategy_TransientFailure_RunsTheHandlerAgain_AndCommitsOnce()
    {
        var id = OutboxMessageIds.New();
        var name = $"processor-replayed-{id}";
        var calls = new CallCount();
        await using var repository = new EFCoreInboxRepository<FirstMicroserviceDbContext>(CreateRetryingContext());

        await InboxProcessor.ProcessAsync(repository, id, 23, static (state, session, _) =>
        {
            Assert.IsType<FirstMicroserviceDbContext>(session.DbContext).Products.Add(new Product { Name = state.Name });
            return ++state.Calls.Value == 1 ? throw new NpgsqlException("transient", new TimeoutException()) : ValueTask.CompletedTask;
        }, (Name: name, Calls: calls), NullLogger.Instance);

        Assert.Equal(2, calls.Value);
        await using var observer = TestDbContextFactory.CreateDbContext();
        Assert.Equal(1, await observer.Products.CountAsync(x => x.Name == name));
        Assert.Equal(1, await observer.InboxMessages.CountAsync(x => x.MessageId == id));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProcessAsync_Duplicate_SkipsTheHandler_LogsAtDebugInsideTheMessageScope(bool directNpgsql)
    {
        var id = OutboxMessageIds.New();
        await using var repository = await CreateRepositoryAsync(directNpgsql);
        await InboxProcessor.ProcessAsync(repository.Repository, id, 24, static (_, _, _) => ValueTask.CompletedTask, 0, NullLogger.Instance);
        var logger = new ScopeRecordingLogger();
        var calls = new CallCount();

        await InboxProcessor.ProcessAsync(repository.Repository, id, 24,
            static (count, _, _) => { count.Value++; return ValueTask.CompletedTask; }, calls, logger);

        Assert.Equal(0, calls.Value);
        var entry = Assert.Single(logger.Entries);
        Assert.Equal(LogLevel.Debug, entry.Level);
        Assert.Contains(id.ToString(), entry.Message, StringComparison.Ordinal);
        Assert.Equal([$"OutboxMessageId: {id}"], entry.Scopes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProcessAsync_RecordsTheHandlerDuration_OnSuccessAndOnThrow_ButNotForADuplicate(bool directNpgsql)
    {
        await using var repository = await CreateRepositoryAsync(directNpgsql);
        using var durations = new HandlerDurationListener();
        var id = OutboxMessageIds.New();

        await durations.RecordAsync(() => InboxProcessor.ProcessAsync(repository.Repository, id, 25,
            static (_, _, ct) => new ValueTask(Task.Delay(50, ct)), 0, NullLogger.Instance));
        // Task.Delay can end a timer tick early; the handler and the commit together take longer than 40 ms.
        Assert.InRange(Assert.Single(durations.Values), 40, 60_000);

        await durations.RecordAsync(() => Assert.ThrowsAsync<InvalidOperationException>(() => InboxProcessor.ProcessAsync(
            repository.Repository, OutboxMessageIds.New(), 25, static async (_, _, ct) =>
            {
                await Task.Delay(50, ct);
                throw new InvalidOperationException("handler failed");
            }, 0, NullLogger.Instance).AsTask()));
        Assert.Equal(2, durations.Values.Count);
        Assert.InRange(durations.Values[1], 40, 60_000);

        // A duplicate claims no marker, runs no handler and records nothing.
        await durations.RecordAsync(() => InboxProcessor.ProcessAsync(repository.Repository, id, 25,
            static (_, _, _) => ValueTask.CompletedTask, 0, NullLogger.Instance));
        Assert.Equal(2, durations.Values.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProcessAsync_CanceledDuringTheHandler_Throws_RollsBackItsWrite_AndTheRedeliveryRuns(bool directNpgsql)
    {
        var id = OutboxMessageIds.New();
        var name = $"processor-canceled-{id}";
        await using var repository = await CreateRepositoryAsync(directNpgsql);
        using var durations = new HandlerDurationListener();
        using var cancellation = new CancellationTokenSource();

        await durations.RecordAsync(() => Assert.ThrowsAnyAsync<OperationCanceledException>(() => InboxProcessor.ProcessAsync(
            repository.Repository, id, 26, static async (state, session, ct) =>
            {
                await InsertProductAsync(session, state.Name, ct);
                // Canceled while the handler holds the uncommitted marker and its own write.
                await state.Cancellation.CancelAsync();
                await Task.Delay(Timeout.Infinite, ct);
            }, (Name: name, Cancellation: cancellation), NullLogger.Instance, cancellation.Token).AsTask()));
        // The attempt that claimed the marker records its duration also when it is canceled.
        Assert.Single(durations.Values);

        await using (var observer = TestDbContextFactory.CreateDbContext())
        {
            Assert.False(await observer.Products.AnyAsync(x => x.Name == name));
            Assert.False(await observer.InboxMessages.AnyAsync(x => x.MessageId == id));
        }

        var calls = new CallCount();
        await InboxProcessor.ProcessAsync(repository.Repository, id, 26, static async (state, session, ct) =>
        {
            state.Calls.Value++;
            await InsertProductAsync(session, state.Name, ct);
        }, (Name: name, Calls: calls), NullLogger.Instance);

        Assert.Equal(1, calls.Value);
        await using var verification = TestDbContextFactory.CreateDbContext();
        Assert.Equal(1, await verification.Products.CountAsync(x => x.Name == name));
        Assert.Equal(1, await verification.InboxMessages.CountAsync(x => x.MessageId == id));
    }

    // A shutdown that cancels the delivery just after the handler returned must not roll back finished work, or the
    // redelivery would run the handler a second time.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProcessAsync_CanceledRightAfterTheHandlerSucceeded_Commits_AndTheRedeliveryIsADuplicate(bool directNpgsql)
    {
        var id = OutboxMessageIds.New();
        var name = $"processor-canceled-after-{id}";
        await using var repository = await CreateRepositoryAsync(directNpgsql);
        using var cancellation = new CancellationTokenSource();

        await InboxProcessor.ProcessAsync(repository.Repository, id, 27, static async (state, session, ct) =>
        {
            await InsertProductAsync(session, state.Name, ct);
            await state.Cancellation.CancelAsync();
        }, (Name: name, Cancellation: cancellation), NullLogger.Instance, cancellation.Token);

        var calls = new CallCount();
        await InboxProcessor.ProcessAsync(repository.Repository, id, 27,
            static (count, _, _) => { count.Value++; return ValueTask.CompletedTask; }, calls, NullLogger.Instance);

        Assert.Equal(0, calls.Value);
        await using var verification = TestDbContextFactory.CreateDbContext();
        Assert.Equal(1, await verification.Products.CountAsync(x => x.Name == name));
        Assert.Equal(1, await verification.InboxMessages.CountAsync(x => x.MessageId == id));
    }

    /// <summary>
    /// Collects <c>inbox.handler_duration</c> measurements recorded inside <see cref="RecordAsync"/> only: the histogram is
    /// recorded on the attempt's own async flow, so an AsyncLocal set here keeps out what other tests or hosts record.
    /// </summary>
    private sealed class HandlerDurationListener : IDisposable
    {
        private static readonly AsyncLocal<HandlerDurationListener?> Recording = new();
        private readonly System.Diagnostics.Metrics.MeterListener _listener = new();
        private readonly List<double> _values = [];

        public HandlerDurationListener()
        {
            _listener.InstrumentPublished = static (instrument, listener) =>
            {
                if (instrument.Meter.Name == OutboxInstrumentation.MeterName && instrument.Name == "inbox.handler_duration")
                    listener.EnableMeasurementEvents(instrument);
            };
            _listener.SetMeasurementEventCallback<double>(static (_, value, _, _) =>
            {
                if (Recording.Value is { } owner)
                    lock (owner._values) owner._values.Add(value);
            });
            _listener.Start();
        }

        public IReadOnlyList<double> Values
        {
            get { lock (_values) return _values.ToArray(); }
        }

        public async Task RecordAsync(Func<ValueTask> action)
        {
            Recording.Value = this;
            try { await action(); }
            finally { Recording.Value = null; }
        }

        public async Task RecordAsync(Func<Task> action)
        {
            Recording.Value = this;
            try { await action(); }
            finally { Recording.Value = null; }
        }

        public void Dispose() => _listener.Dispose();
    }

    private static async ValueTask InsertProductAsync(IInboxProcessingSession session, string name, CancellationToken ct)
    {
        await using var command = session.Transaction.Connection!.CreateCommand();
        command.Transaction = session.Transaction;
        command.CommandText = "INSERT INTO data.products (name) VALUES (@name)";
        var parameter = command.CreateParameter();
        parameter.ParameterName = "name";
        parameter.Value = name;
        command.Parameters.Add(parameter);
        await command.ExecuteNonQueryAsync(ct);
    }

    private sealed class HandledFlag { public bool Value; }
    private sealed class CallCount { public int Value; }

    private sealed class ScopeRecordingLogger : Microsoft.Extensions.Logging.ILogger
    {
        private readonly Stack<string> _scopes = new();
        public List<(LogLevel Level, string Message, string[] Scopes)> Entries { get; } = [];
        public IDisposable BeginScope<TScope>(TScope state) where TScope : notnull
        {
            _scopes.Push(state.ToString()!);
            return new Pop(_scopes);
        }
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Entries.Add((logLevel, formatter(state, exception), _scopes.Reverse().ToArray()));
        private sealed class Pop(Stack<string> scopes) : IDisposable { public void Dispose() => scopes.Pop(); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProcessBatchAsync_HandsOverOnlyNewIds_CommitsTheGroupOnce_AndSkipsAGroupOfDuplicates(bool directNpgsql)
    {
        var known = OutboxMessageIds.New();
        var first = OutboxMessageIds.New();
        var second = OutboxMessageIds.New();
        var name = $"batch-{first}";
        await using var repository = await CreateRepositoryAsync(directNpgsql);
        await InboxProcessor.ProcessAsync(repository.Repository, known, 23, static (_, _, _) => ValueTask.CompletedTask, 0,
            NullLogger.Instance);

        // Out of id order, with a committed duplicate and an id repeated in the group.
        var seen = new List<Guid[]>();
        await InboxProcessor.ProcessBatchAsync(repository.Repository, [second, known, first, second], 23,
            static async (state, session, ct) =>
            {
                state.Seen.Add([.. session.NewMessageIds.Order()]);
                await InsertProductAsync(session, state.Name, ct);
            }, (Seen: seen, Name: name));
        await InboxProcessor.ProcessBatchAsync(repository.Repository, [first, second, known], 23,
            static (state, _, _) => { state.Add([]); return ValueTask.CompletedTask; }, seen);
        await InboxProcessor.ProcessBatchAsync(repository.Repository, [], 23,
            static (state, _, _) => { state.Add([]); return ValueTask.CompletedTask; }, seen);

        Assert.Equal([new[] { first, second }.Order().ToArray()], seen);
        await using var observer = TestDbContextFactory.CreateDbContext();
        Assert.Equal(1, await observer.Products.CountAsync(x => x.Name == name));
        Assert.Equal(3, await observer.InboxMessages.CountAsync(x => x.ConsumerId == 23
            && (x.MessageId == known || x.MessageId == first || x.MessageId == second)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProcessBatchAsync_HandlerFails_RollsBackEveryMarkerAndWrite_AndTheRedeliveryRuns(bool directNpgsql)
    {
        Guid[] ids = [OutboxMessageIds.New(), OutboxMessageIds.New()];
        var name = $"batch-{ids[0]}";
        await using var repository = await CreateRepositoryAsync(directNpgsql);

        await Assert.ThrowsAsync<InvalidOperationException>(() => InboxProcessor.ProcessBatchAsync(repository.Repository, ids, 24,
            static async (name, session, ct) =>
            {
                await InsertProductAsync(session, name, ct);
                throw new InvalidOperationException("handler failed");
            }, name).AsTask());

        await using (var observer = TestDbContextFactory.CreateDbContext())
        {
            Assert.False(await observer.Products.AnyAsync(x => x.Name == name));
            Assert.False(await observer.InboxMessages.AnyAsync(x => ids.Contains(x.MessageId)));
        }

        var claimed = 0;
        await InboxProcessor.ProcessBatchAsync(repository.Repository, ids, 24,
            (name, session, ct) => { claimed = session.NewMessageIds.Count; return InsertProductAsync(session, name, ct); }, name);
        Assert.Equal(2, claimed);
        await Assert.ThrowsAsync<ArgumentException>(() => InboxProcessor.ProcessBatchAsync(repository.Repository,
            [ids[0], Guid.Empty], 24, static (_, _, _) => ValueTask.CompletedTask, 0).AsTask());
        await using var verification = TestDbContextFactory.CreateDbContext();
        Assert.Equal(1, await verification.Products.CountAsync(x => x.Name == name));
    }

    [Fact]
    public async Task BatchConsumer_HandsNewMessagesOverOnceInDeliveryOrder_AndLeavesDuplicatesOut()
    {
        var known = CreateMessage();
        var first = CreateMessage();
        var second = CreateMessage();
        await using var repository = await CreateRepositoryAsync(directNpgsql: true);
        var handled = new List<ProductAddedEvent[]>();
        var consumer = new TestBatchConsumer(repository.Repository, messages =>
        {
            handled.Add([.. messages]);
            return Task.CompletedTask;
        });

        var third = CreateMessage();
        var fourth = CreateMessage();
        var fifth = CreateMessage();
        var sixth = CreateMessage();
        await consumer.Consume(CreateBatchContext(known));
        await consumer.Consume(CreateBatchContext(second, known, first, second with { OutboxMessageId = second.OutboxMessageId, Name = "later delivery" }));
        await consumer.Consume(CreateBatchContext(first, second));
        // Only repeats, no duplicate of an earlier group; then a group in which every message is new.
        await consumer.Consume(CreateBatchContext(third, fourth, third));
        await consumer.Consume(CreateBatchContext(sixth, fifth));

        Assert.Equal([[known], [second, first], [third, fourth], [sixth, fifth]], handled);
    }

    [Fact]
    public async Task BatchConsumer_RetryingStrategy_ReplaysMixedGroupWithOriginalDeliveryOrder()
    {
        var first = CreateMessage();
        var second = CreateMessage();
        var handled = new List<IReadOnlyList<ProductAddedEvent>>();
        await using var repository = new EFCoreInboxRepository<FirstMicroserviceDbContext>(CreateRetryingContext());
        var consumer = new TestBatchConsumer(repository, messages =>
        {
            handled.Add(messages);
            return handled.Count == 1
                ? throw new NpgsqlException("transient", new TimeoutException())
                : Task.CompletedTask;
        });

        await consumer.Consume(CreateBatchContext(second, first, second with { OutboxMessageId = second.OutboxMessageId, Name = "later delivery" }));

        Assert.Collection(handled, messages => Assert.Equal([second, first], messages),
            messages => Assert.Equal([second, first], messages));
        Assert.NotSame(handled[0], handled[1]);
    }

    /// <summary>Measures the adapter's warm allocations for an all-new group and a group with one repeated id.</summary>
#if DEBUG
    [Theory(Skip = "Allocation bound is measured on Release builds only.")]
#else
    [Theory]
#endif
    [InlineData(false)]
    [InlineData(true)]
    public void BatchConsumer_GroupFiltering_AllocatesWithinBudget(bool withRepeat)
    {
        var messages = Enumerable.Range(0, 16).Select(_ => CreateMessage()).ToArray();
        if (withRepeat)
            messages[^1] = messages[3] with { OutboxMessageId = messages[3].OutboxMessageId, Name = "later delivery" };
        var expected = withRepeat ? messages[..^1] : messages;
        IReadOnlyList<ProductAddedEvent>? handled = null;
        var consumer = new TestBatchConsumer(new ClaimDistinctIdsRepository(), group =>
        {
            handled = group;
            return Task.CompletedTask;
        });
        var context = CreateBatchContext(messages);
        for (var i = 0; i < 50; i++) consumer.Consume(context).GetAwaiter().GetResult();

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 200; i++) consumer.Consume(context).GetAwaiter().GetResult();
        var perGroup = (GC.GetAllocatedBytesForCurrentThread() - before) / 200.0;

        output.WriteLine($"Batch consumer: {perGroup:F1} bytes per group of 16 (repeated id: {withRepeat})");
        Assert.Equal(expected, handled);
        var bound = withRepeat ? RepeatGroupBound : AllNewGroupBound;
        Assert.True(perGroup < bound, $"A group of 16 allocated {perGroup:F1} bytes in the consumer (repeated id: {withRepeat}).");
    }

    // Measured on .NET 10 for a group of 16 with one repeated id: 7,504 B per group with the filter built by LINQ and 7,368 B
    // with the pre-sized list.
    private const double RepeatGroupBound = 7_504;

    // Measured on .NET 10: 7,512 B per group of 16 before the change and 6,624 B after (the proxies' contexts included). The
    // rule set before the change was a saving of at least 500 B per group, with the group claim's pooled builder (a
    // PostgreSQL path, measured outside this test: 224 B per group).
    private const double AllNewGroupBound = 7_512 - 500;

    private sealed class ClaimDistinctIdsRepository : IInboxRepository, IInboxBatchProcessingSession
    {
        private readonly HashSet<Guid> _new = [];
        public IReadOnlySet<Guid> NewMessageIds => _new;
        public System.Data.Common.DbTransaction Transaction => throw new NotSupportedException();
        public ValueTask CommitAsync(CancellationToken ct = default) => default;
        public ValueTask DisposeAsync() => default;

        public ValueTask<IInboxBatchProcessingSession?> BeginBatchProcessingAsync(Guid[] messageIds, int consumerId, CancellationToken ct = default)
        {
            _new.Clear();
            _new.UnionWith(messageIds);
            return new(this);
        }

        public ValueTask<IInboxProcessingSession?> BeginProcessingAsync(Guid messageId, int consumerId, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public ValueTask ExecuteProcessingAsync<TState>(Func<TState, CancellationToken, ValueTask> attempt, TState state,
            CancellationToken ct = default) => attempt(state, ct);
    }

    private static ConsumeContext<Batch<ProductAddedEvent>> CreateBatchContext(params ProductAddedEvent[] messages)
    {
        var batch = DispatchProxy.Create<Batch<ProductAddedEvent>, BatchProxy>();
        ((BatchProxy)(object)batch).Messages = messages;
        var context = DispatchProxy.Create<ConsumeContext<Batch<ProductAddedEvent>>, BatchContextProxy>();
        ((BatchContextProxy)(object)context).Batch = batch;
        return context;
    }

    public class BatchProxy : DispatchProxy
    {
        public ProductAddedEvent[] Messages { get; set; } = [];
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => targetMethod?.Name switch
        {
            "get_Length" => Messages.Length,
            "get_Item" => CreateContext(Messages[(int)args![0]!]),
            _ => throw new NotSupportedException(targetMethod?.Name)
        };
    }

    public class BatchContextProxy : DispatchProxy
    {
        public Batch<ProductAddedEvent> Batch { get; set; } = null!;
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => targetMethod?.Name switch
        {
            "get_Message" => Batch,
            "get_CancellationToken" => CancellationToken.None,
            // What a published message takes over: this delivery has none of it.
            "get_ConversationId" or "get_CorrelationId" or "get_RequestId" or "get_Headers" => null,
            _ => throw new NotSupportedException(targetMethod?.Name)
        };
    }

    private sealed class TestBatchConsumer(IInboxRepository repository, Func<IReadOnlyList<ProductAddedEvent>, Task> handler)
        : InboxBatchConsumer<ProductAddedEvent>(repository)
    {
        protected override Task ConsumeMessages(IReadOnlyList<ProductAddedEvent> messages, IInboxBatchProcessingSession session,
            CancellationToken ct) => handler(messages);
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
        Id = 1, Name = "inbox-transaction", CreationDate = DateTime.UtcNow, OutboxMessageId = OutboxMessageIds.New()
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
            // What a published message takes over: this delivery has none of it.
            "get_ConversationId" or "get_CorrelationId" or "get_RequestId" or "get_Headers" => null,
            _ => throw new NotSupportedException(targetMethod?.Name)
        };
    }

    private sealed class TestConsumer(IInboxRepository repository, Func<ProductAddedEvent, Task> handler)
        : InboxConsumer<ProductAddedEvent>(repository, NullLogger<InboxConsumer<ProductAddedEvent>>.Instance)
    {
        protected override Task ConsumeMessage(ProductAddedEvent message, IInboxProcessingSession session, CancellationToken ct) => handler(message);
    }

    private sealed class SessionConsumer(IInboxRepository repository, Func<IInboxProcessingSession, Task> handler)
        : InboxConsumer<ProductAddedEvent>(repository, NullLogger<InboxConsumer<ProductAddedEvent>>.Instance)
    {
        protected override Task ConsumeMessage(ProductAddedEvent message, IInboxProcessingSession session, CancellationToken ct) => handler(session);
    }
}
