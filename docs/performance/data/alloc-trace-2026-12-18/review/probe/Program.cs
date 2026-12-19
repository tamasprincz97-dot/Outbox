using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Globalization;
using System.Linq.Expressions;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using Outbox.EndToEnd;
using Princz.Outbox;
using Princz.Outbox.Serialization.MessagePack;
using Princz.Outbox.Transport.RabbitMqAmqp10;
using RabbitMQ.AMQP.Client.Impl;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;

// Bind the actual nonpublic entry points once. No reflection or delegate creation in measured loops.
const BindingFlags Hidden = BindingFlags.NonPublic | BindingFlags.Static;
var harness = typeof(BenchmarkEvent).Assembly.GetType("Outbox.EndToEnd.Program", true)!;
var settings = harness.GetNestedType("Settings", BindingFlags.NonPublic)!;
var workload = harness.GetNestedType("Workload", BindingFlags.NonPublic)!;
var context = (JsonSerializerContext)harness.Assembly.GetType("Outbox.EndToEnd.BenchmarkJsonContext", true)!
    .GetProperty("Default")!.GetValue(null)!;
var json = SystemTextJsonOutboxSerializer.CreateSourceGenerated(new JsonSerializerOptions(JsonSerializerDefaults.Web), context);
var cases = new List<(string Name, Func<int> Run)>();
foreach (var (codec, size) in new[] { ("json", 512), ("json", 8192), ("messagepack", 4096), ("messagepack", 8192) })
{
    IOutboxSerializer serializer = codec == "json" ? json : MessagePackOutboxSerializer.CreateRabbitMqDefault();
    string[] argsForRun = ["--broker", "rabbitmq", "--codec", codec, "--bytes", size.ToString(), "--messages", "1", "--warmup", "0"];
    var parsed = settings.GetMethod("Parse")!.Invoke(null, [argsForRun]);
    var text = harness.GetMethod("MakeText", Hidden)!.Invoke(null, [serializer, size]);
    var state = Activator.CreateInstance(workload, serializer, text, null, parsed)!;
    var row = ((Array)workload.GetProperty("Measured")!.GetValue(state)!).GetValue(0)!;
    var ev = (BenchmarkEvent)row.GetType().GetProperty("Message")!.GetValue(row)!;
    var body = serializer.Serialize(ev).Content;
    var contentType = (string)workload.GetProperty("ContentType")!.GetValue(state)!;
    var validate = workload.GetMethod("Validate")!.CreateDelegate<Func<Guid, string, ReadOnlyMemory<byte>, object>>(state);
    if (body.Length != size || validate(ev.OutboxMessageId, contentType, body) != row) throw new InvalidDataException();
    cases.Add(($"Validate {codec} {size}", () => validate(ev.OutboxMessageId, contentType, body) == row ? 1 : throw new InvalidDataException()));
}
var amqp = typeof(RabbitMqAmqp10OutboxPublisher).Assembly.GetType("Princz.Outbox.Transport.RabbitMqAmqp10.Amqp10Messages", true)!;
var create = amqp.GetMethod("Create", Hidden)!;
var encode = typeof(Amqp.Message).GetMethods(BindingFlags.Instance | BindingFlags.NonPublic)
    .Single(m => m.Name == "Encode" && m.GetParameters().Length == 2);
var native = Expression.Parameter(typeof(Amqp.Message));
var sendEncode = Expression.Lambda<Func<Amqp.Message, Amqp.ByteBuffer>>(Expression.Call(native, encode,
    Expression.Default(encode.GetParameters()[0].ParameterType), Expression.Constant(40)), native).Compile();
foreach (var size in new[] { 512, 8192 })
{
    var msg = new OutboxStoredMessage(OutboxMessageIds.New(), 1, new byte[size + 128].AsMemory(64, size), 0,
        OutboxContentFormat.Json, OutboxContentEncoding.None);
    var a = create.GetParameters().Select(p => (Expression)Expression.Default(p.ParameterType.IsByRef ?
        p.ParameterType.GetElementType()! : p.ParameterType)).ToArray();
    a[0] = Expression.Constant(msg);
    a[2] = Expression.Constant(json);
    a[3] = Expression.Constant("1");
    var build = Expression.Lambda<Func<AmqpMessage>>(Expression.Call(create, a)).Compile();
    var message = build().NativeMessage;
    Console.WriteLine($"AMQP body {size} buffer length {sendEncode(message).Buffer.Length} content type {message.Properties.ContentType}");
    cases.Add(($"AMQP build {size}", () => build().NativeMessage.Properties.MessageId.Length));
    cases.Add(($"AMQP encode {size}", () => sendEncode(message).Length));
    cases.Add(($"AMQP build+encode {size}", () => sendEncode(build().NativeMessage).Length));
}
var buf = new Amqp.ByteBuffer(256, true);
var key = new Amqp.Types.Symbol("x-basic-type");
var jsonSymbol = new Amqp.Types.Symbol("application/json");
cases.Add(("Two AMQP symbols", () => {
    buf.Reset();
    Amqp.Types.Encoder.WriteSymbol(buf, key, true);
    Amqp.Types.Encoder.WriteSymbol(buf, jsonSymbol, true);
    return buf.Length;
}));
typeof(OutboxInstrumentation).GetMethod("RecordDeadLetterCount", Hidden)!.Invoke(null, [1L]);
typeof(OutboxInstrumentation).GetProperty("PartitionHeadroomSeconds", Hidden)!.SetValue(null, 120d);
foreach (Instrument? gauge in new Instrument?[] { null, OutboxInstrumentation.DeadLetters,
    OutboxInstrumentation.PartitionHeadroom, OutboxInstrumentation.OldestPendingAge })
{
    var listener = new MeterListener();
    int observed = 0;
    listener.SetMeasurementEventCallback<long>((i, v, t, s) => observed++);
    listener.SetMeasurementEventCallback<double>((i, v, t, s) => observed++);
    if (gauge != null) listener.EnableMeasurementEvents(gauge);
    cases.Add((gauge?.Name ?? "empty listener", () => {
        var before = observed;
        listener.RecordObservableInstruments();
        if (observed - before != (gauge == null ? 0 : 1)) throw new InvalidOperationException();
        return observed - before;
    }));
}

Console.WriteLine($"runtime {Environment.Version}, server GC {System.Runtime.GCSettings.IsServerGC}");
long sink = 0;
const int n = 500;
var rounds = new List<double[]>();
var start = Stopwatch.StartNew();
do
{
    var result = new double[cases.Count];
    for (int j = 0; j < cases.Count; j++) {
        var op = cases[j].Run;
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < n; i++) sink += op();
        result[j] = (GC.GetAllocatedBytesForCurrentThread() - before) / (double)n;
    }
    rounds.Add(result);
    Thread.Sleep(200);
} while (start.Elapsed.TotalSeconds < 30 || rounds.Count < 5);
Console.WriteLine($"rounds {rounds.Count}, ops per round {n}, sink {sink}");
Console.WriteLine("case | final 5 rounds B/op");
for (int j = 0; j < cases.Count; j++)
    Console.WriteLine($"{cases[j].Name} | {string.Join(", ", rounds.TakeLast(5).Select(a => a[j]))}");
