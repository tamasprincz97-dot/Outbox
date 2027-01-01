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
    // For contexts that retry, or null. Found by the check at the start, where no other strategy is current: EF says that a context does
    // not retry while one is.
    // ponytail: it holds the context of that check, for EF's constructor; make one for each message if that ever matters.
    private NoRetries? _noRetries;

    internal override Type Service => typeof(TContext);

    internal override void Check(IServiceProvider scoped, IServiceProvider other, NpgsqlDataSource source)
    {
        var context = scoped.GetService<TContext>()
            ?? ThrowHelper.ThrowInvalidOperationException<TContext>($"{typeof(TContext)} is not registered. Call services.AddDbContextPool<{typeof(TContext).Name}>(…) or AddDbContext.");
        // The runtime would save one instance, and a repository would change another. Or all messages would share one.
        if (!ReferenceEquals(context, scoped.GetService<TContext>()) || ReferenceEquals(context, other.GetService<TContext>()))
            ThrowHelper.ThrowInvalidOperationException($"{typeof(TContext)} must be registered as scoped, so that a handler and its services share one instance, and no other message has it.");
        if (!context.Database.IsNpgsql())
            ThrowHelper.ThrowInvalidOperationException($"{typeof(TContext)} uses {context.Database.ProviderName}. It must use PostgreSQL over Npgsql, to be in the transaction of a message.");
        // The host can differ for good reasons, such as a pooler in front of one of them.
        var (own, messaging) = (DatabaseOf(context.Database.GetConnectionString()), DatabaseOf(source.ConnectionString));
        if (own is not null && messaging is not null && own != messaging)
            ThrowHelper.ThrowInvalidOperationException($"{typeof(TContext)} has the database '{own}', and the messaging library has '{messaging}'. A transaction cannot hold both, so a handler would write to the wrong one. Use one database.");
        // A model that EF refuses must fail the start, and not each message.
        _ = context.Model;
        _noRetries = context.Database.CreateExecutionStrategy().RetriesOnFailure ? new NoRetries(context) : null;
    }

    internal override void BeginFlow() => _noRetries?.Begin();

    private static string? DatabaseOf(string? connectionString) =>
        string.IsNullOrEmpty(connectionString) ? null : new NpgsqlConnectionStringBuilder(connectionString) is var settings ? settings.Database ?? settings.Username : null;

    internal override Enlisted Enlist(IServiceProvider scoped, NpgsqlConnection connection, NpgsqlTransaction transaction)
    {
        var context = scoped.GetRequiredService<TContext>();
        var enlisted = new EnlistedContext(context, transaction);
        enlisted.Begin(connection);
        return enlisted;
    }

    /// <summary>Switches the strategies of all contexts off for the rest of the flow. A retrying one refuses a transaction that it did not
    /// begin, and a repeated statement would find the transaction aborted.</summary>
    private sealed class NoRetries(DbContext context) : ExecutionStrategy(context, maxRetryCount: 0, maxRetryDelay: TimeSpan.Zero)
    {
        internal void Begin() => Current = this;

        protected override bool ShouldRetryOn(Exception exception) => false;
    }
}

internal sealed class EnlistedContext(DbContext context, NpgsqlTransaction transaction) : Enlisted
{
    private readonly string? _connectionString = context.Database.GetConnectionString();
    private readonly int? _commandTimeout = context.Database.GetCommandTimeout();

    internal override object Service => context;

    internal void Begin(NpgsqlConnection connection)
    {
        var database = context.Database;
        database.SetDbConnection(connection, contextOwnsConnection: false);
        try
        {
            // EF forgets it with the connection.
            database.SetCommandTimeout(_commandTimeout);
            database.UseTransaction(transaction);
        }
        catch
        {
            End();
            throw;
        }
    }

    internal override ValueTask SaveAsync(CancellationToken ct) => EFCoreCheckedSave.SaveAsync(context, ct);

    internal override bool TakeStoredEvents() => OutboxSaveChangesInterceptor.TakeDue(context, transaction);

    // A pool gives the context to somebody else, who must find it as the application configured it.
    internal override void End()
    {
        TakeStoredEvents();
        var database = context.Database;
        database.UseTransaction(null);
        database.SetDbConnection(null, contextOwnsConnection: true);
        database.SetCommandTimeout(_commandTimeout);
        // EF forgets it with the connection, unless it has a data source.
        if (_connectionString is not null && database.GetConnectionString() is null) database.SetConnectionString(_connectionString);
    }
}
