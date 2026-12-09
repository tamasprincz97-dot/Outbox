// The arm check of the .NET 11 runtime-async benchmark (docs/performance/net11-runtime-async-plan-2026-12-09.md):
// how the compiler lowered every method with an [AsyncMethodBuilder] attribute in the loaded Princz.* assemblies and the
// host, plus the three shared-pool publishers and OutboxDispatcher's publish methods by name. Linked into
// benchmarks/Outbox.Comparisons, benchmarks/Outbox.EndToEnd and Princz.Outbox.Benchmark; matrix.py compares it with the
// plan's arm table before a run counts.

using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace Outbox.Net11RuntimeAsync;

internal static class ArmCheck
{
    /// <summary>MethodImplAttributes.Async: the method is lowered as runtime async.</summary>
    private const MethodImplAttributes RuntimeAsyncFlag = (MethodImplAttributes)0x2000;

    private const BindingFlags Declared = BindingFlags.DeclaredOnly | BindingFlags.Public | BindingFlags.NonPublic
        | BindingFlags.Instance | BindingFlags.Static;

    private static readonly (string Type, string Method)[] Publishers =
    [
        ("Princz.Outbox.Transport.RabbitMqAmqp10.RabbitMqAmqp10OutboxPublisher", "PublishCoreAsync"),
        ("Princz.Outbox.Transport.KafkaDekaf.KafkaDekafOutboxPublisher", "PublishAsync"),
        ("Princz.Outbox.Transport.Nats.NatsOutboxPublisher", "SendAsync"),
    ];

    private static readonly (string Type, string Method)[] Dispatcher =
    [
        ("Princz.Outbox.OutboxDispatcher", "PublishInWindowAsync"),
        ("Princz.Outbox.OutboxDispatcher", "PublishBatchAsync"),
        ("Princz.Outbox.OutboxDispatcher", "PublishAtAsync"),
    ];

    internal sealed record MethodLowering(string Assembly, string Type, string Method, string Lowering, string? Builder);

    internal sealed record AssemblySwitches(string Name, string? RuntimeAsync, string? PublisherBuilder);

    /// <param name="Framework">RuntimeInformation.FrameworkDescription.</param>
    /// <param name="Assemblies">The OutboxRuntimeAsync and OutboxPublisherBuilder each assembly was built with.</param>
    /// <param name="Publishers">The three publisher methods that carry a builder attribute.</param>
    /// <param name="Dispatcher">OutboxDispatcher's publish methods.</param>
    /// <param name="PooledLowerings">Every other method with a builder attribute, counted by lowering.</param>
    /// <param name="Pooled">Those methods one by one.</param>
    internal sealed record Report(string Framework, AssemblySwitches[] Assemblies, MethodLowering[] Publishers,
        MethodLowering[] Dispatcher, SortedDictionary<string, int> PooledLowerings, MethodLowering[] Pooled);

    /// <summary>"stateMachine", "runtimeAsync" or "none" (not an async method).</summary>
    public static string Lowering(MethodInfo method) =>
        method.IsDefined(typeof(AsyncStateMachineAttribute), false) ? "stateMachine"
        : (method.MethodImplementationFlags & RuntimeAsyncFlag) != 0 ? "runtimeAsync"
        : "none";

    public static string? Builder(MethodInfo method) =>
        method.GetCustomAttribute<AsyncMethodBuilderAttribute>(false)?.BuilderType?.Name;

    public static Report Collect()
    {
        var assemblies = LoadPrinczAssemblies();
        var withBuilder = new List<MethodLowering>();
        var named = new List<MethodLowering>();
        foreach (var assembly in assemblies)
        {
            foreach (var type in TypesOf(assembly))
            {
                foreach (var method in type.GetMethods(Declared))
                {
                    var builder = Builder(method);
                    var isNamed = Publishers.Contains((type.FullName!, method.Name)) || Dispatcher.Contains((type.FullName!, method.Name));
                    if (builder is null && !isNamed) continue;
                    var entry = new MethodLowering(assembly.GetName().Name!, type.FullName ?? type.Name, method.Name, Lowering(method), builder);
                    (isNamed ? named : withBuilder).Add(entry);
                }
            }
        }

        var publishers = named.Where(m => m.Builder is not null && Publishers.Contains((m.Type, m.Method))).ToArray();
        var dispatcher = named.Where(m => Dispatcher.Contains((m.Type, m.Method))).ToArray();
        var pooled = withBuilder.Concat(named.Where(m => m.Builder is not null && !Publishers.Contains((m.Type, m.Method))))
            .OrderBy(m => m.Assembly).ThenBy(m => m.Type).ThenBy(m => m.Method).ToArray();
        var counts = new SortedDictionary<string, int>();
        foreach (var method in pooled) counts[method.Lowering] = counts.GetValueOrDefault(method.Lowering) + 1;
        var switches = assemblies.Select(a => new AssemblySwitches(a.GetName().Name!, Metadata(a, "OutboxRuntimeAsync"),
            Metadata(a, "OutboxPublisherBuilder"))).OrderBy(a => a.Name).ToArray();
        return new Report(RuntimeInformation.FrameworkDescription, switches, publishers, dispatcher, counts, pooled);
    }

    public static string Json(bool indented = true) =>
        JsonSerializer.Serialize(Collect(), new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = indented });

    private static string? Metadata(Assembly assembly, string key) =>
        assembly.GetCustomAttributes<AssemblyMetadataAttribute>().FirstOrDefault(a => a.Key == key)?.Value;

    /// <summary>The entry assembly and every Princz.* assembly it references, directly or not, loaded now.</summary>
    private static List<Assembly> LoadPrinczAssemblies()
    {
        var entry = Assembly.GetEntryAssembly() ?? typeof(ArmCheck).Assembly;
        var found = new Dictionary<string, Assembly> { [entry.GetName().Name!] = entry };
        var pending = new Queue<Assembly>([entry]);
        foreach (var loaded in AppDomain.CurrentDomain.GetAssemblies())
        {
            if (loaded.GetName().Name is { } name && name.StartsWith("Princz.", StringComparison.Ordinal) && found.TryAdd(name, loaded))
                pending.Enqueue(loaded);
        }

        while (pending.TryDequeue(out var assembly))
        {
            foreach (var reference in assembly.GetReferencedAssemblies())
            {
                if (reference.Name is not { } name || !name.StartsWith("Princz.", StringComparison.Ordinal) || found.ContainsKey(name)) continue;
                var loaded = Assembly.Load(reference);
                found[name] = loaded;
                pending.Enqueue(loaded);
            }
        }

        return [.. found.Values];
    }

    private static IEnumerable<Type> TypesOf(Assembly assembly)
    {
        try { return assembly.GetTypes(); }
        catch (ReflectionTypeLoadException e) { return e.Types.OfType<Type>(); }
    }
}
