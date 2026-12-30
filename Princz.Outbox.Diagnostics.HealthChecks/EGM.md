# Princz.Outbox.Diagnostics.HealthChecks

## Overview
This optional package adds three .NET health checks for the outbox: one for the backlog, one for a broker outage and one for
a stalled worker. The checks read the in-process `OutboxDispatchState` that the worker in `Princz.Outbox` updates. They
query neither the database nor the broker, so a probe adds no load to either.

Project facts, from `Princz.Outbox.Diagnostics.HealthChecks.csproj`:
- The target framework is `net10.0` and the package version is 0.2.0.
- The only package dependency is `Microsoft.Extensions.Diagnostics.HealthChecks`. Its version is set in
  `Directory.Packages.props` at the repository root.
- The only project dependency is [Princz.Outbox](../Princz.Outbox/EGM.md).
- The project has no README of its own, so the package contains the repository's README.

## Interface
Public types:
- `OutboxHealthChecksBuilderExtensions.AddOutboxChecks` registers the three checks on an `IHealthChecksBuilder`, with an
  optional delegate for the thresholds, and returns the same builder.
  [OutboxHealthChecksBuilderExtensions.cs:AddOutboxChecks]
- `OutboxHealthCheckOptions` holds the thresholds. `DegradedPendingAge` is 5 minutes by default, `UnhealthyOutage` is 2
  minutes, `DegradedPause` is 5 minutes, and `StallAfter` is null, which means that the limit is computed from `OutboxOptions`.
  [OutboxHealthCheckOptions.cs:OutboxHealthCheckOptions]

Registered checks, whose names and tags hosts use to map probes:
- `outbox-backlog` has the tag `outbox`. [OutboxHealthChecksBuilderExtensions.cs:outbox-backlog]
- `outbox-broker` has the tag `outbox`. [OutboxHealthChecksBuilderExtensions.cs:outbox-broker]
- `outbox-worker` has the tags `outbox` and `live`. [OutboxHealthChecksBuilderExtensions.cs:outbox-worker]

Internal types:
- `OutboxBacklogHealthCheck`, `OutboxBrokerHealthCheck` and `OutboxWorkerHealthCheck` implement the checks.
  [OutboxHealthChecks.cs:OutboxBacklogHealthCheck]

## Invariants
- `outbox-backlog` must never return `Unhealthy`. It returns `Degraded` when the oldest message that can be dispatched now
  is older than `DegradedPendingAge`. A message that still waits for its retry time does not count. All instances share the
  backlog, so a failed probe would remove the instances that drain it. [OutboxHealthChecks.cs:OutboxBacklogHealthCheck]
- `outbox-broker` returns `Unhealthy` only when an outage of the fresh lane has lasted longer than `UnhealthyOutage`. A
  shorter outage is `Healthy`, and an outage that only the retry lane meets is not seen.
  [OutboxHealthChecks.cs:OutboxBrokerHealthCheck]
- `outbox-broker` returns `Degraded`, never `Unhealthy`, when this process has paused a destination for longer than
  `DegradedPause`, because a restart does not make a queue answer. [OutboxHealthChecks.cs:PausedDestinations]
- `outbox-broker` must not get the tag `ready`. All instances share the broker, so a readiness probe would take all of them
  out of service at once. A host that wants this can map the check by name.
  [OutboxHealthChecksBuilderExtensions.cs:AddOutboxChecks]
- `outbox-worker` returns `Unhealthy` when no fresh batch has started for longer than the stall limit. The time counts from
  the later of the worker's start and the last fresh batch, so a batch that was dispatched by hand before the worker started
  does not count. [OutboxHealthChecks.cs:LastFreshBatchStartedAt]
- `outbox-worker` reports `Healthy` when no worker has started in this process. [OutboxHealthChecks.cs:WorkerStartedAt]
- The other two checks are also `Healthy` in such a process, because only the worker records the outage and the oldest
  pending message. [OutboxHealthChecksBuilderExtensions.cs:AddOutboxChecks]
- No check reports a database outage directly. A fresh batch counts as started even when its read fails, the backlog
  keeps the last observed write time, and a failed read neither starts nor ends a broker outage. The age of the backlog
  and of an outage that was already recorded goes on growing, so both checks can still get worse. Only an attempt that hangs
  past the stall limit makes `outbox-worker` unhealthy. Add a separate database check when that matters.
  [Princz.Outbox/Outbox/BackgroundService/OutboxPipeline.cs:StartFreshBatch]
- Without `StallAfter`, the stall limit is `BatchReadTimeout` + `PublishBatchTimeout` + 30 seconds for the save + 5 seconds
  for the longest pause (after a worker error or an outage) + `PollInterval` + 55 seconds of margin. That is 155 seconds with the default options.
  [OutboxHealthCheckOptions.cs:StallLimit]
- The 30-second save limit and the 5-second longest pause are private copies of limits in the core package. Nothing links
  them at compile time, so a change in the core must be repeated here. [OutboxHealthCheckOptions.cs:SaveLimit]
  - The save limit is `SaveTimeout`. [Princz.Outbox/Outbox/BackgroundService/OutboxDispatcher.cs:SaveTimeout]
  - The longest pause is `MaxDelaySeconds`, the cap of the pause after a worker error.
    [Princz.Outbox/Outbox/BackgroundService/OutboxBackgroundService.cs:MaxDelaySeconds]
- The checks and the dispatcher must share one `OutboxDispatchState` singleton. Registration uses `TryAddSingleton`, so the
  order of registration does not matter. [OutboxHealthChecksBuilderExtensions.cs:TryAddSingleton]
- The clock is the registered `TimeProvider`, or `TimeProvider.System` when none is registered.
  [OutboxHealthChecksBuilderExtensions.cs:Clock]
- The thresholds are not validated, so zero and negative values are accepted.
  [OutboxHealthCheckOptions.cs:DegradedPendingAge]
- Each check chooses its own status, and the registrations set no failure status.
  [OutboxHealthChecksBuilderExtensions.cs:HealthCheckRegistration]

## Side Effects
- `AddOutboxChecks` adds options for `OutboxHealthCheckOptions` and `OutboxOptions` to the service collection.
  [OutboxHealthChecksBuilderExtensions.cs:AddOptions]
- `AddOutboxChecks` adds the `OutboxDispatchState` singleton when it is missing.
  [OutboxHealthChecksBuilderExtensions.cs:OutboxDispatchState]
- `AddOutboxChecks` adds three health check registrations. It does not look for existing ones, so a second call adds the same
  names again. [OutboxHealthChecksBuilderExtensions.cs:HealthCheckRegistration]
- A running check only reads the shared state, the options and the clock. [OutboxHealthChecks.cs:CheckHealthAsync]

## Verification
The library has one test project, and it needs Docker (Testcontainers). Run from the repository root:
- Run: `dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release`
- Health check tests only:
  `dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release --filter "FullyQualifiedName~OutboxHealthCheckTests"`
