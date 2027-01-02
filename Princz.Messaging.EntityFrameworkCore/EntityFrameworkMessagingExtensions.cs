using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Princz.Messaging.EntityFrameworkCore;

// The namespace of the types that they extend, so that a handler needs no other using.
namespace Princz.Messaging;

/// <summary>EF Core contexts in the transaction of <see cref="IHandleInTransaction{T}"/>.</summary>
public static class EntityFrameworkMessagingExtensions
{
    /// <summary>
    /// Brings <typeparamref name="TContext"/> into the transaction of each message of an <see cref="IHandleInTransaction{T}"/> handler. The
    /// runtime saves it when the handler returns, and commits its changes with the inbox marker and the events. Call it once for each context.
    /// </summary>
    /// <remarks>
    /// <para>The application registers the context, with <c>AddDbContextPool</c> or <c>AddDbContext</c>, before or after this call. In such a
    /// handler it uses the connection of the messaging library and not its own, so what the application sets on its own data source, such as
    /// enums or NodaTime, must also be set on the one that it gives to <c>UseNpgsql</c> of the messaging library.</para>
    /// <para>A handler that takes scoped services gets a context that is in the transaction already, also inside a repository. A context from
    /// an <see cref="IDbContextFactory{TContext}"/> is not in it. With several contexts, each message of such a handler gets and saves all of
    /// them, so their save interceptors run also for a context that it does not use.</para>
    /// <para>A retrying execution strategy (<c>EnableRetryOnFailure</c>) is off inside the handler: the runtime repeats the whole message.
    /// The runtime commits, not EF, so interceptors for <c>TransactionCommitted</c> are not called. Events of <c>outbox.For(db)</c> and
    /// <c>AddPendingMessage</c> are sent as usual, but without the correlation id of the message: prefer <c>context.Publish</c>.</para>
    /// <para>Handlers of <see cref="IHandle{T}"/> can read with the context. What they save is committed apart from their message.</para>
    /// </remarks>
    /// <typeparam name="TContext">A scoped context on PostgreSQL. The start of the host fails when it is something else.</typeparam>
    public static MessagingBuilder UseEntityFramework<TContext>(this MessagingBuilder messaging) where TContext : DbContext
    {
        ArgumentNullException.ThrowIfNull(messaging);
        if (!messaging.Services.Any(static service => !service.IsKeyedService && service.ImplementationInstance is DbContextEnlistment<TContext>))
            messaging.Services.AddSingleton<TransactionEnlistment>(new DbContextEnlistment<TContext>());
        return messaging;
    }

    /// <summary>
    /// The context of this message, in its transaction: the same instance that the services of its scope get. Change entities and return; the
    /// runtime saves and commits. A save of the handler itself is allowed. Do not dispose the context: a pool would give it to another message.
    /// </summary>
    /// <exception cref="InvalidOperationException"><see cref="UseEntityFramework{TContext}"/> was not called for
    /// <typeparamref name="TContext"/>, or the handler has returned.</exception>
    public static TContext Db<TContext>(this TransactionContext context) where TContext : DbContext
    {
        ArgumentNullException.ThrowIfNull(context);
        return (TContext)context.Enlist(typeof(TContext), Advice<TContext>.Text);
    }

    // For the error of Db, made once for each context: a handler asks for its context with each message.
    private static class Advice<TContext>
    {
        internal static readonly string Text = $"Call {nameof(UseEntityFramework)}<{typeof(TContext).Name}>() in AddMessaging.";
    }
}
