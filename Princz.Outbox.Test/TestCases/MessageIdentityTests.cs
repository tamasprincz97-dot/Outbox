using MassTransit;
using MassTransit.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Princz.Outbox.Test.ExampleServices.FirstMicroservice.Entities;
using Princz.Outbox.Test.ExampleServices.IntegrationEvents;
using Princz.Outbox.Test.TestUtils;
using Princz.Outbox.Test.TestUtils.PostgreSql;
using Xunit;
using Princz.Outbox.Persistence.EFCore;
using Princz.Outbox.Persistence.Npgsql;
using Princz.Outbox.Transport.MassTransit;

namespace Princz.Outbox.Test.TestCases;

/// <summary>A message keeps one id end to end: the event's id is the row id, the transport id and the inbox key.</summary>
public sealed class MessageIdentityTests(TestDbInDockerFixture fixture) : TestDbTestBase(fixture)
{
    public static TheoryData<string> Writers => ["compatibility", "array", "copy", "efcore"];

    private static ProductAddedEvent Message(Guid id) =>
        new() { Id = 1, Name = "identity", CreationDate = DateTime.UtcNow, OutboxMessageId = id };

    private async Task<IOutboxUnitOfWork> CreateUnitOfWorkAsync(string writer, NpgsqlDataSource source) => writer switch
    {
        "array" => await new NpgsqlOutboxUnitOfWorkProvider(source, TestDataFactory.JsonOutboxSerializer, TimeProvider.System,
            writerMode: OutboxWriterMode.Array, layout: TestLayout.Current, schema: TestSchema.Current).CreateUnitOfWorkAsync(),
        "copy" => await new NpgsqlOutboxUnitOfWorkProvider(source, TestDataFactory.JsonOutboxSerializer, TimeProvider.System,
            writerMode: OutboxWriterMode.Copy, layout: TestLayout.Current, schema: TestSchema.Current).CreateUnitOfWorkAsync(),
        "efcore" => await new EFCoreOutboxUnitOfWorkProvider<FirstMicroserviceDbContext>(TestDbContextFactory,
            TestDataFactory.JsonOutboxSerializer, TimeProvider.System).CreateUnitOfWorkAsync(),
        _ => await new NpgsqlOutboxUnitOfWorkProvider(source, TestDataFactory.JsonOutboxSerializer, TimeProvider.System, layout: TestLayout.Current, schema: TestSchema.Current).CreateUnitOfWorkAsync(),
    };

    private async Task<bool> RowExistsAsync(Guid id)
    {
        await using var context = TestDbContextFactory.CreateDbContext();
        return await context.OutboxMessages.AnyAsync(m => m.Id == id);
    }

    // A copy is a second event: sharing the id would make the inbox drop it as a duplicate of the original.
    [Fact]
    public void CopiedEvent_GetsANewId_UnlessTheCopySetsOne()
    {
        var original = Message(OutboxMessageIds.New());

        var copy = original with { Name = "copy" };
        var kept = original with { OutboxMessageId = original.OutboxMessageId };

        Assert.NotEqual(original.OutboxMessageId, copy.OutboxMessageId);
        Assert.NotEqual(Guid.Empty, copy.OutboxMessageId);
        Assert.Equal("copy", copy.Name);
        Assert.Equal(original.CreationDate, copy.CreationDate);
        Assert.Equal(original, kept);
    }

    [Theory]
    [MemberData(nameof(Writers))]
    public async Task Writer_RejectsAnEventWithoutAnId(string writer)
    {
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        await using var unit = await CreateUnitOfWorkAsync(writer, source);

        Assert.Throws<ArgumentException>(() => unit.AddOutboxMessage(Message(Guid.Empty)));
    }

    [Theory]
    [MemberData(nameof(Writers))]
    public async Task Writer_RejectsAnEventPassedThroughABaseTypeOrInterface(string writer)
    {
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        await using var unit = await CreateUnitOfWorkAsync(writer, source);
        var message = Message(Guid.CreateVersion7());

        AssertTypeMismatch(() => unit.AddOutboxMessage<OutboxEvent>(message), typeof(OutboxEvent));
        AssertTypeMismatch(() => unit.AddOutboxMessage<IOutboxEvent>(message), typeof(IOutboxEvent));

        unit.AddOutboxMessage(message);
        await unit.CommitAsync();
        Assert.True(await RowExistsAsync(message.OutboxMessageId));
    }

    [Fact]
    public void Interceptor_RejectsAnEventPassedThroughABaseTypeOrInterface()
    {
        using var context = TestDbContextFactory.CreateDbContext();
        var message = Message(Guid.CreateVersion7());

        AssertTypeMismatch(() => OutboxSaveChangesInterceptor.AddPendingMessage<OutboxEvent>(message), typeof(OutboxEvent));
        AssertTypeMismatch(() => OutboxSaveChangesInterceptor.AddPendingMessage<IOutboxEvent>(context, message), typeof(IOutboxEvent));
        AssertTypeMismatch(() => OutboxSaveChangesInterceptor.AddPendingMessage(typeof(IOutboxEvent), message), typeof(IOutboxEvent));
        AssertTypeMismatch(() => OutboxSaveChangesInterceptor.AddPendingMessage(context, typeof(OutboxEvent), message), typeof(OutboxEvent));
    }

    private static void AssertTypeMismatch(Action enqueue, Type declaredType)
    {
        var exception = Assert.Throws<ArgumentException>("message", enqueue);
        Assert.Contains(declaredType.FullName!, exception.Message, StringComparison.Ordinal);
        Assert.Contains(typeof(ProductAddedEvent).FullName!, exception.Message, StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(Writers))]
    public async Task Writer_UsesTheEventIdAsTheRowId(string writer)
    {
        var id = Guid.CreateVersion7();
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        await using (var unit = await CreateUnitOfWorkAsync(writer, source))
        {
            unit.AddOutboxMessage(Message(id));
            await unit.CommitAsync();
        }

        Assert.True(await RowExistsAsync(id));
    }

    [Fact]
    public void Interceptor_RejectsAnEventWithoutAnId()
    {
        Assert.Throws<ArgumentException>(() => OutboxSaveChangesInterceptor.AddPendingMessage(Message(Guid.Empty)));
        using var context = TestDbContextFactory.CreateDbContext();
        Assert.Throws<ArgumentException>(() => OutboxSaveChangesInterceptor.AddPendingMessage(context, Message(Guid.Empty)));
    }

    [Fact]
    public async Task Interceptor_FailedSaveThenRetry_KeepsTheEventId()
    {
        var productId = Random.Shared.Next(1_000_000, int.MaxValue);
        await using (var seed = TestDbContextFactory.CreateDbContext())
        {
            seed.Products.Add(new Product { Id = productId, Name = "existing" });
            await seed.SaveChangesAsync();
        }
        var options = new DbContextOptionsBuilder<FirstMicroserviceDbContext>()
            .UseNpgsql(TestDbContextFactory.ConnectionString)
            .AddInterceptors(new OutboxSaveChangesInterceptor(TestDataFactory.JsonOutboxSerializer, TimeProvider.System))
            .Options;
        await using var context = new FirstMicroserviceDbContext(options);
        var duplicate = new Product { Id = productId, Name = "duplicate" };
        context.Products.Add(duplicate);
        var id = Guid.CreateVersion7();
        OutboxSaveChangesInterceptor.AddPendingMessage(context, Message(id));

        await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());
        context.Entry(duplicate).State = EntityState.Detached;
        // The retry writes a new entity, but with the id read when the message was added.
        await context.SaveChangesAsync();

        Assert.True(await RowExistsAsync(id));
    }

    [Fact]
    public async Task MassTransitPublisher_SendsTheRowIdAsTheMessageId()
    {
        var services = new ServiceCollection();
        services.AddMassTransitTestHarness(c => c.SetTestTimeouts(TimeSpan.FromSeconds(10)));
        await using var provider = services.BuildServiceProvider();
        var harness = provider.GetRequiredService<ITestHarness>();
        await harness.Start();
        try
        {
            var id = Guid.CreateVersion7();
            var content = TestDataFactory.JsonOutboxSerializer.Serialize(Message(id)).Content;
            var publisher = new MassTransitOutboxPublisher(harness.Bus, TestDataFactory.JsonOutboxSerializer);

            await publisher.PublishAsync(new OutboxStoredMessage(id, TestDataFactory.ProductAddedEventTypeId, content, 0,
                OutboxContentFormat.Json, OutboxContentEncoding.None));

            var published = harness.Published.Select<ProductAddedEvent>().Single();
            Assert.Equal(id, published.Context.MessageId);
        }
        finally { await harness.Stop(); }
    }
}
