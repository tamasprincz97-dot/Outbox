using System.Diagnostics;
using Princz.Outbox;

namespace Princz.Messaging;

// The span of a group. What a listener does wrong changes nothing for the messages.
internal sealed partial class GroupProcessor
{
    private readonly List<ActivityLink> _links = [];
    private Activity? _activity;
    // Why the first message failed for good, or why the group goes back. For the span.
    private Exception? _error;

    /// <summary>What the transport says about itself on each span, or null.</summary>
    internal KeyValuePair<string, object?>[]? Tags { get; set; }

    private void StartActivity(List<Delivery> group)
    {
        _activity = null;
        var source = MessagingInstrumentation.ActivitySource;
        if (!source.HasListeners()) return;
        try
        {
            // It would become the parent of a span without one.
            Activity.Current = null;
            foreach (var delivery in group) delivery.ReadTrace();
            if (group.Count == 1)
            {
                _activity = source.StartActivity(MessagingInstrumentation.ProcessSpanName, ActivityKind.Consumer, group[0].Trace, Tags);
                return;
            }
            foreach (var delivery in group)
                if (delivery.Original is null && delivery.Trace != default) _links.Add(new(delivery.Trace));
            _activity = source.StartActivity(MessagingInstrumentation.ProcessSpanName, ActivityKind.Consumer, default(ActivityContext), Tags, _links);
        }
        catch (Exception)
        {
            // It can have been started before the listener threw, and nobody would stop it.
            Activity.Current = null;
        }
        finally
        {
            _links.Clear();
        }
    }

    /// <summary>Ends the span of a group that is settled.</summary>
    /// <param name="activity">The span, which another processor can have started, or null.</param>
    /// <param name="group">The group, after <see cref="Finish"/>.</param>
    /// <param name="canceled">Whether the service stops. What goes back because of that is no error.</param>
    private void EndActivity(Activity? activity, List<Delivery> group, bool canceled)
    {
        var error = _error;
        _error = null;
        if (activity is null) return;
        try
        {
            if (canceled && !group.Exists(delivery => delivery.Settlement is Settlement.Reject or Settlement.DeadLetter)) error = null;
            if (activity.IsAllDataRequested) Describe(activity, group, error);
            activity.Stop();
        }
        catch (Exception) { /* The group is settled. */ }
    }

    private static void Describe(Activity activity, List<Delivery> group, Exception? error)
    {
        activity.SetTag("messaging.operation.name", "process");
        activity.SetTag("messaging.operation.type", "process");
        activity.SetTag("inbox.handler", group[0].Route.HandlerType.FullName);
        if (group.Count == 1) activity.SetTag("messaging.message.id", group[0].MessageId.ToString());
        else activity.SetTag("messaging.batch.message_count", group.Count);

        // A loop and not TrueForAll, which would make a closure for each span.
        var first = OutcomeOf(group[0]);
        var same = 1;
        while (same < group.Count && OutcomeOf(group[same]) == first) same++;
        if (same == group.Count)
        {
            activity.SetTag("inbox.outcome", first);
        }
        else
        {
            activity.SetTag("inbox.outcome", "mixed");
            foreach (var outcome in group.CountBy(OutcomeOf)) activity.SetTag($"inbox.outcome.{outcome.Key}", outcome.Value);
        }

        if (error is null) return;
        // Without its message, which can hold what the customer wrote.
        activity.SetTag("error.type", (error is HandlerTimeoutException ? typeof(TimeoutException) : error.GetType()).FullName);
        activity.SetStatus(ActivityStatusCode.Error);
    }

    private static string OutcomeOf(Delivery delivery) => delivery.Settlement switch
    {
        Settlement.Acknowledge => delivery.Duplicate ? "duplicate" : "acknowledged",
        Settlement.Reject => "rejected",
        Settlement.DeadLetter => "dead_lettered",
        _ => "returned",
    };
}
