using MassTransit;
using MassTransit.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Princz.Outbox.Transport.MassTransit;

/// <summary>
/// A MassTransit consume filter that deduplicates a delivery for one consumer through
/// <see cref="InboxProcessor.ProcessAsync{TState}"/>, keyed on the message's <see cref="IOutboxEvent.OutboxMessageId"/> and an
/// explicit consumer id, and runs the rest of the pipe (the consumer) as the handler. The consumer stays a plain
/// <see cref="IConsumer{T}"/>; it does not derive from <see cref="InboxConsumer{T}"/>.
/// </summary>
/// <remarks>
/// <para>
/// Add it to one consumer's message pipe, so its consumer id belongs to that consumer:
/// <c>AddConsumer&lt;MyConsumer&gt;((context, c) =&gt; c.Message&lt;MyEvent&gt;(m =&gt; m.UseFilter(new InboxFilter&lt;MyEvent&gt;(context,
/// InboxConsumerId.Of(typeof(MyConsumer))))))</c>. The message pipe of a consumer runs before its consumer factory and does
/// not know the consumer type, so the id is an argument. <c>InboxConsumerId.Of(typeof(MyConsumer))</c> is the id an
/// <see cref="InboxConsumer{T}"/> of that type uses; two consumers of one message need two ids, or one skips what the
/// other processed.
/// </para>
/// <para>
/// Each delivery gets the consume scope (created here, or the one already on the context), and the filter resolves
/// <see cref="IInboxRepository"/> and its logger from it. The consumer factory then reuses that scope. With the EF Core
/// repository registered by <c>AddInboxServices()</c> (Princz.Outbox.Persistence.EFCore), the repository and a consumer
/// that injects the scoped <c>OutboxDbContext</c> (or the derived context registered as it) share one context: the
/// consumer's tracked changes, and its own <c>SaveChangesAsync</c>, join the claim's transaction, and the processor
/// commits them with the marker. Business writes through the filter are EF only. The Npgsql repository gives an
/// <see cref="IConsumer{T}"/> no access to the session's transaction; Npgsql users keep <see cref="InboxConsumer{T}"/>.
/// </para>
/// <para>
/// A duplicate completes without calling the consumer, so MassTransit acknowledges it. An unset
/// <see cref="IOutboxEvent.OutboxMessageId"/> fails the delivery with <see cref="ArgumentException"/> before any database
/// work. A retrying repository (EF Core with <c>EnableRetryOnFailure()</c>) runs the consumer again after a transient
/// failure, as <see cref="InboxProcessor.ProcessAsync{TState}"/> describes.
/// </para>
/// </remarks>
/// <param name="context">The bus registration context; the filter creates or reuses each delivery's consume scope with it.</param>
/// <param name="consumerId">The consumer half of the dedup key, the same for every delivery to this consumer.</param>
public sealed class InboxFilter<T>(IRegistrationContext context, int consumerId) : IFilter<ConsumeContext<T>> where T : class, IOutboxEvent
{
    private readonly ConsumeScopeProvider _scopes = new(context ?? throw new ArgumentNullException(nameof(context)));

    /// <summary>
    /// Runs <see cref="InboxProcessor.ProcessAsync{TState}"/> for the delivery, with <paramref name="next"/> as the handler.
    /// </summary>
    public async Task Send(ConsumeContext<T> context, IPipe<ConsumeContext<T>> next)
    {
        await using var scope = await _scopes.GetScope(context);
        await InboxProcessor.ProcessAsync(scope.GetService<IInboxRepository>(), context.Message.OutboxMessageId, consumerId,
            static (state, _, _) => new ValueTask(state.Next.Send(state.Context)), (scope.Context, Next: next),
            scope.GetService<ILogger<InboxFilter<T>>>(), context.CancellationToken);
    }

    /// <inheritdoc />
    public void Probe(ProbeContext context) => context.CreateScope("inbox");
}
