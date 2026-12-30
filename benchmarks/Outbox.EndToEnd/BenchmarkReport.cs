using System.Diagnostics;
using System.Runtime;
using System.Runtime.InteropServices;
using System.Text.Json;
using Princz.Outbox.Threading;

namespace Outbox.EndToEnd;

internal static partial class Program
{
    private sealed record Latency(int Samples, double Mean, double Min, double P50, double P95, double P99, double P999, double Max);
    private sealed record WindowCounts(int Offered, int ProducerCommitted, int FirstHandlerEntries, int BusinessCommitted,
        int Acknowledged, Latency? EntryLatencyByCommitCohort, Latency? ScheduledToProducerCommit, Latency? ScheduledToBusinessCommit);

    // The shared-pool builder's counters (Stage 1), the GC's counts, the whole process's CPU time and allocated bytes
    // (the .NET 11 runtime-async plan), and the JIT's time and method count, user and kernel CPU, thread-pool work items
    // and lock contentions (review B16, so the window's CPU can be split from tiering), read together at the edges of the
    // measured window.
    private sealed record RunSnapshot(BoxPoolSnapshot BoxPools, int Gen0, int Gen1, int Gen2, TimeSpan GcPause, TimeSpan Cpu,
        long AllocatedBytes, TimeSpan UserCpu, TimeSpan KernelCpu, TimeSpan JitTime, long JitMethods, long ThreadPoolWorkItems,
        long LockContentions)
    {
        public static RunSnapshot Take()
        {
            var usage = Environment.CpuUsage;
            return new(BoxPoolDiagnostics.Snapshot(), GC.CollectionCount(0), GC.CollectionCount(1),
                GC.CollectionCount(2), GC.GetTotalPauseDuration(), Process.GetCurrentProcess().TotalProcessorTime,
                GC.GetTotalAllocatedBytes(true), usage.UserTime, usage.PrivilegedTime, JitInfo.GetCompilationTime(),
                JitInfo.GetCompiledMethodCount(), ThreadPool.CompletedWorkItemCount, Monitor.LockContentionCount);
        }
    }

    /// <summary>A measurement boundary: when it was crossed and the process counters read there.</summary>
    private sealed record ScopeBoundary(long At, RunSnapshot Snapshot)
    {
        public static ScopeBoundary Take()
        {
            var snapshot = RunSnapshot.Take();
            return new(Stopwatch.GetTimestamp(), snapshot);
        }
    }

    /// <summary>The process counters between two boundaries (review finding 4: load, drain and verification apart).</summary>
    private sealed record ProcessScope(double Seconds, double CpuMs, long AllocatedBytes, int Gen0, int Gen1, int Gen2,
        double GcPauseMs, double UserCpuMs, double KernelCpuMs, double JitMs, long JitMethods, long ThreadPoolWorkItems,
        long LockContentions)
    {
        public static ProcessScope Between(ScopeBoundary from, ScopeBoundary to)
        {
            var (a, b) = (from.Snapshot, to.Snapshot);
            return new(Stopwatch.GetElapsedTime(from.At, to.At).TotalSeconds, (b.Cpu - a.Cpu).TotalMilliseconds,
                b.AllocatedBytes - a.AllocatedBytes, b.Gen0 - a.Gen0, b.Gen1 - a.Gen1, b.Gen2 - a.Gen2,
                (b.GcPause - a.GcPause).TotalMilliseconds, (b.UserCpu - a.UserCpu).TotalMilliseconds,
                (b.KernelCpu - a.KernelCpu).TotalMilliseconds, (b.JitTime - a.JitTime).TotalMilliseconds,
                b.JitMethods - a.JitMethods, b.ThreadPoolWorkItems - a.ThreadPoolWorkItems,
                b.LockContentions - a.LockContentions);
        }
    }

    /// <summary>The report's cpu object, the same shape before and after the scopes were split.</summary>
    private sealed record CpuWindow(double CpuMs, long AllocatedBytes, double? CpuMicrosecondsPerMessage,
        double? AllocatedBytesPerMessage, double UserCpuMs, double KernelCpuMs, double JitMs, long JitMethods,
        long ThreadPoolWorkItems, long LockContentions)
    {
        public static CpuWindow Between(RunSnapshot a, RunSnapshot b, int messages) => new((b.Cpu - a.Cpu).TotalMilliseconds,
            b.AllocatedBytes - a.AllocatedBytes, messages == 0 ? null : (b.Cpu - a.Cpu).TotalMicroseconds / messages,
            messages == 0 ? null : (double)(b.AllocatedBytes - a.AllocatedBytes) / messages,
            (b.UserCpu - a.UserCpu).TotalMilliseconds, (b.KernelCpu - a.KernelCpu).TotalMilliseconds,
            // Tiering inside the window: its share of cpuMs is JIT work, not the steady path.
            (b.JitTime - a.JitTime).TotalMilliseconds, b.JitMethods - a.JitMethods,
            b.ThreadPoolWorkItems - a.ThreadPoolWorkItems, b.LockContentions - a.LockContentions);
    }

    /// <summary>The report's gc object, the same shape before and after the scopes were split.</summary>
    private sealed record GcWindow(int Gen0, int Gen1, int Gen2, double PauseMs)
    {
        public static GcWindow Between(RunSnapshot a, RunSnapshot b) =>
            new(b.Gen0 - a.Gen0, b.Gen1 - a.Gen1, b.Gen2 - a.Gen2, (b.GcPause - a.GcPause).TotalMilliseconds);
    }

    /// <summary>One second of the measured run, from its start: what was offered, dropped, committed and entered, and the
    /// two latency legs of the messages scheduled (first leg) or committed (second leg) in it.</summary>
    private sealed record StallSecond(int Second, int Offered, int Dropped, int ProducerCommitted, int FirstHandlerEntries,
        double? ScheduledToProducerCommitP99Ms, double? ScheduledToProducerCommitMaxMs, double? ProducerCommitToFirstHandlerP99Ms,
        double? ProducerCommitToFirstHandlerMaxMs);

    private static async Task WriteReportAsync(Workload workload, Settings settings, string resourceName, long startedAt,
        ProducerRun producerRun, string dispatchSynchronousCommit, DispatchCapture? dispatchTrace, PostgresDisk postgresDisk,
        ScopeBoundary start, ScopeBoundary afterDatabaseCheck, ScopeBoundary verificationEnd,
        DispatchBatchSizeCapture dispatchBatchSizes, InboxMetricsCapture inboxMetrics, string? statementsNote,
        ProducerDiagnosticsSummary? producerDiagnostics, RunExtras extras, CancellationToken ct)
    {
        // The headline cpu, gc and boxPools figures cover load and drain only (measurementScope). Older reports have no
        // measurementScope and ended after the database check; the ...IncludingVerification values reproduce that window.
        var afterWarmup = start.Snapshot;
        var afterDrain = producerRun.DrainEnd.Snapshot;
        var admitted = workload.Measured.Where(static row => row.ProducerCommitAt != 0).ToArray();
        if (admitted.Length != producerRun.AdmittedMessages
            || admitted.Any(static row => row.FirstHandlerAt == 0 || row.BusinessCommitAt == 0 || row.AcknowledgedAt == 0))
            throw new EffectException("The measured cohort did not enter, commit, and settle exactly as expected.");

        var results = admitted.Select(row => new
        {
            messageId = row.Message.OutboxMessageId,
            producerOperationId = row.ProducerOperationId == Guid.Empty ? (Guid?)null : row.ProducerOperationId,
            scheduledAtMs = row.ScheduledAt == 0 ? (double?)null : Elapsed(startedAt, row.ScheduledAt),
            offeredAtMs = row.OfferedAt == 0 ? (double?)null : Elapsed(startedAt, row.OfferedAt),
            producerStartedAtMs = Elapsed(startedAt, row.InsertStartedAt),
            producerCommitAtMs = Elapsed(startedAt, row.ProducerCommitAt),
            brokerReceivedAtMs = Elapsed(startedAt, row.BrokerReceivedAt),
            decodeFinishedAtMs = Elapsed(startedAt, row.DecodeFinishedAt),
            workerDequeuedAtMs = row.WorkerDequeuedAt == 0 ? (double?)null : Elapsed(startedAt, row.WorkerDequeuedAt),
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
        // One sample per producer transaction. Every event of a transaction carries the same insert start and commit time,
        // and the operation ID is empty in ordinary runs, so the pair of timestamps identifies the transaction.
        var producerTransactionSamples = admitted.GroupBy(static row => (row.InsertStartedAt, row.ProducerCommitAt))
            .Select(static group => Elapsed(group.Key.InsertStartedAt, group.Key.ProducerCommitAt)).ToArray();
        var firstCommit = admitted.Min(static row => row.ProducerCommitAt);
        var lastHandler = admitted.Max(static row => row.FirstHandlerAt);
        var lastProducerCommit = admitted.Max(static row => row.ProducerCommitAt);
        var lastBusinessCommit = admitted.Max(static row => row.BusinessCommitAt);
        var lastAck = admitted.Max(static row => row.AcknowledgedAt);
        var cohortEntryRate = lastHandler > firstCommit
            ? admitted.Length / Stopwatch.GetElapsedTime(firstCommit, lastHandler).TotalSeconds
            : (double?)null;
        // The handler-entry screen. Each clause that fails is named in sustainableScreenReasons (review H4); the verdict is
        // the conjunction of the same clauses as before, so it is unchanged.
        bool? sustainableScreen = null;
        string[]? sustainableScreenReasons = null;
        if (paced && settings.P99BudgetMilliseconds > 0)
        {
            var reasons = new List<string>();
            var budget = settings.P99BudgetMilliseconds;
            var slopeLimit = settings.OfferedRate * 0.01;
            if (dropped != 0) reasons.Add($"droppedBeforeCommit: {dropped} > 0");
            if (!(offersInWindow >= workload.Measured.Length * 0.98))
                reasons.Add($"offersInWindow: {offersInWindow} < 98% of {workload.Measured.Length} offered");
            if (!(windowCommits >= admitted.Length * 0.98))
                reasons.Add($"windowCommits: {windowCommits} < 98% of {admitted.Length} admitted");
            if (!(windowEntries >= windowCommits * 0.98))
                reasons.Add($"windowEntries: {windowEntries} < 98% of {windowCommits} window commits");
            if (!(backlogSlopeFirstHalf <= slopeLimit))
                reasons.Add($"backlogSlopeFirstHalf: {backlogSlopeFirstHalf:0.##} > {slopeLimit:0.##} msg/s");
            if (!(backlogSlope <= slopeLimit))
                reasons.Add($"backlogSlopeSecondHalf: {backlogSlope:0.##} > {slopeLimit:0.##} msg/s");
            if (!(firstHalf?.EntryLatencyByCommitCohort?.P99 <= budget))
                reasons.Add($"firstHalfEntryP99: {Describe(firstHalf?.EntryLatencyByCommitCohort?.P99)} > {budget} ms");
            if (!(secondHalf?.EntryLatencyByCommitCohort?.P99 <= budget))
                reasons.Add($"secondHalfEntryP99: {Describe(secondHalf?.EntryLatencyByCommitCohort?.P99)} > {budget} ms");
            sustainableScreenReasons = [.. reasons];
            sustainableScreen = reasons.Count == 0;
        }

        // The durable capacity screen (review finding 2): the handler-entry screen stops at handler entry, so a run can pass it
        // while producer commits lag the schedule by a second. This one ends at the inbox's durable business commit and at
        // the transport settlement. BusinessCommitAt is taken when the inbox processor has returned after the transaction
        // holding the optional business row and the inbox marker committed (and its session was disposed). AcknowledgedAt is taken
        // when the transport's settlement for that delivery returned: RabbitMQ ack submission, JetStream ack reply, or the
        // Kafka offset commit that covers it.
        var scheduledToBusinessCommit = paced
            ? Summarize(admitted.Select(static row => Elapsed(row.ScheduledAt, row.BusinessCommitAt))) : null;
        var scheduledToSettlement = paced
            ? Summarize(admitted.Select(static row => Elapsed(row.ScheduledAt, row.AcknowledgedAt))) : null;
        var windowBusinessCommits = (firstHalf?.BusinessCommitted ?? 0) + (secondHalf?.BusinessCommitted ?? 0);
        var windowSettlements = (firstHalf?.Acknowledged ?? 0) + (secondHalf?.Acknowledged ?? 0);
        bool? durableScreen = null;
        string[]? durableScreenReasons = null;
        var durableScreenStatus = !paced ? "not-paced" : settings.AsyncCommit ? "not-applicable-async-commit"
            : settings.DurableP99BudgetMilliseconds == 0 ? "disabled" : "evaluated";
        if (paced && !settings.AsyncCommit && settings.DurableP99BudgetMilliseconds > 0)
        {
            var reasons = new List<string>();
            var budget = settings.DurableP99BudgetMilliseconds;
            if (dropped != 0) reasons.Add($"droppedBeforeCommit: {dropped} > 0");
            if (!(windowBusinessCommits >= windowCommits * 0.98))
                reasons.Add($"windowBusinessCommits: {windowBusinessCommits} < 98% of {windowCommits} window commits");
            if (!(windowSettlements >= windowCommits * 0.98))
                reasons.Add($"windowSettlements: {windowSettlements} < 98% of {windowCommits} window commits");
            if (!(scheduledToBusinessCommit?.P99 <= budget))
                reasons.Add($"scheduledToBusinessCommitP99: {Describe(scheduledToBusinessCommit?.P99)} > {budget} ms");
            if (!(scheduledToSettlement?.P99 <= budget))
                reasons.Add($"scheduledToSettlementP99: {Describe(scheduledToSettlement?.P99)} > {budget} ms");
            // The wait before the commit has the same limit in each half, so a slow half cannot hide in the whole run.
            if (!(firstHalf?.ScheduledToProducerCommit?.P99 <= budget))
                reasons.Add($"firstHalfScheduledToProducerCommitP99: {Describe(firstHalf?.ScheduledToProducerCommit?.P99)} > {budget} ms");
            if (!(secondHalf?.ScheduledToProducerCommit?.P99 <= budget))
                reasons.Add($"secondHalfScheduledToProducerCommitP99: {Describe(secondHalf?.ScheduledToProducerCommit?.P99)} > {budget} ms");
            durableScreenReasons = [.. reasons];
            durableScreen = reasons.Count == 0;
        }

        var stall = MeasureStall(workload.Measured, admitted, startedAt, end, settings, paced);
        var scheduledToProducerCommit = paced
            ? Summarize(admitted.Select(static row => Elapsed(row.ScheduledAt, row.ProducerCommitAt))) : null;
        bool? stallFlag = paced ? scheduledToProducerCommit?.P99 > settings.StallP99Milliseconds : null;
        var inboxGroups = workload.InboxGroupSizes.Sum();
        var inboxMeanGroup = inboxGroups == 0 ? (double?)null
            : (double)workload.InboxGroupSizes.Select(static (count, size) => (long)count * size).Sum() / inboxGroups;

        var report = new
        {
            resourceName,
            path = settings.Path,
            crashSafe = !settings.Direct,
            pathNote = settings.Direct
                ? "commit, then send, without an outbox and without an inbox marker: a crash between the commit and the broker's confirm loses the event"
                : null,
            settings.PlantDelayMilliseconds,
            settings.PlantStallMilliseconds,
            broker = settings.Broker,
            codec = settings.Codec,
            inbox = settings.Inbox,
            includedInboxBusinessWrite = !settings.EmptyHandler,
            outboxLayout = settings.OutboxLayout,
            outboxCompletion = settings.OutboxCompletionMode,
            outboxWriter = settings.OutboxWriter.ToString(),
            includedProducerBusinessWrite = true,
            producerBusinessMode = settings.ProducerBusinessMode,
            inboxBusinessMode = settings.InboxBusinessMode,
            producerTransactions,
            producerTransactionMs = Summarize(producerTransactionSamples),
            producerTransactionMeanMs = producerTransactionSamples.Average(),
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
            inboxMeanGroup,
            // From the library's inbox instruments.
            inboxMetrics,
            inboxLingerMs = settings.InboxLingerMilliseconds,
            inboxLockTimeoutMs = settings.InboxLockTimeoutMilliseconds,
            prefetch = settings.Prefetch,
            concurrentBatches = settings.ConcurrentBatches,
            dispatchBatchSizes,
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
            producerQueueMs = settings.ProducerQueueMilliseconds,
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
            // "0" fixes the number of heaps, without which .NET 10 can count allocated bytes wrongly.
            gcDynamicAdaptationMode = Environment.GetEnvironmentVariable("DOTNET_GCDynamicAdaptationMode"),
            postgresFsync = "on",
            // run-matrix.ps1 rejects a report without synchronous_commit=on, so an --async-commit run never becomes a matrix result.
            postgresSynchronousCommit = settings.AsyncCommit ? "off" : "on",
            settings.AsyncCommit,
            postgresDisk,
            // Checkpoints by reason and WAL bytes of each half of a paced window, and the settings that decide them.
            postgresWindow = extras.Window,
            cleanups = extras.Cleanups,
            retention = settings.Cleanup ? new { processed = ProcessedRetention, failed = FailedRetention, inbox = InboxRetention, settings.CleanupIntervalMilliseconds } : null,
            seedRows = settings.SeedRows,
            memoryBefore = extras.MemoryBefore,
            memoryAfter = extras.MemoryAfter,
            isolation = extras.Isolation,
            hang = extras.Hang,
            // The cluster-wide counters behind postgresDisk span more than the process scopes: they are read before the measured
            // start and again after the host stopped, the pools closed and a 1.5 s pause; rates divide by start to host stop.
            postgresDiskScope = "load+drain+verification+host stop (cluster-wide; read after pool close)",
            // Per admitted message. The first includes transactions that wrote nothing, such as the session reset of every rented
            // pooled connection. The second is the producer, dispatcher and inbox transactions.
            commitsPerMessage = admitted.Length == 0 ? (double?)null : (double)postgresDisk.Commits / admitted.Length,
            writeTransactionsPerMessage = admitted.Length == 0 ? (double?)null : (double)postgresDisk.WriteTransactions / admitted.Length,
            statementsNote,
            // Null without --producer-diagnostics 1. The committed stage in its files is the outbox insert and COMMIT combined.
            producerDiagnostics,
            sourceCommit = Environment.GetEnvironmentVariable("OUTBOX_BENCHMARK_SOURCE_COMMIT"),
            producerRollbackProbePassed = settings.ProbeProducerRollback,
            inboxReplayProbePassed = settings.ProbeInboxReplay,
            brokerRedeliveryProbePassed = settings.ProbeBrokerRedelivery,
            // The wall time of the measured start, so the results' ...AtMs times can be laid beside the server log.
            startedAtUtc = DateTimeOffset.UtcNow - Stopwatch.GetElapsedTime(startedAt),
            // Only paced runs make ids at admission; closed-loop runs and the warm-up keep ids made before the warm-up.
            eventIds = paced ? settings.EventIds : "upfront",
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
            sustainableScreenReasons,
            // Paced-window durable completions, counted with the same halves as the commits and entries above.
            windowBusinessCommits = paced ? windowBusinessCommits : (int?)null,
            windowSettlements = paced ? windowSettlements : (int?)null,
            scheduledToBusinessCommitMs = scheduledToBusinessCommit,
            scheduledToSettlementMs = scheduledToSettlement,
            durableScreenBudgetMs = settings.DurableP99BudgetMilliseconds,
            durableScreen,
            durableScreenStatus,
            durableScreenReasons,
            producerScheduleLagMs = paced
                ? Summarize(workload.Measured.Select(static row => Elapsed(row.ScheduledAt, row.OfferedAt))) : null,
            scheduledToProducerCommitMs = scheduledToProducerCommit,
            // A paced run whose scheduled-to-producer-commit p99 is above --stall-p99-ms (default 25): the review's N3 found
            // undisturbed runs at most 10.5 ms and disturbed ones at least 25.1 ms, with nothing in between.
            stallFlag,
            stall,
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
            businessCommitBoundary = settings.AsyncCommit
                ? "inbox processor returned after asynchronous commit and session disposal; WAL flush is not guaranteed"
                : "inbox processor returned after durable commit and session disposal",
            settlementBoundary = settings.Broker switch
            {
                "rabbitmq" or "rabbitmq-amqp10" => "consumer ack submission returned after the durable inbox commit",
                "jetstream" => "consumer ack reply received after the durable inbox commit",
                _ => "offset commit covering the message returned after the durable inbox commit"
            },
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
            // What the process figures below cover. Reports without this field ended them after the database check, so they
            // also held verification; their values are the ...IncludingVerification ones here.
            measurementScope = "load+drain",
            processScopes = new
            {
                load = ProcessScope.Between(start, producerRun.LoadEnd),
                drain = ProcessScope.Between(producerRun.LoadEnd, producerRun.DrainEnd),
                verification = ProcessScope.Between(producerRun.DrainEnd, verificationEnd)
            },
            processScopeBoundaries = "load: measured start to producer done (schedule offered, every admitted group committed); "
                + "drain: to the last admitted measured settlement, observed in memory; "
                + "verification: database check (waits for the dispatcher's outcome saves) and the optional probes",
            // Stage 1's shared-pool builder: every pool after the warm-up's database check, at the end of the drain, and the
            // load and drain's share. Empty when no method uses the builder.
            boxPools = new
            {
                afterWarmup = afterWarmup.BoxPools,
                afterFinal = afterDrain.BoxPools,
                delta = Subtract(afterDrain.BoxPools, afterWarmup.BoxPools),
                afterFinalIncludingVerification = afterDatabaseCheck.Snapshot.BoxPools,
                deltaIncludingVerification = Subtract(afterDatabaseCheck.Snapshot.BoxPools, afterWarmup.BoxPools)
            },
            // The load and drain's collections and pause time, between the same two points.
            gc = GcWindow.Between(afterWarmup, afterDrain),
            gcIncludingVerification = GcWindow.Between(afterWarmup, afterDatabaseCheck.Snapshot),
            // The whole process (producers, Npgsql, inbox, consumers, dispatcher) between the same two points, so a change in
            // the publishers alone is diluted by everything else.
            cpu = CpuWindow.Between(afterWarmup, afterDrain, admitted.Length),
            // The harness's payload check, included in cpu.allocatedBytes: not a cost of the library or the broker client.
            payloadValidation = workload.ValidationThroughLastAck,
            // False when the process counter is below what this check alone allocated: the counter is then wrong.
            allocationCounterPlausible = workload.ValidationThroughLastAck is { } validation
                ? afterDrain.AllocatedBytes - afterWarmup.AllocatedBytes >= validation.AllocatedBytes : (bool?)null,
            cpuIncludingVerification = CpuWindow.Between(afterWarmup, afterDatabaseCheck.Snapshot, admitted.Length),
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
            await JsonSerializer.SerializeAsync(output, new { report, results = settings.ResultRows ? results : null, dispatchTrace }, options, ct);
        }

        options = new JsonSerializerOptions(options) { WriteIndented = true };
        Console.WriteLine(JsonSerializer.Serialize(report, options));
    }

    /// <summary>Writes <c>&lt;output&gt;.incomplete.json</c>. <c>incompleteReason</c> is <c>workloadDeadline</c> when the run
    /// deadline (<paramref name="runDeadlineExpired"/>) or the drain deadline expired, and <c>error</c> for any other failure
    /// (a broker or database error, a failed check). <c>workloadDeadline</c> then names the phase and its limit and counts the
    /// measured messages settled and unfinished, so a runner can tell an arm that could not carry the load from a crash.</summary>
    private static async Task SaveIncompleteReportAsync(Workload workload, Settings settings, string resourceName, Exception error,
        bool runDeadlineExpired)
    {
        var rows = workload.Measured;
        var reached = rows.Where(static row => row.OfferedAt != 0 || row.ProducerAdmittedAt != 0).ToArray();
        var entriesWithCommit = reached.Where(static row => row.ProducerCommitAt != 0 && row.FirstHandlerAt != 0).ToArray();
        var deadline = WorkloadDeadline(error, runDeadlineExpired, settings);
        var report = new
        {
            status = "incomplete",
            runtime = RuntimeInformation.FrameworkDescription,
            sourceCommit = Environment.GetEnvironmentVariable("OUTBOX_BENCHMARK_SOURCE_COMMIT"),
            incompleteReason = deadline is null ? "error" : "workloadDeadline",
            workloadDeadline = deadline is not { } expired ? null : new
            {
                phase = expired.Phase,
                seconds = expired.Seconds,
                settled = rows.Count(static row => row.AcknowledgedAt != 0),
                unfinished = rows.Count(static row => row.AcknowledgedAt == 0)
            },
            resourceName,
            settings.Broker,
            settings.Inbox,
            error = error.Message,
            errorType = error.GetType().FullName,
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

    /// <summary>The workload deadline that ended the run, or null: the run deadline wins (its cancellation can surface as any
    /// exception), then a drain deadline anywhere in the exception's inner chain.</summary>
    private static (string Phase, int Seconds)? WorkloadDeadline(Exception error, bool runDeadlineExpired, Settings settings)
    {
        if (runDeadlineExpired)
            return ("run", settings.RunTimeoutSeconds);
        for (var current = error; current is not null; current = current.InnerException)
        {
            if (current is DrainDeadlineExceededException)
                return ("drain", settings.DrainTimeoutSeconds);
        }

        return null;
    }

    private static BoxPoolSnapshot Subtract(BoxPoolSnapshot after, BoxPoolSnapshot before) => new(
        [.. after.Pools.Select(pool => Subtract(pool, before.Pools.FirstOrDefault(earlier => earlier.Name == pool.Name)))],
        Subtract(after.Total, before.Total));

    private static string Describe(double? milliseconds) => milliseconds is { } value ? $"{value:0.###}" : "none";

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
        var scheduled = rows.Where(row => row.ProducerCommitAt != 0 && InWindow(row.ScheduledAt)).ToArray();
        return new WindowCounts(rows.Count(row => InWindow(row.OfferedAt)), commits.Length,
            rows.Count(row => InWindow(row.FirstHandlerAt)), rows.Count(row => InWindow(row.BusinessCommitAt)),
            rows.Count(row => InWindow(row.AcknowledgedAt)),
            Summarize(commits.Select(static row => Elapsed(row.ProducerCommitAt, row.FirstHandlerAt))),
            Summarize(scheduled.Select(static row => Elapsed(row.ScheduledAt, row.ProducerCommitAt))),
            Summarize(scheduled.Select(static row => Elapsed(row.ScheduledAt, row.BusinessCommitAt))));
    }

    private static Latency? Summarize(IEnumerable<double> observations)
    {
        var sorted = observations.Order().ToArray();
        return sorted.Length == 0 ? null
            : new Latency(sorted.Length, sorted.Average(), sorted[0], Percentile(sorted, .50), Percentile(sorted, .95), Percentile(sorted, .99),
                Percentile(sorted, .999), sorted[^1]);
    }

    /// <summary>
    /// The evidence of a stall that a run-mean dilutes (review B16): the longest gap between two producer commits, the
    /// longest schedule lag, and a one-second timeline from the start of the measured run to the last handler entry.
    /// </summary>
    private static object MeasureStall(Observation[] measured, Observation[] admitted, long startedAt, long end, Settings settings,
        bool paced)
    {
        var commits = admitted.Select(static row => row.ProducerCommitAt).Order().ToArray();
        double longestGap = 0, longestGapStartMs = 0;
        for (var i = 1; i < commits.Length; i++)
        {
            var gap = Elapsed(commits[i - 1], commits[i]);
            if (gap > longestGap) (longestGap, longestGapStartMs) = (gap, Elapsed(startedAt, commits[i - 1]));
        }

        // A paced producer commits a group about every producerBatch / rate seconds; the gap in those intervals is
        // comparable across rates.
        double? expectedGap = paced ? 1000.0 * settings.ProducerBatch / settings.OfferedRate : null;
        var last = Math.Max(end, admitted.Length == 0 ? end : admitted.Max(static row => row.FirstHandlerAt));
        var seconds = Math.Max(1, (int)Math.Ceiling(Elapsed(startedAt, last) / 1000));
        int Second(long timestamp) => timestamp < startedAt ? -1 : (int)(Elapsed(startedAt, timestamp) / 1000);
        var offered = new int[seconds]; var dropped = new int[seconds]; var committed = new int[seconds]; var entered = new int[seconds];
        var firstLeg = new List<double>[seconds]; var secondLeg = new List<double>[seconds];
        foreach (var row in measured)
        {
            if (row.OfferedAt != 0 && Second(row.OfferedAt) is var o and >= 0 && o < seconds)
            {
                offered[o]++;
                if (row.ProducerCommitAt == 0) dropped[o]++;
            }

            if (row.ProducerCommitAt == 0) continue;
            if (Second(row.ProducerCommitAt) is var c and >= 0 && c < seconds)
            {
                committed[c]++;
                if (row.FirstHandlerAt != 0) (secondLeg[c] ??= []).Add(Elapsed(row.ProducerCommitAt, row.FirstHandlerAt));
            }

            if (row.FirstHandlerAt != 0 && Second(row.FirstHandlerAt) is var h and >= 0 && h < seconds) entered[h]++;
            if (row.ScheduledAt != 0 && Second(row.ScheduledAt) is var s and >= 0 && s < seconds)
                (firstLeg[s] ??= []).Add(Elapsed(row.ScheduledAt, row.ProducerCommitAt));
        }

        var timeline = Enumerable.Range(0, seconds).Select(i =>
        {
            var first = firstLeg[i] is { } a ? Summarize(a) : null;
            var second = secondLeg[i] is { } b ? Summarize(b) : null;
            return new StallSecond(i, offered[i], dropped[i], committed[i], entered[i], first?.P99, first?.Max, second?.P99, second?.Max);
        }).ToArray();
        return new
        {
            stallP99BudgetMs = settings.StallP99Milliseconds,
            longestProducerCommitGapMs = commits.Length < 2 ? (double?)null : longestGap,
            longestProducerCommitGapStartMs = commits.Length < 2 ? (double?)null : longestGapStartMs,
            expectedProducerCommitGapMs = expectedGap,
            maxScheduleLagMs = paced ? measured.Where(static row => row.ScheduledAt != 0 && row.OfferedAt != 0)
                .Select(static row => Elapsed(row.ScheduledAt, row.OfferedAt)).DefaultIfEmpty().Max() : (double?)null,
            timeline
        };
    }
}
