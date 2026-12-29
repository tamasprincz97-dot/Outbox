# Outbox Serializers

## Overview
This directory contains the serializers of the core package. `SystemTextJsonOutboxSerializer` stores events as JSON.
`OutboxSerializers` combines a default serializer with serializers for single message types, so that one host can store
different types in different formats and still read rows that were written in an older format.

`SystemTextJsonOutboxSerializer`, `OutboxSerializers` and `OutboxSerializersBuilder` are all public and are in the
namespace `Princz.Outbox`. Register them with `AddSystemTextJsonSerializer` or `AddOutboxSerializers` from
[../Outbox/BackgroundService](../Outbox/BackgroundService/EGM.md). The contracts are in
[Princz.Outbox.Abstractions/Serialization](../../Princz.Outbox.Abstractions/Serialization/EGM.md).

## Interface
- `new SystemTextJsonOutboxSerializer(JsonSerializerOptions jsonSerializerOptions)` creates the JSON serializer.
  [SystemTextJsonOutboxSerializer.cs:SystemTextJsonOutboxSerializer]
-
  `SystemTextJsonOutboxSerializer.CreateSourceGenerated(JsonSerializerOptions options, params JsonSerializerContext[] contexts)`
  creates it with source-generated metadata. [SystemTextJsonOutboxSerializer.cs:CreateSourceGenerated]
- `SystemTextJsonOutboxSerializer.CreateMassTransit(options)` creates one that writes MassTransit 8.5's JSON (camelCase, `decimal` as
  text, every member behind an interface) and makes the writers store MassTransit's correlation id and what a consumed message
  hands on. `CorrelateBy<T>(rule)` replaces the correlation rule of one type.
  [SystemTextJsonOutboxSerializer.cs:CreateMassTransit] [SystemTextJsonOutboxSerializer.cs:CorrelateBy]
  [MassTransitContent.cs:CorrelationOf]
- `new OutboxSerializers(IOutboxSerializer defaultSerializer, Action<OutboxSerializersBuilder> configure)` creates the
  combined serializer. It runs `configure` at once. [OutboxSerializers.cs:OutboxSerializers]
- `OutboxSerializersBuilder.For<T>(IOutboxSerializer serializer)` and
  `For(Type messageType, IOutboxSerializer serializer)` give a type its own serializer.
  [OutboxSerializers.cs:OutboxSerializersBuilder]
- `OutboxSerializers.For(Type messageType)` returns the serializer that writes a type. The match is on the exact type,
  and a type without an entry gets the default. [OutboxSerializers.cs:GetValueOrDefault]
- `OutboxSerializers.Deserialize` and `DeserializeMemory` pick the reader by the format that is stored with the row.
  [OutboxSerializers.cs:Reader]
- `OutboxSerializers.GetContentType(format)` asks the first registered serializer that writes the format, the default
  first, and the default serializer when none does. Publishers use it for formats without a built-in content type.
  [OutboxSerializers.cs:GetContentType]
- Internal: `SystemTextJsonOutboxSerializer.Options` exposes the options to the start-up check of the wire formats.
  [SystemTextJsonOutboxSerializer.cs:Options]
- `TryDecompress` asks each registered serializer and is false when none can undo the encoding.
  [OutboxSerializers.cs:TryDecompress]

## Invariants
- Resolve the serializer of a type with `For` before you write. The `Serialize` methods of `OutboxSerializers` throw
  `InvalidOperationException` for a type that has its own serializer, because its bytes would otherwise be stored under
  the default format. [OutboxSerializers.cs:Plain]
- `OutboxSerializers.Format` is only the format of the default serializer. [OutboxSerializers.cs:Format]
- A read uses the type's own serializer when its format matches the row, and otherwise the first registered serializer
  of that format. When there is none, it throws `InvalidDataException`. [OutboxSerializers.cs:Reader]
- When a reader refuses a row with `InvalidDataException`, the other serializers of the same format are tried, and the
  first refusal is thrown if all refuse. Any other exception is thrown at once. A serializer must therefore use
  `InvalidDataException` to refuse an encoding. [OutboxSerializers.cs:InvalidDataException]
- To move a type to another serializer, keep the old one registered as the default or for some type while rows in its
  format exist. Only registered serializers are asked. [OutboxSerializers.cs:_readers]
- `OutboxSerializers` is the outermost serializer. Wrap the serializer of a type, for example with zstd, and never the
  combined one. A selector inside a selector throws `ArgumentException`.
  [OutboxSerializers.cs:IOutboxSerializerSelector]
- A type can be registered once. A second `For` for it throws `ArgumentException`. [OutboxSerializers.cs:TryAdd]
- The JSON serializer reads only the format `Json` with the encoding `None`, and throws `InvalidDataException` for
  anything else. [SystemTextJsonOutboxSerializer.cs:ThrowInvalidDataException]
- JSON options that are not read-only are copied when the serializer is created, so later changes to them have no
  effect. The constructor throws `InvalidOperationException` when they have no type resolver and reflection is disabled.
  [SystemTextJsonOutboxSerializer.cs:IsReadOnly] [SystemTextJsonOutboxSerializer.cs:InvalidOperationException]
- The buffer-writer overloads must write the same bytes as the array overloads. The writer options therefore copy the
  encoder, indentation, new line and depth settings; extend the copy when a new setting affects the output.
  [SystemTextJsonOutboxSerializer.cs:_writerOptions]
- The JSON writer skips structural validation, so a custom converter that writes malformed JSON is not caught.
  [SystemTextJsonOutboxSerializer.cs:SkipValidation]
- `CreateSourceGenerated` throws `ArgumentException` without a context, and the contexts must contain metadata for
  deserialization. They are asked in the given order, before the resolver of the options. When the options have no
  resolver, reflection handles the types that no context lists, if the application enables it.
  [SystemTextJsonOutboxSerializer.cs:TypeInfoResolverChain]
- A call takes the cached JSON writer out of its thread slot while it uses it, so a converter that calls the serializer
  again gets another writer. [SystemTextJsonOutboxSerializer.cs:Rent]

## Side Effects
- Each thread keeps one `Utf8JsonWriter` in a static slot that all instances share. Threads that alternate between
  instances create a writer at each switch. [SystemTextJsonOutboxSerializer.cs:t_writer]
- The buffer-writer overloads append to the caller's buffer. Bytes already flushed stay there when serialization throws.
  [SystemTextJsonOutboxSerializer.cs:bufferWriter]

## Verification
- Run: `dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release` from the repository root. The test project
  needs Docker, because it uses Testcontainers.
- Run:
  `dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release --filter "FullyQualifiedName~OutboxSerializersTests|FullyQualifiedName~SerializationTests|FullyQualifiedName~SourceGeneratedJsonTests|FullyQualifiedName~SystemTextJsonWriterReuseTests"`
  from the repository root, for the tests that cover this directory.
