using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Princz.Outbox.Persistence.EFCore;
using Princz.Outbox.Test.TestContainers;
using Princz.Outbox.Test.TestUtils;
using Princz.Outbox.Test.TestUtils.PostgreSql;
using Xunit;

namespace Princz.Outbox.Test.TestCases;

/// <summary>AddOutboxWriter and UseOutbox: one registration gives every context the interceptor and the type ids.</summary>
public class OutboxWriterRegistrationTests(TestDbInDockerFixture fixture) : TestDbTestBase(fixture)
{
    private const int WriterEventTypeId = 2_000_000_100;
    private sealed record WriterEvent(Guid OutboxMessageId) : IOutboxEvent;

    [Fact]
    public async Task ContextWithUseOutbox_WritesTheOutboxRowWithItsSave()
    {
        var services = new ServiceCollection();
        services.AddTestSchema().AddOutboxWriter(o =>
        {
            o.Serializer = new SystemTextJsonOutboxSerializer(new JsonSerializerOptions(JsonSerializerDefaults.Web)); // the shared one knows only its source-generated types
            o.AddType<WriterEvent>(WriterEventTypeId);
        });
        await using var sp = services.BuildServiceProvider();

        await using (var truncate = TestDbContextFactory.CreateDbContext())
            await truncate.Database.ExecuteSqlRawAsync(TestLayout.Tables.Truncate);

        var product = TestDataFactory.CreateRandomTestEntity();
        var message = new WriterEvent(Guid.CreateVersion7());
        await using (var db = TestDbContextFactory.CreateDbContext(b => b.UseOutbox(sp)))
        {
            db.Products.Add(product);
            OutboxSaveChangesInterceptor.AddPendingMessage(db, message);
            await db.SaveChangesAsync();
        }

        await using var read = TestDbContextFactory.CreateDbContext();
        var row = await read.OutboxMessages.AsNoTracking().SingleAsync();
        Assert.Equal(message.OutboxMessageId, row.Id);
        Assert.Equal(WriterEventTypeId, row.TypeId);
    }
}
