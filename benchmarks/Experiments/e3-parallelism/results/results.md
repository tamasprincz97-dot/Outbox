# E3 publish parallelism sweep

Row-lock dispatcher (OutboxBackgroundService, pooled store, batch 100, ConcurrentBatches 1), RabbitMQ confirms on 4 channels, classic durable queue. Each cell is one fresh process; arm order is shuffled per repetition. Baseline: p4.

| p | ok procs | msg/s min / median / max | median vs p4 | confirm p99 ms min / median / max | stall retries charged min / median / max | stall duplicates min / median / max | recovery s median |
|---|---|---|---|---|---|---|---|
| 4 | 5/5 | 5268.309 / 5435.841 / 5580.853 | 1x | 0.822 / 0.847 / 0.883 | 2 / 4 / 4 | 6 / 8 / 8 | 1.459 |
| 16 | 5/5 | 10509.619 / 10897.247 / 11329.821 | 2.005x | 1.136 / 1.205 / 1.224 | 0 / 0 / 16 | 16 / 16 / 32 | 0.248 |
| 32 | 5/5 | 13191.731 / 13324.181 / 13757.202 | 2.451x | 1.579 / 1.667 / 1.942 | 0 / 0 / 4 | 32 / 32 / 36 | 0.12 |
| 64 | 5/5 | 14511.411 / 15368.611 / 15851.126 | 2.827x | 2.122 / 2.434 / 4.024 | 0 / 0 / 8 | 64 / 64 / 72 | 0.118 |

## Distribution (every process, sorted)

| p | msg/s | confirm p50 ms | confirm p99 ms | confirm p99.9 ms | stall retries charged | stall duplicates | stall rows charged |
|---|---|---|---|---|---|---|---|
| 4 | 5268.309, 5350.886, 5435.841, 5520.269, 5580.853 | 0.546, 0.554, 0.562, 0.566, 0.577 | 0.822, 0.826, 0.847, 0.856, 0.883 | 1.097, 1.158, 1.279, 1.305, 1.336 | 2, 4, 4, 4, 4 | 6, 8, 8, 8, 8 | 2, 4, 4, 4, 4 |
| 16 | 10509.619, 10721.965, 10897.247, 11186.192, 11329.821 | 0.686, 0.69, 0.709, 0.711, 0.722 | 1.136, 1.176, 1.205, 1.21, 1.224 | 1.554, 1.877, 5.646, 5.923, 7.302 | 0, 0, 0, 16, 16 | 16, 16, 16, 32, 32 | 0, 0, 0, 16, 16 |
| 32 | 13191.731, 13248.681, 13324.181, 13479.275, 13757.202 | 0.836, 0.867, 0.871, 0.877, 0.883 | 1.579, 1.612, 1.667, 1.746, 1.942 | 6.443, 9.301, 11.018, 11.612, 15.834 | 0, 0, 0, 0, 4 | 32, 32, 32, 32, 36 | 0, 0, 0, 0, 4 |
| 64 | 14511.411, 15317.439, 15368.611, 15749.972, 15851.126 | 1.067, 1.083, 1.095, 1.103, 1.131 | 2.122, 2.223, 2.434, 2.577, 4.024 | 8.871, 10.053, 16.282, 16.466, 16.949 | 0, 0, 0, 0, 8 | 64, 64, 64, 64, 72 | 0, 0, 0, 0, 8 |

## Validity

All processes completed; no throughput-phase retries or duplicates.

Wall time: 05:59. Raw rows: runs.csv; pooled-per-process confirm latency histograms: confirm-histogram.csv.

## Method notes

- msg/s: seed commit of N identical rows to the last distinct consumer receipt; client CPU is the whole process.
- confirm latency: PublishAsync start to broker confirm per successful publish in the throughput phase, including the wait for one of 4 shared channels.
- stall: `docker pause` of the broker for the stall seconds once 20% of the stall rows were received, with PublishBatchTimeout shortened so the stall exceeds it (the scaled-down form of a 30 s timeout under a longer stall). Retries charged = sum(retry_count) on stall rows; duplicates = deliveries minus distinct ids. Duplicates include uncharged ones (an outage batch whose sends reached the broker before the deadline).

## Environment

```json
{
  "utc": "2026-11-08T20:26:18.3144281+00:00",
  "cpu": "AMD Ryzen 9 9900X 12-Core Processor",
  "logicalCores": 24,
  "os": "Microsoft Windows 10.0.26200",
  "runtime": "10.0.10",
  "docker": "29.5.3 Docker Desktop ncpu=20 mem=33653682176",
  "rabbitImage": "rabbitmq:4-alpine sha256:21577d148f4f7563a87d761862fa353f59348a094833ca8b1b1a46a8102dffce",
  "rabbitVersion": "4.4.0",
  "rabbitContainerLimits": "nanocpus=0 memory=0",
  "postgres": {
    "version": "PostgreSQL 17.11 on x86_64-pc-linux-musl, compiled by gcc (Alpine 15.2.0) 15.2.0, 64-bit",
    "settings": {
      "autovacuum": "on",
      "checkpoint_timeout": "300s",
      "fsync": "on",
      "full_page_writes": "on",
      "idle_in_transaction_session_timeout": "0ms",
      "max_connections": "100",
      "max_wal_size": "1024MB",
      "shared_buffers": "163848kB",
      "synchronous_commit": "on",
      "wal_level": "replica"
    },
    "migrations": [
      "20260101151551_OutboxInitialSchema",
      "20260603000000_AddLeaseColumnsAndInboxTable",
      "20261031040721_ReliabilityAndPendingIndex",
      "20261102135200_RetentionIndexes",
      "20261107195246_DropLegacyLeaseColumns",
      "20261108120000_RejectEmptyIds"
    ]
  },
  "gitHead": "c7d4ab70dc38964ea8015c12d2da7b35f80c6cd6",
  "gitDirtyFiles": 152,
  "librarySha256": "413B1CBC2EA81DFD90DF83C98215EC60C7B9C0B9E75FFEB0157AAA758A209A24",
  "settings": {
    "messages": 20000,
    "payload": 512,
    "stallMessages": 5000,
    "stallSeconds": 10,
    "publishTimeoutSeconds": 5
  },
  "reps": 5,
  "arms": [
    4,
    16,
    32,
    64
  ],
  "batchSize": 100,
  "concurrentBatches": 1,
  "rabbitChannels": 4,
  "retryIntervals": "5 x 1 s",
  "queueType": "classic durable, persistent mandatory confirmed publishes"
}
```
