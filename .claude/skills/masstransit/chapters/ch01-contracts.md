# 1. Contracts, producers, and requests

## Core idea

Treat message types and routing semantics as public contracts. The fully qualified .NET message name contributes to its wire identity, so namespace changes need a compatibility plan.

## Decisions and techniques

- **Send** a command to the endpoint that owns the action. **Publish** a past-tense event so independently deployed subscribers can react. Choose the overload and message type deliberately because the declared type affects topology and serialization.
- Keep contracts data-only and share the contract assembly where appropriate. Prefer additive evolution and verify older readers against the actual serializer. Keep domain entities and behavior in the application.
- Use the closest scoped producer. In a consumer, send, publish, or respond through the consume context so correlation and conversation metadata flow. Outside consumption, inject the scoped producer interfaces.
- Treat **MessageId**, **CorrelationId**, **ConversationId**, **InitiatorId**, and **RequestId** as distinct. Identify a business operation explicitly when application-level idempotency is required.
- Use `IRequestClient<T>` for bounded asynchronous request/response. Use `RespondAsync` for typed replies and model ordinary negative results as additional response types. Handle timeouts and request faults separately. Canceling the caller's wait can leave a request available for processing.
- For an external producer, inspect the envelope, content type, message URN, and headers. Scope raw JSON support to the interop endpoint. Choose MessageData for claim-check storage and align payload TTL and access permissions with retry and retention.

## Worked example

An order API sends a command to the order service. The consumer persists the order and publishes an event through its consume context. Billing and fulfillment subscribe independently. A synchronous order-status query can return either a status or a typed missing result.

~~~csharp
var response = await client.GetResponse<OrderStatusResult, OrderNotFound>(
    new CheckOrderStatus(orderId), cancellationToken);
~~~

## Failure modes

Publishing to a message type with no matching subscription and sending to the wrong queue require different topology fixes. A namespace change can cause a valid JSON payload to arrive under a message identity the endpoint does not consume.

## Connects to

[Bus and endpoints](ch02-bus-endpoints.md) · [Outbox](ch04-outbox.md)

## Source pages

See [chapter 1 in the source map](sources.md#chapter-1).
