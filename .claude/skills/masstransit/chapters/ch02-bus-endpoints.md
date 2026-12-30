# 2. Bus, endpoints, and topology

## Core idea

Register consumers and their dependencies first, then configure how each transport hosts and routes them. Separate endpoint identity from message identity.

## Decisions and techniques

- Use `AddMassTransit` for registrations and a `Using*` callback for transport configuration. Set host options, middleware, and explicit endpoints before calling `ConfigureEndpoints(context)`.
- Prefer one queue per consumer or closely coupled consumer group. Separate queues let each workload own concurrency and recovery policy. When sharing an endpoint, ensure definitions and callbacks attach shared middleware once.
- Use `ConsumerDefinition<T>` for consumer-specific limits and configuration. Use `AddConfigureEndpointsCallback` for consistent endpoint defaults. When hand-configuring an endpoint, use `ConfigureConsumer<T>(context)` and check automatic endpoint exclusion.
- Use `PrefetchCount` to control deliveries in flight from the broker and `ConcurrentMessageLimit` to control processing concurrency at the appropriate scope. Batch consumers need enough prefetch and concurrency for batches to fill.
- Inspect message entity names, endpoint names, bindings, subscriptions, and routing keys independently. Predeploy topology where the deployment requires it. Renaming a queue or entity can affect existing subscriptions and backlog.
- Use **MultiBus** for separate bus instances, selecting the corresponding scoped producer with `Bind<TBus, TValue>` where documented. Use **Mediator** for in-process dispatch, where application and transport behavior differ.

## Worked example

~~~csharp
services.AddMassTransit(x =>
{
    x.AddConsumer<SubmitOrderConsumer>();
    x.SetKebabCaseEndpointNameFormatter();
    x.UsingRabbitMq((context, cfg) =>
    {
        cfg.ConfigureEndpoints(context);
    });
});
~~~

The formatter sets the default queue name for the registered consumer. Check deployed queue names before changing it in an existing service.

## Connects to

[Contracts](ch01-contracts.md) · [Transports](ch08-transports.md)

## Source pages

See [chapter 2 in the source map](sources.md#chapter-2).
