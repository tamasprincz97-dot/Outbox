using System.Collections.Concurrent;
using System.Data.Common;
using System.Text;
using System.Text.Json;
using JasperFx;
using JasperFx.CodeGeneration;
using JasperFx.CodeGeneration.Frames;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using Princz.Outbox.Inbox.Wolverine;
using Princz.Outbox.Persistence.EFCore;
using Princz.Outbox.Test.ExampleServices.FirstMicroservice.Entities;
using Princz.Outbox.Test.ExampleServices.IntegrationEvents;
using Princz.Outbox.Test.TestUtils;
using Princz.Outbox.Test.TestUtils.PostgreSql;
using RabbitMQ.Client;
using Wolverine;
using Wolverine.Attributes;
using Wolverine.Configuration;
using Wolverine.EntityFrameworkCore;
using Wolverine.Persistence;
using Wolverine.Postgresql;
using Wolverine.RabbitMQ;
using Wolverine.Runtime;
using Wolverine.Runtime.Batching;
using Wolverine.Runtime.Handlers;
using Wolverine.Transports;
using Wolverine.Transports.Sending;
using Xunit;

namespace Princz.Outbox.Test.TestCases;

public sealed record WolverineInboxOrder(string Name);

/// <summary>The inbox around Wolverine handlers (Princz.Outbox.Inbox.Wolverine), on a real broker, database and Wolverine host.</summary>
public sealed class WolverineInboxTests(TestDbInDockerFixture database, RabbitMqPublisherFixture rabbit)
    : IClassFixture<TestDbInDockerFixture>, IClassFixture<RabbitMqPublisherFixture>
{
    public sealed record OrderEvent : OutboxEvent
    {
        public string Name { get; init; } = "";
    }

    public sealed record Reply(string Name);

    /// <summary>What the handlers saw, and what a test makes them do.</summary>
    public sealed class Recorder
    {
        public readonly ConcurrentQueue<string> Handled = new();
        public readonly ConcurrentQueue<Guid> Staged = new();
        public readonly ConcurrentQueue<string> Replies = new();
        public Func<FirstMicroserviceDbContext, int, Task> Then = static (_, _) => Task.CompletedTask;

        public async Task HandleAsync(string name, FirstMicroserviceDbContext db)
        {
            Handled.Enqueue(name);
            var staged = new ProductAddedEvent { Name = name };
            db.Products.Add(new Product { Name = name });
            OutboxSaveChangesInterceptor.AddPendingMessage(db, staged);
            Staged.Enqueue(staged.OutboxMessageId);
            await Then(db, Handled.Count);
        }
    }

    public static class OrderHandler
    {
        public static Task Handle(WolverineInboxOrder message, FirstMicroserviceDbContext db, Recorder recorder) =>
            recorder.HandleAsync(message.Name, db);
    }

    public static class EventHandler
    {
        public static Task Handle(OrderEvent message, FirstMicroserviceDbContext db, Recorder recorder) => recorder.HandleAsync(message.Name, db);
    }

    public static class SecondEventHandler
    {
        public static Task Handle(OrderEvent message, FirstMicroserviceDbContext db, Recorder recorder) => recorder.HandleAsync(message.Name, db);
    }

    public static class NoContextHandler
    {
        public static void Handle(WolverineInboxOrder message, Recorder recorder) => recorder.Handled.Enqueue(message.Name);
    }

    public static class ReplyingHandler
    {
        public static async Task<Reply> Handle(WolverineInboxOrder message, FirstMicroserviceDbContext db, Recorder recorder)
        {
            await recorder.HandleAsync(message.Name, db);
            return new Reply(message.Name);
        }
    }

    public static class OutgoingHandler
    {
        public static OutgoingMessages Handle(WolverineInboxOrder message, FirstMicroserviceDbContext db) => [new Reply(message.Name + db.ContextId)];
    }

    public static class ReplyHandler
    {
        public static void Handle(Reply message, Recorder recorder) => recorder.Replies.Enqueue(message.Name);
    }

    public static class ReplyingBeforeHandler
    {
        public static OutgoingMessages Before(WolverineInboxOrder message) => [new Reply(message.Name)];

        public static Task Handle(WolverineInboxOrder message, FirstMicroserviceDbContext db, Recorder recorder) =>
            recorder.HandleAsync(message.Name, db);
    }

    public static class ReplyingOnExceptionHandler
    {
        public static Task Handle(WolverineInboxOrder message, FirstMicroserviceDbContext db, Recorder recorder) =>
            recorder.HandleAsync(message.Name, db);

        public static OutgoingMessages OnException(InvalidOperationException error, WolverineInboxOrder message) => [new Reply(message.Name)];
    }

    public interface IOrderStore
    {
        Task SaveAsync(string name);
    }

    public sealed class OrderStore(FirstMicroserviceDbContext db, Recorder recorder) : IOrderStore
    {
        public Task SaveAsync(string name) => recorder.HandleAsync(name, db);
    }

    /// <summary>Has its context only through a service.</summary>
    public static class StoreHandler
    {
        public static Task Handle(WolverineInboxOrder message, IOrderStore store) => store.SaveAsync(message.Name);
    }

    public static class NonTransactionalHandler
    {
        [NonTransactional]
        public static Task Handle(WolverineInboxOrder message, FirstMicroserviceDbContext db, Recorder recorder) =>
            recorder.HandleAsync(message.Name, db);
    }

    public static class BatchHandler
    {
        public static Task Handle(WolverineInboxOrder[] messages, FirstMicroserviceDbContext db, Recorder recorder) =>
            recorder.HandleAsync(messages[0].Name, db);
    }

    public sealed class OtherDbContext(DbContextOptions<OtherDbContext> options) : DbContext(options);

    public static class OtherContextHandler
    {
        public static void Handle(WolverineInboxOrder message, OtherDbContext db, Recorder recorder) =>
            recorder.Handled.Enqueue(message.Name + db.ContextId);
    }

    /// <summary>A middleware of the host. Registered before the inbox, it decides where Wolverine puts later ones.</summary>
    public static class HostMiddleware
    {
        public static void Before(Envelope envelope) => _ = envelope.Id;
    }

    [Fact]
    public async Task FirstDelivery_CommitsTheEffectTheMarkerAndTheStagedEvent_AndASecondCopyRunsNothing()
    {
        var id = Guid.NewGuid();
        await using var run = await StartAsync<WolverineInboxOrder>([typeof(OrderHandler)]);

        await run.PublishAsync(id.ToString(), new WolverineInboxOrder(run.Name));
        await run.PublishAsync(id.ToString(), new WolverineInboxOrder(run.Name));
        await run.PublishAsync(Guid.NewGuid().ToString(), new WolverineInboxOrder(run.Name + "-last"));
        await Polling.WaitUntil(() => run.Recorder.Handled.Contains(run.Name + "-last"), "the message behind the copy ran");
        await run.StopAsync();

        Assert.Equal([run.Name, run.Name + "-last"], run.Recorder.Handled);
        Assert.Equal((1, 1, 1), await StoredAsync(run, id, typeof(OrderHandler)));
        Assert.Equal((0u, 0u), await run.QueuesAsync());
        Assert.Empty(run.Errors.Entries);
    }

    [Fact]
    public async Task HandlerThrowsAfterItSaved_LeavesNothing_AndTheRedeliveryRunsOnce()
    {
        var id = Guid.NewGuid();
        await using var run = await StartAsync<WolverineInboxOrder>([typeof(OrderHandler)], recorder => recorder.Then = async (db, attempt) =>
        {
            await db.SaveChangesAsync();
            if (attempt == 1) throw new InvalidOperationException("handler failed");
        });

        await run.PublishAsync(id.ToString(), new WolverineInboxOrder(run.Name));
        await run.DeadLetteredAsync();
        Assert.Equal((0, 0, 0), await StoredAsync(run, id, typeof(OrderHandler)));

        await run.PublishAsync(id.ToString(), new WolverineInboxOrder(run.Name));
        await Polling.WaitUntil(() => run.Recorder.Handled.Count == 2, "the redelivery ran the handler");
        await run.StopAsync();

        Assert.Equal((1, 1, 1), await StoredAsync(run, id, typeof(OrderHandler)));
    }

    /// <summary>A service of the handler must get the context that holds the marker, or its effect would commit alone.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ContextBehindAService_IsTheOneOfTheTransaction(bool factory)
    {
        var id = Guid.NewGuid();
        await using var run = await StartAsync<WolverineInboxOrder>([typeof(StoreHandler)], recorder => recorder.Then = async (db, attempt) =>
        {
            await db.SaveChangesAsync();
            if (attempt == 1) throw new InvalidOperationException("handler failed");
        }, before: options =>
        {
            // Wolverine refuses a factory by default, at the first message; a host that allows it gets one scope for the handler.
            options.ServiceLocationPolicy = JasperFx.CodeGeneration.Model.ServiceLocationPolicy.AlwaysAllowed;
            if (factory) options.Services.AddScoped<IOrderStore>(static provider => new OrderStore(
                provider.GetRequiredService<FirstMicroserviceDbContext>(), provider.GetRequiredService<Recorder>()));
            else options.Services.AddScoped<IOrderStore, OrderStore>();
        });

        await run.PublishAsync(id.ToString(), new WolverineInboxOrder(run.Name));
        await run.DeadLetteredAsync();
        Assert.Equal((0, 0, 0), await StoredAsync(run, id, typeof(StoreHandler)));

        await run.PublishAsync(id.ToString(), new WolverineInboxOrder(run.Name));
        await Polling.WaitUntil(() => run.Recorder.Handled.Count == 2, "the redelivery ran the handler");
        await run.StopAsync();
        Assert.Equal((1, 1, 1), await StoredAsync(run, id, typeof(StoreHandler)));
    }

    /// <summary>The connection to the broker dies while the first delivery has committed and is not acknowledged.</summary>
    [Fact]
    public async Task ConsumerCutOffBetweenCommitAndAcknowledgement_TheRedeliveryRunsNoEffect()
    {
        var id = Guid.NewGuid();
        var pause = new PauseAfterCommit();
        await using var run = await StartAsync<WolverineInboxOrder>([typeof(OrderHandler)], interceptor: pause);

        await run.PublishAsync(id.ToString(), new WolverineInboxOrder(run.Name));
        await Polling.WaitUntil(() => pause.Reached.Task.IsCompleted, "the first delivery committed");
        Assert.Equal((1, 1, 1), await StoredAsync(run, id, typeof(OrderHandler)));
        var duplicate = run.Errors.DuplicateAsync();
        Assert.Equal(0L, (await rabbit.ExecAsync("rabbitmqctl", "close_all_connections", "test")).ExitCode);
        pause.Release.TrySetResult();

        await duplicate.WaitAsync(TimeSpan.FromSeconds(60));
        await run.StopAsync();
        Assert.Equal([run.Name], run.Recorder.Handled);
        Assert.Equal((1, 1, 1), await StoredAsync(run, id, typeof(OrderHandler)));
        Assert.Equal((0u, 0u), await run.QueuesAsync());
    }

    [Fact]
    public async Task DatabaseConnectionKilledBeforeTheCommit_LeavesNothing_AndTheRedeliveryRunsOnce()
    {
        var id = Guid.NewGuid();
        await using var run = await StartAsync<WolverineInboxOrder>([typeof(OrderHandler)], recorder => recorder.Then = async (db, attempt) =>
        {
            await db.SaveChangesAsync();
            if (attempt == 1) await KillAsync(((NpgsqlConnection)db.Database.GetDbConnection()).ProcessID);
        });

        await run.PublishAsync(id.ToString(), new WolverineInboxOrder(run.Name));
        await run.DeadLetteredAsync();
        Assert.Equal((0, 0, 0), await StoredAsync(run, id, typeof(OrderHandler)));

        await run.PublishAsync(id.ToString(), new WolverineInboxOrder(run.Name));
        await Polling.WaitUntil(() => run.Recorder.Handled.Count == 2, "the redelivery ran the handler");
        await run.StopAsync();
        Assert.Equal((1, 1, 1), await StoredAsync(run, id, typeof(OrderHandler)));
    }

    /// <summary>PostgreSQL answers the commit after an ignored error with a rollback, and Npgsql calls that a success.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)] // without a transport Wolverine sends no statement of its own before the commit
    public async Task HandlerIgnoresAnSqlError_TheDeliveryFails_InsteadOfBeingAcknowledgedWithNothingStored(bool invoked)
    {
        var id = Guid.NewGuid();
        await using var run = await StartAsync<WolverineInboxOrder>([typeof(OrderHandler)], recorder => recorder.Then = async (db, _) =>
        {
            await db.SaveChangesAsync();
            await Assert.ThrowsAsync<PostgresException>(() => db.Database.ExecuteSqlRawAsync("SELECT 1 / 0"));
        });

        if (invoked)
        {
            // Npgsql closes the connection, and Wolverine's rollback then wraps the error.
            var error = await Assert.ThrowsAnyAsync<Exception>(() => run.InvokeAsync(new WolverineInboxOrder(run.Name)));
            Assert.Contains(PostgresErrorCodes.InFailedSqlTransaction, error.ToString(), StringComparison.Ordinal);
        }
        else
        {
            await run.PublishAsync(id.ToString(), new WolverineInboxOrder(run.Name));
            await run.DeadLetteredAsync();
        }

        Assert.Equal((0, 0, 0), await StoredAsync(run, id, typeof(OrderHandler)));
    }

    /// <summary>
    /// The marker went with the handler's rollback. Wolverine's save must not run after it: it would store the effect alone, and each
    /// further copy would store it again. Without EF's savepoints, because one of those would hide some of the cases.
    /// </summary>
    [Theory]
    [InlineData("rollback")]
    [InlineData("rollback and begin")]
    [InlineData("save, then rollback")]
    [InlineData("foreign transaction")]
    [InlineData("detach")]
    [InlineData("close the context's connection")]
    [InlineData("close the connection itself")]
    [InlineData("close and open the connection itself")]
    [InlineData("dispose the transaction")]
    [InlineData("roll back below EF")]
    [InlineData("roll back by SQL")]
    public async Task HandlerGivesUpTheTransaction_TheDeliveryFails_AndStoresNoEffectWithoutAMarker(string how)
    {
        var id = Guid.NewGuid();
        await using var run = await StartAsync<WolverineInboxOrder>([typeof(OrderHandler)], recorder => recorder.Then = async (db, _) =>
        {
            db.Database.AutoSavepointsEnabled = false;
            var connection = db.Database.GetDbConnection();
            switch (how)
            {
                case "rollback": await db.Database.RollbackTransactionAsync(); break;
                case "rollback and begin":
                    await db.Database.RollbackTransactionAsync();
                    await db.Database.BeginTransactionAsync();
                    break;
                case "save, then rollback":
                    await db.SaveChangesAsync();
                    await db.Database.RollbackTransactionAsync();
                    break;
                case "foreign transaction":
                    await db.Database.RollbackTransactionAsync();
                    await db.Database.OpenConnectionAsync();
                    await db.Database.UseTransactionAsync(await connection.BeginTransactionAsync());
                    break;
                case "detach": await db.Database.UseTransactionAsync(null); break;
                case "close the context's connection": await db.Database.CloseConnectionAsync(); break;
                case "close the connection itself": await connection.CloseAsync(); break;
                case "close and open the connection itself":
                    await connection.CloseAsync();
                    await connection.OpenAsync();
                    break;
                case "dispose the transaction": await db.Database.CurrentTransaction!.GetDbTransaction().DisposeAsync(); break;
                case "roll back below EF": await db.Database.CurrentTransaction!.GetDbTransaction().RollbackAsync(); break;
                case "roll back by SQL": await db.Database.ExecuteSqlRawAsync("ROLLBACK"); break;
                default: throw new ArgumentOutOfRangeException(nameof(how));
            }
        });

        await run.PublishAsync(id.ToString(), new WolverineInboxOrder(run.Name));
        await run.DeadLetteredAsync();
        await run.StopAsync();

        Assert.Equal((0, 0, 0), await StoredAsync(run, id, typeof(OrderHandler)));
        // Where the connection is gone, Wolverine's rollback fails too and hides the first error.
        Assert.Contains(run.Errors.Entries, static entry => entry.Contains("The handler ended the transaction", StringComparison.Ordinal)
            || entry.Contains("An error occurred using a transaction", StringComparison.Ordinal));
    }

    /// <summary>What the handler committed itself cannot be undone; what it adds afterwards is not stored.</summary>
    [Fact]
    public async Task HandlerCommitsItself_KeepsItsEffectAndTheMarker_ButTheDeliveryFails()
    {
        var id = Guid.NewGuid();
        var late = $"late-{id}";
        await using var run = await StartAsync<WolverineInboxOrder>([typeof(OrderHandler)], recorder => recorder.Then = async (db, _) =>
        {
            await db.SaveChangesAsync();
            await db.Database.CommitTransactionAsync();
            db.Products.Add(new Product { Name = late });
        });

        await run.PublishAsync(id.ToString(), new WolverineInboxOrder(run.Name));
        await run.DeadLetteredAsync();
        await run.StopAsync();

        Assert.Equal((1, 1, 1), await StoredAsync(run, id, typeof(OrderHandler)));
        Assert.Equal(0, await ProductsAsync(late));
    }

    /// <summary>A savepoint of the handler is younger than the marker, so going back to it is harmless.</summary>
    [Fact]
    public async Task HandlerGoesBackToItsOwnSavepoint_KeepsTheMarker()
    {
        var id = Guid.NewGuid();
        await using var run = await StartAsync<WolverineInboxOrder>([typeof(OrderHandler)], recorder => recorder.Then = async (db, _) =>
        {
            await db.SaveChangesAsync();
            await db.Database.CurrentTransaction!.CreateSavepointAsync("mine");
            db.Products.Add(new Product { Name = $"undone-{id}" });
            await db.SaveChangesAsync();
            await db.Database.CurrentTransaction!.RollbackToSavepointAsync("mine");
        });

        await run.PublishAsync(id.ToString(), new WolverineInboxOrder(run.Name));
        await Polling.WaitUntil(() => !run.Recorder.Handled.IsEmpty, "the handler ran");
        await run.StopAsync();

        Assert.Equal((1, 1, 1), await StoredAsync(run, id, typeof(OrderHandler)));
        Assert.Equal(0, await ProductsAsync($"undone-{id}"));
        Assert.Empty(run.Errors.Entries);
    }

    /// <summary>Code that was generated without the inbox, or with another number, must not be used: it runs without the right marker.</summary>
    [Theory]
    [InlineData(TypeLoadMode.Static, null)]
    [InlineData(TypeLoadMode.Static, 5)]
    [InlineData(TypeLoadMode.Auto, null)]
    [InlineData(TypeLoadMode.Auto, 5)]
    [InlineData(TypeLoadMode.Static, 7)]
    public async Task CodeGeneratedEarlier_IsUsedOnlyWithTheSameInbox(TypeLoadMode mode, int? generatedWith)
    {
        System.Reflection.Assembly generated;
        await using (var first = await StartAsync<WolverineInboxOrder>([typeof(OrderHandler)], consumerId: _ => generatedWith))
        {
            await first.InvokeAsync(new WolverineInboxOrder("generate"));
            generated = first.HandlerFor<WolverineInboxOrder>().Assembly;
        }

        var id = Guid.NewGuid();
        var start = () => StartAsync<WolverineInboxOrder>([typeof(OrderHandler)], consumerId: static _ => 7, after: options =>
        {
            options.CodeGeneration.ApplicationAssembly = generated;
            options.CodeGeneration.TypeLoadMode = mode;
            options.CodeGeneration.SourceCodeWritingEnabled = false;
        });
        if (mode == TypeLoadMode.Static && generatedWith != 7)
        {
            await Assert.ThrowsAsync<MissingPreBuiltTypesException>(start);
            return;
        }

        await using var run = await start();
        await run.PublishAsync(id.ToString(), new WolverineInboxOrder(run.Name));
        await Polling.WaitUntil(() => !run.Recorder.Handled.IsEmpty, "the handler ran");
        await run.StopAsync();
        Assert.Equal(1, await MarkersAsync(id, 7));
        Assert.Equal(generatedWith == 7, run.HandlerFor<WolverineInboxOrder>().Assembly == generated);
    }

    /// <summary>Wolverine applies an attribute and a Configure method of the handler only when it generates the code.</summary>
    [Theory]
    [InlineData(typeof(AttributeHandler))]
    [InlineData(typeof(ConfiguredHandler))]
    [InlineData(typeof(OrderHandler))] // the host changes the chain, after all policies
    public async Task MiddlewareThatIsAddedLate_RunsBehindTheClaim(Type handler)
    {
        var id = Guid.NewGuid();
        await using var run = await StartAsync<WolverineInboxOrder>([handler], after: options =>
        {
            if (handler == typeof(OrderHandler)) options.Policies.Add(new LateChange());
        });

        await run.PublishAsync(id.ToString(), new WolverineInboxOrder(run.Name));
        await run.PublishAsync(id.ToString(), new WolverineInboxOrder(run.Name));
        await run.PublishAsync(Guid.NewGuid().ToString(), new WolverineInboxOrder("last"));
        await Polling.WaitUntil(() => run.Recorder.Handled.Contains("last"), "the message behind the copy ran");
        await run.StopAsync();

        Assert.Equal((1, 1, 1), await StoredAsync(run, id, handler));
        Assert.Equal(1, await ProductsAsync($"middleware-{id}"));
        Assert.Empty(run.Errors.Entries);
    }

    [Fact]
    public async Task MiddlewareAttributeThatReturnsAMessage_FailsTheStart() =>
        await AssertRefusedAsync([typeof(AttributeReplyHandler)], "returns a message");

    [Theory]
    [InlineData(typeof(OrderBatchHandler), true)]
    [InlineData(typeof(OrderListHandler), false)] // Wolverine hands it the array of its default batcher
    public async Task BatchThatIsNoArrayInTheHandler_FailsTheStart(Type handler, bool custom) =>
        await AssertRefusedAsync([handler], "handles a batch", before: options => options.BatchMessagesOf<WolverineInboxOrder>(batching =>
        {
            if (custom) batching.Batcher = new OrderBatcher();
        }));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HandlerObjectOfTheHost_FailsTheStart(bool sticky) =>
        await AssertRefusedAsync([], "AddMessageHandler", after: options => AddManualHandler(options, sticky, new Recorder()));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HandlerObjectOfTheHost_LeftOutside_Runs(bool sticky)
    {
        var seen = new Recorder();
        await using var run = await StartAsync<WolverineInboxOrder>([], consumerId: static _ => null, after: options => AddManualHandler(options, sticky, seen));
        await run.InvokeOnAsync(sticky ? ManualQueue : null, new WolverineInboxOrder(run.Name));
        await Polling.WaitUntil(() => !seen.Handled.IsEmpty, "the handler ran");
    }

    private const string ManualQueue = "wolverine-inbox-manual";

    private static void AddManualHandler(WolverineOptions options, bool sticky, Recorder recorder)
    {
        if (sticky) options.LocalQueue(ManualQueue).AddStickyHandler(typeof(WolverineInboxOrder), new ManualHandler(recorder));
        else options.AddMessageHandler(new ManualHandler(recorder));
    }

    /// <summary>Wolverine publishes a message that arrives outside its slot again, with a new id.</summary>
    [Fact]
    public async Task GloballyPartitionedMessageWithoutAnIdInItsBody_FailsTheStart() =>
        await AssertRefusedAsync([typeof(OrderHandler)], "global partitioning", before: static options =>
        {
            options.UseRabbitMq();
            options.MessagePartitioning.ByMessage<WolverineInboxOrder>(static order => order.Name);
            options.MessagePartitioning.GlobalPartitioned(static topology =>
            {
                topology.UseShardedRabbitQueues("wolverine-inbox-slots", 2);
                topology.Message<WolverineInboxOrder>();
            });
        });

    /// <summary>The id of a CloudEvents message is in its body, and Wolverine reads that only after it has mapped the message.</summary>
    [Theory]
    [InlineData(true, false, false)]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    [InlineData(false, true, false)]
    [InlineData(false, true, true)]
    [InlineData(false, false, false)]
    public async Task CloudEvent_IsKeyedByAGuidInItsBody_AndFailsWithoutOne(bool guidInBody, bool guidInProperty, bool durable)
    {
        var queue = $"wolverine-inbox-ce-{Guid.NewGuid():N}";
        await using var run = await StartAsync<WolverineInboxOrder>([typeof(OrderHandler)], after: options =>
        {
            var listener = options.ListenToRabbitQueue(queue).DefaultIncomingMessage<WolverineInboxOrder>()
                .DeadLetterQueueing(new DeadLetterQueue(queue + "-dlq")).InteropWithCloudEvents();
            if (durable) listener.UseDurableInbox();
            else listener.ProcessInline();
        }, schema: "wolverine_inbox_ce");
        var id = Guid.NewGuid();
        var body = new Dictionary<string, object>
        {
            ["specversion"] = "1.0", ["id"] = guidInBody ? id.ToString() : $"order-{id}", ["source"] = "test", ["type"] = "order",
            ["datacontenttype"] = "application/json", ["data"] = new Dictionary<string, string> { ["name"] = run.Name, ["Name"] = run.Name },
        };
        var duplicate = run.Errors.DuplicateAsync();
        for (var copy = 0; copy < 2; copy++) await run.PublishAsync(guidInProperty ? Guid.NewGuid().ToString() : null, body, queue);

        if (guidInBody)
        {
            await duplicate.WaitAsync(TimeSpan.FromSeconds(30));
            await run.StopAsync();
            Assert.Equal((1, 1, 1), await StoredAsync(run, id, typeof(OrderHandler)));
            Assert.Single(run.Recorder.Handled);
        }
        else
        {
            await Polling.WaitUntil(() => run.Errors.Entries.Count(static entry => entry.Contains("made up a new one", StringComparison.Ordinal)) >= 2,
                "both deliveries failed");
            await run.StopAsync();
            Assert.Empty(run.Recorder.Handled);
        }
    }

    /// <summary>
    /// The MQTT transport has its mapper in a property of an endpoint that is not generic, and that mapper leaves an envelope without
    /// an id in the message the id it was made with. So does the mapper for raw JSON on Kafka.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MapperThatDoesNotDeriveFromWolverines_IsCheckedToo(bool withId)
    {
        using var host = Build<WolverineInboxOrder>("unused", [typeof(OrderHandler)], new Recorder(), new LogProbe(), null, null, null, null, true, true, broker: false);
        await host.StartAsync();
        var endpoint = new PlainEndpoint();
        endpoint.Compile(host.Services.GetRequiredService<IWolverineRuntime>());

        var envelope = new Envelope();
        var id = Guid.NewGuid();
        endpoint.EnvelopeMapper.MapIncomingToEnvelope(envelope, withId ? id.ToString() : "");
        Assert.Equal(withId, !envelope.Headers.ContainsKey(GeneratedIdPolicy.Header));
        if (withId) Assert.Equal(id, envelope.Id);
        await host.StopAsync();
    }

    public interface IPlainMapper : IEnvelopeMapper<string, string>;

    private sealed class PlainMapper : IPlainMapper
    {
        public void MapEnvelopeToOutgoing(Envelope envelope, string outgoing) { }

        public void MapIncomingToEnvelope(Envelope envelope, string incoming)
        {
            if (Guid.TryParse(incoming, out var id)) envelope.Id = id;
        }
    }

    private sealed class PlainEndpoint : Endpoint
    {
        public PlainEndpoint() : base(new Uri("plain://queue"), EndpointRole.Application) => IsListener = true;
        public IPlainMapper EnvelopeMapper { get; set; } = new PlainMapper();
        public override ValueTask<IListener> BuildListenerAsync(IWolverineRuntime runtime, IReceiver receiver) => throw new NotSupportedException();
        protected override ISender CreateSender(IWolverineRuntime runtime) => throw new NotSupportedException();
    }

    public static class LateMiddleware
    {
        public static async Task BeforeAsync(FirstMicroserviceDbContext db, Envelope envelope)
        {
            db.Products.Add(new Product { Name = $"middleware-{envelope.Id}" });
            await db.SaveChangesAsync();
        }
    }

    public static class AttributeHandler
    {
        [Middleware(typeof(LateMiddleware))]
        public static Task Handle(WolverineInboxOrder message, FirstMicroserviceDbContext db, Recorder recorder) =>
            recorder.HandleAsync(message.Name, db);
    }

    public static class ConfiguredHandler
    {
        public static void Configure(HandlerChain chain) =>
            chain.Middleware.Insert(0, new MethodCall(typeof(LateMiddleware), nameof(LateMiddleware.BeforeAsync)));

        public static Task Handle(WolverineInboxOrder message, FirstMicroserviceDbContext db, Recorder recorder) =>
            recorder.HandleAsync(message.Name, db);
    }

    /// <summary>A policy that comes after the inbox.</summary>
    private sealed class LateChange : IHandlerPolicy
    {
        public void Apply(IReadOnlyList<HandlerChain> chains, GenerationRules rules, IServiceContainer container)
        {
            foreach (var chain in chains) ConfiguredHandler.Configure(chain);
        }
    }

    public static class ReplyMiddleware
    {
        public static OutgoingMessages Before(WolverineInboxOrder message) => [new Reply(message.Name)];
    }

    public static class AttributeReplyHandler
    {
        [Middleware(typeof(ReplyMiddleware))]
        public static Task Handle(WolverineInboxOrder message, FirstMicroserviceDbContext db, Recorder recorder) =>
            recorder.HandleAsync(message.Name, db);
    }

    public sealed record OrderBatch(WolverineInboxOrder[] Orders);

    private sealed class OrderBatcher : IMessageBatcher
    {
        public IEnumerable<Envelope> Group(IReadOnlyList<Envelope> envelopes) =>
            [new Envelope(new OrderBatch(envelopes.Select(static envelope => envelope.Message).OfType<WolverineInboxOrder>().ToArray()), envelopes)];

        public Type BatchMessageType => typeof(OrderBatch);
    }

    public static class OrderBatchHandler
    {
        public static Task Handle(OrderBatch batch, FirstMicroserviceDbContext db, Recorder recorder) => recorder.HandleAsync(batch.Orders[0].Name, db);
    }

    public static class OrderListHandler
    {
        public static Task Handle(IReadOnlyList<WolverineInboxOrder> batch, FirstMicroserviceDbContext db, Recorder recorder) =>
            recorder.HandleAsync(batch[0].Name, db);
    }

    public sealed class ManualHandler(Recorder recorder) : MessageHandler<WolverineInboxOrder>
    {
        protected override Task HandleAsync(WolverineInboxOrder message, MessageContext context, CancellationToken cancellation)
        {
            recorder.Handled.Enqueue(message.Name);
            return Task.CompletedTask;
        }
    }

    private async Task<int> ProductsAsync(string name)
    {
        await using var db = database.TestDbInDocker.TestDbContextFactory.CreateDbContext();
        return await db.Products.CountAsync(product => product.Name == name);
    }

    /// <summary>Wolverine's RabbitMQ mapper makes up a new id for a missing one, so only the inbox can turn it into an error.</summary>
    [Theory]
    [InlineData(null)]
    [InlineData("order-17")]
    [InlineData("00000000-0000-0000-0000-000000000000")]
    public async Task MessageWithoutAUsableId_GoesToTheDeadLetterQueue_AndRunsNothing(string? messageId)
    {
        await using var run = await StartAsync<WolverineInboxOrder>([typeof(OrderHandler)]);

        await run.PublishAsync(messageId, new WolverineInboxOrder(run.Name));
        await run.DeadLetteredAsync();
        await run.StopAsync();

        Assert.Empty(run.Recorder.Handled);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EventOfThisLibrary_IsKeyedByTheIdInItsBody_WhateverTheTransportSent(bool durable)
    {
        var message = new OrderEvent { Name = $"wolverine-inbox-body-{Guid.NewGuid():N}" };
        await using var run = await StartAsync<OrderEvent>([typeof(EventHandler)], durable: durable);

        var duplicate = run.Errors.DuplicateAsync();
        await run.PublishAsync(null, message);
        await run.PublishAsync(Guid.NewGuid().ToString(), message);
        await duplicate.WaitAsync(TimeSpan.FromSeconds(30));
        await run.StopAsync();

        Assert.Equal([message.Name], run.Recorder.Handled);
        Assert.Equal(1, await MarkersAsync(message.OutboxMessageId, InboxConsumerId.Of(typeof(EventHandler))));
        Assert.Equal((0u, 0u), await run.QueuesAsync());
    }

    /// <summary>In a wrong order the claim finds no transaction, and every message goes to the dead letter queue.</summary>
    [Fact]
    public async Task MiddlewareAndTransactionPolicyOfTheHost_BeforeOrAfter_DoNotChangeTheOrder()
    {
        var id = Guid.NewGuid();
        await using var run = await StartAsync<WolverineInboxOrder>([typeof(OrderHandler)],
            before: static options => options.Policies.AddMiddleware(typeof(HostMiddleware)),
            after: static options =>
            {
                options.Policies.AutoApplyTransactions();
                options.Policies.AddMiddleware(typeof(HostMiddleware));
            });

        await run.PublishAsync(id.ToString(), new WolverineInboxOrder(run.Name));
        await Polling.WaitUntil(() => !run.Recorder.Handled.IsEmpty, "the handler ran");
        await run.StopAsync();

        Assert.Equal((1, 1, 1), await StoredAsync(run, id, typeof(OrderHandler)));
        Assert.Equal((0u, 0u), await run.QueuesAsync());
    }

    [Fact]
    public async Task HandlerWithoutADbContext_IsStillDeduplicated_AndAFixedNumberIsUsed()
    {
        var id = Guid.NewGuid();
        await using var run = await StartAsync<WolverineInboxOrder>([typeof(NoContextHandler)], consumerId: static _ => 7_055);

        await run.PublishAsync(id.ToString(), new WolverineInboxOrder(run.Name));
        await run.PublishAsync(id.ToString(), new WolverineInboxOrder(run.Name));
        await run.PublishAsync(Guid.NewGuid().ToString(), new WolverineInboxOrder("last"));
        await Polling.WaitUntil(() => run.Recorder.Handled.Contains("last"), "the message behind the copy ran");
        await run.StopAsync();

        Assert.Equal([run.Name, "last"], run.Recorder.Handled);
        Assert.Equal(1, await MarkersAsync(id, 7_055));
    }

    [Fact]
    public async Task HandlerLeftOutside_RunsEachCopy()
    {
        var id = Guid.NewGuid();
        await using var run = await StartAsync<WolverineInboxOrder>([typeof(OrderHandler)], consumerId: static _ => null);

        await run.PublishAsync(id.ToString(), new WolverineInboxOrder(run.Name));
        await run.PublishAsync(id.ToString(), new WolverineInboxOrder(run.Name));
        await Polling.WaitUntil(() => run.Recorder.Handled.Count == 2, "both copies ran");
    }

    [Fact]
    public async Task SeparatedHandlersOfOneEvent_EachRunOnce()
    {
        var message = new OrderEvent { Name = $"wolverine-inbox-separated-{Guid.NewGuid():N}" };
        await using var run = await StartAsync<OrderEvent>([typeof(EventHandler), typeof(SecondEventHandler)],
            before: static options => options.MultipleHandlerBehavior = MultipleHandlerBehavior.Separated);

        await run.PublishAsync(Guid.NewGuid().ToString(), message);
        await Polling.WaitUntil(() => run.Recorder.Handled.Count == 2, "both handlers ran");
        var duplicates = run.Errors.DuplicateAsync(2);
        await run.PublishAsync(Guid.NewGuid().ToString(), message);
        await duplicates.WaitAsync(TimeSpan.FromSeconds(30));
        await run.StopAsync();

        Assert.Equal(2, run.Recorder.Handled.Count);
        Assert.Equal(1, await MarkersAsync(message.OutboxMessageId, InboxConsumerId.Of(typeof(EventHandler))));
        Assert.Equal(1, await MarkersAsync(message.OutboxMessageId, InboxConsumerId.Of(typeof(SecondEventHandler))));
    }

    /// <summary>
    /// The broker copies one message, with one id, to a queue for each handler. Wolverine's store knows a message by its id alone
    /// unless the host says otherwise, and would refuse the second handler's commit or drop its copy.
    /// </summary>
    [Fact]
    public async Task TwoQueuesWithAHandlerEach_BothRunOnce_WhenWolverineIdentifiesByIdAndDestination()
    {
        var id = Guid.NewGuid();
        await using var run = await StartAsync<WolverineInboxOrder>([typeof(OrderHandler), typeof(NoContextHandler)],
            before: static options => options.Durability.MessageIdentity = MessageIdentity.IdAndDestination, after: AddStickyQueues, schema: "wolverine_inbox_both");

        await run.PublishAsync(id.ToString(), new WolverineInboxOrder(run.Name), StickyQueue);
        await run.PublishAsync(id.ToString(), new WolverineInboxOrder(run.Name), StickyQueue + "-2");
        await Polling.WaitUntil(() => run.Recorder.Handled.Count == 2, "both handlers ran");
        var duplicates = run.Errors.DuplicateAsync(2);
        await run.PublishAsync(id.ToString(), new WolverineInboxOrder(run.Name), StickyQueue);
        await run.PublishAsync(id.ToString(), new WolverineInboxOrder(run.Name), StickyQueue + "-2");
        await duplicates.WaitAsync(TimeSpan.FromSeconds(30));
        await run.StopAsync();

        Assert.Equal(2, run.Recorder.Handled.Count);
        Assert.Equal((1, 1, 1), await StoredAsync(run, id, typeof(OrderHandler)));
        Assert.Equal(1, await MarkersAsync(id, InboxConsumerId.Of(typeof(NoContextHandler))));
    }

    [Fact]
    public async Task TwoQueuesWithAHandlerEach_FailTheStart_WhenWolverineIdentifiesByTheIdAlone() =>
        await AssertRefusedAsync([typeof(OrderHandler), typeof(NoContextHandler)], "IdAndDestination", after: static options =>
        {
            options.UseRabbitMq();
            AddStickyQueues(options);
        });

    // The handler without the inbox still makes Wolverine store the id, and the other one's delivery would then be dropped.
    [Theory]
    [InlineData(typeof(OrderHandler))]
    [InlineData(typeof(NoContextHandler))]
    public async Task TwoQueues_OneHandlerWithoutTheInbox_FailTheStart_WhenWolverineIdentifiesByTheIdAlone(Type excluded) =>
        await AssertRefusedAsync([typeof(OrderHandler), typeof(NoContextHandler)], "IdAndDestination",
            consumerId: type => type == excluded ? null : InboxConsumerId.Of(type), after: static options =>
            {
                options.UseRabbitMq();
                AddStickyQueues(options);
            });

    [Fact]
    public async Task DomainEventsThatWolverinePublishes_FailTheStart() =>
        await AssertRefusedAsync([typeof(OrderHandler)], "domain events",
            before: static options => options.PublishDomainEventsFromEntityFrameworkCore<Product>(static _ => []));

    private const string StickyQueue = "wolverine-inbox-sticky";

    private static void AddStickyQueues(WolverineOptions options)
    {
        options.ListenToRabbitQueue(StickyQueue).DefaultIncomingMessage<WolverineInboxOrder>().ProcessInline().AddStickyHandler(typeof(OrderHandler));
        options.ListenToRabbitQueue(StickyQueue + "-2").DefaultIncomingMessage<WolverineInboxOrder>().ProcessInline().AddStickyHandler(typeof(NoContextHandler));
    }

    /// <summary>Why a returned message is refused: this is what Wolverine does with it when the consumer stops after the commit.</summary>
    [Fact]
    public async Task ReturnedMessage_WithoutTheRefusal_IsLostWhenTheConsumerIsCutOffAfterTheCommit()
    {
        var id = Guid.NewGuid();
        var stop = new PauseAfterCommit { FailAfterwards = true };
        // Wolverine alone, with the claim of this library called by hand as a host does without this package.
        await using var run = await StartAsync<WolverineInboxOrder>([typeof(ReplyingHandler), typeof(ReplyHandler)], consumerId: static _ => null,
            interceptor: stop, after: static options => options.Policies.AddMiddleware(typeof(ClaimByHand),
                static chain => chain.MessageType == typeof(WolverineInboxOrder)));

        await run.PublishAsync(id.ToString(), new WolverineInboxOrder(run.Name));
        await Polling.WaitUntil(() => stop.Reached.Task.IsCompleted, "the first delivery committed");
        stop.Release.TrySetResult();
        await run.DeadLetteredAsync();
        await run.PublishAsync(id.ToString(), new WolverineInboxOrder(run.Name));
        await run.PublishAsync(Guid.NewGuid().ToString(), new WolverineInboxOrder("last"));
        await Polling.WaitUntil(() => run.Recorder.Replies.Contains("last"), "the reply of a later message arrived");
        await run.StopAsync();

        Assert.Equal([run.Name, "last"], run.Recorder.Handled);
        Assert.Equal(["last"], run.Recorder.Replies);
    }

    public static class ClaimByHand
    {
        public static async Task<HandlerContinuation> BeforeAsync(Envelope envelope, FirstMicroserviceDbContext db, CancellationToken ct) =>
            await db.TryClaimInboxAsync(envelope.Id, 7_056, ct) ? HandlerContinuation.Continue : HandlerContinuation.Stop;
    }

    [Theory]
    [InlineData(typeof(ReplyingHandler), "returns a message")]
    [InlineData(typeof(OutgoingHandler), "returns a message")]
    [InlineData(typeof(ReplyingBeforeHandler), "returns a message")]
    [InlineData(typeof(ReplyingOnExceptionHandler), "returns a message")]
    [InlineData(typeof(NonTransactionalHandler), "[NonTransactional]")]
    [InlineData(typeof(BatchHandler), "batch")]
    [InlineData(typeof(OtherContextHandler), "Both must be one context")]
    public async Task HandlerThatCannotBeProtected_FailsTheStart(Type handler, string reason) =>
        await AssertRefusedAsync([handler], reason);

    [Fact]
    public async Task TwoHandlersWithOneNumber_FailTheStart() =>
        await AssertRefusedAsync([typeof(OrderHandler), typeof(EventHandler)], "consumer number 5", consumerId: static _ => 5);

    [Fact]
    public async Task TwoHandlerClassesInOneTransaction_FailTheStart() =>
        await AssertRefusedAsync([typeof(EventHandler), typeof(SecondEventHandler)], "share one transaction");

    [Fact]
    public async Task SeparatedHandlersOfAMessageWithoutAnIdInItsBody_FailTheStart() =>
        await AssertRefusedAsync([typeof(OrderHandler), typeof(NoContextHandler)], nameof(IOutboxEvent),
            before: static options => options.MultipleHandlerBehavior = MultipleHandlerBehavior.Separated);

    [Fact]
    public async Task SecondCall_FailsTheStart() =>
        await AssertRefusedAsync([typeof(OrderHandler)], "called twice", after: static options => options.UseHandlerInbox<FirstMicroserviceDbContext>());

    [Fact]
    public async Task WithoutAMessageStore_TheStartFails() =>
        await AssertRefusedAsync([typeof(OrderHandler)], "PersistMessagesWithPostgresql", store: false);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WithoutWolverinesEagerTransaction_TheStartFails(bool lightweight) =>
        await AssertRefusedAsync([typeof(OrderHandler)], "UseEntityFrameworkCoreTransactions", transactions: false, before: options =>
        {
            if (lightweight) options.UseEntityFrameworkCoreTransactions(TransactionMiddlewareMode.Lightweight);
        });

    private async Task AssertRefusedAsync(Type[] handlers, string reason, Func<Type, int?>? consumerId = null,
        Action<WolverineOptions>? before = null, Action<WolverineOptions>? after = null, bool store = true, bool transactions = true)
    {
        using var host = Build<WolverineInboxOrder>("unused", handlers, new Recorder(), new LogProbe(), null, consumerId, before, after, store, transactions, broker: false);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => host.StartAsync());
        Assert.StartsWith("The inbox cannot protect the Wolverine handler", error.Message, StringComparison.Ordinal);
        Assert.Contains(reason, error.Message, StringComparison.Ordinal);
    }

    private async Task<Run> StartAsync<TMessage>(Type[] handlers, Action<Recorder>? configure = null, IInterceptor? interceptor = null,
        Func<Type, int?>? consumerId = null, Action<WolverineOptions>? before = null, Action<WolverineOptions>? after = null, bool durable = false,
        string schema = "wolverine_inbox")
    {
        var queue = $"wolverine-inbox-{Guid.NewGuid():N}";
        var recorder = new Recorder();
        configure?.Invoke(recorder);
        var log = new LogProbe();
        var host = Build<TMessage>(queue, handlers, recorder, log, interceptor, consumerId, before, after, store: true, transactions: true, broker: true, durable, schema);
        await host.StartAsync();
        return new Run(host, await rabbit.ConnectAmqp091Async(), queue, recorder, log);
    }

    private IHost Build<TMessage>(string queue, Type[] handlers, Recorder recorder, LogProbe log, IInterceptor? interceptor, Func<Type, int?>? consumerId,
        Action<WolverineOptions>? before, Action<WolverineOptions>? after, bool store, bool transactions, bool broker, bool durable = false,
        string schema = "wolverine_inbox")
    {
        var connectionString = database.TestDbInDocker.TestDbContextFactory.ConnectionString;
        return Host.CreateDefaultBuilder()
            .ConfigureLogging(logging => logging.ClearProviders().SetMinimumLevel(LogLevel.Debug).AddProvider(log))
            .ConfigureServices(services => services.AddSingleton(recorder)
                .AddDbContext<OtherDbContext>(options => options.UseNpgsql(connectionString))
                .AddDbContext<FirstMicroserviceDbContext>(options =>
                {
                    options.UseNpgsql(connectionString).AddInterceptors(
                        new OutboxSaveChangesInterceptor(TestDataFactory.JsonOutboxSerializer, TimeProvider.System));
                    if (interceptor is not null) options.AddInterceptors(interceptor);
                }))
            .UseWolverine(options =>
            {
                options.ApplicationAssembly = typeof(WolverineInboxTests).Assembly;
                options.UseRuntimeCompilation();
                options.Discovery.DisableConventionalDiscovery();
                foreach (var handler in handlers) options.Discovery.IncludeType(handler);
                options.Durability.Mode = DurabilityMode.Solo;
                before?.Invoke(options);
                if (store) options.PersistMessagesWithPostgresql(connectionString, schema);
                if (transactions) options.UseEntityFrameworkCoreTransactions();
                options.UseHandlerInbox<FirstMicroserviceDbContext>(consumerId);
                after?.Invoke(options);
                if (!broker) return;
                options.UseRabbitMq(new Uri(rabbit.ConnectionString)).AutoProvision();
                var listener = options.ListenToRabbitQueue(queue).DefaultIncomingMessage<TMessage>()
                    .DeadLetterQueueing(new DeadLetterQueue(queue + "-dlq"));
                if (durable) listener.UseDurableInbox();
                else listener.ProcessInline();
            })
            .Build();
    }

    private async Task<(int Effects, int Markers, int Staged)> StoredAsync(Run run, Guid id, Type handler)
    {
        await using var db = database.TestDbInDocker.TestDbContextFactory.CreateDbContext();
        var effects = await db.Products.CountAsync(product => product.Name == run.Name);
        await using var connection = new NpgsqlConnection(database.TestDbInDocker.TestDbContextFactory.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand($"SELECT count(*)::int FROM {TestLayout.Tables.FirstInsert} WHERE id = ANY($1)", connection);
        // The first message of a test is the one its name belongs to.
        var name = run.Recorder.Handled.Zip(run.Recorder.Staged).Where(pair => pair.First == run.Name).Select(pair => pair.Second);
        command.Parameters.Add(new() { Value = name.ToArray() });
        return (effects, await MarkersAsync(id, InboxConsumerId.Of(handler)), (int)(await command.ExecuteScalarAsync())!);
    }

    private async Task<int> MarkersAsync(Guid id, int consumerId)
    {
        await using var db = database.TestDbInDocker.TestDbContextFactory.CreateDbContext();
        return await db.InboxMessages.CountAsync(marker => marker.MessageId == id && marker.ConsumerId == consumerId);
    }

    private async Task KillAsync(int processId)
    {
        await using var db = database.TestDbInDocker.TestDbContextFactory.CreateDbContext();
        await db.Database.ExecuteSqlAsync($"SELECT pg_terminate_backend({processId})");
    }

    /// <summary>Holds the first commit that follows a handler, after PostgreSQL has confirmed it.</summary>
    private sealed class PauseAfterCommit : DbTransactionInterceptor
    {
        public readonly TaskCompletionSource Reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool FailAfterwards { get; init; }

        public override async Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default)
        {
            if (!Reached.TrySetResult()) return;
            await Release.Task.WaitAsync(TimeSpan.FromSeconds(60)); // a failed test must not keep the host from stopping
            if (FailAfterwards) throw new InvalidOperationException("stopped after the commit");
        }
    }

    internal sealed class LogProbe : ILoggerProvider, ILogger
    {
        private readonly ConcurrentQueue<(int Count, TaskCompletionSource Seen)> _waiters = new();
        private int _duplicates;
        public readonly ConcurrentQueue<string> Entries = new();

        /// <summary>Completes when the inbox has skipped <paramref name="count"/> deliveries since the host started.</summary>
        public Task DuplicateAsync(int count = 1)
        {
            var seen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _waiters.Enqueue((count, seen));
            return seen.Task;
        }

        public ILogger CreateLogger(string categoryName) => this;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var text = formatter(state, exception);
            if (logLevel >= LogLevel.Error) Entries.Enqueue($"{text} {exception}");
            if (!text.Contains("was already processed, skipping message", StringComparison.Ordinal)) return;
            var duplicates = Interlocked.Increment(ref _duplicates);
            foreach (var (count, seen) in _waiters)
                if (duplicates >= count) seen.TrySetResult();
        }

        public void Dispose() { }
    }

    private sealed class Run(IHost host, IConnection connection, string queue, Recorder recorder, LogProbe errors) : IAsyncDisposable
    {
        private bool _stopped;
        private readonly IConnection _connection = connection;
        public string Name { get; } = $"wolverine-inbox-{Guid.NewGuid():N}";
        public Recorder Recorder => recorder;
        public LogProbe Errors => errors;

        public async Task PublishAsync<T>(string? messageId, T message, string? to = null)
        {
            await using var channel = await _connection.CreateChannelAsync();
            var properties = new BasicProperties { ContentType = "application/json" };
            if (messageId is not null) properties.MessageId = messageId;
            await channel.BasicPublishAsync("", to ?? queue, true, properties, Encoding.UTF8.GetBytes(JsonSerializer.Serialize(message)));
        }

        public async Task InvokeAsync(object message)
        {
            await using var scope = host.Services.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<IMessageBus>().InvokeAsync(message);
        }

        public Task InvokeOnAsync(string? localQueue, object message) => localQueue is null
            ? InvokeAsync(message)
            : host.Services.GetRequiredService<IMessageBus>().EndpointFor(localQueue).SendAsync(message).AsTask();

        /// <summary>The type that Wolverine generated for the handler.</summary>
        public Type HandlerFor<T>() => host.Services.GetRequiredService<HandlerGraph>().HandlerFor<T>()!.GetType();

        /// <summary>The messages in the queue and in its dead letter queue.</summary>
        public async Task<(uint, uint)> QueuesAsync() => (await CountAsync(queue), await CountAsync(queue + "-dlq"));

        public async Task DeadLetteredAsync()
        {
            var deadline = DateTime.UtcNow.AddSeconds(30);
            while (await CountAsync(queue + "-dlq") == 0)
            {
                Assert.True(DateTime.UtcNow < deadline, "Not dead-lettered in time. " + string.Join('\n', errors.Entries));
                await Task.Delay(20);
            }
        }

        private async Task<uint> CountAsync(string name)
        {
            // A test that closes the connections of the broker closes this one too; the client opens it again.
            await Polling.WaitUntil(() => _connection.IsOpen, "the connection of the test is open");
            return await RabbitMqWireFormatEndToEndTests.MessageCountAsync(_connection, name);
        }

        public async Task StopAsync()
        {
            if (_stopped) return;
            _stopped = true;
            await host.StopAsync();
        }

        public async ValueTask DisposeAsync()
        {
            await StopAsync();
            host.Dispose();
            await _connection.DisposeAsync();
        }
    }
}
