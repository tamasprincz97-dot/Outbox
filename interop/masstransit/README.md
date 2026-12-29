# MassTransit 8.5 capture (step 3, part 3.1)

This folder records what a native MassTransit 8.5.12 producer sends on RabbitMQ, and what Princz.Outbox sends today for
the same message. Part 3.3 decides the library's MassTransit content from it
([guide, section 2](../../docs/design/2026-12-28-steps-3-to-8-guide.md#2-step-3-wire-contract)).
It is a solution of its own (`Interop.MassTransit.slnx`). It is not part of `Princz.Outbox.sln` and nothing in it is packed.

## What is here

| Path | What it is |
|---|---|
| `Contracts/` | The message contract. It references `MassTransit.Abstractions` only, not this library. `OrderPlaced` has `string`, `int`, `long`, `decimal`, `double`, `float`, `bool`, `Guid`, nullable values (null and set), an enum, `DateTime`, `DateTimeOffset`, `DateOnly`, `TimeSpan`, an array, a dictionary of `decimal`, a nested object, a property of the interface type `IAddress` and a list of the interface `IOrderLine`. It implements `IOrderPlaced`, whose base `IIntegrationEvent` is marked `[ExcludeFromTopology]`. |
| `Consumer/` | A plain MassTransit consumer that does not reference this library. Three endpoints: `interop-order-placed` (the concrete type), `interop-order-placed-interface` (`IOrderPlaced`) and `interop-order-placed-inbox` (the concrete type behind MassTransit's in-memory inbox). It reads the envelope (System.Text.Json) and raw JSON, and writes one JSON line per message: ids, addresses, sent time, host, headers with their .NET type, and the message as it was read. |
| `consumer-kept/` | The consumer's own built files, kept so that it is never rebuilt: `Interop.Consumer.dll`, `Interop.Contracts.dll`, `.deps.json`, `.runtimeconfig.json`, and their SHA-256 in `SHA256SUMS`. The third-party packages are not kept; `Consumer/packages.lock.json` pins them. |
| `run-consumer.sh` | Checks the hashes, fills the package cache from the lock file (it builds nothing), and runs the kept file. |
| `Capture/` | The native producer, the recorder, and a sender that uses this library's direct RabbitMQ publisher. |
| `capture.sh` | Runs everything against a new RabbitMQ container, twice, and writes `recordings/`. |
| `recordings/` | The result, as text. |

Kept consumer, SHA-256 (also in `consumer-kept/SHA256SUMS`):

| File | SHA-256 |
|---|---|
| `Interop.Consumer.dll` | `63dcb6d6ae410ceae49b0fa90e4d690909732f99d1551f4b052461cff0faa72d` |
| `Interop.Contracts.dll` | `eb472164b04caefe555b7f95fd77cbf6547f73c3ad0317eadc06dd183345105d` |
| `Interop.Consumer.deps.json` | `1475e2ccda057b960ab8a45d8d440200e955e9d785e3561780cc70a6ab122374` |
| `Interop.Consumer.runtimeconfig.json` | `9950d4583cfc9a106857c0d5b8a75b53e8774852b57b80bc3823a74d44a4d87f` |

Its dependencies (from the lock file): MassTransit, MassTransit.Abstractions and MassTransit.RabbitMQ 8.5.12, RabbitMQ.Client
7.2.2, Microsoft.Extensions.DependencyInjection 10.0.0. Runtime: .NET 10. Endpoint settings are MassTransit's defaults: durable
classic queues, fanout exchanges, publisher confirms on. The broker topology after a run is in `recordings/*/topology.txt`.
The capture tool runs the native producer with RabbitMQ.Client 7.3.1, because it also references this library; a producer with
MassTransit alone would get 7.2.2.

## What was recorded

For each virtual host (the default one, `recordings/default`, and `interop`, `recordings/interop`):

- `topology-producer.txt`: the type exchanges and the bindings between them that the native producer declares before any
  consumer has run. MassTransit declares them at the first publish of a type, so the capture publishes one message of each
  type first (`declare`), which the recorder ignores.
- `native-stj.txt`, `native-newtonsoft.txt`, `native-raw.txt`: the native producer with each serializer, three cases each:
  `Publish(order)`, `Publish<IOrderPlaced>(order)`, and `Publish(order)` with one header of each supported value type
  (`string`, `long`, `double`, `bool`, `Guid`, `DateTimeOffset`).
- `library.txt`: what this library sends today through `RabbitMqOutboxPublisher` with
  `OutboxWireFormats.MassTransit<OrderPlaced>(...)`: `Publish()` (envelope), `Publish().RawJson()`, and
  `Publish().EntityName("Interop.Contracts:IOrderPlaced").Urns("urn:message:Interop.Contracts:IOrderPlaced")`, the way the
  guide describes for a team that published through an interface. The content is the library's `SystemTextJsonOutboxSerializer`
  with `JsonSerializerDefaults.Web`, as in the samples. Two more cases, `native-content-envelope` and `native-content-raw-json`,
  use `SystemTextJsonOutboxSerializer.CreateMassTransit()` and `NativeContent(...)`, with the correlation id and the headers of
  `publish-headers`. The capture sets both on the row itself; the tests of the library cover the way into the row.
- `topology.txt`: all exchanges, bindings and queues at the end, with the number of waiting messages.

Each case shows, as received from a queue bound to the type exchanges: exchange, routing key, every AMQP property that is
set, every header with its AMQP field type (as RabbitMQ.Client 7 decodes it), the body exactly as sent and indented. After
the cases comes what the kept consumer received on each of its endpoints.

Values that change from run to run are marked: GUIDs other than the fixed ones of the contract become `<id-1>`, `<id-2>` and
so on, numbered by first appearance in the file, so that one id used twice keeps one mark. Times and AMQP timestamps within
a day of the run become `<now>`. Also marked: the broker's address (`<broker>`), the machine name, process id, runtime and
operating system versions that MassTransit sends about the host, the random part of a bus endpoint name, consumer tags,
and the delivery tag that the consumer sees. A sent time that the consumer shows wrongly is marked too, see the table.

## How to repeat it

```bash
cd interop/masstransit
./capture.sh
```

It needs docker and the .NET 10 runtime (the SDK builds `Capture/`). The script builds the capture tool, starts a container
from `rabbitmq:4.4-alpine` (`RABBITMQ_IMAGE` changes it), runs the capture once on the empty broker and once more on the same
broker, now used (its exchanges, queues and bindings exist, and the `declare` messages of the second run wait in the queues
until the consumer starts), compares the two runs with `diff -r`, and writes `recordings/` only when they are equal. It
removes the container at the end. The run of 2026-12-29 on RabbitMQ 4.4.1 gave equal results on both brokers.
`Interop.Capture selfcheck` checks the marking of changing values.

To run the kept consumer alone: `./run-consumer.sh <host> <port> <virtual-host> <user> <password> <output.jsonl>`.

## Differences between the native output and what this library sends

### With MassTransit's own content

What the kept consumer reads from `publish-headers` (native) and from the two `native-content` cases, compared field by field on all
three endpoints and with all three native serializers. Everything that is not in this table is equal: ids, addresses, type list,
body and headers with their .NET types. It read all 13 messages of the library.

| Item | Native | Library | Why it stays |
|---|---|---|---|
| Message id | a `NewId` | the outside id, else the row id (a UUIDv7) | the row id orders the outbox |
| Conversation id of a message that starts one | a new id | the message id | the same at every attempt, and nothing to store |
| Source address | the bus's own temporary endpoint | the name that `NativeContent` gets | the dispatcher sends, not the producer's bus |
| `Host` | machine, process and versions of the producer | an object whose fields are null | it would name the dispatcher and cost about 220 bytes in each message |
| Raw JSON: a `DateTimeOffset` header | an AMQP timestamp in whole seconds | text with the offset and the milliseconds | the text keeps the whole value |
| Raw JSON: `x-dotnet-pub-seq-no` | set by RabbitMQ.Client | not set | the library tracks confirmations itself |
| Raw JSON: `SentTime` | near the send time | null or far off | MassTransit reads it from the message id, which works only for a `NewId` |

On the wire, but not seen by the consumer, rows 5, 6, 8 and 27 of the next table stay too, and the fields that are null in a native
envelope are left out.

### Without it, the default

"Native" is MassTransit 8.5.12 with the serializer named. "Library" is `RabbitMqOutboxPublisher` with the MassTransit wire
formats, envelope (E) or raw JSON (R). All rows were run, except where the row says read. The kept consumer read every
message of both producers without an error, and no error queue was created.

| # | Item | Native | Library by default | What the kept consumer sees |
|---|---|---|---|---|
| 1 | Exchange and routing key of `Publish(order)` | `Interop.Contracts:OrderPlaced`, `""` | the same | the same |
| 2 | `content-type`, `delivery-mode` | `application/vnd.masstransit+json` (STJ and Newtonsoft) or `application/json` (raw); 2 | the same | the same |
| 3 | AMQP `message-id` | a MassTransit `NewId` | the row id, a UUIDv7 | the id that was sent |
| 4 | AMQP `correlation-id` | the contract's `CorrelationId` | not set: the row has no stored correlation id, because `OrderPlaced` does not implement `IOutboxCorrelated` | `CorrelationId` null with the library |
| 5 | AMQP `timestamp` | not set | the time of the row id, in seconds | nothing |
| 6 | AMQP `type` | not set | the library's type id (`9001`) | nothing |
| 7 | Header `x-dotnet-pub-seq-no` (long) | set by RabbitMQ.Client, the channel's publish number | not set: the library tracks confirms itself | a raw JSON consumer copies it into its headers |
| 8 | Envelope text | indented over many lines | compact | nothing |
| 9 | Envelope fields | `messageId`, `requestId`, `correlationId`, `conversationId`, `initiatorId`, `sourceAddress`, `destinationAddress`, `responseAddress`, `faultAddress`, `messageType`, `message`, `expirationTime`, `sentTime`, `headers`, `host`. STJ writes the empty ones as null, Newtonsoft leaves them out. | E: `messageId`, `correlationId` (only when stored), `messageType`, `message`, `sentTime` | with the library: `ConversationId`, `SourceAddress`, `DestinationAddress` null; `Host` is an object whose fields are all null and whose process id is 0 |
| 10 | Conversation id | a new id, different from the message id | none | null |
| 11 | `sentTime` | the time of the publish | E: the time of the row id | near the send time in both |
| 12 | Type list of `Publish(order)` | `OrderPlaced`, `IOrderPlaced`, `IIntegrationEvent`: the base marked `[ExcludeFromTopology]` stays in the list | the same | the same |
| 13 | `Publish<IOrderPlaced>(order)` | to `Interop.Contracts:IOrderPlaced`; type list `IOrderPlaced`, `IIntegrationEvent`; the body still holds every member of the concrete object | with `EntityName` and `Urns` as the guide says: the same exchange, type list `IOrderPlaced` only | only the interface consumer gets it, from both. The guide's sentence "only the interface is in its type list" is not exact: its base interface is there too. |
| 14 | `decimal` in the body | text: `"1234.50"`, also nested (`lines[].price`) and as dictionary values (`taxes`); with all three serializers, Newtonsoft and raw included | a number: `1234.50` | `1234.50` from both |
| 15 | Integers, `long` above 2^53, `double`, `float`, enum | numbers (`9007199254740993`, `2.75`, `0.1`, `2`) | the same | the same |
| 16 | Dates and times | `DateTime` `"2020-01-02T03:04:05.1234567Z"`, `DateTimeOffset` `"2020-01-03T10:00:00+02:00"`, `DateOnly` `"2020-01-04"`, `TimeSpan` `"01:30:00"` | the same | the same |
| 17 | Letters outside ASCII | written as they are (`"Kovács"`) | escaped (`"Kov\u00E1cs"`), the default of System.Text.Json | the same text |
| 18 | Null members | written (STJ, raw); left out (Newtonsoft) | written | the same |
| 19 | Property of an interface type, also in a list | every member of the object (`street`, `quantity`, `price`) | only the members of the interface (`city`, `sku`) | the same, because the consumer reads through the interface. Another reader of the queue loses the other members. |
| 20 | Property names | camelCase | camelCase (`JsonSerializerDefaults.Web`) | the same |
| 21 | Custom headers in the envelope | `headers` object with JSON types: `"x-text"`, `42`, `1.5`, `true`, the GUID as text, the `DateTimeOffset` as `"2020-01-02T03:04:05.678+02:00"` | no way to set them | from the envelope: `String`, `Int64`, `Double`, `Boolean`, GUID and time as `String` |
| 22 | Custom headers on the broker | `string` and `Guid` as long strings, `long` as long, `double` as double, `bool` as the long string `"True"`, `DateTimeOffset` as an AMQP timestamp in whole seconds (the offset and the milliseconds are lost) | no way to set them | raw JSON: these AMQP values, the time as `AmqpTimestamp`, `bool` as `String` "True" |
| 23 | Raw JSON broker headers | `MessageId`, `CorrelationId`, `ConversationId`, `MT-MessageType`, `MT-Source-Address`, `MT-Host-Info` (JSON with machine, process, versions) | R: `MT-MessageType` only, and `MT-Activity-Id` when a trace parent is stored (read) | with the library: `CorrelationId`, `ConversationId`, `SourceAddress` null and `Host` null |
| 24 | Sent time of a raw JSON message | no sent time on the wire; the consumer shows the time of the publish, which matches the time inside a `NewId` | R: no sent time on the wire; the AMQP timestamp is not used | with the library: null or a time far off (one run showed the year 7401), changing with the message id. It looks like the time is read from the message id, which works for a `NewId` and not for a UUIDv7. |
| 25 | Raw JSON body | indented, `decimal` as text | compact, `decimal` as number | the same values |
| 26 | Headers that a raw JSON consumer sees besides those sent | `RabbitMQ-ExchangeName`, `RabbitMQ-DeliveryTag` (an unsigned 64-bit number), `RabbitMQ-ConsumerTag` | the same | relevant to the filter for copied headers in 3.3 |
| 27 | Topology of the producer | declares a durable fanout exchange for each published type and for each of its interfaces that is not excluded, and binds `OrderPlaced` to `IOrderPlaced`. No exchange for `IIntegrationEvent`. | declares nothing (read in `RabbitMqOutboxPublisher`; this capture runs the library after the native producer, so the exchanges already existed) | the consumer's own bindings go from the type exchanges to its endpoint exchanges. Whether a broker without the native producer lacks the binding from `OrderPlaced` to `IOrderPlaced`, so that an interface consumer gets nothing from `Publish(order)`, was not run here (Q16 describes that run). |
| 28 | Virtual host | addresses carry it as a path: `rabbitmq://<broker>/interop/...`, and nothing for the default host | E has no addresses | the destination address of a raw JSON message is the consumer's queue, with the virtual host, for both |

Not covered by this capture: a trace parent (`MT-Activity-Id`, `traceparent`), because no activity listener ran; a publish
inside a consumer (conversation and initiator id, copied headers), which `InboxConversationTests` compares with a native consumer;
MassTransit's bus publisher of this library
(`MassTransitOutboxPublisher`), which publishes through MassTransit itself. By reading its code, its output is the native one
except the message id (the row id), the correlation id (only when stored) and the host block, which names the dispatcher.
