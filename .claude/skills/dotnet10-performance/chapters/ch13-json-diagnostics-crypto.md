# Chapter 13: JSON, Diagnostics and Cryptography
<!-- source: performance-improvements-in-net-10.md lines 6827-7373 -->

## Core Idea
In .NET 10 most `System.Text.Json` wins come from **new APIs**. Adopt them yourself: `JsonElement.Parse`, `JsonObject.TryAdd`, `JsonArray.RemoveAll`, `WriteBase64StringSegment`. Diagnostics wins mostly arrive for free: `Stopwatch.StartNew` is stack-allocated, `ActivitySource` listener notification needs no lock, and the `EventSource` ID map is sparse. They also bring analyzers (CA1873) that catch logging work you pay for while the level is off. Crypto in .NET 10 is mostly post-quantum (ML-DSA, Composite ML-DSA, SLH-DSA, ML-KEM, which need OpenSSL 3.5+), with span-first API design. The performance items are faster OpenSSL digests and a handful of allocation-free span overloads.

## Frameworks Introduced
- **Writer cache for sync streaming serialization** (#112745)
  - When it applies: `JsonSerializer.Serialize(Stream, T)`. The async path already used the cache.
  - How: the cached `Utf8JsonWriter` + `IBufferWriter` pair is now reused by the sync stream path too. Small object: 176 B to 0 B, 0.67x time.
- **`JsonObject` indexer single lookup**: the setter uses the index-returning `OrderedDictionary` overloads (see Ch 9). It no longer looks the key up twice: `_obj["key"] = "value"` is 40.6 ns to 17.0 ns.
- **`JsonObject.TryAdd` + index-returning `TryAdd`/`TryGetPropertyValue`** (#111229): one lookup for "add if absent".
- **`JsonArray.RemoveAll` / `RemoveRange`** (#109472)
  - How: they delegate to `List<JsonNode?>`, which shifts each element once. A `RemoveAt` loop is O(N^2).
  - Limits: `RemoveAll` allocates 24 B (a closure).
- **`JsonElement.Parse`** (#116363): the right way to get a `JsonElement` you will hand out. It needs no `JsonDocument` to dispose and does no `Clone`.
- **`Utf8JsonWriter.WriteStringValueSegment`** (#101356) / **`WriteBase64StringSegment`** (#111041)
  - When it applies: large or lazily produced string or binary property values, e.g. AI/protocol payloads with base64 blobs.
  - How: call it repeatedly with `isFinalSegment: false`, then once with `true`. The writer base64-encodes and appends each piece.
  - Benefit: lower latency and working set. You do not buffer the whole value first.
- **`JsonMarshal.GetRawUtf8PropertyName`** (#107784): raw UTF-8 name bytes, the companion to .NET 9's `GetRawUtf8Value`.
- **Stack-allocated `Stopwatch`** (#111834)
  - How: `StartNew`, `Stop` and `Elapsed` are now fully inlineable. The JIT's escape analysis proves the instance does not escape the method and allocates it on the stack (Ch 2/7).
  - Result: same cost as `GetTimestamp`/`GetElapsedTime`, with 0 B allocated.
- **Sparse `EventSource` ID map** (#117031)
  - How: event-ID-to-metadata changes from an array indexed by ID to a `Dictionary`. One event with ID 12,345,678 used to allocate about 1.1 GB per instance.
- **`ActivitySource` listener immutable array** (#107333)
  - How: the listener list is now copy-on-write. Each `Activity` start/stop walks it without a lock, while registering a listener costs more. This removes contention at high `Activity` rates.
- **Logging**:
  - `LoggerFactory.CreateLoggers` drops null loggers (#117334).
  - `NullLogger` is sealed, so `is NullLogger` checks are cheap (#117342).
  - **CA1873** flags expensive argument evaluation at log call sites.
- **OpenSSL explicit digest fetch + cache** (#118613)
  - When it applies: Linux with OpenSSL 3.x. Covers SHA-256/512/SHA-3 hashing, HMAC, signing and TLS.
  - How: the legacy `EVP_sha256()` shims made OpenSSL repeat an *implicit fetch* on every `EVP_DigestInit_ex`. .NET now calls `EVP_MD_fetch` once and caches the result.
  - Result: `SHA256.HashData` on 1 KB is 1,206.8 ns to 960.6 ns.
- **Crypto allocation trims**:
  - `AsnWriter.Encode` callback, so encoding needs no temporary array (#106728, #112638).
  - Singleton `SafeHandle` in `X509Certificate` (#109391).
  - Span-based `ProtectedData` (#109529).
  - UTF-8 `PemEncoding` (#109438, #109564).
  - `X509Certificate2Collection.FindByThumbprint` with a stack buffer, used by `SslStream` (#109130, #113606).
  - Span-based `SymmetricAlgorithm.SetKey` (#113146).
- **PQC types (functional, span-first)**: `MLDsa`, `CompositeMLDsa`, `SlhDsa`, `MLKem`. They are built around spans, with array overloads only for convenience. They need OpenSSL 3.5+ on Linux.

## Key Concepts
- **`Utf8JsonWriter` cache**: a per-thread reuse of the writer and buffer-writer objects that `JsonSerializer` uses.
- **`JsonDocument` pooled backing**: `JsonDocument.Parse` rents from `ArrayPool<byte>`. Not disposing it leaks a pooled array, usually an older, higher-generation one.
- **Segmented write**: a JSON string or base64 property value written in several pieces, ended by `isFinalSegment: true`.
- **Object stack allocation**: the JIT places a non-escaping `new` object on the stack. This only works when every method that uses the object is inlined.
- **Copy-on-write listener list**: changes to the list create a new immutable array. Readers iterate without a lock.
- **Implicit vs explicit fetch (OpenSSL 3)**: the legacy getter returns a shim that is resolved on every use. `EVP_MD_fetch` resolves once and can be cached.
- **CA1873**: an analyzer warning for costly arguments (interpolation, `Guid.NewGuid()`, `DateTime.Now`) passed to a `[LoggerMessage]` or log call when the level check happens inside the call.
- **ML-DSA / SLH-DSA / ML-KEM**: NIST post-quantum signatures (lattice-based / hash-based) and key encapsulation. Composite ML-DSA pairs ML-DSA with RSA or ECDSA (IETF draft).

## Mental Models
- Think "new API = new win" for STJ in .NET 10. Upgrading alone makes sync stream serialization and the `JsonObject` setter faster. Everything else needs a call-site change.
- Use `JsonElement.Parse` when the element outlives the method. Use `using JsonDocument` + `RootElement` when it does not. Never use `JsonDocument.Parse(...).RootElement` without disposing.
- Use plain `Stopwatch.StartNew()` again. In .NET 10 it costs the same as `GetTimestamp`. Delete `ValueStopwatch` structs.
- Think of every log call site as "the arguments are always evaluated". The source-generated `IsEnabled` check runs *after* argument evaluation.

## Anti-patterns
- **`return JsonDocument.Parse(json).RootElement;`**: it leaks a pooled array. Use `JsonElement.Parse(json)`.
- **`JsonDocument.Parse` + `RootElement.Clone()`** (344 B, 303.7 ns) or **`JsonSerializer.Deserialize<JsonElement>`** (397.3 ns) to hand out an element: `JsonElement.Parse` is faster (261.9 ns, 272 B).
- **`ContainsKey` + `Add` on `JsonObject`**: this is a double lookup. Use `TryAdd`.
- **A `RemoveAt` loop over `JsonArray`/`List<T>`**: it is O(N^2) (355 ms for 100k). `RemoveAll` takes 2 ms.
- **Buffering a whole blob to call `WriteBase64String`**: stream it with `WriteBase64StringSegment` instead. In the benchmark this was 2.5x faster and kept working set flat.
- **Custom `ValueStopwatch`**: it is unnecessary on .NET 10.
- **`Oops(logger, $"{Guid.NewGuid()} {DateTimeOffset.UtcNow}")`** (CA1873): the work runs even when the level is off. Pass raw values, or guard with `IsEnabled`.
- **`EventSource` events with huge sparse IDs, or a new `EventSource` instance per use**: the IDs are cheap now. Still keep one `static readonly` instance.
- **Manual thumbprint loops over `X509Certificate2Collection`**: they allocate per cert. Use `FindByThumbprint`.

## Code Examples
```csharp
public JsonElement WithParse() =>
    JsonElement.Parse(JsonString);

// Instead of:
// using JsonDocument d = JsonDocument.Parse(JsonString); return d.RootElement.Clone();
// JsonDocument.Parse(JsonString).RootElement;   // leaks pooled array
// JsonSerializer.Deserialize<JsonElement>(JsonString);
```
- **What it demonstrates**: the one correct, cheapest way to get an owned `JsonElement` in .NET 10.

```csharp
_writer.WriteStartObject();
_writer.WritePropertyName("data");
int read;
while ((read = await _source.ReadAsync(buffer)) > 0)
{
    _writer.WriteBase64StringSegment(buffer.AsSpan(0, read), isFinalSegment: false);
}
_writer.WriteBase64StringSegment(default, isFinalSegment: true);
_writer.WriteEndObject();
await _writer.FlushAsync();
```
- **What it demonstrates**: streaming a 10 MB blob into a JSON property with a 4 KB rented buffer. Buffered took 3.925 ms, streaming took 1.555 ms.

## Reference Tables
| Scenario | .NET 9 | .NET 10 | Ratio | Alloc |
| --- | --- | --- | --- | --- |
| `JsonSerializer.Serialize(Stream, small)` | 115.36 ns | 77.73 ns | 0.67 | 176 B to 0 B |
| `JsonObject["key"] = "value"` | 40.56 ns | 16.96 ns | 0.42 | - |
| `Stopwatch.StartNew/Stop/Elapsed` | 38.62 ns | 28.21 ns | 0.73 | 40 B to 0 B; code 341 B to 130 B |
| `EventSource` with event ID 12,345,678 (per instance) | 1,876.21 us | 22.06 us | 0.01 | 1157428.01 KB to 19.21 KB |
| `SHA256.HashData` 1 KB (Linux/OpenSSL) | 1,206.8 ns | 960.6 ns | 0.80 | - |

| .NET 10 API comparison | Mean | Allocated |
| --- | --- | --- |
| `JsonDocument.Parse` + `Clone` | 303.7 ns | 344 B |
| `JsonDocument.Parse().RootElement` (leaks) | 249.6 ns | 312 B |
| `JsonSerializer.Deserialize<JsonElement>` | 397.3 ns | 272 B |
| **`JsonElement.Parse`** | 261.9 ns | 272 B |
| `Remove` + `ContainsKey` + `Add` | 16.59 ns | - |
| `Remove` + **`TryAdd`** | 14.31 ns | - |
| `JsonArray` `RemoveAt` loop, 100k, remove evens | 355.230 ms | 0 B |
| **`JsonArray.RemoveAll`** | 2.022 ms | 24 B |
| `WriteBase64String`, whole 10 MB buffered | 3.925 ms | - |
| **`WriteBase64StringSegment`**, streamed | 1.555 ms | - |

## Worked Example
**Timing a block with `Stopwatch`.**
```csharp
Stopwatch sw = Stopwatch.StartNew();
Nop();
sw.Stop();
return sw.Elapsed;
```
- **.NET 9**: `StartNew`, `Stop` and `Elapsed` were not fully inlineable, so the `Stopwatch` escaped into calls. The result was a 40 B heap allocation per measurement, 341 B of code and 38.62 ns. The allocation-free form was `long start = Stopwatch.GetTimestamp(); ... Stopwatch.GetElapsedTime(start, end)` at 28.95 ns, or a hand-written `ValueStopwatch` struct.
- **.NET 10** (#111834): all three members inline. The JIT sees `new Stopwatch()` never leaves the frame and stack-allocates it (object stack allocation, Ch 2). The code shrinks to 130 B, the same as the `GetTimestamp` version.
- **Delta**: 28.21 ns (0.73x) and 0 B. Check it with `[DisassemblyDiagnoser]` + `[MemoryDiagnoser]` and `--runtimes net9.0 net10.0`. Limits: if `sw` is stored in a field, captured by a lambda, or passed to a method the JIT does not inline, it escapes and allocates again.

## Key Takeaways
1. Replace every `JsonDocument.Parse(...).RootElement` hand-out, `Clone` dance, or `Deserialize<JsonElement>` with `JsonElement.Parse`.
2. Use `JsonObject.TryAdd`/`TryGetPropertyValue(out index)` and `JsonArray.RemoveAll`/`RemoveRange` instead of double lookups and `RemoveAt` loops.
3. Stream large base64 or string values with `WriteBase64StringSegment`/`WriteStringValueSegment`. Do not buffer them whole.
4. Delete `ValueStopwatch`. Use `Stopwatch.StartNew()` locally and let escape analysis make it free.
5. Turn on and fix CA1873. Keep expensive argument construction out of log calls, or guard it with `logger.IsEnabled(level)`.
6. Linux services hashing, signing or doing TLS on OpenSSL 3 get about 20% faster digests for free. Use the span overloads (`ProtectedData`, `SetKey`, UTF-8 `PemEncoding`) and `FindByThumbprint` to drop array allocations.
7. Start PQC planning with `MLDsa`/`MLKem`/`SlhDsa`/`CompositeMLDsa`. They need OpenSSL 3.5+ on Linux. The motivation is "harvest now, decrypt later", not speed.

## Connects To
- **Ch 2**: object stack allocation and escape analysis are what make `Stopwatch` free.
- **Ch 5**: inlining is the prerequisite: `StartNew`/`Elapsed`/`Stop` had to become inlineable.
- **Ch 9**: `OrderedDictionary` index-returning `TryAdd`/`TryGetValue` power the `JsonObject` changes.
- **Ch 11**: `SslStream` uses `FindByThumbprint`. HTTP bodies feed STJ.
- **Ch 12**: `System.Text.Encodings.Web` encoders (STJ escaping) now use `SearchValues` (#114494).
- **CA1873**: https://learn.microsoft.com/dotnet/fundamentals/code-analysis/quality-rules/ca1873
- **.NET PQC APIs**: `System.Security.Cryptography.MLDsa`, `MLKem`, `SlhDsa`, `CompositeMLDsa` (see the `dotnet-cryptography` / `migrating-to-post-quantum-cryptography` skills).

## Key PRs
- `dotnet/runtime#116363`: `JsonElement.Parse`.
- `dotnet/runtime#111041` / `#101356`: `WriteBase64StringSegment` / `WriteStringValueSegment`.
- `dotnet/runtime#112745`: writer cache for sync stream serialization.
- `dotnet/runtime#111229` / `#109472`: `JsonObject.TryAdd`; `JsonArray.RemoveAll`/`RemoveRange`.
- `dotnet/runtime#111834`: inlineable `Stopwatch`, so the instance is stack-allocated.
- `dotnet/runtime#117031`: `EventSource` ID map changes from array to dictionary.
- `dotnet/runtime#107333`: lock-free `ActivitySource` listener notification.
- `dotnet/runtime#118613`: OpenSSL 3 explicit digest fetch and cache.
- `dotnet/runtime#109130` / `#113606`: `FindByThumbprint`, used in `SslStream`.
- `dotnet/runtime#109529` / `#113146`: span-based `ProtectedData` and `SymmetricAlgorithm.SetKey`.
