# Optional MemoryPack serializer

Reference this package explicitly; the package ID is `Princz.Outbox.Serialization.MemoryPack`. It is published with the other Princz.Outbox packages, at the same version, and requires the Princz.Outbox packages it depends on at exactly that version.

```csharp
services.AddMemoryPackSerializer();
```

Register one serializer: a serializer helper throws when another serializer is already registered. Event types need MemoryPack's generated contracts (`[MemoryPackable]` on a partial type). Rows are stored with the `MemoryPack` content format and the content type `application/x-memorypack`.

Import the namespace `Princz.Outbox.Serialization.MemoryPack`. Until the package split of 2026-11-12 the serializer was part of `Princz.Outbox`, in the namespace `Princz.Outbox.Serialization`. The package references `Princz.Outbox.Abstractions` only.
