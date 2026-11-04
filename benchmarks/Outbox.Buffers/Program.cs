using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Running;

BenchmarkSwitcher.FromAssembly(typeof(ContentBufferBenchmarks).Assembly).Run(args);

/// <summary>Memory-only obtain/fill/release. No database, serialization, asynchronous ownership or broker work is timed.</summary>
[MemoryDiagnoser]
public unsafe class ContentBufferBenchmarks
{
    [Params(4608, 17408, 51200)] public int Size;
    [InlineArray(51200)] private struct InlineContent { private byte _first; }
    private sealed class InlineOwner { public InlineContent Content; }
    private InlineOwner _inline = null!;
    private byte[] _managedOwner = null!;
    private byte* _nativeOwner;

    [GlobalSetup]
    public void Setup()
    {
        _inline = new InlineOwner();
        _managedOwner = new byte[Size];
        _nativeOwner = (byte*)NativeMemory.Alloc((nuint)Size);
        if (_nativeOwner is null) throw new OutOfMemoryException();
    }
    [GlobalCleanup] public void Cleanup() => NativeMemory.Free(_nativeOwner);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Write(Span<byte> buffer)
    {
        buffer.Fill(0x5a);
        return Consume(buffer);
    }
    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.NoOptimization)]
    private static int Consume(ReadOnlySpan<byte> buffer) => buffer[0] + buffer[^1];

    [Benchmark(Baseline = true)]
    public int ArrayPoolUncleared()
    {
        var buffer = ArrayPool<byte>.Shared.Rent(Size);
        try { return Write(buffer.AsSpan(0, Size)); }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }
    [Benchmark]
    public int ArrayPoolCleared()
    {
        var buffer = ArrayPool<byte>.Shared.Rent(Size);
        try { return Write(buffer.AsSpan(0, Size)); }
        finally { ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
    }
    [Benchmark] public int NewManagedArray() => Write(new byte[Size]);
    [Benchmark] public int ReusedManagedOwner() => Write(_managedOwner);
    [Benchmark] public int ReusedInlineOwner() => Write(((Span<byte>)_inline.Content)[..Size]);
    [Benchmark] public int MemoryPoolShared()
    {
        using var owner = MemoryPool<byte>.Shared.Rent(Size);
        return Write(owner.Memory.Span[..Size]);
    }
    [Benchmark, SkipLocalsInit]
    public int BoundedStackalloc()
    {
        if (Size > 51200) throw new InvalidOperationException("This is a bounded synchronous experiment.");
        Span<byte> buffer = stackalloc byte[Size];
        return Write(buffer);
    }
    [Benchmark, SkipLocalsInit]
    public int InlineLocalUninitialized()
    {
        Unsafe.SkipInit(out InlineContent content);
        return Write(((Span<byte>)content)[..Size]);
    }
    [Benchmark] public int ReusedNativeOwner() => Write(new Span<byte>(_nativeOwner, Size));
    [Benchmark]
    public int NativeAllocateFree()
    {
        var buffer = (byte*)NativeMemory.Alloc((nuint)Size);
        if (buffer is null) throw new OutOfMemoryException();
        try { return Write(new Span<byte>(buffer, Size)); }
        finally { NativeMemory.Free(buffer); }
    }
}
