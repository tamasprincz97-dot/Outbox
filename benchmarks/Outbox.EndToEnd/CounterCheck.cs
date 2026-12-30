using Princz.Outbox;

namespace Outbox.EndToEnd;

internal static partial class Program
{
    /// <summary>Checks the counters of the payload check without a broker or a database. check-reports.py runs it.</summary>
    private static int CheckCounters(IOutboxSerializer serializer)
    {
        var settings = Settings.Parse(["--messages", "1", "--warmup", "0", "--producer-batch", "1"]);
        var text = MakeText(serializer, settings.Bytes);

        // Only the end of a call is visible to the counters, so a check that overlaps the settlement is the V after the A.
        // V validates a delivery of the one measured message, A settles it, E announces the admitted count.
        foreach (var (order, calls) in new[] { ("EVA", 1), ("EVVA", 2), ("EVAV", 1), ("VAVE", 1), ("VVAVE", 2) })
        {
            var workload = new Workload(serializer, text, null, settings);
            var row = workload.Measured[0];
            var body = serializer.Serialize(row.Message).Content;
            if (order == "EVA") CheckEffectFailures(new Workload(serializer, text, null, settings), body);
            foreach (var step in order)
            {
                if (step == 'V') workload.Validate(row.Message.OutboxMessageId, workload.ContentType, body);
                else if (step == 'A') workload.Acknowledged(row);
                else workload.ExpectMeasuredAcks(1);
            }

            Verify(order, workload, calls);
        }

        // One warmup message and three offers, one of them dropped. Only measured checks up to the last admitted settlement count,
        // and nothing is published before it or without an admitted count (a canceled run announces none).
        foreach (var announceFirst in new[] { true, false })
        {
            var mixed = Settings.Parse(["--messages", "3", "--warmup", "1", "--producer-batch", "1"]);
            var workload = new Workload(serializer, text, null, mixed);
            if (announceFirst) workload.ExpectMeasuredAcks(2);
            foreach (var row in new[] { workload.Warmup[0], workload.Warmup[0], workload.Measured[0], workload.Measured[0] })
                Deliver(row);
            if (workload.ValidationThroughLastAck is not null)
                throw new InvalidOperationException("Counters were published before the last settlement.");
            Deliver(workload.Measured[1]);
            if (!announceFirst && workload.ValidationThroughLastAck is not null)
                throw new InvalidOperationException("Counters were published without an admitted count.");
            Deliver(workload.Measured[1]);
            if (!announceFirst) workload.ExpectMeasuredAcks(2);
            if (workload.ValidationThroughLastAck is not { Calls: 3, Repeats: 1 } seen || seen.DecodedBodyBytes != 3 * mixed.Bytes
                || workload.DuplicateDeliveriesObservedThroughLastAck != 1)
                throw new InvalidOperationException($"mixed: {workload.ValidationThroughLastAck}, expected 3 calls and 1 repeat.");

            void Deliver(Observation row)
            {
                workload.Validate(row.Message.OutboxMessageId, workload.ContentType, serializer.Serialize(row.Message).Content);
                workload.Acknowledged(row);
            }
        }

        // Overlapping deliveries: how many calls the last settlement covers is open, but they must be whole calls.
        for (var round = 0; round < 2000; round++)
        {
            var workload = new Workload(serializer, text, null, settings);
            var row = workload.Measured[0];
            var body = serializer.Serialize(row.Message).Content;
            workload.ExpectMeasuredAcks(1);
            Parallel.For(0, 4, _ =>
            {
                workload.Validate(row.Message.OutboxMessageId, workload.ContentType, body);
                workload.Acknowledged(row);
            });
            Verify($"overlap {round}", workload, null);
        }

        // Per-destination duplicate counters split healthy and hanging repeats cleanly.
        var splitSettings = Settings.Parse(["--messages", "10", "--warmup", "0", "--producer-batch", "1", "--offered-rate", "10",
            "--rabbit-queue", "quorum", "--destination-timeout-ms", "1000", "--hang-share-percent", "20", "--hang-after-seconds", "0",
            "--hang-duration-seconds", "1", "--hang-node", "qr-r3"]);
        var splitWorkload = new Workload(serializer, text, null, splitSettings);
        splitWorkload.Admit(splitWorkload.Measured);
        var hangingRow = splitWorkload.Measured.First(static r => r.IsHanging);
        var healthyRow = splitWorkload.Measured.First(static r => !r.IsHanging);
        splitWorkload.ExpectMeasuredAcks(2);
        var hangingBody = serializer.Serialize(new HangingBenchmarkEvent(hangingRow.Message.OutboxMessageId, hangingRow.Message.Text)).Content;
        var healthyBody = serializer.Serialize(healthyRow.Message).Content;
        splitWorkload.Validate(hangingRow.Message.OutboxMessageId, splitWorkload.ContentType, hangingBody);
        splitWorkload.Validate(hangingRow.Message.OutboxMessageId, splitWorkload.ContentType, hangingBody);
        splitWorkload.Validate(hangingRow.Message.OutboxMessageId, splitWorkload.ContentType, hangingBody);
        splitWorkload.Acknowledged(hangingRow);
        splitWorkload.Validate(healthyRow.Message.OutboxMessageId, splitWorkload.ContentType, healthyBody);
        splitWorkload.Validate(healthyRow.Message.OutboxMessageId, splitWorkload.ContentType, healthyBody);
        splitWorkload.Acknowledged(healthyRow);
        if (splitWorkload.HealthyDuplicatesThroughLastAck != 1 || splitWorkload.HangingDuplicatesThroughLastAck != 2
            || splitWorkload.DuplicateDeliveriesObservedThroughLastAck != 3)
            throw new InvalidOperationException($"Per-destination duplicates wrong: healthy={splitWorkload.HealthyDuplicatesThroughLastAck}, hanging={splitWorkload.HangingDuplicatesThroughLastAck}, total={splitWorkload.DuplicateDeliveriesObservedThroughLastAck}.");

        // Direct pause-start log capture must pick up destination names synchronously without relying on polling or saved put-offs.
        var pausedNames = new List<string>();
        using (var capture = new PauseLogCapture())
        {
            capture.Attach(pausedNames.Add);
            var log = capture.CreateLogger("Princz.Outbox.Outbox.BackgroundService.OutboxIsolationService");
            log.Log(Microsoft.Extensions.Logging.LogLevel.Warning, new Microsoft.Extensions.Logging.EventId(0, "LogDestinationPaused"),
                new KeyValuePair<string, object?>[] { new("Destination", "queue healthy-q"), new("{OriginalFormat}", "Destination {Destination} does not answer, the broker does. Its messages wait.") },
                null, static (_, _) => string.Empty);
            log.Log(Microsoft.Extensions.Logging.LogLevel.Warning, new Microsoft.Extensions.Logging.EventId(0, "OtherWarning"),
                new KeyValuePair<string, object?>[] { new("Destination", "queue ignored-q"), new("{OriginalFormat}", "Unrelated warning") },
                null, static (_, _) => string.Empty);
        }
        if (pausedNames.Count != 1 || pausedNames[0] != "queue healthy-q")
            throw new InvalidOperationException($"PauseLogCapture recorded unexpected destinations: [{string.Join(", ", pausedNames)}].");

        Console.WriteLine("The counters of the payload check are consistent.");
        return 0;

        void Verify(string order, Workload workload, int? calls)
        {
            var seen = workload.ValidationThroughLastAck ?? throw new InvalidOperationException($"{order}: no counters.");
            // Every call allocates the decoded text plus less than 3 KB, so the bytes tell how many calls they belong to.
            if ((calls ?? seen.Calls) != seen.Calls || seen.Repeats != seen.Calls - 1
                || workload.DuplicateDeliveriesObservedThroughLastAck != seen.Repeats
                || seen.DecodedBodyBytes != seen.Calls * settings.Bytes
                || seen.AllocatedBytes / (text.Length * sizeof(char)) != seen.Calls)
                throw new InvalidOperationException($"{order}: {seen}, "
                    + $"duplicates {workload.DuplicateDeliveriesObservedThroughLastAck}, expected calls {calls}.");
        }
    }
}
