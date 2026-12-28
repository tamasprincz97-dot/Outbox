using Princz.Outbox;

namespace Outbox.EndToEnd;

internal static partial class Program
{
    /// <summary>Checks without a broker or a database that a paced run's event id carries the time its request was admitted
    /// (--event-ids admitted), and that --event-ids upfront keeps the id made before the warm-up (Q7, Q22).</summary>
    private static int CheckEventIds(IOutboxSerializer serializer)
    {
        foreach (var mode in new[] { "admitted", "upfront" })
        {
            var settings = Settings.Parse(["--messages", "2", "--warmup", "0", "--producer-batch", "1", "--offered-rate", "10",
                "--event-ids", mode]);
            var workload = new Workload(serializer, MakeText(serializer, settings.Bytes), null, settings);
            var row = workload.Measured[1];
            var made = row.Message.OutboxMessageId;
            // Longer than the id's millisecond, so an id made at construction cannot pass for one made at admission.
            Thread.Sleep(50);
            var admittedAfter = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            workload.Admit([row]);
            var id = row.Message.OutboxMessageId;
            var body = serializer.Serialize(row.Message).Content;
            if (mode == "admitted")
            {
                if (OutboxMessageIds.GetUnixMilliseconds(id) < admittedAfter)
                    throw new InvalidOperationException($"admitted: the id {id} carries a time before its admission.");
                if (!ReferenceEquals(workload.Validate(id, workload.ContentType, body), row))
                    throw new InvalidOperationException("admitted: a delivery of the new id does not find its row.");
                try
                {
                    workload.Validate(made, workload.ContentType, body);
                    throw new InvalidOperationException("admitted: the id made before the run is still accepted.");
                }
                catch (InvalidDataException) { }
            }
            else if (id != made)
                throw new InvalidOperationException("upfront: the id made before the warm-up was replaced.");
        }

        Console.WriteLine("Event ids carry the admission time, and --event-ids upfront keeps the old ids.");
        return 0;
    }
}
