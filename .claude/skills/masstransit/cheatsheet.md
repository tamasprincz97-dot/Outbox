# MassTransit decision guide

| If you need to… | Choose or check… |
| --- | --- |
| Tell one service to do work | Send a command to its endpoint |
| Announce completed work | Publish an event using the intended contract type |
| Return a result to the caller | Request client, typed replies, timeout and fault handling |
| Give a transient dependency a few more chances | Short retry with an exception filter |
| Wait for a longer recovery | Redelivery supported by the broker or scheduler |
| Hold outgoing messages from failed consumer attempts | In-Memory Outbox when replay can rebuild them |
| Persist consumer effects with outgoing messages | Transactional Consumer Outbox and the same persistence boundary |
| Commit API writes alongside scoped send/publish | Bus Outbox and the same unit of work |
| Serialize a business key across replicas | Check transport partitioning/sessions or repository concurrency. A Partitioner filter is local. |
| Persist progress across unrelated deliveries | Saga state machine with explicit correlation and missing-instance policy |
| Execute a supplied sequence of distributed steps | Routing Slip with explicit compensation logs |
| Track progress or cancel long-running work | Job consumer and durable job saga repository |
| Schedule recurring messages | Check Quartz.NET or Hangfire and durable scheduler storage |
| Validate RabbitMQ bindings or SQL outbox recovery | Test against the relevant broker or database |

## Incident cues

- **Growing error queue** → inspect the first exception, filter order, retry duration, and fault routing.
- **Growing skipped queue** → compare message URN, envelope/content type, registered consumers, and endpoint bindings.
- **Concurrent workflow conflicts** → check correlation indexes and uniqueness, repository concurrency mode, and whether partitioning only applies within a replica.
- **Business commit with delayed publication** → inspect outbox rows, delivery service, producer scope, and broker connectivity.
- **Request timed out** → trace request route, bus startup, consumer fault, response address, and response type. The request may still execute.
- **Slow tests** → check inactivity timers, enumeration limits, and whether assertions match the scenario's correlation identifiers.
