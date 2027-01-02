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

    /// <summary>The kind of the handler that fails, and the word its process says at each of its calls. The word ends the arguments of a child.</summary>
    internal const string Fragile = "fragile", Failing = "failing";

    /// <summary>The queues of the handler that fails and of the one that hears its faults.</summary>
    internal const string FailQueue = "fail-work", HearQueue = "hear-fault";

    /// <summary>For the handler with recorded statements, in groups.</summary>
    [Message("recovery.recorded.v1")]
    public sealed record RecordedWork(Guid Order, int Number, string Note);

    /// <summary>For the handler with a transaction for each message.</summary>
    [Message("recovery.transaction.v1")]
    public sealed record TransactionWork(Guid Order, int Number, string Note);

    [Message("recovery.done.v1")]
    public sealed record WorkDone(Guid Order, string Note);

    /// <summary>Its handler fails, so the message ends as a dead letter, with a fault when the host publishes them.</summary>
    [Message("recovery.fragile.v1")]
    public sealed record FragileWork(Guid Order, int Number);

    /// <summary>What the handlers do besides their work.</summary>
    public sealed class Behaviour
    {
        /// <summary>The kind of handler, or both, that does not return for the message with the number 0, until its token is canceled.</summary>
        public string? Held { get; init; }

        /// <summary>The call, over all handlers, from which the held message holds. Before it the handler goes on, so it can fail once first.</summary>
        public int HoldFromCall { get; init; } = 1;

        public int DelayMilliseconds { get; init; }

        /// <summary>Each call of a handler, with its kind.</summary>
        public Action<string> Report { get; init; } = static _ => { };

        /// <summary>No handler goes on before this ends.</summary>
        public Task Gate { get; init; } = Task.CompletedTask;

        /// <summary>Called when a handler begins to hold.</summary>
        public Action OnHold { get; init; } = static () => { };

        private int _calls;

        public int Calls => Volatile.Read(ref _calls);

        internal async ValueTask BeginAsync(string kind, int number, CancellationToken ct)
        {
            var call = Interlocked.Increment(ref _calls);
            Report(kind);
            await Gate.WaitAsync(ct);
            if (number == 0 && call >= HoldFromCall && (Held == kind || Held == Both))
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

    public sealed class FailWork(Behaviour behaviour) : IHandle<FragileWork>
    {
        public async ValueTask HandleAsync(FragileWork message, MessageContext context, CancellationToken ct)
        {
            await behaviour.BeginAsync(Fragile, message.Number, ct);
            throw new FormatException("It fails.");
        }
    }

    /// <summary>A row for each fault. Its marker keeps a second copy of one fault, which has one message id, from making a second row.</summary>
    public sealed class HearFault : IHandle<Faulted<FragileWork>>
    {
        public ValueTask HandleAsync(Faulted<FragileWork> message, MessageContext context, CancellationToken ct)
        {
            context.Execute($"INSERT INTO recovery_effects (message_id, order_id, what) VALUES ({context.MessageId}, {message.FaultedMessageId}, 'fault')");
            return ValueTask.CompletedTask;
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

    /// <param name="faults">
    /// How often the handler that fails may fail: the host publishes faults, with one handler for them, and gives the message that many
    /// attempts. Null, the default: no handler fails and the host only knows the message.
    /// </param>
    internal static IHost Create(string broker, string database, string service, Behaviour behaviour, bool receives = true, int? faults = null)
    {
        var builder = Host.CreateEmptyApplicationBuilder(new() { EnvironmentName = Environments.Development });
        builder.Services.AddLogging();
        builder.Services.AddSingleton(behaviour);
        builder.Services.AddTestSchema().AddOutboxStorageLayout(TestLayout.Current);
        // More tries than the longest outage of the tests needs: an event must not become a dead letter of the outbox.
        builder.Services.Configure<OutboxOptions>(options => options.RetryIntervals = [.. Enumerable.Repeat(TimeSpan.FromMilliseconds(500), 400)]);
        builder.Services.AddMessaging(m =>
        {
            m.ForService(service).UseNpgsql(database).UseRabbitMq(new Uri(broker), options =>
            {
                options.ReconnectMinimum = TimeSpan.FromMilliseconds(50);
                if (faults is { } attempts) options.DeliveryLimit = attempts;
            });
            if (receives) m.AddHandler<RecordWork>().AddHandler<TransactWork>().AddHandler<FinishWork>();
            else m.AddMessage<RecordedWork>().AddMessage<TransactionWork>().AddMessage<WorkDone>();
            if (faults is null) m.AddMessage<FragileWork>();
            else
            {
                if (!receives) throw new ArgumentException("A host with faults handles them.", nameof(faults));
                m.PublishFaults().AddHandler<FailWork>().AddHandler<HearFault>();
            }
        });
        return builder.Build();
    }

    /// <summary>Runs until it is killed, or until nobody reads its output any more.</summary>
    internal static async Task<int> RunAsync(string broker, string database, string service, string held, int? faults = null)
    {
        var gate = new Lock();
        var ready = false;
        var holding = false;
        using var host = Create(broker, database, service, new Behaviour
        {
            Held = held,
            // With faults the handler that fails holds its last attempt, after one failure.
            HoldFromCall = faults is null ? 1 : 2,
            OnHold = () =>
            {
                lock (gate)
                {
                    if (ready) Console.Out.WriteLine(Holding);
                    else holding = true;
                }
            },
            // A handler holds after its call began, so a holder says the word of the call first and then that it holds.
            Report = kind =>
            {
                if (kind != Fragile) return;
                lock (gate) if (ready) Console.Out.WriteLine(Failing);
            },
        }, faults: faults);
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
