using System.Text.Json;
using Princz.Outbox.Compression.Zstd;
using ZstdSharp;

namespace Princz.Outbox.Test.TestUtils;

/// <summary>JSON compressed with three dictionaries: two that a service may know, and one that only a newer one has.</summary>
internal static class JsonZstd
{
    private static readonly string[] Words = ["amount", "customer", "delivery", "invoice", "order", "payment", "shipment", "warehouse"];

    internal static readonly byte[] Old = Train(1), Current = Train(2), Next = Train(3);

    internal static ZstdDictionaryOutboxSerializer Serializer(byte[] current, byte[][]? previous = null, int limit = ZstdDictionaryOutboxSerializer.DefaultMaxDecompressedBytes, JsonSerializerOptions? options = null) =>
        new(new SystemTextJsonOutboxSerializer(options ?? JsonSerializerOptions.Default), current, previous, limit);

    /// <summary>A frame that does not say how large it is, as a compressor of a stream writes it.</summary>
    internal static byte[] WithoutSize(ReadOnlySpan<byte> plain, byte[] dictionary)
    {
        var frame = new MemoryStream();
        using (var stream = new CompressionStream(frame, ZstdDictionaryOutboxSerializer.CompressionLevel))
        {
            stream.LoadDictionary(dictionary);
            stream.Write(plain);
        }
        return frame.ToArray();
    }

    private static byte[] Train(int seed)
    {
#pragma warning disable CA5394 // The same samples in every run.
        var random = new Random(seed);
        return ZstdOutboxDictionaries.Train(Enumerable.Range(0, 1_000).Select(i => JsonSerializer.SerializeToUtf8Bytes(new
        {
            Number = i, Text = string.Join(' ', Enumerable.Range(0, 20).Select(_ => Words[random.Next(Words.Length)] + random.Next(100))),
        })), maxBytes: 8 * 1024);
#pragma warning restore CA5394
    }
}
