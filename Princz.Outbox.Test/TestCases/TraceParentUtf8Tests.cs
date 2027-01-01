using System.Diagnostics;
using System.Text;
using Xunit;

namespace Princz.Outbox.Test.TestCases;

/// <summary>The UTF-8 parser must accept and reject exactly what the runtime's string parser does.</summary>
public sealed class TraceParentUtf8Tests
{
    public static TheoryData<string> Inputs =>
    [
        "00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01",
        "00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-00",
        "01-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01",
        "01-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01-extra",
        "ff-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01",
        "00-0AF7651916CD43DD8448EB211C80319C-B7AD6B7169203331-01",
        "00-00000000000000000000000000000000-b7ad6b7169203331-01",
        "00-0af7651916cd43dd8448eb211c80319c-0000000000000000-01",
        "00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-0g",
        "00_0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01",
        "00-0af7651916cd43dd8448eb211c80319c_b7ad6b7169203331-01",
        "00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331_01",
        "00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331",
        "00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01-",
        "",
    ];

    [Theory]
    [MemberData(nameof(Inputs))]
    public void TryParse_AnyInput_AgreesWithTheRuntimeParser(string traceParent)
    {
        var expectedOk = ActivityContext.TryParse(traceParent, null, isRemote: true, out var expected);

        var ok = TraceParentUtf8.TryParse(Encoding.UTF8.GetBytes(traceParent), out var actual);

        Assert.Equal(expectedOk, ok);
        if (ok) Assert.Equal(expected, actual);
    }

    [Fact]
    public void TryParse_ValidVersion00_AllocatesLessThanTheStringPath()
    {
        // ActivityTraceId and ActivitySpanId keep their hex text as strings, so both paths pay for those; only the string
        // path also makes the traceparent itself.
        var utf8 = "00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01"u8.ToArray();
        TraceParentUtf8.TryParse(utf8, out _);
        ActivityContext.TryParse(Encoding.UTF8.GetString(utf8), null, isRemote: true, out _);

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 1_000; i++) TraceParentUtf8.TryParse(utf8, out _);
        var bytesPath = GC.GetAllocatedBytesForCurrentThread() - before;
        before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 1_000; i++) ActivityContext.TryParse(Encoding.UTF8.GetString(utf8), null, isRemote: true, out _);
        var stringPath = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.True(bytesPath < stringPath, $"bytes {bytesPath} B, string {stringPath} B per 1000 parses");
    }
}
