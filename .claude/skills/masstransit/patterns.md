# MassTransit implementation patterns

## Scoped message production

**Use when** a consumer, API handler, or service sends commands or publishes events.

**Apply it** by using the consume context inside a consumer or scoped producer interfaces from the relevant bus outside consumption. Choose Send or Publish according to ownership and subscription semantics.

**Trade-off**. The scope carries context and may determine outbox participation. Review deliberate bypasses explicitly.

## Layered recovery

**Use when** transient failures have different expected durations.

**Apply it** by nesting bounded retry inside redelivery and placing per-attempt buffering inside retry when the endpoint uses an outbox. Verify actual filter placement and inject one transient and one terminal failure.

**Trade-off**. Every redelivery can trigger another set of attempts. Long immediate retries can occupy all slots.

## Durable write and publish

**Use when** outgoing messages must survive a process restart after business state commits.

**Apply it** by choosing Bus Outbox or Consumer Outbox at the correct boundary, mapping outbox entities, applying migrations, and ensuring the business update and outgoing messages share the relevant transaction. Exercise broker failure after commit and process restart.

**Trade-off**. Store, deliver, and clean up additional state. Protect side effects with idempotency.

## Correlated workflow state

**Use when** multiple deliveries advance one workflow.

**Apply it** by selecting a stable correlation key, enforcing uniqueness on initial creation, declaring missing-instance and terminal behavior, and testing duplicate, concurrent, and reordered delivery.

**Trade-off**. Repository concurrency and retention policies become part of the behavior. A local partitioner reduces contention in one instance.

## Compensating itinerary

**Use when** each execution supplies a sequence of distributed activities.

**Apply it** by building the itinerary and attaching typed arguments. Give each reversible activity a log with the identity of the effect to undo. Subscribe to completion and compensation outcomes.

**Trade-off**. Compensation has its own failure modes and may need operator attention.

## Behavioral harness

**Use when** a test needs evidence of actual consume, send, publish, or saga transitions.

**Apply it** by registering the scenario in the harness, starting it, acting through the bus or application entry point, and asserting correlated observations under bounded timeouts.

**Trade-off**. Choose a real broker, repository, or scheduler when the result depends on that component.
