using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;

namespace Princz.Outbox;

/// <summary>Throw helpers for what CommunityToolkit.Diagnostics.ThrowHelper does not cover: aggregate.</summary>
/// <remarks>The compiler still treats these calls as returning. Use a generic overload where a value or definite assignment is needed.</remarks>
[StackTraceHidden]
internal static class OutboxThrowHelper
{
    [DoesNotReturn]
    internal static void ThrowAggregate(IEnumerable<Exception> errors)
    {
        AggregateException failure = new(errors);
        throw failure;
    }
}
