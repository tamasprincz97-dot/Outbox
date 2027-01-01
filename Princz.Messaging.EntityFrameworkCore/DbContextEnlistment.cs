using CommunityToolkit.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Princz.Outbox.Persistence.EFCore;

namespace Princz.Messaging.EntityFrameworkCore;

/// <summary>Puts <typeparamref name="TContext"/> on the connection and into the transaction of a message.</summary>
internal sealed class DbContextEnlistment<TContext> : TransactionEnlistment where TContext : DbContext
{
    // The same for every instance, because it comes from the options.
    private bool? _retries;

    internal override Type Service => typeof(TContext);

    internal override void Check(IServiceProvider scoped, NpgsqlDataSource source)
    {
        var context = scoped.GetService<TContext>()
            ?? ThrowHelper.ThrowInvalidOperationException<TContext>($"{typeof(TContext)} is not registered. Call services.AddDbContextPool<{typeof(TContext).Name}>(…) or AddDbContext.");
        // The runtime would save one instance, and a repository would change another.
        if (!ReferenceEquals(context, scoped.GetService<TContext>()))
            ThrowHelper.ThrowInvalidOperationException($"{typeof(TContext)} must be registered as scoped, so that a handler and its services share one instance.");
        if (!context.Database.IsNpgsql())
            ThrowHelper.ThrowInvalidOperationException($"{typeof(TContext)} uses {context.Database.ProviderName}. It must use PostgreSQL over Npgsql, to be in the transaction of a message.");
        // The host can differ for good reasons, such as a pooler in front of one of them.
        var (own, messaging) = (DatabaseOf(context.Database.GetConnectionString()), DatabaseOf(source.ConnectionString));
        if (own is not null && messaging is not null && own != messaging)
            ThrowHelper.ThrowInvalidOperationException($"{typeof(TContext)} has the database '{own}', and the messaging library has '{messaging}'. A transaction cannot hold both, so a handler would write to the wrong one. Use one database.");
        // A model that EF refuses must fail the start, and not each message.
        _ = context.Model;
    }

    private static string? DatabaseOf(string? connectionString) =>
        string.IsNullOrEmpty(connectionString) ? null : new NpgsqlConnectionStringBuilder(connectionString) is var settings ? settings.Database ?? settings.Username : null;

    internal override Enlisted Enlist(IServiceProvider scoped, NpgsqlConnection connection, NpgsqlTransaction transaction)
    {
        var context = scoped.GetRequiredService<TContext>();
        var enlisted = new EnlistedContext(context, transaction, _retries ??= context.Database.CreateExecutionStrategy().RetriesOnFailure);
        enlisted.Begin(connection);
        return enlisted;
    }
}

internal sealed class EnlistedContext(DbContext context, NpgsqlTransaction transaction, bool retries) : Enlisted
{
    private readonly string? _connectionString = context.Database.GetConnectionString();

    internal override object Service => context;

    internal void Begin(NpgsqlConnection connection)
    {
        if (retries) NoRetries.Begin(context);
        var database = context.Database;
        // EF forgets it with the connection.
        var timeout = database.GetCommandTimeout();
        database.SetDbConnection(connection, contextOwnsConnection: false);
        try
        {
            database.SetCommandTimeout(timeout);
            database.UseTransaction(transaction);
        }
        catch
        {
            End();
            throw;
        }
    }

    internal override ValueTask SaveAsync(CancellationToken ct)
    {
        // The handler can have asked for the context in a method of its own, whose flow has ended.
        if (retries) NoRetries.Begin(context);
        return EFCoreCheckedSave.SaveAsync(context, ct);
    }

    internal override bool TakeStoredEvents() => OutboxSaveChangesInterceptor.TakeDue(context, transaction);

    // A pool gives the context to somebody else, who must find it as the application configured it.
    internal override void End()
    {
        TakeStoredEvents();
        var database = context.Database;
        database.UseTransaction(null);
        database.SetDbConnection(null, contextOwnsConnection: true);
        // EF forgets it with the connection, unless it has a data source.
        if (_connectionString is not null && database.GetConnectionString() is null) database.SetConnectionString(_connectionString);
    }

    /// <summary>Switches the strategy of a context off for the rest of the flow. A retrying one refuses a transaction that it did not begin, and
    /// a repeated statement would find the transaction aborted.</summary>
    private sealed class NoRetries(DbContext context) : ExecutionStrategy(context, maxRetryCount: 0, maxRetryDelay: TimeSpan.Zero)
    {
        internal static void Begin(DbContext context) => Current = new NoRetries(context);

        protected override bool ShouldRetryOn(Exception exception) => false;
    }
}
