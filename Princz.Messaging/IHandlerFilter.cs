namespace Princz.Messaging;

/// <summary>Runs around the handlers of a host, for what many of them need: a log scope, a tenant, an own measurement, or leaving out a message.
/// Added by <see cref="MessagingBuilder.Use{TFilter}"/>.</summary>
/// <remarks>
/// <code>
/// public sealed class TenantFilter(ITenantAccessor tenants) : IHandlerFilter
/// {
///     public async ValueTask InvokeAsync&lt;T&gt;(T message, FilterContext context, HandlerNext next, CancellationToken ct)
///     {
///         if (message is ITenantMessage { Tenant: var tenant }) tenants.Current = tenant;
///         await next.InvokeAsync();
///     }
/// }
/// </code>
/// <para>It either awaits <c>next</c> once, or calls <see cref="FilterContext.Skip"/>. It runs again whenever the handler does, its time counts as
/// that of the handler, and it never sees a message that cannot be read.</para>
/// <para>The first error decides what happens to the message, also when a filter catches or replaces it: whether a message failed or the database
/// was away must not depend on a filter.</para>
/// <para>As for a handler, one instance serves every message when all that its constructor asks for is a singleton. Otherwise it comes from the
/// scope of the handler.</para>
/// </remarks>
public interface IHandlerFilter
{
    /// <summary>Runs around one call of a handler.</summary>
    /// <param name="message">The message.</param>
    /// <param name="context">What is known of the call. Valid until this method returns.</param>
    /// <param name="next">The next filter, or the handler.</param>
    /// <param name="ct">Canceled at the time limit of the handler, and when the service no longer waits for it. The handler gets the same one.</param>
#pragma warning disable CA1716 // A keyword only in Visual Basic, and the usual name for this.
    ValueTask InvokeAsync<T>(T message, FilterContext context, HandlerNext next, CancellationToken ct);
#pragma warning restore CA1716
}

/// <summary>The rest of the call: the next filter, or the handler.</summary>
public readonly struct HandlerNext
{
    private readonly FilterContext _context;
    private readonly int _index, _run;

    internal HandlerNext(FilterContext context, int index, int run) => (_context, _index, _run) = (context, index, run);

    /// <summary>Goes on. Await it before the filter returns, and call it once.</summary>
    /// <exception cref="InvalidOperationException">It was called before, the message is skipped, or the filter has returned.</exception>
    public ValueTask InvokeAsync() => _context.NextAsync(_index, _run);
}

/// <summary>What the filters of a route are, and the queue for what they count.</summary>
/// <param name="Queue">The queue of the handler.</param>
/// <param name="All">In their order. Without an instance, the filter comes from the scope of the handler.</param>
internal sealed record HandlerFilters(string Queue, (Type Type, IHandlerFilter? Instance)[] All);
