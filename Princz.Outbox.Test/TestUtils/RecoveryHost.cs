using System.Collections.Concurrent;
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
    internal const string Mode = "recovery-host", Faults = "faults";
    internal const string Ready = "ready", Holding = "holding";
    internal const string Recorded = "recorded", InTransaction = "in transaction", Both = "both";

    /// <summary>The kind of the handler that fails, and the word its process says at each of its calls.</summary>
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

        public int DelayMilliseconds { get; init; }

        /// <summary>Each call of a handler, with its kind.</summary>
        public Action<string> Report { get; init; } = static _ => { };

        /// <summary>No handler goes on before this ends.</summary>
        public Task Gate { get; init; } = Task.CompletedTask;

        /// <summary>Called when a handler begins to hold.</summary>
        public Action OnHold { get; init; } = static () => { };

        /// <summary>The first delivery of each message with a number below this fails, of the held kind if one is named.</summary>
        public int FailsOnce { get; init; }

        /// <summary>The message with the number 0 fails each time.</summary>
        public bool FailsAlways { get; init; }

        /// <summary>The handler goes on with a message that has failed once only when this ends.</summary>
        public Task SecondGate { get; init; } = Task.CompletedTask;

        private readonly ConcurrentDictionary<Guid, int> _runs = new();

        /// <summary>How often the handler ran for an order.</summary>
        public int RunsOf(Guid order) => _runs.GetValueOrDefault(order);

        private int _calls;

        public int Calls => Volatile.Read(ref _calls);

        internal async ValueTask BeginAsync(string kind, Guid order, int number, CancellationToken ct)
        {
            Interlocked.Increment(ref _calls);
            Report(kind);
            var run = _runs.AddOrUpdate(order, 1, static (_, before) => before + 1);
            await Gate.WaitAsync(ct);
            if (run == 1 && number < FailsOnce && (string.IsNullOrEmpty(Held) || Held == Both || Held == kind)) throw new FormatException("The first delivery fails.");
            if (run > 1) await SecondGate.WaitAsync(ct);
            if (number == 0 && FailsAlways) throw new FormatException("It always fails.");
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
            await behaviour.BeginAsync(Recorded, message.Order, message.Number, ct);
            context.Execute($"INSERT INTO recovery_effects (message_id, order_id, what) VALUES ({context.MessageId}, {message.Order}, 'work')");
            context.Publish(new WorkDone(message.Order, message.Note));
        }
    }

    public sealed class TransactWork(Behaviour behaviour) : IHandleInTransaction<TransactionWork>
    {
        public async ValueTask HandleAsync(TransactionWork message, TransactionContext context, CancellationToken ct)
        {
            await behaviour.BeginAsync(InTransaction, message.Order, message.Number, ct);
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
            await behaviour.BeginAsync(Fragile, message.Order, message.Number, ct);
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

    /// <summary>Hears of every message that became a dead letter.</summary>
    public sealed class NoteFault : IHandle<Faulted<RecordedWork>>, IHandle<Faulted<TransactionWork>>
    {
        public ValueTask HandleAsync(Faulted<RecordedWork> message, MessageContext context, CancellationToken ct) => Note(context, message.Message!.Order, message.Reason);

        public ValueTask HandleAsync(Faulted<TransactionWork> message, MessageContext context, CancellationToken ct) => Note(context, message.Message!.Order, message.Reason);

        private static ValueTask Note(MessageContext context, Guid order, FaultReason reason)
        {
            context.Execute($"INSERT INTO recovery_effects (message_id, order_id, what) VALUES ({context.MessageId}, {order}, {"fault " + reason})");
            return ValueTask.CompletedTask;
        }
    }

    /// <param name="faults">The service publishes faults and hears them, and a message has two attempts.</param>
    internal static IHost Create(string broker, string database, string service, Behaviour behaviour, bool receives = true, bool faults = false)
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
                if (faults) options.DeliveryLimit = 1;
            });
            if (faults) m.PublishFaults().AddHandler<NoteFault>().AddHandler<FailWork>().AddHandler<HearFault>();
            else m.AddMessage<FragileWork>();
            if (receives) m.AddHandler<RecordWork>().AddHandler<TransactWork>().AddHandler<FinishWork>();
            else m.AddMessage<RecordedWork>().AddMessage<TransactionWork>().AddMessage<WorkDone>();
        });
        return builder.Build();
    }

    /// <summary>Runs until it is killed, or until nobody reads its output any more.</summary>
    internal static async Task<int> RunAsync(string broker, string database, string service, string held, bool faults = false)
    {
        var gate = new Lock();
        var ready = false;
        var holding = 0;
        using var host = Create(broker, database, service, new Behaviour
        {
            Held = held,
            // So it is held in its last attempt.
            FailsOnce = faults && held.Length > 0 ? 1 : 0,
            OnHold = () =>
            {
                lock (gate)
                {
                    if (ready) Console.Out.WriteLine(Holding);
                    else holding++;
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
            for (; holding > 0; holding--) Console.Out.WriteLine(Holding);
            ready = true;
        }
        // The parent's end closes the input, so no child outlives it.
        await Console.In.ReadToEndAsync();
        return 0;
    }
}
