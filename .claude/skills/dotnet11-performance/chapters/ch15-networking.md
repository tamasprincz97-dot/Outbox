# Chapter 15: Networking
<!-- source: performance-improvements-in-net-11.md lines 6701-7453; rfc8305-happy-eyeballs-v2.md (sections 3-5, 8) -->

## Core Idea
.NET 11 improves each layer of the network stack: connect (opt-in Happy-Eyeballs-style dual-stack racing), sockets (blocking-mode restore on Unix, lock-free Winsock extension cache), TLS (zero-copy OpenSSL BIO on Linux, fewer allocations during client-cert negotiation), HTTP (`SocketsHttpHandler` decompression headers, multipart, HTTP/2 and HTTP/3 bookkeeping) and `Uri` parsing (`SearchValues`, single-pass normalization). Most of it is free on upgrade. Only `ConnectAlgorithm.Parallel` needs code.

## Frameworks Introduced
- **`ConnectAlgorithm.Parallel` (Happy-Eyeballs-like connect)**: new static overload `Socket.ConnectAsync(SocketType, ProtocolType, SocketAsyncEventArgs, ConnectAlgorithm)`.
  - When it applies: `RemoteEndPoint` is a `DnsEndPoint` with unspecified address family, on a host with both IPv4 and IPv6.
  - How: issues separate A and AAAA queries and runs one connect loop per family concurrently. Within a family, addresses are still tried in order. The first success becomes `e.ConnectSocket`. A later success from the other family is disposed. The op fails only if both families fail.
  - Default: `ConnectAlgorithm.Default` keeps the old sequential walk, where a dropped-packet IPv6 route can stall until TCP timeout.
  - Limits: opt-in, SAEA overload only. It may briefly open two connections. The source does not say `SocketsHttpHandler` uses it by default. To get it in `HttpClient`, wrap it in `SocketsHttpHandler.ConnectCallback` (verify).
- **Restore blocking mode after `ConnectAsync` (Unix)**: on Unix, async ops flip a socket to non-blocking permanently. Later sync `Send`/`Receive` are emulated via epoll/kqueue (sync over async).
  - When it applies: `ConnectAsync`, then only synchronous `Send`/`Receive`.
  - How: before `ConnectAsync` completes, the socket flips back to blocking. This is safe because the caller cannot touch the socket concurrently with the connect. Sync I/O then uses the native blocking `recv`/`send`.
  - Limits: any later async op (`ReceiveAsync`, etc.) still flips it to non-blocking for good. Mixing sync and async after that still pays emulation.
- **Copy-on-write extension-function cache (Windows)**: `AcceptEx`, `ConnectEx`, `DisconnectEx` and `WSARecvMsg` pointers are cached per (family, type, protocol).
  - How: the old global `List<T>` + lock serialized even read hits. The new array snapshot is read lock-free. A miss takes the lock, double-checks, and publishes a new array.
  - When it matters: bursts of new sockets starting their first async op concurrently (accept storms, connection-pool ramp-up).
- **Span-based CA-name parsing in `SslStream`** (Windows SSPI, macOS): server `CertificateRequest` CA names go into `X500DistinguishedName(ReadOnlySpan<byte>)` directly. No per-name `byte[]`. Client-cert (mTLS) handshakes get cheaper.
- **`stackalloc` handle list for client-cert chain (macOS)**: the leaf + intermediates `CFArray` is built from a `Span<IntPtr>`. It is stack-allocated for chains of 128 or fewer, so the typical path makes no `IntPtr[]`.
- **Zero-copy custom OpenSSL BIO (Linux)**: replaces memory BIOs.
  - How: OpenSSL writes ciphertext straight into `SslStream`'s send buffer. In the common case it writes plaintext straight into the caller's read buffer. Setup + op + cleanup become 1 native call instead of 4.
  - Limits: a fallback buffer remains for TLS alerts or output that doesn't fit.
  - Gain: 16% on a TLS 1.3 16 KB round trip.
- **Precomputed `Accept-Encoding` (`SocketsHttpHandler.AutomaticDecompression`)**: the combined header value is built once per handler and added directly when the caller hasn't set it.
  - Response side: `TryGetValues` avoids a collection when there is no `Content-Encoding`. The decompression wrapper takes over the original content headers. It drops `Content-Length` and the consumed encoding instead of copying all headers.
  - Gain: 17% less allocation per request.
- **Cached multipart delimiters (`MultipartContent`)**: opening/closing boundary bytes are encoded once at construction, not per serialization.
- **Fewer transient collections in HTTP**:
  - HTTP/3 trailers go directly into `HttpResponseHeaders`, with no temp `List` of tuples.
  - HTTP/2/HTTP/3 idle-connection eviction scans pools via spans, with no list-to-array copy.
  - `HttpRequestMessage`/`HttpResponseMessage.ToString()` uses `params ReadOnlySpan<HttpHeaders?>`, with no small array.
- **Vectorized `Uri` scanning**:
  - Delimiters (`:`, `/`, `@`, `?`, `#`) are found with `IndexOfAny`/`SearchValues`.
  - Reserved/unsafe-char tests become one `SearchValues` lookup.
  - Letters and digits get an ASCII fast path, and an already-known canonical check result is reused.
  - Non-ASCII path, query and fragment normalize into one builder, so the final string is created once and then validated. That removes about 5 temp strings. Host is still handled separately.

## Happy Eyeballs (RFC 8305) in brief
Goal: on dual-stack hosts, prefer IPv6 without letting a broken IPv6 path stall the connection. Race attempts and keep the first that succeeds.

| RFC 8305 step | Rule | Recommended value |
| --- | --- | --- |
| DNS queries (s3) | Send AAAA then A back-to-back. Treat resolution as async. Don't wait for both. | – |
| Resolution Delay (s3) | AAAA positive first: connect IPv6 now. A first: wait briefly for AAAA, then proceed with IPv4 and merge IPv6 answers that arrive later. | **50 ms** |
| Sorting (s4) | RFC 6724 destination selection (+ optional RTT and "used before" rules). Then **interleave** families. | First Address Family Count **1** (2 to favor a family) |
| Connection Attempt Delay (s5) | Staggered, not simultaneous. Start the next attempt after the delay. Ideally use the time of the first SYN retransmit. | **250 ms** default |
| Min / Max attempt delay (s5) | Lower bound protects lossy networks. | min **100 ms** (MUST be 10 ms or more), max **2 s** |
| On success (s5) | Cancel pending attempts and ignore unattempted addresses. Keep processing DNS replies for the cache. | about **1 s** |
| DNS changes mid-flight (s6) | Keep started attempts. Drop removed unattempted ones. Sort new ones in. | – |
| NAT64/DNS64 (s7) | Last Resort Local Synthesis Delay. | **2 s** |

How .NET 11 maps to it (per the source description):
- It implements async, separate A/AAAA resolution, plus concurrent per-family attempts with first-success-wins and loser disposal.
- The source does not state a Resolution Delay, a 250 ms stagger, cross-family interleaving or RTT history. The two families start racing together, and each walks its own list sequentially.
- That is why the post calls it "Happy-Eyeballs-like". It cuts the IPv6-black-hole tail. It is not a full RFC 8305 implementation.

## Key Concepts
- **`DnsEndPoint` connect**: `Socket` resolves the name and tries candidate IPs, since sockets connect to IP:port, not names.
- **Dual-stack black hole**: an IPv6 route that silently drops packets, so the attempt waits for TCP timeout before IPv4 is tried.
- **One-way non-blocking flip (Unix)**: the first async op makes the fd non-blocking forever (because flipping back races), except now right after `ConnectAsync`.
- **Sync-over-async emulation**: sync `Receive` on a non-blocking socket is implemented by queuing to epoll/kqueue and waiting.
- **Winsock extension functions**: provider-supplied `AcceptEx`/`ConnectEx`/etc., looked up via `WSAIoctl` and cached.
- **BIO**: OpenSSL's I/O abstraction. A memory BIO stages bytes. The custom BIO points at managed buffers.
- **`CertificateRequest` CA list**: DNs of acceptable issuers sent by a TLS server. The client uses it to pick a client cert.
- **HTTP trailers**: headers sent after the body (e.g. checksums). They are common in gRPC over HTTP/2 and HTTP/3.

## Mental Models
- Use `ConnectAlgorithm.Parallel` when clients face uncertain dual-stack networks (desktop, mobile, multi-cloud egress) and connect latency tails matter. Keep `Default` in single-stack or IPv4-only data-center paths, where the extra connection buys nothing.
- Think of a Unix `Socket` as "async-mode sticky". Pick sync or async per socket and stay with it. Async connect + sync I/O is now fine. Async I/O + sync I/O is still emulated.
- On Linux, `SslStream` throughput is now closer to raw socket throughput per record. Re-benchmark before adding custom TLS offload or buffer pooling around it.
- `new Uri(...)` is 1.4-2x cheaper. Caching parsed `Uri` instances only to dodge parse cost matters less, though reusing a `BaseAddress` is still right.

## Anti-patterns
- **Hand-rolled dual-stack racing** (two sockets, `Task.WhenAny`, manual disposal): on .NET 11 use `ConnectAlgorithm.Parallel`, which handles loser disposal and the "fail only if both fail" rule.
- **Mixing `ReceiveAsync` with sync `Send`/`Receive` on Unix**: every sync op pays emulation. Commit to one model.
- **Setting `Accept-Encoding` manually while also enabling `AutomaticDecompression`**: this bypasses the precomputed fast path. Let the handler add it.
- **Rebuilding `MultipartContent`/boundary strings per send**: reuse the content object where semantics allow. Delimiters are now cached on it.
- **Logging `HttpRequestMessage.ToString()` on hot paths**: cheaper now, but it still formats every header. Gate it behind log level.
- **Assuming `HttpClient` races IPv4/IPv6 automatically**: the source shows only the opt-in socket overload. Check whether your handler wires it.

## Code Examples
```csharp
private Task<Socket> ConnectAsync(ConnectAlgorithm algorithm)
{
    TaskCompletionSource<Socket> completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    var args = new SocketAsyncEventArgs
    {
        RemoteEndPoint = new DnsEndPoint("localhost", _port),
    };

    args.Completed += Complete;
    if (!Socket.ConnectAsync(SocketType.Stream, ProtocolType.Tcp, args, algorithm))
    {
        Complete(null, args);
    }

    return completion.Task;

    void Complete(object? sender, SocketAsyncEventArgs e)
    {
        e.Completed -= Complete;
        if (e.SocketError == SocketError.Success)
        {
            completion.SetResult(e.ConnectSocket!);
        }
        else
        {
            completion.SetException(new SocketException((int)e.SocketError));
        }

        e.Dispose();
    }
}
```
- **What it demonstrates**: how to call the new opt-in overload and adapt SAEA to `Task<Socket>`. Benchmark: the IPv6 listener backlog is saturated, so `Default` stalls and `Parallel` wins via IPv4.

```csharp
// Linux. Setup: await _client.ConnectAsync(listener.LocalEndPoint!);  (async connect)
[Benchmark(OperationsPerInvoke = 1_000)]
public void SynchronousRoundTripAfterConnectAsync()
{
    for (int i = 0; i < 1_000; i++)
    {
        _client.Send(_buffer);     // sync I/O after async connect:
        _client.Receive(_buffer);  // .NET 10 = epoll emulation, .NET 11 = native blocking recv
    }
}
```
- **What it demonstrates**: the async-connect-then-sync-I/O shape that .NET 11 now runs natively.

## Reference Tables
| Method | Runtime | Mean | Ratio | Allocated | Alloc Ratio |
| --- | --- | --- | --- | --- | --- |
| Connect, IPv6 stalled: `Default` | .NET 11.0 | 511.054 ms | 1.000 | – | – |
| Connect, IPv6 stalled: `Parallel` | .NET 11.0 | 1.060 ms | 0.002 | – | – |
| Sync round trip after `ConnectAsync` (Linux) | .NET 10.0 | 199.2 μs | 1.00 | – | – |
| Sync round trip after `ConnectAsync` (Linux) | .NET 11.0 | 161.6 μs | 0.81 | – | – |
| `SslStream` TLS 1.3 16 KB round trip (Linux/WSL2) | .NET 10.0 | 68.04 μs | 1.00 | – | – |
| `SslStream` TLS 1.3 16 KB round trip | .NET 11.0 | 57.39 μs | 0.84 | – | – |
| `HttpClient` GET, gzip `AutomaticDecompression` | .NET 10.0 | – | – | 3.44 KB | 1.00 |
| `HttpClient` GET, gzip `AutomaticDecompression` | .NET 11.0 | – | – | 2.87 KB | 0.83 |
| `MultipartContent` serialize | .NET 10.0 | 78.49 ns | 1.00 | 296 B | 1.00 |
| `MultipartContent` serialize | .NET 11.0 | 41.90 ns | 0.53 | 64 B | 0.22 |
| `Uri` long host | .NET 10.0 / 11.0 | 218.1 ns / 112.9 ns | 0.52 | 56 B / 56 B | 1.00 |
| `Uri` escaped ASCII path | .NET 10.0 / 11.0 | 442.6 ns / 208.1 ns | 0.47 | 448 B / 368 B | 0.82 |
| `Uri` simple https | .NET 10.0 / 11.0 | 61.86 ns / 44.64 ns | 0.72 | 56 B / 56 B | 1.00 |
| `Uri` non-ASCII fragment | .NET 10.0 / 11.0 | 547.6 ns / 386.9 ns | 0.71 | 936 B / 432 B | 0.46 |

Who benefits (component map; Kestrel rows are inference, not stated in the source):

| Change | HttpClient / SocketsHttpHandler | SslStream / mTLS | Kestrel | Platform |
| --- | --- | --- | --- | --- |
| `ConnectAlgorithm.Parallel` | only via custom `ConnectCallback` | – | – | all |
| Blocking restore after `ConnectAsync` | no (handler is async) | – | no | Unix |
| Extension-function cache | connection ramp-up | – | accept bursts (`AcceptEx`) | Windows |
| CA-name spans / chain `stackalloc` | client certs | client-cert selection | – | Windows, macOS |
| Custom OpenSSL BIO | HTTPS bodies | all TLS app data | HTTPS on Linux | Linux |
| Decompression headers, multipart, H2/H3 eviction, H3 trailers | yes | – | – | all |
| `Uri` parsing | every request URI | – | where `Uri` is built | all |

## Worked Example
**Linux TLS steady state (dotnet/runtime#128245)**
1. Setup: TLS 1.3 `SslStream` pair over loopback `NetworkStream`s (`NoDelay = true`), handshake done outside the measurement. The benchmark is `WriteAsync(16 KB)` then `ReadExactlyAsync` in each direction.
2. .NET 10 encrypt: OpenSSL `SSL_write` puts ciphertext in a memory BIO, then .NET copies BIO to the send buffer. Decrypt: .NET copies received ciphertext into a memory BIO, then `SSL_read` writes into `SslStream`'s buffer, then a copy to the caller's buffer. There are 4 native transitions per op.
3. .NET 11: a custom BIO aims OpenSSL at managed memory. Ciphertext lands in the send buffer and plaintext lands in the caller's buffer. One native call per op.
4. Result: 68.04 μs to 57.39 μs (16%) per 16 KB round trip. This is free for any `SslStream` consumer on Linux (`HttpClient` HTTPS, gRPC, Npgsql/Redis TLS, Kestrel HTTPS).

## Key Takeaways
1. Upgrade alone speeds up Linux TLS (16%), `Uri` parsing (1.4-2x), multipart and decompression allocations. No code change needed.
2. For dual-stack clients with tail-latency issues, opt in with `Socket.ConnectAsync(..., ConnectAlgorithm.Parallel)`. Expect occasional duplicate connections.
3. On Unix, async connect + sync I/O is now cheap. Avoid mixing async and sync I/O on the same socket.
4. Let `SocketsHttpHandler` own `Accept-Encoding` when `AutomaticDecompression` is on.
5. mTLS clients on Windows/macOS allocate less during handshake. Re-baseline handshake-heavy workloads (short-lived connections).
6. Verify claims with BenchmarkDotNet `--runtimes net10.0 net11.0` and `[MemoryDiagnoser]`. Several networking wins are allocation-only.

## Connects To
- **Ch08**: thread-pool pressure from sync-over-async socket emulation.
- **Ch12**: `SearchValues`/`IndexOfAny` powering `Uri` delimiter scanning.
- **Ch14**: the same overlapped vs sync-mode-at-open trade-off for files and pipes.
- **Ch18**: `X500DistinguishedName`, client-cert chains and TLS crypto costs.
- **Ch19**: `stackalloc` + `Span<IntPtr>` interop replacing heap arrays.
- **Ch20**: async state machines underlying `ConnectAsync`/`ReadAsync`.
- **RFC 8305 (Happy Eyeballs v2)**: https://www.rfc-editor.org/rfc/rfc8305.html
- **`SocketsHttpHandler.ConnectCallback`**: https://learn.microsoft.com/dotnet/api/system.net.http.socketshttphandler.connectcallback

## Key PRs
- `dotnet/runtime#106374`: `ConnectAlgorithm.Parallel` dual-stack connect.
- `dotnet/runtime#124200`: restore blocking mode after `ConnectAsync` (Unix).
- `dotnet/runtime#124997`: lock-free copy-on-write Winsock extension-function cache.
- `dotnet/runtime#123904` / `#123905`: `SslStream` span CA names; `stackalloc` client-cert chain (macOS).
- `dotnet/runtime#128245`: zero-copy custom OpenSSL BIO for `SslStream` (Linux).
- `dotnet/runtime#122676`: precomputed `Accept-Encoding`, leaner decompression headers.
- `dotnet/runtime#124963`: cached `MultipartContent` delimiters.
- `dotnet/runtime#122677` / `#131142` / `#123034`: HTTP/3 trailers direct; H2/H3 eviction via spans; `DumpHeaders` params span.
- `dotnet/runtime#124433` / `#119435`: `Uri` delimiter + reserved-char scanning via `SearchValues`.
- `dotnet/runtime#121270` / `#122038`: `Uri` ASCII alnum fast path; single-builder normalization.
