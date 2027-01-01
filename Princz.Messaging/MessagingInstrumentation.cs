using System.Diagnostics;
using Princz.Outbox;

namespace Princz.Messaging;

/// <summary>What an application gives to OpenTelemetry to see the work of its handlers.</summary>
/// <remarks>
/// <code>
/// builder.Services.AddOpenTelemetry()
///     .WithTracing(t => t.AddSource(MessagingInstrumentation.ActivitySourceName, OutboxInstrumentation.ActivitySourceName))
///     .WithMetrics(m => m.AddMeter(MessagingInstrumentation.MeterName));
/// </code>
/// <para>The span <c>inbox.process</c> covers a group from the first handler to the commit. For one message its parent is the span that
/// published the message, so the sampler can follow the decision of the publisher. For several messages it begins a trace of its own, with a
/// link to each publisher, and the sampler decides anew.</para>
/// <para>An event that a handler publishes belongs to the trace of the message that was handled, also when the span has another trace or was
/// not sampled. Without a listener on the source nothing is read, and an event has a trace only when the handler starts an activity.</para>
/// </remarks>
public static class MessagingInstrumentation
{
    /// <summary>The source of the span <c>inbox.process</c>. Value: <c>"Princz.Messaging"</c>.</summary>
    public const string ActivitySourceName = "Princz.Messaging";

    /// <summary>The meter of the <c>inbox.*</c> metrics, which is <see cref="OutboxInstrumentation.MeterName"/>.</summary>
    public const string MeterName = OutboxInstrumentation.MeterName;

    internal const string ProcessSpanName = "inbox.process";

    internal static readonly ActivitySource ActivitySource = new(ActivitySourceName, "1.0.0");
}
