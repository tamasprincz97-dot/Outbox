# Princz.Outbox.Serialization.MemoryPack

## Overview
This optional package stores outbox events in the MemoryPack format. `MemoryPackOutboxSerializer` connects the outbox's
`IOutboxSerializer` contract to the MemoryPack library and adds no compression. Compression is available by wrapping it with
[Princz.Outbox.Compression.Zstd](../Princz.Outbox.Compression.Zstd/EGM.md). A usage example is in [README.md](./README.md).

Project facts, from `Princz.Outbox.Serialization.MemoryPack.csproj`:
- The target framework is `net10.0` and the package version is 0.2.0.
- The package dependencies are `MemoryPack`, `Microsoft.Extensions.DependencyInjection.Abstractions` and
  `CommunityToolkit.Diagnostics`. Their versions are set in `Directory.Packages.props` at the repository root.
- The only project dependency is [Princz.Outbox.Abstractions](../Princz.Outbox.Abstractions/EGM.md).

## Interface
All types in this directory are public.
- `MemoryPackOutboxSerializer` is sealed, has a parameterless constructor and implements `IOutboxSerializer`.
  [MemoryPackOutboxSerializer.cs:MemoryPackOutboxSerializer]
- `ContentType` is the constant `OutboxContentTypes.MemoryPack`, whose value is `application/x-memorypack`.
  [MemoryPackOutboxSerializer.cs:ContentType]
- `Format` is always `OutboxContentFormat.MemoryPack`. [MemoryPackOutboxSerializer.cs:Format]
- The `Serialize` overloads take a typed payload, or an object with its runtime type. They return a new byte array or write
  straight to the caller's `IBufferWriter<byte>`. [MemoryPackOutboxSerializer.cs:Serialize]
- `Deserialize` reads one stored payload into the given type. [MemoryPackOutboxSerializer.cs:Deserialize]
- `GetContentType` and `DeserializeMemory` are not overridden, so the default implementations of the interface apply.
  [MemoryPackOutboxSerializer.cs:IOutboxSerializer]
- `MemoryPackOutboxServiceCollectionExtensions.AddMemoryPackSerializer` registers the serializer as a singleton and returns
  the same service collection. [MemoryPackOutboxServiceCollectionExtensions.cs:AddMemoryPackSerializer]

## Invariants
- `Deserialize` accepts only content with the format `MemoryPack` and the encoding `None`. Anything else throws
  `InvalidDataException`, so this serializer cannot read rows of another format.
  [MemoryPackOutboxSerializer.cs:ThrowInvalidDataException]
- Every `Serialize` overload must report the encoding `None`, because the content is never compressed.
  [MemoryPackOutboxSerializer.cs:OutboxContentEncoding]
- Event types need MemoryPack's generated contracts (`[MemoryPackable]` on a partial type). The package description and the
  README say so, and this project does not check it. [Princz.Outbox.Serialization.MemoryPack.csproj:Description]
- `AddMemoryPackSerializer` throws `InvalidOperationException` when another unkeyed `IOutboxSerializer` is registered,
  because the outbox resolves only one. Use `AddOutboxSerializers` from `Princz.Outbox` to give a type its own serializer.
  [MemoryPackOutboxServiceCollectionExtensions.cs:AddOutboxSerializers]
- The conflict check compares the implementation type. A factory or instance registration therefore also throws, even when it
  supplies a `MemoryPackOutboxSerializer`. [MemoryPackOutboxServiceCollectionExtensions.cs:ImplementationType]
- Keyed registrations are ignored by the conflict check.
  [MemoryPackOutboxServiceCollectionExtensions.cs:IsKeyedService]
- Calling `AddMemoryPackSerializer` a second time must change nothing.
  [MemoryPackOutboxServiceCollectionExtensions.cs:TryAddSingleton]

## Side Effects
- `AddMemoryPackSerializer` adds one singleton `IOutboxSerializer` to the service collection.
  [MemoryPackOutboxServiceCollectionExtensions.cs:TryAddSingleton]
- The buffer overloads of `Serialize` write to the caller's buffer writer. [MemoryPackOutboxSerializer.cs:bufferWriter]

## Verification
The library has one test project, and it needs Docker (Testcontainers). Run from the repository root:
- Run: `dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release`
- Serializer tests only:
  `dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release --filter "FullyQualifiedName~.SerializationTests|FullyQualifiedName~PayloadFormatTests|FullyQualifiedName~MessagePackOutboxTests"`
