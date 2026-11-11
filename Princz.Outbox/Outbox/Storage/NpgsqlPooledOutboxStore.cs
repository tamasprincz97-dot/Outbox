using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.ObjectPool;
using Npgsql;
using System.Runtime.CompilerServices;
using Princz.Outbox.Utils;

namespace Princz.Outbox.Outbox.Storage;

/// <summary>
/// Rents a connection from the Npgsql pool for each batch and gives it back when the batch ends. Read and save commands are
/// pooled apart from connections and prepared on whichever physical connection a batch gets (once per connection).
/// </summary>
/// <remarks>
/// Built for a data source configured with <see cref="NpgsqlOutboxDataSourceExtensions.UseOutboxDispatchSettings"/>: with
/// <c>No Reset On Close</c> a returned connection skips Npgsql's session reset, which otherwise costs every batch a round trip.
/// <see cref="NpgsqlLaneOutboxStore"/> keeps its connections open instead; E10 measured no end-to-end read difference on localhost.
/// </remarks>
public sealed class NpgsqlPooledOutboxStore : NpgsqlOutboxStore, IOutboxDispatchSession
{
    // The pool builds commands lazily, so they see Completion as set by the initializer.
    public NpgsqlPooledOutboxStore(NpgsqlDataSource dataSource) : base(dataSource) => _saves = NpgsqlCommandPool.Create(NewSave);

    internal NpgsqlPooledOutboxStore(Func<DbContext> createContext) : base(createContext) => _saves = NpgsqlCommandPool.Create(NewSave);

    private readonly ObjectPool<NpgsqlOutboxReadCommand> _reads = NpgsqlCommandPool.Create(static () => new NpgsqlOutboxReadCommand());
    private readonly ObjectPool<NpgsqlOutboxSaveCommand> _saves;

    // The store is its own session, so a batch costs no session object.
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private protected override async ValueTask<(NpgsqlConnection Connection, IOutboxDispatchSession Session)> AcquireAsync(CancellationToken ct) =>
        (await OpenAsync(ct), this);

    NpgsqlOutboxReadCommand IOutboxDispatchSession.RentRead() => _reads.Get();
    void IOutboxDispatchSession.ReturnRead(NpgsqlOutboxReadCommand read) => _reads.Return(read);
    NpgsqlOutboxSaveCommand IOutboxDispatchSession.RentSave() => _saves.Get();
    void IOutboxDispatchSession.ReturnSave(NpgsqlOutboxSaveCommand save) => _saves.Return(save);
    // Npgsql discards a broken connection instead of pooling it.
    ValueTask IOutboxDispatchSession.ReleaseAsync(NpgsqlConnection connection, bool reusable) => connection.DisposeAsync();

    private protected override void DisposeRetained()
    {
        (_reads as IDisposable)?.Dispose();
        (_saves as IDisposable)?.Dispose();
    }
}
