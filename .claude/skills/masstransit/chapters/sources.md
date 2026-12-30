# MassTransit documentation source map

All 92 pages from the supplied snapshot, grouped by their primary chapter. Links point to the official pages, which may evolve independently of the snapshot.

## Chapter 1

[Contracts, producers, and requests](ch01-contracts.md)

- [Messages](https://masstransit.massient.com/concepts/messages/)
- [Producers](https://masstransit.massient.com/concepts/producers/)
- [Requests](https://masstransit.massient.com/concepts/requests/)
- [MessageData Configuration](https://masstransit.massient.com/configuration/message-data/)
- [Message Routes](https://masstransit.massient.com/configuration/message-route/)
- [Message Serialization Configuration](https://masstransit.massient.com/configuration/serialization/)
- [Create a message contract](https://masstransit.massient.com/guides/message-contract/)
- [NewId](https://masstransit.massient.com/reference/newid/)

## Chapter 2

[Bus, endpoints, and topology](ch02-bus-endpoints.md)

- [MassTransit](https://masstransit.massient.com/)
- [Introduction to Concepts](https://masstransit.massient.com/concepts/)
- [Consumers](https://masstransit.massient.com/concepts/consumers/)
- [Bus Configuration](https://masstransit.massient.com/configuration/)
- [Consumer Configuration](https://masstransit.massient.com/configuration/consumers/)
- [Mediator Configuration](https://masstransit.massient.com/configuration/mediator/)
- [MultiBus Configuration](https://masstransit.massient.com/configuration/multibus/)
- [Topology](https://masstransit.massient.com/configuration/topology/)
- [Create a Message Consumer](https://masstransit.massient.com/guides/message-consumer/)

## Chapter 3

[Retry, redelivery, and middleware](ch03-resilience.md)

- [Exceptions](https://masstransit.massient.com/concepts/exceptions/)
- [Middleware, Pipes, and Filters](https://masstransit.massient.com/concepts/middleware/)
- [Circuit Breaker Configuration](https://masstransit.massient.com/configuration/middleware/circuit-breaker/)
- [Concurrency Limit Configuration](https://masstransit.massient.com/configuration/middleware/concurrency-limit/)
- [Kill Switch Configuration](https://masstransit.massient.com/configuration/middleware/kill-switch/)
- [Partitioner Configuration](https://masstransit.massient.com/configuration/middleware/partitioner/)
- [Rate Limiter Configuration](https://masstransit.massient.com/configuration/middleware/rate-limiter/)
- [Message Redelivery Configuration](https://masstransit.massient.com/configuration/middleware/redelivery/)
- [Message Retry Configuration](https://masstransit.massient.com/configuration/middleware/retry/)
- [Transaction Configuration](https://masstransit.massient.com/configuration/middleware/transaction/)
- [Create a middleware filter](https://masstransit.massient.com/guides/middleware/)

## Chapter 4

[Transactional and in-memory outbox](ch04-outbox.md)

- [Outbox](https://masstransit.massient.com/concepts/outbox/)
- [Outbox Configuration](https://masstransit.massient.com/configuration/middleware/outbox/)

## Chapter 5

[Saga state machines and persistence](ch05-sagas.md)

- [Saga State Machines](https://masstransit.massient.com/concepts/saga-state-machines/)
- [Azure Cosmos DB Configuration](https://masstransit.massient.com/configuration/saga-repositories/azure-cosmos/)
- [Azure Session State Configuration](https://masstransit.massient.com/configuration/saga-repositories/azure-service-bus/)
- [Azure Table Storage Configuration](https://masstransit.massient.com/configuration/saga-repositories/azure-table/)
- [Dapper Configuration](https://masstransit.massient.com/configuration/saga-repositories/dapper/)
- [DynamoDb Configuration](https://masstransit.massient.com/configuration/saga-repositories/dynamodb/)
- [Entity Framework Configuration](https://masstransit.massient.com/configuration/saga-repositories/entity-framework/)
- [Marten Configuration](https://masstransit.massient.com/configuration/saga-repositories/marten/)
- [MongoDB Configuration](https://masstransit.massient.com/configuration/saga-repositories/mongodb/)
- [NHibernate Configuration](https://masstransit.massient.com/configuration/saga-repositories/nhibernate/)
- [Redis / Valkey Configuration](https://masstransit.massient.com/configuration/saga-repositories/redis/)
- [Saga Configuration](https://masstransit.massient.com/configuration/saga/)
- [Create a Consumer Saga](https://masstransit.massient.com/guides/consumer-saga/)
- [Create a saga state machine](https://masstransit.massient.com/guides/saga-state-machines/)
- [Saga State Machine Behavior](https://masstransit.massient.com/guides/saga-state-machines/behavior/)
- [Composite State Machine Events](https://masstransit.massient.com/guides/saga-state-machines/composite-event/)
- [State Machine Events](https://masstransit.massient.com/guides/saga-state-machines/event/)
- [State Machine Requests](https://masstransit.massient.com/guides/saga-state-machines/request/)
- [State Machine Activities](https://masstransit.massient.com/guides/saga-state-machines/state-machine-activity/)
- [State Machine States](https://masstransit.massient.com/guides/saga-state-machines/state/)

## Chapter 6

[Routing slips and job consumers](ch06-workflows.md)

- [Job Consumers](https://masstransit.massient.com/concepts/job-consumers/)
- [Routing Slips](https://masstransit.massient.com/concepts/routing-slips/)
- [Job Consumer Configuration](https://masstransit.massient.com/configuration/job-consumer/)
- [Routing Slip Activity Configuration](https://masstransit.massient.com/configuration/routing-slip-activity/)
- [Create a routing slip activity](https://masstransit.massient.com/guides/routing-slips/)
- [Routing Slip Builder](https://masstransit.massient.com/guides/routing-slips/build/)
- [Execute a routing slip](https://masstransit.massient.com/guides/routing-slips/execute/)
- [Track using a saga](https://masstransit.massient.com/guides/routing-slips/monitor-using-a-saga/)

## Chapter 7

[Message scheduling and timers](ch07-scheduling.md)

- [Message Scheduler Configuration](https://masstransit.massient.com/configuration/schedulers/)
- [Hangfire Configuration](https://masstransit.massient.com/configuration/schedulers/hangfire/)
- [Quartz.NET Configuration](https://masstransit.massient.com/configuration/schedulers/quartz/)
- [State Machine Scheduled Events](https://masstransit.massient.com/guides/saga-state-machines/schedule-event/)

## Chapter 8

[Brokers, riders, and SQL transport](ch08-transports.md)

- [Transports](https://masstransit.massient.com/concepts/transports/)
- [ActiveMQ Configuration](https://masstransit.massient.com/configuration/transports/activemq/)
- [Amazon SQS/SNS Configuration](https://masstransit.massient.com/configuration/transports/amazon-sqs/)
- [Azure Event Hubs Configuration](https://masstransit.massient.com/configuration/transports/azure-event-hubs/)
- [Azure Service Bus Configuration](https://masstransit.massient.com/configuration/transports/azure-service-bus/)
- [In-Memory Transport Configuration](https://masstransit.massient.com/configuration/transports/in-memory/)
- [Kafka Configuration](https://masstransit.massient.com/configuration/transports/kafka/)
- [RabbitMQ Configuration](https://masstransit.massient.com/configuration/transports/rabbitmq/)
- [SQL Transport Configuration](https://masstransit.massient.com/configuration/transports/sql/)
- [SQL Transport Functions](https://masstransit.massient.com/reference/sql-functions/)

## Chapter 9

[Test harness and behavioral verification](ch09-testing.md)

- [Create a unit test](https://masstransit.massient.com/guides/unit-testing/)
- [Test a consumer](https://masstransit.massient.com/guides/unit-testing/consumer/)
- [Test using OpenTelemetry](https://masstransit.massient.com/guides/unit-testing/observe-telemetry/)
- [Test request/response](https://masstransit.massient.com/guides/unit-testing/request-response/)
- [Test a routing slip activity](https://masstransit.massient.com/guides/unit-testing/routing-slip-activity/)
- [Test a saga state machine](https://masstransit.massient.com/guides/unit-testing/saga/)
- [Test using the Microsoft Web Application Factory](https://masstransit.massient.com/guides/unit-testing/web-application-factory/)

## Chapter 10

[Operations, integration, and upgrades](ch10-operations.md)

- [Dashboard Web UI](https://masstransit.massient.com/configuration/dashboard/)
- [NServiceBus Integration Configuration](https://masstransit.massient.com/configuration/integrations/nsb/)
- [SignalR Integration](https://masstransit.massient.com/configuration/integrations/signalr/)
- [License Configuration](https://masstransit.massient.com/configuration/license/)
- [Logging Configuration](https://masstransit.massient.com/configuration/logging/)
- [Monitoring and Observability](https://masstransit.massient.com/configuration/observability/)
- [Change Log](https://masstransit.massient.com/reference/change-log/)
- [Coding Agent Skills](https://masstransit.massient.com/reference/coding-agents/)
- [Obsolete Methods/Features](https://masstransit.massient.com/reference/obsolete/)
- [NuGet Packages](https://masstransit.massient.com/reference/packages/)
- [Customer Support](https://masstransit.massient.com/reference/support/)
- [Upgrade History](https://masstransit.massient.com/reference/upgrade-history/)
- [Usage Telemetry](https://masstransit.massient.com/reference/usage-telemetry/)
