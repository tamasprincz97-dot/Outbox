using JasperFx.CodeGeneration;
using MassTransit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using Wolverine;
using Wolverine.Postgresql;
using Wolverine.RabbitMQ;
using Wolverine.RDBMS;
using Wolverine.Runtime;
using System.Text.Json;
using EnvelopeBatch = System.Collections.Generic.IReadOnlyList<Wolverine.Envelope>;
using WolverineContext = Wolverine.Runtime.MessageContext;

namespace Outbox.Comparisons;

internal enum WolverineNativeMode
{
    /// <summary>The publish enlists first, so each message is one insert on the caller's transaction. A commit then a flush sends them.</summary>
    Flush,
    /// <summary><see cref="Flush"/> under ServerlessWithOutbox, whose flush is confirmed publishes and then one batched delete.</summary>
    Confirmed,
    /// <summary>Rows stored with no owner, which only its durability agent reads, sends and deletes.</summary>
    Recovery,
    /// <summary>Rows stored with no owner, which one on-demand durability pass reads, sends with confirms and deletes in one statement.</summary>
    Pass,
    /// <summary>The publish of <see cref="Flush"/> with nothing sent.</summary>
    Publish,
    /// <summary>Publishes buffer in the context, and enlisting writes them as one insert on the caller's transaction. Nothing is sent.</summary>
    PublishThenEnlist,
    /// <summary>Its batched store: one UNNEST insert on its own connection, with no caller transaction. Nothing is sent.</summary>
    StoreBatch,
}

/// <summary>Wolverine's own host, routing, serializer and RabbitMQ sender, instead of the storage calls <see cref="WolverineAdapter"/> makes.</summary>
internal sealed class WolverineNativeAdapter(NpgsqlDataSource db, WolverineNativeMode mode, string name, NpgsqlDataSource? storeDb = null) : Adapter(db)
{
    private const int NoOwner = 0;
    private static readonly Uri Destination = new($"rabbitmq://queue/{BrokerComparison.RawQueue}");
    private IHost _host = null!; private IWolverineRuntime _runtime = null!; private IMessageDatabase _store = null!;
    private WolverineContext? _committed;
    public override string Name => name;
    public override bool HasCallerTransaction => mode is not (WolverineNativeMode.StoreBatch or WolverineNativeMode.Recovery or WolverineNativeMode.Pass);
    public override string BrokerBoundary => mode switch
    {
        WolverineNativeMode.Flush => "committed-publish-flushed-unconfirmed-rabbitmq-deleted-and-consumer",
        WolverineNativeMode.Confirmed => "committed-publish-flushed-confirmed-rabbitmq-deleted-and-consumer",
        WolverineNativeMode.Recovery => "stored-rows-polled-read-unconfirmed-rabbitmq-deleted-and-consumer",
        WolverineNativeMode.Pass => "stored-rows-read-confirmed-rabbitmq-deleted-and-consumer",
        _ => throw new NotSupportedException(Name),
    };
    protected override string Table => "wolverine.wolverine_outgoing_envelopes";
    protected override string PayloadSelect => $"select body from {Table} limit 1";
    public override async Task Initialize()
    {
        _host = Host.CreateDefaultBuilder().ConfigureLogging(l => { if (Environment.GetEnvironmentVariable("TMP_LOG") == null) l.ClearProviders(); }).UseWolverine(o =>
        {
            o.PersistMessagesWithPostgresql(storeDb ?? Db, "wolverine");
            o.Durability.Mode = mode is WolverineNativeMode.Confirmed or WolverineNativeMode.Pass ? DurabilityMode.ServerlessWithOutbox : DurabilityMode.Solo;
            // By default a pass leaves rows younger than a minute for the request that may still be sending them. These rows have no such request.
            if (mode == WolverineNativeMode.Pass) o.Durability.OutboxStaleTime = TimeSpan.Zero;
            o.Durability.DurabilityAgentEnabled = mode is WolverineNativeMode.Flush or WolverineNativeMode.Recovery;
            if (mode == WolverineNativeMode.Recovery) { o.Durability.ScheduledJobFirstExecution = TimeSpan.Zero; o.Durability.ScheduledJobPollingTime = BrokerComparison.RecoveryPolling; }
            // There are no handlers to compile, and its runtime compiler is a separate package.
            o.Discovery.DisableConventionalDiscovery(); o.CodeGeneration.TypeLoadMode = TypeLoadMode.Static;
            o.UseSystemTextJsonForSerialization(json => { json.PropertyNamingPolicy = Program.Json.PropertyNamingPolicy; json.PropertyNameCaseInsensitive = Program.Json.PropertyNameCaseInsensitive; json.NumberHandling = Program.Json.NumberHandling; });
            o.UseRabbitMq(new Uri(BrokerComparison.AmqpUri));
            o.PublishMessage<ComparisonMessage>().ToRabbitQueue(BrokerComparison.RawQueue).UseDurableOutbox();
        }).Build();
        _runtime = _host.Services.GetRequiredService<IWolverineRuntime>(); _store = (IMessageDatabase)_runtime.Storage;
        await _store.Admin.MigrateAsync(); await Reset();
        await _host.StartAsync();
    }
    public override async Task Write(ComparisonMessage[] messages, bool commit)
    {
        if (!HasCallerTransaction)
        {
            // This API takes no transaction, so a write that must not commit has nothing to roll back and is not made.
            if (commit) await _store.Outbox.StoreOutgoingAsync((EnvelopeBatch)Rows(messages), mode == WolverineNativeMode.StoreBatch ? 1 : NoOwner);
            return;
        }
        await using var conn = await Db.OpenConnectionAsync(); await using var tx = await conn.BeginTransactionAsync();
        var context = new WolverineContext(_runtime); var enlistment = new DatabaseEnvelopeTransaction(_store, tx);
        if (mode == WolverineNativeMode.PublishThenEnlist) context.EnlistInOutbox(context); else await context.EnlistInOutboxAsync(enlistment);
        foreach (var m in messages) await context.PublishAsync(m);
        if (mode == WolverineNativeMode.PublishThenEnlist) await context.EnlistInOutboxAsync(enlistment);
        if (commit) { await tx.CommitAsync(); _committed = context; }
    }
    private static Envelope[] Rows(ComparisonMessage[] messages)
    {
        var rows = new Envelope[messages.Length];
        for (var i = 0; i < rows.Length; i++) rows[i] = new Envelope { Id = Guid.NewGuid(), Data = JsonSerializer.SerializeToUtf8Bytes(messages[i], Program.Json), MessageType = "comparison.message", ContentType = "application/json", Destination = Destination, SentAt = DateTimeOffset.UtcNow };
        return rows;
    }
    public override async Task Dispatch(IPublishEndpoint publisher, int batchSize, CancellationToken ct)
    {
        if (mode == WolverineNativeMode.Recovery) return;
        if (mode == WolverineNativeMode.Pass)
        {
            var report = await _host.RunDurabilityPassAsync(TimeSpan.FromSeconds(30), ct);
            Program.Assert(report.OutgoingSent == batchSize && report.FailedSteps == 0, $"{Name}: pass sent {report.OutgoingSent} of {batchSize} with {report.FailedSteps} failed steps");
            return;
        }
        await _committed!.FlushOutgoingMessagesAsync().WaitAsync(ct); _committed = null;
    }
    public override async Task Verify(ComparisonMessage[] messages, int expectedCount)
    {
        await base.Verify(messages, expectedCount);
        await using var cmd = Db.CreateCommand($"select count(*) from {Table} where destination = $1"); cmd.Parameters.Add(new NpgsqlParameter<string> { TypedValue = Destination.ToString() });
        Program.Assert((long)(await cmd.ExecuteScalarAsync())! == expectedCount, $"{Name}: routed to another destination");
    }
    public override async ValueTask DisposeAsync()
    {
        if (_host == null) return;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await _host.StopAsync(timeout.Token); _host.Dispose();
    }
}
