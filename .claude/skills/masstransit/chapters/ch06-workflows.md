# 6. Routing slips and job consumers

## Core idea

Use a routing slip for a per-execution itinerary of distributed activities. Use a job consumer for long-running work that needs coordination, progress, cancellation, or dedicated concurrency.

## Routing slip techniques

1. Create a tracking identifier and a `RoutingSlipBuilder`. Add each activity with its execute address and typed arguments. Use shared variables for data later activities need.
2. Implement `IActivity<TArguments, TLog>` for a compensating activity, or `IExecuteActivity<TArguments>` for an execute-only activity. Supply a compensation log with the information needed to reverse that activity's effect.
3. Subscribe to completion, faults, and compensation outcomes. A monitoring saga can track an itinerary by its tracking identifier. Exercise the full fault path and compensation failures.
4. Design compensation as business work with its own idempotency. Keep activity arguments, shared variables, and compensation logs small and intentional.

## Job consumer techniques

- Implement `IJobConsumer<TJob>` and use the job context to observe cancellation and report progress. Register the job saga state machines where they are hosted and use durable saga persistence for recoverable work.
- Select concurrency limits, timeout, cancellation timeout, and retry policy independently. Inspect assignment and instance properties if jobs need workers with particular capabilities.
- Design progress and saved job state so a subsequent attempt can resume safely. Verify which actions are allowed in each job state, including cancellation, retry, and finalization.

## Worked example

A fulfillment itinerary reserves inventory, charges payment, then arranges shipment. A shipment failure can trigger compensation of prior compensating steps. Store reservation and payment identifiers in each step's own log. Use a saga if the application must expose durable fulfillment status outside the itinerary.

## Connects to

[Sagas](ch05-sagas.md) · [Scheduling](ch07-scheduling.md) · [Testing](ch09-testing.md)

## Source pages

See [chapter 6 in the source map](sources.md#chapter-6).
