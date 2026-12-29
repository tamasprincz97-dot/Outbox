using System.Diagnostics;
using System.Runtime.CompilerServices;
using MassTransit;
using MassTransit.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Princz.Outbox.Transport.MassTransit;

/// <summary>
/// A MassTransit consume filter that deduplicates a delivery for one consumer through
/// <c>InboxProcessor.ProcessAsync</c>, keyed on the message's id and an explicit consumer id, and runs the rest of the pipe (the consumer) as the handler. The consumer stays a plain
/// <see cref="IConsumer{T}"/>; it does not derive from <see cref="InboxConsumer{T}"/>.
/// </summary>
/// <remarks>
/// <para>
/// The key's message half: for a message with <see cref="IOutboxEvent"/>, its <see cref="IOutboxEvent.OutboxMessageId"/>, as
/// before. For any other message, MassTransit's original message id: the header <c>MT-OriginalMessageId</c>, else the message
/// id. A scheduled redelivery gets a new message id and carries the first one in that header, and a delayed redelivery and a
/// message moved back from the error queue keep their id, so each of them is a duplicate once the first delivery committed. A
/// message with neither fails with
/// <see cref="InboxMessageIdMissingException"/> (an <see cref="ArgumentException"/>) before any database work. An endpoint with
/// <c>UseScheduledRedelivery</c>, or <c>UseDelayedRedelivery</c> with <c>ReplaceMessageId</c>, must ignore that exception
/// (<c>r.Ignore&lt;InboxMessageIdMissingException&gt;()</c>): otherwise the redelivery gives the message a new id that the inbox
/// cannot tell from a real one, and the effect runs. The age metric of an ordinary message comes from MassTransit's sent
/// time; for raw JSON, MassTransit reads that time from the message id.
/// </para>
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
/// repository registered by <c>AddInboxServicesOnSharedContext&lt;TContext&gt;()</c> (Princz.Outbox.Persistence.EFCore), or by
/// <c>AddInboxServices()</c> for <c>OutboxDbContext</c>, the repository and a consumer that injects that context share it: the
/// consumer's tracked changes, and its own <c>SaveChangesAsync</c>, join the claim's transaction, and the processor
/// commits them with the marker. Business writes through the filter are EF only. The Npgsql repository gives an
/// <see cref="IConsumer{T}"/> no access to the session's transaction; Npgsql users keep <see cref="InboxConsumer{T}"/>.
/// </para>
/// <para>
/// A duplicate completes without calling the consumer, and the filter reports the delivery consumed (consumer type
/// <c>InboxFilter (duplicate)</c>), so MassTransit acknowledges it and does not move it to the endpoint's <c>_skipped</c>
/// queue. An unset <see cref="IOutboxEvent.OutboxMessageId"/> fails the delivery with <see cref="ArgumentException"/>
/// before any database work, as a missing message id does.
/// </para>
/// <para>
/// A retrying repository (EF Core with <c>EnableRetryOnFailure()</c>) runs the consumer again after a transient failure,
/// as <c>InboxProcessor.ProcessAsync</c> describes. MassTransit's consumer step notifies a fault each time
/// the consumer throws, so every failed attempt publishes a <see cref="Fault{T}"/>, also when a later attempt succeeds.
/// Prefer MassTransit's <c>UseMessageRetry</c> to <c>EnableRetryOnFailure()</c> with this filter: it holds back the faults
/// of the attempts it retries and publishes one only when the last attempt fails.
/// </para>
/// <para>
/// Configure <c>UseMessageRetry</c>, <c>UseDelayedRedelivery</c> and <c>UseScheduledRedelivery</c> on the receive endpoint,
/// never on the consumer.
/// MassTransit puts the consumer's own retry inside this filter, whatever the order of the calls, so all attempts share one
/// claim, transaction and <c>DbContext</c>: what a failed attempt wrote stays and commits with the attempt that succeeds. A
/// redelivery configured on the consumer commits the failed attempt with the marker, and the redelivery is skipped as a
/// duplicate. On the endpoint all three are outside the filter, and a failed attempt rolls back before the next one claims.
/// </para>
/// </remarks>
/// <param name="context">The bus registration context; the filter creates or reuses each delivery's consume scope with it.</param>
/// <param name="consumerId">The consumer half of the dedup key, the same for every delivery to this consumer.</param>
public sealed class InboxFilter<T>(IRegistrationContext context, int consumerId) : IFilter<ConsumeContext<T>> where T : class
{
    private readonly ConsumeScopeProvider _scopes = new(context ?? throw new ArgumentNullException(nameof(context)));

    /// <summary>
    /// Runs <c>InboxProcessor.ProcessAsync</c> for the delivery, with <paramref name="next"/> as the handler.
    /// </summary>
    public async Task Send(ConsumeContext<T> context, IPipe<ConsumeContext<T>> next)
    {
        using var consumed = InboxMessage.Flow(context);
        var started = Stopwatch.GetTimestamp();
        await using var scope = await _scopes.GetScope(context);
        var ran = new StrongBox<bool>();
        var state = (scope.Context, Next: next, Ran: ran);
        if (InboxMessage<T>.IsOutboxEvent)
        {
            await InboxProcessor.ProcessAsync(scope.GetService<IInboxRepository>(), ((IOutboxEvent)context.Message).OutboxMessageId,
                consumerId, Handler, state, scope.GetService<ILogger<InboxFilter<T>>>(), context.CancellationToken);
        }
        else
        {
            await InboxProcessor.ProcessAsync(scope.GetService<IInboxRepository>(), InboxMessage.Key(context), InboxMessage.SentTime(context),
                consumerId, Handler, state, scope.GetService<ILogger<InboxFilter<T>>>(), context.CancellationToken);
        }

        // The consumer's step reports a delivery consumed only when it runs. A duplicate skips it, and MassTransit's
        // dead-letter filter would move a delivery that is neither consumed nor faulted to the _skipped queue.
        if (!ran.Value)
            await scope.Context.NotifyConsumed(Stopwatch.GetElapsedTime(started), "InboxFilter (duplicate)");
    }

    private static readonly Func<(ConsumeContext<T> Context, IPipe<ConsumeContext<T>> Next, StrongBox<bool> Ran), IInboxProcessingSession,
        CancellationToken, ValueTask> Handler = static (state, _, _) =>
        {
            state.Ran.Value = true;
            return new ValueTask(state.Next.Send(state.Context));
        };

    /// <inheritdoc />
    public void Probe(ProbeContext context) => context.CreateScope("inbox");
}
