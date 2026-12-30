# Chapter 11: I/O and Networking
<!-- source: performance-improvements-in-net-10.md lines 5293-5914 -->

## Core Idea
.NET 10 has no big I/O rewrite like the .NET 6 `FileStream` rewrite. It ships many targeted wins instead: compression (zlib-ng 2.2.5, gzip multi-member reset, incremental `ZipArchive` update), `Uri` (no length limit, O(N) path compression, `SearchValues` scan), and the HTTP client stack (header validation, download buffers, HPACK memory, epoll socket completions). Most apply on upgrade with no code change. A few need you to pick the new API: `IPAddress.IsValid`, UTF-8 parsing, async `ZipArchive`, and the HTTP/3 trimming switch.

## Frameworks Introduced
- **`memfd_create` backing for anonymous `MemoryMappedFile`** (#105178)
  - When it applies: `MemoryMappedFile.CreateNew(null, size)` on Linux, i.e. an MMF with no `FileStream` behind it.
  - How: uses kernel anonymous files (`memfd_create`) instead of `shm_open` when available.
  - Result: create + view accessor 9.9 us to 6.4 us (0.64x).
- **Native (unpinned) `FileSystemWatcher` buffer** (#116830)
  - When it applies: Windows. Matters most when you create many watchers.
  - How: the OS-filled change buffer was a managed array, pinned for its whole lifetime, and only ever read through a span. It is now native memory. This removes long-lived pins, which cause heap fragmentation. The same PR fixes a leak when you dispose a watcher while it is in use.
  - Result: allocations drop from 8944 B to 744 B per watcher.
- **`BufferedStream.WriteByte` no longer flushes the inner stream** (#104822)
  - When it applies: you call `WriteByte` on a small-buffer `BufferedStream` over a stream with an expensive `Flush` (`DeflateStream`, `GZipStream`, network streams).
  - How: there are two different operations. *Flushing to* the inner stream means writing the buffer into it. *Flushing* the inner stream means calling its `Flush()`. Before .NET 10, `WriteByte` did both. Every other write method only did the first. `WriteByte` now matches them.
  - Limits: this is a behaviour change. Code that relied on `WriteByte` pushing data through the inner stream must now call `Flush()` itself.
- **zlib-ng 2.2.1 to 2.2.5** (#118457)
  - How: newer AVX2/AVX-512 paths. It also restores a workaround removed in 2.2.0. Removing it had caused a throughput regression on long, highly compressible input.
  - Result: `ZLibStream` compress benchmark 202.8 us to 70.5 us (0.35x).
- **GZip multi-member reset** (#113587)
  - When it applies: one `GZipStream` decompresses several concatenated gzip members.
  - How: at each member boundary it resets the zlib state instead of freeing and re-creating the interop handles.
- **`ZipArchive` incremental update + no `BinaryReader`/`BinaryWriter`** (#102704, #103153)
  - How: `Update` mode used to load every entry and rewrite the whole archive. It now tracks changes and keeps entries in order. It rewrites only from the first affected entry onward. An entry also counts as affected when its variable-length metadata or data changed.
  - Also: `ZipArchive`/`ZipFile` gain async APIs (#114421).
- **CA2024: `StreamReader.EndOfStream` in async methods** (roslyn-analyzers#7390)
  - Why: `EndOfStream` can do a synchronous, blocking read when its buffer is empty. On a socket-backed stream that read blocks until data arrives.
- **UTF-8 `IPAddress`/`IPNetwork` parsing** (#102144)
  - How: the UTF-16 and UTF-8 paths share one generic implementation over `byte`/`char`. The existing string path also got faster (71 ns to 55 ns).
- **`IPAddress.IsValid` / `IsValidUtf8`** (#111433)
  - Use it to check an address without allocating an `IPAddress`.
- **`Uri` length limit removed + O(N) path compression** (#117287, #117820)
  - How: the internal offsets changed from `ushort` to `int`, so large `data:` URIs now work. Removing the limit made the O(N^2) dot-segment compression a potential DoS vector, so it was rewritten as O(N).
  - Limits: each `Uri` is about 8 B larger (216 B vs 208 B for an IPv6 host).
- **`Uri` ctor vectorized scan** (#107357)
  - How: uses `SearchValues` to find, or rule out, characters that need Unicode/IRI handling. 40 KB base64 data URI: 19.4 us to 2.0 us.
- **Other `Uri` ctor fixes**: the IPv6 host fast path assumes no scope ID (#117292). Normalization now runs over spans (#117289, built on #110465). Each saves 15-17% on ctor time.
- **`HttpClient`/`HttpContent` download helpers** (#109642)
  - When it applies: `GetStringAsync`, `GetByteArrayAsync`, `ReadAsStringAsync`, `ReadAsByteArrayAsync`. The gain is largest for chunked responses with no `Content-Length`.
  - How: better management of the temporary growth buffers.
- **Cheap validation for headers with no dedicated parser** (#117071)
  - When it applies: custom `X-*` headers and any other header with no dedicated parser.
  - How: these headers only need a check for forbidden CR/LF. They no longer get per-header parser-info objects.
- **HPACK decoder lazy buffer growth** (#112719)
  - How: HTTP/2 connections start with buffers sized for the expected case, not the worst case. This lowers per-connection working set and raises connection density.
- **Socket completion without a dictionary lookup on Linux/macOS** (#109052)
  - How: each completed async `Socket` operation skips a `ConcurrentDictionary` lookup. All `HttpClient` and Kestrel socket I/O on epoll/kqueue benefits.
- **HTTP/3 trimming feature switch** (#117012)
  - Use it in Native AOT apps that never use HTTP/3: turning it on trims out the whole HTTP/3 implementation, a large size saving.

## Key Concepts
- **`memfd_create`**: a Linux syscall that creates an anonymous, memory-backed file descriptor. It is the cheapest backing for an anonymous MMF.
- **Pinning fragmentation**: a long-lived pinned managed array stops the GC from compacting around it. A native buffer avoids this.
- **Flush *to* vs flush *of* the inner stream**: `_inner.Write(buffer)` vs `_inner.Flush()`. Only the first belongs in a buffered write.
- **Multi-member gzip**: gzip payloads written back to back. One `GZipStream` decompresses them as a single stream.
- **Central directory**: the zip format's catalog of entries, written at the end of the archive. Any update rewrites it.
- **Path compression (Uri)**: collapses `.`/`..` segments: `http://test/hello/../hello/../hello` becomes `http://test/hello`.
- **HPACK**: HTTP/2 header compression. It uses a dynamic table shared by client and server.
- **Header without a dedicated parser**: a header that `System.Net.Http` has no typed parser for. Validating it only means rejecting newlines.
- **Feature switch**: a trimming-time AppContext flag. It lets the ILLink/AOT trimmer remove an unused subsystem.

## Mental Models
- Think of `BufferedStream` as "write to the inner stream when my buffer fills, never flush it". In .NET 10, `WriteByte` behaves like this too.
- Use `IPAddress.IsValid`, not `TryParse(..., out _)`, when you only need a yes/no answer. You skip the 40 B allocation and save about 17% time.
- Think of the `Uri` ctor cost as linear in length now. Before, `..`-heavy paths were quadratic. A large `data:` URI in a `Uri` is acceptable in .NET 10, though a `Stream`/`byte[]` is still cheaper.
- Use `HttpCompletionOption.ResponseHeadersRead` + `ReadAsStringAsync` or the `GetStringAsync` helpers freely for whole-body reads. They now allocate 34-43% less on chunked bodies. Stream the body only when you can process it incrementally.

## Anti-patterns
- **`while (!reader.EndOfStream) { await reader.ReadLineAsync(); }`**: it can block on sync I/O inside an async method (CA2024). Use `while (await reader.ReadLineAsync() is string line)`.
- **`IPAddress.TryParse(s, out _)` as a validity check**: it allocates the result for nothing. Use `IPAddress.IsValid(s)`, or `IsValidUtf8` for UTF-8 bytes.
- **Transcoding UTF-8 to string just to parse an IP**: parse the UTF-8 bytes directly with the new UTF-8 overloads.
- **A new `HttpClient`/handler per request**: this is still wrong. It tears down the connection pool. HPACK savings do not make it acceptable. The benchmark below does it only to make the per-connection cost visible.
- **Re-writing a whole zip to change one entry by hand**: `ZipArchiveMode.Update` is now incremental, so stop rolling your own.
- **Working around `Uri`'s 65,535-char limit** (passing data URIs as raw strings): the limit is gone in .NET 10.

## Code Examples
```csharp
[Benchmark]
public void WriteByte()
{
    using Stream s = new BufferedStream(new DeflateStream(Stream.Null, CompressionLevel.SmallestSize), 256);
    foreach (byte b in _bytes)
    {
        s.WriteByte(b);
    }
}
```
- **What it demonstrates**: in .NET 9 every 256th byte forced a `DeflateStream.Flush()` and emitted a compressed block. In .NET 10 it only writes into the deflater. 73.9 ms to 17.8 ms.

```csharp
private readonly HttpResponseHeaders _headers = new HttpResponseMessage().Headers;

[Benchmark]
public void Add()
{
    _headers.Clear();
    _headers.Add("X-Custom", "Value");
}
```
- **What it demonstrates**: validating a custom header no longer allocates. 28 ns / 32 B to 12.6 ns / 0 B.

## Reference Tables
| Scenario | .NET 9 | .NET 10 | Ratio | Alloc |
| --- | --- | --- | --- | --- |
| `MemoryMappedFile.CreateNew` + accessor (Linux) | 9.916 us | 6.358 us | 0.64 | - |
| `FileSystemWatcher` create + enable (Windows) | 61.46 us | 61.21 us | 1.00 | 8944 B to 744 B |
| `BufferedStream(Deflate, 256).WriteByte` x1MB | 73.87 ms | 17.77 ms | 0.24 | - |
| `ZLibStream` compress (zlib-ng 2.2.5) | 202.79 us | 70.45 us | 0.35 | - |
| `GZipStream` decompress, 1000 members | 331.3 us | 104.3 us | 0.31 | - |
| `ZipArchive` Update (delete 1 of 1000) | 987.8 us | 354.7 us | 0.36 | 2173.9 KB to 682.22 KB |
| `IPAddress.Parse("Fe08::1%13542")` | 71.35 ns | 54.60 ns | 0.77 | - |
| `new Uri` with 10k `a/../` segments | 18.989 us | 2.228 us | 0.12 | - |
| `new Uri` 40 KB base64 data URI | 19.354 us | 2.041 us | 0.11 | - |
| `new Uri("http://[ipv6]").Host` | 304.9 ns | 254.2 ns | 0.83 | 208 B to 216 B |
| `new Uri` IDN host (umlauts) | 377.6 ns | 322.0 ns | 0.85 | 440 B to 376 B |
| `GetAsync` + `ReadAsByteArrayAsync` (chunked) | 1.438 ms | 1.166 ms | 0.81 | 912.71 KB to 519.12 KB |
| `ResponseHeadersRead` + `ReadAsStringAsync` | 1.528 ms | 1.306 ms | 0.86 | 1166.77 KB to 773.3 KB |
| `HttpResponseHeaders.Add("X-Custom")` | 28.04 ns | 12.61 ns | 0.45 | 32 B to 0 B |
| `TryAddWithoutValidation` + `GetValues` | 82.57 ns | 23.97 ns | 0.29 | 64 B to 32 B |
| HTTP/2 GET, new client per request (Kestrel h2c) | 485.9 us | 445.0 us | 0.92 | 83.19 KB to 51.79 KB |

| .NET 10 only (same runtime) | Mean | Allocated |
| --- | --- | --- |
| `IPAddress.TryParse(s, out _)` | 26.26 ns | 40 B |
| `IPAddress.IsValid(s)` | 21.88 ns | 0 B |

## Worked Example
**Updating one entry in a 1000-entry zip.**
```csharp
_zip.Position = 0;
using ZipArchive zip = new(_zip, ZipArchiveMode.Update, leaveOpen: true);
zip.GetEntry("file987.txt")?.Delete();
```
- **.NET 9**: `Dispose` reads every entry's data into memory. It then rewrites every local header, all entry data, and the central directory, which costs memory in proportion to archive size. Result: 987.8 us and 2173.9 KB.
- **.NET 10**: entries are tracked for changes and kept in order. The rewrite starts at the first affected entry (#987 here), so the first 986 entries stay untouched. Only the tail and the central directory are rewritten. `BinaryReader`/`BinaryWriter` buffers are gone too (#103153).
- **Delta**: 354.7 us (0.36x) and 682.22 KB (0.31x). Changes near the end of an archive gain the most. Changing entry #0 still rewrites almost everything.

## Key Takeaways
1. Upgrading to .NET 10 gives you faster zlib (up to 3x on compressible data), cheaper multi-member gzip, and incremental `ZipArchive` updates with no code change. Use the new async `ZipArchive`/`ZipFile` APIs on I/O-bound paths.
2. Fix every CA2024 hit. Loop on `await ReadLineAsync() is string line` instead of checking `EndOfStream`.
3. Replace `IPAddress.TryParse(..., out _)` validity checks with `IPAddress.IsValid`/`IsValidUtf8`. Parse UTF-8 bytes directly, with no transcode.
4. `Uri` construction is now linear-time and has no length limit. Large `data:` URIs are acceptable in .NET 10. There are no `Uri` DoS concerns from `..`-heavy input.
5. HTTP client paths get cheaper on upgrade: custom-header add/get (2-3x), whole-body helpers (34-43% fewer bytes on chunked responses), HTTP/2 per-connection memory, and epoll/kqueue socket completions. Kestrel h2c servers and `SocketsHttpHandler` clients both benefit.
6. Native AOT apps that do not use HTTP/3 should turn on the HTTP/3 trimming feature switch (#117012) to cut size.
7. Check any code that relied on `BufferedStream.WriteByte` flushing the inner stream. Call `Flush()` explicitly where you need durability or a framed boundary.
8. This section has no `SslStream`/TLS-specific changes. `SslStream`'s cert lookup via `FindByThumbprint` (#113606) and the faster OpenSSL digests are covered in Ch 13.

## Connects To
- **Ch 8**: UTF-8 parsing (`IUtf8SpanParsable`) on primitives. `IPAddress`/`IPNetwork` follow the same pattern.
- **Ch 12**: `SearchValues` drives the new `Uri` ctor scan and the header CR/LF check style.
- **Ch 7**: Native AOT feature switches and trimming. The HTTP/3 switch is another such switch.
- **Ch 13**: `System.Text.Json` over `HttpContent` streams, plus networking diagnostics (`Activity`/metrics).
- **CA2024**: https://learn.microsoft.com/dotnet/fundamentals/code-analysis/quality-rules/ca2024
- **zlib-ng**: https://github.com/zlib-ng/zlib-ng

## Key PRs
- `dotnet/runtime#118457`: zlib-ng 2.2.5. Adds AVX2/AVX-512 paths and reverts the 2.2.0 regression.
- `dotnet/runtime#102704`: `ZipArchive` incremental update with change tracking.
- `dotnet/runtime#114421`: async `ZipArchive`/`ZipFile` APIs.
- `dotnet/runtime#104822`: `BufferedStream.WriteByte` no longer calls `Flush()` on the inner stream.
- `dotnet/runtime#117287` / `#117820`: removes the `Uri` length limit; path compression becomes O(N).
- `dotnet/runtime#107357`: `SearchValues` in the `Uri` ctor.
- `dotnet/runtime#109642`: `HttpClient`/`HttpContent` download-helper buffering.
- `dotnet/runtime#117071`: allocation-free validation for headers with no dedicated parser.
- `dotnet/runtime#112719`: lazy HPACK decoder buffers (HTTP/2 connection density).
- `dotnet/runtime#109052` / `#117012`: no dictionary lookup per socket completion on Unix; HTTP/3 trimming switch.
