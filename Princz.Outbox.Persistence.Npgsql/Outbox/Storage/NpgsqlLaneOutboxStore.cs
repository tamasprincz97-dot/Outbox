using System.Data;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Npgsql;

namespace Princz.Outbox.Persistence.Npgsql;

/// <summary>
/// Keeps open connections, one per dispatch lane, each with its own read and save commands prepared once on it. A batch
/// takes an idle lane (or opens a new one when none is idle) and gives it back when it is disposed, so a warm batch opens
/// no connection, sends no session reset and prepares nothing. E10 measured no end-to-end read difference against
/// <see cref="NpgsqlPooledOutboxStore"/> on localhost.
/// </summary>
/// <remarks>
/// Commands never move to another connection: Npgsql keeps prepared statements per physical connection. At most
/// <c>lanes</c> idle lanes are kept (the helpers pass <see cref="OutboxOptions.ConcurrentBatches"/> + 1, one for the
/// retry lane; pass the same when building the store by hand); a lane returned beyond that, or
/// whose connection is no longer open, or whose read or save failed midway, is returned to the data source's pool instead.
/// The held connections count against the data source's pool for as long as the store lives.
/// <para>
/// Npgsql only notices a dead socket when it next uses it, so after a server restart, a failover or an idle drop by a
/// firewall, the first batch on a dead lane fails. Its broken connection then drops every idle lane, so the following
/// batches open fresh connections instead of each failing on another dead lane. Lanes are never pruned and <c>Connection Lifetime</c> does
/// not apply to them, so set <c>Keepalive</c> on the data source;
/// <see cref="NpgsqlOutboxDataSourceExtensions.UseOutboxDispatchSettings"/> with <see cref="OutboxDispatchConnections.Lanes"/>
/// does that and keeps <c>Minimum Pool Size</c> at 0, so no warm pooled connections sit idle beside the held lanes.
/// </para>
/// </remarks>
public sealed class NpgsqlLaneOutboxStore : NpgsqlOutboxStore
{
    // Bounded, so a write fails once the idle limit is reached and the returning lane is dropped.
    private readonly Channel<Lane> _idle;

    public NpgsqlLaneOutboxStore(NpgsqlDataSource dataSource, int lanes) : base(dataSource) => _idle = CreateIdle(lanes);

    internal NpgsqlLaneOutboxStore(Func<NpgsqlConnection> createTemplate, int lanes) : base(createTemplate) => _idle = CreateIdle(lanes);

    private static Channel<Lane> CreateIdle(int lanes)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(lanes);
        return Channel.CreateBounded<Lane>(lanes);
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    [RuntimeAsyncMethodGeneration(OutboxAsyncLowering.PooledRuntimeAsync)]
    private protected override async ValueTask<(NpgsqlConnection Connection, IOutboxDispatchSession Session)> AcquireAsync(CancellationToken ct)
    {
        while (_idle.Reader.TryRead(out var idle))
        {
            if (idle.IsUsable) return (idle.Connection, idle);
            // Broken while idle (a restart, a terminated backend): the next lane or a fresh one takes over.
            idle.Dispose();
        }
        var lane = new Lane(this, await OpenAsync(ct));
        return (lane.Connection, lane);
    }

    private void Return(Lane lane)
    {
        if (!lane.IsOpen)
        {
            // Its connection broke. A restart or failover breaks every idle lane too, and each would fail a batch of its
            // own before being found out, so drop them all now and let the next batches open fresh ones. After a single
            // killed backend this also drops healthy lanes; reopening one costs a connect and a prepare.
            // A disposed lane goes back to the data source's pool, which would hand the dead socket out again; clearing the
            // pool first makes those connections close on return (and closes its idle ones, dead too after a restart).
            NpgsqlConnection.ClearPool(lane.Connection);
            lane.Dispose();
            while (_idle.Reader.TryRead(out var idle)) idle.Dispose();
            return;
        }
        // TryWrite fails when the idle limit is reached or the store is disposed (the channel is completed).
        if (!lane.IsUsable || !_idle.Writer.TryWrite(lane)) lane.Dispose();
    }

    /// <summary>Drops the idle lanes. A lane still held by a batch is dropped when that batch is disposed.</summary>
    private protected override void DisposeRetained()
    {
        _idle.Writer.TryComplete();
        while (_idle.Reader.TryRead(out var lane)) lane.Dispose();
    }

    private sealed class Lane(NpgsqlLaneOutboxStore store, NpgsqlConnection connection) : IOutboxDispatchSession, IDisposable
    {
        private readonly NpgsqlOutboxReadCommand _read = new();
        private NpgsqlOutboxSaveCommand _save = store.NewSave(keepConnection: true);
        private bool _reusable = true;

        internal NpgsqlConnection Connection => connection;
        internal bool IsOpen => connection.FullState == ConnectionState.Open;
        internal bool IsUsable => _reusable && IsOpen;

        // Rebinding to the same connection keeps the commands prepared, so EnsurePreparedAsync sends nothing after the first batch.
        public NpgsqlOutboxReadCommand RentRead() => _read;
        // The read command keeps no growing state, so its reset always succeeds.
        public void ReturnRead(NpgsqlOutboxReadCommand read) => read.TryReset();
        public NpgsqlOutboxSaveCommand RentSave() => _save;

        public void ReturnSave(NpgsqlOutboxSaveCommand save)
        {
            if (save.TryReset()) return;
            // Its value lists grew past the retained size: replace the command, not the lane. The new one finds the statement
            // already prepared on this connection by its SQL text.
            save.Dispose();
            _save = store.NewSave(keepConnection: true);
        }

#pragma warning disable S927 // The interface's name is taken: the lane's own connection is the primary-constructor parameter.
        public ValueTask ReleaseAsync(NpgsqlConnection _, bool reusable)
#pragma warning restore S927
        {
            _reusable &= reusable;
            store.Return(this);
            return ValueTask.CompletedTask;
        }

        public void Dispose()
        {
            _read.Dispose();
            _save.Dispose();
            connection.Dispose();
        }
    }
}
