# 7. Message scheduling and timers

## Core idea

Choose scheduling by required capabilities and where timer state must live. Delayed delivery for a failed message, a business deadline, and a recurring schedule have different configuration needs.

## Decisions

- Use transport scheduling when the selected broker supports the needed delay and cancellation semantics. Check the transport setup on both DI and bus sides.
- Use Quartz.NET or Hangfire for scheduler-backed workflows and recurring messages. Configure durable storage and verify cluster behavior where multiple scheduler instances are deployed.
- Use the scoped scheduler or the consumer context according to the call site. Choose scheduled send for a specific destination and scheduled publish for subscribers to a type.
- For saga timers, store the scheduling token as required by the state machine. Unschedule when the workflow no longer needs the deadline, and define safe behavior if the message is already in transit.
- Configure delayed redelivery with the appropriate transport support, or scheduled redelivery with a configured scheduler. Verify broker plugins, version-specific alternatives, cancellation support, and restart behavior before committing to a design.

## Worked example

An order saga schedules a payment timeout when an order enters the payment-pending state. When payment succeeds it unschedules the timeout and transitions. A stale timeout arriving after payment should be safely handled in the new state. Test the race at the state-machine boundary and verify persistence with the selected scheduler.

## Connects to

[Recovery](ch03-resilience.md) · [Sagas](ch05-sagas.md) · [Transports](ch08-transports.md)

## Source pages

See [chapter 7 in the source map](sources.md#chapter-7).
