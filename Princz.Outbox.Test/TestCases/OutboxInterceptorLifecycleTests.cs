using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Princz.Outbox.EFCore;
using Princz.Outbox.Outbox.Database;
using Princz.Outbox.Outbox.OutboxMessage.GenerateOutboxMessageId;
using Princz.Outbox.Test.ExampleServices.FirstMicroservice.Entities;
using Princz.Outbox.Test.ExampleServices.IntegrationEvents;
using Princz.Outbox.Test.TestUtils;
using Princz.Outbox.Test.TestUtils.PostgreSql;
using Xunit;

namespace Princz.Outbox.Test.TestCases;

public sealed class OutboxInterceptorLifecycleTests(TestDbInDockerFixture fixture) : TestDbTestBase(fixture)
{
    private DbContextOptions<FirstMicroserviceDbContext> CreateOptions(params IInterceptor[] additionalInterceptors)
    {
        var interceptor = new OutboxSaveChangesInterceptor(
            TestDataFactory.JsonOutboxSerializer, TimeProvider.System, new CysharpUlidMessageIdGenerator());
        return new DbContextOptionsBuilder<FirstMicroserviceDbContext>()
            .UseNpgsql(TestDbContextFactory.ConnectionString)
            .AddInterceptors(interceptor)
            .AddInterceptors(additionalInterceptors)
            .Options;
    }

    private FirstMicroserviceDbContext CreateContext(params IInterceptor[] additionalInterceptors) => new(CreateOptions(additionalInterceptors));

    private async Task ResetAsync()
    {
        using var context = TestDbContextFactory.CreateDbContext();
        await context.Database.ExecuteSqlRawAsync("TRUNCATE outbox.outbox_messages, data.products CASCADE");
    }

    private static ProductAddedEvent Message(string name) => new()
    {
        Id = 1,
        Name = name,
        CreationDate = new DateTime(2026, 10, 31, 0, 0, 0, DateTimeKind.Utc),
        OutboxMessageId = Guid.NewGuid(),
    };

    private async Task<string[]> ReadNamesAsync()
    {
        using var context = TestDbContextFactory.CreateDbContext();
        var contents = await context.OutboxMessages.Select(x => x.Content).ToListAsync();
        return contents.Select(content =>
            ((ProductAddedEvent)TestDataFactory.JsonOutboxSerializer.Deserialize(content, typeof(ProductAddedEvent))!).Name)
            .Order(StringComparer.Ordinal).ToArray();
    }

    [Fact]
    public async Task AmbientMessage_RepeatedAsyncSave_IsWrittenOnce()
    {
        await ResetAsync();
        using var context = CreateContext();
        OutboxSaveChangesInterceptor.AddPendingMessage(Message("first"));

        await context.SaveChangesAsync();
        await context.SaveChangesAsync();

        Assert.Equal(new[] { "first" }, await ReadNamesAsync());
    }

    [Fact]
    public async Task AmbientMessage_NewMessageBetweenAsyncSaves_DoesNotReplayPreviousMessage()
    {
        await ResetAsync();
        using var context = CreateContext();
        OutboxSaveChangesInterceptor.AddPendingMessage(Message("first"));
        await context.SaveChangesAsync();

        OutboxSaveChangesInterceptor.AddPendingMessage(Message("second"));
        await context.SaveChangesAsync();

        Assert.Equal(new[] { "first", "second" }, await ReadNamesAsync());
    }

    [Fact]
    public async Task AmbientMessage_AddedInInheritedChildFlow_DoesNotEnterParentBuffer()
    {
        await ResetAsync();
        using var context = CreateContext();
        OutboxSaveChangesInterceptor.AddPendingMessage(Message("parent"));

        await Task.Run(() => OutboxSaveChangesInterceptor.AddPendingMessage(Message("child")));
        await context.SaveChangesAsync();

        Assert.Equal(new[] { "parent" }, await ReadNamesAsync());
    }

    [Fact]
    public async Task AmbientMessage_FailedSaveThenRetryOnSameContext_IsWrittenOnce()
    {
        await ResetAsync();
        using (var seed = TestDbContextFactory.CreateDbContext())
        {
            seed.Products.Add(new Product { Id = 17, Name = "existing" });
            await seed.SaveChangesAsync();
        }

        using var context = CreateContext();
        var duplicate = new Product { Id = 17, Name = "duplicate" };
        context.Products.Add(duplicate);
        OutboxSaveChangesInterceptor.AddPendingMessage(Message("retry"));
        await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());
        context.Entry(duplicate).State = EntityState.Detached;

        await context.SaveChangesAsync();
        await context.SaveChangesAsync();

        Assert.Equal(new[] { "retry" }, await ReadNamesAsync());
    }

    [Fact]
    public async Task AmbientMessage_CanceledSaveThenRetry_IsWrittenOnce()
    {
        await ResetAsync();
        using var context = CreateContext();
        OutboxSaveChangesInterceptor.AddPendingMessage(Message("retry"));
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => context.SaveChangesAsync(cancellation.Token));

        await context.SaveChangesAsync();
        await context.SaveChangesAsync();

        Assert.Equal(new[] { "retry" }, await ReadNamesAsync());
    }

    [Fact]
    public async Task ContextBoundMessage_AnotherContextCannotConsumeIt()
    {
        await ResetAsync();
        using var owner = CreateContext();
        using var other = CreateContext();
        OutboxSaveChangesInterceptor.AddPendingMessage(owner, Message("owner"));

        await other.SaveChangesAsync();
        Assert.Empty(await ReadNamesAsync());
        await owner.SaveChangesAsync();
        await owner.SaveChangesAsync();

        Assert.Equal(new[] { "owner" }, await ReadNamesAsync());
    }

    [Fact]
    public async Task ContextBoundMessage_FailedSaveDoesNotMoveItToAnotherContext()
    {
        await ResetAsync();
        using (var seed = TestDbContextFactory.CreateDbContext())
        {
            seed.Products.Add(new Product { Id = 17, Name = "existing" });
            await seed.SaveChangesAsync();
        }

        using var owner = CreateContext();
        using var other = CreateContext();
        var duplicate = new Product { Id = 17, Name = "duplicate" };
        owner.Products.Add(duplicate);
        OutboxSaveChangesInterceptor.AddPendingMessage(owner, typeof(ProductAddedEvent), Message("owner"));
        await Assert.ThrowsAsync<DbUpdateException>(() => owner.SaveChangesAsync());

        await other.SaveChangesAsync();
        Assert.Empty(await ReadNamesAsync());
        owner.Entry(duplicate).State = EntityState.Detached;
        await owner.SaveChangesAsync();
        Assert.Equal(new[] { "owner" }, await ReadNamesAsync());
    }

    [Fact]
    public async Task ContextBoundMessage_DisposedPooledContext_DoesNotLeakIntoNextLease()
    {
        await ResetAsync();
        var factory = new PooledDbContextFactory<FirstMicroserviceDbContext>(CreateOptions(), poolSize: 1);
        var firstLease = factory.CreateDbContext();
        OutboxSaveChangesInterceptor.AddPendingMessage(firstLease, Message("abandoned"));
        await firstLease.DisposeAsync();

        await using var secondLease = factory.CreateDbContext();
        Assert.Same(firstLease, secondLease);
        await secondLease.SaveChangesAsync();

        Assert.Empty(await ReadNamesAsync());
    }

    [Fact]
    public async Task AmbientMessage_CanceledAfterMaterialization_DetachesSnapshotForRetry()
    {
        await ResetAsync();
        using var cancellation = new CancellationTokenSource();
        using var context = CreateContext(new CancelFirstCommand(cancellation));
        OutboxSaveChangesInterceptor.AddPendingMessage(Message("retry"));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => context.SaveChangesAsync(cancellation.Token));
        Assert.Empty(context.ChangeTracker.Entries<OutboxMessageEntity>());

        await context.SaveChangesAsync();
        await context.SaveChangesAsync();
        Assert.Equal(new[] { "retry" }, await ReadNamesAsync());
    }

    private sealed class CancelFirstCommand(CancellationTokenSource cancellation) : DbCommandInterceptor
    {
        private bool _cancel = true;

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            if (_cancel)
            {
                _cancel = false;
                cancellation.Cancel();
            }
            return ValueTask.FromResult(result);
        }
    }
}
