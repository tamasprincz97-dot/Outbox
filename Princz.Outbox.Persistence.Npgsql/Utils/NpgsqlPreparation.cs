using Npgsql;

namespace Princz.Outbox.Persistence.Npgsql;

/// <summary>
/// Explicit preparation, kept apart from command pooling (<see cref="NpgsqlCommandPool"/>). Npgsql stores prepared statements
/// on the physical connection, keyed by SQL text, for that connection's whole life; closing a pooled connection keeps them.
/// A command reads as unprepared on any physical connection it was not prepared on, so preparing it there either finds that
/// connection's statement (no round trip) or creates it (one round trip, once per connection and statement).
/// </summary>
/// <remarks>
/// A prepared <see cref="NpgsqlBatchCommand"/> keeps its statement name and executes it on the next connection, which fails
/// with 26000 even after preparing again (Npgsql 10.0.3, pinned by NpgsqlCommandReuseTests). Setting its CommandText again
/// drops that statement, so a pooled batch moves when its commands' texts are reassigned before it is prepared on the new
/// connection (NpgsqlBatchResetTests); <see cref="NpgsqlOutboxSaveCommand"/> does that.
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

    /// <summary>Attaches a pooled batch to the connection and transaction of the work it runs in.</summary>
    internal static NpgsqlBatch Bind(this NpgsqlBatch batch, NpgsqlConnection connection, NpgsqlTransaction? transaction)
    {
        batch.Connection = connection;
        batch.Transaction = transaction;
        return batch;
    }

    /// <summary>
    /// Makes Npgsql measure the lists of a pooled command again. It measures every parameter before it sends the first, and forgets
    /// the size of each one it has sent: after a connection that was lost in between, the rest would send the next caller's lists
    /// with the old sizes, so a healthy command would fail or lose rows (Npgsql 10.0.3, NpgsqlPooledListParameterTests).
    /// </summary>
    internal static void MeasureListsAgain(this NpgsqlParameterCollection parameters)
    {
        for (var i = 0; i < parameters.Count; i++)
        {
            // Assigning a value drops its size. A scalar is assigned for every use anyway, and reading it here would box it.
            var parameter = parameters[i];
#pragma warning disable S1656 // Deliberate: the setter is what drops the size.
            if (parameter is not (NpgsqlParameter<int> or NpgsqlParameter<short> or NpgsqlParameter<Guid>)) parameter.Value = parameter.Value;
#pragma warning restore S1656
        }
    }

    /// <summary>Detaches a pooled command so it holds no connection while it waits in the pool.</summary>
    internal static void Unbind(this NpgsqlCommand command)
    {
        command.Transaction = null;
        command.Connection = null;
    }

    /// <summary>Detaches a pooled batch so it holds no connection while it waits in the pool.</summary>
    internal static void Unbind(this NpgsqlBatch batch)
    {
        batch.Transaction = null;
        batch.Connection = null;
    }
}
