# AMQP 1.0 publisher for RabbitMQ: a new package

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Status:** implemented on 2026-11-15 on a branch from `samples/minimal-app` as the twelfth package (Kafka and NATS came first); the gate is still open. One design assumption was wrong: see "Implementation record" at the end. **Decider:** the owner.

**Goal:** Add `Princz.Outbox.Transport.RabbitMqAmqp10`, a second direct RabbitMQ publisher that speaks AMQP 1.0, so a host can get what 0.9.1 cannot give: the broker's reason for every refusal, flow control per target, typed message properties and delayed delivery.

**Architecture:** One new package behind `IOutboxPublisher`, on the official `RabbitMQ.AMQP.Client`. The caller owns the connection; the publisher owns one sender link per routing key. Each publish builds a native AMQP 1.0 message around the stored bytes, awaits the broker's outcome, and a pure classifier turns that outcome into an `OutboxPublishResult`. The existing 0.9.1 publisher is not touched and stays the default recommendation until the owner has measured both.

**Tech Stack:** .NET 10, `RabbitMQ.AMQP.Client` 1.4.1 (on `AMQPNetLite.Core` 2.5), `DotNext.Threading` 5.26.2 (`AsyncReaderWriterLock`), RabbitMQ 4.4, xUnit 2 with Testcontainers.

**Spec:** none. The Design section of this file is the spec. Sources: `https://www.rabbitmq.com/docs/amqp`, `https://www.rabbitmq.com/docs/conversions`, the RabbitMQ 4.3 and 4.4 release posts, and a probe run on 2026-11-14 (below).

## Global Constraints

- Follow `CLAUDE.md` and `.claude/rules/library.md`, `tests.md`, `benchmarks.md`. They win over this plan where they differ.
- **No commit steps in this plan.** The owner asks for commits, one commit unless they ask for a split, no AI attribution lines.
- The package name is `Princz.Outbox.Transport.RabbitMqAmqp10`; its namespace is the same; its folder is the same. It references the runtime (`Princz.Outbox`), `RabbitMQ.AMQP.Client` and `DotNext.Threading`, and nothing else of this library. It does not reference `RabbitMQ.Client`.
- `Princz.Outbox.Transport.RabbitMq` (the 0.9.1 publisher) is not changed by this plan.
- The publisher reports each outcome as an `OutboxPublishResult` and throws only for bugs and cancellation. A batch in which nothing was confirmed is an outage and spends no retries.
- A message read over AMQP 0.9.1 must look the same as one sent by `RabbitMqOutboxPublisher`: `message_id` (the row id as `"D"` text), `type` (the type id), `timestamp` (the id's time in seconds), `content_type`, `content_encoding`, `correlation_id`, the `traceparent` header, persistent delivery.
- This publisher is **not** allocation-free, and is described that way. The client allocates per message; the lane row measures it.
- Docker: only containers whose name starts with `outbox-`. Run `docker-up` before `dotnet test`.
- Benchmark runs longer than about a minute are the owner's.
- Every public member goes into `docs/performance/release-notes.md` under `# 1.2.0-preview.2`, described as **not measured**.

## What was checked on 2026-11-14

A throwaway program published through `RabbitMQ.AMQP.Client` 1.4.1 to a `rabbitmq:4.4-alpine` container and read the messages back through `RabbitMQ.Client`. Every row below was observed, not read from documentation. The run was on the shared VM, so the two numbers are a lead and nothing more.

| # | Observation |
|---|---|
| 1 | `IPublisher.PublishAsync(IMessage, CancellationToken)` returns `Task<PublishResult>`; `PublishResult.Outcome` has `State` (`Accepted`, `Rejected`, `Released`), `Error` (`ErrorCode`, `Description`) and `Exception` (`AmqpMessageRejectedException` with `RejectedBy` and `Reason`) |
| 2 | A message with no matching binding: `Released`, no error |
| 3 | A queue at `x-max-length` with `x-overflow=reject-publish` (classic and quorum): `Rejected`, error code `amqp:resource-limit-exceeded`, `RejectedBy` = the queue name, `Reason` = `maxlen` |
| 4 | Building a publisher for an exchange that does not exist throws `RabbitMQ.AMQP.Client.PublisherException` ("Failed to create sender link"); the connection stays open |
| 5 | A message over the broker's size limit (16 MiB): `Rejected` with `amqp:link:message-size-exceeded`. **The link is dead afterwards:** a small message in flight on it and every later publish on it get the same `Rejected`, while `IPublisher.State` still says `Open`. The client does not replace the link |
| 6 | `rabbitmqctl close_all_connections` with publishes in flight: those in flight are `Rejected` with `amqp:internal-error`; while the client reconnects, `PublishAsync` throws `AmqpNotOpenException` ("Resource is reconnecting"); the client then recovers the connection and the publisher by itself, and publishing works again on the same objects |
| 7 | An already canceled token passed to `PublishAsync` is ignored: the message is sent and accepted |
| 8 | The body is encoded inside the `PublishAsync` call: overwriting the source array right after the call returned its task did not change what arrived |
| 9 | `new AmqpMessage(Amqp.Message)` accepts a native message, and `new Data { Buffer = new ByteBuffer(array, offset, count, count) }` publishes a slice of a larger array without a copy on our side |
| 10 | Read over 0.9.1: a string `message-id` arrives unchanged; a UUID `message-id` arrives as `urn:uuid:550e8400-...`; `creation-time` becomes `timestamp` in seconds; `Header.Durable` becomes persistent; an application property becomes a header (a string arrives as bytes, as it does from the 0.9.1 publisher); the message annotation `x-basic-type` becomes the `type` property |
| 11 | On a quorum queue, the message annotation `x-opt-delivery-time` as a **long** (Unix milliseconds) holds the message back until that time. As an AMQP timestamp it is ignored and the message is delivered at once |
| 12 | 16 publishes in flight, 512-byte bodies, one link: about 9,100 messages per second and about 3.2 KB allocated per message, process-wide. One run on a noisy VM |

Not checked, and therefore a step in this plan: what a publish gets after its exchange is deleted (Task 5); what a classic queue does with `x-opt-delivery-time` (Task 6); whether the body is encoded before a send that has no link credit is queued (Task 2, step 1).

## Design

### Where it sits

```mermaid
flowchart LR
    subgraph Core["Princz.Outbox"]
        D["OutboxDispatcher<br/>window of PublishParallelism sends"]
    end
    subgraph New["Princz.Outbox.Transport.RabbitMqAmqp10"]
        P["RabbitMqAmqp10OutboxPublisher<br/>IOutboxPublisher"]
        M["Amqp10Messages<br/>stored row -> native message"]
        O["Amqp10Outcomes<br/>outcome -> OutboxPublishResult"]
        L1["link: /exchanges/orders/created"]
        L2["link: /exchanges/orders/shipped"]
    end
    subgraph Client["RabbitMQ.AMQP.Client (host owns the connection)"]
        C["IConnection<br/>recovers itself"]
    end
    subgraph Broker["RabbitMQ 4.4"]
        Q1["queue A"]
        Q2["queue B (full)"]
    end
    D -- "PublishAsync / PublishAloneAsync" --> P
    P --> M
    P --> L1 & L2
    L1 & L2 --- C
    L1 -- "transfer" --> Q1
    L2 -- "transfer" --> Q2
    Q1 -. "accepted" .-> O
    Q2 -. "rejected: queue B, maxlen<br/>(and no more credit on this link only)" .-> O
    O -- "Published / Failed / Unavailable / Outage / Interrupted / Rejected" --> D
```

### What each AMQP 1.0 feature becomes

| Feature | Decision | Task |
|---|---|---|
| Outcomes `accepted`, `released`, `rejected` per message | Taken: they are the publish result. No `basic.return` matching by message id is needed | 3, 4 |
| Rejection detail: queue name and reason (`maxlen`, `unavailable`), RabbitMQ 4.3 | Taken: stored as the row's error text; `maxlen` can carry a retry delay of its own | 3, 6 |
| Flow control per link | Taken: one sender link per routing key, so a target that grants no credit does not hold back the others. Not measured | 4 |
| Typed properties | Taken: `creation-time` in milliseconds and `subject` always; `message-id` and `correlation-id` as UUID behind an option, because 0.9.1 readers then see `urn:uuid:` text | 2, 6 |
| Delayed delivery, `x-opt-delivery-time`, RabbitMQ 4.4 quorum queues | Taken as an option: a delay per type id, counted from the publish | 6 |
| Application properties and `subject` | Taken; documented: a stream consumer can filter on them on the server (filter expressions, RabbitMQ 4.1 and 4.2) | 2, 9 |
| Recovery, queue locality (`Affinity`), OAuth2 refresh, `IMetricsReporter` | The host's: they are settings of the connection the host creates. Documented | 9 |
| A batch path (`IOutboxBatchPublisher`) | Left: AMQP 1.0 has no batch frame, and the dispatcher's window already sends `PublishParallelism` messages back to back. Add it if the lane shows a gap | none |
| Sender settle modes `settled` and `mixed` | Left: at least once needs the outcome of every message | none |
| Connection uniqueness (RabbitMQ 4.4) | Left: client 1.4.1 has no setting for it, and several dispatchers per container are legitimate | none |
| Modified outcome, deferred messages, consumer flow control | Left: they belong to a consumer. `InboxConsumer<T>` runs on MassTransit, which is AMQP 0.9.1 on RabbitMQ | none |

### The message

| Stored row | AMQP 1.0 | Seen over 0.9.1 |
|---|---|---|
| `Id` | `properties.message-id`: `"D"` text, or UUID with `IdFormat = Uuid` | `message_id` (with `Uuid`: `urn:uuid:` + the id) |
| `TypeId` | `properties.subject` and message annotation `x-basic-type`, both the invariant text | `type` |
| time in the id | `properties.creation-time`, milliseconds | `timestamp`, seconds |
| `Format` | `properties.content-type` | `content_type` |
| `Encoding` | `properties.content-encoding`, absent for `None` | `content_encoding` |
| `CorrelationId` | `properties.correlation-id`, same format as the id; absent when null | `correlation_id` |
| `TraceParent` | application property `traceparent`; no application-properties section when null | header `traceparent` |
| `Content` | one `data` section | body |
| (always) | `header.durable = true` | persistent |
| `DeliveryDelayForType` | message annotation `x-opt-delivery-time`, a long | (held back by the queue) |

### The outcome

`open` means the connection and the link both report `State.Open`. `alone` means the call came through `PublishAloneAsync`.

| Outcome | Condition, first match wins | Result | Link is dead |
|---|---|---|---|
| `Accepted` | | `Published` | no |
| `Released` | | `Unavailable("The broker released the message as unroutable.")` | no |
| `Rejected` | `Exception.Reason == "maxlen"` | `Failed("Queue '<RejectedBy>' is full (maxlen).", QueueFullRetryDelay)` | no |
| `Rejected` | `Exception.Reason == "unavailable"` | `Unavailable("Queue '<RejectedBy>' is unavailable.")` | no |
| `Rejected` | not `open` | `Outage(<code>: <description>)` | no |
| `Rejected` | code `amqp:link:message-size-exceeded` | `alone` ? `Rejected(...)` : `Interrupted(...)` | yes |
| `Rejected` | code starts with `amqp:link:` | `alone` ? `Failed(...)` : `Interrupted(...)` | yes |
| `Rejected` | code `amqp:not-found` or `amqp:unauthorized-access` | `Outage(...)` | yes |
| `Rejected` | code `amqp:internal-error` or starts with `amqp:connection:` | `Outage(...)` | no |
| `Rejected` | anything else | `Failed(<code>: <description>)` | no |

Why these: an unroutable message is `Unavailable` because the 0.9.1 publisher reports a `basic.return` that way (charged only when another message of the batch was published). A missing exchange is an `Outage` because the exchange is fixed for the publisher, as on 0.9.1. A link error cannot name its culprit (observation 5), so every message on the dead link is `Interrupted`; the dispatcher republishes each alone, and only then is the answer charged. An oversized message alone is `Rejected`, which dead-letters it now: it can never succeed until someone raises the broker's limit, and each retry would kill a link.

### A message that kills its link

```mermaid
sequenceDiagram
    participant D as Dispatcher
    participant P as Publisher
    participant L as link 1
    participant N as link 2 (new)
    participant B as Broker
    D->>P: PublishAsync(big), PublishAsync(small) (read lock each)
    P->>L: transfer big, transfer small
    B-->>L: detach, amqp:link:message-size-exceeded
    L-->>P: both Rejected with that code
    P-->>D: big Interrupted, small Interrupted (link 1 marked dead)
    D->>P: PublishAloneAsync(big) (write lock: nothing else sends)
    P->>N: open link 2, transfer big
    B-->>N: detach again
    P-->>D: big Rejected (dead-lettered), link 2 marked dead
    D->>P: PublishAloneAsync(small)
    P->>B: open link 3, transfer small, accepted
    P-->>D: small Published
```

### Decisions

1. **The official client, not AMQPNetLite alone.** It gives recovery, RabbitMQ's address format and the outcome mapping. Its cost is allocation per message; the lane row shows how much.
2. **The caller owns the connection**, as with the 0.9.1 publisher. The publisher opens and closes links only.
3. **One link per routing key.** `ponytail:` a link is never closed while the publisher lives, so a host with thousands of routing keys would hold thousands of links; switch to one anonymous link with per-message `to` addresses if that occurs.
4. **The deadline is ours.** The client ignores a canceled token (observation 7), so the publisher awaits the outcome with `WaitAsync(ct)`. The body was already encoded inside the call (observation 8), so abandoning a send never reads freed payload memory.
5. **Isolation is a reader-writer lock.** Ordinary publishes take it shared; `PublishAloneAsync` takes it exclusive. That is the whole of "hold the others back" that `IOutboxPublisher` asks for.
6. **A send seam for tests.** The publisher calls the client through one delegate, so a test can hold a send or return any outcome without a broker.

## File Structure

| File | Change | Responsibility |
|---|---|---|
| `Princz.Outbox.Transport.RabbitMqAmqp10/Princz.Outbox.Transport.RabbitMqAmqp10.csproj` | create | the package |
| `Princz.Outbox.Transport.RabbitMqAmqp10/Global.cs` | create | who sees its internals |
| `.../Outbox/BackgroundService/RabbitMqAmqp10OutboxPublisherOptions.cs` | create | options and `RabbitMqAmqp10IdFormat` |
| `.../Outbox/BackgroundService/Amqp10Messages.cs` | create | stored row to native message |
| `.../Outbox/BackgroundService/Amqp10Outcomes.cs` | create | outcome and exception to result; pure |
| `.../Outbox/BackgroundService/RabbitMqAmqp10OutboxPublisher.cs` | create | links, publish, isolation, disposal |
| `Princz.Outbox/Global.cs` | modify | `InternalsVisibleTo` the new package (`OutboxErrorText`) |
| `Directory.Packages.props` | modify | `RabbitMQ.AMQP.Client` 1.4.1 |
| `Princz.Outbox.sln` | modify | the new project |
| `Princz.Outbox.Test/Princz.Outbox.Test.csproj` | modify | project reference |
| `Princz.Outbox.Test/TestCases/PackageBoundaryTests.cs` | modify | the tenth assembly and its references |
| `Princz.Outbox.Test/TestUtils/RabbitMqAmqp10Fixture.cs` | create | one broker, both protocols |
| `Princz.Outbox.Test/TestCases/Amqp10OutcomesTests.cs` | create | the classifier, no broker |
| `Princz.Outbox.Test/TestCases/RabbitMqAmqp10MessageTests.cs` | create | what arrives, over 0.9.1 and over 1.0 |
| `Princz.Outbox.Test/TestCases/RabbitMqAmqp10OutboxPublisherTests.cs` | create | outcomes, links, isolation, outage, options |
| `benchmarks/Outbox.Comparisons/PublisherComparison.cs`, `Outbox.Comparisons.csproj`, `README.md` | modify | two lane rows |
| `CLAUDE.md`, `README.md`, `docs/performance/release-notes.md`, `docs/performance/options.md` | modify | ten packages; when to choose which publisher |

## Review Focus

1. **An empty payload, and payload memory that is not an array** (a custom store with native memory). Both must publish the right bytes (Task 2).
2. **A message that kills its link.** The others on it are published, the culprit is dead-lettered, and the next publish uses a new link (Task 5).
3. **The connection drops with publishes in flight.** Nothing is charged, and publishing resumes on the same publisher after the client recovers (Task 5).
4. **An outcome that never arrives.** The call ends at the deadline with `OperationCanceledException`, and a fault of the abandoned send does not surface as an unobserved task exception (Task 4).
5. **A reader on AMQP 0.9.1.** It sees the same properties as from the 0.9.1 publisher, so a consumer does not care which publisher sent a message (Task 2).

---

### Task 1: The package and its boundaries

**Files:**
- Create: `Princz.Outbox.Transport.RabbitMqAmqp10/Princz.Outbox.Transport.RabbitMqAmqp10.csproj`, `Global.cs`, `Outbox/BackgroundService/RabbitMqAmqp10OutboxPublisherOptions.cs`
- Modify: `Directory.Packages.props`, `Princz.Outbox.sln`, `Princz.Outbox/Global.cs`, `Princz.Outbox.Test/Princz.Outbox.Test.csproj`, `Princz.Outbox.Test/TestCases/PackageBoundaryTests.cs`

**Interfaces:**
- Consumes: nothing.
- Produces: `RabbitMqAmqp10OutboxPublisherOptions` and `RabbitMqAmqp10IdFormat` (public, namespace `Princz.Outbox.Transport.RabbitMqAmqp10`), with these members for every later task:

```csharp
public enum RabbitMqAmqp10IdFormat { Text = 0, Uuid = 1 }

public sealed class RabbitMqAmqp10OutboxPublisherOptions
{
    /// <summary>The target exchange. Empty means <see cref="RoutingKey"/> is a queue name and the message goes straight to that queue.</summary>
    public string Exchange { get; set; } = string.Empty;
    public string RoutingKey { get; set; } = string.Empty;
    /// <summary>Optional routing key per message type id, asked once per type id. Each distinct key gets its own sender link.</summary>
    public Func<int, string?>? RoutingKeyForType { get; set; }
    public string? ContentType { get; set; }
    public IOutboxSerializer? Serializer { get; set; }
    public RabbitMqAmqp10IdFormat IdFormat { get; set; }                    // Task 6
    public Func<int, TimeSpan?>? DeliveryDelayForType { get; set; }         // Task 6
    public TimeSpan? QueueFullRetryDelay { get; set; }                      // Task 6
    public int? MaxMessageBytes { get; set; }                               // Task 6
}
```

Give each member the XML comment a caller needs; Task 6 lists the wording for its four.

- [ ] **Step 1: Write the failing boundary tests**

In `PackageBoundaryTests`:
- add `using Princz.Outbox.Transport.RabbitMqAmqp10;` and `private static readonly Assembly TransportRabbitMqAmqp10 = typeof(RabbitMqAmqp10OutboxPublisherOptions).Assembly;`
- add `"RabbitMQ.AMQP.Client"` and `"Amqp.Net"` to `Specific` (the client's assembly name and AMQPNetLite's)
- append the assembly and the name `"Princz.Outbox.Transport.RabbitMqAmqp10"` to both lists in `EachPackage_IsItsOwnAssembly_NamedByCategoryAndTechnology`, and `(TransportRabbitMqAmqp10, "Princz.Outbox.Transport.RabbitMqAmqp10")` to `EachPackage_DeclaresItsTypesInItsOwnNamespace`
- add:

```csharp
[Fact]
public void TransportRabbitMqAmqp10_ReferencesOnlyTheAmqp10Client() =>
    Assert.Equal(["Amqp.Net", RuntimeName, AbstractionsName, "RabbitMQ.AMQP.Client"], SpecificReferences(TransportRabbitMqAmqp10));
```

`"Amqp.Net"` appears only once the assembly uses a type of it, which Task 2 does. Until then, assert the list without it and add it in Task 2.

- [ ] **Step 2: Run to see it fail**

Run: `dotnet build Princz.Outbox.sln -c Release -nologo -v q`
Expected: error, the namespace `Princz.Outbox.Transport.RabbitMqAmqp10` does not exist.

- [ ] **Step 3: Create the project**

Copy `Princz.Outbox.Transport.RabbitMq/Princz.Outbox.Transport.RabbitMq.csproj` and change:

```xml
<PackageId>Princz.Outbox.Transport.RabbitMqAmqp10</PackageId>
<Description>Direct RabbitMQ publisher for Princz.Outbox over AMQP 1.0, with the broker's outcome and reason per message.</Description>
<PackageTags>outbox;transactional;messaging;rabbitmq;amqp10;dotnet</PackageTags>
...
<ProjectReference Include="../Princz.Outbox/Princz.Outbox.csproj" />
<PackageReference Include="DotNext.Threading" />
<PackageReference Include="RabbitMQ.AMQP.Client" />
```

Keep `<RootNamespace>Princz.Outbox</RootNamespace>` and the same `<Version>` as the sibling. `Global.cs` is a copy of the sibling's (`Princz.Outbox.Test`, `Outbox.Tuning`, `Princz.Outbox.Benchmark`, `E12.SplitLayout`).

In `Directory.Packages.props`, next to `RabbitMQ.Client`: `<PackageVersion Include="RabbitMQ.AMQP.Client" Version="1.4.1" />`.
In `Princz.Outbox/Global.cs`, after the MassTransit line: `[assembly: InternalsVisibleTo("Princz.Outbox.Transport.RabbitMqAmqp10")]`.
Then `dotnet sln Princz.Outbox.sln add Princz.Outbox.Transport.RabbitMqAmqp10/Princz.Outbox.Transport.RabbitMqAmqp10.csproj` and add the project reference to the test project.

- [ ] **Step 4: Run the boundary tests**

Run: `dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release --filter "FullyQualifiedName~PackageBoundaryTests"`
Expected: all pass. A NuGet audit warning for `RabbitMQ.AMQP.Client` or `AMQPNetLite.Core` is reported to the owner, not suppressed.

---

### Task 2: The message

**Files:**
- Create: `Princz.Outbox.Transport.RabbitMqAmqp10/Outbox/BackgroundService/Amqp10Messages.cs`
- Create: `Princz.Outbox.Test/TestUtils/RabbitMqAmqp10Fixture.cs`
- Create: `Princz.Outbox.Test/TestCases/RabbitMqAmqp10MessageTests.cs`

**Interfaces:**
- Consumes: `OutboxStoredMessage`, `OutboxMessageIds.GetUnixMilliseconds(Guid)`, `RabbitMqAmqp10IdFormat`.
- Produces:

```csharp
internal static class Amqp10Messages
{
    internal static AmqpMessage Create(in OutboxStoredMessage message, string contentType, string? contentEncoding, string typeName,
        RabbitMqAmqp10IdFormat idFormat, long? deliverAtUnixMilliseconds);
}
```

and the fixture:

```csharp
public sealed class RabbitMqAmqp10Fixture : IAsyncLifetime
{
    public string ConnectionString { get; }                                   // amqp://user:password@host:port/
    public Task<RabbitMQ.AMQP.Client.IConnection> ConnectAmqp10Async();      // a new connection each call; the test closes it
    public Task<RabbitMQ.Client.IConnection> ConnectAmqp091Async();          // for topology and for reading back
    public Task<ExecResult> ExecAsync(params string[] command);              // rabbitmqctl inside the container
}
```

The fixture starts `new RabbitMqBuilder().WithImage("rabbitmq:4.4-alpine").Build()`. Both protocols use the same port. Build the AMQP 1.0 settings with `ConnectionSettingsBuilder.Create().Uri(new Uri(ConnectionString)).ContainerId("outbox-test-" + Guid.NewGuid().ToString("N")).Build()` and connect with `AmqpConnection.CreateAsync(settings)`; if the builder does not take the user and password from the URI, set `Host`, `Port`, `User` and `Password` from it. Both clients have an `IConnection`, so test files alias them: `using Amqp10 = RabbitMQ.AMQP.Client; using Amqp091 = RabbitMQ.Client;`.

- [ ] **Step 1: Confirm when the body is encoded**

Read `src/SenderLink.cs` of AMQPNetLite at the tag of the version NuGet resolved (2.5.x, `https://github.com/Azure/amqpnetlite`) and `RabbitMQ.AMQP.Client/Impl/AmqpPublisher.cs` at `v1.4.1`. Confirm that the message is encoded into the client's own buffer before `PublishAsync` returns its task, also when the link has no credit and the delivery is queued. Write the file and line into the XML comment of `Amqp10Messages`. If a path keeps the caller's array, the body must be copied instead (`new Data { Binary = message.Content.ToArray() }`), and the release notes must say so.

- [ ] **Step 2: Write the failing tests**

Each test declares a durable queue over 0.9.1, publishes to it over 1.0 with `connection.PublisherBuilder().Queue(queue).BuildAsync()` and the message from `Amqp10Messages.Create`, and reads it back.

```csharp
public sealed class RabbitMqAmqp10MessageTests(RabbitMqAmqp10Fixture fixture) : IClassFixture<RabbitMqAmqp10Fixture>
{
    private const string Trace = "00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01";

    [Fact]
    public async Task Message_ReadOverAmqp091_HasThePropertiesOfTheDirectPublisher()
    {
        var id = OutboxMessageIds.NewId();                       // use whatever the existing publisher tests use to make an id
        var correlation = Guid.NewGuid();
        var stored = new OutboxStoredMessage(id, 42, "{\"a\":1}"u8.ToArray(), 0, OutboxContentFormat.Json, OutboxContentEncoding.None, Trace, correlation);
        // publish, then: var got = await channel.BasicGetAsync(queue, autoAck: true);
        var p = got!.BasicProperties;
        Assert.Equal(id.ToString("D"), p.MessageId);
        Assert.Equal("42", p.Type);
        Assert.Equal(OutboxMessageIds.GetUnixMilliseconds(id) / 1000, p.Timestamp.UnixTime);
        Assert.Equal(OutboxContentTypes.Json, p.ContentType);
        Assert.Null(p.ContentEncoding);
        Assert.Equal(correlation.ToString("D"), p.CorrelationId);
        Assert.Equal(DeliveryModes.Persistent, p.DeliveryMode);
        Assert.Equal(Trace, Encoding.UTF8.GetString((byte[])p.Headers!["traceparent"]!));
        Assert.Equal("{\"a\":1}", Encoding.UTF8.GetString(got.Body.Span));
    }

    [Fact] public async Task Message_WithoutTraceOrCorrelation_HasNoHeadersAndNoCorrelationId();
    //   Assert.Null(p.CorrelationId); Assert.True(p.Headers is null || !p.Headers.ContainsKey("traceparent"))

    [Fact] public async Task Message_ReadOverAmqp10_HasSubjectCreationTimeInMillisecondsAndTheTraceProperty();
    //   consumer: connection.ConsumerBuilder().Queue(queue).MessageHandler((context, message) => { received.TrySetResult(message); context.Accept(); return Task.CompletedTask; }).BuildAndStartAsync()
    //   Assert.Equal("42", message.Subject());
    //   Assert.Equal(DateTime.UnixEpoch.AddMilliseconds(OutboxMessageIds.GetUnixMilliseconds(id)), message.CreationTime().ToUniversalTime());
    //   Assert.Equal(Trace, message.Property("traceparent")); Assert.Equal("42", message.Annotation("x-basic-type"));

    [Fact] public async Task ContentEncoding_OfACompressedRow_IsSent();
    //   Encoding = OutboxContentEncoding.ZstdDictionary -> p.ContentEncoding == OutboxContentTypes.ZstdDictionaryEncoding

    [Fact] public async Task Content_ASliceOfALargerArray_ArrivesWithoutItsNeighbours();
    //   slab = "XXXX{\"a\":1}YYYY"; Content = slab.AsMemory(4, 7) -> body "{\"a\":1}"

    [Fact] public async Task Content_Empty_ArrivesEmpty();

    [Fact] public async Task Content_ThatIsNotAnArray_ArrivesByteForByte();
    //   a MemoryManager<byte> over NativeMemory (or over a pinned array that reports no array) with 1000 random bytes

    [Fact] public async Task Content_ChangedRightAfterPublishReturnedItsTask_DoesNotChangeWhatArrives();
    //   var pending = publisher.PublishAsync(message); Array.Fill(source, (byte)'Z'); await pending; -> the original bytes arrive
}
```

- [ ] **Step 3: Run to see them fail**

Run: `dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release --filter "FullyQualifiedName~RabbitMqAmqp10MessageTests"`
Expected: build error, `Amqp10Messages` does not exist.

- [ ] **Step 4: Implement `Amqp10Messages.Create`**

```csharp
using System.Runtime.InteropServices;
using Amqp;
using Amqp.Framing;
using Amqp.Types;
using RabbitMQ.AMQP.Client.Impl;

namespace Princz.Outbox.Transport.RabbitMqAmqp10;

internal static class Amqp10Messages
{
    // RabbitMQ turns this annotation into the 0.9.1 `type` property, so both protocols' readers find the type id.
    private static readonly Symbol BasicType = new("x-basic-type");
    private static readonly Symbol DeliveryTime = new("x-opt-delivery-time");

    internal static AmqpMessage Create(in OutboxStoredMessage message, string contentType, string? contentEncoding, string typeName,
        RabbitMqAmqp10IdFormat idFormat, long? deliverAtUnixMilliseconds)
    {
        var native = new Message
        {
            Header = new Header { Durable = true },
            Properties = new Properties
            {
                ContentType = contentType,
                Subject = typeName,
                CreationTime = DateTime.UnixEpoch.AddMilliseconds(OutboxMessageIds.GetUnixMilliseconds(message.Id)),
            },
            MessageAnnotations = new MessageAnnotations { [BasicType] = typeName },
            BodySection = Body(message.Content),
        };
        if (contentEncoding is not null) native.Properties.ContentEncoding = contentEncoding;
        if (idFormat == RabbitMqAmqp10IdFormat.Uuid)
        {
            native.Properties.SetMessageId(message.Id);
            if (message.CorrelationId is { } correlation) native.Properties.SetCorrelationId(correlation);
        }
        else
        {
            native.Properties.MessageId = message.Id.ToString("D");
            if (message.CorrelationId is { } correlation) native.Properties.CorrelationId = correlation.ToString("D");
        }
        if (message.TraceParent is { } traceParent) native.ApplicationProperties = new ApplicationProperties { ["traceparent"] = traceParent };
        // A long, in Unix milliseconds: the broker ignores an AMQP timestamp here.
        if (deliverAtUnixMilliseconds is { } at) native.MessageAnnotations[DeliveryTime] = at;
        return new AmqpMessage(native);
    }

    /// <summary>The client encodes the section inside its publish call, so a slice of the batch's slab is handed over as it is.</summary>
    private static Data Body(ReadOnlyMemory<byte> content) =>
        MemoryMarshal.TryGetArray(content, out var segment) && segment.Array is not null
            ? new Data { Buffer = new ByteBuffer(segment.Array, segment.Offset, segment.Count, segment.Count) }
            : new Data { Binary = content.ToArray() };
}
```

- [ ] **Step 5: Run the tests, and add `"Amqp.Net"` to the boundary test**

Run: `dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release --filter "FullyQualifiedName~RabbitMqAmqp10MessageTests|FullyQualifiedName~PackageBoundaryTests"`
Expected: all pass.

---

### Task 3: The outcome classifier

**Files:**
- Create: `Princz.Outbox.Transport.RabbitMqAmqp10/Outbox/BackgroundService/Amqp10Outcomes.cs`
- Create: `Princz.Outbox.Test/TestCases/Amqp10OutcomesTests.cs`

**Interfaces:**
- Consumes: `PublishOutcome`, `OutcomeState`, `Error`, `AmqpMessageRejectedException`, `AmqpNotOpenException` (all constructible in a test), `OutboxErrorText` (internal to the runtime).
- Produces:

```csharp
internal static class Amqp10Outcomes
{
    /// <summary>The result of one outcome. <paramref name="linkDead"/>: the link must be replaced before the next send.</summary>
    internal static OutboxPublishResult Classify(PublishOutcome outcome, bool alone, bool open, TimeSpan? queueFullRetryDelay, out bool linkDead);

    /// <summary>The result of an exception that is not a cancellation.</summary>
    internal static OutboxPublishResult Classify(Exception error, bool open);
}
```

- [ ] **Step 1: Write the failing tests**

One `[Theory]` over the table in the Design section. No broker.

```csharp
public sealed class Amqp10OutcomesTests
{
    private static PublishOutcome Rejected(string? code, string? description = "d", string? by = null, string? reason = null) =>
        new(OutcomeState.Rejected, code is null ? null! : new Error(code, description!),
            reason is null ? null! : new AmqpMessageRejectedException("rejected", by!, reason));

    public static TheoryData<PublishOutcome, bool, bool, OutboxPublishStatus, bool> Cases => new()
    {
        //  outcome                                                         alone  open   status                          linkDead
        { new PublishOutcome(OutcomeState.Accepted, null!, null!),          false, true,  OutboxPublishStatus.Published,   false },
        { new PublishOutcome(OutcomeState.Released, null!, null!),          false, true,  OutboxPublishStatus.Unavailable, false },
        { Rejected("amqp:resource-limit-exceeded", by: "q", reason: "maxlen"),      false, true,  OutboxPublishStatus.Failed,      false },
        { Rejected("amqp:resource-limit-exceeded", by: "q", reason: "unavailable"), false, true,  OutboxPublishStatus.Unavailable, false },
        { Rejected("amqp:internal-error"),                                  false, false, OutboxPublishStatus.Outage,      false },
        { Rejected("amqp:link:message-size-exceeded"),                      false, false, OutboxPublishStatus.Outage,      false },
        { Rejected("amqp:link:message-size-exceeded"),                      false, true,  OutboxPublishStatus.Interrupted, true  },
        { Rejected("amqp:link:message-size-exceeded"),                      true,  true,  OutboxPublishStatus.Rejected,    true  },
        { Rejected("amqp:link:detach-forced"),                              false, true,  OutboxPublishStatus.Interrupted, true  },
        { Rejected("amqp:link:detach-forced"),                              true,  true,  OutboxPublishStatus.Failed,      true  },
        { Rejected("amqp:not-found"),                                       false, true,  OutboxPublishStatus.Outage,      true  },
        { Rejected("amqp:unauthorized-access"),                             true,  true,  OutboxPublishStatus.Outage,      true  },
        { Rejected("amqp:internal-error"),                                  false, true,  OutboxPublishStatus.Outage,      false },
        { Rejected("amqp:connection:forced"),                               false, true,  OutboxPublishStatus.Outage,      false },
        { Rejected("amqp:precondition-failed"),                             false, true,  OutboxPublishStatus.Failed,      false },
        { Rejected(null),                                                   false, true,  OutboxPublishStatus.Failed,      false },
    };

    [Theory, MemberData(nameof(Cases))]
    public void Outcome_IsClassified(PublishOutcome outcome, bool alone, bool open, OutboxPublishStatus status, bool linkDead)
    {
        var result = Amqp10Outcomes.Classify(outcome, alone, open, queueFullRetryDelay: null, out var dead);
        Assert.Equal(status, result.Status);
        Assert.Equal(linkDead, dead);
    }

    [Fact]
    public void AFullQueue_NamesTheQueueAndTheReason_AndCarriesTheConfiguredDelay()
    {
        var result = Amqp10Outcomes.Classify(Rejected("amqp:resource-limit-exceeded", by: "orders", reason: "maxlen"), false, true, TimeSpan.FromSeconds(30), out _);
        Assert.Equal("Queue 'orders' is full (maxlen).", result.Error);
        Assert.Equal(TimeSpan.FromSeconds(30), result.RetryAfter);
    }

    [Fact]
    public void ALongBrokerDescription_IsCutToTheStoredLength()
    {
        var result = Amqp10Outcomes.Classify(Rejected("amqp:precondition-failed", new string('x', 5000)), false, true, null, out _);
        Assert.Equal(OutboxErrorText.MaxLength, result.Error!.Length);
    }

    [Fact]
    public void Exceptions_AreAnOutageWhenNothingIsOpen_AndTheMessagesOtherwise()
    {
        Assert.Equal(OutboxPublishStatus.Outage, Amqp10Outcomes.Classify(new AmqpNotOpenException("Resource is reconnecting"), open: true).Status);
        Assert.Equal(OutboxPublishStatus.Outage, Amqp10Outcomes.Classify(new InvalidOperationException("x"), open: false).Status);
        Assert.Equal(OutboxPublishStatus.Failed, Amqp10Outcomes.Classify(new InvalidOperationException("x"), open: true).Status);
    }
}
```

- [ ] **Step 2: Run to see them fail**

Run: `dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release --filter "FullyQualifiedName~Amqp10OutcomesTests"`
Expected: build error, `Amqp10Outcomes` does not exist.

- [ ] **Step 3: Implement both `Classify` methods**

Follow the table in the Design section top to bottom. The error text of the generic rows is `"{ErrorCode}: {Description}"`, cut to `OutboxErrorText.MaxLength`; a `Rejected` with no error at all is `Failed("The broker rejected the message.")`. Exceptions use `OutboxErrorText.Describe`.

- [ ] **Step 4: Run the tests**

Expected: all pass.

---

### Task 4: The publisher: links, publish, deadline, disposal

**Files:**
- Create: `Princz.Outbox.Transport.RabbitMqAmqp10/Outbox/BackgroundService/RabbitMqAmqp10OutboxPublisher.cs`
- Create: `Princz.Outbox.Test/TestCases/RabbitMqAmqp10OutboxPublisherTests.cs`

**Interfaces:**
- Consumes: `Amqp10Messages.Create` (Task 2), `Amqp10Outcomes.Classify` (Task 3), the options (Task 1), `OutboxContentTypes`, `IOutboxSerializer.GetContentType`.
- Produces:

```csharp
public sealed class RabbitMqAmqp10OutboxPublisher : IOutboxPublisher, IAsyncDisposable
{
    /// <summary>Opens the link of <c>options.RoutingKey</c>, so a missing exchange fails here and not at the first publish.</summary>
    /// <exception cref="PublisherException">The link could not be opened.</exception>
    public static ValueTask<RabbitMqAmqp10OutboxPublisher> CreateAsync(IConnection connection,
        RabbitMqAmqp10OutboxPublisherOptions options, CancellationToken ct = default);

    // For tests: `send` replaces the call into the client.
    internal static ValueTask<RabbitMqAmqp10OutboxPublisher> CreateAsync(IConnection connection,
        RabbitMqAmqp10OutboxPublisherOptions options, Func<IPublisher, IMessage, Task<PublishResult>> send, CancellationToken ct = default);

    public ValueTask<OutboxPublishResult> PublishAsync(OutboxStoredMessage message, CancellationToken ct = default);
    public ValueTask<OutboxPublishResult> PublishAloneAsync(OutboxStoredMessage message, CancellationToken ct = default);   // Task 5 makes it exclusive
    public ValueTask DisposeAsync();

    /// <summary>For tests: how many sender links are open.</summary>
    internal int LinkCount { get; }
}
```

`IConnection` here is `RabbitMQ.AMQP.Client.IConnection`.

- [ ] **Step 1: Write the failing tests**

Tests against the broker (`RabbitMqAmqp10Fixture`); each declares its own exchange and queues over 0.9.1.

| Test | Arrange | Assert |
|---|---|---|
| `Publish_ToABoundQueue_IsPublished_AndArrives` | direct exchange, one bound queue | `Published`; the body arrives |
| `Publish_ToTheDefaultExchange_GoesStraightToTheQueue` | `Exchange = ""`, `RoutingKey = queue` | `Published`; arrives |
| `Publish_WithNoBinding_IsUnavailable_AndSaysItWasReleased` | routing key bound to nothing | `Unavailable`; `Error` contains "released" |
| `Publish_ToAFullQueue_IsFailed_AndNamesTheQueue` | queue with `x-max-length = 1`, `x-overflow = reject-publish`; publish until one is refused (at most 10) | the refused one is `Failed` with `Error == "Queue '<name>' is full (maxlen)."` |
| `Create_ForAMissingExchange_Throws` | no such exchange | `PublisherException` |
| `Create_WithNoExchangeAndNoRoutingKey_Throws` | both empty | `ArgumentException` |
| `RoutingKeyForType_OpensOneLinkPerKey_AndRoutesByType` | types 1 and 2 map to keys `a` and `b`, type 3 to null | each message lands in its key's queue, type 3 in the default key's; `LinkCount == 3` after all three, and still 3 after sending each type again |
| `Publish_Sixteen_AtOnce_AllArrive` | 16 concurrent `PublishAsync` on one link, 200 messages | all `Published`; 200 distinct `message_id`s arrive |
| `Publish_AfterDispose_IsAnOutage` | dispose, then publish | `Outage`, `Error == "The publisher is disposed."` |
| `Dispose_ClosesTheLinks_AndLeavesTheConnectionOpen` | dispose | `connection.State == State.Open`; `connection.Publishers` is empty |

Tests through the send seam (no outcome ever arrives unless the test lets it):

```csharp
[Fact]
public async Task Publish_WithACanceledToken_SendsNothing()
{
    var sends = 0;
    await using var publisher = await RabbitMqAmqp10OutboxPublisher.CreateAsync(connection, options,
        (link, message) => { Interlocked.Increment(ref sends); return link.PublishAsync(message); });

    await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await publisher.PublishAsync(Message(), new CancellationToken(canceled: true)));
    Assert.Equal(0, sends);
}

[Fact]
public async Task Publish_WhoseOutcomeNeverArrives_EndsAtTheDeadline_AndALateFaultIsObserved()
{
    var held = new TaskCompletionSource<PublishResult>(TaskCreationOptions.RunContinuationsAsynchronously);
    var unobserved = 0;
    EventHandler<UnobservedTaskExceptionEventArgs> handler = (_, _) => Interlocked.Increment(ref unobserved);
    TaskScheduler.UnobservedTaskException += handler;
    try
    {
        await using var publisher = await RabbitMqAmqp10OutboxPublisher.CreateAsync(connection, options, (_, _) => held.Task);
        using var deadline = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await publisher.PublishAsync(Message(), deadline.Token));

        held.SetException(new InvalidOperationException("late"));
        await Task.Delay(100);
        GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
        Assert.Equal(0, unobserved);
    }
    finally { TaskScheduler.UnobservedTaskException -= handler; }
}
```

- [ ] **Step 2: Run to see them fail**

Expected: build error, `RabbitMqAmqp10OutboxPublisher` does not exist.

- [ ] **Step 3: Implement**

State:

```csharp
private sealed class Link
{
    internal IPublisher? Current;                       // null: closed or dead, opened again by the next send
    internal readonly SemaphoreSlim Opening = new(1, 1);
    internal required string RoutingKey { get; init; }
}

private readonly IConnection _connection;
private readonly Func<IPublisher, IMessage, Task<PublishResult>> _send;
private readonly ConcurrentDictionary<string, Link> _links = new(StringComparer.Ordinal);      // by routing key
private readonly ConcurrentDictionary<int, Link> _linksByType = new();                        // resolved once per type id
private static readonly ConcurrentDictionary<int, string> s_typeNames = new();                // the type id as invariant text
private readonly AsyncReaderWriterLock _isolation = new();
private volatile bool _disposed;
```

Opening a link:

```csharp
var builder = _connection.PublisherBuilder();
builder = _exchange.Length == 0 ? builder.Queue(link.RoutingKey)
    : link.RoutingKey.Length == 0 ? builder.Exchange(_exchange)
    : builder.Exchange(_exchange).Key(link.RoutingKey);
link.Current = await builder.BuildAsync(ct);
```

The publish path:

```csharp
public async ValueTask<OutboxPublishResult> PublishAsync(OutboxStoredMessage message, CancellationToken ct = default)
{
    ct.ThrowIfCancellationRequested();                  // the client would send it anyway
    if (_disposed) return Disposed;
    try { await _isolation.EnterReadLockAsync(ct); }
    // Held back until the deadline and never sent.
    catch (OperationCanceledException) { return OutboxPublishResult.NotSent; }
    catch (ObjectDisposedException) { return Disposed; }
    try { return await SendAsync(message, alone: false, ct); }
    finally { _isolation.Release(); }
}

private async ValueTask<OutboxPublishResult> SendAsync(OutboxStoredMessage message, bool alone, CancellationToken ct)
{
    var link = LinkFor(message.TypeId);
    IPublisher sender;
    try { sender = Volatile.Read(ref link.Current) ?? await OpenAsync(link, ct); }
    catch (Exception ex) when (ex is not OperationCanceledException)
    {
        // No message was involved: the exchange is gone or the connection is down.
        return OutboxPublishResult.Outage(OutboxErrorText.Describe(ex));
    }
    Task<PublishResult> pending;
    try { pending = _send(sender, Amqp10Messages.Create(message, ContentTypeOf(message), OutboxContentTypes.ContentEncoding(message.Encoding), TypeName(message.TypeId), _idFormat, DeliverAt(message.TypeId))); }
    catch (Exception ex) { return Amqp10Outcomes.Classify(ex, IsOpen(sender)); }
    PublishResult result;
    try { result = await pending.WaitAsync(ct); }
    catch (OperationCanceledException)
    {
        // The client goes on with the send; its body is already encoded, so nothing of the batch is read after this.
        _ = pending.ContinueWith(static task => _ = task.Exception, CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        throw;
    }
    catch (Exception ex) { return Amqp10Outcomes.Classify(ex, IsOpen(sender)); }
    var outcome = Amqp10Outcomes.Classify(result.Outcome, alone, IsOpen(sender), _queueFullRetryDelay, out var linkDead);
    if (linkDead && Interlocked.CompareExchange(ref link.Current, null, sender) == sender) _ = CloseQuietlyAsync(sender);
    return outcome;
}

private bool IsOpen(IPublisher sender) => _connection.State == State.Open && sender.State == State.Open;
```

Notes for the parts not shown:
- `CreateAsync` validates like the 0.9.1 publisher (`ArgumentNullException` for null arguments, `ArgumentException` when `Exchange` and `RoutingKey` are both empty, `ContentType` not blank when set) and opens the default routing key's link before it returns.
- `OpenAsync` takes `link.Opening`, returns `link.Current` if another caller opened it meanwhile, and otherwise builds a new link.
- `LinkFor`, `TypeName` and `ContentTypeOf` mirror `RoutingKeyFor`, `TypeName` and `ContentTypeOf` of `RabbitMqOutboxPublisher.cs:426-469`.
- `DeliverAt` returns null in this task.
- `Disposed` is `OutboxPublishResult.Outage("The publisher is disposed.")`, as on the 0.9.1 publisher.
- `CloseQuietlyAsync` awaits `sender.CloseAsync()` and swallows every exception: the link is already gone.
- `DisposeAsync` is idempotent: it sets `_disposed`, takes the write lock (so every send in flight has ended), closes every link, releases and disposes the lock. It does not close the connection.
- The async methods use `[AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]`, as the sibling does.
- Check `AsyncReaderWriterLock`'s member names (`EnterReadLockAsync`, `EnterWriteLockAsync`, `Release`) with roscli before use.

- [ ] **Step 4: Run the tests**

Run: `dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release --filter "FullyQualifiedName~RabbitMqAmqp10OutboxPublisherTests"`
Expected: all pass.

---

### Task 5: A dead link, a message alone, a dropped connection

**Files:**
- Modify: `Princz.Outbox.Transport.RabbitMqAmqp10/Outbox/BackgroundService/RabbitMqAmqp10OutboxPublisher.cs` (`PublishAloneAsync`)
- Modify: `Princz.Outbox.Test/TestCases/RabbitMqAmqp10OutboxPublisherTests.cs`

**Interfaces:**
- Consumes: Task 4.
- Produces: `PublishAloneAsync` with the meaning `IOutboxPublisher` gives it: no other send of this publisher runs beside it.

- [ ] **Step 1: Write the failing tests**

```csharp
[Fact]
public async Task PublishAlone_WaitsForSendsInFlight_AndHoldsNewOnesBackUntilItIsDone()
{
    var first = new TaskCompletionSource<PublishResult>(TaskCreationOptions.RunContinuationsAsynchronously);
    var alone = new TaskCompletionSource<PublishResult>(TaskCreationOptions.RunContinuationsAsynchronously);
    var order = new ConcurrentQueue<string>();
    var calls = 0;
    await using var publisher = await RabbitMqAmqp10OutboxPublisher.CreateAsync(connection, options, (link, message) =>
    {
        switch (Interlocked.Increment(ref calls))
        {
            case 1: order.Enqueue("first"); return first.Task;
            case 2: order.Enqueue("alone"); return alone.Task;
            default: order.Enqueue("later"); return Task.FromResult(Accepted(message));
        }
    });

    var firstPublish = publisher.PublishAsync(Message()).AsTask();
    await WaitUntil(() => order.Count == 1);
    var alonePublish = publisher.PublishAloneAsync(Message()).AsTask();
    var laterPublish = publisher.PublishAsync(Message()).AsTask();
    await Task.Delay(200);
    Assert.Equal(["first"], order);                 // the alone one waits for the first, the later one for the alone one

    first.SetResult(Accepted(null!));
    await WaitUntil(() => order.Count == 2);
    Assert.Equal(["first", "alone"], order);
    Assert.False(laterPublish.IsCompleted);

    alone.SetResult(Accepted(null!));
    Assert.Equal(OutboxPublishStatus.Published, (await alonePublish).Status);
    Assert.Equal(OutboxPublishStatus.Published, (await laterPublish).Status);
    Assert.Equal(["first", "alone", "later"], order);
}

[Fact]
public async Task PublishAlone_HeldBackUntilTheDeadline_IsNotSent()
{
    // The first send never completes; PublishAloneAsync with a 200 ms token returns OutboxPublishResult.NotSent and the seam saw one call.
}
```

`Accepted(message)` is `new PublishResult(message, new PublishOutcome(OutcomeState.Accepted, null!, null!))`.

The first test relies on the lock serving callers in arrival order, so a shared request that arrives after a waiting exclusive one waits behind it. If the later publish is let in ahead of the waiting `PublishAloneAsync`, `AsyncReaderWriterLock` is not the right primitive: stop and report.

Against the broker:

| Test | Arrange | Assert |
|---|---|---|
| `AnOversizedMessage_InterruptsItsLink_ThenIsRejectedAlone_AndTheOthersArePublished` | start `PublishAsync` of a 17 MiB message and of 5 small ones together on one routing key | the big one is `Interrupted`; each small one is `Published` or `Interrupted`. Then `PublishAloneAsync(big)` is `Rejected` and its `Error` contains `message-size-exceeded`; `PublishAloneAsync` of each interrupted small one is `Published`; a final plain `PublishAsync(small)` is `Published`; every small body arrived exactly once per successful publish |
| `Publish_WhileTheConnectionIsDown_IsAnOutage_AndWorksAgainAfterRecovery` | a loop publishes every 20 ms; run `rabbitmqctl close_all_connections "test"` through `fixture.ExecAsync` | every result is `Published` or `Outage` (never `Failed`, `Unavailable` or `Interrupted`); at least one `Outage`; within 30 s a publish is `Published` again on the same publisher |
| `Publish_AfterItsExchangeWasDeleted_IsAnOutage` | publish once, delete the exchange over 0.9.1, publish again (retry for up to 5 s until the result changes) | the result is `Outage`. This is a characterization: the broker's answer was not probed. If it is another status, report the outcome's error code and stop; the table in the Design section then needs a row |

- [ ] **Step 2: Run to see them fail**

Expected: the two isolation tests fail (the default `PublishAloneAsync` calls `PublishAsync`, so nothing is held back).

- [ ] **Step 3: Implement `PublishAloneAsync`**

```csharp
/// <summary>Sends one message while nothing else of this publisher sends, on a link no other message can break.</summary>
public async ValueTask<OutboxPublishResult> PublishAloneAsync(OutboxStoredMessage message, CancellationToken ct = default)
{
    ct.ThrowIfCancellationRequested();
    if (_disposed) return Disposed;
    try { await _isolation.EnterWriteLockAsync(ct); }
    catch (OperationCanceledException) { return OutboxPublishResult.NotSent; }
    catch (ObjectDisposedException) { return Disposed; }
    try { return await SendAsync(message, alone: true, ct); }
    finally { _isolation.Release(); }
}
```

Add a `ponytail:` comment like the sibling's (`RabbitMqOutboxPublisher.cs:334-338`): isolation is publisher-wide, so while interrupted messages are republished one after another, throughput is one outcome round trip per message; isolate per link if that shows up.

- [ ] **Step 4: Run the tests**

Run: `dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release --filter "FullyQualifiedName~RabbitMqAmqp10OutboxPublisherTests"`
Expected: all pass.

---

### Task 6: The four options AMQP 1.0 makes possible

**Files:**
- Modify: `RabbitMqAmqp10OutboxPublisherOptions.cs` (XML comments), `RabbitMqAmqp10OutboxPublisher.cs`
- Modify: `Princz.Outbox.Test/TestCases/RabbitMqAmqp10OutboxPublisherTests.cs`, `RabbitMqAmqp10MessageTests.cs`

**Interfaces:**
- Consumes: Tasks 2 to 5.
- Produces: the behaviour of `IdFormat`, `DeliveryDelayForType`, `QueueFullRetryDelay` and `MaxMessageBytes`.

- [ ] **Step 1: Write the failing tests**

| Test | Arrange | Assert |
|---|---|---|
| `IdFormatUuid_ReadOverAmqp10_IsAGuid_AndOverAmqp091_IsUrnUuidText` | `IdFormat = Uuid`, a correlated message | over 1.0: `message.MessageId()` and `message.CorrelationId()` are `Guid`s equal to the stored ones; over 0.9.1: `MessageId == "urn:uuid:" + id.ToString("D")` |
| `DeliveryDelayForType_OnAQuorumQueue_HoldsTheMessageBack` | queue with `x-queue-type = quorum`; `DeliveryDelayForType = id => id == 7 ? TimeSpan.FromSeconds(3) : null`; publish type 7 and type 8 | both `Published`; a `BasicGetAsync` right away returns the type 8 message only; after 4 s the type 7 message is there |
| `DeliveryDelayForType_IsAskedOncePerTypeId` | a counting delegate; publish type 7 three times | the delegate ran once |
| `DeliveryDelayForType_OnAClassicQueue_IsRecorded` | the same on a classic queue | a characterization: assert what the run shows (delivered at once is the expectation) and put that sentence into the option's XML comment and `options.md` |
| `QueueFullRetryDelay_IsTheRetryAfterOfARefusalByAFullQueue` | `QueueFullRetryDelay = 30 s`, the full queue of Task 4 | the refused message's `RetryAfter == TimeSpan.FromSeconds(30)` |
| `MaxMessageBytes_RefusesALargerMessageWithoutSendingIt` | `MaxMessageBytes = 1024`, a 2000-byte message, the send seam counting | `Rejected`; `Error == "The message has 2000 bytes; MaxMessageBytes is 1024."`; the seam saw no call |
| `MaxMessageBytes_Unset_SendsWhateverItIsGiven` | default options, a 2000-byte message | `Published` |

- [ ] **Step 2: Implement**

- `IdFormat`: already passed to `Amqp10Messages.Create`.
- `DeliveryDelayForType`: resolve once per type id into a `ConcurrentDictionary<int, long>` of delay milliseconds (0 for none), as `_linksByType` does for links. `DeliverAt(typeId)` returns `DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + delay` or null. Reject a negative delay with `ArgumentOutOfRangeException` when it is first resolved.
- `QueueFullRetryDelay`: already passed to the classifier.
- `MaxMessageBytes`: checked in `PublishAsync` and `PublishAloneAsync` right after the cancellation check, before the lock.

XML comments for the four options:

```csharp
/// <summary>How the row id and the correlation id are sent. <see cref="RabbitMqAmqp10IdFormat.Text"/> (the default) is the
/// "D" text the AMQP 0.9.1 publisher sends, so every reader sees the same id. <see cref="RabbitMqAmqp10IdFormat.Uuid"/> sends
/// AMQP 1.0 UUIDs: an AMQP 1.0 reader gets a Guid, and an AMQP 0.9.1 reader gets "urn:uuid:" followed by the id.</summary>

/// <summary>A delivery delay per message type id, asked once per type id; null means none. The queue holds the message back
/// until the delay has passed, counted from the publish, not from the enqueue. Needs a quorum queue on RabbitMQ 4.4 or later.</summary>

/// <summary>The retry delay of a message that a full queue refused (overflow reject-publish). Null (the default) uses
/// OutboxOptions.RetryIntervals. It never adds an attempt.</summary>

/// <summary>Messages with more content bytes than this are dead-lettered without being sent. Null (the default) sends
/// everything. A message over the broker's own limit closes its link and interrupts the messages in flight on it, so set
/// this a little below the broker's max_message_size (16 MiB by default).</summary>
```

- [ ] **Step 3: Run the tests**

Run: `dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release --filter "FullyQualifiedName~RabbitMqAmqp10"`
Expected: all pass.

---

### Task 7: Through the dispatcher

**Files:**
- Modify: `Princz.Outbox.Test/TestCases/RabbitMqAmqp10OutboxPublisherTests.cs` (a second class in the file, as `SharedChannelDispatchTests` is in `RabbitMqOutboxPublisherTests.cs:565`)

**Interfaces:**
- Consumes: the publisher; `TestDbTestBase`, `TestDbInDockerFixture` and the dispatcher setup that `SharedChannelDispatchTests` uses.
- Produces: nothing for later tasks.

- [ ] **Step 1: Write the tests**

| Test | Arrange | Assert |
|---|---|---|
| `Dispatch_ThroughTheAmqp10Publisher_CompletesEveryRow_WithItsOwnBytes` | 300 rows with random 1 to 64 KiB bodies in the store of `TestLayout.Current`; a real `OutboxDispatcher` with this publisher | every row completed; every consumed body equals its row's content, matched by `message_id` |
| `Dispatch_WithOneOversizedRow_DeadLettersItAtOnce_AndCompletesTheRest` | 20 rows, one of 17 MiB | 19 completed; the big one is a dead letter after its first attempt (`GetDeadLettersAsync`), with `message-size-exceeded` in its error |
| `Dispatch_WithNoBindingAtAll_SpendsNoRetries` | every row unroutable | no row's `retry_count` rose (a batch in which nothing was confirmed is an outage) |

- [ ] **Step 2: Run them**

Run: `dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release --filter "FullyQualifiedName~Amqp10"`
Expected: all pass. They need no library change; a failure here is a defect in Tasks 3 to 5.

---

### Task 8: Two rows in the publishers lane

**Files:**
- Modify: `benchmarks/Outbox.Comparisons/Outbox.Comparisons.csproj`, `PublisherComparison.cs`, `README.md:52`

**Interfaces:**
- Consumes: the public API only (`RabbitMqAmqp10OutboxPublisher.CreateAsync`, the options). `Outbox.Comparisons` sees no internals, which keeps its rows honest.
- Produces: rows `RabbitMQ.AMQP.Client-confirmed-raw-p16` and `RabbitMQ.AMQP.Client-confirmed-raw-p64`.

- [ ] **Step 1: The rows**

Add the project reference. In `PublisherComparison.Run`, replace the `direct` flag of the row tuple with a kind (`MassTransit`, `Amqp091`, `Amqp10`) and add `(Amqp10, 16, false)` and `(Amqp10, 64, false)`. An AMQP 1.0 row:

```csharp
var settings = ConnectionSettingsBuilder.Create()
    .Uri(new Uri(Environment.GetEnvironmentVariable("OUTBOX_COMPARISON_AMQP") ?? "amqp://compare:compare@localhost:55672/"))
    .ContainerId("outbox-comparisons").Build();
amqp10 = await AmqpConnection.CreateAsync(settings);
amqp10Publisher = await RabbitMqAmqp10OutboxPublisher.CreateAsync(amqp10, new RabbitMqAmqp10OutboxPublisherOptions { RoutingKey = "outbox-publisher-direct" });
```

It publishes to the same queue as the 0.9.1 rows and is read by the same 0.9.1 consumer, so the receiver is identical for both; only the publisher differs. Declare and purge the queue as the 0.9.1 rows do, and dispose the publisher before the connection in the `finally`.

Append to `limitations`: "The RabbitMQ.AMQP.Client rows publish over AMQP 1.0 to the queue the RabbitMQ.Client rows use, read by the same AMQP 0.9.1 consumer; the broker converts each message. They send on one link, the RabbitMQ.Client rows on four channels." Extend `boundary` with "the AMQP 1.0 rows await the broker's outcome per message".

- [ ] **Step 2: The README and the result checker**

Add both rows to the publisher lane's sentence in `benchmarks/Outbox.Comparisons/README.md:52`, and `OUTBOX_COMPARISON_AMQP` already covers them at line 40 (say so there). Then:

Run: `python benchmarks/Outbox.Comparisons/test_compare_results.py`
Expected: OK.

- [ ] **Step 3: Build and smoke-run**

```bash
dotnet build benchmarks/Outbox.Comparisons -c Release -nologo -v q
dotnet run -c Release --project benchmarks/Outbox.Comparisons -- --publishers --samples 1 --iterations 2
```
(against the compose broker or an `outbox-` named one on port 55672). Expected: a line per row including the two new ones, and no assertion failure. Stop it if it runs past a minute.

---

### Task 9: Documentation and the final check

**Files:**
- Modify: `CLAUDE.md` (section "Packages"), `README.md` (sections "Packages" at line 13 and "Direct RabbitMQ publishing" at line 323), `docs/performance/release-notes.md`, `docs/performance/options.md`

- [ ] **Step 1: `CLAUDE.md`**

"The library is nine projects" becomes "ten projects". The transport bullet becomes: "`Princz.Outbox.Transport.RabbitMq`, `Princz.Outbox.Transport.RabbitMqAmqp10` and `Princz.Outbox.Transport.MassTransit`: the three publishers (RabbitMQ over AMQP 0.9.1, RabbitMQ over AMQP 1.0, MassTransit); MassTransit also holds `InboxConsumer<T>`."

- [ ] **Step 2: `README.md`**

A row in the Packages table, and a subsection "Publishing over AMQP 1.0" under "Direct RabbitMQ publishing" that says:
- how to create it: a caller-owned `RabbitMQ.AMQP.Client.IConnection`, `RabbitMqAmqp10OutboxPublisher.CreateAsync`, registered as `IOutboxPublisher`, disposed before the connection. Recovery, queue locality (`Affinity`), OAuth2 token refresh and `IMetricsReporter` are settings of that connection.
- what a reader sees: the table "The message" of this plan, and that an AMQP 0.9.1 reader sees what the 0.9.1 publisher sends.
- what it gives: the broker's reason on every refusal (unroutable, which queue is full), a link per routing key, delayed delivery on RabbitMQ 4.4 quorum queues, and `subject` and application properties that a stream consumer can filter on the server.
- what it costs: it allocates per message, it has no batch path, it needs RabbitMQ 4.0 or later (4.3 for the queue name and reason, 4.4 for delays), and it is not measured.
- which one to choose: "Start with `RabbitMqOutboxPublisher`. Choose this one when you need one of the four things above."

- [ ] **Step 3: Release notes and options**

`docs/performance/release-notes.md`, under `# 1.2.0-preview.2`:

```markdown
- New package, not measured: `Princz.Outbox.Transport.RabbitMqAmqp10`, a tenth package with `RabbitMqAmqp10OutboxPublisher`, a direct RabbitMQ publisher over AMQP 1.0 on `RabbitMQ.AMQP.Client` 1.4.1. It reports the broker's outcome per message: an unroutable message is released (`Unavailable`), a full queue refuses with its name and reason (`Failed`, with `QueueFullRetryDelay` when set), a missing exchange is an `Outage`. It keeps one sender link per routing key, so a target without credit does not hold back the others. An AMQP 0.9.1 reader sees the same properties as from `RabbitMqOutboxPublisher`. Options: `IdFormat` (text or UUID ids), `DeliveryDelayForType` (RabbitMQ 4.4 quorum queues), `QueueFullRetryDelay`, `MaxMessageBytes`. It allocates per message and has no batch path. Measure with the `RabbitMQ.AMQP.Client-confirmed-raw-p16` and `-p64` rows of the publishers lane.
```

`docs/performance/options.md`: a new section "Direct RabbitMQ over AMQP 1.0" after "Direct RabbitMQ binary default and explicit codecs": the four options, each with its default and the sentence "Measurement: none." Add the probe's two numbers from observation 12 as a lead, with the words "one run on a shared VM".

- [ ] **Step 4: Final verification**

```bash
dotnet build Princz.Outbox.sln -c Release -nologo -v q
docker-up
dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release
OUTBOX_TEST_LAYOUT=Split dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release
dotnet build benchmarks/Outbox.Comparisons -c Release -nologo -v q
dotnet build benchmarks/Outbox.Tuning -c Release -nologo -v q
dotnet build benchmarks/Outbox.Gates -c Release -nologo -v q
dotnet build benchmarks/Experiments/e12-split-layout -c Release -nologo -v q
```
Expected: no build error, both test runs green.

**GATE (owner).** The owner runs the publishers lane on a quiet host and decides from the AMQP 1.0 rows against `RabbitMQ.Client-confirmed-raw-p16` and `-p64` whether the package ships, and whether it needs a batch path first.

## Follow-ups that need their own plan

- **A delivery time per message.** `DeliveryDelayForType` is per type. A time per event needs a column on the row, in both layouts and both migration sets.
- **A batch path.** Only if the lane shows the per-message path behind the 0.9.1 batch path by a margin the owner cares about.
- **Fewer allocations.** Driving AMQPNetLite's `SenderLink` directly with reused message objects, if the allocation per message is the reason not to ship.

## What the final report must say

- Which tasks were done, and the result of each test run with its command.
- The three characterizations and what each showed: the deleted exchange (Task 5), the classic queue with a delivery time (Task 6), and where the body is encoded (Task 2, step 1).
- What was not run: the full publishers lane, anything on a quiet host.
- What was not checked: RabbitMQ versions before 4.4, a cluster, TLS, and a queue that is `unavailable` (the classifier row for it is covered by a unit test only).

## Implementation record (2026-11-15)

All nine tasks are implemented. The gate has not been decided: no run on a quiet host exists.

**The design assumption that was wrong.** Observation 5 said a message over the broker's size limit kills its link. It ends the whole session. `RabbitMQ.AMQP.Client` 1.4.1 has one session per connection and replaces it only when the connection reconnects, so after such a message no link can be opened on that connection: the "new link" of the sequence diagram cannot work, and every publish is an `Outage` until the host replaces the connection and the publisher. The same row would end the next session too. The public API of the client gives a publisher on a caller-owned connection no way to get a new session.

What was done about it: `MaxMessageBytes` has a default, `DefaultMaxMessageBytes` (16 MiB less 64 KiB), so a larger row is dead-lettered without being sent. `AnOversizedMessage_WithNoLocalLimit_EndsTheSession_AndEveryLaterPublishOnTheConnectionIsAnOutage` pins the broker and client behaviour. The classifier rows for a link error stay as designed; they are reached by other link errors and through the send seam. Open choices for the owner: let the publisher own its connection (against decision 2), or wait for a client that replaces a dead session.

Other differences from the plan:

- **Twelfth package**, appended after NATS in `PackageBoundaryTests` and `Princz.Outbox/Global.cs`.
- **`TraceParent` is `ReadOnlyMemory<byte>`** on this branch: it is sent as an ASCII string application property, and the section is left out when it is empty.
- **An id that carries no valid date** (any Guid that is not time ordered can) is sent without `creation-time`. The plan's code threw for it, which the publishers lane found.
- **A sender this publisher dropped as dead counts as open** in `IsOpen`, or messages in flight on a dead link come back `Outage`, not `Interrupted`.
- **Disposal** is the lock's graceful `DisposeAsync()`; a send abandoned at its deadline is not waited for.
- `CreateAsync` rejects a negative `MaxMessageBytes` or `QueueFullRetryDelay`; a negative `DeliveryDelayForType` throws on every publish of that type.
- The fixture and the lane connect with `SaslMechanism.Plain`: the client's default is ANONYMOUS.

The three characterizations:

- **Where the body is encoded:** inside the publish call. `AmqpPublisher.PublishAsync` (client 1.4.1) calls `SenderLink.Send` synchronously, and `SenderLink.SendInternal` (AMQPNetLite 2.5.4) encodes as its first statement, before the credit check that queues the delivery. Read from source; a no-credit case was not constructed.
- **A deleted exchange:** the first message afterwards is released (`Unavailable`); every later one is rejected with `amqp:not-found` (`Outage`, link dropped). A new link works once the exchange exists again.
- **A classic queue with a delivery time:** it ignores the delay and delivers the message at once.

**Review fixes (2026-11-15).** An independent review of the whole diff reproduced four defects against a real broker, and one from the client's source. Each has a test that failed first.

- **A link the broker detached was never replaced.** RabbitMQ 4.4 detaches the link of a deleted queue with `amqp:resource-deleted`. Client 1.4.1 goes on reporting the sender open and refuses each later send itself with the link's old error, which the publisher charged as `Failed` until the process restarted. Now `amqp:resource-deleted` counts as a missing target, and a refusal of the client (an error without the exception that an answer of the broker carries) drops the link and is `Interrupted`, or `Unavailable` when the message was sent alone. Test: `Publish_AfterItsQueueWasDeletedAndDeclaredAgain_ChargesNothing_AndWorksAgain`.
- **A missing target of one type was an `Outage`**, so its rows were never charged and stayed at the head of the lane. With `RoutingKeyForType` it is now `Unavailable`; with one target it stays an `Outage`. Test: `RoutingKeyForType_ToAMissingQueue_IsUnavailableForThatType_AndTheOthersArePublished`.
- **Each failed link open left a publisher registered in the connection**, and each message waiting for the link tried the open again. The publisher now closes what the failed open left (found by the id in the failure's text) and keeps a failure for one second. Tests: `ALinkThatCannotBeOpened_LeavesNoPublisherBehindInTheConnection`, `ALinkThatCannotBeOpened_IsNotTriedAgainAtOnce_AndOpensOnceItsQueueExists`. Still open: a publisher whose attach the broker never answered cannot be closed through the client's public surface.
- **A send abandoned at the deadline stayed queued in the client without a bound.** The review's suggestion, to close the link, does not help: AMQPNetLite does not drop queued deliveries when a link without credit is closed (`SenderLink.OnClose`). The publisher now counts abandoned sends per sender and reports an `Outage`, without sending, while 128 are unanswered. Test (through the send seam; no broker alarm was produced here): `SendsAbandonedAtTheDeadline_AreBounded_AndFurtherPublishesAreAnOutageUntilTheirOutcomesArrive`.
- **A sender the client gave up recovering stayed reconnecting for good.** Reproduced: delete the queue, close the connection from the broker, declare the queue again. The publisher now drops a sender that stays not open under an open connection for 30 seconds. Test: `ASenderTheClientGaveUpRecovering_IsReplaced_AndPublishingWorksAgain`.

Still as it was: a deadline that fires while a link is being opened ends the publish with `OperationCanceledException`, where `NotSent` would describe it better. The AMQP 0.9.1 publisher does the same when it replaces a channel.
