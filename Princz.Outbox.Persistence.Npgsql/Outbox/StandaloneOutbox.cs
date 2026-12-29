using CommunityToolkit.Diagnostics;
using Npgsql;

namespace Princz.Outbox.Persistence.Npgsql;

/// <summary>
/// The one-line call. A subclass supplies the connection of one call; everything else, the classification of errors included, is
/// the same for both registrations, so one retry loop of the caller works with both.
/// </summary>
internal abstract class StandaloneOutbox(NpgsqlOutboxWriter writer) : IStandaloneOutbox
{
    /// <summary>
    /// Opens the connection of one call, outside any transaction. Disposing <c>Lease</c> gives back everything that was opened. An
    /// error to open must leave as Npgsql threw it, and leaves nothing open.
    /// </summary>
    protected abstract ValueTask<(NpgsqlConnection Connection, IAsyncDisposable Lease)> OpenAsync(CancellationToken ct);

    public Task<OutboxPublishReceipt> PublishInNewTransactionAsync<T>(T message, CancellationToken ct = default) where T : notnull =>
        PublishAsync(message, null, null, ct);

    public Task<OutboxPublishReceipt> PublishInNewTransactionAsync<T>(T message, Guid eventId, CancellationToken ct = default)
        where T : notnull => PublishAsync(message, eventId, null, ct);

    public Task<OutboxPublishReceipt> PublishInNewTransactionAsync<T>(T message, OutboxPublishOptions options, CancellationToken ct = default)
        where T : notnull
    {
        ArgumentNullException.ThrowIfNull(options);
        return PublishAsync(message, options.EventId, options, ct);
    }

    // Not async: every mistake that the call can notice is thrown before there is a task.
    private Task<OutboxPublishReceipt> PublishAsync<T>(T message, Guid? eventId, OutboxPublishOptions? options, CancellationToken ct) where T : notnull
    {
        if (message is null) ThrowHelper.ThrowArgumentNullException(nameof(message));
        // The connection would join the scope, so "stored" would not be true before the scope completes.
        if (System.Transactions.Transaction.Current is not null)
            ThrowHelper.ThrowInvalidOperationException("PublishInNewTransactionAsync commits a transaction of its own and does not run "
                + "inside a TransactionScope. Publish in the scope with outbox.For(...), or call this after the scope has ended.");
        var row = writer.SerializeStandalone(message, eventId, options, out var id);
        if (!ct.IsCancellationRequested)
            return StoreAsync(row, id, ct);
        writer.Return(row);
        return Task.FromCanceled<OutboxPublishReceipt>(ct);
    }

    private async Task<OutboxPublishReceipt> StoreAsync(NpgsqlArrayWriteBuffer row, Guid id, CancellationToken ct)
    {
        IAsyncDisposable? lease = null;
        OutboxStoreResult result;
        try
        {
            (var connection, lease) = await OpenAsync(ct);
            result = await writer.StoreStandaloneAsync(connection, row, id, ct);
        }
        finally
        {
            // First, because its command holds the connection.
            writer.Return(row);
            if (lease is not null)
            {
                try { await lease.DisposeAsync(); }
                catch (Exception)
                {
                    // The outcome is known here, or an error is on its way. A failure to give the connection back must hide neither.
                }
            }
        }
        // After both results: an earlier attempt whose answer was lost never woke the dispatcher.
        writer.NotifyCommitted();
        return new(id, result);
    }
}

/// <summary>The one-line call on connections of a data source.</summary>
internal sealed class NpgsqlStandaloneOutbox(NpgsqlDataSource dataSource, NpgsqlOutboxWriter writer) : StandaloneOutbox(writer)
{
    protected override async ValueTask<(NpgsqlConnection Connection, IAsyncDisposable Lease)> OpenAsync(CancellationToken ct)
    {
        var connection = await dataSource.OpenConnectionAsync(ct);
        return (connection, connection);
    }
}
