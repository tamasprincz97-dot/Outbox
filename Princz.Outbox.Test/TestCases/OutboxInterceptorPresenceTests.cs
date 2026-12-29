using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Princz.Outbox.Persistence.EFCore;
using Princz.Outbox.Test.ExampleServices.FirstMicroservice.Entities;
using Princz.Outbox.Test.ExampleServices.IntegrationEvents;
using Princz.Outbox.Test.TestUtils;
using Princz.Outbox.Test.TestUtils.PostgreSql;
using Xunit;

namespace Princz.Outbox.Test.TestCases;

/// <summary>A context-bound add on a context without the outbox interceptor throws instead of losing the event at save.</summary>
public sealed class OutboxInterceptorPresenceTests(TestDbInDockerFixture fixture) : TestDbTestBase(fixture)
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(30);

    private static OutboxSaveChangesInterceptor NewInterceptor() => new(TestDataFactory.JsonOutboxSerializer, TimeProvider.System);

    private static ProductAddedEvent Message(string name) => new()
    {
        Id = 1,
        Name = name,
        CreationDate = DateTime.UtcNow,
        OutboxMessageId = OutboxMessageIds.New(),
    };

    private async Task ResetAsync()
    {
        await using var context = TestDbContextFactory.CreateDbContext();
        await context.Database.ExecuteSqlRawAsync(TestLayout.Tables.Truncate + ", data.products CASCADE");
    }

    private async Task<(int Products, int Events)> CountAsync()
    {
        await using var context = TestDbContextFactory.CreateDbContext();
        return (await context.Products.CountAsync(), await context.OutboxMessages.CountAsync());
    }

    /// <summary>A service provider with AddOutboxWriter, in which <paramref name="register"/> adds the context with UseOutbox.</summary>
    private ServiceProvider Services(Action<IServiceCollection, Action<IServiceProvider, DbContextOptionsBuilder>> register)
    {
        var services = new ServiceCollection();
        services.AddTestSchema().AddOutboxWriter(o => o.Serializer = TestDataFactory.JsonOutboxSerializer);
        var connectionString = TestDbContextFactory.ConnectionString;
        register(services, (sp, b) => b.UseNpgsql(connectionString).UseOutbox(sp));
        return services.BuildServiceProvider();
    }

    /// <summary>Runs <paramref name="use"/> on a context configured the way <paramref name="how"/> names.</summary>
    private async Task WithContextAsync(string how, Func<FirstMicroserviceDbContext, Task> use)
    {
        switch (how)
        {
            case "AddDbContext":
            {
                await using var sp = Services((s, o) => s.AddDbContext<FirstMicroserviceDbContext>(o));
                await using var scope = sp.CreateAsyncScope();
                await use(scope.ServiceProvider.GetRequiredService<FirstMicroserviceDbContext>());
                break;
            }
            case "AddDbContextPool":
            {
                await using var sp = Services((s, o) => s.AddDbContextPool<FirstMicroserviceDbContext>(o));
                await using var scope = sp.CreateAsyncScope();
                await use(scope.ServiceProvider.GetRequiredService<FirstMicroserviceDbContext>());
                break;
            }
            case "AddDbContextFactory":
            {
                await using var sp = Services((s, o) => s.AddDbContextFactory<FirstMicroserviceDbContext>(o));
                await using var context = await sp.GetRequiredService<IDbContextFactory<FirstMicroserviceDbContext>>().CreateDbContextAsync();
                await use(context);
                break;
            }
            case "AddPooledDbContextFactory":
            {
                await using var sp = Services((s, o) => s.AddPooledDbContextFactory<FirstMicroserviceDbContext>(o));
                await using var context = await sp.GetRequiredService<IDbContextFactory<FirstMicroserviceDbContext>>().CreateDbContextAsync();
                await use(context);
                break;
            }
            case "AddInterceptors":
            {
                await using var context = TestDbContextFactory.CreateDbContext(b => b.AddInterceptors(NewInterceptor()));
                await use(context);
                break;
            }
            case "OnConfiguring":
            {
                await using var context = new ConfiguringContext(new DbContextOptionsBuilder<ConfiguringContext>()
                    .UseNpgsql(TestDbContextFactory.ConnectionString).Options);
                await use(context);
                break;
            }
            case "InternalServiceProvider":
            {
                // EF's own provider resolves every IInterceptor registered in it; the options name none.
                await using var internalServices = new ServiceCollection()
                    .AddEntityFrameworkNpgsql()
                    .AddSingleton<IInterceptor>(NewInterceptor())
                    .BuildServiceProvider();
                await using var context = TestDbContextFactory.CreateDbContext(b => b.UseInternalServiceProvider(internalServices));
                await use(context);
                break;
            }
            default:
                throw new ArgumentOutOfRangeException(nameof(how), how, null);
        }
    }

    private sealed class ConfiguringContext(DbContextOptions<ConfiguringContext> options) : FirstMicroserviceDbContext(options)
    {
        protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
        {
            base.OnConfiguring(optionsBuilder);
            optionsBuilder.AddInterceptors(NewInterceptor());
        }
    }

    /// <summary>Another save interceptor, so the check must look for the outbox one, not for any.</summary>
    private sealed class OtherInterceptor : SaveChangesInterceptor;

    [Fact]
    public async Task ContextWithoutTheInterceptor_TheAddThrows_TheSaveStoresTheBusinessRowOnly_TheNextAddThrowsAgain()
    {
        await ResetAsync();
        await using (var context = TestDbContextFactory.CreateDbContext(b => b.AddInterceptors(new OtherInterceptor())))
        {
            context.Products.Add(new Product { Id = 1, Name = "saved" });

            var first = Assert.Throws<InvalidOperationException>(() => OutboxSaveChangesInterceptor.AddPendingMessage(context, Message("lost")));
            Assert.Contains(nameof(FirstMicroserviceDbContext), first.Message);
            Assert.Contains("never be written", first.Message);
            Assert.Contains("UseOutbox", first.Message);

            await context.SaveChangesAsync();
            Assert.Throws<InvalidOperationException>(() => OutboxSaveChangesInterceptor.AddPendingMessage(context, Message("again")));
        }

        Assert.Equal((1, 0), await CountAsync());
    }

    [Theory]
    [InlineData("AddDbContext")]
    [InlineData("AddDbContextPool")]
    [InlineData("AddDbContextFactory")]
    [InlineData("AddPooledDbContextFactory")]
    [InlineData("AddInterceptors")]
    [InlineData("OnConfiguring")]
    [InlineData("InternalServiceProvider")]
    public async Task ContextWithTheInterceptor_StoresTheEventWithTheBusinessRow(string how)
    {
        // EF refuses the services that UseOutboxSchema replaces there, so this way exists only with the default schema.
        if (how == "InternalServiceProvider" && TestSchema.Current != "outbox") return;
        await ResetAsync();
        await WithContextAsync(how, async context =>
        {
            context.Products.Add(new Product { Id = 1, Name = how });
            OutboxSaveChangesInterceptor.AddPendingMessage(context, Message(how));
            await context.SaveChangesAsync();
        });

        Assert.Equal((1, 1), await CountAsync());
    }

    [Fact]
    public async Task SecondLeaseOfAPooledContext_StoresItsEvent()
    {
        await ResetAsync();
        await using var sp = Services((s, o) => s.AddPooledDbContextFactory<FirstMicroserviceDbContext>(o, poolSize: 1));
        var factory = sp.GetRequiredService<IDbContextFactory<FirstMicroserviceDbContext>>();
        FirstMicroserviceDbContext firstLease;
        await using (var context = await factory.CreateDbContextAsync())
        {
            firstLease = context;
            OutboxSaveChangesInterceptor.AddPendingMessage(context, Message("abandoned"));
        }

        await using (var context = await factory.CreateDbContextAsync())
        {
            Assert.Same(firstLease, context);
            context.Products.Add(new Product { Id = 1, Name = "second lease" });
            OutboxSaveChangesInterceptor.AddPendingMessage(context, Message("second lease"));
            await context.SaveChangesAsync();
        }

        Assert.Equal((1, 1), await CountAsync());
    }

    private sealed class EnqueuingInterceptor : SaveChangesInterceptor
    {
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            OutboxSaveChangesInterceptor.AddPendingMessage(eventData.Context!, Message("from an interceptor"));
            return ValueTask.FromResult(result);
        }
    }

    [Fact]
    public async Task AddFromAnEarlierInterceptorsSavingChanges_IsStored()
    {
        await ResetAsync();
        await using var context = TestDbContextFactory.CreateDbContext(b => b.AddInterceptors(new EnqueuingInterceptor(), NewInterceptor()));
        context.Products.Add(new Product { Id = 1, Name = "business" });
        await context.SaveChangesAsync();

        Assert.Equal((1, 1), await CountAsync());
    }

    [Fact]
    public async Task ContextWhoseStateAnAmbientSaveCreated_StoresABoundEvent()
    {
        await ResetAsync();
        await using var context = TestDbContextFactory.CreateDbContext(b => b.AddInterceptors(NewInterceptor()));
        await Task.Run(async () =>
        {
            OutboxSaveChangesInterceptor.AddPendingMessage(Message("ambient"));
            await context.SaveChangesAsync();
        }).WaitAsync(Bound);
        await using (var truncate = TestDbContextFactory.CreateDbContext())
            await truncate.Database.ExecuteSqlRawAsync(TestLayout.Tables.Truncate);

        context.Products.Add(new Product { Id = 1, Name = "business" });
        OutboxSaveChangesInterceptor.AddPendingMessage(context, Message("bound"));
        await context.SaveChangesAsync();

        Assert.Equal((1, 1), await CountAsync());
    }

    // The check runs once per context, under the state's lock; adds racing on a fresh context must all land.
    [Fact]
    public async Task FirstAddsFromSeveralThreadsOnAFreshContext_AreAllStored()
    {
        const int threads = 8;
        await ResetAsync();
        await using var context = TestDbContextFactory.CreateDbContext(b => b.AddInterceptors(NewInterceptor()));
        using var start = new Barrier(threads);
        await Task.WhenAll(Enumerable.Range(0, threads).Select(i => Task.Run(() =>
        {
            Assert.True(start.SignalAndWait(Bound));
            OutboxSaveChangesInterceptor.AddPendingMessage(context, Message($"thread {i}"));
        }))).WaitAsync(Bound);

        context.Products.Add(new Product { Id = 1, Name = "business" });
        await context.SaveChangesAsync();

        Assert.Equal((1, threads), await CountAsync());
    }
}
