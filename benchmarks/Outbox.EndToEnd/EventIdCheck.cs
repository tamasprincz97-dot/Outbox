using System.Collections.Concurrent;
using Princz.Outbox;

namespace Outbox.EndToEnd;

internal static partial class Program
{
    /// <summary>Checks without a broker or a database that a paced run's event id carries the time its request was admitted
    /// (--event-ids admitted), that --event-ids upfront keeps the id made before the warm-up (Q7, Q22), and that in both modes
    /// a measured event is known to the payload check only from its admission on.</summary>
    private static int CheckEventIds(IOutboxSerializer serializer)
    {
        foreach (var mode in new[] { "admitted", "upfront" })
        {
            // Groups of three, so one admission gives several events their ids at once.
            var settings = Settings.Parse(["--messages", "3000", "--warmup", "1", "--producer-batch", "3", "--offered-rate", "1000",
                "--event-ids", mode]);
            var workload = new Workload(serializer, MakeText(serializer, settings.Bytes), null, settings);
            var groups = workload.Measured.Chunk(settings.ProducerBatch).ToArray();
            if (!ReferenceEquals(Deliver(workload, workload.Warmup[0]), workload.Warmup[0]))
                throw new InvalidOperationException($"{mode}: the warm-up event is not known from the start.");
            if (!Rejected(workload, groups[0][0].Message))
                throw new InvalidOperationException($"{mode}: a measured event is known before its admission.");

            var made = groups[0].Select(static row => row.Message).ToArray();
            // Longer than the id's millisecond, so an id made at construction cannot pass for one made at admission.
            Thread.Sleep(50);
            var admittedAfter = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            workload.Admit(groups[0]);
            for (var index = 0; index < made.Length; index++)
            {
                var row = groups[0][index];
                var id = row.Message.OutboxMessageId;
                if (!ReferenceEquals(Deliver(workload, row), row))
                    throw new InvalidOperationException($"{mode}: a delivery of the admitted event {index} does not find its row.");
                if (mode == "upfront" && id != made[index].OutboxMessageId)
                    throw new InvalidOperationException("upfront: the id made before the warm-up was replaced.");
                if (mode == "admitted" && OutboxMessageIds.GetUnixMilliseconds(id) < admittedAfter)
                    throw new InvalidOperationException($"admitted: the id {id} carries a time before its admission.");
                if (mode == "admitted" && !Rejected(workload, made[index]))
                    throw new InvalidOperationException("admitted: the id made before the run is accepted.");
            }

            var kept = groups[0].Select(static row => row.Message.OutboxMessageId).ToArray();
            workload.Admit(groups[0]);
            if (!kept.SequenceEqual(groups[0].Select(static row => row.Message.OutboxMessageId)))
                throw new InvalidOperationException($"{mode}: a group offered again got new ids.");

            // Consumers validate deliveries while the schedule still admits groups.
            using var admittedGroups = new BlockingCollection<Observation[]>();
            var admission = Task.Run(() =>
            {
                foreach (var group in groups.Skip(1))
                {
                    workload.Admit(group);
                    admittedGroups.Add(group);
                }
                admittedGroups.CompleteAdding();
            });
            foreach (var group in admittedGroups.GetConsumingEnumerable())
            {
                foreach (var row in group)
                {
                    if (!ReferenceEquals(Deliver(workload, row), row))
                        throw new InvalidOperationException($"{mode}: a delivery during admission does not find its row.");
                }
            }
            admission.GetAwaiter().GetResult();
        }

        Console.WriteLine("Event ids carry the admission time and are kept on a retry, --event-ids upfront keeps the old ids, and both admit events alike.");
        return 0;

        Observation Deliver(Workload workload, Observation row) =>
            workload.Validate(row.Message.OutboxMessageId, workload.ContentType, serializer.Serialize(row.Message).Content);

        bool Rejected(Workload workload, BenchmarkEvent message)
        {
            try
            {
                workload.Validate(message.OutboxMessageId, workload.ContentType, serializer.Serialize(message).Content);
                return false;
            }
            catch (InvalidDataException)
            {
                return true;
            }
        }
    }
}
