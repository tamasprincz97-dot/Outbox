using CommunityToolkit.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Princz.Outbox.Persistence.EFCore;

/// <summary>What the Npgsql stores need from a host that has a DbContext factory and no data source.</summary>
internal static class EFCoreOutboxStores
{
    /// <summary>
    /// The store's source of the unopened connection each batch clones. Connections are cloned from a context of the
    /// singleton factory, so one store serves concurrent batches. Factory-created contexts keep their provider
    /// configuration; business contexts are never enlisted.
    /// </summary>
    internal static Func<NpgsqlConnection> ConnectionTemplate(Func<DbContext> createContext) => () =>
    {
        // A clone keeps the context's data source and credentials, so a batch holds only a connection, not a whole
        // context. The store asks once, before any context opens the connection, so its connection string still
        // carries its password.
        using var context = createContext();
        var original = context.Database.GetDbConnection() as NpgsqlConnection
            ?? ThrowHelper.ThrowNotSupportedException<NpgsqlConnection>("The outbox store requires a PostgreSQL DbContext.");
        return (NpgsqlConnection)((ICloneable)original).Clone();
    };
}
