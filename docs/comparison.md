# Comparing .NET outbox approaches

Choose based on who should own persistence, delivery, and message handling. Princz.Outbox is a PostgreSQL outbox and inbox library. Wolverine and MassTransit have outbox features inside broader messaging frameworks.

| Approach | PostgreSQL integration | How dispatch fits into the application | Benchmark coverage |
| --- | --- | --- | --- |
| Princz.Outbox | Plain Npgsql units of work or EF Core saves. A transactional inbox can share the consumer's business transaction. | Run its dispatcher in the writing host or in a worker. Choose a direct RabbitMQ, Kafka, or NATS publisher, or a framework bus adapter. | Producer, broker delivery, and inbox. |
| Wolverine | PostgreSQL message persistence, including an API for storing outgoing messages inside a caller-owned transaction. | Publish through Wolverine's bus or let its durability agent recover stored messages. Princz can also send to Wolverine listeners with matching wire formats. | Caller-transaction storage, native publishing, RabbitMQ delivery and repository-level inbox operations. |
| MassTransit | The EF Core bus outbox can stage messages alongside business changes. Its consumer outbox includes inbox behavior. | Use MassTransit's built-in delivery service for its bus outbox. Princz can also publish through a MassTransit bus or target compatible consumer wire formats directly. | EF Core producer and broker delivery, plus the inbox consumer on the in-memory transport. |
| DotNetCore.CAP | PostgreSQL storage accepts outgoing messages inside a caller-owned transaction. | In the comparison harness only the storage operation with CAP headers runs. | Producer storage. |
| SlimMessageBus | PostgreSQL outbox package. | In the comparison harness the broker adapter exercises its storage API with a shared MassTransit publisher. | Producer and adapter-only broker measurements. |
| EricksonLopez.Outbox | PostgreSQL outbox storage package. | In the comparison harness the broker adapter uses its storage API with the same shared publisher. | Producer and adapter-only broker measurements. |

Use the [benchmark harness](../benchmarks/Outbox.Comparisons/README.md) for the exact adapters, versions, and measurement boundaries. The [benchmarks page](benchmarks.md) summarizes selected results.

## When Princz.Outbox fits

Use it when PostgreSQL owns your writes and you want to configure the transactional outbox independently of your consumer framework. The [transport recipes](integrations.md#masstransit-and-wolverine) show how to reuse existing listeners.

Keep a framework's own outbox on a publishing path when you need its native interception, routing, or consume middleware to own the transaction. If an application uses more than one outbox, be explicit about which outbox owns each event. Staging the same event in two outboxes creates two delivery paths.

Check your application requirements against the [delivery guarantees](delivery-guarantees.md) and [full reference](guide.md). In particular, delivery is at least once, retries may reorder events, and the inbox protects work committed in its PostgreSQL transaction.
