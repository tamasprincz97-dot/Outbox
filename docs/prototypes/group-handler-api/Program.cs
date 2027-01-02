using System.Reflection;
const int N = 16;
var deliveries = Enumerable.Range(0, N).Select(i => new Delivery { MessageId = Guid.NewGuid(), CorrelationId = Guid.NewGuid() }).ToArray();
var messages = Enumerable.Range(0, N).Select(i => new OrderPlaced(Guid.NewGuid(), "sku" + i % 4)).ToArray();
var batch = new Batch();
static ValueTask<Dictionary<string, int>> Read(string[] skus, CancellationToken ct) => new(skus.Where(s => s != "sku3").ToDictionary(s => s, _ => 1));
{
    var slots = messages.Select((m, i) => new OptionA.Slot<OrderPlaced> { Message = m, Id = deliveries[i].MessageId, Delivery = deliveries[i] }).ToArray();
    var context = new OptionA.MessageContext(batch, null, null); var group = new OptionA.MessageGroup<OrderPlaced>(slots, N, context);
    await new OptionA.ShipOrders(Read).HandleAsync(group, context, default);
    var kept = group[1]; context.Close(); group.Close();
    Console.WriteLine($"A: statements {batch.Statements.Count}, events {batch.Events.Count}, failed {slots.Count(s => s.Reason is not null)}; after close: {Try(() => kept.Publish(new OrderShipped(default)))} / {Try(() => _ = kept.Message)}");
}
batch = new();
{
    var slots = messages.Select((m, i) => new OptionB.Slot<OrderPlaced> { Message = m, Id = deliveries[i].MessageId, Delivery = deliveries[i] }).ToArray();
    var group = new OptionB.MessageGroup<OrderPlaced>(slots, N, batch);
    await new OptionB.ShipOrders(Read).HandleAsync(group, default);
    var kept = group[1]; group.Close();
    Console.WriteLine($"B: statements {batch.Statements.Count}, events {batch.Events.Count}, failed {slots.Count(s => s.Reason is not null)}; after close: {Try(() => kept.Publish(new OrderShipped(default)))} / {Try(() => _ = kept.Message)}");
}
static string Try(Action a) { try { a(); return "no error"; } catch (Exception e) { return e.Message; } }

foreach (var option in new[] { "OptionA", "OptionB" })
{
    var types = typeof(Batch).Assembly.GetExportedTypes().Where(t => t.Namespace == option && t.Name is not ("Helpers" or "ShipOrders")).ToArray();
    Console.WriteLine($"{option}: {types.Length} public types: {string.Join("; ", types.Select(t => $"{t.Name}({Members(t)})"))}");
}
static int Members(Type t) => t.GetMembers(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly).Count(m => m is PropertyInfo || (m is MethodInfo { IsSpecialName: false } && m.Name is not ("Close" or "ToString")) || m is ConstructorInfo { DeclaringType.Name: "RecordedSql" });

Measure("A reused storage (context + view)", ReuseA()); Measure("A new storage", NewA()); Measure("B reused storage (view only)", ReuseB()); Measure("B new storage", NewB());
Measure("today's MessageContext alone (fields of MessageContext.cs)", () => Sink.O = new OptionA.MessageContext(batch, Guid.Empty, null));
var ga = new OptionB.MessageGroup<OrderPlaced>(new OptionB.Slot<OrderPlaced>[N], N, batch);
Measure("foreach over the class (struct enumerator)", () => { foreach (var one in ga) Sink.N += one.Message is null ? 1 : 0; });
Measure("foreach over IReadOnlyList / start of LINQ (boxed)", () => { foreach (var one in (IReadOnlyList<OptionB.GroupMessage<OrderPlaced>>)ga) Sink.N++; });
Measure("group.Select(MessageId).ToArray()", () => Sink.O = ga.Select(one => one.MessageId).ToArray());
Measure("new Guid[16] alone", () => Sink.O = new Guid[N]);
Action ReuseA() { var s = new OptionA.Slot<OrderPlaced>[N]; return () => { Fill(s); var c = new OptionA.MessageContext(batch, null, null); Sink.O = new OptionA.MessageGroup<OrderPlaced>(s, N, c); }; void Fill(OptionA.Slot<OrderPlaced>[] x) { for (var i = 0; i < N; i++) x[i] = new() { Message = messages[i], Id = deliveries[i].MessageId, Delivery = deliveries[i] }; } }
Action NewA() => () => { var s = new OptionA.Slot<OrderPlaced>[N]; var c = new OptionA.MessageContext(batch, null, null); Sink.O = new OptionA.MessageGroup<OrderPlaced>(s, N, c); };
Action ReuseB() { var s = new OptionB.Slot<OrderPlaced>[N]; return () => Sink.O = new OptionB.MessageGroup<OrderPlaced>(s, N, batch); }
Action NewB() => () => Sink.O = new OptionB.MessageGroup<OrderPlaced>(new OptionB.Slot<OrderPlaced>[N], N, batch);
static void Measure(string what, Action a) { a(); a(); var b = GC.GetAllocatedBytesForCurrentThread(); for (var i = 0; i < 1000; i++) a(); var x = (GC.GetAllocatedBytesForCurrentThread() - b) / 1000.0; Console.WriteLine($"{x,7:F0} B a run, {x / N,5:F1} B a message: {what}"); }
static class Sink { internal static object? O; internal static int N; }
