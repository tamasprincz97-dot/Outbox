using CommunityToolkit.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Princz.Outbox.Persistence.Npgsql;

namespace Princz.Outbox.Persistence.EFCore;

/// <summary>
/// The one-line call on the connection of a <typeparamref name="TContext"/> from a new scope for each call. The context only
/// lends its connection: nothing is tracked or saved on it.
/// </summary>
internal sealed class EFCoreStandaloneOutbox<TContext>(IServiceScopeFactory scopes, NpgsqlOutboxWriter writer) : StandaloneOutbox(writer)
    where TContext : DbContext, IOutboxDbContext
{
    protected override async ValueTask<(NpgsqlConnection Connection, IAsyncDisposable Lease)> OpenAsync(CancellationToken ct)
    {
        var lease = new Lease(scopes.CreateAsyncScope());
        try
        {
            return (await lease.OpenAsync(ct), lease);
        }
        catch
        {
            // The error to open is the one that the caller must see.
            try { await lease.DisposeAsync(); }
            catch (Exception) { }
            throw;
        }
    }

    /// <summary>
    /// The context of <paramref name="services"/>: the registered one, which the scope disposes, or one of a factory, which the
    /// caller disposes, for an application that registers only a factory of its own.
    /// </summary>
    internal static (TContext Context, bool Owned) Context(IServiceProvider services) =>
        services.GetService<TContext>() is { } context ? (context, false)
        : (services.GetRequiredService<IDbContextFactory<TContext>>().CreateDbContext(), true);

    /// <summary>The table layout and schema of the model. Read once, when the service is built; the connection is not opened.</summary>
    internal static OutboxLayoutSql Sql(IServiceProvider services)
    {
        var scope = services.CreateAsyncScope();
        try
        {
            var (context, owned) = Context(scope.ServiceProvider);
            using (owned ? context : null)
                return EFCoreOutboxServiceCollectionExtensions.RegisteredSql(services, context);
        }
        // The container builds a service without a task. A scope with only synchronous services has ended here already.
        finally { scope.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
    }

    /// <summary>What the start check compares with the outbox that the host dispatches. It passes a scope of its own.</summary>
    internal static (NpgsqlConnection, OutboxLayoutSql)? Target(IServiceProvider scoped)
    {
        var (context, owned) = Context(scoped);
        using (owned ? context : null)
        {
            return context.Database.GetDbConnection() is NpgsqlConnection connection
                ? ((NpgsqlConnection)((ICloneable)connection).Clone(), OutboxModelLayout.SqlOf(context))
                : null;
        }
    }

    private sealed class Lease(AsyncServiceScope scope) : IAsyncDisposable
    {
        private TContext? _owned;
        private IRelationalConnection? _opened;

        internal async ValueTask<NpgsqlConnection> OpenAsync(CancellationToken ct)
        {
            var (context, owned) = Context(scope.ServiceProvider);
            if (owned) _owned = context;
            var connection = context.Database.GetDbConnection() as NpgsqlConnection
                ?? ThrowHelper.ThrowNotSupportedException<NpgsqlConnection>($"{typeof(TContext).Name} has no Npgsql connection.");
            // An open connection belongs to the application, which can have a transaction on it: "stored" would not be true then.
            if (connection.State != System.Data.ConnectionState.Closed)
                ThrowHelper.ThrowInvalidOperationException($"A new {typeof(TContext).Name} came with an open connection, so "
                    + "PublishInNewTransactionAsync cannot commit a transaction of its own on it. Nothing was stored.");
            // Not Database.OpenConnectionAsync, whose execution strategy wraps the error of Npgsql. The connection interceptors of
            // the application run here too.
            var relational = context.GetService<IRelationalConnection>();
            await relational.OpenAsync(ct);
            _opened = relational;
            return connection;
        }

        public async ValueTask DisposeAsync()
        {
            // Each step runs also when the one before it throws.
            try { if (_opened is not null) await _opened.CloseAsync(); }
            finally
            {
                try { if (_owned is not null) await _owned.DisposeAsync(); }
                finally { await scope.DisposeAsync(); }
            }
        }
    }
}
