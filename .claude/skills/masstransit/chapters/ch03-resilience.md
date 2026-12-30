# 3. Retry, redelivery, and middleware

## Core idea

Configure recovery according to the time scale of the failure. Diagnose where an exception occurs in the pipeline before changing filter order or scope.

| Situation | Mechanism | Operational effect |
| --- | --- | --- |
| Brief transient failure | `UseMessageRetry` | Holds the delivery and concurrency slot while retrying |
| Longer recoverable outage | Delayed or scheduled redelivery | Reschedules the delivery and frees capacity for other work |
| Terminal consumer exception | Error pipe and `Fault<T>` | Default handling moves the message to the error queue and routes a fault |
| Message type has no matching handler | Dead-letter pipe | Default handling moves the message to the skipped queue |
| Endpoint is failing broadly | Kill Switch | Stops the endpoint and restarts it after the configured interval |
| Call path needs failure gating | Circuit Breaker | Fails calls while open, then permits recovery probes |

## Techniques

- Limit retries to transient exceptions and bound both attempts and delay. Follow the docs' exception filter rules when choosing `Handle` or `Ignore`.
- Put redelivery outside immediate retry when each delivery should get its own retry policy. Configure outbox buffering inside retry so failed attempts discard their outgoing messages. Verify ordering where multiple scopes contribute filters.
- Use a rate limiter to cap work over time and a concurrency limit to cap work in progress. A **Partitioner** serializes a key within one bus instance. Use transport or repository coordination for guarantees across replicas.
- A custom `IFilter<TContext>` implements `Send` and `Probe`. Select the appropriate receive, consume, send, or publish context and forward with `next.Send(context)` when processing should continue. Verify scoped dependencies when combining filters with deferred outbox sends.

## Worked example

A consumer briefly contends on a row lock, so configure a short retry. A separate dependency outage gets delayed redelivery after the short attempts. For RabbitMQ, choose an implementation supported by the deployed broker and package version. Inspect the fault path after the last attempt and verify that failed attempts emitted no business event.

## Connects to

[Outbox](ch04-outbox.md) · [Scheduling](ch07-scheduling.md) · [Testing](ch09-testing.md)

## Source pages

See [chapter 3 in the source map](sources.md#chapter-3).
