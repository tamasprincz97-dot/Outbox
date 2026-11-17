using DotNetCore.CAP;
using DotNetCore.CAP.Internal;
using DotNetCore.CAP.Messages;
using DotNetCore.CAP.Persistence;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Outbox.Comparisons;

/// <summary>
/// DotNetCore.CAP's storage call in the caller's transaction: <c>IDataStorage.StoreMessageAsync</c> into <c>cap.published</c>,
/// with the headers its publisher writes. CAP is never started, so nothing is sent: its publisher sends from memory right
/// after the commit, which has no counterpart in the other rows of the producer lane. Producer lane only.
/// </summary>
internal sealed class CapAdapter(NpgsqlDataSource db) : Adapter(db)
{
    private const string Topic = "comparison.message";
    private ServiceProvider _provider = null!;
    private IDataStorage _storage = null!;
    private ISnowflakeId _ids = null!;

    public override string Name => "CAP";
    protected override string Table => "cap.published";
    protected override string PayloadSelect => $"select \"Content\" from {Table} limit 1";

    public override async Task Initialize()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddCap(cap =>
        {
            cap.UsePostgreSql(postgres => postgres.DataSource = Db);
            // A transport must be configured; it is never connected, because the bootstrapper is not started.
            cap.UseRabbitMQ(rabbit => rabbit.HostName = "localhost");
        });
        _provider = services.BuildServiceProvider();
        await _provider.GetRequiredService<IStorageInitializer>().InitializeAsync(CancellationToken.None);
        _storage = _provider.GetRequiredService<IDataStorage>();
        _ids = _provider.GetRequiredService<ISnowflakeId>();
    }

    public override async Task Write(ComparisonMessage[] messages, bool commit)
    {
        await using var connection = await Db.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        foreach (var message in messages)
        {
            // What CapPublisher puts on a message before it stores it.
            var headers = new Dictionary<string, string?>
            {
                [Headers.MessageId] = _ids.NextId().ToString(),
                [Headers.MessageName] = Topic,
                [Headers.Type] = nameof(ComparisonMessage),
                [Headers.SentTime] = DateTimeOffset.Now.ToString(),
            };
            await _storage.StoreMessageAsync(Topic, new Message(headers, message), transaction);
        }
        if (commit) await transaction.CommitAsync();
        else await transaction.RollbackAsync();
    }

    public override async ValueTask DisposeAsync() => await _provider.DisposeAsync();
}
