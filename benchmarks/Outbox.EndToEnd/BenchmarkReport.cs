using System.Diagnostics;
using System.Runtime;
using System.Runtime.InteropServices;
using System.Text.Json;
using Outbox.Net11RuntimeAsync;
using Princz.Outbox.Threading;

namespace Outbox.EndToEnd;

internal static partial class Program
{
    private sealed record Latency(int Samples, double Min, double P50, double P95, double P99);
    private sealed record WindowCounts(int Offered, int ProducerCommitted, int FirstHandlerEntries, int BusinessCommitted,
        int Acknowledged, Latency? EntryLatencyByCommitCohort);

    // The shared-pool builder's counters (Stage 1), the GC's counts and the whole process's CPU time and allocated bytes
    // (the .NET 11 runtime-async plan), read together at the edges of the measured window.
    private sealed record RunSnapshot(BoxPoolSnapshot BoxPools, int Gen0, int Gen1, int Gen2, TimeSpan GcPause, TimeSpan Cpu,
        long AllocatedBytes)
    {
        public static RunSnapshot Take() => new(BoxPoolDiagnostics.Snapshot(), GC.CollectionCount(0), GC.CollectionCount(1),
            GC.CollectionCount(2), GC.GetTotalPauseDuration(), Process.GetCurrentProcess().TotalProcessorTime,
            GC.GetTotalAllocatedBytes(true));
    }

    private static async Task WriteReportAsync(Workload workload, Settings settings, string resourceName, long startedAt,
        ProducerRun producerRun, string dispatchSynchronousCommit, DispatchCapture? dispatchTrace, PostgresDisk postgresDisk,
        RunSnapshot afterWarmup, RunSnapshot afterFinal, CancellationToken ct)
    {
        var admitted = workload.Measured.Where(static row => row.ProducerCommitAt != 0).ToArray();
        if (admitted.Length != producerRun.AdmittedMessages
            || admitted.Any(static row => row.FirstHandlerAt == 0 || row.BusinessCommitAt == 0 || row.AcknowledgedAt == 0))
            throw new InvalidOperationException("The measured cohort did not enter, commit, and settle exactly as expected.");

        var results = admitted.Select(row => new
        {
            messageId = row.Message.OutboxMessageId,
            producerOperationId = row.ProducerOperationId == Guid.Empty ? (Guid?)null : row.ProducerOperationId,
            scheduledAtMs = row.ScheduledAt == 0 ? (double?)null : Elapsed(startedAt, row.ScheduledAt),
            offeredAtMs = row.OfferedAt == 0 ? (double?)null : Elapsed(startedAt, row.OfferedAt),
            producerCommitAtMs = Elapsed(startedAt, row.ProducerCommitAt),
            brokerReceivedAtMs = Elapsed(startedAt, row.BrokerReceivedAt),
            decodeFinishedAtMs = Elapsed(startedAt, row.DecodeFinishedAt),
            firstHandlerAtMs = Elapsed(startedAt, row.FirstHandlerAt),
            businessCommitAtMs = Elapsed(startedAt, row.BusinessCommitAt),
            acknowledgedAtMs = Elapsed(startedAt, row.AcknowledgedAt),
            handlerAttempts = row.HandlerAttempts,
            insertToBusinessCommitMs = Elapsed(row.InsertStartedAt, row.BusinessCommitAt),
            producerTransactionMs = Elapsed(row.InsertStartedAt, row.ProducerCommitAt),
            scheduledToProducerCommitMs = row.ScheduledAt == 0 ? (double?)null : Elapsed(row.ScheduledAt, row.ProducerCommitAt),
            producerCommitToFirstHandlerMs = Elapsed(row.ProducerCommitAt, row.FirstHandlerAt),
            insertToFirstHandlerMs = Elapsed(row.InsertStartedAt, row.FirstHandlerAt),
            handlerEntryToBusinessCommitMs = Elapsed(row.FirstHandlerAt, row.BusinessCommitAt),
            businessCommitToAcknowledgementMs = Elapsed(row.BusinessCommitAt, row.AcknowledgedAt),
            insertToAckMs = Elapsed(row.InsertStartedAt, row.AcknowledgedAt)
        }).ToArray();

        var end = producerRun.OfferWindowEnd;
        var midpoint = startedAt + (end - startedAt) / 2;
        var paced = settings.OfferedRate > 0;
        var seconds = Stopwatch.GetElapsedTime(startedAt, end).TotalSeconds;
        var firstHalf = paced ? CountWindow(workload.Measured, startedAt, midpoint) : null;
        var secondHalf = paced ? CountWindow(workload.Measured, midpoint, end) : null;
        var windowEntries = (firstHalf?.FirstHandlerEntries ?? 0) + (secondHalf?.FirstHandlerEntries ?? 0);
        var windowCommits = (firstHalf?.ProducerCommitted ?? 0) + (secondHalf?.ProducerCommitted ?? 0);
        var offersInWindow = (firstHalf?.Offered ?? 0) + (secondHalf?.Offered ?? 0);
        int CountOutstanding(long cutoff) => admitted.Count(row => row.ProducerCommitAt < cutoff && row.FirstHandlerAt >= cutoff);
        var backlogAtStart = paced ? CountOutstanding(startedAt) : (int?)null;
        var backlogAtMidpoint = paced ? CountOutstanding(midpoint) : (int?)null;
        var backlogAtEnd = paced ? CountOutstanding(end) : (int?)null;
        var backlogSlopeFirstHalf = (backlogAtMidpoint - backlogAtStart) / Stopwatch.GetElapsedTime(startedAt, midpoint).TotalSeconds;
        var backlogSlope = (backlogAtEnd - backlogAtMidpoint) / Stopwatch.GetElapsedTime(midpoint, end).TotalSeconds;
        var dropped = workload.Measured.Length - admitted.Length;
        // The schedule drops entire groups. At most the final group of the measured cohort is partial.
        var producerTransactions = (admitted.Length + settings.ProducerBatch - 1) / settings.ProducerBatch;
        var firstCommit = admitted.Min(static row => row.ProducerCommitAt);
        var lastHandler = admitted.Max(static row => row.FirstHandlerAt);
        var lastProducerCommit = admitted.Max(static row => row.ProducerCommitAt);
        var lastBusinessCommit = admitted.Max(static row => row.BusinessCommitAt);
        var lastAck = admitted.Max(static row => row.AcknowledgedAt);
        var cohortEntryRate = lastHandler > firstCommit
            ? admitted.Length / Stopwatch.GetElapsedTime(firstCommit, lastHandler).TotalSeconds
            : (double?)null;
        bool? sustainableScreen = null;
        if (paced && settings.P99BudgetMilliseconds > 0)
        {
            sustainableScreen = dropped == 0 && offersInWindow >= workload.Measured.Length * 0.98
                && windowCommits >= admitted.Length * 0.98 && windowEntries >= windowCommits * 0.98
                && backlogSlopeFirstHalf <= settings.OfferedRate * 0.01 && backlogSlope <= settings.OfferedRate * 0.01
                && firstHalf?.EntryLatencyByCommitCohort?.P99 <= settings.P99BudgetMilliseconds
                && secondHalf?.EntryLatencyByCommitCohort?.P99 <= settings.P99BudgetMilliseconds;
        }

        var report = new
        {
            resourceName,
            broker = settings.Broker,
            codec = settings.Codec,
            inbox = settings.Inbox,
            outboxLayout = settings.OutboxLayout,
            outboxCompletion = settings.OutboxCompletionMode,
            outboxWriter = settings.OutboxWriter.ToString(),
            includedProducerBusinessWrite = true,
            producerBusinessMode = settings.ProducerBusinessMode,
            producerTransactions,
            producerBusinessRows = settings.OneBusinessWritePerTransaction ? producerTransactions : admitted.Length,
            encodedBodyBytes = settings.Bytes,
            payloadProfile = workload.FixtureSha256 is null
                ? "deterministic base64url text with a distinct ULID per message"
                : "fixed business fixture text with a distinct ULID per message",
            payloadSeed = workload.FixtureSha256 is null ? 0xBEEF : (int?)null,
            payloadFixtureSha256 = workload.FixtureSha256,
            messages = settings.Messages,
            warmup = settings.Warmup,
            producerBatch = settings.ProducerBatch,
            publishParallelism = settings.PublishParallelism,
            consumers = settings.Consumers,
            inboxBatch = settings.InboxBatch,
            inboxGroupHistogram = workload.InboxGroupSizes.Select((count, size) => new { size, count }).Where(static group => group.count > 0),
            inboxLockTimeoutMs = settings.InboxLockTimeoutMilliseconds,
            prefetch = settings.Prefetch,
            concurrentBatches = settings.ConcurrentBatches,
            batchSize = settings.BatchSize,
            batchPublish = settings.BatchPublish,
            claimWithSave = settings.ClaimWithSave,
            settings.CommitWithInsert,
            settings.DispatchDataSource,
            settings.DispatchNoReset,
            settings.AsyncDispatchCommit,
            dispatchSynchronousCommit,
            settings.WakeMode,
            pollMs = settings.PollMilliseconds,
            producers = settings.Producers,
            producerQueueGroups = settings.ProducerQueue,
            channels = settings.Channels,
            separateConnection = settings.SeparateConnection,
            rabbitQueue = settings.RabbitQueue,
            kafkaPartitions = settings.KafkaPartitions,
            kafkaReplicas = settings.KafkaReplicas,
            kafkaOrdered = settings.KafkaOrdered,
            kafkaLingerMs = settings.KafkaLingerMilliseconds,
            kafkaCommitEvery = settings.KafkaCommitEvery,
            kafkaCommitMs = settings.KafkaCommitMilliseconds,
            kafkaFlush = settings.KafkaFlush,
            jetStreamReplicas = settings.JetStreamReplicas,
            runtime = RuntimeInformation.FrameworkDescription,
            os = RuntimeInformation.OSDescription,
            processorCount = Environment.ProcessorCount,
            serverGc = GCSettings.IsServerGC,
            postgresFsync = "on",
            // run-matrix.ps1 rejects a report without synchronous_commit=on, so an --async-commit run never becomes a matrix result.
            postgresSynchronousCommit = settings.AsyncCommit ? "off" : "on",
            settings.AsyncCommit,
            postgresDisk,
            sourceCommit = Environment.GetEnvironmentVariable("OUTBOX_BENCHMARK_SOURCE_COMMIT"),
            producerRollbackProbePassed = settings.ProbeProducerRollback,
            inboxReplayProbePassed = settings.ProbeInboxReplay,
            brokerRedeliveryProbePassed = settings.ProbeBrokerRedelivery,
            offeredMessagesPerSecond = settings.OfferedRate,
            offeredMessages = workload.Measured.Length,
            admittedMessages = admitted.Length,
            droppedBeforeCommit = dropped,
            measurementWindowSeconds = paced ? seconds : (double?)null,
            measuredFirstHalf = firstHalf,
            measuredSecondHalf = secondHalf,
            offersInMeasurementWindow = paced ? offersInWindow : (int?)null,
            handlerEntriesInMeasurementWindow = paced ? windowEntries : (int?)null,
            committedToEntryBacklogAtWindowStart = backlogAtStart,
            committedToEntryBacklogAtMidpoint = backlogAtMidpoint,
            committedToEntryBacklogAtWindowEnd = backlogAtEnd,
            committedToEntryBacklogSlopeInFirstHalf = backlogSlopeFirstHalf,
            committedToEntryBacklogSlopeInSecondHalf = backlogSlope,
            p99BudgetMs = settings.P99BudgetMilliseconds,
            sustainableScreen,
            producerScheduleLagMs = paced
                ? Summarize(workload.Measured.Select(static row => Elapsed(row.ScheduledAt, row.OfferedAt))) : null,
            scheduledToProducerCommitMs = paced
                ? Summarize(admitted.Select(static row => Elapsed(row.ScheduledAt, row.ProducerCommitAt))) : null,
            firstBusinessHandlerEntries = results.Length,
            firstBusinessHandlerMessagesPerSecond = paced ? windowEntries / seconds : cohortEntryRate,
            firstBusinessHandlerCohortMessagesPerSecond = cohortEntryRate,
            producerCommitToFirstHandlerMs = Summarize(results.Select(static row => row.producerCommitToFirstHandlerMs)),
            insertToFirstHandlerMs = Summarize(results.Select(static row => row.insertToFirstHandlerMs)),
            negativeProducerCommitToFirstHandlerCount = results.Count(static row => row.producerCommitToFirstHandlerMs < 0),
            handlerEntryToBusinessCommitMs = Summarize(results.Select(static row => row.handlerEntryToBusinessCommitMs)),
            handlerAttempts = results.Sum(static row => row.handlerAttempts),
            drainToFirstHandlerMs = Math.Max(0, Elapsed(lastProducerCommit, lastHandler)),
            drainToBusinessCommitMs = Math.Max(0, Elapsed(lastProducerCommit, lastBusinessCommit)),
            drainToAcknowledgementMs = Math.Max(0, Elapsed(lastProducerCommit, lastAck)),
            businessCommitted = results.Length,
            businessCommitBoundary = "inbox processor returned after durable commit and session disposal",
            producerMessagesPerSecond = results.Length / Stopwatch.GetElapsedTime(startedAt, lastProducerCommit).TotalSeconds,
            businessCommittedMessagesPerSecond = results.Length / Stopwatch.GetElapsedTime(startedAt, lastBusinessCommit).TotalSeconds,
            ackBoundary = settings.Broker switch
            {
                "rabbitmq" or "rabbitmq-amqp10" => "consumer ack submission",
                "jetstream" => "consumer ack reply",
                _ => "offset commit reply"
            },
            acknowledgedMessagesPerSecond = results.Length / Stopwatch.GetElapsedTime(startedAt, lastAck).TotalSeconds,
            insertToBusinessCommitMs = Summarize(results.Select(static row => row.insertToBusinessCommitMs)),
            businessCommitToAcknowledgementMs = Summarize(results.Select(static row => row.businessCommitToAcknowledgementMs)),
            duplicateDeliveriesObservedThroughLastAck = workload.DuplicateDeliveriesObservedThroughLastAck,
            // Stage 1's shared-pool builder: every pool after the warm-up's database check, after the measured run's
            // database check, and the measured window's share. Empty when no method uses the builder.
            boxPools = new
            {
                afterWarmup = afterWarmup.BoxPools,
                afterFinal = afterFinal.BoxPools,
                delta = new BoxPoolSnapshot(
                    [.. afterFinal.BoxPools.Pools.Select(after =>
                        Subtract(after, afterWarmup.BoxPools.Pools.FirstOrDefault(before => before.Name == after.Name)))],
                    Subtract(afterFinal.BoxPools.Total, afterWarmup.BoxPools.Total))
            },
            // The measured window's collections and pause time, between the same two points.
            gc = new
            {
                gen0 = afterFinal.Gen0 - afterWarmup.Gen0,
                gen1 = afterFinal.Gen1 - afterWarmup.Gen1,
                gen2 = afterFinal.Gen2 - afterWarmup.Gen2,
                pauseMs = (afterFinal.GcPause - afterWarmup.GcPause).TotalMilliseconds
            },
            // The whole process (producers, Npgsql, inbox, consumers, dispatcher) between the same two points, so a change in
            // the publishers alone is diluted by everything else.
            cpu = new
            {
                cpuMs = (afterFinal.Cpu - afterWarmup.Cpu).TotalMilliseconds,
                allocatedBytes = afterFinal.AllocatedBytes - afterWarmup.AllocatedBytes,
                cpuMicrosecondsPerMessage = admitted.Length == 0 ? (double?)null
                    : (afterFinal.Cpu - afterWarmup.Cpu).TotalMicroseconds / admitted.Length,
                allocatedBytesPerMessage = admitted.Length == 0 ? (double?)null
                    : (double)(afterFinal.AllocatedBytes - afterWarmup.AllocatedBytes) / admitted.Length
            },
            arm = ArmCheck.Collect(),
            dispatchTrace = dispatchTrace is null ? null : new
            {
                dispatchTrace.SampleEvery,
                dispatchTrace.DispatchBatchesObserved,
                dispatchTrace.WorkerWakesObserved,
                batchesCaptured = dispatchTrace.Batches.Length,
                workerWakesCaptured = dispatchTrace.WorkerWakeAtMs.Length
            }
        };

        var options = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
        if (settings.Output is { } path)
        {
            // The runner only treats a run as successful once the raw report is available.
            await using var output = File.Create(path);
            await JsonSerializer.SerializeAsync(output, new { report, results, dispatchTrace }, options, ct);
        }

        options = new JsonSerializerOptions(options) { WriteIndented = true };
        Console.WriteLine(JsonSerializer.Serialize(report, options));
    }

    private static async Task SaveIncompleteReportAsync(Workload workload, Settings settings, string resourceName, Exception error)
    {
        var rows = workload.Measured;
        var reached = rows.Where(static row => row.OfferedAt != 0 || row.ProducerAdmittedAt != 0).ToArray();
        var entriesWithCommit = reached.Where(static row => row.ProducerCommitAt != 0 && row.FirstHandlerAt != 0).ToArray();
        var report = new
        {
            status = "incomplete",
            resourceName,
            settings.Broker,
            settings.Inbox,
            error = error.Message,
            planned = rows.Length,
            offered = settings.OfferedRate == 0 ? (int?)null : rows.Count(static row => row.OfferedAt != 0),
            admitted = rows.Count(static row => row.ProducerAdmittedAt != 0),
            producerCommitted = rows.Count(static row => row.ProducerCommitAt != 0),
            pendingProducerCommit = rows.Count(static row => row.ProducerAdmittedAt != 0 && row.ProducerCommitAt == 0),
            pendingFirstHandler = rows.Count(static row => row.ProducerCommitAt != 0 && row.FirstHandlerAt == 0),
            pendingBusinessCommit = rows.Count(static row => row.ProducerCommitAt != 0 && row.BusinessCommitAt == 0),
            pendingSettlement = rows.Count(static row => row.ProducerCommitAt != 0 && row.AcknowledgedAt == 0),
            observedProducerCommitToFirstHandlerMs = Summarize(entriesWithCommit.Select(static row =>
                Elapsed(row.ProducerCommitAt, row.FirstHandlerAt)))
        };
        var results = reached.Select(static row => new
        {
            messageId = row.Message.OutboxMessageId,
            admitted = row.ProducerAdmittedAt != 0,
            producerCommitted = row.ProducerCommitAt != 0,
            firstHandlerEntered = row.FirstHandlerAt != 0,
            businessCommitted = row.BusinessCommitAt != 0,
            settled = row.AcknowledgedAt != 0
        });
        try
        {
            await using var output = File.Create(settings.Output + ".incomplete.json");
            await JsonSerializer.SerializeAsync(output, new { report, results },
                new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        }
        catch (Exception outputError)
        {
            Console.Error.WriteLine($"The partial report could not be saved: {outputError.Message}");
        }
    }

    // The counts of the measured phase. A pool first used in it has no earlier record (default, all zero). The peaks count
    // from process start, so they keep the later snapshot's values.
    private static BoxPoolCounters Subtract(BoxPoolCounters after, BoxPoolCounters before) => after with
    {
        Rented = after.Rented - before.Rented,
        Missed = after.Missed - before.Missed,
        Returned = after.Returned - before.Returned,
        Dropped = after.Dropped - before.Dropped,
        Retained = after.Retained - before.Retained,
        Contended = after.Contended - before.Contended
    };

    private static WindowCounts CountWindow(Observation[] rows, long start, long end)
    {
        bool InWindow(long timestamp) => timestamp >= start && timestamp < end;
        var commits = rows.Where(row => InWindow(row.ProducerCommitAt)).ToArray();
        return new WindowCounts(rows.Count(row => InWindow(row.OfferedAt)), commits.Length,
            rows.Count(row => InWindow(row.FirstHandlerAt)), rows.Count(row => InWindow(row.BusinessCommitAt)),
            rows.Count(row => InWindow(row.AcknowledgedAt)),
            Summarize(commits.Select(static row => Elapsed(row.ProducerCommitAt, row.FirstHandlerAt))));
    }

    private static Latency? Summarize(IEnumerable<double> observations)
    {
        var sorted = observations.Order().ToArray();
        return sorted.Length == 0 ? null
            : new Latency(sorted.Length, sorted[0], Percentile(sorted, .50), Percentile(sorted, .95), Percentile(sorted, .99));
    }
}
