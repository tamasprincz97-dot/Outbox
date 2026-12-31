using System.Globalization;
using Princz.Outbox;
using Princz.Outbox.Persistence.Npgsql;

namespace Outbox.EndToEnd;

internal static partial class Program
{
    private sealed record Settings
    {
        public const string Help = """
            Outbox.EndToEnd
              --broker rabbitmq|rabbitmq-amqp10|kafka|kafka-dekaf|jetstream
              --inbox npgsql|ef|ef-pooled|ef-raw|ef-pooled-raw|ef-empty|ef-pooled-empty --inbox-lock-timeout-ms N
              --codec json|messagepack [--bytes 512..16384 | --payload-file path] --messages 1000 --warmup 100
              --producer-batch 100 --producer-business-mode per-message|per-operation
              --producers 1 --offered-rate 0 --producer-queue 256 | --producer-queue-ms N
                (--producer-queue-ms: a paced run's queue holds N ms of offered groups, rate x N / 1000 / producer batch)
              --p99-budget-ms 0 --stall-p99-ms 25 --durable-p99-budget-ms 100 --run-timeout-seconds 180 --drain-timeout-seconds 60
                (--durable-p99-budget-ms: a paced run's scheduled-to-business-commit and scheduled-to-settlement p99 budget
                 for durableScreen; 0 leaves durableScreen out)
              --outbox-layout single|split --outbox-writer array|batch|copy
              --outbox-completion mark-processed|delete-message|delete-inline
              --publish-parallelism 16 --concurrent-batches 1 --batch-size 100
              --batch-publish 0|1 --claim-with-save 0|1 --commit-with-insert 0|1
              --dispatch-data-source shared|dedicated --dispatch-no-reset 0|1 --async-dispatch-commit 0|1
              --async-commit 0|1  (diagnostic only: synchronous_commit=off for producer, dispatcher and inbox)
              --wake-mode in-process|poll|listen-notify|wal --poll-ms 5000
              --consumers 1 --inbox-batch 1 --prefetch N
              --inbox-business-mode per-message|per-group  (per-group: one set-based business insert per inbox transaction)
              --inbox-linger-ms 0  (RabbitMQ and JetStream: after the first delivery, wait up to N ms for --inbox-batch)
              --rabbit-queue classic|quorum --channels 4 --separate-connection 0|1
              --kafka-partitions 1 --kafka-replicas 1 --kafka-ordered 0|1 --kafka-linger-ms 0
              --kafka-commit-every 0 --kafka-commit-ms 100 --kafka-flush 0|1
              --jetstream-replicas 1 --probe-producer-rollback 0|1 --probe-inbox-replay 0|1
              --probe-broker-redelivery 0|1
              --dispatch-trace-every N  (0 disables dispatch phase sampling)
              --producer-diagnostics 0|1  (paced runs with --output: producer stage times and a 10 ms PostgreSQL wait sampler,
                written to <output>.producer-ops.csv, .producer-samples.csv and .producer-waits.csv)
              --event-ids admitted|upfront  (paced runs: admitted gives each event a new id when its request is admitted, so
                the id carries that time; upfront keeps the ids made before the warm-up, the old behaviour, for a control run)
              --path outbox|direct  (direct: commit the business row, then send without an outbox or an inbox marker; not
                crash-safe; for the difference to the outbox path; RabbitMQ 0.9.1 and --inbox npgsql only)
              --plant-delay-ms 0 --plant-stall-ms 0  (paced runs, faults that a verdict must see: a delay before every producer
                commit; all producers standing still once for N ms from the middle of the window on)
              --cleanup 0|1 --cleanup-interval-ms 300000  (run the cleanup service with retention processed 1 day, failed 14
                days, inbox 16 days; the report then lists each cleanup and the memory before and after)
              --seed-rows 0 --seed-lead-seconds N  (paced runs with --cleanup 1 and --outbox-layout single: N old published
                messages and as many inbox markers whose age runs out evenly in the window. The window opens after the lead,
                by default 60 s and 1 s for every 1,500 rows)
              --result-rows 0|1  (0 leaves the row per message out of --output, for runs of a million messages)
              --destination-timeout-ms 0  (RabbitMQ 0.9.1 only: enables OutboxOptions.DestinationTimeout via a connection factory;
                0 is off, 100..15000 is on; incompatible with --batch-publish 1)
              --hang-share-percent 0  (percentage 1..90 of messages routed to a second 2-member quorum queue on OUTBOX_COMPARISON_HANG_AMQP)
              --hang-after-seconds 10 --hang-duration-seconds 0 --hang-node name
                (paced RabbitMQ quorum run with isolation on: kills the named Docker container after N s, holds it down for the
                 hang duration, snapshots PostgreSQL, and restarts it)
              --output path
            Checks without services: --check-counters, --check-event-ids, --check-allocations
            """;

        public required string Broker { get; init; }
        public required string Codec { get; init; }
        public required string Inbox { get; init; }
        public bool EmptyHandler => Inbox is "ef-empty" or "ef-pooled-empty";
        public required string RabbitQueue { get; init; }
        public required string Path { get; init; }
        public bool Direct => Path == "direct";
        public required int PlantDelayMilliseconds { get; init; }
        public required int PlantStallMilliseconds { get; init; }
        public required bool Cleanup { get; init; }
        public required int CleanupIntervalMilliseconds { get; init; }
        public required int SeedRows { get; init; }
        public required int SeedLeadSeconds { get; init; }
        public required bool ResultRows { get; init; }
        public required int DestinationTimeoutMilliseconds { get; init; }
        public required int HangSharePercent { get; init; }
        public required int HangAfterSeconds { get; init; }
        public required int HangDurationSeconds { get; init; }
        public string? HangNode { get; init; }
        public required string OutboxLayout { get; init; }
        public required string OutboxCompletionMode { get; init; }
        public OutboxCompletion Completion => OutboxCompletionMode switch
        {
            "delete-message" => OutboxCompletion.DeleteMessage,
            "delete-inline" => OutboxCompletion.DeleteInline,
            _ => OutboxCompletion.MarkProcessed
        };
        public required string ProducerBusinessMode { get; init; }
        public required string InboxBusinessMode { get; init; }
        public bool OneInboxWritePerGroup => InboxBusinessMode == "per-group";
        public required string DispatchDataSource { get; init; }
        public required string WakeMode { get; init; }
        public bool OneBusinessWritePerTransaction => ProducerBusinessMode == "per-operation";
        public OutboxWriterMode OutboxWriter { get; init; }
        public int Bytes { get; init; }
        public string? PayloadFile { get; init; }
        public int Messages { get; init; }
        public int Warmup { get; init; }
        public int ProducerBatch { get; init; }
        public int Producers { get; init; }
        public int OfferedRate { get; init; }
        public int ProducerQueue { get; init; }
        public int P99BudgetMilliseconds { get; init; }
        /// <summary>The scheduled-to-producer-commit p99 above which a paced run's report sets stallFlag.</summary>
        public int StallP99Milliseconds { get; init; }
        /// <summary>The scheduled-to-business-commit and scheduled-to-settlement p99 budget of a paced run's durableScreen;
        /// 0 disables the screen.</summary>
        public int DurableP99BudgetMilliseconds { get; init; }
        /// <summary>--producer-queue-ms, when the queue was sized from it; 0 when --producer-queue (or its default) set it.</summary>
        public int ProducerQueueMilliseconds { get; init; }
        public int RunTimeoutSeconds { get; init; }
        public int DrainTimeoutSeconds { get; init; }
        public int PublishParallelism { get; init; }
        public int ConcurrentBatches { get; init; }
        public int BatchSize { get; init; }
        public int Consumers { get; init; }
        public int InboxBatch { get; init; }
        /// <summary>How long an inbox worker keeps reading after its first delivery to fill --inbox-batch; 0 takes only what
        /// is already queued, as before (grouping is then opportunistic and depends on runtime timing, review N8/B17).</summary>
        public int InboxLingerMilliseconds { get; init; }
        public int InboxLockTimeoutMilliseconds { get; init; }
        public int Prefetch { get; init; }
        public int Channels { get; init; }
        public int KafkaPartitions { get; init; }
        public int KafkaReplicas { get; init; }
        public int KafkaCommitEvery { get; init; }
        public int KafkaCommitMilliseconds { get; init; }
        public int KafkaLingerMilliseconds { get; init; }
        public int JetStreamReplicas { get; init; }
        public int DispatchTraceEvery { get; init; }
        public int PollMilliseconds { get; init; }
        public bool BatchPublish { get; init; }
        public bool ClaimWithSave { get; init; }
        public bool CommitWithInsert { get; init; }
        public bool DispatchNoReset { get; init; }
        public bool AsyncDispatchCommit { get; init; }
        public bool AsyncCommit { get; init; }
        public bool SeparateConnection { get; init; }
        public bool KafkaFlush { get; init; }
        public bool KafkaOrdered { get; init; }
        public bool ProbeProducerRollback { get; init; }
        public bool ProbeInboxReplay { get; init; }
        public bool ProbeBrokerRedelivery { get; init; }
        public bool ProducerDiagnostics { get; init; }
        public required string EventIds { get; init; }
        public string? Output { get; init; }

        public static Settings Parse(string[] args)
        {
            var values = new Dictionary<string, string>(StringComparer.Ordinal);
            for (var i = 0; i < args.Length; i += 2)
            {
                if (i + 1 == args.Length || !values.TryAdd(args[i], args[i + 1]))
                    throw new ArgumentException($"Missing or repeated option near {args[i]}. Use --help.");
            }

            int Number(string name, int fallback, int minimum, int maximum)
            {
                if (!values.Remove(name, out var raw))
                    return fallback;
                if (!int.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out var value) || value < minimum || value > maximum)
                    throw new ArgumentException($"{name} must be a whole number from {minimum} to {maximum}.");
                return value;
            }

            string Choice(string name, string fallback, params string[] choices)
            {
                if (!values.Remove(name, out var value))
                    return fallback;
                if (!choices.Contains(value, StringComparer.Ordinal))
                    throw new ArgumentException($"{name} must be one of {string.Join(", ", choices)}.");
                return value;
            }

            var broker = Choice("--broker", "rabbitmq", "rabbitmq", "rabbitmq-amqp10", "kafka", "kafka-dekaf", "jetstream");
            var kafka = broker is "kafka" or "kafka-dekaf";
            var consumers = Number("--consumers", 1, 1, 256);
            var inboxBatch = Number("--inbox-batch", 1, 1, 1000);
            var writer = Choice("--outbox-writer", "array", "array", "batch", "copy");
            var payloadFile = values.Remove("--payload-file", out var pathToFixture) ? pathToFixture : null;
            var hangNode = values.Remove("--hang-node", out var node) ? node : null;
            if (values.ContainsKey("--producer-queue") && values.ContainsKey("--producer-queue-ms"))
                throw new ArgumentException("Choose either --producer-queue or --producer-queue-ms.");
            var producerQueueMs = Number("--producer-queue-ms", 0, 0, 60_000);
            if (payloadFile is not null && values.ContainsKey("--bytes"))
                throw new ArgumentException("Choose either --bytes or --payload-file.");
            var seedRows = Number("--seed-rows", 0, 0, 10_000_000);
            var settings = new Settings
            {
                Path = Choice("--path", "outbox", "outbox", "direct"),
                PlantDelayMilliseconds = Number("--plant-delay-ms", 0, 0, 10_000),
                PlantStallMilliseconds = Number("--plant-stall-ms", 0, 0, 60_000),
                Cleanup = Number("--cleanup", 0, 0, 1) == 1,
                CleanupIntervalMilliseconds = Number("--cleanup-interval-ms", 300_000, 1, int.MaxValue),
                SeedRows = seedRows,
                SeedLeadSeconds = Number("--seed-lead-seconds", 60 + seedRows / 1500, 1, 86_400),
                ResultRows = Number("--result-rows", 1, 0, 1) == 1,
                DestinationTimeoutMilliseconds = Number("--destination-timeout-ms", 0, 0, 15_000),
                HangSharePercent = Number("--hang-share-percent", 0, 0, 90),
                HangAfterSeconds = Number("--hang-after-seconds", 10, 0, 3_600),
                HangDurationSeconds = Number("--hang-duration-seconds", 0, 0, 7_200),
                HangNode = hangNode,
                Broker = broker,
                Codec = Choice("--codec", kafka ? "messagepack" : "json", "json", "messagepack"),
                Inbox = Choice("--inbox", "npgsql", "npgsql", "ef", "ef-pooled", "ef-raw", "ef-pooled-raw", "ef-empty", "ef-pooled-empty"),
                RabbitQueue = Choice("--rabbit-queue", "classic", "classic", "quorum"),
                OutboxLayout = Choice("--outbox-layout", "single", "single", "split"),
                OutboxCompletionMode = Choice("--outbox-completion", "mark-processed", "mark-processed", "delete-message", "delete-inline"),
                OutboxWriter = writer switch { "batch" => OutboxWriterMode.Batch, "copy" => OutboxWriterMode.Copy, _ => OutboxWriterMode.Array },
                Bytes = Number("--bytes", kafka ? 4096 : 8192, MinBodyBytes, MaxBodyBytes),
                PayloadFile = payloadFile,
                Messages = Number("--messages", 1000, 1, 5_000_000),
                Warmup = Number("--warmup", 100, 0, 10_000),
                ProducerBatch = Number("--producer-batch", 100, 1, 1000),
                ProducerBusinessMode = Choice("--producer-business-mode", "per-message", "per-message", "per-operation"),
                InboxBusinessMode = Choice("--inbox-business-mode", "per-message", "per-message", "per-group"),
                DispatchDataSource = Choice("--dispatch-data-source", "shared", "shared", "dedicated"),
                WakeMode = Choice("--wake-mode", "in-process", "in-process", "poll", "listen-notify", "wal"),
                Producers = Number("--producers", 1, 1, 256),
                OfferedRate = Number("--offered-rate", 0, 0, 1_000_000),
                ProducerQueue = Number("--producer-queue", 256, 1, 10_000),
                ProducerQueueMilliseconds = producerQueueMs,
                P99BudgetMilliseconds = Number("--p99-budget-ms", 0, 0, int.MaxValue),
                StallP99Milliseconds = Number("--stall-p99-ms", 25, 1, int.MaxValue),
                DurableP99BudgetMilliseconds = Number("--durable-p99-budget-ms", 100, 0, int.MaxValue),
                RunTimeoutSeconds = Number("--run-timeout-seconds", 180, 1, 86_400),
                DrainTimeoutSeconds = Number("--drain-timeout-seconds", 60, 1, 86_400),
                PublishParallelism = Number("--publish-parallelism", 16, 1, 256),
                ConcurrentBatches = Number("--concurrent-batches", 1, 1, OutboxOptions.MaxConcurrentBatches),
                BatchSize = Number("--batch-size", 100, 1, OutboxOptions.MaxBatchSize),
                Consumers = consumers,
                InboxBatch = inboxBatch,
                InboxLingerMilliseconds = Number("--inbox-linger-ms", 0, 0, 10_000),
                InboxLockTimeoutMilliseconds = Number("--inbox-lock-timeout-ms", 0, 0, int.MaxValue),
                Prefetch = Number("--prefetch", Math.Clamp(2 * consumers * inboxBatch, 100, ushort.MaxValue), 1, ushort.MaxValue),
                Channels = Number("--channels", 4, 1, 64),
                KafkaPartitions = Number("--kafka-partitions", 1, 1, 256),
                KafkaReplicas = Number("--kafka-replicas", 1, 1, 9),
                KafkaCommitEvery = Number("--kafka-commit-every", 0, 0, 100_000),
                KafkaCommitMilliseconds = Number("--kafka-commit-ms", 100, 1, 60_000),
                KafkaLingerMilliseconds = Number("--kafka-linger-ms", 0, 0, 1_000),
                JetStreamReplicas = Number("--jetstream-replicas", 1, 1, 5),
                DispatchTraceEvery = Number("--dispatch-trace-every", 0, 0, 1_000_000),
                PollMilliseconds = Number("--poll-ms", 5000, 1, int.MaxValue),
                BatchPublish = Number("--batch-publish", 0, 0, 1) == 1,
                ClaimWithSave = Number("--claim-with-save", 0, 0, 1) == 1,
                CommitWithInsert = Number("--commit-with-insert", 0, 0, 1) == 1,
                DispatchNoReset = Number("--dispatch-no-reset", 0, 0, 1) == 1,
                AsyncDispatchCommit = Number("--async-dispatch-commit", 0, 0, 1) == 1,
                AsyncCommit = Number("--async-commit", 0, 0, 1) == 1,
                SeparateConnection = Number("--separate-connection", 0, 0, 1) == 1,
                KafkaOrdered = Number("--kafka-ordered", 0, 0, 1) == 1,
                KafkaFlush = Number("--kafka-flush", 0, 0, 1) == 1,
                ProbeProducerRollback = Number("--probe-producer-rollback", 0, 0, 1) == 1,
                ProbeInboxReplay = Number("--probe-inbox-replay", 0, 0, 1) == 1,
                ProbeBrokerRedelivery = Number("--probe-broker-redelivery", 0, 0, 1) == 1,
                ProducerDiagnostics = Number("--producer-diagnostics", 0, 0, 1) == 1,
                EventIds = Choice("--event-ids", "admitted", "admitted", "upfront"),
                Output = values.Remove("--output", out var path) ? path : null
            };

            if (values.Count != 0)
                throw new ArgumentException($"Unknown options: {string.Join(", ", values.Keys)}. Use --help.");
            if (producerQueueMs > 0)
            {
                // The queue's stall tolerance in time, not in groups, so it no longer shrinks as the rate rises (review N3).
                if (settings.OfferedRate == 0)
                    throw new ArgumentException("--producer-queue-ms requires a paced run (--offered-rate).");
                var groups = (int)Math.Ceiling((double)settings.OfferedRate * producerQueueMs / 1000 / settings.ProducerBatch);
                settings = settings with { ProducerQueue = Math.Clamp(groups, 1, 10_000) };
            }

            if (settings.OfferedRate > 0 && (double)settings.Messages / settings.OfferedRate >= settings.RunTimeoutSeconds)
                throw new ArgumentException("The paced measurement window must fit inside the run timeout.");
            if (settings.ProducerDiagnostics && (settings.OfferedRate == 0 || settings.Output is null))
                throw new ArgumentException("--producer-diagnostics 1 requires a paced run (--offered-rate) and --output.");
            if (settings.P99BudgetMilliseconds > 0 && settings.OfferedRate == 0)
                throw new ArgumentException("A p99 budget requires a paced run.");
            if ((settings.DispatchNoReset || settings.AsyncDispatchCommit) && settings.DispatchDataSource != "dedicated")
                throw new ArgumentException("--dispatch-no-reset 1 and --async-dispatch-commit 1 require --dispatch-data-source dedicated.");
            if (settings.CommitWithInsert && settings.OutboxWriter == OutboxWriterMode.Copy)
                throw new ArgumentException("--commit-with-insert 1 requires --outbox-writer array or batch.");
            if (settings.Direct && (settings.Broker != "rabbitmq" || settings.Inbox != "npgsql" || settings.OneInboxWritePerGroup
                || settings.Cleanup || settings.ProducerDiagnostics || settings.ProbeProducerRollback || settings.ProbeInboxReplay
                || settings.ProbeBrokerRedelivery || settings.DestinationTimeoutMilliseconds > 0 || settings.HangDurationSeconds > 0
                || settings.HangSharePercent > 0))
                throw new ArgumentException("--path direct requires --broker rabbitmq and --inbox npgsql, and has no cleanup, isolation, hang, probes, producer diagnostics or per-group inbox write.");
            if (settings.DestinationTimeoutMilliseconds > 0)
            {
                if (settings.DestinationTimeoutMilliseconds < 100)
                    throw new ArgumentException("--destination-timeout-ms must be 0 (off) or at least 100.");
                if (settings.Broker != "rabbitmq")
                    throw new ArgumentException("--destination-timeout-ms is supported only with --broker rabbitmq (AMQP 0.9.1).");
                if (settings.BatchPublish)
                    throw new ArgumentException("--destination-timeout-ms and --batch-publish 1 exclude each other.");
            }
            if (settings.HangDurationSeconds > 0 || settings.HangSharePercent > 0 || settings.HangNode is not null)
            {
                if (settings.DestinationTimeoutMilliseconds == 0)
                    throw new ArgumentException("A hang run requires --destination-timeout-ms.");
                if (settings.Broker != "rabbitmq" || settings.RabbitQueue != "quorum")
                    throw new ArgumentException("A hang run requires --broker rabbitmq and --rabbit-queue quorum.");
                if (settings.OfferedRate == 0)
                    throw new ArgumentException("A hang run requires a paced run (--offered-rate).");
                if (settings.HangDurationSeconds == 0 || settings.HangSharePercent == 0 || string.IsNullOrWhiteSpace(settings.HangNode))
                    throw new ArgumentException("A hang run requires --hang-duration-seconds, --hang-share-percent and --hang-node.");
                var windowSeconds = (double)settings.Messages / settings.OfferedRate;
                if (windowSeconds < settings.HangAfterSeconds + settings.HangDurationSeconds)
                    throw new ArgumentException("The paced window must cover --hang-after-seconds plus --hang-duration-seconds.");
            }
            if (settings.PlantDelayMilliseconds + settings.PlantStallMilliseconds > 0 && settings.OfferedRate == 0)
                throw new ArgumentException("--plant-delay-ms and --plant-stall-ms require a paced run (--offered-rate).");
            if (settings.SeedRows > 0 && (!settings.Cleanup || settings.OfferedRate == 0 || settings.OutboxLayout != "single"))
                throw new ArgumentException("--seed-rows requires --cleanup 1, a paced run (--offered-rate) and --outbox-layout single.");
            // EF saves tracked rows in one batch already, and an empty handler writes none.
            if (settings.OneInboxWritePerGroup && settings.Inbox is not ("npgsql" or "ef-raw" or "ef-pooled-raw"))
                throw new ArgumentException("--inbox-business-mode per-group requires --inbox npgsql, ef-raw or ef-pooled-raw.");
            return settings;
        }
    }
}
