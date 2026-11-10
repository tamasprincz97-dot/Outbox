using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;

namespace Princz.Outbox.Utils;

/// <summary>Throw helpers for what CommunityToolkit.Diagnostics.ThrowHelper does not cover: aggregate and not-implemented.</summary>
/// <remarks>The compiler still treats these calls as returning. Use a generic overload where a value or definite assignment is needed.</remarks>
[StackTraceHidden]
internal static class OutboxThrowHelper
{
    [DoesNotReturn] internal static T ThrowNotImplemented<T>(string message) => throw new NotImplementedException(message);

    [DoesNotReturn] internal static void ThrowAggregate(IEnumerable<Exception> errors) => throw new AggregateException(errors);
}
