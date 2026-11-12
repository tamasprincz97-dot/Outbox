using Npgsql;

namespace Princz.Outbox.Persistence.Npgsql;

/// <summary>
/// Explicit preparation, kept apart from command pooling (<see cref="NpgsqlCommandPool"/>). Npgsql stores prepared statements
/// on the physical connection, keyed by SQL text, for that connection's whole life; closing a pooled connection keeps them.
/// A command reads as unprepared on any physical connection it was not prepared on, so preparing it there either finds that
/// connection's statement (no round trip) or creates it (one round trip, once per connection and statement).
/// </summary>
/// <remarks>
/// Only <see cref="NpgsqlCommand"/> may move between connections. A prepared <see cref="NpgsqlBatchCommand"/> keeps its
/// statement name and executes it on the next connection, which fails with 26000 even after preparing again (Npgsql 10.0.3,
/// pinned by NpgsqlCommandReuseTests). Pooled statements that must share one round trip are therefore one multi-statement
/// command with named parameters, never a pooled batch.
/// </remarks>
internal static class NpgsqlPreparation
{
    internal static Task EnsurePreparedAsync(this NpgsqlCommand command, CancellationToken ct) =>
        command.IsPrepared ? Task.CompletedTask : command.PrepareAsync(ct);

    /// <summary>Attaches a pooled command to the connection and transaction of the work it runs in.</summary>
    internal static NpgsqlCommand Bind(this NpgsqlCommand command, NpgsqlConnection connection, NpgsqlTransaction? transaction)
    {
        command.Connection = connection;
        command.Transaction = transaction;
        return command;
    }

    /// <summary>Detaches a pooled command so it holds no connection while it waits in the pool.</summary>
    internal static void Unbind(this NpgsqlCommand command)
    {
        command.Transaction = null;
        command.Connection = null;
    }
}
