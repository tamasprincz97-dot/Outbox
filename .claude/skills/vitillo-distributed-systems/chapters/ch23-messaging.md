# Chapter 23: Messaging
*Understanding Distributed Systems, 2nd ed., pages 235–246*

## Core Idea
A message channel buffers work between producer and consumer so the consumer can be down, scaled out or slow without losing requests. Delivery is at least once, so exactly-once is only simulated with idempotent processing and delete-after-process; the real operational risks are poison messages and backlogs, which make the system bimodal.

## Frameworks and Mechanisms

### Why a channel
- **Fire-and-forget loses work**: if the consumer instance crashes, the request is gone. Example: an API gateway uploads a video to a file store, writes a message with the file link to a channel, and replies `202 Accepted`. The encoding service reads it later; the message is deleted only after successful processing, so a failure leads to a retry.
- **Message format**: header (metadata such as a unique message ID) and body. A message is a **command** (operation for the receiver to invoke) or an **event** (something happened at the sender). **Inbound adapters** receive from channels, **outbound adapters** send; the consumer is part of the service's API surface.
- **Benefits**: producer works while the consumer is unavailable; requests load-balance across consumer instances; the consumer reads at its own pace, smoothing spikes.
- **Batching**: brokers let a client fetch up to N messages per read. Worse latency per message, much higher throughput; when latency can be afforded, batch.
- **Costs**: another service to operate; an extra hop adds latency, more with a large backlog.

### Channel types and styles
- **Point-to-point**: each message to exactly one consumer instance. **Publish-subscribe**: each consumer instance gets a copy.
- **One-way messaging**: producer writes to a point-to-point channel, a consumer eventually processes.
- **Request-response messaging**: consumer reads a point-to-point request channel; each producer has a dedicated response channel. The producer tags requests with a request ID and its response channel; the reply carries the request ID for correlation.
- **Broadcast messaging**: producer writes to a publish-subscribe channel to notify all consumers that an event occurred (the outbox pattern of section 13.1 uses this).

### Broker guarantees and ordering
- Brokers are distributed to scale, so ordering needs coordination; SQS standard queues give no strong ordering.
- **Partitioned channels** (Kafka): messages route to sub-channels by partition key; one broker process per partition makes ordering trivial; end-to-end order needs a single consumer process per sub-channel.
- Partitioned channels inherit partitioning caveats: a hot partition can outrun its consumer; rebalancing by adding partitions can degrade the broker while messages shuffle. Dropping ordering makes a broker much simpler.
- Other trade-offs: at-most-once vs at-least-once delivery, durability, latency, standards (AMQP), competing consumer support, limits such as maximum message size.

### Reference channel model (SQS- and Azure Queue Storage-like)
- Point-to-point, many producers and consumers.
- At-least-once delivery.
- **Visibility timeout**: a message being processed stays in the channel but is invisible to other instances; if the consumer crashes, it reappears when the timeout fires. The consumer deletes the message when done.

### Exactly-once processing
- Delete before processing: crash between the two loses the message.
- Delete after processing: crash between the two redelivers it.
- Therefore no exactly-once delivery exists. Simulate exactly-once **processing**: make messages idempotent and delete only after processing.

### Failures: retry limit and dead letter channel
- A message that always fails would be redelivered forever. Cap deliveries with a counter stamped by the broker, or by the consumer if the broker lacks it.
- At the cap, never delete unprocessed (data loss). Move it to a **dead letter channel**, then remove it from the main channel. Humans inspect, fix the root cause, and move messages back for reprocessing.

### Backlogs
- Fine while arrival rate is at or below deletion rate. Otherwise a backlog builds, and the longer it grows the more time and resources it takes to drain.
- **Bimodal behavior**: no backlog (normal) or backlog (degraded).
- Causes: more producers or higher producer throughput; degraded consumer lowering deletion rate; a fraction of messages failing repeatedly until dead-lettered, wasting consumer capacity and delaying healthy messages.
- **Detection**: average time a message waits before its first read. Brokers stamp the write time; the consumer compares it with its read time. The two physical clocks are not synchronized, but the measure is a good warning sign.

### Fault isolation for poison messages
A single producer emitting poisonous messages degrades the consumer and can create a backlog, because each is processed several times before dead-lettering. Tag messages with their source; when one source (say a user) fails consistently, move its messages unprocessed to a low-priority channel that the consumer reads less often, isolating the damage from other sources.

### Part III summary
Scalability rests on functional decomposition, partitioning and replication. A small set of managed services covers most applications: compute (e.g., EC2), load balancing (ELB), a file store (S3), a key-value/document store (DynamoDB), and messaging (SQS, Kinesis); add caching (managed Redis/Memcached, CDN) on top of a scalable core. Managed services mean someone else gets paged.

## Key Concepts
- **Message channel / broker**: buffer between producer and consumer.
- **Command / event**: invoke an operation versus report a fact.
- **Visibility timeout**: lease that hides an in-flight message and returns it on consumer crash.
- **Dead letter channel**: holding channel for messages over the retry cap.
- **Backlog**: accumulation when arrival rate exceeds deletion rate.
- **Poison message**: one that fails repeatedly.
- **Competing consumer pattern**: the source's name for one consumer per sub-channel, implemented with leader election.

## Thresholds and Numbers
| Item | Value | Page |
|---|---|---|
| Accepted-for-processing reply | 202 Accepted | 236 |
| Batch read size | up to N messages | 237 |

## Diagnostics and Procedures
- **Backlog alarm**: per message, `read_time − broker_write_timestamp`; track the average for the first read; rising means the consumer is falling behind.
- **Poison triage**: count deliveries; at the cap write to the dead letter channel, then delete from main; inspect, fix, replay.
- **Noisy source**: group failures by source ID; divert a failing source to a low-priority channel.

## Anti-patterns
- **Fire-and-forget for long tasks**: crash loses the request.
- **Deleting before processing**: message loss.
- **Assuming exactly-once delivery**: duplicates arrive; handlers must be idempotent.
- **Unlimited retries**: poison messages loop and waste consumer resources.
- **Deleting messages at the retry cap without dead-lettering**: data loss.
- **Relying on ordering from a non-partitioned scalable broker**: SQS standard queues do not order.

## Key Takeaways
1. Put a channel between a request and slow work; reply `202 Accepted`.
2. Make every handler idempotent and delete after processing.
3. Batch reads whenever per-message latency allows.
4. Cap redeliveries and dead-letter at the cap; build the replay path.
5. Alarm on message age at first read; a growing backlog is a mode change, not noise.
6. Get ordering by partition key with one consumer per partition, and expect hot partitions.
7. Tag messages with their source to quarantine a poisonous producer.

## Connects To
- **Ch 16**: partitioned channels share partitioning caveats.
- **Ch 21**: messaging decouples services.
- **Ch 20**: bimodal, cache-like dependence; plan for the degraded mode.
- **Ch 13 (section 13.1)**: the outbox pattern uses broadcast messaging; **Ch 8 (section 8.1)**: physical clock skew in backlog timing; **Ch 5**: messaging introduced with APIs.
