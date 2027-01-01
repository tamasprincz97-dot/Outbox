# Princz.Outbox documentation

Princz.Outbox writes messages to PostgreSQL in the same transaction as your business data, dispatches them to a broker, and deduplicates deliveries in the consumer's database. Start with the page that matches your task.

## Get started

- [How it works](../README.md#how-it-works) shows the write, dispatch and consume steps and the message lifecycle.
- [Quick start](../README.md#quick-start) writes an event with the Npgsql writer or EF Core.
- [Step by step with the order sample](tutorial.md) runs the full path: dispatch, retries, a dead-letter replay and a duplicate delivery.
- [Samples](../samples/README.md) lists the sample apps and what each one shows.

## Integrate and operate

- [Integration recipes](integrations.md) covers EF Core and Npgsql writers, a standalone dispatcher, MassTransit and Wolverine, and inbox consumers.
- [Switching from MassTransit's outbox](switch-from-masstransit.md) moves a running service, producer first, and shows the way back.
- [Production checklist](../README.md#production-checklist) lists connections, timeouts, vacuum, retention and WAL size.
- [Storage layouts and partitioning](storage-layouts.md) covers the tables, indexes and retention.
- [Monitoring and troubleshooting](monitoring.md) covers the library's telemetry and PostgreSQL diagnostics.

## Look up details

- [User guide](guide.md) is the full reference: guarantees, options, transports, the inbox and payload formats.
- [Options and measurements](performance/options.md) lists the performance options and the measurements behind them.
- [Release notes](performance/release-notes.md) track changes that affect existing applications.
- [Design, version 2](design/2026-12-29-design-v2.md) lists every design decision, what is built and what is open.
- [The messaging library](design/2026-12-30-messaging-library.md) is the design of the next product: handlers, sagas and schedules on top of the outbox.
- [`Send` and `Faulted<T>`](design/2027-01-01-send-and-faulted-findings.md) says what the two do, what a review found, and how it was fixed. [The design of `Faulted<T>`](design/2027-01-01-faulted-messages.md) has the reasons.
- [Messaging review and memory handover](handover-2027-01-01-messaging-review-and-memory.md) records the follow-up commits, measured checks and next implementation steps.
- [Consolidated messaging implementation plan](design/2027-01-01-messaging-next-implementation-plan.md) reconciles the reviews, performance priorities and remaining features.
- [Performance guide for the messaging library](performance/messaging-performance-guide-2026-12-31.md) says what each path costs, what to change in which order, and which rule decides.
