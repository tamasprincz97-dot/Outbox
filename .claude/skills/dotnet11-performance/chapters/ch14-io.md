# Chapter 14: I/O
<!-- source: performance-improvements-in-net-11.md lines 6387-6700 -->

## Core Idea
For cached reads, pipes and in-memory compression, the managed overhead around an I/O call matters as much as the bytes moved. That overhead is OS-mechanism setup, keeping state alive until completion, temp buffers, and stream adapters. .NET 11 trims each layer: true overlapped I/O where it used to fake async, cheaper forced sync waits, pooled or exact-size buffers, and public span-based compression primitives.

## Frameworks Introduced
- **Overlapped pipes for redirected child-process output (Windows)**: removes "async over sync" from `Process` stdout/stderr.
  - When it applies: `RedirectStandardOutput`/`RedirectStandardError` + `ReadToEndAsync`/`ReadAsync` on the process streams.
  - How: the parent's pipe ends open for overlapped reads. The child's ends stay synchronous, as console apps expect. No thread-pool thread is blocked in a native read per pipe.
  - Gain: 8% wall-clock for 16 concurrent processes each emitting 8 MB. The bigger win is thread-pool headroom under many concurrent children.
- **Cheaper sync wait on an async-opened handle (`RandomAccess.Read`, Windows)**:
  - When it applies: synchronous `RandomAccess.Read` (or similar) on a `SafeFileHandle` opened with `FileOptions.Asynchronous`. Windows forces `OVERLAPPED` I/O even for a blocking read.
  - How: sets the low bit of `OVERLAPPED.hEvent` (documented Win32 convention). Windows signals the event but does NOT queue an IOCP completion packet. The caller waits on an event cached per handle, reads the result and cleans up itself. No completion callback, no coordination, no per-op allocation.
  - Gain: 40% faster, 176 B to 0 B per 4 KB read.
- **Same-value no-op + shared newline arrays (`TextWriter.NewLine`)**: assigning the current value does nothing. `"\n"` and `"\r\n"` share cached `char[]` instead of a fresh `ToCharArray`.
- **Exact-size encode (`TarWriter`, GNU long name/link)**: computes exact UTF-8 length + NUL terminator, allocates once, encodes in place and wraps it in a `MemoryStream`. The old flow allocated a temp encoded array plus a growing `MemoryStream`.
- **Pooled central-directory buffer (`ZipArchive` read)**: the 4 KB central-directory buffer is rented from `ArrayPool<byte>`. Spans/`Memory<T>` replace combine/slice arrays and open-coded loops.
- **Allocation-free existence check (`FileInfo.MoveTo`)**: `Directory.Exists(path)` replaces `new DirectoryInfo(path).Exists`.
- **Public compression encoders/decoders (new API)**: `DeflateEncoder`/`DeflateDecoder`, `ZLibEncoder`/`ZLibDecoder`, `GZipEncoder`/`GZipDecoder`.
  - Shape: follows the existing `BrotliEncoder`/`BrotliDecoder` pattern. It has chunked `Compress`, `Decompress` and `Flush` over caller-supplied spans, plus one-shot `TryCompress`/`TryDecompress`.
  - When to use: you already own (or pool) input and output buffers. You want to skip the `Stream` adapter and its internal buffers (`DeflateStream`/`ZLibStream`/`GZipStream` are now thin wrappers over these).
  - Limits: verify exact overloads against .NET 11 API docs. Brotli's is `OperationStatus Compress(ReadOnlySpan<byte> source, Span<byte> destination, out int bytesConsumed, out int bytesWritten, bool isFinalBlock)`.

## Key Concepts
- **Overlapped I/O**: Windows async model. Start now, the OS posts completion later (typically to an I/O completion port).
- **Async over sync**: an async API implemented by blocking a thread-pool thread in a synchronous native call. It wastes threads and risks starvation.
- **Sync over async**: blocking one thread while waiting for async work. It causes deadlocks and scalability cliffs. .NET avoids it where possible and makes the unavoidable cases cheaper.
- **`OVERLAPPED.hEvent` low-bit trick**: tag the event handle (`| 1`) so completion signals the event only and skips the IOCP packet.
- **`FileOptions.Asynchronous`**: open-time choice on Windows. Every later I/O on that handle must be overlapped, even sync calls.
- **GNU tar long-name record**: an extra metadata entry emitted when name or link target overflows the fixed header field.
- **ZIP central directory**: the trailing index of entries that `ZipArchive` parses on open.

## Mental Models
- Think of a `FileStream`/`SafeFileHandle` as committed to one mode at open time. Open with `FileOptions.Asynchronous` when the handle will mostly see async calls. In .NET 11 the occasional sync `RandomAccess.Read` on it no longer costs an allocation and an IOCP round trip.
- Use the new `*Encoder`/`*Decoder` structs when compression sits in a hot path with pooled buffers (e.g. framing protocols, caches). Keep `GZipStream`/`ZLibStream` for stream-to-stream pipelines.
- Prefer `Process` + `ReadToEndAsync` on redirected output for fan-out tooling. On .NET 11 Windows it is truly async and no longer pins one pool thread per pipe.
- Static existence checks (`File.Exists`, `Directory.Exists`) beat constructing `FileInfo`/`DirectoryInfo` just to read `.Exists`.

## Anti-patterns
- **Constructing `DirectoryInfo`/`FileInfo` only to read `.Exists`**: allocates for nothing. Use the static `Directory.Exists`/`File.Exists`. The BCL itself just fixed this in `MoveTo`.
- **Wrapping caller-owned buffers in `MemoryStream` + `DeflateStream` just to compress a span**: on .NET 11 use `DeflateEncoder`/`ZLibEncoder`/`GZipEncoder` (`TryCompress` for one-shot).
- **`MemoryStream` with unknown final size for known-size output**: pre-size it, or encode into an exact array and wrap it. This is the pattern `TarWriter` adopted.
- **Re-assigning `TextWriter.NewLine` per write**: harmless on .NET 11 (no-op) but cost 32 B each time on .NET 10.
- **Workaround no longer needed**: dedicated threads or `Task.Run` around reading redirected process output on Windows to avoid pool starvation. .NET 11 uses overlapped pipes.

## Code Examples
```csharp
// Windows
[MemoryDiagnoser(false), HideColumns("Job", "Error", "StdDev", "Median", "RatioSD")]
public class RandomAccessBenchmarks
{
    private string _path = "";
    private SafeFileHandle _handle = null!;
    private readonly byte[] _buffer = new byte[4_096];

    [GlobalSetup]
    public void Setup()
    {
        _path = Path.Combine(Path.GetTempPath(), $"net11-random-access-{Guid.NewGuid():N}.tmp");
        File.WriteAllBytes(_path, new byte[1024 * 1024]);
        _handle = File.OpenHandle(_path, FileMode.Open, FileAccess.Read, FileShare.Read, FileOptions.Asynchronous | FileOptions.RandomAccess);
    }

    [Benchmark]
    public int Read4K() => RandomAccess.Read(_handle, _buffer, fileOffset: 0);
}
```
- **What it demonstrates**: a sync read on an overlapped handle, the forced sync-over-async case that .NET 11 makes allocation-free.

```csharp
private static async Task RunProcess()
{
    var psi = new ProcessStartInfo("dotnet")
    {
        RedirectStandardOutput = true,
        UseShellExecute = false,
    };
    psi.ArgumentList.Add(typeof(Benchmarks).Assembly.Location);
    psi.ArgumentList.Add("--emit");   // child writes 8 MB to stdout

    using Process process = Process.Start(psi)!;
    _ = await process.StandardOutput.ReadToEndAsync();
    await process.WaitForExitAsync();
}
// [Benchmark] Task.WhenAll(Enumerable.Range(0, 16).Select(_ => RunProcess()))
```
- **What it demonstrates**: concurrent redirected-output reads, now on overlapped pipes instead of blocked pool threads.

## Reference Tables
| Method | Runtime | Mean | Ratio | Allocated | Alloc Ratio |
| --- | --- | --- | --- | --- | --- |
| ReadOutputConcurrently (16 procs x 8 MB) | .NET 10.0 | 587.8 ms | 1.00 | – | – |
| ReadOutputConcurrently | .NET 11.0 | 541.8 ms | 0.92 | – | – |
| `RandomAccess.Read` 4 KB (async handle) | .NET 10.0 | 4.564 μs | 1.00 | 176 B | 1.00 |
| `RandomAccess.Read` 4 KB | .NET 11.0 | 2.747 μs | 0.60 | – | 0 |
| `TextWriter.NewLine` same value | .NET 10.0 | 8.281 ns | 1.00 | 32 B | – |
| `TextWriter.NewLine` same value | .NET 11.0 | 2.168 ns | 0.26 | – | – |
| `TarWriter` GNU 256-char name | .NET 10.0 | 731.1 ns | 1.00 | 1.36 KB | 1.00 |
| `TarWriter` GNU 256-char name | .NET 11.0 | 616.7 ns | 0.84 | 608 B | 0.44 |
| `ZipArchive` open + `Entries.Count` | .NET 10.0 | 553.5 ns | 1.00 | 5.05 KB | 1.00 |
| `ZipArchive` open + `Entries.Count` | .NET 11.0 | 258.1 ns | 0.47 | 1.13 KB | 0.22 |
| `FileInfo.MoveTo` | .NET 10.0 | – | – | 332 B | 1.00 |
| `FileInfo.MoveTo` | .NET 11.0 | – | – | 236 B | 0.71 |

Compression API choice:

| Need | Use |
| --- | --- |
| Stream-to-stream, unknown sizes | `GZipStream` / `ZLibStream` / `DeflateStream` / `BrotliStream` |
| Own/pooled buffers, incremental | `*Encoder.Compress` / `*Decoder.Decompress` + `Flush` (.NET 11 for Deflate/ZLib/GZip) |
| One-shot span to span | `*Encoder.TryCompress` / `*Decoder.TryDecompress` |

## Worked Example
**Sync `RandomAccess.Read` on an async-opened handle (dotnet/runtime#126845)**
1. Code: `File.OpenHandle(..., FileOptions.Asynchronous | FileOptions.RandomAccess)`, then `RandomAccess.Read(handle, buffer, 0)`.
2. Constraint: Windows requires `OVERLAPPED` for every op on that handle, so a blocking read is still issued overlapped.
3. .NET 10: allocated per-op state, gave the op an event to wait on, AND registered an IOCP completion callback. The thread blocked, then completion machinery ran and coordinated cleanup. Result: 4.564 μs, 176 B.
4. .NET 11: `hEvent = cachedEvent | 1`. The kernel signals the event and posts no IOCP packet. The calling thread waits, calls `GetOverlappedResult`-style retrieval and cleans up inline. Result: 2.747 μs, 0 B.
5. Takeaway: you can still mix sync and async on one handle. The penalty for the sync side is now small and allocation-free.

## Key Takeaways
1. On Windows, redirected `Process` output is truly async in .NET 11. Remove dedicated-thread workarounds for reading many child processes.
2. Sync reads on `FileOptions.Asynchronous` handles are 40% cheaper and allocation-free. Mixed sync/async use of one handle is acceptable.
3. Adopt `DeflateEncoder`/`ZLibEncoder`/`GZipEncoder` (and decoders) when you manage buffers yourself. They skip stream adapter buffering.
4. `ZipArchive` open is about 2x faster with 78% less allocation. Archive-scanning code benefits for free.
5. Use static `File.Exists`/`Directory.Exists` rather than allocating info objects for a single check.
6. Measure I/O wins with `[MemoryDiagnoser]` and realistic concurrency. Several gains are thread/allocation headroom, not single-op latency.

## Connects To
- **Ch08**: thread-pool starvation from async-over-sync is the threading cost removed by overlapped pipes.
- **Ch11**: span-based APIs (exact-size encode, span constructors) are the general tool behind these allocation cuts.
- **Ch15**: the same sync/async mode-flip problem appears for sockets (Unix non-blocking flip, Windows extension-function cache).
- **Ch20**: "async over sync" vs "sync over async" and why both hurt.
- **`RandomAccess`**: https://learn.microsoft.com/dotnet/api/system.io.randomaccess
- **`BrotliEncoder` (pattern for new encoders)**: https://learn.microsoft.com/dotnet/api/system.io.compression.brotliencoder

## Key PRs
- `dotnet/runtime#125643`: overlapped parent-side pipes for redirected stdout/stderr (Windows).
- `dotnet/runtime#126845`: `RandomAccess.Read` on async handles uses `hEvent` low-bit, no IOCP packet.
- `dotnet/runtime#121508`: `TextWriter.NewLine` no-op on same value; shared newline arrays.
- `dotnet/runtime#123835`: `TarWriter` exact-size UTF-8 long-name encoding.
- `dotnet/runtime#123836`: `ZipArchive` pooled central-directory buffer + spans.
- `dotnet/runtime#123893`: `FileInfo.MoveTo` uses `Directory.Exists`.
- `dotnet/runtime#123145`: public `Deflate`/`ZLib`/`GZip` `Encoder`/`Decoder` types.
