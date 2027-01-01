using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Princz.Messaging;

/// <summary>Brings a unit of work of another library, such as a context of EF Core, into the transaction of a message. One for the host.</summary>
internal abstract class TransactionEnlistment
{
    /// <summary>What a handler asks for.</summary>
    internal abstract Type Service { get; }

    /// <summary>Throws at the start of the host what would otherwise fail each message.</summary>
    /// <param name="scoped">The scope of a message.</param>
    /// <param name="other">That of another message, open at the same time.</param>
    /// <param name="source">That of the messaging library.</param>
    internal abstract void Check(IServiceProvider scoped, IServiceProvider other, NpgsqlDataSource source);

    /// <summary>Before each handler, in the flow that also saves: what is set for it holds in all methods of the handler.</summary>
    internal virtual void BeginFlow() { }

    internal abstract Enlisted Enlist(IServiceProvider scoped, NpgsqlConnection connection, NpgsqlTransaction transaction);
}

/// <summary>A unit of work in the transaction of one message.</summary>
internal abstract class Enlisted
{
    internal abstract object Service { get; }

    /// <summary>Writes what the handler left unsaved, without a commit.</summary>
    internal abstract ValueTask SaveAsync(CancellationToken ct);

    /// <summary>Whether it stored events, which the dispatcher must hear about after the commit. True once.</summary>
    internal abstract bool TakeStoredEvents();

    /// <summary>Leaves the connection. Called before the scope and the connection end.</summary>
    internal abstract void End();
}

/// <param name="All">Those of the host.</param>
/// <param name="Scopes">For a handler that has no scope and asks for one of them.</param>
internal sealed record TransactionEnlistments(TransactionEnlistment[] All, IServiceScopeFactory Scopes);
