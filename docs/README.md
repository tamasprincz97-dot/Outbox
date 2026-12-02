# Princz.Outbox documentation

Princz.Outbox stores messages in a PostgreSQL transaction alongside your business data, dispatches them through a broker, and can deduplicate deliveries in a consumer's database. Start with the page that matches what you need to do.

## Get started

- [Transactional outbox and inbox](delivery-guarantees.md) explains the problem, the transaction boundaries, and when duplicate delivery can occur.
- [Quick start](../README.md#quick-start) shows how to write an event alongside an EF Core change.
- [Step by step with the order sample](tutorial.md) runs the full path and exercises retries, dead-letter replay, and the inbox.
- [Sample applications](../samples/README.md) lists the projects, commands, and features each app demonstrates.

## Integrate and operate

- [Integration recipes](integrations.md) covers EF Core, Npgsql, standalone dispatch, MassTransit and Wolverine, and transactional inbox consumers.
- [Configuration and operations](configuration.md) explains the defaults and lists the decisions to make before deploying.
- [Storage layouts and partitioning](storage-layouts.md) covers the PostgreSQL tables, indexes, and retention.
- [Monitoring and troubleshooting](monitoring.md) covers the library's telemetry and PostgreSQL diagnostics.

## Evaluate and look up details

- [Feature comparison](comparison.md) compares the PostgreSQL outbox role with Wolverine, MassTransit, and other libraries covered by the benchmark harness.
- [Benchmarks](benchmarks.md) compares business and bulk transaction sizes, RabbitMQ delivery, and inbox handling with different payloads. It includes the guarantees exercised and commands to repeat the runs.
- [Diagrams](diagrams.md) walks through a successful dispatch, a lost completion commit, and inbox deduplication.
- [Full reference](guide.md) lists package responsibilities, type registration, APIs, detailed transport setup, and payload formats.
- [Release and migration notes](performance/release-notes.md) tracks changes that affect existing applications.
