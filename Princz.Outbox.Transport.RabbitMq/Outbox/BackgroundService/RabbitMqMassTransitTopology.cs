using System.Reflection;
using RabbitMQ.Client;
using RabbitMQ.Client.Exceptions;

namespace Princz.Outbox.Transport.RabbitMq;

/// <summary>
/// An optional step that declares the exchanges and bindings MassTransit 8's RabbitMQ publisher declares for message types,
/// and never deletes any. The direct publisher with a MassTransit wire format that publishes (<c>Publish()</c>) sends to a
/// type's exchange but declares nothing, and a consumer of an interface or a base class gets such a message only through
/// these bindings; without them the message does not reach that consumer.
/// </summary>
/// <remarks>
/// Each message type gets a durable fanout exchange named as MassTransit names it, and an exchange-to-exchange binding with an
/// empty routing key straight to the exchange of each of its base classes and interfaces that MassTransit counts as a message
/// type, as MassTransit 8.5 does (compared on a real broker). A type marked <c>[ExcludeFromTopology]</c> gets no exchange and
/// no binding; the types around it still do. Call it in the <c>connect</c> delegate of
/// <see cref="RabbitMqOutboxServiceCollectionExtensions.AddRabbitMqOutboxPublisher"/> to run it at the start of the producer,
/// or from the application's own entry point as a command in the deployment, where the producer's user may lack the right
/// to create exchanges.
/// </remarks>
public static class RabbitMqMassTransitTopology
{
    private const string ExcludeAttribute = "MassTransit.ExcludeFromTopologyAttribute";

    /// <summary>
    /// Declares the exchanges and bindings of <paramref name="messageTypes"/> on one channel of <paramref name="connection"/>,
    /// and returns what it declared, one line each, for a log. Running it again declares the same things again.
    /// </summary>
    /// <param name="connection">An open AMQP 0.9.1 connection whose user has the configure right on the exchanges.</param>
    /// <param name="messageTypes">The types the producer publishes: closed types, generic and nested ones included, but not a
    /// type nested in a generic type.</param>
    /// <param name="ct">Cancels the step between two declarations.</param>
    /// <exception cref="ArgumentException">A type is not a MassTransit message type, is open generic, is nested in a generic
    /// type, or carries a naming attribute, so its exchange name is not computed here.</exception>
    /// <exception cref="InvalidOperationException">The broker refused a declaration, for example an exchange that exists with
    /// other settings, or a missing right. The message has the broker's error, what was declared before (it stays) and the
    /// names of all exchanges of the step. Nothing after the refused declaration is declared; after the repair, run it again.
    /// </exception>
    public static async Task<IReadOnlyList<string>> DeclareAsync(IConnection connection, IEnumerable<Type> messageTypes,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        var (exchanges, bindings) = Plan(messageTypes);
        List<string> declared = [];
        var step = "";
        var channel = await connection.CreateChannelAsync(cancellationToken: ct);
        try
        {
            foreach (var exchange in exchanges)
            {
                step = $"exchange {exchange}";
                await channel.ExchangeDeclareAsync(exchange, ExchangeType.Fanout, durable: true, autoDelete: false, cancellationToken: ct);
                declared.Add(step);
            }
            foreach (var (source, destination) in bindings)
            {
                step = $"binding {source} -> {destination}";
                await channel.ExchangeBindAsync(destination, source, routingKey: "", cancellationToken: ct);
                declared.Add(step);
            }
        }
        catch (OperationInterruptedException ex)
        {
            var reason = ex.ShutdownReason is { } r ? $"{r.ReplyCode} {r.ReplyText}" : ex.Message;
            throw new InvalidOperationException(
                $"RabbitMQ refused {step}: {reason}. Declared before it, and kept: " +
                (declared.Count == 0 ? "nothing" : string.Join(", ", declared)) +
                $". The exchanges of this step: {string.Join(", ", exchanges)}. Nothing was deleted; repair the cause and run the step again.",
                ex);
        }
        finally { await channel.DisposeAsync(); }
        return declared;
    }

    /// <summary>The exchanges and the bindings (source, destination) of the types, each once, in the order they are declared.</summary>
    internal static (List<string> Exchanges, List<(string Source, string Destination)> Bindings) Plan(IEnumerable<Type> messageTypes)
    {
        ArgumentNullException.ThrowIfNull(messageTypes);
        List<string> exchanges = [];
        List<(string, string)> bindings = [];
        foreach (var type in messageTypes)
        {
            ArgumentNullException.ThrowIfNull(type, nameof(messageTypes));
            if (type.ContainsGenericParameters || !OutboxWireNames.IsValidMassTransitMessageType(type))
                throw new ArgumentException($"{type} is not a MassTransit message type with an exchange of its own.", nameof(messageTypes));
            // MassTransit binds the type's exchange straight to the exchange of every base class and interface it counts, not
            // in a chain, and an excluded one in between does not stop the others (run).
            if (IsExcluded(type)) continue;
            var name = Add(type);
            foreach (var implemented in OutboxWireNames.MassTransitImplementedTypes(type))
                if (!IsExcluded(implemented) && (name, Add(implemented)) is var binding && !bindings.Contains(binding))
                    bindings.Add(binding);
        }
        return (exchanges, bindings);

        string Add(Type type)
        {
            var name = OutboxWireNames.MassTransitTopologyEntityName(type);
            if (!exchanges.Contains(name)) exchanges.Add(name);
            return name;
        }
    }

    // Detected by full name, so this package does not reference MassTransit.
    private static bool IsExcluded(Type type) =>
        CustomAttributeData.GetCustomAttributes(type).Any(static a => a.AttributeType.FullName == ExcludeAttribute);
}
