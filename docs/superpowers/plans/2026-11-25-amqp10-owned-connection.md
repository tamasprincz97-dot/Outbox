# AMQP 1.0 publisher owns its connection (ADR-1 Option B): Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** `RabbitMqAmqp10OutboxPublisher` opens, replaces and closes its own AMQP 1.0 connection, and it alone recovers its sender links. A session the broker ended then ends by itself, and failed link opens no longer pile up client publisher entries (dropped-items section 1 item 5).

**Architecture:** `CreateAsync(ConnectionSettings, ...)` opens a connection the publisher owns. When a link open fails under an open connection for a reason other than a missing target, the publisher closes that connection and opens a new one, at most once per `RetryOpenAfter`. Closing the old connection discards every entry the failed opens left in it. A `ChangeState` handler closes every sender when the connection leaves `Open`. The client then has nothing of the outbox's to reattach, and each link reopens on its next send. That replaces `NotOpenSince` and the 30-second `SenderRecoveryGrace`.

**Tech Stack:** .NET 10, RabbitMQ.AMQP.Client 1.4.1, RabbitMQ 4.4 (Testcontainers), xUnit.

**Spec:** `docs/design/2026-11-15-amqp10-connection-ownership.md`: Option B, its "Action items (if B is chosen)", and finding 2 of "Two findings to decide together with this". Finding 1 (keep the client's publisher object) is out of scope: replacing the connection already clears what it would clear.

## Owner decisions (confirmed 2026-11-25; execution: native)

1. **The public `CreateAsync(IConnection, ...)` overload is removed** (ADR action item 4). Keeping it would keep Option A's unbounded outage and the leak for its callers. Tests use an internal factory overload instead.
2. **Connection replacement reuses `RetryOpenAfter` (1 s)** as the ADR says, instead of a separate, longer interval.
3. **No metrics reporter option.** The owned connection is created with the client's default (none). Add an option when a host asks for one.

## Global Constraints

- Breaking API changes are allowed; each one goes in `docs/performance/release-notes.md`.
- Behaviour changes go in the README section "Publishing over AMQP 1.0" (`README.md:521` onwards) and in `docs/performance/options.md` where the publisher is described.
- The test command needs Docker: `dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release --filter "FullyQualifiedName~RabbitMqAmqp10"`.
- Build `benchmarks/Outbox.Comparisons` after the signature change (`PublisherComparison.cs:71-73`).
- Commit only on the owner's go-ahead: one commit, explicit paths, no AI attribution lines.
- Files keep their encoding and line endings (CRLF).

## Review Focus

1. **A send in flight on the old connection when it is replaced** must be classified against that send's own connection. The old connection is closed, so that is `Outage` or `Interrupted`, never `Failed`. Classifying against the new, open connection would charge the message. Pinned by Task 2's `SendsInFlightWhenTheConnectionIsReplaced_AreNeverCharged`.
2. **An oversized row with `MaxMessageBytes = null`** ends one session per attempt. Its alone republish on a fresh connection must be `Rejected` (dead-lettered), not loop forever. Pinned by Task 2's `Dispatch_WithOneOversizedRowAndNoLocalLimit_DeadLettersIt_AndCompletesTheRest`.
3. **A replacement whose new connection cannot be opened** (broker down, bad credentials) is an `Outage`, and it is tried again no sooner than `RetryOpenAfter`. It must neither throw out of `PublishAsync` nor open connections in a tight loop. Pinned by Task 2's `AReplacementThatCannotConnect_IsAnOutage_AndIsTriedAgainAfterRetryOpenAfter`.
4. **Client publisher entries** on the publisher's connection must stay bounded through a connection-down outage. Today the count grows once per second per link. Pinned by an added assertion in Task 3's recovery test.
5. **`DisposeAsync` during a replacement** closes the connection that is current at that moment and leaves no connection open. Pinned by Task 1's `Dispose_ClosesItsConnection_AlsoDuringAReplacement`.

---

### Task 1: The publisher owns its connection

**Files:**
- Modify: `Princz.Outbox.Transport.RabbitMqAmqp10/Outbox/BackgroundService/RabbitMqAmqp10OutboxPublisher.cs` (fields `:114`, constructor `:143-159`, `CreateAsync` `:161-192`, `Sender` `:70-77`, dispose `:468-492`)
- Modify: `Princz.Outbox.Test/TestUtils/RabbitMqPublisherFixture.cs:28` (split out a settings builder)
- Modify: `Princz.Outbox.Test/TestUtils/Amqp10TestBroker.cs` (expose the settings)
- Modify: every `CreateAsync(broker.Connection, ...)` call in `RabbitMqAmqp10OutboxPublisherTests.cs`, `RabbitMqAmqp10WireFormatTests.cs` and `RabbitMqWireFormatEndToEndTests.cs:122` (about 45 calls)
- Modify: `benchmarks/Outbox.Comparisons/PublisherComparison.cs:71-73`

**Interfaces:**
- Produces:
  - `public static ValueTask<RabbitMqAmqp10OutboxPublisher> CreateAsync(ConnectionSettings settings, RabbitMqAmqp10OutboxPublisherOptions options, CancellationToken ct = default)`.
  - `internal static ValueTask<RabbitMqAmqp10OutboxPublisher> CreateAsync(Func<CancellationToken, Task<IConnection>> connect, RabbitMqAmqp10OutboxPublisherOptions options, Func<IPublisher, IMessage, Task<PublishResult>>? send = null, CancellationToken ct = default)`. It replaces the internal overload that took an `IConnection`.
  - `internal IConnection Connection { get; }`: the current connection, for tests.
  - `Sender(IPublisher publisher, IConnection connection)` with `internal IConnection Connection`.
  - Test helpers `RabbitMqPublisherFixture.Amqp10Settings(string connectionString)` returning `ConnectionSettings`, and `Amqp10TestBroker.Settings`.

- [ ] **Step 1: Write the failing tests** in `RabbitMqAmqp10OutboxPublisherTests`:
  - `Create_FromSettings_OwnsItsConnection_AndDisposeClosesIt`: after `CreateAsync(broker.Settings, options)`, the publisher's `Connection.State == State.Open`, and that connection is not `broker.Connection`. After `DisposeAsync`, it is `State.Closed`.
  - `Dispose_ClosesItsConnection_AlsoDuringAReplacement`: start `DisposeAsync` while a fake `connect` is held on a `TaskCompletionSource`, then release it. Assert that every connection `connect` returned ends `Closed`.
  - Rename `Dispose_ClosesTheLinks_AndLeavesTheConnectionOpen` to `Dispose_ClosesTheLinks_AndItsConnection`, and assert `Closed`.
- [ ] **Step 2: Run them and see them fail to compile** (no settings overload yet).
- [ ] **Step 3: Implement the overloads.**
  - The public one calls the internal one with `ct => AmqpConnection.CreateAsync(settings, ...)`, passing the client's default metrics reporter.
  - Validate the options before connecting. A failed first link open closes the new connection before it rethrows.
  - `_connection` becomes a mutable field, read with `Volatile.Read`.
  - `Sender` records the connection it was opened on.
  - `DisposeCoreAsync` closes the links, then the current connection, and swallows a close error of an already-closed connection the same way `CloseQuietlyAsync` does.
  - Rewrite the class summary at `:12-16`: the publisher owns the connection; the caller owns the topology.
- [ ] **Step 4: Move all test call sites to `broker.Settings`.**
  - `PublishPastTheDeadline_ThenFaultTheSendAsync` and the other fake-send tests use the internal overload with `_ => Task.FromResult(broker.Connection)`.
  - `ALinkThatCannotBeOpened_LeavesNoPublisherBehindInTheConnection` reads `publisher.Connection.Publishers`.
- [ ] **Step 5: Update `PublisherComparison.cs:71-73`** to pass the settings it already builds, and build it: `dotnet build benchmarks/Outbox.Comparisons -c Release`. Expected: no errors.
- [ ] **Step 6: Run the AMQP 1.0 tests.** Expected: all pass, except `AnOversizedMessage_WithNoLocalLimit_EndsTheSession_AndEveryLaterPublishOnTheConnectionIsAnOutage`, which still passes unchanged until Task 2.

### Task 2: Replace a connection whose session the broker ended

**Files:**
- Modify: `RabbitMqAmqp10OutboxPublisher.cs`: `OpenAsync` `:354-385`, `PublishCoreAsync` `:225-293` (every `_connection.State` read), `IsOpen` `:327-341`, the remarks' "Known limit" paragraph `:57-64`.
- Test: `RabbitMqAmqp10OutboxPublisherTests.cs`, `RabbitMqAmqp10DispatchTests` (same file, `:1003`).

**Interfaces:**
- Consumes: Task 1's `Sender.Connection`, the internal `CreateAsync(connect, ...)` and `Connection`.
- Produces: `internal async ValueTask ReplaceConnectionAsync(IConnection failed, CancellationToken ct)`. It does nothing when `failed` is no longer current or the last replacement was less than `RetryOpenAfter` ago.

- [ ] **Step 1: Write the failing tests.**
  - `ASessionTheBrokerEnded_IsReplaced_AndPublishingWorksAgain`. It replaces `AnOversizedMessage_WithNoLocalLimit_EndsTheSession_AndEveryLaterPublishOnTheConnectionIsAnOutage`. With `MaxMessageBytes = null`, publish the oversized message: `Interrupted`. Then publish `[1]` in a loop, every 100 ms, for up to `RetryOpenAfter` + 10 s: the first publishes are `Outage`, then one is `Published`, and `[1]` arrives in the queue. `publisher.Connection` is not the connection from before.
  - `SendsInFlightWhenTheConnectionIsReplaced_AreNeverCharged`. Use a fake `send` that holds 8 sends on a `TaskCompletionSource`. Call `ReplaceConnectionAsync(publisher.Connection, default)` directly, then fault the held sends with the client's closed-link exception. Assert that each result's status is `Outage` or `Interrupted`, never `Failed` or `Rejected`.
  - `AReplacementThatCannotConnect_IsAnOutage_AndIsTriedAgainAfterRetryOpenAfter`. A fake `connect` succeeds once and then throws. Assert:
    - publishes return `Outage` and do not throw;
    - `connect` is called at most `ceil(elapsed / RetryOpenAfter) + 1` times over 3 s of publishing every 50 ms.
  - `Dispatch_WithOneOversizedRowAndNoLocalLimit_DeadLettersIt_AndCompletesTheRest`, in `RabbitMqAmqp10DispatchTests` and modelled on `Dispatch_WithOneOversizedRow_DeadLettersItAtOnce_AndCompletesTheRest` (`:1060`), with `MaxMessageBytes = null`. The oversized row ends `failed_permanently`, every other row is processed, and no retry is spent on any other row.
- [ ] **Step 2: Run them.** Expected: the first and fourth fail with endless `Outage`; the second fails with `Failed` results.
- [ ] **Step 3: Implement.**
  - In `OpenAsync`'s catch, when `connection.State == State.Open && !targetGone`, call `ReplaceConnectionAsync(connection, ct)` after recording the `FailedOpen`.
  - `ReplaceConnectionAsync` serializes on a publisher-wide `SemaphoreSlim`. It closes the old connection quietly first, and then calls `connect`; a throw from `connect` leaves no current connection. While there is none, `OpenAsync` tries to connect, gated by the same `RetryOpenAfter`, and fails as `Outage`.
  - Clear every `Link.Current` that belongs to the old connection.
  - Every `_connection.State == State.Open` in the classification paths (`:261`, `:287`, `:378`, `IsOpen`) reads the sender's own connection. In `:261` and `:378`, it reads the connection the open used.
- [ ] **Step 4: Run all AMQP 1.0 tests, including the dispatch class.** Expected: all pass.

### Task 3: The publisher alone recovers its links

**Files:**
- Modify: `RabbitMqAmqp10OutboxPublisher.cs`: remove `Sender.NotOpenSince`, `_senderRecoveryGraceMilliseconds` and the grace in `IsOpen` (`:316-341`); subscribe and unsubscribe `ChangeState` where the connection is set and replaced, and at dispose.
- Modify: `RabbitMqAmqp10OutboxPublisherOptions.cs:64` (remove the internal `SenderRecoveryGrace`).
- Test: `RabbitMqAmqp10OutboxPublisherTests.cs:533` and `:967`.

**Interfaces:**
- Consumes: Task 2's current-connection field and `Sender.Connection`.
- Produces: `private void OnConnectionStateChanged(object sender, State previous, State current, Error? failureCause)`. Check the delegate's exact parameters against `ILifeCycle.ChangeState` and `LifeCycleCallBack` in the client's 1.4.1 source before writing it.

- [ ] **Step 1: Write the failing tests.**
  - Replace `ASenderTheClientGaveUpRecovering_IsReplaced_AndPublishingWorksAgain` (`:967`) with `AfterAConnectionRecovery_TheClientReattachesNoSender_AndTheNextSendOpensOne`. After `rabbitmqctl close_all_connections test` and the connection's return to `Open`:
    - `publisher.Connection.Publishers` is empty before the next send;
    - the next send is `Published`;
    - `LinkCount == 1`.
  - In `Publish_WhileTheConnectionIsDown_IsAnOutage_AndWorksAgainAfterRecovery` (`:533`), add `Assert.True(publisher.Connection.Publishers.Count() <= 1)` after recovery. That is Review Focus 4.
- [ ] **Step 2: Run them.** Expected: the client's reattached sender is still in `Publishers`.
- [ ] **Step 3: Implement the handler.**
  - When `current != State.Open` and `sender` is the current connection, exchange each `Link.Current` to null and close its sender with `_ = CloseQuietlyAsync(...)`. Do not await on the client's callback thread.
  - `IsOpen` becomes: the sender's connection is `Open`, and either the sender is `Open` or it is no longer its link's current sender.
  - Remove the "ponytail: the grace is 30 seconds" remark.
- [ ] **Step 4: Run all AMQP 1.0 tests.** Expected: all pass.

### Task 4: Docs, release notes, and the full suite

**Files:**
- Modify: `README.md` "Publishing over AMQP 1.0" (`:521` onwards):
  - `CreateAsync(ConnectionSettings, ...)`;
  - one connection per publisher, which the host cannot share;
  - a dead session costs one replacement;
  - remove the "Known limit" text.
- Modify: `docs/performance/options.md`, where the AMQP 1.0 publisher and `MaxMessageBytes` are described: `MaxMessageBytes` now saves a session replacement per oversized row, not an endless outage.
- Modify: `docs/performance/release-notes.md`, at the top:
  - "Breaking (AMQP 1.0)": the `CreateAsync` signature, connection ownership, the removed `IConnection` overload;
  - "Fixed": the unbounded session outage and the publisher-entry leak;
  - the four new tests;
  - "Not measured".
- Modify: `docs/design/2026-11-15-amqp10-connection-ownership.md`: Status "Accepted (Option B, 2026-11-25)"; tick action items 1 to 5.
- Modify: `docs/2026-11-23-dropped-items.md`: item 5 done.

- [ ] **Step 1: Write the docs above.**
- [ ] **Step 2: Build the solution and the six harnesses** (CLAUDE.md "Commands"). Expected: no errors.
- [ ] **Step 3: Run the full suite in both layouts**, in the background: default, then `OUTBOX_TEST_LAYOUT=Split`. Expected: all pass except the known `InboxProcessingTests.NpgsqlRepository_WarmDelivery_StaysUnderItsAllocationBound`.
- [ ] **Step 4: Commit on the owner's go-ahead**, as one commit with explicit paths.

## Not covered

- A RabbitMQ cluster, TLS and OAuth2 settings: the settings are passed through untouched, and nothing here tests them.
- Measurement: one more AMQP connection per publisher; the attach cost of the first send per link after a recovery. Not measured.
