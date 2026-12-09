// Polyfill of an internal BCL attribute; see OutboxAsyncLowering.cs for where it is compiled.

namespace System.Runtime.CompilerServices;

/// <summary>
/// Polyfill of the BCL's internal attribute that Roslyn reads by name: it decides, per method, whether the method is
/// lowered as runtime async, whatever the project's runtime-async feature flag and the method's builder say.
/// </summary>
/// <param name="runtimeAsync"><see langword="true"/> for runtime async, <see langword="false"/> for the classic state machine.</param>
[AttributeUsage(AttributeTargets.Method, Inherited = false)]
internal sealed class RuntimeAsyncMethodGenerationAttribute(bool runtimeAsync) : Attribute
{
    /// <summary>Gets a value indicating whether the method is lowered as runtime async.</summary>
    public bool RuntimeAsync => runtimeAsync;
}
