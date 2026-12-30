# 5. Saga state machines and persistence

## Core idea

Use a saga for a workflow that advances across correlated messages. Persist the state needed to process the next event after restart and design for concurrent or out-of-order deliveries.

## Techniques

- Define a `MassTransitStateMachine<TState>` and a state instance implementing `SagaStateMachineInstance`. Declare events, map instance state, configure behavior with `Initially` and `During`, and decide when a completed instance should be removed.
- Correlate by stable GUID where possible. For query-based correlation, check repository support and index lookup fields. Protect initial creation by enforcing uniqueness of the alternate business key.
- Handle missing instances deliberately. Depending on the event, a missing instance can be normal, require redelivery, or deserve a domain response. Test duplicates, late arrivals, and terminal behavior.
- Choose optimistic or pessimistic concurrency based on repository support. Use short retry for expected optimistic conflicts and buffer outgoing effects until state is saved. Per-key partitioning limits local contention. Repository constraints protect concurrent writers across replicas.
- Use state-machine requests for asynchronous workflow steps. Model completed, faulted, and timeout paths. Persist the request identifier as required by the request mapping.
- Use composite events when progress depends on multiple signals. Declare them after configuring the underlying event behaviors so their activities execute in the intended order.
- Use consumer sagas for interface-driven behavior when appropriate. The repository's correlation model still determines which instances receive the message.

~~~csharp
Event(() => OrderSubmitted, e => e.CorrelateById(x => x.Message.OrderId));

Initially(
    When(OrderSubmitted)
        .TransitionTo(Submitted));
~~~

## Worked example

A payment response may arrive before an order event. If that response is allowed to create the saga, configure correlation and initialization for both events and test both orders. If only the order may create it, define what an early payment response should do instead of relying on arrival order.

## Repository selection

Compare identity-only and query-capable repositories, consistency and lock behavior, indexing, and migration requirements. For EF Core, check the saga mapping, primary key and concurrency token. For Redis/Valkey or Azure Session State, check identity and session/locking requirements. The source map lists all repository providers.

## Connects to

[Outbox](ch04-outbox.md) · [Workflows](ch06-workflows.md) · [Testing](ch09-testing.md)

## Source pages

See [chapter 5 in the source map](sources.md#chapter-5).
