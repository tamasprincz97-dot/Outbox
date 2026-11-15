# RabbitMQ.Client 7.3: upgrade, zero-copy publish body, trace propagation

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Status:** implemented on 2026-11-15 on a branch from `samples/minimal-app`; both gates are still open. See "Implementation record" at the end for where the code differs from this plan. **Decider:** the owner.

**Goal:** Move the direct publisher to `RabbitMQ.Client` 7.3.0-beta.0 and use what that release gives this library: a publish that does not copy the stored payload (opt-in), and a way to keep the stored `traceparent` when the client's own tracing is on.

**Architecture:** The client's new `bodyOwner` publish keeps reading the caller's memory until the frame is on the wire, which can be after our publish deadline. So the payload slab gets its own lifetime: the batch hands out a *content lease*, the publisher takes one hold per message it sends without a copy, and the client releases the hold when it has written the body. A batch that ends with holds outstanding gives its slab to those holds and takes a fresh one, so the transaction, the row locks and the connection are still released on time.

**Tech Stack:** .NET 10, `RabbitMQ.Client` 7.3.0-beta.0 (AMQP 0.9.1), `DotNext` 5.26.2 (`PoolingArrayBufferWriter<byte>.DetachBuffer`), xUnit 2 with Testcontainers (`rabbitmq:4.4-alpine`).

**Spec:** none. The Design section of this file is the spec. Sources: the 7.3.0-beta.0 release notes (`https://github.com/rabbitmq/rabbitmq-dotnet-client/releases/tag/v7.3.0-beta.0`), the earlier decision in `docs/superpowers/plans/2026-11-08-merged-backlog.md:100`, and E8 in `docs/performance/experiments-2026-11-08.md:167`.

## Global Constraints

- Follow `CLAUDE.md` and `.claude/rules/library.md`, `tests.md`, `benchmarks.md`. They win over this plan where they differ.
- **No commit steps in this plan.** The owner asks for commits, one commit unless they ask for a split, no AI attribution lines.
- **This plan pins a beta.** `RabbitMQ.Client` 7.3.0-beta.0 is a prerelease. The branch is not merged before 7.3.0 is GA unless the owner decides otherwise. Re-run Task 2 against the GA package before merging.
- **Two gates belong to the owner** (marked `GATE`). Stop there and report; do not go on without the owner's go-ahead.
- The dispatch path allocates nothing per message when warm. `OutboxDispatcherAllocationTests` and `OutboxDispatcherWindowTests` must pass unchanged, in Release.
- `ZeroCopyBody` is off by default. With it off, the publisher behaves exactly as today.
- Write `await` without `ConfigureAwait(false)`. Comments say why, in a line. A deliberate limit gets a `ponytail:` comment.
- Docker: only containers whose name starts with `outbox-`. Run `docker-up` before `dotnet test`.
- Benchmark and experiment runs longer than about a minute are the owner's. A smoke run under a minute against a disposable broker is fine.
- Every new public member and behaviour change goes into `docs/performance/release-notes.md` under `# 1.2.0-preview.2`, and is described as **not measured** until the owner has measured it.

## What was checked on 2026-11-14

These are facts the plan builds on. Each was read from the package or the release notes, not assumed.

| Fact | How it was checked |
|---|---|
| `RabbitMQ.Client` 7.3.0-beta.0 was published on 2026-11-04; 7.2.2 is the newest stable | nuget.org version list |
| `IChannel` has these new members: `BasicPublishAsync<TProperties>(CachedString exchange, CachedString routingKey, bool mandatory, TProperties basicProperties, ReadOnlyMemory<byte> body, IDisposable bodyOwner, CancellationToken ct)`, and the same for `string` names and for `ReadOnlySequence<byte>` bodies | reflection over the 7.3.0-beta.0 assembly |
| The client disposes `bodyOwner` once, after the message reaches the wire or when publication fails; a null owner copies the body into a pooled buffer | release notes, "Publishing a caller-owned or sequence body" |
| Issue #2101 (a null `CachedString` leaks the owner) is open, milestone 7.4.0 | the issue page. Our publisher never passes a null exchange or routing key (`_exchange`, `_routingKey` and the cached keys are never null) |
| `ConnectionFactory.TracingOptions` is a settable `ConnectionTracingOptions` with a nullable `Propagator` (`DistributedContextPropagator`) | reflection |
| Nothing in the repository implements `IChannel` or `IConnection` as a class; the test doubles are `DispatchProxy` types that match `BasicPublishAsync` by name | grep, `Princz.Outbox.Test/TestCases/RabbitMqOutboxPublisherTests.cs:443-563` |
| The payload of a batch is one slab in `OutboxMessageBatch` (`Princz.Outbox/Outbox/Storage/OutboxMessageBatch.cs`), reused for the next batch when the store's pool resets it | the source |

Not checked, and therefore a step in this plan: whether 7.3 serializes the header frame (the `BasicProperties`) before `BasicPublishAsync` returns (Task 2, step 1); what the client does to an existing `traceparent` header when its own tracing is on (Task 3).

## Design

### Why the payload needs its own lifetime

Today the client copies the body inside `BasicPublishAsync`, so nothing reads the batch's slab after that call returns. That is why the publisher can stop waiting at the deadline and the dispatcher can dispose the batch.

With `bodyOwner` the client holds our memory in its write queue until the socket takes it. If the broker stops reading, that can last until the heartbeat ends the connection (minutes). Waiting for it would keep a database connection and row locks across a broker stall, which the phase time limit exists to prevent. Disposing the batch without waiting would let the next batch overwrite bytes the client still sends.

So the hold is on the slab alone:

```mermaid
flowchart LR
    subgraph Store["Persistence.Npgsql"]
        RB["NpgsqlOutboxReadBatch<br/>transaction, row locks, connection"]
    end
    subgraph Core["Princz.Outbox"]
        MB["OutboxMessageBatch<br/>descriptors + payload slab"]
        PH["OutboxPayloadHold<br/>(IOutboxContentLease)<br/>holds = 1 + in-flight zero-copy bodies"]
        D["OutboxDispatcher"]
    end
    subgraph Transport["Transport.RabbitMq"]
        P["RabbitMqOutboxPublisher<br/>ZeroCopyBody option"]
        CC["RabbitMqConfirmedChannel"]
    end
    subgraph Client["RabbitMQ.Client 7.3"]
        WQ["write queue"] --> SO["socket"]
    end
    RB -- owns --> MB
    MB -- "message.ContentLease" --> PH
    D -- "OutboxStoredMessage" --> P
    P -- "Retain() once per message" --> PH
    P --> CC
    CC -- "BasicPublishAsync(body, bodyOwner)" --> WQ
    SO -. "Dispose() when written or failed" .-> PH
    RB -. "DisposeAsync: ends the transaction now" .-> MB
    MB -. "holds outstanding: slab moves to the hold" .-> PH
```

### The late-release case, step by step

```mermaid
sequenceDiagram
    participant D as Dispatcher
    participant B as OutboxMessageBatch
    participant H as OutboxPayloadHold
    participant P as Publisher
    participant C as RabbitMQ.Client
    D->>P: PublishBatchAsync(messages, deadline token)
    P->>H: Retain() (holds 1 -> 2)
    P->>C: BasicPublishAsync(body, owner = H)
    Note over C: broker stops reading,<br/>frame waits in the write queue
    D-->>P: deadline fires
    P-->>D: returns, result Unavailable
    D->>B: batch disposed (transaction ends, locks released)
    B->>H: holds != 1, so EndWith(DetachBuffer())<br/>(holds 2 -> 1), batch takes a new hold and slab
    Note over B: next batch writes into a fresh slab
    C->>H: Dispose() when the frame is written or the connection dies (holds 1 -> 0)
    H->>H: returns the detached slab to the pool
```

### Decisions

1. **The lease travels on the message.** `OutboxStoredMessage` gets a ninth member, `IOutboxContentLease? ContentLease = null`. A publisher sees messages, not batches, so this is the only place both publish paths can reach. A store that does not set it (a custom store, the test fakes) gets the copy, as today.
2. **`Retain()` returns the owner to dispose.** The built-in batch returns one shared object, so a hold allocates nothing. The publisher passes that object as `bodyOwner` and never disposes it itself: after the call the client owns it.
3. **The batch's own share is one hold.** The count starts at 1. A batch that ends with the count at 1 reuses its slab and its hold. Otherwise it detaches the slab into the hold, drops its share, and creates a new hold. That is the only allocation, and only in the late-release case.
4. **The publisher's waiting does not change.** It still returns at the deadline. `IOutboxBatchPublisher`'s remark "must not return or throw while a send can still read a message's content" gets the exception "unless it holds the content through `ContentLease`".
5. **Opt-in.** `RabbitMqOutboxPublisherOptions.ZeroCopyBody`, default `false`. The row with the option off is the control (`.claude/rules/benchmarks.md`).

### The rest of 7.3: taken, documented or left

| 7.3 change | Decision | Where |
|---|---|---|
| `bodyOwner` publish | Taken, opt-in | Tasks 2, 4-7 |
| `ConnectionFactory.TracingOptions.Propagator` per connection | Taken as a documented host setting with a pinning test: a no-output propagator stops the client from replacing the stored `traceparent` | Task 3 |
| TLS host name verification, no cleartext fallback, `HandshakeContinuationTimeout`, `CreateConnectionAsync` waits for `connection.open-ok`, renamed OpenTelemetry attributes | Documented: a host that owns the connection inherits them | Task 1 (release notes) |
| New activity source `RabbitMQ.Client.Connection` (`connection attempt` spans) | Documented in the README as the way to see broker outages in traces | Task 3 |
| `ReadOnlySequence<byte>` body | Left: the payload is one contiguous slab | none |
| `ReadOnlyMemory<byte>` header values | Left: our only header is `traceparent`, already a string; the slice is boxed and encodes more slowly | none |
| Recovered and broker-closed channels are disposed by the client | Left, reported: `ReplaceClosedChannelAsync` aborts a closed channel and does not dispose it, because other senders may still hold it. Disposing would turn their `AlreadyClosedException` into `ObjectDisposedException`, which `TryClassify` does not know and would charge to the message | none |
| Short strings over 255 bytes throw `ArgumentOutOfRangeException` | Left, reported: a `RoutingKeyForType` result that long now fails each publish with a clearer exception; it is still charged to the message | none |

## File Structure

| File | Change | Responsibility |
|---|---|---|
| `Directory.Packages.props` | modify line 40 | `RabbitMQ.Client` 7.3.0-beta.0 |
| `Princz.Outbox.Abstractions/Outbox/Storage/IOutboxContentLease.cs` | create | the lease contract |
| `Princz.Outbox.Abstractions/Outbox/Storage/IOutboxStore.cs` | modify | `OutboxStoredMessage.ContentLease` |
| `Princz.Outbox.Abstractions/Outbox/BackgroundService/IOutboxPublisher.cs` | modify | the remark on content lifetime |
| `Princz.Outbox/Outbox/Storage/OutboxPayloadHold.cs` | create | counts holds, owns a detached slab |
| `Princz.Outbox/Outbox/Storage/OutboxMessageBatch.cs` | modify | hands out the hold, detaches the slab at batch end |
| `Princz.Outbox.Transport.RabbitMq/Outbox/BackgroundService/RabbitMqConfirmedChannel.cs` | modify | one `PublishAsync` helper that picks the overload |
| `Princz.Outbox.Transport.RabbitMq/Outbox/BackgroundService/RabbitMqOutboxPublisher.cs` | modify | `ZeroCopyBody` option, both send paths |
| `Princz.Outbox.Test/TestCases/RabbitMqClientBodyOwnerTests.cs` | create | pins the client behaviour we rely on |
| `Princz.Outbox.Test/TestCases/RabbitMqClientTracingTests.cs` | create | pins trace propagation, in a non-parallel collection |
| `Princz.Outbox.Test/TestCases/OutboxMessageBatchTests.cs` | modify | hold and detach tests |
| `Princz.Outbox.Test/TestCases/RabbitMqZeroCopyTests.cs` | create | publisher tests with the option on |
| `Princz.Outbox.Test/TestUtils/PausableTcpProxy.cs` | create | makes a broker stall certain |
| `benchmarks/Experiments/e14-body-owner/` | create | client-level probe: copy against owner |
| `benchmarks/Outbox.Comparisons/PublisherComparison.cs`, `README.md` | modify | two `-zerocopy` rows |
| `docs/performance/release-notes.md`, `docs/performance/options.md`, `README.md` | modify | what changed, how to turn it on, what is not measured |

## Review Focus

Conditions the design implies and that are easy to miss. Each has a test in the task named.

1. **A hold released twice frees the slab while the client still reads it.** Nothing in our code can detect that, so the client's "once" is pinned for success, failure, cancellation and an empty body (Task 2).
2. **A batch that ends while holds are outstanding, then is reused.** The held bytes must stay what they were while the next batch is written (Task 5, and end to end in Task 6 with a stalled broker).
3. **A message without a lease while `ZeroCopyBody` is on** (a custom store, `OutboxMessageBatch.CopyFrom` is fine, a hand-built message is not leased). It must publish through the copy (Task 6).
4. **A publish that fails after the hold was taken**: unroutable return, closed channel, canceled before it was sent. The hold must still be released exactly once, by the client (Tasks 2 and 6).
5. **A payload larger than one frame** (over 128 KiB) and **a slice in the middle of a slab**. Both must arrive byte for byte (Tasks 2 and 6).

---

### Task 1: Move to RabbitMQ.Client 7.3.0-beta.0

**Files:**
- Modify: `Directory.Packages.props:40`
- Modify (only if needed): `Princz.Outbox.Test/TestCases/RabbitMqOutboxPublisherTests.cs:481-563` (the `DispatchProxy` channel doubles)
- Modify: `docs/performance/release-notes.md`

**Interfaces:**
- Consumes: nothing.
- Produces: the 7.3 API for every later task.

- [ ] **Step 1: Change the version**

```xml
<PackageVersion Include="RabbitMQ.Client" Version="7.3.0-beta.0" />
```

- [ ] **Step 2: Build the solution and the harnesses**

Run:
```bash
dotnet build Princz.Outbox.sln -c Release -nologo -v q
dotnet build benchmarks/Outbox.Comparisons -c Release -nologo -v q
dotnet build benchmarks/Outbox.Tuning -c Release -nologo -v q
dotnet build benchmarks/Outbox.Gates -c Release -nologo -v q
dotnet build benchmarks/Experiments/e12-split-layout -c Release -nologo -v q
```
Expected: no error. New `[Obsolete]` warnings from the client are fine. `MassTransit.RabbitMQ` 8.5.7 and `WolverineFx.RabbitMQ` 6.59.1 now run on 7.3.0-beta.0 too; an error or a `MissingMethodException` from either is a blocker: stop and report it.

- [ ] **Step 3: Check the channel test doubles**

`CountingChannel` and `GatedChannel` intercept by `method.Name == nameof(IChannel.BasicPublishAsync)`. Both old overloads still exist and the publisher still calls the old one, so no change is expected here. Read `GatedChannel.Invoke` (line 551 on): if it reads the body by argument index, note the index, because Task 6 adds a call with one more argument.

- [ ] **Step 4: Run the broker tests, then the whole suite**

Run:
```bash
docker-up
dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release --filter "FullyQualifiedName~RabbitMq|FullyQualifiedName~SharedChannelDispatchTests|FullyQualifiedName~BrokerOutageTests|FullyQualifiedName~Inbox"
dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release
```
Expected: all pass. A failure in `BrokerOutageTests` or `InboxIdempotencyTests` in the full run is run alone once before it is treated as real (`.claude/rules/tests.md`, "Known noise"). A test that pins recovery behaviour and now fails is reported with the 7.3 release-note section that explains it; it is changed only if that section says the behaviour changed on purpose.

- [ ] **Step 5: Release notes**

Add under `# 1.2.0-preview.2`:

```markdown
- Dependency: `Princz.Outbox.Transport.RabbitMq` references `RabbitMQ.Client` 7.3.0-beta.0 (was 7.2.2), a prerelease. A host that owns the connection inherits the client's changes: an `amqps://` URI now verifies the certificate's host name; a factory with TLS on no longer connects in cleartext to an endpoint without TLS; `CreateConnectionAsync` waits for `connection.open-ok` and each handshake step has a time limit (`HandshakeContinuationTimeout`, 10 s); the OpenTelemetry attribute `messaging.rabbitmq.delivery_tag` is now `messaging.rabbitmq.message.delivery_tag`, and message sizes are no longer on spans by default. See the client's 7.3.0 release notes before upgrading a host.
```

---

### Task 2: Pin what the client does with a body owner

These tests are about the dependency, not about our code. They are the guard for Review Focus 1, 4 and 5, and they are re-run against the GA package before a merge.

**Files:**
- Create: `Princz.Outbox.Test/TestCases/RabbitMqClientBodyOwnerTests.cs`

**Interfaces:**
- Consumes: `RabbitMqPublisherFixture.ConnectionString` (`RabbitMqOutboxPublisherTests.cs:24`).
- Produces: `CountingOwner` (internal, in this file), reused by Task 6.

- [ ] **Step 1: Read the client's publish path**

Open `projects/RabbitMQ.Client/Impl/Channel.BasicPublish.cs` at tag `v7.3.0-beta.0` on GitHub. Confirm two things and write the file and line into the test class's XML comment:
1. The header frame (the `BasicProperties`) is serialized before `BasicPublishAsync` returns; only the body is read later.
2. Every path that throws after the owner was accepted disposes it (the `finally` in `BasicPublishCoreAsync`).

If 1 is false, stop and report: `RabbitMqConfirmedChannel.ConfirmWaiter` reuses its `BasicProperties`, and Task 6 would then need the waiter to stay owned until the client releases the body.

- [ ] **Step 2: Write the tests**

```csharp
public sealed class RabbitMqClientBodyOwnerTests(RabbitMqPublisherFixture fixture) : IClassFixture<RabbitMqPublisherFixture>
{
    internal sealed class CountingOwner : IDisposable
    {
        private int _disposed;
        public int Disposed => Volatile.Read(ref _disposed);
        public void Dispose() => Interlocked.Increment(ref _disposed);
    }

    // Each test: its own queue (durable, exclusive: false, deleted in a finally), a channel created with
    // new CreateChannelOptions(publisherConfirmationsEnabled: true, publisherConfirmationTrackingEnabled: true),
    // the default exchange and the queue name as routing key, mandatory: true.

    [Fact] public async Task BodyOwner_AfterAConfirmedPublish_IsDisposedOnce();
    //   await the publish (tracking on, so it completes at the confirm); Assert.Equal(1, owner.Disposed)

    [Fact] public async Task BodyOwner_WithAnEmptyBody_IsDisposedOnce();
    //   body = ReadOnlyMemory<byte>.Empty

    [Fact] public async Task BodyOwner_WhenTheTokenIsAlreadyCanceled_IsDisposedOnce_AndNothingArrives();
    //   await Assert.ThrowsAnyAsync<OperationCanceledException>(...); Assert.Equal(1, owner.Disposed); BasicGetAsync returns null

    [Fact] public async Task BodyOwner_OnAClosedChannel_IsDisposedOnce();
    //   await channel.CloseAsync(); the publish throws AlreadyClosedException; Assert.Equal(1, owner.Disposed)

    [Fact] public async Task BodyOwner_ASliceOfSeveralFrames_ArrivesByteForByte();
    //   slab = 3 MiB of RandomNumberGenerator bytes; body = slab.AsMemory(1_000_003, 1_048_576)
    //   BasicGetAsync body.Span.SequenceEqual(slab.AsSpan(1_000_003, 1_048_576)); Assert.Equal(1, owner.Disposed)
}
```

Where a count is read right after an awaited publish, poll for up to 5 seconds before asserting: the client disposes on its write loop, which can run just after the confirm arrives.

- [ ] **Step 3: Run them**

Run: `dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release --filter "FullyQualifiedName~RabbitMqClientBodyOwnerTests"`
Expected: 5 passed. A count of 0 or 2 in any of them is a client defect that makes zero-copy unsafe: stop, report the test and the count, and do not go on to Task 4.

---

### Task 3: Keep the stored traceparent when the client traces

**Files:**
- Create: `Princz.Outbox.Test/TestCases/RabbitMqClientTracingTests.cs`
- Modify: `README.md` (section "Guarantees, ordering, tracing and correlation", line 70 on)

**Interfaces:**
- Consumes: `RabbitMqOutboxPublisher.CreateAsync`, `OutboxStoredMessage.TraceParent`.
- Produces: nothing for later tasks.

The publisher forwards the producer's stored `traceparent`. When a host listens to the client's activity sources, the client starts its own publish span and injects that span's context into the same header. In 7.2 that is process-wide; 7.3 lets a host switch the injection off for one connection.

- [ ] **Step 1: Write the tests in a collection that runs alone**

An `ActivityListener` is process-wide, and other test classes assert that untraced rows carry no header, so this class must not run beside them.

```csharp
[CollectionDefinition("RabbitMqClientTracing", DisableParallelization = true)]
public sealed class RabbitMqClientTracingCollection : ICollectionFixture<RabbitMqPublisherFixture>;

[Collection("RabbitMqClientTracing")]
public sealed class RabbitMqClientTracingTests(RabbitMqPublisherFixture fixture)
{
    private const string Stored = "00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01";

    private static ActivityListener ListenToTheClient() => new()
    {
        ShouldListenTo = static source => source.Name.StartsWith("RabbitMQ.Client", StringComparison.Ordinal),
        Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
    };

    [Fact]
    public async Task StoredTraceparent_WithClientTracingOnAndANoOutputPropagator_IsWhatArrives()
    {
        using var listener = ListenToTheClient();
        ActivitySource.AddActivityListener(listener);
        var factory = new ConnectionFactory
        {
            Uri = new Uri(fixture.ConnectionString),
            TracingOptions = new ConnectionTracingOptions { Propagator = DistributedContextPropagator.CreateNoOutputPropagator() },
        };
        // connection, queue, publisher (RoutingKey = queue); then, under `using var ambient = new Activity("dispatch").Start();`
        // publish new OutboxStoredMessage(id, 1, body, 0, OutboxContentFormat.Json, OutboxContentEncoding.None, TraceParent: Stored)
        // var got = await reader.BasicGetAsync(queue, autoAck: true);
        Assert.Equal(Stored, Encoding.UTF8.GetString((byte[])got!.BasicProperties.Headers!["traceparent"]!));
    }

    [Fact]
    public async Task StoredTraceparent_WithClientTracingAtItsDefaults_IsReplacedByTheClientsSpan()
    {
        // Same, without TracingOptions.
        Assert.NotEqual(Stored, Encoding.UTF8.GetString((byte[])got!.BasicProperties.Headers!["traceparent"]!));
    }
}
```

The second test is a characterization: it records what the client does today. If it fails because the stored value arrives, the client already keeps an existing header: rename the test to `..._IsKept`, assert `Equal`, and leave the README warning out in step 3.

- [ ] **Step 2: Run them**

Run: `dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release --filter "FullyQualifiedName~RabbitMqClientTracingTests"`
Expected: 2 passed.

- [ ] **Step 3: README**

Add to the tracing bullet list:

```markdown
- **Client tracing.** If the host listens to the `RabbitMQ.Client.*` activity sources, the client injects its own publish span into the `traceparent` header and the producer's stored value is lost. Set a no-output propagator on the outbox's connection to keep it:
  `factory.TracingOptions = new ConnectionTracingOptions { Propagator = DistributedContextPropagator.CreateNoOutputPropagator() };`
  The client's spans are still recorded. The source `RabbitMQ.Client.Connection` (new in 7.3) emits one `connection attempt` span per reconnect, which shows a broker outage in a trace.
```

---

### Task 4: E14, a probe of the copy at client level

The library change in Tasks 5 to 7 is only worth making if removing the copy shows at all. E8 found that dispatch allocates about 0.02x the payload, so the possible gain is processor time per message, not allocation. This harness measures exactly that, with no library code in the way.

**Files:**
- Create: `benchmarks/Experiments/e14-body-owner/e14-body-owner.csproj`
- Create: `benchmarks/Experiments/e14-body-owner/Program.cs`

**Interfaces:**
- Consumes: `RabbitMQ.Client` 7.3.0-beta.0 only. No project reference to the library.
- Produces: `results/e14-<utc timestamp>/samples.csv` and `environment.json` (the folder is git-ignored like the other experiments' results).

- [ ] **Step 1: The project**

Copy the shape of `benchmarks/Experiments/e8-large-payload-alloc/e8-large-payload-alloc.csproj`: `RootNamespace` `E14BodyOwner`, the `GlobalPackageReference Remove` line, one `<PackageReference Include="RabbitMQ.Client" />`, no project references.

- [ ] **Step 2: The harness**

Arguments, with defaults: `--amqp amqp://compare:compare@localhost:55672/` (the broker of `benchmarks/compose.yml`), `--sizes 512,8192,65536,1048576`, `--messages 4000`, `--in-flight 16`, `--rounds 5`.

For each size and each round, run arm A then arm B, and swap the order on odd rounds so neither arm always runs first:

```csharp
// Arm A, the control: the client copies the body.
await channel.BasicPublishAsync(Exchange, queue, mandatory: true, properties, body, ct);
// Arm B: the client reads our memory and disposes the owner. NoopOwner.Instance.Dispose() does nothing.
await channel.BasicPublishAsync(Exchange, queue, mandatory: true, properties, body, NoopOwner.Instance, ct);
```

Both arms use one channel created with `new CreateChannelOptions(publisherConfirmationsEnabled: true, publisherConfirmationTrackingEnabled: true)`, `CachedString` exchange (empty) and routing key (the queue `e14-body-owner`, durable, purged before each arm), persistent properties, one shared body array per size, and `--in-flight` publishes awaited together. One warm-up arm of 200 messages per size is discarded.

Per arm, record: messages per second, `Process.GetCurrentProcess().TotalProcessorTime` delta in microseconds per message, `GC.GetTotalAllocatedBytes(true)` delta per message, and gen0 and gen2 collection counts. Write one CSV row per (size, round, arm) and print a table with the median and the range per (size, arm). `environment.json` records the host name, processor count, runtime, the client's assembly informational version, GC mode, and the arguments.

- [ ] **Step 3: Build and smoke-run it**

```bash
dotnet build benchmarks/Experiments/e14-body-owner -c Release -nologo -v q
docker run -d --name outbox-e14-rabbit -e RABBITMQ_DEFAULT_USER=compare -e RABBITMQ_DEFAULT_PASS=compare -p 127.0.0.1:55672:5672 rabbitmq:4.4-alpine
dotnet run -c Release --project benchmarks/Experiments/e14-body-owner -- --sizes 512,65536 --messages 300 --rounds 1
docker rm -f outbox-e14-rabbit
```
Expected: a table with four lines (two sizes, two arms) in under a minute, and the two result files. The numbers from this VM prove that the probe works and decide nothing. If port 55672 is taken, the compose broker is already up: use it and skip the two `docker` lines.

- [ ] **Step 4: Release notes**

```markdown
- New probe, not measured: `benchmarks/Experiments/e14-body-owner` publishes the same bodies with and without `bodyOwner` (RabbitMQ.Client 7.3) and reports processor time, allocation and throughput per payload size. It decides whether `RabbitMqOutboxPublisherOptions.ZeroCopyBody` is worth having.
```

**GATE 1 (owner).** The owner runs E14 on a quiet host: `dotnet run -c Release --project benchmarks/Experiments/e14-body-owner -- --rounds 10`. Tasks 5 to 7 go ahead only when arm B is ahead of arm A in processor time per message at a payload size the owner cares about, with ranges that do not overlap. Otherwise stop here, keep Tasks 1 to 4, and record the idea as rejected with its numbers in `docs/performance/remaining-ideas.md`.

---

### Task 5: The content lease and the payload hold

**Files:**
- Create: `Princz.Outbox.Abstractions/Outbox/Storage/IOutboxContentLease.cs`
- Modify: `Princz.Outbox.Abstractions/Outbox/Storage/IOutboxStore.cs:72-79` (`OutboxStoredMessage`)
- Modify: `Princz.Outbox.Abstractions/Outbox/BackgroundService/IOutboxPublisher.cs:50-56` (the remark)
- Create: `Princz.Outbox/Outbox/Storage/OutboxPayloadHold.cs`
- Modify: `Princz.Outbox/Outbox/Storage/OutboxMessageBatch.cs`
- Test: `Princz.Outbox.Test/TestCases/OutboxMessageBatchTests.cs`

**Interfaces:**
- Consumes: `DotNext.Buffers.PoolingArrayBufferWriter<byte>.DetachBuffer()`, which returns a `MemoryOwner<byte>` holding the written bytes and leaves the writer empty. Check the exact signature with roscli before use.
- Produces:
  - `public interface IOutboxContentLease { IDisposable Retain(); }` in namespace `Princz.Outbox`.
  - `OutboxStoredMessage(Guid Id, int TypeId, ReadOnlyMemory<byte> Content, int RetryCount, OutboxContentFormat Format, OutboxContentEncoding Encoding, string? TraceParent = null, Guid? CorrelationId = null, IOutboxContentLease? ContentLease = null)`.
  - `internal sealed class OutboxPayloadHold : IOutboxContentLease, IDisposable` with `internal bool IsIdle`, `internal bool IsReleased`, `internal void EndWith(MemoryOwner<byte> slab)`.

- [ ] **Step 1: Write the failing tests**

Add to `OutboxMessageBatchTests`. `Fill` is a local helper that reserves `length` bytes, fills them with `value` and calls `Add` with a new id.

```csharp
[Fact]
public void Message_FromABatch_CarriesTheBatchsContentLease()
{
    using var batch = new OutboxMessageBatch(capacity: 2, reusable: true);
    batch.Lease(2);
    Fill(batch, length: 16, value: 1);
    Fill(batch, length: 16, value: 2);

    Assert.NotNull(batch[0].ContentLease);
    Assert.Same(batch[0].ContentLease, batch[1].ContentLease);
}

[Fact]
public void ReusedBatch_EndedWithAHoldOutstanding_KeepsTheHeldBytesWhileTheNextBatchIsWritten()
{
    using var batch = new OutboxMessageBatch(capacity: 1, reusable: true);
    batch.Lease(1);
    Fill(batch, length: 4096, value: (byte)'A');
    var held = batch[0];
    var owner = held.ContentLease!.Retain();

    Assert.True(((IPooledResettable)batch).TryReset());
    batch.Lease(1);
    Fill(batch, length: 4096, value: (byte)'B');

    Assert.Equal(-1, held.Content.Span.IndexOfAnyExcept((byte)'A'));
    Assert.Equal(-1, batch[0].Content.Span.IndexOfAnyExcept((byte)'B'));
    Assert.NotSame(held.ContentLease, batch[0].ContentLease);
    Assert.False(((OutboxPayloadHold)held.ContentLease!).IsReleased);
    owner.Dispose();
    Assert.True(((OutboxPayloadHold)held.ContentLease!).IsReleased);
}

[Fact]
public void ReusedBatch_EndedWithNoHold_ReusesItsSlabAndItsLease()
{
    using var batch = new OutboxMessageBatch(capacity: 1, reusable: true);
    batch.Lease(1);
    Fill(batch, length: 4096, value: 1);
    var first = batch[0];
    Assert.True(MemoryMarshal.TryGetArray(first.Content, out var firstArray));
    first.ContentLease!.Retain().Dispose();

    Assert.True(((IPooledResettable)batch).TryReset());
    batch.Lease(1);
    Fill(batch, length: 4096, value: 2);

    Assert.True(MemoryMarshal.TryGetArray(batch[0].Content, out var secondArray));
    Assert.Same(firstArray.Array, secondArray.Array);
    Assert.Same(first.ContentLease, batch[0].ContentLease);
}

[Fact]
public void SingleUseBatch_DisposedWithAHoldOutstanding_KeepsTheHeldBytes()
{
    var content = new byte[4096];
    content.AsSpan().Fill((byte)'A');
    var batch = OutboxMessageBatch.CopyFrom([new OutboxStoredMessage(Guid.CreateVersion7(), 1, content, 0, OutboxContentFormat.Raw, OutboxContentEncoding.None)]);
    var held = batch[0];
    var owner = held.ContentLease!.Retain();

    batch.Dispose();
    // Rent what the pool would hand out next and scribble on it: the held bytes must not be among them.
    var other = ArrayPool<byte>.Shared.Rent(4096);
    other.AsSpan().Fill((byte)'B');

    Assert.Equal(-1, held.Content.Span.IndexOfAnyExcept((byte)'A'));
    owner.Dispose();
    ArrayPool<byte>.Shared.Return(other);
}

[Fact]
public async Task Hold_RetainedAndReleasedFromManyThreadsWhileTheBatchEnds_IsReleasedExactlyWhenTheLastOneLetsGo()
{
    using var batch = new OutboxMessageBatch(capacity: 1, reusable: true);
    batch.Lease(1);
    Fill(batch, length: 64, value: 1);
    var hold = (OutboxPayloadHold)batch[0].ContentLease!;
    var owners = Enumerable.Range(0, 1000).Select(_ => hold.Retain()).ToArray();

    var releasing = Task.Run(() => Parallel.ForEach(owners.Take(999), owner => owner.Dispose()));
    Assert.True(((IPooledResettable)batch).TryReset());
    await releasing;

    Assert.False(hold.IsReleased);
    owners[999].Dispose();
    Assert.True(hold.IsReleased);
}
```

- [ ] **Step 2: Run them to see them fail**

Run: `dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release --filter "FullyQualifiedName~OutboxMessageBatchTests"`
Expected: build errors (`ContentLease`, `OutboxPayloadHold` do not exist).

- [ ] **Step 3: The contract**

`IOutboxContentLease.cs`:

```csharp
namespace Princz.Outbox;

/// <summary>
/// Keeps the payload memory of a batch valid after the batch has ended, for a transport that reads a message's
/// <see cref="OutboxStoredMessage.Content"/> after its publish call has returned.
/// </summary>
public interface IOutboxContentLease
{
    /// <summary>
    /// Adds one hold on the batch's payload memory and returns its owner. Dispose the owner exactly once, when nothing reads
    /// the content any more; a second dispose can free memory that another hold still reads. Call it only while the batch
    /// is live, which a publisher's call always is. The built-in batch returns one shared object, so a hold allocates nothing.
    /// </summary>
    IDisposable Retain();
}
```

Add the ninth member to `OutboxStoredMessage` and extend its XML comment: "`ContentLease` is null when the store cannot keep the content alive past its batch; a publisher then finishes reading the content before its call returns."

In `IOutboxBatchPublisher.PublishBatchAsync`'s remark, change "It must not return or throw while a send can still read a message's content." to "It must not return or throw while a send can still read a message's content, unless it holds that content through the message's `ContentLease`."

- [ ] **Step 4: `OutboxPayloadHold`**

```csharp
using DotNext.Buffers;

namespace Princz.Outbox;

/// <summary>
/// Counts who still reads a batch's payload slab: the batch itself (one share) and every zero-copy send in flight.
/// A batch that ends while sends are in flight moves its slab here, and the last release returns it to the pool.
/// </summary>
internal sealed class OutboxPayloadHold : IOutboxContentLease, IDisposable
{
    // Starts at the batch's own share.
    private int _holds = 1;
    // Set before the batch drops its share, so whoever reaches zero sees it.
    private MemoryOwner<byte> _detached;

    public IDisposable Retain()
    {
        Interlocked.Increment(ref _holds);
        return this;
    }

    public void Dispose()
    {
        if (Interlocked.Decrement(ref _holds) == 0) _detached.Dispose();
    }

    /// <summary>True when only the batch holds the slab, so the batch may reuse it.</summary>
    internal bool IsIdle => Volatile.Read(ref _holds) == 1;

    /// <summary>For tests: the slab went back to the pool.</summary>
    internal bool IsReleased => Volatile.Read(ref _holds) == 0;

    /// <summary>The batch ended with sends in flight: the slab is theirs now, and the batch's share ends.</summary>
    internal void EndWith(MemoryOwner<byte> slab)
    {
        _detached = slab;
        Dispose();
    }
}
```

- [ ] **Step 5: `OutboxMessageBatch`**

Three changes:

1. A field `private OutboxPayloadHold _hold = new();`.
2. The indexer passes it: `new OutboxStoredMessage(..., message.TraceParent, message.CorrelationId, _hold)`.
3. A method called first in `IPooledResettable.TryReset()` and first in `ReleaseArrays()`, before either touches `_payload`:

```csharp
/// <summary>A send that still reads the slab keeps it; this batch then starts over with a new slab and a new hold.</summary>
private void EndPayload()
{
    if (_hold.IsIdle) return;
    _hold.EndWith(_payload.DetachBuffer());
    _hold = new OutboxPayloadHold();
}
```

`IsIdle` can only go from false to true while this runs (no send starts at the end of a batch), so a false reading that has become stale costs one unneeded detach and is still correct. `CopyFrom` needs no change: it builds through the same indexer.

- [ ] **Step 6: Run the tests and the allocation bounds**

Run:
```bash
dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release --filter "FullyQualifiedName~OutboxMessageBatchTests|FullyQualifiedName~OutboxDispatcherAllocationTests|FullyQualifiedName~OutboxDispatcherWindowTests"
```
Expected: all pass, the five new ones included. An allocation bound that moved is a defect in this task, not a bound to raise.

- [ ] **Step 7: Build what uses `OutboxStoredMessage`**

Run the five builds of Task 1, step 2. Expected: no error. The new member is last and optional, so constructor calls compile unchanged; a `Deconstruct` into eight variables would not, and the fix is to add a discard.

---

### Task 6: The publisher sends without a copy

**Files:**
- Modify: `Princz.Outbox.Transport.RabbitMq/Outbox/BackgroundService/RabbitMqOutboxPublisher.cs` (options at line 10, constructor at 70, `SendRunAsync` at 296, `SendAsync` at 418)
- Modify: `Princz.Outbox.Transport.RabbitMq/Outbox/BackgroundService/RabbitMqConfirmedChannel.cs` (`SendAsync` at 58-77)
- Create: `Princz.Outbox.Test/TestUtils/PausableTcpProxy.cs`
- Create: `Princz.Outbox.Test/TestCases/RabbitMqZeroCopyTests.cs`

**Interfaces:**
- Consumes: `IOutboxContentLease.Retain()` and `OutboxStoredMessage.ContentLease` (Task 5); `CountingOwner` (Task 2).
- Produces:
  - `public bool ZeroCopyBody { get; set; }` on `RabbitMqOutboxPublisherOptions`.
  - `internal ValueTask PublishAsync(CachedString exchange, CachedString routingKey, ConfirmWaiter waiter, in OutboxStoredMessage message, bool zeroCopy, CancellationToken ct)` on `RabbitMqConfirmedChannel`.

- [ ] **Step 1: Write the failing tests**

`RabbitMqZeroCopyTests` uses `RabbitMqPublisherFixture`. Its test double:

```csharp
private sealed class CountingLease : IOutboxContentLease, IDisposable
{
    private int _retained, _released;
    public int Retained => Volatile.Read(ref _retained);
    public int Released => Volatile.Read(ref _released);
    public IDisposable Retain() { Interlocked.Increment(ref _retained); return this; }
    public void Dispose() => Interlocked.Increment(ref _released);
}
```

The tests (each declares its own queue and deletes it in a `finally`; `WaitUntil` polls a condition for up to 10 seconds):

| Test | Arrange | Assert |
|---|---|---|
| `ZeroCopyBody_On_TheSingleAndTheBatchPath_DeliverTheStoredBytes_AndReleaseEveryHold` | 50 messages of 200 KiB random bytes with one `CountingLease`; publish 25 through `PublishAsync`, 25 through `PublishBatchAsync(maxInFlight: 8)` | every result `Published`; each consumed body equals its source by `SequenceEqual`; `Retained == 50`; `WaitUntil(Released == 50)` |
| `ZeroCopyBody_Off_NeverRetains` | same messages, option off | all `Published`; `Retained == 0` |
| `ZeroCopyBody_On_AMessageWithoutALease_IsPublishedThroughTheCopy` | messages built with `ContentLease: null` | all `Published`; bodies equal |
| `ZeroCopyBody_AnUnroutableMessage_ReleasesItsHold` | routing key bound to nothing | result `Unavailable`; `Retained == 1`; `WaitUntil(Released == 1)` |
| `ZeroCopyBody_APublishOnAChannelThatClosed_ReleasesItsHold` | delete the exchange after creating the publisher (the publish closes the channel with 404) | result `Outage`; `WaitUntil(Released == Retained)` |
| `ZeroCopyBody_ACanceledPublish_ReleasesItsHold` | `PublishAsync` with an already canceled token | `OperationCanceledException`; `Retained == Released` (both 0: the token is checked before the hold is taken) |
| `ZeroCopyBody_BrokerStallsPastTheDeadline_TheNextBatchDoesNotChangeWhatArrives` | see below | see below |
| `Dispatch_WithZeroCopyBody_CompletesEveryRow_WithItsOwnBytes` | a real `OutboxDispatcher` over the Npgsql store of `TestLayout.Current`, 300 rows with random 1 to 64 KiB bodies, once with `OutboxOptions.BatchPublish` off and once on (`[Theory]`) | every row completed; every consumed body equals the row's content, matched by `MessageId` |

The stall test, which is Review Focus 2 end to end:

```csharp
[Fact]
public async Task ZeroCopyBody_BrokerStallsPastTheDeadline_TheNextBatchDoesNotChangeWhatArrives()
{
    await using var proxy = await PausableTcpProxy.StartAsync(brokerHost, brokerPort);
    // connection through the proxy; publisher with ZeroCopyBody = true, ChannelCount = 1; queue declared on a direct connection.
    using var batch = new OutboxMessageBatch(capacity: 32, reusable: true);
    batch.Lease(32);
    for (var i = 0; i < 32; i++) Fill(batch, length: 1 << 20, value: (byte)'A');   // 32 MiB, more than the socket buffers hold

    proxy.Pause();                                                                // the broker stops reading
    var results = new OutboxPublishResult[32];
    results.AsSpan().Fill(OutboxPublishResult.NotSent);
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
    var clock = Stopwatch.StartNew();
    try { await publisher.PublishBatchAsync(batch, results, maxInFlight: 32, deadline.Token); }
    catch (OperationCanceledException) { }
    Assert.True(clock.Elapsed < TimeSpan.FromSeconds(10));                        // the publisher did not wait for the client

    Assert.True(((IPooledResettable)batch).TryReset());                           // the batch ends, as the store's pool ends it
    batch.Lease(32);
    for (var i = 0; i < 32; i++) Fill(batch, length: 1 << 20, value: (byte)'B'); // the next batch reuses the instance

    proxy.Resume();
    // Drain the queue for up to 20 s on the direct connection.
    Assert.All(delivered, body => Assert.Equal(-1, body.Span.IndexOfAnyExcept((byte)'A')));
    Assert.InRange(delivered.Count, 0, 32);
}
```

`PausableTcpProxy` (about 60 lines): a `TcpListener` on a free loopback port; for each accepted client it opens a `TcpClient` to the broker and runs two copy loops with a 64 KiB buffer. `Pause()` makes the client-to-broker loop wait on a `TaskCompletionSource` before its next read, so the client's socket send buffer fills; `Resume()` completes it. `Port` is the listening port. `DisposeAsync` closes everything. This follows the test rule "make a failure certain instead of racing for it".

- [ ] **Step 2: Run them to see them fail**

Run: `dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release --filter "FullyQualifiedName~RabbitMqZeroCopyTests"`
Expected: build error, `ZeroCopyBody` does not exist.

- [ ] **Step 3: The option**

```csharp
/// <summary>
/// Sends each payload from the batch's own memory instead of letting the client copy it (RabbitMQ.Client 7.3).
/// Needs a store whose messages carry a <see cref="OutboxStoredMessage.ContentLease"/>, which the built-in stores do; a
/// message without one is copied as before. Off by default. Not measured: see docs/performance/options.md.
/// </summary>
public bool ZeroCopyBody { get; set; }
```

Store it in the publisher as `private readonly bool _zeroCopy;`.

- [ ] **Step 4: One place that picks the overload**

In `RabbitMqConfirmedChannel`:

```csharp
/// <summary>
/// Sends an armed message. With <paramref name="zeroCopy"/> and a lease, the client reads the batch's memory until the
/// body is on the wire and then releases the hold; from the call on, the client owns that hold, also when the call throws.
/// </summary>
internal ValueTask PublishAsync(CachedString exchange, CachedString routingKey, ConfirmWaiter waiter, in OutboxStoredMessage message,
    bool zeroCopy, CancellationToken ct)
{
    // Taken last, so nothing can throw between the hold and the call that takes it over.
    var owner = zeroCopy ? message.ContentLease?.Retain() : null;
    return owner is null
        ? Channel.BasicPublishAsync(exchange, routingKey, mandatory: true, waiter.Properties, message.Content, ct)
        : Channel.BasicPublishAsync(exchange, routingKey, mandatory: true, waiter.Properties, message.Content, owner, ct);
}
```

Use it at both call sites: `RabbitMqConfirmedChannel.SendAsync` (which gets a `bool zeroCopy` parameter, passed from `RabbitMqOutboxPublisher.SendAsync`) and `RabbitMqOutboxPublisher.SendRunAsync`. The `catch { Disarm(waiter); throw; }` blocks stay as they are and must not dispose the owner.

Update the comment at `RabbitMqOutboxPublisher.cs:417` ("Memory stays owned by the dispatch batch until this await completes") to say that with `ZeroCopyBody` the hold keeps it alive until the client has written it.

- [ ] **Step 5: Run the tests**

Run:
```bash
dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release --filter "FullyQualifiedName~RabbitMqZeroCopyTests|FullyQualifiedName~RabbitMqOutboxPublisherTests|FullyQualifiedName~RabbitMqBatchPublishTests|FullyQualifiedName~SharedChannelDispatchTests|FullyQualifiedName~OutboxDispatcherAllocationTests"
```
Expected: all pass. If the stall test delivers a body with a `B` in it, the hold is released too early or the slab is not detached: that is the defect this design exists to prevent, so fix it before anything else.

---

### Task 7: Make it measurable, and document it

**Files:**
- Modify: `benchmarks/Outbox.Comparisons/PublisherComparison.cs` (row list at line 22, the `stored` array at 79, `limitations` at 119)
- Modify: `benchmarks/Outbox.Comparisons/README.md:52` (the publisher lane's row list)
- Modify: `docs/performance/release-notes.md`, `docs/performance/options.md`, `README.md` (section "Direct RabbitMQ publishing", line 323 on)

**Interfaces:**
- Consumes: `RabbitMqOutboxPublisherOptions.ZeroCopyBody` (Task 6), `OutboxMessageBatch.CopyFrom` (public).
- Produces: rows `RabbitMQ.Client-confirmed-raw-zerocopy-p16` and `RabbitMQ.Client-confirmed-raw-zerocopy-batch-p16`.

- [ ] **Step 1: The rows**

Extend the tuple list with a `zeroCopy` flag and add `(true, 16, false, true)` and `(true, 16, true, true)`. The name gets `-zerocopy` before `-batch`. For a zero-copy row, create the publisher with `ZeroCopyBody = true`, and build the input outside the clock as leased messages:

```csharp
// The lease is what lets the publisher skip the copy; a plain array has none, and the control rows keep theirs.
using var leased = zeroCopy ? OutboxMessageBatch.CopyFrom(stored) : null;
IReadOnlyList<OutboxStoredMessage> input = leased is null ? stored : leased;
```

`Publish` then takes `IReadOnlyList<OutboxStoredMessage>`. The control for each new row is the row of the same name without `-zerocopy`, in the same run.

Append to `limitations`: "The -zerocopy rows send from a pooled slab through RabbitMQ.Client's bodyOwner; their control rows send plain arrays, which the client copies. The largest payload is 51200 bytes, so a gain that grows with payload size shows more in E14 than here."

- [ ] **Step 2: The README row list and the result checker**

Add both rows to the publisher lane's sentence in `benchmarks/Outbox.Comparisons/README.md:52`. Then:

Run: `python benchmarks/Outbox.Comparisons/test_compare_results.py`
Expected: OK.

- [ ] **Step 3: Build and smoke-run the lane**

```bash
dotnet build benchmarks/Outbox.Comparisons -c Release -nologo -v q
```
Then, with the compose broker or an `outbox-` named one on port 55672: `dotnet run -c Release --project benchmarks/Outbox.Comparisons -- --publishers --samples 1 --iterations 2`.
Expected: a line per row including the two new ones, no assertion failure ("duplicate, unexpected identity or corrupt body" would mean a corrupted payload). Stop it if it runs past a minute; the full run is the owner's.

- [ ] **Step 4: Documentation**

`docs/performance/release-notes.md`, under `# 1.2.0-preview.2`:

```markdown
- New, not measured: `RabbitMqOutboxPublisherOptions.ZeroCopyBody` (off by default) sends each payload from the batch's memory through RabbitMQ.Client 7.3's `bodyOwner` publish, without the client's copy. The publisher still returns at the publish deadline: a body the client has not written yet keeps the batch's payload slab alive through the new `IOutboxContentLease`, while the batch's transaction and connection end on time. Measure with `benchmarks/Experiments/e14-body-owner` (client level) and the `-zerocopy` rows of the publishers lane.
- New: `IOutboxContentLease` and `OutboxStoredMessage.ContentLease` (the ninth member, optional, null by default). A custom store that wants zero-copy publishing implements the lease; one that does not needs no change. Breaking only for code that deconstructs `OutboxStoredMessage` into eight variables.
```

`docs/performance/options.md`: a new section after "Batch publish path", titled "Zero-copy publish body (RabbitMQ.Client 7.3)". It says what the option does, that it is off by default, what it needs (a leased message, which the built-in stores provide), what it costs (one more hold per message; a new slab and hold object when a batch ends during a broker stall), that the client is a beta, and "Measurement: none yet. E8 found dispatch allocating about 0.02x the payload, so the expected gain is processor time per message for large payloads. E14 and the `-zerocopy` rows measure it."

`README.md`, "Direct RabbitMQ publishing": one paragraph naming the option and linking to that section.

- [ ] **Step 5: Final verification**

```bash
dotnet build Princz.Outbox.sln -c Release -nologo -v q
dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release
OUTBOX_TEST_LAYOUT=Split dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release
```
plus the four harness builds of Task 1 and the E14 build. Expected: no build error, both test runs green.

**GATE 2 (owner).** The owner measures the `-zerocopy` rows against their controls and decides whether the option stays, and whether the branch waits for 7.3.0 GA.

## What the final report must say

- Which tasks were done, and at which gate the work stopped.
- The result of each test run, with the command, and any test that was run alone after failing in the full run.
- What was not run: the full E14 run, the full publishers lane, anything on a quiet host.
- What was not checked: the GA package (only the beta), `MassTransit.RabbitMQ` on 7.3 beyond the existing tests, and the two "left, reported" rows of the table in the Design section.

## Implementation record (2026-11-15)

All seven tasks are implemented. Neither gate has been decided: no run on a quiet host exists. Tasks 5 to 7 were implemented before GATE 1 at the owner's instruction to implement the plan; the option is off by default and described as not measured.

Where the code differs from this plan, and why:

- **The probe is E16**, `benchmarks/Experiments/e16-body-owner`. E14 and E15 were taken on the branch. It has one more argument, `--arm-bytes` (default 256 MiB), so the 1 MiB size sends 256 messages per arm, not 4,000.
- **The slab is a pooled `byte[]`** on this branch, not a DotNext writer. The hold takes the array and returns it to `ArrayPool<byte>.Shared`; there is no `DetachBuffer`.
- **The batch is the lease.** `OutboxMessageBatch` implements `IOutboxContentLease` and creates its `OutboxPayloadHold` at the first `Retain()`. An eager hold object would break `CopyFrom_Warm_AllocatesOnlyTheBatchObject` (64 B). `Retain()` on a batch that has ended throws `ObjectDisposedException`.
- **`zeroCopy` is a field of `RabbitMqConfirmedChannel`**, set by its publisher, because the branch has four publish call sites (`SendAsync`, `TrySend`, `FinishSendAsync`, `SendRunAsync`).
- **The lane rows only set the option.** The publishers lane now runs the real dispatcher over an in-memory store that copies each batch, so every row's messages are already leased.
- **`TraceParent` is `ReadOnlyMemory<byte>`** on this branch; the tests pass UTF-8 bytes.
- `RabbitMqPublisherFastPathTests.ConfirmingChannel` implements `IChannel`, so it got the four new overloads.

What the work found:

- **Task 2, step 1.** The header frame is serialized inside `SessionBase.TransmitAsync`, before the awaited publish completes, but not necessarily before `BasicPublishAsync` returns its `ValueTask`: the call can suspend earlier, on the confirmation lock or on flow control. The publisher awaits that `ValueTask`, so the reused `BasicProperties` are safe.
- **The client's owner path is one copy fewer, not zero.** It skips the client's pooled buffer and still copies the body into its socket pipe (`BodySegment.WriteTo(IBufferWriter<byte>, ...)`).
- **The client releases the owner after its flush, which the broker's confirm can outrun.** A batch that ends in that window takes a new slab. A store that saves over a round trip ends its batch later; the publishers lane, which saves to memory, showed it in one smoke cell (4.3 MB per batch against 76 KB for the control).
- **Task 3.** With client tracing at its defaults the stored `traceparent` is replaced; a no-output propagator keeps it.

Still to do before a merge: both gates, and Task 2 and Task 3 again on the 7.3.0 GA package.
