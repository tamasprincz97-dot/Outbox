using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using Xunit;

namespace Princz.Outbox.Test.TestCases;

public sealed class SystemTextJsonWriterReuseTests
{
    /// <summary>The buffer path's writer takes its escaping and indentation from the serializer options, per instance.</summary>
    [Fact]
    public void BufferSerialization_HonoursTheEncoderAndIndentation_OfEachInstance()
    {
        var relaxed = new SystemTextJsonOutboxSerializer(new JsonSerializerOptions
        {
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping, WriteIndented = true,
        });
        var strict = new SystemTextJsonOutboxSerializer(new JsonSerializerOptions());
        var message = new Message(1, "<é>", null);
        foreach (var serializer in new[] { relaxed, strict, relaxed })
        {
            var buffer = new ArrayBufferWriter<byte>();
            serializer.Serialize(message, buffer);
            Assert.Equal(serializer.Serialize(message).Content, buffer.WrittenSpan.ToArray());
        }
        var written = new ArrayBufferWriter<byte>();
        relaxed.Serialize(message, written);
        Assert.Contains("<é>", System.Text.Encoding.UTF8.GetString(written.WrittenSpan));
        Assert.Contains("\n", System.Text.Encoding.UTF8.GetString(written.WrittenSpan));
    }

    /// <summary>
    /// The serializer keeps a copy of the options made at construction, so a change to the caller's instance afterwards
    /// reaches neither write path, and both still write the same bytes.
    /// </summary>
    [Fact]
    public void OptionsChangedAfterConstruction_ReachNeitherPath_AndBothPathsWriteTheSameBytes()
    {
        var options = new JsonSerializerOptions();
        var serializer = new SystemTextJsonOutboxSerializer(options);
        var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection().AddSystemTextJsonSerializer(options);
        options.Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping;
        options.WriteIndented = true;
        var registered = (SystemTextJsonOutboxSerializer)Assert.Single(services).ImplementationInstance!;
        var message = new Message(1, "<é>", null);

        foreach (var candidate in new[] { serializer, registered })
        {
            var buffer = new ArrayBufferWriter<byte>();
            candidate.Serialize(message, buffer);
            var bytes = candidate.Serialize(message).Content;
            Assert.Equal(bytes, buffer.WrittenSpan.ToArray());
            var objectBuffer = new ArrayBufferWriter<byte>();
            candidate.Serialize(message, typeof(Message), objectBuffer);
            Assert.Equal(bytes, objectBuffer.WrittenSpan.ToArray());
            Assert.Equal(bytes, candidate.Serialize(message, typeof(Message)).Content);
            var text = System.Text.Encoding.UTF8.GetString(bytes);
            Assert.DoesNotContain("<é>", text, StringComparison.Ordinal);
            Assert.DoesNotContain("\n", text, StringComparison.Ordinal);
        }
        Assert.False(options.IsReadOnly);
    }

    [Theory]
    [InlineData(512)]
    [InlineData(131072)]
    public void BufferSerialization_RepeatedCallsPreserveOptionsAndBytes(int textLength)
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            NumberHandling = JsonNumberHandling.WriteAsString | JsonNumberHandling.AllowReadingFromString
        };
        var serializer = new SystemTextJsonOutboxSerializer(options);
        var message = new Message(42, new string('x', textLength) + "<é>\n", null);
        var expected = serializer.Serialize(message).Content;
        var buffer = new ArrayBufferWriter<byte>();

        for (var i = 0; i < 3; i++)
        {
            buffer.Clear();
            Assert.Equal(OutboxContentEncoding.None, serializer.Serialize(message, buffer));
            Assert.Equal(expected, buffer.WrittenSpan.ToArray());
            Assert.Equal(message, serializer.Deserialize(buffer.WrittenSpan, typeof(Message), OutboxContentFormat.Json, OutboxContentEncoding.None));
        }

        buffer.Clear();
        serializer.Serialize(message, buffer);
        var boundary = buffer.WrittenCount;
        var next = message with { Id = 43 };
        serializer.Serialize(next, buffer);
        Assert.Equal(expected, buffer.WrittenSpan[..boundary].ToArray());
        Assert.Equal(serializer.Serialize(next).Content, buffer.WrittenSpan[boundary..].ToArray());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ConverterFailure_PreservesExceptionAndAllowsNextCall(bool disposeWriter)
    {
        var failure = new InvalidOperationException("converter failure");
        var options = new JsonSerializerOptions();
        options.Converters.Add(new CallbackConverter((writer, message) =>
        {
            writer.WriteStartObject();
            writer.WriteNumber("id", message.Id);
            if (message.Id < 0)
            {
                if (disposeWriter) writer.Dispose();
                throw failure;
            }
            writer.WriteEndObject();
        }));
        var serializer = new SystemTextJsonOutboxSerializer(options);

        for (var i = 0; i < 3; i++)
        {
            Assert.Same(failure, Assert.Throws<InvalidOperationException>(() =>
                serializer.Serialize(new Message(-1, "partial", null), new ArrayBufferWriter<byte>())));
            var output = new ArrayBufferWriter<byte>();
            serializer.Serialize(new Message(i, "valid", null), output);
            using var json = JsonDocument.Parse(output.WrittenMemory);
            Assert.Equal(i, json.RootElement.GetProperty("id").GetInt32());
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DestinationFailure_PreservesExceptionAndAllowsNextCall(bool failOnAdvance)
    {
        var failure = new IOException("destination failure");
        var serializer = new SystemTextJsonOutboxSerializer(new JsonSerializerOptions());
        var message = new Message(42, "value", null);
        Assert.Same(failure, Assert.Throws<IOException>(() =>
            serializer.Serialize(message, new ThrowingBuffer(failure, failOnAdvance))));

        var output = new ArrayBufferWriter<byte>();
        serializer.Serialize(message, output);
        Assert.Equal(message, serializer.Deserialize(output.WrittenSpan, typeof(Message), OutboxContentFormat.Json, OutboxContentEncoding.None));
    }

    /// <summary>A thread keeps its writer between calls; a writer a converter disposed is dropped, not handed out again.</summary>
    [Fact]
    public void Writer_IsReusedOnTheThread_UnlessAConverterDisposedIt()
    {
        var seen = new List<Utf8JsonWriter>();
        var options = new JsonSerializerOptions();
        options.Converters.Add(new CallbackConverter((writer, message) =>
        {
            seen.Add(writer);
            if (message.Id < 0)
            {
                writer.Dispose();
                throw new InvalidOperationException("disposed");
            }
            writer.WriteNumberValue(message.Id);
        }));
        var serializer = new SystemTextJsonOutboxSerializer(options);

        serializer.Serialize(new Message(1, "a", null), new ArrayBufferWriter<byte>());
        serializer.Serialize(new Message(2, "b", null), new ArrayBufferWriter<byte>());
        Assert.Throws<InvalidOperationException>(() => serializer.Serialize(new Message(-1, "c", null), new ArrayBufferWriter<byte>()));
        var output = new ArrayBufferWriter<byte>();
        serializer.Serialize(new Message(4, "d", null), output);

        Assert.Same(seen[0], seen[1]);
        Assert.Same(seen[0], seen[2]);
        Assert.NotSame(seen[2], seen[3]);
        Assert.Equal("4", System.Text.Encoding.UTF8.GetString(output.WrittenSpan));
    }

    [Fact]
    public void ConverterCanReenterSerializer_WithIndependentDestination()
    {
        var inner = new ArrayBufferWriter<byte>();
        var options = new JsonSerializerOptions();
        SystemTextJsonOutboxSerializer serializer = null!;
        options.Converters.Add(new CallbackConverter((writer, message) =>
        {
            writer.WriteStartObject();
            writer.WriteNumber("before", message.Id);
            serializer.Serialize(new[] { message.Id, message.Id + 1 }, inner);
            writer.WriteNumber("after", message.Id + 1);
            writer.WriteEndObject();
        }));
        serializer = new SystemTextJsonOutboxSerializer(options);
        var outer = new ArrayBufferWriter<byte>();

        serializer.Serialize(new Message(42, "outer", null), outer);

        Assert.Equal(new[] { 42, 43 }, JsonSerializer.Deserialize<int[]>(inner.WrittenSpan));
        using var json = JsonDocument.Parse(outer.WrittenMemory);
        Assert.Equal(42, json.RootElement.GetProperty("before").GetInt32());
        Assert.Equal(43, json.RootElement.GetProperty("after").GetInt32());
    }

    [Fact]
    public async Task ConcurrentCalls_KeepWriterStateIndependent()
    {
        using var barrier = new Barrier(4);
        var options = new JsonSerializerOptions();
        options.Converters.Add(new CallbackConverter((writer, message) =>
        {
            writer.WriteStartObject();
            writer.WriteNumber("id", message.Id);
            if (!barrier.SignalAndWait(TimeSpan.FromSeconds(10))) throw new TimeoutException("Concurrent serializers did not enter.");
            writer.WriteString("text", message.Text);
            writer.WriteEndObject();
        }));
        var serializer = new SystemTextJsonOutboxSerializer(options);
        var tasks = Enumerable.Range(0, 4).Select(id => Task.Factory.StartNew(() =>
        {
            var buffer = new ArrayBufferWriter<byte>();
            serializer.Serialize(new Message(id, "value-" + id, null), buffer);
            using var json = JsonDocument.Parse(buffer.WrittenMemory);
            Assert.Equal(id, json.RootElement.GetProperty("id").GetInt32());
            Assert.Equal("value-" + id, json.RootElement.GetProperty("text").GetString());
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default));

        await Task.WhenAll(tasks);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReturnedWriter_DoesNotRetainDestinationOrItsArray(bool converterFails)
    {
        var (destination, array, writer) = SerializeIntoCollectibleBuffer(converterFails);

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        Assert.False(destination.IsAlive);
        Assert.False(array.IsAlive);
        GC.KeepAlive(writer);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (WeakReference Destination, WeakReference Array, Utf8JsonWriter Writer) SerializeIntoCollectibleBuffer(bool converterFails)
    {
        var options = new JsonSerializerOptions();
        Utf8JsonWriter? usedWriter = null;
        options.Converters.Add(new CallbackConverter((writer, message) =>
        {
            usedWriter = writer;
            writer.WriteStartObject();
            if (converterFails) throw new InvalidOperationException("partial converter");
            writer.WriteNumber("id", message.Id);
            writer.WriteEndObject();
        }));
        var serializer = new SystemTextJsonOutboxSerializer(options);
        var buffer = new ArrayBufferWriter<byte>(131072);
        Assert.True(MemoryMarshal.TryGetArray((ReadOnlyMemory<byte>)buffer.GetMemory(), out var segment));
        var references = (new WeakReference(buffer), new WeakReference(segment.Array!));
        var message = new Message(42, "value", null);
        if (converterFails)
            Assert.Throws<InvalidOperationException>(() => serializer.Serialize(message, buffer));
        else
            serializer.Serialize(message, buffer);
        Assert.NotNull(usedWriter);
        return (references.Item1, references.Item2, usedWriter);
    }

    public sealed record Message(int Id, string Text, string? Optional);

    private sealed class CallbackConverter(Action<Utf8JsonWriter, Message> write) : JsonConverter<Message>
    {
        public override Message? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => throw new NotSupportedException();
        public override void Write(Utf8JsonWriter writer, Message value, JsonSerializerOptions options) => write(writer, value);
    }

    private sealed class ThrowingBuffer(IOException failure, bool failOnAdvance) : IBufferWriter<byte>
    {
        private readonly ArrayBufferWriter<byte> _buffer = new();
        public void Advance(int count) => throw failure;
        public Memory<byte> GetMemory(int sizeHint = 0) => failOnAdvance ? _buffer.GetMemory(sizeHint) : throw failure;
        public Span<byte> GetSpan(int sizeHint = 0) => failOnAdvance ? _buffer.GetSpan(sizeHint) : throw failure;
    }
}
