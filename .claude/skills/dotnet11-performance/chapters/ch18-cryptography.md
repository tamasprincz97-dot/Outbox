# Chapter 18: Cryptography (and What's Next)
<!-- source: performance-improvements-in-net-11.md lines 7984-8332 -->

## Core Idea
In .NET 11 most crypto speedups come from work around the math, not the math itself: parsing ASN.1 without allocating reader objects, vectorizing ASN.1 string validation, keeping hash state on the stack for one-shot hashing, reusing one native cipher per AES key-wrap, and caching CRLs and AIA downloads during chain building. Adopt `ValueAsnReader` for your own ASN.1 parsing; the rest is free on upgrade.

## Frameworks Introduced
- **`ValueAsnReader`** (`dotnet/runtime#125254`, applied in `#125346`, `#125528`)
  - When it applies: reading nested ASN.1 (DER/BER/CER) structures: certificates, keys, PKCS/CMS.
  - How: a span-based `ref struct` counterpart to `AsnReader`. `ReadSequence()` returns another `ValueAsnReader` over the same bytes instead of allocating a new reader object. #125346 moves selected RSA, PKCS/CMS, ECC, and X.509 decoders to it; #125528 carries it through generated key loaders so layers pass views of the original data by reference.
  - Limits: `ref struct` rules apply (no fields in classes, no boxing, no `await` across it).
- **Vectorized ASN.1 character-string validation/transcoding**
  - `IA5String` (ASCII) and `VisibleString` (space through `~`): check and copy many chars at once (`dotnet/runtime#131109`).
  - Big-endian UCS-2 `BMPString`: same approach (`dotnet/runtime#131170`).
  - Non-contiguous sets `PrintableString`, `NumericString`: classify a vector of chars against multiple accepted ranges, fall back to scalar only where needed (`dotnet/runtime#131616`).
  - When it applies: `AsnDecoder.TryReadCharacterString`, `AsnWriter.WriteCharacterString`, and everything built on them (X.509 names, etc.).
- **One-shot internal SHA-1** (`dotnet/runtime#120674`)
  - When it applies: non-secret compatibility hashing where all input is available, e.g. `AssemblyName.GetPublicKeyToken()`.
  - How: hash state, work area, and padding buffer live on the stack; no reusable hasher object.
  - Limits: internal implementation for non-security uses. SHA-1 is not suitable for security decisions such as signing new content.
- **Native cipher reuse in AES key wrap** (`dotnet/runtime#129921` Windows, @vcsjones; `#129911` Apple)
  - When it applies: `Aes.EncryptKeyWrapPadded` / `TryDecryptKeyWrapPadded` on Windows and Apple platforms.
  - How: .NET 10 created a native AES cipher, processed one block, and destroyed it, for every one of the many AES steps in a wrap (count grows with key-material size). .NET 11 creates one native cipher per wrap/unwrap and reuses it.
- **In-memory CRL cache on Linux** (`dotnet/runtime#123562`)
  - When it applies: X.509 chain building with revocation checking on Linux.
  - How: previously a disk-persisted CRL still had to be opened, read, parsed, and wrapped in a new native handle on every chain build. Now a bounded in-memory cache of parsed CRLs reuses the native handle; LRU eviction plus GC-assisted aging prevent unbounded retention.
- **Shared AIA downloads** (`dotnet/runtime#130456`)
  - When it applies: concurrent chain builds that discover the same missing issuer via Authority Information Access URLs.
  - How: reuses the CRL cache infrastructure so concurrent builds share one async download. Failed downloads are not cached; old successful responses refresh in the background. Linux now caps each chain build at two AIA downloads, matching Windows.

## Key Concepts
- **ASN.1 / DER**: binary, nested data-description format behind certificates and keys; DER is the canonical encoding rule set.
- **`AsnReader`**: class-based reader; each `ReadSequence()` allocates a new reader.
- **`ValueAsnReader`**: `ref struct` reader over a span; nested reads allocate nothing.
- **Restricted ASN.1 string types**: `IA5String`, `VisibleString`, `PrintableString`, `NumericString`, `BMPString`; decoding/encoding must validate every char.
- **AES key wrap (padded)**: AES-based construction for encrypting key material for storage/transport; applies AES many times per wrap.
- **CRL**: certificate revocation list, downloaded and checked during chain building.
- **AIA**: certificate extension naming a URL where a missing issuer certificate can be fetched.

## Mental Models
- Use `ValueAsnReader` when you parse ASN.1 in a hot path or walk deep nesting; think of it as `Utf8JsonReader` for ASN.1: a cursor over borrowed bytes.
- Think of the crypto wins as "stop paying setup per block/per call": native handles, hasher objects, readers, and CRL parses are now created once and reused.
- Think of chain building as I/O-bound on Linux: caching CRL handles and deduplicating AIA fetches matter more than signature-verify speed for throughput.

## Anti-patterns
- **Allocating `AsnReader` per nested sequence in hot parsing**: 240 B and 2.5x slower than `ValueAsnReader` for a tiny 3-element structure.
- **Writing your own ASN.1 string validators**: `AsnDecoder`/`AsnWriter` are now vectorized (3.5x to 11x faster).
- **Using SHA-1 for anything security-relevant**: the one-shot path exists only for compatibility identifiers like public-key tokens.
- **Caching your own native AES handles to work around slow key wrap**: no longer needed; one native cipher is reused per operation in .NET 11.
- **Building an app-level CRL/AIA dedup cache on Linux**: the platform now does bounded caching and download sharing.

## Code Examples
```csharp
// dotnet run -c Release -f net11.0 --filter "*"
[MemoryDiagnoser(false), HideColumns("Job", "Error", "StdDev", "Median", "RatioSD")]
public class Benchmarks
{
    private static readonly byte[] s_der =
    [
        0x30, 0x0F,
        0x30, 0x03, 0x02, 0x01, 0x01,
        0x30, 0x03, 0x02, 0x01, 0x02,
        0x30, 0x03, 0x02, 0x01, 0x03,
    ];

    [Benchmark]
    public int ReadWithValueAsnReader()
    {
        ValueAsnReader outer = new(s_der, AsnEncodingRules.DER);
        ValueAsnReader sequence = outer.ReadSequence();
        int count = 0;

        while (sequence.HasData)
        {
            ValueAsnReader child = sequence.ReadSequence();
            _ = child.ReadIntegerBytes();
            child.ThrowIfNotEmpty();
            count++;
        }

        outer.ThrowIfNotEmpty();
        return count;
    }
}
```
- **What it demonstrates**: the migration from `AsnReader` is a type swap (`AsnReader` to `ValueAsnReader`); the call shape (`ReadSequence`, `HasData`, `ReadIntegerBytes`, `ThrowIfNotEmpty`) is the same.

```csharp
[Benchmark]
public int Read()
{
    AsnDecoder.TryReadCharacterString(
        _encoded,
        _destination,
        AsnEncodingRules.DER,
        UniversalTagNumber.VisibleString,
        out _,
        out int charsWritten);
    return charsWritten;
}

[Benchmark]
public int Write()
{
    _writer.Reset();
    _writer.WriteCharacterString(UniversalTagNumber.VisibleString, s_text); // s_text = new('A', 1024)
    return _writer.GetEncodedLength();
}
```
- **What it demonstrates**: existing `AsnDecoder`/`AsnWriter` calls get the vectorized validation with no code change.

## Reference Tables
| Method | Runtime | Mean | Ratio | Allocated |
| --- | --- | --- | --- | --- |
| AsnReader (nested, baseline) | .NET 11.0 | 79.81 ns | 1.00 | 240 B |
| ValueAsnReader (nested) | .NET 11.0 | 31.05 ns | 0.39 | – |
| VisibleString Read (1,024 chars) | .NET 10.0 / 11.0 | 1.243 μs / 112.7 ns | 0.091 | |
| VisibleString Write | .NET 10.0 / 11.0 | 1.556 μs / 152.8 ns | 0.098 | |
| PrintableString Read | .NET 10.0 / 11.0 | 1.242 μs / 263.9 ns | 0.21 | |
| PrintableString Write | .NET 10.0 / 11.0 | 1.555 μs / 428.3 ns | 0.28 | |
| GetPublicKeyToken | .NET 10.0 / 11.0 | 1.458 μs / 721.4 ns | 0.49 | 664 B / 296 B |
| EncryptKeyWrapPadded (4 KB) | .NET 10.0 / 11.0 | 2.497 ms / 111.3 μs | 0.045 | 264 KB / 88 B |
| DecryptKeyWrapPadded (4 KB) | .NET 10.0 / 11.0 | 2.473 ms / 123.5 μs | 0.050 | 264 KB / 88 B |

Non-contiguous sets (`PrintableString`) gain less than single-range sets (`VisibleString`) because each vector is checked against multiple ranges with scalar fallback.

## Worked Example
`Aes.EncryptKeyWrapPadded` on 4,096 bytes of key material with a reused AES-256 `Aes` instance (Windows/Apple):
1. Code: `_aes.EncryptKeyWrapPadded(_plaintext, _encryptDestination);` with `_ciphertext` sized by `Aes.GetKeyWrapPaddedLength(4096)`.
2. .NET 10: the public `Aes` object is reused, but internally every single-block AES step inside the wrap goes through a general helper that creates a native cipher, processes one block, and destroys it. With 4 KB of input that is a very large number of create/destroy pairs: 2.497 ms and 264 KB allocated.
3. .NET 11: one native cipher is created per wrap/unwrap and reused for every step: 111.3 μs (22x faster) and 88 B allocated.

## Key Takeaways
1. Switch hot ASN.1 parsing from `AsnReader` to `ValueAsnReader`: same call shape, zero allocation, ~2.5x faster on nested structures.
2. Rely on `AsnDecoder`/`AsnWriter` for restricted string types; they are now 3.5x to 11x faster.
3. AES key wrap/unwrap on Windows and Apple is ~20x faster; no workaround caching needed.
4. On Linux, repeated revocation checks and concurrent chain builds get cheaper and bounded (CRL cache, shared AIA downloads, max two AIA downloads per chain).
5. Do not reach for SHA-1 for security; the new fast path is for compatibility identifiers only.
6. What's next: try the .NET 11 release candidate, measure your own workloads, and report regressions and missing optimizations to dotnet/runtime.

## Connects To
- **Ch 6**: vectorized range classification behind the ASN.1 string speedups.
- **Ch 11**: span-based, `ref struct` APIs; ASCII validation/transcoding primitives.
- **Ch 15**: TLS handshakes trigger chain building, CRL checks, and AIA fetches.
- **Ch 16**: `ValueAsnReader` mirrors the `Utf8JsonReader` cursor design.
- **Ch 19**: safe span-based parsing over borrowed bytes instead of unsafe pointer walks.
- **`System.Formats.Asn1`**: https://learn.microsoft.com/dotnet/api/system.formats.asn1

## Key PRs
- `dotnet/runtime#125254` — adds `ValueAsnReader` (`ref struct`, span-based).
- `dotnet/runtime#125346` — RSA, PKCS/CMS, ECC, X.509 decoders use `ValueAsnReader`.
- `dotnet/runtime#125528` — generated key loaders pass data views by reference.
- `dotnet/runtime#131109` — vectorized `IA5String` / `VisibleString`.
- `dotnet/runtime#131170` — vectorized `BMPString`.
- `dotnet/runtime#131616` — vectorized `PrintableString` / `NumericString`.
- `dotnet/runtime#120674` — stack-based one-shot SHA-1 for `GetPublicKeyToken`.
- `dotnet/runtime#129921` / `#129911` — one native AES cipher per key wrap (Windows / Apple).
- `dotnet/runtime#123562` — bounded in-memory parsed-CRL cache on Linux.
- `dotnet/runtime#130456` — shared async AIA downloads; Linux cap of two per chain.
