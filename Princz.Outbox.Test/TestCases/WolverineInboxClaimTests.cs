using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Princz.Outbox.Persistence.EFCore;
using Princz.Outbox.Test.ExampleServices.FirstMicroservice.Entities;
using Princz.Outbox.Test.TestUtils;
using Princz.Outbox.Test.TestUtils.PostgreSql;
using RabbitMQ.Client;
using Wolverine;
using Wolverine.EntityFrameworkCore;
using Wolverine.Postgresql;
using Wolverine.RabbitMQ;
using Xunit;

namespace Princz.Outbox.Test.TestCases;

public sealed record WolverineClaimOrder(string Name);

/// <summary>
/// Spike for option B of the Wolverine inbox (egm_lite_checklist.md, task A): a test-local Before middleware claims the
/// inbox marker on the handler's DbContext inside the transaction of Wolverine's EF Core middleware
/// (<c>AutoApplyTransactions</c>, Eager mode) and stops the chain on a duplicate. No package API.
/// </summary>
public sealed class WolverineInboxClaimTests(TestDbInDockerFixture database, RabbitMqPublisherFixture rabbit)
    : IClassFixture<TestDbInDockerFixture>, IClassFixture<RabbitMqPublisherFixture>
{
    private static readonly int ConsumerId = InboxConsumerId.Of(typeof(WolverineClaimOrderHandler));

    public sealed class Recorder
    {
        public readonly ConcurrentQueue<(Guid Id, bool Claimed)> Claims = new();
        public readonly ConcurrentQueue<Exception> ClaimErrors = new();
        public readonly ConcurrentQueue<string> Handled = new();
        public int FailuresLeft;
    }

    public sealed class InboxClaimMiddleware
    {
        public static async Task<HandlerContinuation> BeforeAsync(Envelope envelope, FirstMicroserviceDbContext db, Recorder recorder,
            CancellationToken ct)
        {
            try
            {
                var claimed = await db.TryClaimInboxAsync(envelope.Id, ConsumerId, ct);
                recorder.Claims.Enqueue((envelope.Id, claimed));
                return claimed ? HandlerContinuation.Continue : HandlerContinuation.Stop;
            }
            catch (Exception e)
            {
                recorder.ClaimErrors.Enqueue(e);
                throw;
            }
        }
    }

    public static class WolverineClaimOrderHandler
    {
        public static async Task Handle(WolverineClaimOrder message, FirstMicroserviceDbContext db, Recorder recorder, CancellationToken ct)
        {
            recorder.Handled.Enqueue(message.Name);
            db.Products.Add(new Product { Name = message.Name });
            if (Interlocked.Decrement(ref recorder.FailuresLeft) >= 0)
            {
                // Written inside the transaction before the failure, so the rollback has something to undo.
                await db.SaveChangesAsync(ct);
                throw new InvalidOperationException("handler failed");
            }
        }
    }

    private sealed class ErrorLog : ILoggerProvider, ILogger
    {
        public readonly ConcurrentQueue<string> Entries = new();
        public ILogger CreateLogger(string categoryName) => this;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Error;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(logLevel)) Entries.Enqueue(formatter(state, exception));
        }
        public void Dispose() { }
    }

    [Fact]
    public async Task FirstDelivery_RunsTheHandler_AndCommitsItsRowWithTheMarker()
    {
        var id = OutboxMessageIds.New();
        var name = $"wolverine-claim-first-{id}";
        await using var run = await StartAsync();

        await run.PublishAsync(id, name);
        await Polling.WaitUntil(() => run.Recorder.Claims.Count == 1, "the claim ran");
        await run.StopAsync();

        Assert.Equal([(id, true)], run.Recorder.Claims);
        Assert.Equal([name], run.Recorder.Handled);
        Assert.Equal(1, await ProductCountAsync(name));
        Assert.Equal(1, await MarkerCountAsync(id));
        Assert.Equal(0u, await run.QueueCountAsync(run.Queue));
        Assert.Empty(run.Errors.Entries);
    }

    [Fact]
    public async Task SameEnvelopeIdAgain_StopsBeforeTheHandler_AndIsAcknowledgedWithoutAnError()
    {
        var id = OutboxMessageIds.New();
        var name = $"wolverine-claim-duplicate-{id}";
        await using var run = await StartAsync();

        await run.PublishAsync(id, name);
        await Polling.WaitUntil(() => run.Recorder.Claims.Count == 1, "the first claim ran");
        await run.PublishAsync(id, name);
        await Polling.WaitUntil(() => run.Recorder.Claims.Count == 2, "the second claim ran");
        await run.StopAsync();

        Assert.Equal([(id, true), (id, false)], run.Recorder.Claims);
        Assert.Equal([name], run.Recorder.Handled);
        Assert.Equal(1, await ProductCountAsync(name));
        Assert.Equal(1, await MarkerCountAsync(id));
        // Acknowledged: after the host stopped, nothing was left unacknowledged and requeued, and nothing was dead-lettered.
        Assert.Equal(0u, await run.QueueCountAsync(run.Queue));
        Assert.Equal(0u, await run.QueueCountAsync(run.DeadLetterQueue));
        Assert.Empty(run.Errors.Entries);
    }

    [Fact]
    public async Task HandlerThrows_RollsBackTheMarkerAndItsRow_AndTheRedeliveryRunsTheHandler()
    {
        var id = OutboxMessageIds.New();
        var name = $"wolverine-claim-throws-{id}";
        await using var run = await StartAsync(failures: 1);

        await run.PublishAsync(id, name);
        // Wolverine's default failure rule (no rules configured) moves the envelope to the dead letter queue at once.
        await Polling.WaitUntil(() => run.QueueCountAsync(run.DeadLetterQueue).GetAwaiter().GetResult() == 1, "the delivery was dead-lettered");
        Assert.Equal(0, await ProductCountAsync(name));
        Assert.Equal(0, await MarkerCountAsync(id));

        await run.PublishAsync(id, name);
        await Polling.WaitUntil(() => run.Recorder.Handled.Count == 2, "the redelivery ran the handler");
        await run.StopAsync();

        Assert.Equal([(id, true), (id, true)], run.Recorder.Claims);
        Assert.Equal(1, await ProductCountAsync(name));
        Assert.Equal(1, await MarkerCountAsync(id));
        Assert.Equal(0u, await run.QueueCountAsync(run.Queue));
    }

    [Fact]
    public async Task EmptyEnvelopeId_TheClaimThrows_TheDeliveryFails_AndNoMarkerIsWritten()
    {
        var name = $"wolverine-claim-empty-{Guid.NewGuid()}";
        await using var run = await StartAsync();

        // A producer outside this library: Wolverine's RabbitMQ mapper reads the AMQP message-id, here an empty GUID.
        await run.PublishAsync(Guid.Empty, name);
        await Polling.WaitUntil(() => run.QueueCountAsync(run.DeadLetterQueue).GetAwaiter().GetResult() == 1, "the delivery was dead-lettered");
        await run.StopAsync();

        Assert.NotEmpty(run.Recorder.ClaimErrors);
        Assert.All(run.Recorder.ClaimErrors, e => Assert.Equal("messageId", Assert.IsType<ArgumentException>(e).ParamName));
        Assert.Empty(run.Recorder.Claims);
        Assert.Empty(run.Recorder.Handled);
        Assert.Equal(0, await ProductCountAsync(name));
        Assert.Equal(0, await MarkerCountAsync(Guid.Empty));
    }

    private async Task<int> ProductCountAsync(string name)
    {
        await using var db = database.TestDbInDocker.TestDbContextFactory.CreateDbContext();
        return await db.Products.CountAsync(x => x.Name == name);
    }

    private async Task<int> MarkerCountAsync(Guid id)
    {
        await using var db = database.TestDbInDocker.TestDbContextFactory.CreateDbContext();
        return await db.InboxMessages.CountAsync(x => x.MessageId == id && x.ConsumerId == ConsumerId);
    }

    private async Task<Run> StartAsync(int failures = 0)
    {
        var connectionString = database.TestDbInDocker.TestDbContextFactory.ConnectionString;
        var queue = $"wolverine-claim-{Guid.NewGuid():N}";
        var recorder = new Recorder { FailuresLeft = failures };
        var errors = new ErrorLog();
        var host = Host.CreateDefaultBuilder()
            .ConfigureLogging(logging => logging.ClearProviders().SetMinimumLevel(LogLevel.Warning).AddProvider(errors))
            .ConfigureServices(services => services.AddSingleton(recorder)
                .AddDbContext<FirstMicroserviceDbContext>(options => options.UseNpgsql(connectionString)))
            .UseWolverine(options =>
            {
                options.ApplicationAssembly = typeof(WolverineInboxClaimTests).Assembly;
                options.UseRuntimeCompilation();
                options.Discovery.DisableConventionalDiscovery().IncludeType(typeof(WolverineClaimOrderHandler));
                options.Durability.Mode = DurabilityMode.Solo;
                // Eager mode's EfCoreEnvelopeTransaction refuses to run without database-backed message persistence.
                options.PersistMessagesWithPostgresql(connectionString, "wolverine_claim");
                options.UseEntityFrameworkCoreTransactions();
                // Both calls insert their policy at the front of the policy list, so the later call's policy runs first,
                // and each policy inserts its frames at the front of the chain. In this order the middleware policy runs
                // first and AutoApplyTransactions then puts the transaction frame ahead of the claim (finding (a)).
                options.Policies.AutoApplyTransactions();
                options.Policies.AddMiddleware<InboxClaimMiddleware>();
                options.UseRabbitMq(new Uri(rabbit.ConnectionString)).AutoProvision();
                options.ListenToRabbitQueue(queue).DefaultIncomingMessage<WolverineClaimOrder>()
                    .DeadLetterQueueing(new DeadLetterQueue(queue + "-dlq"));
            })
            .Build();
        await host.StartAsync();
        var connection = await rabbit.ConnectAmqp091Async();
        return new Run(host, connection, queue, recorder, errors);
    }

    private sealed class Run(IHost host, IConnection connection, string queue, Recorder recorder, ErrorLog errors) : IAsyncDisposable
    {
        private bool _stopped;
        public string Queue => queue;
        public string DeadLetterQueue => queue + "-dlq";
        public Recorder Recorder => recorder;
        public ErrorLog Errors => errors;

        public async Task PublishAsync(Guid id, string name)
        {
            await using var channel = await connection.CreateChannelAsync();
            var properties = new BasicProperties { MessageId = id.ToString(), ContentType = "application/json" };
            var body = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new WolverineClaimOrder(name)));
            await channel.BasicPublishAsync("", queue, true, properties, body);
        }

        public Task<uint> QueueCountAsync(string name) => RabbitMqWireFormatEndToEndTests.MessageCountAsync(connection, name);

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
            await connection.DisposeAsync();
        }
    }
}
