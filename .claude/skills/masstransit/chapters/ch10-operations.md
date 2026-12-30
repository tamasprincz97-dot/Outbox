# 10. Operations, integration, and upgrades

## Core idea

Make failure mode and message flow observable, and treat package upgrades and broker administration as versioned deployment work.

## Techniques

- Use structured logging and OpenTelemetry to distinguish send, receive, and consume operations. Subscribe to `DiagnosticHeaders.DefaultListenerName` for tracing and `InstrumentationOptions.MeterName` for metrics where supported. Check the exact instrument names and dimensions in the installed version.
- Triage from endpoint health and broker state to exception and message metadata. An error queue signals a different stage of failure from a skipped queue. Inspect repeated faults by endpoint and message type. Correlate logs to a specific workflow or delivery.
- Monitor job state and outbox delivery as well as broker backlog. For the Dashboard, verify transport coverage, required permissions, and authorization for operator actions.
- For NServiceBus interoperability, verify serialization mode, headers, and routing on both sides. For SignalR, distinguish the hub/backplane configuration from ordinary bus endpoint topology.
- For an upgrade, start from the installed version and consult the change log, upgrade history, obsolete APIs, and package list. Verify broker client changes, topology, serializer and test harness differences, and version-specific licensing requirements before changing deployment configuration.
- Treat usage telemetry, licensing, support, and external agent tooling pages as reference topics. Read their source documentation when the task concerns them.

## Worked example

After a package upgrade, a consumer starts reporting skipped messages. Compare the before/after message URN and serializer content type, then check whether endpoint registration and topology changed. Use a matching contract in a targeted harness test and confirm delivery on the deployed broker configuration.

## Connects to

[Contracts](ch01-contracts.md) · [Transports](ch08-transports.md) · [Testing](ch09-testing.md)

## Source pages

See [chapter 10 in the source map](sources.md#chapter-10).
