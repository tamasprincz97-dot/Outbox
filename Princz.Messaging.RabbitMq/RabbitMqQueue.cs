using System.Globalization;
using System.Text;
using RabbitMQ.Client;

namespace Princz.Messaging.RabbitMq;

/// <summary>
/// The queue of one handler with its dead-letter queue, and the exchanges it is bound to. A quorum queue: only that one counts deliveries
/// and delays a message that comes back.
/// </summary>
/// <remarks>There is no length limit on purpose. A full queue would refuse the publish, and the outbox would count that for a healthy
/// event.</remarks>
internal sealed record RabbitMqQueue(string Name)
{
    private static readonly Version Oldest = new(4, 3);

    internal string DeadLetterName => Name + ".dead-letters";

    /// <summary>How often a message may fail before the next failure makes it a dead letter.</summary>
    internal int DeliveryLimit { get; init; } = 5;

    /// <summary>The delay of a returned message, and by how much that of a rejected one grows each time.</summary>
    internal TimeSpan RetryMinimum { get; init; } = TimeSpan.FromSeconds(1);

    internal TimeSpan RetryMaximum { get; init; } = TimeSpan.FromSeconds(30);

    private Dictionary<string, object?> Arguments => new()
    {
        ["x-queue-type"] = "quorum",
        // The library ends a message itself at its last attempt. One more delivery tells it when its process ended there.
        ["x-delivery-limit"] = DeliveryLimit + 1,
        ["x-delayed-retry-type"] = "all",
        ["x-delayed-retry-min"] = (int)RetryMinimum.TotalMilliseconds,
        ["x-delayed-retry-max"] = (int)RetryMaximum.TotalMilliseconds,
        ["x-dead-letter-exchange"] = "",
        ["x-dead-letter-routing-key"] = DeadLetterName,
        // Both or neither: with another overflow the broker dead-letters at most once, and only logs that.
        ["x-dead-letter-strategy"] = "at-least-once",
        ["x-overflow"] = "reject-publish",
    };

    /// <summary>Before 4.3 a returned message counts towards the delivery limit, so an outage of the database would make dead letters.</summary>
    /// <exception cref="RabbitMqVersionException">The broker is older, or does not tell a version.</exception>
    internal static void EnsureVersion(IDictionary<string, object?>? serverProperties)
    {
        var text = serverProperties?.TryGetValue("version", out var value) == true && value is byte[] bytes ? Encoding.UTF8.GetString(bytes) : "";
        var parts = text.Split('.', '-', '+');
        if (parts.Length < 2 || !int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var major)
            || !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var minor) || new Version(major, minor) < Oldest)
            throw new RabbitMqVersionException($"RabbitMQ {Oldest} or later is needed, and this broker says '{text}'. Before {Oldest} a message that is only given back uses up its delivery limit.");
    }

    /// <summary>The exchange of a message name, for its sender and for each of its queues.</summary>
    internal static Task DeclareExchangeAsync(IChannel channel, string messageName, CancellationToken ct) =>
        channel.ExchangeDeclareAsync(messageName, ExchangeType.Fanout, durable: true, autoDelete: false, cancellationToken: ct);

    /// <summary>Creates what is missing: a durable fanout exchange for each name, both queues, and the bindings. It removes nothing.</summary>
    /// <exception cref="RabbitMQ.Client.Exceptions.OperationInterruptedException">A queue or an exchange exists with other arguments.
    /// The broker then closes the channel.</exception>
    internal async Task DeclareAsync(IChannel channel, IEnumerable<string> messageNames, CancellationToken ct)
    {
        // No delivery limit: 20 is the default, and a tool that looks at a dead letter and closes counts as a delivery.
        await channel.QueueDeclareAsync(DeadLetterName, durable: true, exclusive: false, autoDelete: false,
            new Dictionary<string, object?> { ["x-queue-type"] = "quorum", ["x-delivery-limit"] = -1 }, cancellationToken: ct);
        await channel.QueueDeclareAsync(Name, durable: true, exclusive: false, autoDelete: false, Arguments, cancellationToken: ct);
        foreach (var name in messageNames)
        {
            await DeclareExchangeAsync(channel, name, ct);
            await channel.QueueBindAsync(Name, name, "", cancellationToken: ct);
        }
    }
}
