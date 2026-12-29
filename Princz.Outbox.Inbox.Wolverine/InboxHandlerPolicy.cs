using System.Globalization;
using System.Runtime.CompilerServices;
using ImTools;
using JasperFx;
using JasperFx.CodeGeneration;
using JasperFx.CodeGeneration.Frames;
using JasperFx.CodeGeneration.Model;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Wolverine;
using Wolverine.Attributes;
using Wolverine.Configuration;
using Wolverine.EntityFrameworkCore;
using Wolverine.Middleware;
using Wolverine.Persistence.Durability;
using Wolverine.Persistence.Sagas;
using Wolverine.Runtime;
using Wolverine.Runtime.Handlers;
using Wolverine.Runtime.Partitioning;
using Wolverine.Transports.Local;

namespace Princz.Outbox.Inbox.Wolverine;

/// <summary>
/// Puts the transaction and the claim in front of each handler, and refuses a handler that the inbox cannot protect.
/// Wolverine applies the policies while the host starts, so a refusal fails the start and not each message.
/// </summary>
internal sealed class InboxHandlerPolicy<TDbContext>(Func<Type, int?> consumerId) : IHandlerPolicy, IEndpointPolicy where TDbContext : DbContext
{
    public void Apply(IReadOnlyList<HandlerChain> chains, GenerationRules rules, IServiceContainer container)
    {
        var graph = container.Services.GetRequiredService<HandlerGraph>();
        foreach (var registered in HandlersOf(graph).Enumerate()) RefuseManual(registered.Value);

        var handlerOf = new Dictionary<int, Type>();
        var seen = new HashSet<(int, Type)>();
        // Wolverine writes the id of a handled message to its own store in the same transaction, also for an inline listener.
        var byId = container.Services.GetRequiredService<WolverineOptions>().Durability.MessageIdentity == MessageIdentity.IdOnly;
        // The value says whether the handler has the inbox. One without it matters too: Wolverine stores the id for it first.
        var direct = new Dictionary<Type, bool>();
        foreach (var chain in chains)
        {
            // Empty for the chain that only relays a message to separated handlers; those have chains of their own.
            var handlers = chain.Handlers.Select(static call => call.HandlerType).Distinct().ToArray();
            var numbers = handlers.Select(consumerId).ToArray();
            if (handlers.Length > 1 && numbers.Any(static number => number is not null))
                throw Refuse(chain, "several handler classes share one transaction, so they would share one marker. Set " +
                    "MultipleHandlerBehavior.Separated, or handle the message in one class.");
            var hasInbox = numbers is [not null];
            if (byId && handlers.Length > 0 && !IsRelayed(chain) && !direct.TryAdd(chain.MessageType, hasInbox)
                && (hasInbox || direct[chain.MessageType]))
                throw Refuse(chain, "another handler gets the same message from another queue, and Wolverine's message store knows a message by its " +
                    "id alone, so it would refuse or drop the second one. Set Durability.MessageIdentity = MessageIdentity.IdAndDestination.");
            if (numbers is not [{ } number]) continue;

            if (!handlerOf.TryAdd(number, handlers[0]) && handlerOf[number] != handlers[0])
                throw Refuse(chain, $"its consumer number {number} is also the one of {handlerOf[number]}, so one would skip what the " +
                    "other processed. Give one of them another number.");
            if (!seen.Add((number, chain.MessageType)))
                throw Refuse(chain, "its class handles this message in two separate transactions with one consumer number, so the second would " +
                    "be skipped. Use one class for each.");

            // Wolverine runs these after all policies, so the rest sees what a later policy and the host's own settings did.
            graph.ConfigureHandlerForMessage(chain.MessageType, configured =>
            {
                if (configured != chain) return;
                // Otherwise Wolverine applies [Middleware], other attributes and Configure(HandlerChain) only when it generates the
                // code, in front of the claim. It does this once for a chain.
                ApplyCustomizations(chain, rules, container);
                RefuseUnprotected(chain, container);
                AddClaim(chain, number, rules, container);
            });
        }
    }

    // A handler object for one endpoint. The other ones are in the graph.
    public void Apply(Endpoint endpoint, IWolverineRuntime runtime)
    {
        foreach (var (_, handler) in StickyHandlersOf(endpoint)) RefuseManual(handler);
    }

    private void RefuseManual(IMessageHandler? handler)
    {
        // Wolverine has some of its own.
        if (handler?.GetType() is not { } type || type.Assembly.GetName().Name!.Split('.')[0] == nameof(Wolverine)) return;
        if (consumerId(type) is not null)
            throw Refuse(type.ToString(), "it was added as an object (AddMessageHandler or AddStickyHandler), and Wolverine calls that " +
                "without any middleware. Let Wolverine discover a handler class instead.");
    }

    // Internal members of Wolverine. When a later version renames one, the start fails and no message is handled without its marker.
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_handlers")]
    private static extern ref ImHashMap<Type, IMessageHandler?> HandlersOf(HandlerGraph graph);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "AllStickyMessageHandlers")]
    private static extern IEnumerable<KeyValuePair<Type, IMessageHandler>> StickyHandlersOf(Endpoint endpoint);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "applyCustomizations")]
    private static extern void ApplyCustomizations(HandlerChain chain, GenerationRules rules, IServiceContainer container);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "set_TypeName")]
    private static extern void SetTypeName(HandlerChain chain, string name);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "TryFindGlobalTopology")]
    private static extern bool IsGloballyPartitioned(MessagePartitioningRules rules, Type messageType, out GlobalPartitionedMessageTopology? topology);

    // Over a local queue of its own, where the copy gets a new id.
    private static bool IsRelayed(HandlerChain chain) => chain.Endpoints.Any(static endpoint => endpoint is LocalQueue);

    private static void RefuseUnprotected(HandlerChain chain, IServiceContainer container)
    {
        if (chain is SagaChain) throw Refuse(chain, "it is a saga, which the inbox does not support.");
        var options = container.Services.GetRequiredService<WolverineOptions>();
        // Wolverine hands a batch also to the handler of an interface or a base class of it.
        if (chain.MessageType.IsArray || options.BatchMappings.Any(batch => batch.BatchMessageType.IsAssignableTo(chain.MessageType)))
            throw Refuse(chain, "it handles a batch, and Wolverine gives each batch a new id, so a repeated message would run again.");
        if (IsRelayed(chain) && !typeof(IOutboxEvent).IsAssignableFrom(chain.MessageType))
            throw Refuse(chain, "Wolverine relays a message to a separated handler over a local queue and gives the copy a new id, so a " +
                $"repeated message would run again. Implement {nameof(IOutboxEvent)} on the message, or bind the handler to a queue of the broker.");
        if (!typeof(IOutboxEvent).IsAssignableFrom(chain.MessageType) && IsGloballyPartitioned(options.MessagePartitioning, chain.MessageType, out _))
            throw Refuse(chain, "its message is in a global partitioning, and Wolverine publishes such a message again with a new id when it " +
                $"arrives on another queue, so a repeated message would run again. Implement {nameof(IOutboxEvent)} on the message.");
        if (chain.Handlers.SelectMany(static call => call.Creates).SelectMany(variable => variable.ReturnAction(chain).Frames())
            .Concat(chain.Middleware).Concat(chain.Postprocessors)
            .Concat(chain.Middleware.OfType<TryCatchFinallyFrame>().SelectMany(static frame => frame.CatchBlocks).SelectMany(static block => block.Frames))
            // By name: the frame for a message that OnException returns is internal.
            .Any(static frame => frame.GetType().Name.StartsWith(nameof(CaptureCascadingMessages), StringComparison.Ordinal)))
        {
            throw Refuse(chain, "it returns a message. Wolverine publishes that itself and not through the outbox: a stop after the " +
                "commit loses it, and the marker then skips the repeated delivery. Stage it as an outbox event on the DbContext and return nothing.");
        }

        if (container.Services.GetRequiredService<IServiceProviderIsService>().IsService(typeof(IDomainEventScraper)))
            throw Refuse(chain, "Wolverine publishes the domain events of the entities itself (PublishDomainEventsFromEntityFrameworkCore), after " +
                "the save and not through the outbox, so a stop after the commit loses them. Stage them as outbox events on the DbContext.");
        if (chain.HasAttribute<NonTransactionalAttribute>())
            throw Refuse(chain, "[NonTransactional] leaves no transaction for the marker. Remove the attribute.");
        if (chain.ServiceDependencies(container, Type.EmptyTypes).FirstOrDefault(static type =>
                type.IsAssignableTo(typeof(DbContext)) && type != typeof(TDbContext)) is { } other)
            throw Refuse(chain, $"it uses {other}, but its marker would be written through {typeof(TDbContext)}. Both must be one context.");
        if (chain.Middleware.OfType<MethodCall>().Any(static call => call.HandlerType.IsConstructedGenericType
                && call.HandlerType.GetGenericTypeDefinition() == typeof(InboxClaim<>)))
            throw Refuse(chain, $"{nameof(WolverineInboxExtensions.UseHandlerInbox)} was called twice for it, so the second claim would " +
                "take every message for a duplicate.");
        // Wolverine's transaction throws without a message store, but only when a message arrives.
        if (container.Services.GetRequiredService<IWolverineRuntime>().Storage is NullMessageStore)
            throw Refuse(chain, "Wolverine's EF Core transaction needs a message store in the database. Call PersistMessagesWithPostgresql(...).");
    }

    private static void AddClaim(HandlerChain chain, int number, GenerationRules rules, IServiceContainer container)
    {
        var claim = new MethodCall(typeof(InboxClaim<TDbContext>), nameof(InboxClaim<TDbContext>.BeforeAsync));
        claim.Arguments[2] = new Variable(typeof(int), number.ToString(CultureInfo.InvariantCulture));
        if (!rules.TryFindContinuationHandler(chain, claim, out var stopForDuplicate) || stopForDuplicate is null)
            throw Refuse(chain, "this version of Wolverine cannot stop a handler for a duplicate.");

        // AutoApplyTransactions has run and has skipped a handler that uses no DbContext. With the claim in place Wolverine sees
        // the context, so ask for the transaction again; that does nothing where there is one.
        chain.Middleware.Insert(0, claim);
        rules.GetPersistenceProviders(chain, container).ApplyTransactionSupport(chain, container);
        chain.IsTransactional = true;
        chain.Middleware.Remove(claim);

        // By name, because the type is internal. The frame of the Lightweight mode creates the same variables and begins nothing.
        // Under another name in a later version the start fails, and no message is handled without its marker.
        var transaction = chain.Middleware.FindIndex(static frame => frame.GetType().Name == "EnrollDbContextInTransaction");
        if (transaction < 0)
            throw Refuse(chain, "Wolverine opens no transaction for it. Call UseEntityFrameworkCoreTransactions(TransactionMiddlewareMode.Eager). " +
                "The Lightweight mode and the DbContexts that Wolverine creates for each tenant are not supported.");
        var begin = chain.Middleware[transaction];
        chain.Middleware.RemoveAt(transaction);
        chain.Middleware.InsertRange(0, [begin, claim, stopForDuplicate]);

        var save = chain.Postprocessors.FindIndex(static frame => frame is MethodCall { Method.Name: nameof(DbContext.SaveChangesAsync) });
        if (save < 0) throw Refuse(chain, "this version of Wolverine does not save the DbContext before the commit.");
        var claimed = claim.Creates.Single(static variable => variable.VariableType == typeof(IDbContextTransaction));
        var before = new MethodCall(typeof(InboxClaim<TDbContext>), nameof(InboxClaim<TDbContext>.BeforeSave)) { Arguments = { [1] = claimed } };
        var after = new MethodCall(typeof(InboxClaim<TDbContext>), nameof(InboxClaim<TDbContext>.AfterAsync)) { Arguments = { [1] = claimed } };
        chain.Postprocessors.Insert(save + 1, after);
        chain.Postprocessors.Insert(save, before);

        // Wolverine finds code that was generated in advance by this name alone. With the number and the context in it, code that was
        // generated without the inbox or for another one is not found: Static then fails the start, and Auto generates the code again.
        SetTypeName(chain, $"{chain.TypeName}_Inbox_{number:X8}_{InboxConsumerId.Of(typeof(TDbContext)):X8}");
    }

    private static InvalidOperationException Refuse(HandlerChain chain, string reason) => Refuse(chain.ToString(), reason);

    private static InvalidOperationException Refuse(string handler, string reason) =>
        new($"The inbox cannot protect the Wolverine handler '{handler}': {reason} To leave a handler outside the inbox, return null for it " +
            $"in the argument of {nameof(WolverineInboxExtensions.UseHandlerInbox)}.");
}
