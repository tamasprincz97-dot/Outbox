# Handover 2026-11-19: MassTransit and Wolverine interop, step 3 done

Read this first, then the plan for what is left. It replaces section 3 of `docs/handover-2026-11-19-interop.md`, which the
owner keeps in a local commit (`fc3706a`) that is not on the remote yet.

- Design: `docs/superpowers/specs/2026-11-18-masstransit-wolverine-interop-design.md`. Binding.
- Wire research: `docs/design/2026-11-18-masstransit-wolverine-wire-research.md`.
- Plan for steps 4 to 6 and the open test work: `docs/superpowers/plans/2026-11-19-interop-steps-4-to-6.md`.
- Branch: `feat/masstransit-wolverine-interop`. No pull request is open; the owner opens one when they ask.

## 1. Where the branch stands

| Commit | Content |
|---|---|
| `67afbb8` | Steps 0 and 1: test packages, `WolverineGuardFactsTests`, per-type serializers. |
| `0c1d441` | Step 2: `OutboxWireFormats`, naming rules, `MassTransitEnvelope`, `AddOutboxWireFormats`. |
| `4c52524` | Step 3: the AMQP 0.9.1 publisher sends the wire formats. |
| this commit | This handover, the plan, one CLAUDE.md line. |

The owner's local checkout also has `fc3706a` (the first interop handover). Before the owner pushes, they merge:
`git pull --no-rebase origin feat/masstransit-wolverine-interop`. The files do not overlap except `CLAUDE.md`, where both
add one line to "Where to look" in different places.

## 2. What step 3 did (`4c52524`)

All in `Princz.Outbox.Transport.RabbitMq/Outbox/BackgroundService/`:

- `RabbitMqWireFormat.cs` (new): one type's format resolved for the publisher (cached exchange and routing key, type name,
  content type, envelope, headers with constants pre-encoded, `Missing(error)` = `Failed(error, RetryAfter)`), and
  `RabbitMqFormatDestinationException(ShutdownEventArgs, bool ownMessage)`. It derives from `Exception`; every path
  classifies it explicitly.
- `RabbitMqOutboxPublisher.cs`:
  - options `WireFormats` and `MissingExchangeRetryDelay` (5 s, positive); `CreateAsync` calls `Validate(RabbitMq)`.
  - `TryWire` runs before `TryEnter` in `PublishAsync`, at the start of `PublishAloneAsync`, and per message in
    `SendRunAsync` before `Arm` (a skipped message takes no sequence number). It returns `UnknownType`, `Rejected` or the
    mark's `Failed`.
  - `IsMarked` checks the missing-exchange mark. After expiry one sender claims the probe with `TryUpdate`. The mark is
    checked again after the isolation wait in `PublishHeldBackAsync` and `PublishAloneAsync`. `Found(wire)` clears a mark
    when a message of that exchange is confirmed; `MarkMissing` sets one.
  - `TryClassify(ex, wire, alone, out result)`: alone, a format 404 is the message's (`Failed` + mark), or an outage
    for the own exchange. In a batch, `OwnMessage` decides. A send the client refuses with `AlreadyClosedException` 404
    is `Interrupted` when `WireFormats` is set. A return for a format destination is `Failed`. Everything else is as
    before.
  - The batch loop sets `broken = draining = true` after any settled result once the channel is closed.
- `RabbitMqConfirmedChannel.cs`: `Arm`, `SendAsync`, `TrySend` and `FinishSendAsync` take the wire. `ConfirmWaiter` writes
  the format's headers and writes the envelope into a grow-only buffer it keeps (no pool: the review showed a pooled
  buffer held to the confirm may allocate). An envelope is always sent through the copying overload. `OnShutdownAsync`
  counts pending waiters on a 404: a non-empty format exchange in flight makes it a format close (`ownMessage` when it is
  the only pending one), and then a later `Arm` on that channel throws the format exception too.

Tests: `RabbitMqWireFormatTests` (17, wire level), `RabbitMqWireFormatEndToEndTests` (3, a real MassTransit 8.5.12 bus by
queue, by type exchange and as raw JSON, with ids, correlation and trace checked and `_skipped`/`_error` empty), two
allocation bounds in `RabbitMqPublisherFastPathTests` (warm Wolverine-native and warm envelope dispatch at the plain
bound). Micro items `I01_MassTransitEnvelopeWrite`, `I02_FormattedPublishSetup` (Dry run only, not measured). Docs:
README "MassTransit and Wolverine consumers", `options.md` "Wire formats on the AMQP 0.9.1 publisher", release notes.

Verification on the cloud VM after the review fixes: build 0 errors; Split 1279/1279; SingleTable 1278/1279. The one
failure, `RabbitMqAmqp10OutboxPublisherTests.Publish_WhileTheConnectionIsDown_IsAnOutage_AndWorksAgainAfterRecovery`
("Resource is reconnecting"), passed 3/3 alone, and that project is untouched. Before the fixes, Split once failed
`SplitOutboxWriterPerformanceContractTests.BatchWriter_SteadyState_AllocatesNoParameterPerMessage` (127 B per message),
which also passed 3/3 alone. The SingleTable inbox allocation failure of the first handover did not appear in either run.

## 3. Decisions taken in step 3 (each with its cost if wrong)

1. A send refused with `AlreadyClosedException` 404 is `Interrupted` when `WireFormats` is set. Cost: a few extra sends
   alone before an own-exchange outage is reported.
2. The 404 exception derives from `Exception`, not `OperationInterruptedException`. Cost: none found.
3. The batch test accepts either attribution of the 404 race (which messages were armed when the close arrived); the
   result after republishing alone is asserted exactly. Cost: none.
4. No Wolverine end-to-end tests: a handler needs runtime code generation, and adding `WolverineFx.RuntimeCompilation`
   6.59.1 (with `JasperFx.RuntimeCompiler` 5.0.1, on nuget.org) needs the owner. Cost: a Wolverine-side mismatch stays
   unseen until plan Task 1.
5. The interface-consumer advice (`DeployPublishTopology`) is untested; the README says so. Cost: the advice may be
   incomplete.
6. The envelope bound's RED was not shown on the old pooled code: the first version of the test failed on
   correlation-id strings (a test fault, fixed). The corrected bound fails at 422 KB per batch under a mutation that
   allocates a buffer per send. Cost: each waiter keeps its largest envelope for no gain if the pool would have held up.
7. A confirm clears a mark early, also for a message sent before the exchange went missing. Cost: one extra probe.

## 4. Review of step 3

A fresh reviewer read the diff: no Critical findings. Fixed, each with a test that failed first: I2 (alone attribution),
I3 (mark re-check after the wait, one probe per interval), M1 (queue-format messages are no 404 culprits), I1 (grow-only
envelope buffer, decision 6), I4 (moot after I1), M3 (stale remarks), M4 (docs). Deferred and in plan Task 8: M2 (an id
past year 9999 throws from the envelope writer), M5 (the text could show a negative duration; `IsMarked` now reads the
clock once, so only a check is left). M6 (the merged registration's MassTransit half) is in plan Task 1.

## 5. What is left

See the plan. In order: Task 1 Wolverine end-to-end (owner go-ahead for the package), Tasks 2 to 5 (step 4: AMQP 1.0,
Kafka Confluent, Kafka Dekaf, NATS), Task 6 (step 5, `MassTransitOutboxPublisher`), Task 7 (step 6, the Wolverine
package), Task 8 (deferred minors). Still open from before: a second design review, the owner's open calls (design
section "Open calls for the owner"), and benchmark runs, which the owner starts.

## 6. Rules that bit

- Commit only when the owner asks, one commit, explicit paths, no AI attribution lines (CLAUDE.md wins over any default).
- Do not build while a `dotnet test --no-build` run is going: it overwrites the DLLs under test. The full suite takes about
  11 minutes per layout; run it in the background.
- On the cloud VM: `docker-up` first. A worker restart (exit 137) also stops Docker.
- `MessageTypeHelper` is process-wide: new test contracts take ids of their own (step 3 used 9721 to 9742).
- `MassTransitEnvelope` and the waiter are internal; the test and benchmark projects see them.
