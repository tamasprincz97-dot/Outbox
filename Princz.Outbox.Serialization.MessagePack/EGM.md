# Princz.Outbox.Serialization.MessagePack

## Overview
This optional package stores outbox events as uncompressed MessagePack by default. Readers need a compatible resolver
and schema. LZ4 compression and .NET native formatters are separate options. A legacy serializer can read other formats,
so an application can switch to MessagePack while older rows are still pending.

There are two ways to set it up. `AddRabbitMqOutboxSerializer` suits the direct RabbitMQ publisher: it accepts public
classes without attributes and reads existing JSON rows. `AddMessagePackOutboxSerializer` uses MessagePack's standard
options and has no legacy serializer unless one is given. Usage and the choice of resolver are described in
[README.md](./README.md).

Project facts, from `Princz.Outbox.Serialization.MessagePack.csproj`:
- The target framework is `net10.0` and the package version is 0.2.0.
- The only package dependency is `MessagePack`. Its version is set in `Directory.Packages.props` at the repository root.
- The only project dependency is [Princz.Outbox](../Princz.Outbox/EGM.md).

## Interface
Public types:
- `MessagePackOutboxSerializer` is sealed and implements `IOutboxSerializer`. Its constructor takes `useLz4` (default false),
  `legacySerializer`, `options`, `lz4MinBytes` (default 1024) and `resolver`.
  [MessagePackOutboxSerializer.cs:MessagePackOutboxSerializer]
- `CreateRabbitMqDefault` takes the same parameters. Without options it uses the contractless resolver and a scratch pool of
  its own. Without a legacy serializer it reads JSON rows with the web defaults of `System.Text.Json`.
  [MessagePackOutboxSerializer.cs:CreateRabbitMqDefault]
- `MessagePackOutboxResolver` selects how `Guid`, `decimal` and `DateTime` are written. `Standard` rows have the format
  `MessagePack`, and `Native` rows have the format `MessagePackNative`.
  [MessagePackOutboxSerializer.cs:MessagePackOutboxResolver]
- `ContentType` is the constant `OutboxContentTypes.MessagePack`, whose value is `application/x-msgpack`. It does not apply
  to `Native` rows, for which `GetContentType` returns `application/x-msgpack-native`.
  [MessagePackOutboxSerializer.cs:ContentType]
- The `Serialize` overloads return a new byte array or write to the caller's `IBufferWriter<byte>`, and report the encoding
  they applied. [MessagePackOutboxSerializer.cs:Serialize]
- `DeserializeMemory` reads stored content without copying it first. `Deserialize` copies the span to an array and then calls
  it. [MessagePackOutboxSerializer.cs:DeserializeMemory]
- `GetContentType` maps the known formats, then asks the legacy serializer, and then returns the octet-stream type.
  [MessagePackOutboxSerializer.cs:GetContentType]
- `MessagePackOutboxServiceCollectionExtensions.AddRabbitMqOutboxSerializer` registers the result of `CreateRabbitMqDefault`.
  [MessagePackOutboxSerializer.cs:AddRabbitMqOutboxSerializer]
- `MessagePackOutboxServiceCollectionExtensions.AddMessagePackOutboxSerializer` registers a serializer built with the public
  constructor. [MessagePackOutboxSerializer.cs:AddMessagePackOutboxSerializer]

Internal types:
- `RawBody` and `RawBodyFormatter`, nested in the serializer, pass bytes that are already serialized to the LZ4 step.
  [MessagePackOutboxSerializer.cs:RawBodyFormatter]
- `TryDecompress` undoes the LZ4 block array and returns a copy. [MessagePackOutboxSerializer.cs:TryDecompress]

## Invariants
- Only one unkeyed `IOutboxSerializer` may be registered. Both registration methods throw `InvalidOperationException` when
  one already exists, also on a repeated call. Keyed registrations do not count.
  [MessagePackOutboxSerializer.cs:AddSerializer]
- The serializer registered with `AddRabbitMqOutboxSerializer` should also be passed to the RabbitMQ publisher options. This
  is documented and not enforced. [MessagePackOutboxSerializer.cs:AddRabbitMqOutboxSerializer]
- MessagePack's security settings for untrusted data must always be applied, also to options that the caller supplies.
  [MessagePackOutboxSerializer.cs:UntrustedData]
- One instance must read both MessagePack formats, whichever of them it writes. [MessagePackOutboxSerializer.cs:_otherPlain]
- MessagePack content may have only the encoding `None` or `MessagePackLz4BlockArray`. Any other encoding throws
  `InvalidDataException`. [MessagePackOutboxSerializer.cs:ThrowInvalidData]
- Content of any other format goes to the legacy serializer, and throws `InvalidDataException` when there is none.
  [MessagePackOutboxSerializer.cs:_legacy]
- Rows that were written with custom JSON settings need the original serializer as `legacySerializer`. This is documented and
  not enforced. [MessagePackOutboxSerializer.cs:CreateRabbitMqDefault]
- LZ4 is applied only when `useLz4` is true and the plain body has at least `lz4MinBytes` bytes.
  [MessagePackOutboxSerializer.cs:_lz4MinBytes]
- `lz4MinBytes` must not be negative, even when `useLz4` is false. [MessagePackOutboxSerializer.cs:ThrowIfNegative]
- The compression setting of supplied options has no effect, because the serializer sets its own.
  [MessagePackOutboxSerializer.cs:WithCompression]
- Readers must use the format and the encoding stored with the row. The serializer does not inspect the body to find them.
  [MessagePackOutboxSerializer.cs:content_encoding]
- `Native` content holds .NET memory layouts, so only a .NET reader on a little-endian machine can decode it. This is
  documented and not enforced. [MessagePackOutboxSerializer.cs:Native]
- The parameter names of the generic `Serialize` overloads (`payload` and `writer`) must not be renamed to those of the
  interface, because callers may use named arguments. [MessagePackOutboxSerializer.cs:CA1725]
- The array overloads must copy their result out of the scratch buffer, because the next call on the thread reuses it.
  [MessagePackOutboxSerializer.cs:WrittenSpan]

## Side Effects
- Each thread keeps up to two scratch buffers. A buffer with a capacity above 1 MiB is dropped after use.
  [MessagePackOutboxSerializer.cs:RetainedScratchBytes]
- The RabbitMQ default uses one pool for the whole process. It is sized at twice the processor count and takes its memory
  from the shared array pool. [MessagePackOutboxSerializer.cs:RabbitMqDefaults]
- Registration builds the serializer at once and adds it as a singleton. [MessagePackOutboxSerializer.cs:AddSingleton]
- The buffer overloads of `Serialize` write to the caller's buffer writer. [MessagePackOutboxSerializer.cs:WriteBody]

## Verification
The library has one test project, and it needs Docker (Testcontainers). Run from the repository root:
- Run: `dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release`
- Serializer tests only:
  `dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release --filter "FullyQualifiedName~MessagePackOutboxTests|FullyQualifiedName~PayloadFormatTests|FullyQualifiedName~SerializerAllocationTests"`
