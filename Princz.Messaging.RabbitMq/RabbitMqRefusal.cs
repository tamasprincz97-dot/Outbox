using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using RabbitMQ.Client.Exceptions;

namespace Princz.Messaging.RabbitMq;

/// <summary>The broker is older than what the receiver needs.</summary>
internal sealed class RabbitMqVersionException(string message) : InvalidOperationException(message);

/// <summary>Tells a broker that answered no, and will answer the same the next time, from one that is away.</summary>
internal static class RabbitMqRefusal
{
    /// <remarks>A connection that is cut during the login is <see cref="PossibleAuthenticationFailureException"/> and no refusal: a wrong
    /// password has an exception of its own. A queue that is not found is none either, because the next try creates it.</remarks>
    internal static bool Is(Exception? error) => error switch
    {
        null => false,
        AuthenticationFailureException or ProtocolVersionMismatchException or RabbitMqVersionException => true,
        OperationInterruptedException { ShutdownReason: { Initiator: ShutdownInitiator.Peer } reason } when IsFinal(reason) => true,
        AggregateException several => several.InnerExceptions.Any(Is),
        _ => Is(error.InnerException),
    };

    private static bool IsFinal(ShutdownEventArgs reason) => reason.ReplyCode switch
    {
        Constants.AccessRefused or Constants.ResourceLocked or Constants.PreconditionFailed => true,
        // An unknown virtual host, or one without permission. The same code tells of a limit of connections, which others can free.
        Constants.NotAllowed => !reason.ReplyText.Contains("limit", StringComparison.OrdinalIgnoreCase),
        _ => false,
    };
}
