# 8. Brokers, riders, and SQL transport

## Core idea

Use the shared programming model for application code and validate broker-specific topology, recovery, and operational behavior against the deployed transport.

| Transport | Configuration and diagnosis |
| --- | --- |
| RabbitMQ | Inspect exchanges, queue bindings, routing keys, queue type, and supported redelivery. Quorum queues and reply-to behavior have distinct settings. |
| Azure Service Bus | Inspect topic subscriptions and filters, queue sessions, lock behavior, identity, and Service Bus dead-letter configuration. |
| Amazon SQS/SNS | Inspect SNS subscription delivery into SQS, redrive policy, IAM permissions, and environment scoping. |
| SQL Server/PostgreSQL | Check migrations, notification/polling behavior, queue receive mode, partition keys, and archival. Distinguish SQL transport from an EF outbox on a separate transport. |
| ActiveMQ/Artemis | Verify broker variant and scheduling support. |
| In-Memory | Use for local behavior and test harnesses. State lives in the running process. |
| Kafka rider | Configure topic producer and endpoint, consumer group, partition processing and checkpointing. Check rider-specific retry and outbox boundaries. |
| Azure Event Hubs rider | Configure the event hub endpoint, consumer group and checkpoint storage. |

## Verification sequence

1. Trace a send to its destination and a publish through its subscription or binding.
2. Verify endpoint names and topology against broker state. An endpoint queue, routing key, partition key, session ID, and consumer group serve different purposes.
3. Exercise restart, redelivery, retention, and contention against the deployed transport. Check queue or subscription depth and stream offsets using the broker's own tooling.

## Worked example

For a RabbitMQ event that never arrives, confirm the producing message URN and exchange, then inspect the subscription binding and queue. If the queue receives the message and it lands in the skipped queue, investigate consumer registration and content type before changing producer routing.

## Connects to

[Bus topology](ch02-bus-endpoints.md) · [Scheduling](ch07-scheduling.md) · [Operations](ch10-operations.md)

## Source pages

See [chapter 8 in the source map](sources.md#chapter-8).
