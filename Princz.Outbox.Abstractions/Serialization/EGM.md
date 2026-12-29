# Serialization Contracts

## Overview
This directory defines how an event becomes the bytes of an outbox row and how those bytes are described. A serializer
writes the content and names its format and encoding. Both values are stored with the row, so readers and publishers
never have to inspect the bytes.

The directory also maps formats and encodings to the AMQP `content-type` and `content-encoding` values, and lets one
host use different serializers for different message types. All types are public and are in the namespace
`Princz.Outbox`. The JSON serializer and the per-type selector are in
[Princz.Outbox/Serialization](../../Princz.Outbox/Serialization/EGM.md); MessagePack, MemoryPack and zstd serializers
are in packages of their own.

## Interface
- `IOutboxSerializer.Format` is the `OutboxContentFormat` that is stored with every row this serializer writes.
  [IOutboxSerializer.cs:Format]
- `IOutboxSerializer.Serialize` has four overloads: generic, or with an `object` and a `Type`, and each returns the
  bytes or appends them to an `IBufferWriter<byte>`. Only the overload with `object`, `Type` and a buffer writer has a
  default body, which copies the result of the array overload. [IOutboxSerializer.cs:Serialize]
-
  `IOutboxSerializer.Deserialize(ReadOnlySpan<byte> data, Type type, OutboxContentFormat format, OutboxContentEncoding encoding)`
  reads stored content. [IOutboxSerializer.cs:Deserialize]
- `IOutboxSerializer.DeserializeMemory` takes a `ReadOnlyMemory<byte>` instead. Its default body calls `Deserialize`; a
  serializer that can read memory overrides it to avoid a copy. [IOutboxSerializer.cs:DeserializeMemory]
- `IOutboxSerializer.GetContentType(OutboxContentFormat format)` returns the content type for a stored row, and by
  default falls back to `application/octet-stream`. [IOutboxSerializer.cs:GetContentType]
- `IOutboxSerializerSelector.For(Type messageType)` picks the serializer for a message type.
  [IOutboxSerializerSelector.cs:IOutboxSerializerSelector]
- The extension method `OutboxSerializerSelection.For(this IOutboxSerializer serializer, Type messageType)` is the call
  for writers. It returns the selector's choice, or the serializer itself when it is not a selector.
  [IOutboxSerializerSelector.cs:OutboxSerializerSelection]
- `OutboxContentFormat` has the values `Json` = 1, `MessagePack` = 2, `MemoryPack` = 3, `Raw` = 4 and
  `MessagePackNative` = 5. [OutboxContentFormat.cs:OutboxContentFormat]
- `OutboxContentEncoding` has the values `None` = 0, `MessagePackLz4BlockArray` = 1 and `ZstdDictionary` = 2.
  [OutboxContentFormat.cs:OutboxContentEncoding]
- `OutboxSerializedContent(byte[] Content, OutboxContentEncoding Encoding)` is the result of the array overloads.
  [OutboxContentFormat.cs:OutboxSerializedContent]
- `OutboxContentTypes` holds the header constants and the mappings `ContentType`, `ContentEncoding`, `TryGetFormat` and
  `TryGetEncoding`. The two `TryGet` methods are for a consumer that reads the headers of a message sent by a direct
  publisher. [OutboxContentFormat.cs:OutboxContentTypes]
- `TryDecompress(data, encoding, out plain)` gives the content before compression, for the comparison of the one-line call. The
  default knows only `None`; a serializer that compresses overrides it. [IOutboxSerializer.cs:TryDecompress]

## Invariants
- The numeric values of both enums are stored in rows. Never renumber them, or existing rows are read in the wrong
  format. [OutboxContentFormat.cs:renumber]
- Every writer stores a format explicitly, because the column has no default and zero is not a format.
  [OutboxContentFormat.cs:OutboxContentFormat]
- A custom serializer uses a format value of 1000 or above and maps its own content type in `GetContentType`.
  [OutboxContentFormat.cs:GetContentType]
- `Format` is constant for a serializer instance. [IOutboxSerializer.cs:Format]
- The input of `DeserializeMemory` may be pooled and is valid only during the call. The returned object must not keep a
  reference to it. [IOutboxSerializer.cs:DeserializeMemory]
- One serializer instance can be shared by concurrent units of work and publishes, so an implementation must be
  thread-safe.
  [Princz.Outbox.Persistence.Npgsql/Outbox/UnitOfWork/Npgsql/NpgsqlOutboxUnitOfWorkProvider.cs:IOutboxSerializer]
- `Deserialize` throws `InvalidDataException` when the serializer cannot read the given format or encoding.
  `OutboxSerializers` in Princz.Outbox depends on this exception to try the next serializer of the same format.
  [IOutboxSerializer.cs:InvalidDataException]
- The buffer-writer overload for a runtime type writes the same bytes as the array overload. An implementation that
  overrides the default must keep this. [IOutboxSerializer.cs:bufferWriter]
- A buffer-writer overload appends to the writer and returns the encoding it applied, which the caller must store with
  the row. [IOutboxSerializer.cs:OutboxContentEncoding]
- `IOutboxSerializerSelector.For` returns the same answer for the same type for the selector's lifetime.
  [IOutboxSerializerSelector.cs:For]
- A writer must resolve the serializer with `OutboxSerializerSelection.For` before it serializes, and store the `Format`
  of the serializer that it got. [IOutboxSerializerSelector.cs:OutboxSerializerSelection]
- `OutboxSerializerSelection.For` resolves one level only. It does not check whether the selector's answer is itself a
  selector. [IOutboxSerializerSelector.cs:selector]
- `TryGetFormat` compares the content type exactly. A value with parameters, such as a charset, and a custom format
  return false. [OutboxContentFormat.cs:TryGetFormat]
- `TryGetEncoding` returns true with `None` for a missing or empty value, and false with `None` for an unknown one.
  Check the return value, not only the output. [OutboxContentFormat.cs:TryGetEncoding]
- `ContentEncoding` returns null for `None` and also for an undeclared value, so it does not reveal an unknown encoding.
  The dispatcher refuses such a row before it reaches a publisher. The numbers have no range for encodings of an application.
  [OutboxContentFormat.cs:ContentEncoding]
- `MessagePackNative` can be read only by .NET on little-endian machines. `MessagePack` is written without the library's
  native formatters, with the resolver of the serializer's options: `StandardResolver` by default, and
  `ContractlessStandardResolver` in the RabbitMQ default. A reader needs a compatible resolver.
  [OutboxContentFormat.cs:MessagePackNative]
  [Princz.Outbox.Serialization.MessagePack/MessagePackOutboxSerializer.cs:ContractlessStandardResolver]

## Side Effects
- None

## Verification
- Run: `dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release` from the repository root. The test project
  needs Docker, because it uses Testcontainers.
- Run:
  `dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release --filter "FullyQualifiedName~SerializationTests|FullyQualifiedName~PayloadFormatTests|FullyQualifiedName~OutboxSerializersTests"`
  from the repository root, for the tests that cover this directory.
