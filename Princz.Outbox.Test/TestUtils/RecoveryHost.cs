using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using Princz.Messaging;
using Princz.Messaging.RabbitMq;
using Princz.Outbox.Persistence.Npgsql;

namespace Princz.Outbox.Test.TestUtils;

/// <summary>
/// The host of <c>MessagingRecoveryTests</c>, in the process of the test or in one of its own that the test kills. Two kinds of handler each
/// store a row and publish an event, and a third handler stores a row for the event.
/// </summary>
internal static class RecoveryHost
{
    internal const string Mode = "recovery-host";
    internal const string Ready = "ready", Holding = "holding";
    internal const string Recorded = "recorded", InTransaction = "in transaction", Both = "both";

    /// <summary>For the handler with recorded statements, in groups.</summary>
    [Message("recovery.recorded.v1")]
    public sealed record RecordedWork(Guid Order, int Number, string Note);

    /// <summary>For the handler with a transaction for each message.</summary>
    [Message("recovery.transaction.v1")]
    public sealed record TransactionWork(Guid Order, int Number, string Note);

    [Message("recovery.done.v1")]
    public sealed record WorkDone(Guid Order, string Note);

    /// <summary>What the handlers do besides their work.</summary>
    public sealed class Behaviour
    {
        /// <summary>The kind of handler, or both, that does not return for the message with the number 0, until its token is canceled.</summary>
        public string? Held { get; init; }

        public int DelayMilliseconds { get; init; }

        /// <summary>No handler goes on before this ends.</summary>
        public Task Gate { get; init; } = Task.CompletedTask;

        /// <summary>Called when a handler begins to hold.</summary>
        public Action OnHold { get; init; } = static () => { };

        private int _calls;

        public int Calls => Volatile.Read(ref _calls);

        internal async ValueTask BeginAsync(string kind, int number, CancellationToken ct)
        {
            Interlocked.Increment(ref _calls);
            await Gate.WaitAsync(ct);
            if (number == 0 && (Held == kind || Held == Both))
            {
                OnHold();
                await Task.Delay(Timeout.Infinite, ct);
            }
            if (DelayMilliseconds > 0) await Task.Delay(DelayMilliseconds, ct);
        }
    }

    public sealed class RecordWork(Behaviour behaviour) : IHandle<RecordedWork>
    {
        public async ValueTask HandleAsync(RecordedWork message, MessageContext context, CancellationToken ct)
        {
            await behaviour.BeginAsync(Recorded, message.Number, ct);
            context.Execute($"INSERT INTO recovery_effects (message_id, order_id, what) VALUES ({context.MessageId}, {message.Order}, 'work')");
            context.Publish(new WorkDone(message.Order, message.Note));
        }
    }

    public sealed class TransactWork(Behaviour behaviour) : IHandleInTransaction<TransactionWork>
    {
        public async ValueTask HandleAsync(TransactionWork message, TransactionContext context, CancellationToken ct)
        {
            await behaviour.BeginAsync(InTransaction, message.Number, ct);
            await using var insert = new NpgsqlCommand("INSERT INTO recovery_effects (message_id, order_id, what) VALUES ($1, $2, 'work')", context.Connection, context.Transaction)
            {
                Parameters = { new NpgsqlParameter<Guid> { TypedValue = context.MessageId }, new NpgsqlParameter<Guid> { TypedValue = message.Order } },
            };
            await insert.ExecuteNonQueryAsync(ct);
            context.Publish(new WorkDone(message.Order, message.Note));
        }
    }

    public sealed class FinishWork : IHandle<WorkDone>
    {
        public ValueTask HandleAsync(WorkDone message, MessageContext context, CancellationToken ct)
        {
            context.Execute($"INSERT INTO recovery_effects (message_id, order_id, what) VALUES ({context.MessageId}, {message.Order}, 'done')");
            return ValueTask.CompletedTask;
        }
    }

    internal static IHost Create(string broker, string database, string service, Behaviour behaviour, bool receives = true)
    {
        var builder = Host.CreateEmptyApplicationBuilder(new() { EnvironmentName = Environments.Development });
        builder.Services.AddLogging();
        builder.Services.AddSingleton(behaviour);
        builder.Services.AddTestSchema().AddOutboxStorageLayout(TestLayout.Current);
        // More tries than the longest outage of the tests needs: an event must not become a dead letter of the outbox.
        builder.Services.Configure<OutboxOptions>(options => options.RetryIntervals = [.. Enumerable.Repeat(TimeSpan.FromMilliseconds(500), 400)]);
        builder.Services.AddMessaging(m =>
        {
            m.ForService(service).UseNpgsql(database).UseRabbitMq(new Uri(broker), options => options.ReconnectMinimum = TimeSpan.FromMilliseconds(50));
            if (receives) m.AddHandler<RecordWork>().AddHandler<TransactWork>().AddHandler<FinishWork>();
            else m.AddMessage<RecordedWork>().AddMessage<TransactionWork>().AddMessage<WorkDone>();
        });
        return builder.Build();
    }

    /// <summary>Runs until it is killed, or until nobody reads its output any more.</summary>
    internal static async Task<int> RunAsync(string broker, string database, string service, string held)
    {
        var gate = new Lock();
        var ready = false;
        var holding = false;
        using var host = Create(broker, database, service, new Behaviour
        {
            Held = held,
            OnHold = () =>
            {
                lock (gate)
                {
                    if (ready) Console.Out.WriteLine(Holding);
                    else holding = true;
                }
            },
        });
        await host.StartAsync();
        lock (gate)
        {
            Console.Out.WriteLine(Ready);
            if (holding) Console.Out.WriteLine(Holding);
            ready = true;
        }
        // The parent's end closes the input, so no child outlives it.
        await Console.In.ReadToEndAsync();
        return 0;
    }
}
