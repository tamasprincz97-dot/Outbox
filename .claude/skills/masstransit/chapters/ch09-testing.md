# 9. Test harness and behavioral verification

## Core idea

Drive messages through the same pipeline that the application uses and assert observable outcomes. Scope the harness and its timers to one scenario.

## Techniques

1. Register `AddMassTransitTestHarness` and the consumers, sagas, or activities being exercised. Start the harness before publishing or requesting. Dispose the service provider after the scenario.
2. Prefer asynchronous harness assertions correlated to the specific test message. Check published, sent, consumed, or saga-state observations according to the contract.
3. For request/response, use the request client and assert the response type and business values. For a saga, verify creation, state transitions, completion and out-of-order events. For a routing slip, include fault and compensation outcomes.
4. Configure test and inactivity timeouts deliberately. Bound negative assertions and enumerations. Use the version-appropriate harness APIs, including `Act` where available for explicit action boundaries.
5. Use WebApplicationFactory for the application entry point. Select a broker-backed harness and real persistence where the outcome depends on transport topology, database transactions, or failure recovery.

## Worked example

~~~csharp
await using var provider = new ServiceCollection()
    .AddMassTransitTestHarness(x => x.AddConsumer<SubmitOrderConsumer>())
    .BuildServiceProvider(validateScopes: true);

var harness = await provider.StartTestHarness();
await harness.Bus.Publish(new SubmitOrder(orderId));
var emitted = await harness.Published.Any<OrderSubmitted>(
    x => x.Message.OrderId == orderId);
~~~

Assert the boolean using the project's test framework. Check persistent business state separately if that is part of the contract.

## Connects to

[Bus configuration](ch02-bus-endpoints.md) · [Outbox](ch04-outbox.md) · [Operations](ch10-operations.md)

## Source pages

See [chapter 9 in the source map](sources.md#chapter-9).
