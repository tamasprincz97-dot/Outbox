# Princz.Outbox.Compression.Zstd

## Overview
This optional package compresses outbox payloads with Zstandard and a trained dictionary. `ZstdDictionaryOutboxSerializer`
wraps another serializer, such as MemoryPack or MessagePack, and compresses the plain bytes that the inner serializer writes.
A row keeps the content format of the inner serializer and stores `OutboxContentEncoding.ZstdDictionary` as its encoding.

Each zstd frame header carries the id of the dictionary that compressed it. Writes use the current dictionary, and reads pick
the dictionary by that id, so dictionaries can be rotated while old rows are still pending. Training, rotation and consumer
setup are described in [README.md](./README.md).

Project facts, from `Princz.Outbox.Compression.Zstd.csproj`:
- The target framework is `net10.0`, the package version is 0.2.0, and unsafe blocks are allowed.
- The package dependencies are `ZstdSharp.Port`, `Microsoft.Extensions.ObjectPool`,
  `Microsoft.Extensions.DependencyInjection.Abstractions` and `CommunityToolkit.Diagnostics`. Their versions are set in
  `Directory.Packages.props` at the repository root.
- The only project dependency is [Princz.Outbox.Abstractions](../Princz.Outbox.Abstractions/EGM.md). The usual inner
  serializers are in [Princz.Outbox.Serialization.MemoryPack](../Princz.Outbox.Serialization.MemoryPack/EGM.md) and
  [Princz.Outbox.Serialization.MessagePack](../Princz.Outbox.Serialization.MessagePack/EGM.md), which this project does not
  reference.

## Interface
All of these types are public. The directory has no internal types, only a private nested one.
- `ZstdDictionaryOutboxSerializer` is sealed and implements `IOutboxSerializer`. Its constructor takes the inner serializer,
  the current dictionary, optional previous dictionaries and the limit on decompressed bytes.
  [ZstdDictionaryOutboxSerializer.cs:ZstdDictionaryOutboxSerializer]
- `Format` and `GetContentType` return what the inner serializer returns. [ZstdDictionaryOutboxSerializer.cs:GetContentType]
- The `Serialize` overloads either return a new byte array or write to the caller's `IBufferWriter<byte>`. All of them report
  the encoding `ZstdDictionary`. [ZstdDictionaryOutboxSerializer.cs:Serialize]
- `Deserialize` and `DeserializeMemory` decompress `ZstdDictionary` rows and pass rows of any other encoding to the inner
  serializer unchanged. [ZstdDictionaryOutboxSerializer.cs:DeserializeMemory]
- `CurrentDictionaryId` is the id that new frames carry. [ZstdDictionaryOutboxSerializer.cs:CurrentDictionaryId]
- `CompressionLevel` is 3, and `DefaultMaxDecompressedBytes` is 16 MiB.
  [ZstdDictionaryOutboxSerializer.cs:DefaultMaxDecompressedBytes]
- `ZstdOutboxDictionaries.Train` trains a dictionary from plain payload bytes, or from objects and a serializer. The default
  maximum size is 112,640 bytes. [ZstdDictionaryOutboxSerializer.cs:Train]
- `ZstdOutboxDictionaries.IdOf` returns the id of a trained dictionary. `FrameDictionaryId` returns the id in a frame header,
  or 0 when the frame names none or is not a zstd frame. [ZstdDictionaryOutboxSerializer.cs:FrameDictionaryId]
- `ZstdOutboxServiceCollectionExtensions.AddZstdDictionaryOutboxSerializer` registers the serializer in the service
  collection. It has no parameter for the size limit, so it always uses the default; construct the serializer yourself to
  change it. [ZstdDictionaryOutboxSerializer.cs:AddZstdDictionaryOutboxSerializer]
- `TryDecompress` undoes a frame of any registered dictionary and returns a copy; other encodings go to the inner serializer.
  [ZstdDictionaryOutboxSerializer.cs:TryDecompress]

## Invariants
- Register a new dictionary on every reader before any writer makes it current. Keep previous dictionaries while
  stored rows or messages in flight still use them. Reading a frame with an unknown id throws `InvalidDataException`.
  [ZstdDictionaryOutboxSerializer.cs:previousDictionaries]
- Every registered dictionary must be a trained one with a nonzero id. A raw content dictionary throws `ArgumentException`.
  [ZstdDictionaryOutboxSerializer.cs:IdOf]
- Two registered dictionaries must not have the same id. The constructor throws `ArgumentException` otherwise.
  [ZstdDictionaryOutboxSerializer.cs:Prepend]
- The inner serializer must write plain content, so its own compression must be off. This is checked on every `Serialize`
  call and throws `InvalidOperationException`; the constructor does not check it.
  [ZstdDictionaryOutboxSerializer.cs:RequirePlain]
- The limit on decompressed bytes must be greater than 0. [ZstdDictionaryOutboxSerializer.cs:ThrowIfNegativeOrZero]
- A frame that declares more decompressed bytes than the limit throws `InvalidDataException` before a buffer is rented. The
  limit is not checked on writes, so a larger payload can be stored and then fails to read.
  [ZstdDictionaryOutboxSerializer.cs:_maxDecompressedBytes]
- A frame that zstd cannot decompress throws `InvalidDataException`, with the `ZstdException` as its inner exception. Content
  that is not a zstd frame has the dictionary id 0, so it fails as an unregistered id and has no inner exception.
  [ZstdDictionaryOutboxSerializer.cs:ZstdException]
- Compressors and decompressors are not thread-safe, so each call must rent its own from the pool and return it.
  [ZstdDictionaryOutboxSerializer.cs:_compressors]
- The inner serializer must copy what it reads and must not keep the memory it is given, because the buffer goes back to the
  shared pool when `Deserialize` returns. Only a code comment states this, and nothing enforces it.
  [ZstdDictionaryOutboxSerializer.cs:Deserialize]
- `AddZstdDictionaryOutboxSerializer` throws `InvalidOperationException` when an unkeyed `IOutboxSerializer` is already
  registered, because the outbox would ignore a second one. Keyed registrations do not count.
  [ZstdDictionaryOutboxSerializer.cs:IsKeyedService]
- `Train` with a serializer needs plain content too, and throws `InvalidOperationException` when the serializer compresses.
  [ZstdDictionaryOutboxSerializer.cs:Train]
- Training needs enough varied samples. Too few or too uniform samples throw `ZstdException`, and the code documentation asks
  for hundreds or thousands of real payloads. [ZstdDictionaryOutboxSerializer.cs:TrainFromBuffer]

## Side Effects
- The compressed frame of the array overloads and the decompressed content use buffers from the shared array pool. They are
  returned without being cleared. [ZstdDictionaryOutboxSerializer.cs:ArrayPool]
- Each serializer instance keeps one pool of compressors, for the current dictionary, and a separate pool of decompressors
  for each registered dictionary. [ZstdDictionaryOutboxSerializer.cs:DefaultObjectPoolProvider]
- Each thread keeps one scratch buffer, which all instances share. A buffer with a capacity above 1 MiB is dropped after use.
  [ZstdDictionaryOutboxSerializer.cs:t_scratch]
- Registration builds the serializer at once and adds it as a singleton, so a dictionary without an id or a duplicate id
  fails during registration. The dictionaries are loaded only when a call first needs them, from the caller's arrays,
  which must not be changed afterwards. [ZstdDictionaryOutboxSerializer.cs:AddSingleton]

## Verification
The library has one test project, and it needs Docker (Testcontainers). Run from the repository root:
- Run: `dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release`
- Format and dictionary tests only:
  `dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release --filter "FullyQualifiedName~PayloadFormatTests"`
