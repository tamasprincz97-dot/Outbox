// Stand-ins for what the library has: only the shapes matter.
global using System.Runtime.CompilerServices;
global using System.Collections;
public sealed class OutboxPublishOptions;
public sealed record OrderPlaced(Guid OrderId, string Sku);
public sealed record OrderShipped(Guid OrderId);
public sealed class UnknownSkuException : Exception;
internal sealed class Delivery { internal Guid MessageId; internal Guid? CorrelationId; }
internal sealed class Batch
{
    internal readonly List<string> Statements = []; internal readonly List<(object, Guid?)> Events = [];
    internal Guid Publish(object message, Guid? correlation) { Events.Add((message, correlation)); return Guid.Empty; }
}
