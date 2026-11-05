using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using Princz.Outbox.Outbox.BackgroundService;

namespace Princz.Outbox.Utils;

/// <summary>Throw helpers for what CommunityToolkit.Diagnostics.ThrowHelper does not cover: this library's exceptions, plus aggregate and not-implemented.</summary>
/// <remarks>The compiler still treats these calls as returning. Use a generic overload where a value or definite assignment is needed.</remarks>
[StackTraceHidden]
internal static class OutboxThrowHelper
{
    [DoesNotReturn] internal static T ThrowNotImplemented<T>(string message) => throw new NotImplementedException(message);

    [DoesNotReturn] internal static void ThrowAggregate(params Exception[] errors) => throw new AggregateException(errors);

    [DoesNotReturn] internal static void ThrowAggregate(IEnumerable<Exception> errors) => throw new AggregateException(errors);

    [DoesNotReturn] internal static void ThrowPublishDeferred(OperationCanceledException inner) => throw new OutboxPublishDeferredException(inner);

    [DoesNotReturn] internal static void ThrowPublishInterrupted(string message, Exception inner) => throw new OutboxPublishInterruptedException(message, inner);

    /// <summary>The failure cannot belong to any message, so it spends no retry.</summary>
    [DoesNotReturn]
    internal static void ThrowBrokerOutage(string message, Exception inner) =>
        throw new OutboxPublisherUnavailableException(message, inner) { IndependentOfMessage = true };

    /// <inheritdoc cref="ThrowBrokerOutage(string, Exception)"/>
    [DoesNotReturn]
    internal static T ThrowBrokerOutage<T>(string message, Exception inner) =>
        throw new OutboxPublisherUnavailableException(message, inner) { IndependentOfMessage = true };
}
