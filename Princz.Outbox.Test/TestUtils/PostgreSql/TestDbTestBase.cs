using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Princz.Outbox.Persistence.EFCore;
using Princz.Outbox.Test.ExampleServices.FirstMicroservice.Entities;
using Princz.Outbox.Test.TestContainers;
using Xunit;

namespace Princz.Outbox.Test.TestUtils.PostgreSql;

public abstract class TestDbTestBase(TestDbInDockerFixture testDbInDockerFixture) : IClassFixture<TestDbInDockerFixture>
{
    private readonly TestDbInDockerFixture _testDbInDockerFixture = testDbInDockerFixture;

    protected TestDbContextFactory<FirstMicroserviceDbContext> TestDbContextFactory => _testDbInDockerFixture.TestDbInDocker.TestDbContextFactory;

    /// <summary>
    /// Replaces the table's rows with one raw row per content; returns their ids in dispatch order. The ids are
    /// <paramref name="idSpacing"/> apart in time, which each suite states because the suites differ in it.
    /// </summary>
    protected async Task<Guid[]> SeedAsync(TimeSpan idSpacing, params byte[][] contents)
    {
        await using var db = TestDbContextFactory.CreateDbContext();
        await db.Database.ExecuteSqlRawAsync(TestLayout.Tables.Truncate);
        var now = DateTimeOffset.UtcNow;
        var ids = new Guid[contents.Length];
        for (var i = 0; i < contents.Length; i++)
        {
            ids[i] = OutboxMessageIds.New(now + i * idSpacing);
            db.OutboxMessages.Add(new OutboxMessageEntity
            {
                Id = ids[i], TypeId = 1, ContentFormat = OutboxContentFormat.Raw, ContentEncoding = OutboxContentEncoding.None, Content = contents[i]
            });
        }
        await db.SaveChangesAsync();
        return ids;
    }

    /// <summary>
    /// A dispatcher of batches of 100 with sixteen publishes at once and one retry a minute later. Each suite states its
    /// publish deadline, because the suites differ in it, and changes the rest through <paramref name="configure"/>.
    /// </summary>
    protected static OutboxDispatcher Dispatcher(IOutboxStore store, IOutboxPublisher publisher, TimeSpan publishTimeout,
        Action<OutboxOptions>? configure = null)
    {
        var options = new OutboxOptions
        {
            BatchSize = 100, PublishParallelism = 16,
            PublishBatchTimeout = publishTimeout, RetryIntervals = [TimeSpan.FromMinutes(1)]
        };
        configure?.Invoke(options);
        return new OutboxDispatcher(store, publisher, Options.Create(options), NullLogger<OutboxDispatcher>.Instance);
    }
}
