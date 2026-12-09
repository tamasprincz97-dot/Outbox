using Microsoft.Extensions.ObjectPool;
using Npgsql;
using System.Runtime.CompilerServices;

namespace Princz.Outbox.Persistence.Npgsql;

/// <summary>
/// Rents a connection from the Npgsql pool for each batch and gives it back when the batch ends. Read and save commands are
/// pooled apart from connections and prepared on whichever physical connection a batch gets (once per connection).
/// </summary>
/// <remarks>
/// Built for a data source configured with <see cref="NpgsqlOutboxDataSourceExtensions.UseOutboxDispatchSettings"/>: with
/// <c>No Reset On Close</c> a returned connection skips Npgsql's session reset. The reset adds no round trip, since it rides on
/// the next batch's read, but it made a one-message read 0.1 ms slower on localhost (D1, experiments-2026-11-12-pr10.md).
/// <see cref="NpgsqlLaneOutboxStore"/> keeps its connections open instead; E10 measured no end-to-end read difference on localhost.
/// An empty read returns before its rollback, which then gives the connection back.
/// </remarks>
public sealed class NpgsqlPooledOutboxStore : NpgsqlOutboxStore, IOutboxDispatchSession
{
    // The pool builds commands lazily, so they see Completion as set by the initializer.
    public NpgsqlPooledOutboxStore(NpgsqlDataSource dataSource) : base(dataSource) => _saves = NpgsqlCommandPool.Create(() => NewSave());

    internal NpgsqlPooledOutboxStore(Func<NpgsqlConnection> createTemplate) : base(createTemplate) => _saves = NpgsqlCommandPool.Create(() => NewSave());

    private readonly ObjectPool<NpgsqlOutboxReadCommand> _reads = NpgsqlCommandPool.Create(static () => new NpgsqlOutboxReadCommand());
    private readonly ObjectPool<NpgsqlOutboxSaveCommand> _saves;

    // The store is its own session, so a batch costs no session object.
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    [RuntimeAsyncMethodGeneration(OutboxAsyncLowering.PooledRuntimeAsync)]
    private protected override async ValueTask<(NpgsqlConnection Connection, IOutboxDispatchSession Session)> AcquireAsync(CancellationToken ct) =>
        (await OpenAsync(ct), this);

    NpgsqlOutboxReadCommand IOutboxDispatchSession.RentRead() => _reads.Get();
    void IOutboxDispatchSession.ReturnRead(NpgsqlOutboxReadCommand read) => _reads.Return(read);
    NpgsqlOutboxSaveCommand IOutboxDispatchSession.RentSave() => _saves.Get();
    void IOutboxDispatchSession.ReturnSave(NpgsqlOutboxSaveCommand save) => _saves.Return(save);
    // Npgsql discards a broken connection instead of pooling it.
    ValueTask IOutboxDispatchSession.ReleaseAsync(NpgsqlConnection connection, bool reusable) => connection.DisposeAsync();

    // The next read takes any pooled connection, so it need not wait for this one's rollback.
    private protected override bool EndsEmptyReadsInBackground => true;

    private protected override void DisposeRetained()
    {
        (_reads as IDisposable)?.Dispose();
        (_saves as IDisposable)?.Dispose();
    }
}
