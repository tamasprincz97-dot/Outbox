# Optional MemoryPack serializer

Reference this project explicitly; the package ID is `Princz.Outbox.Serialization.MemoryPack`. This change does not publish a NuGet package.

```csharp
services.AddMemoryPackSerializer();
```

The first serializer registration wins, so call it before any other serializer helper. Event types need MemoryPack's generated contracts (`[MemoryPackable]` on a partial type). Rows are stored with the `MemoryPack` content format and the content type `application/x-memorypack`.

Import the namespace `Princz.Outbox.Serialization.MemoryPack`. Until the package split of 2026-11-12 the serializer was part of `Princz.Outbox`, in the namespace `Princz.Outbox.Serialization`. The package references `Princz.Outbox.Abstractions` only.
