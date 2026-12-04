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
              --inbox npgsql|ef|ef-pooled|ef-raw --inbox-lock-timeout-ms N
              --codec json|messagepack --bytes 512..16384 --messages 1000 --warmup 100
              --producer-batch 100 --producers 1 --offered-rate 0 --producer-queue 256
              --p99-budget-ms 0 --run-timeout-seconds 180 --drain-timeout-seconds 60
              --outbox-layout single|split --outbox-writer array|batch|copy
              --publish-parallelism 16 --concurrent-batches 1 --batch-size 100
              --batch-publish 0|1 --claim-with-save 0|1
              --consumers 1 --inbox-batch 1 --prefetch N
              --rabbit-queue classic|quorum --channels 4 --separate-connection 0|1
              --kafka-partitions 1 --kafka-replicas 1 --kafka-ordered 0|1 --kafka-linger-ms 0
              --kafka-commit-every 0 --kafka-commit-ms 100 --kafka-flush 0|1
              --jetstream-replicas 1 --probe-producer-rollback 0|1 --probe-inbox-replay 0|1
              --probe-broker-redelivery 0|1
              --output path
            """;

        public required string Broker { get; init; }
        public required string Codec { get; init; }
        public required string Inbox { get; init; }
        public required string RabbitQueue { get; init; }
        public required string OutboxLayout { get; init; }
        public OutboxWriterMode OutboxWriter { get; init; }
        public int Bytes { get; init; }
        public int Messages { get; init; }
        public int Warmup { get; init; }
        public int ProducerBatch { get; init; }
        public int Producers { get; init; }
        public int OfferedRate { get; init; }
        public int ProducerQueue { get; init; }
        public int P99BudgetMilliseconds { get; init; }
        public int RunTimeoutSeconds { get; init; }
        public int DrainTimeoutSeconds { get; init; }
        public int PublishParallelism { get; init; }
        public int ConcurrentBatches { get; init; }
        public int BatchSize { get; init; }
        public int Consumers { get; init; }
        public int InboxBatch { get; init; }
        public int InboxLockTimeoutMilliseconds { get; init; }
        public int Prefetch { get; init; }
        public int Channels { get; init; }
        public int KafkaPartitions { get; init; }
        public int KafkaReplicas { get; init; }
        public int KafkaCommitEvery { get; init; }
        public int KafkaCommitMilliseconds { get; init; }
        public int KafkaLingerMilliseconds { get; init; }
        public int JetStreamReplicas { get; init; }
        public bool BatchPublish { get; init; }
        public bool ClaimWithSave { get; init; }
        public bool SeparateConnection { get; init; }
        public bool KafkaFlush { get; init; }
        public bool KafkaOrdered { get; init; }
        public bool ProbeProducerRollback { get; init; }
        public bool ProbeInboxReplay { get; init; }
        public bool ProbeBrokerRedelivery { get; init; }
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
            var settings = new Settings
            {
                Broker = broker,
                Codec = Choice("--codec", kafka ? "messagepack" : "json", "json", "messagepack"),
                Inbox = Choice("--inbox", "npgsql", "npgsql", "ef", "ef-pooled", "ef-raw"),
                RabbitQueue = Choice("--rabbit-queue", "classic", "classic", "quorum"),
                OutboxLayout = Choice("--outbox-layout", "single", "single", "split"),
                OutboxWriter = writer switch { "batch" => OutboxWriterMode.Batch, "copy" => OutboxWriterMode.Copy, _ => OutboxWriterMode.Array },
                Bytes = Number("--bytes", kafka ? 4096 : 8192, 512, 16_384),
                Messages = Number("--messages", 1000, 1, 1_000_000),
                Warmup = Number("--warmup", 100, 0, 10_000),
                ProducerBatch = Number("--producer-batch", 100, 1, 1000),
                Producers = Number("--producers", 1, 1, 256),
                OfferedRate = Number("--offered-rate", 0, 0, 1_000_000),
                ProducerQueue = Number("--producer-queue", 256, 1, 10_000),
                P99BudgetMilliseconds = Number("--p99-budget-ms", 0, 0, int.MaxValue),
                RunTimeoutSeconds = Number("--run-timeout-seconds", 180, 1, 86_400),
                DrainTimeoutSeconds = Number("--drain-timeout-seconds", 60, 1, 86_400),
                PublishParallelism = Number("--publish-parallelism", 16, 1, 256),
                ConcurrentBatches = Number("--concurrent-batches", 1, 1, 64),
                BatchSize = Number("--batch-size", 100, 1, OutboxOptions.MaxBatchSize),
                Consumers = consumers,
                InboxBatch = inboxBatch,
                InboxLockTimeoutMilliseconds = Number("--inbox-lock-timeout-ms", 0, 0, int.MaxValue),
                Prefetch = Number("--prefetch", Math.Clamp(2 * consumers * inboxBatch, 100, ushort.MaxValue), 1, ushort.MaxValue),
                Channels = Number("--channels", 4, 1, 64),
                KafkaPartitions = Number("--kafka-partitions", 1, 1, 256),
                KafkaReplicas = Number("--kafka-replicas", 1, 1, 9),
                KafkaCommitEvery = Number("--kafka-commit-every", 0, 0, 100_000),
                KafkaCommitMilliseconds = Number("--kafka-commit-ms", 100, 1, 60_000),
                KafkaLingerMilliseconds = Number("--kafka-linger-ms", 0, 0, 1_000),
                JetStreamReplicas = Number("--jetstream-replicas", 1, 1, 5),
                BatchPublish = Number("--batch-publish", 0, 0, 1) == 1,
                ClaimWithSave = Number("--claim-with-save", 0, 0, 1) == 1,
                SeparateConnection = Number("--separate-connection", 0, 0, 1) == 1,
                KafkaOrdered = Number("--kafka-ordered", 0, 0, 1) == 1,
                KafkaFlush = Number("--kafka-flush", 0, 0, 1) == 1,
                ProbeProducerRollback = Number("--probe-producer-rollback", 0, 0, 1) == 1,
                ProbeInboxReplay = Number("--probe-inbox-replay", 0, 0, 1) == 1,
                ProbeBrokerRedelivery = Number("--probe-broker-redelivery", 0, 0, 1) == 1,
                Output = values.Remove("--output", out var path) ? path : null
            };

            if (values.Count != 0)
                throw new ArgumentException($"Unknown options: {string.Join(", ", values.Keys)}. Use --help.");
            if (settings.OfferedRate > 0 && (double)settings.Messages / settings.OfferedRate >= settings.RunTimeoutSeconds)
                throw new ArgumentException("The paced measurement window must fit inside the run timeout.");
            if (settings.P99BudgetMilliseconds > 0 && settings.OfferedRate == 0)
                throw new ArgumentException("A p99 budget requires a paced run.");
            return settings;
        }
    }
}
