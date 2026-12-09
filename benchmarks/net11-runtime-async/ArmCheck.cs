// The arm check of the .NET 11 runtime-async benchmark (docs/performance/net11-runtime-async-plan-2026-12-09.md):
// how the compiler lowered every method with an [AsyncMethodBuilder] attribute in the loaded Princz.* assemblies and the
// host, plus the three shared-pool publishers and OutboxDispatcher's publish methods by name. Linked into
// benchmarks/Outbox.Comparisons, benchmarks/Outbox.EndToEnd and Princz.Outbox.Benchmark; matrix.py compares it with the
// plan's arm table before a run counts.
//
// Every assembly, Princz.* or third party, also gets a census (review B5, docs/performance/net11-runtime-async-review-
// 2026-12-09.md): its TargetFrameworkAttribute, MVID and the number of methods of each lowering over all its methods, not
// only those with a builder attribute. That is what shows a library's unattributed async methods turning runtime async
// (N10) and Dekaf's net11.0 package asset being a runtime-async build (N1). A type or a reference that does not load is
// recorded as a load gap instead of being skipped (N19).

using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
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

    /// <summary>
    /// The client libraries whose own lowering can differ between arms: a package may carry a net11.0 asset built with
    /// runtime async (Dekaf 1.29.0 does). An entry ending in '*' or '.' matches as a name prefix, any other exactly.
    /// AMQPNetLite's assembly is Amqp.Net.
    /// </summary>
    private static readonly string[] ThirdPartyNames = ["Dekaf*", "NATS.Client.", "RabbitMQ.AMQP.Client", "Amqp.Net", "Npgsql"];

    /// <summary>How many distinct loader messages a load gap keeps.</summary>
    private const int LoaderMessages = 5;

    internal sealed record MethodLowering(string Assembly, string Type, string Method, string Lowering, string? Builder);

    /// <param name="Name">The assembly's simple name.</param>
    /// <param name="RuntimeAsync">The OutboxRuntimeAsync switch it was built with; null for a third-party assembly.</param>
    /// <param name="PublisherBuilder">The OutboxPublisherBuilder switch it was built with; null for a third-party assembly.</param>
    /// <param name="Version">AssemblyInformationalVersion, else the assembly version.</param>
    /// <param name="TargetFramework">TargetFrameworkAttribute.FrameworkName, e.g. ".NETCoreApp,Version=v11.0".</param>
    /// <param name="Mvid">The manifest module's MVID: two arms that load the same binary report the same value.</param>
    /// <param name="Methods">Every method declared by every loadable type, nested and compiler-generated types included.</param>
    /// <param name="AsyncStateMachineMethods">Those with [AsyncStateMachine]: classic state-machine lowering.</param>
    /// <param name="RuntimeAsyncMethods">Those with MethodImpl 0x2000: runtime-async lowering.</param>
    /// <param name="UnloadableTypes">Types GetTypes could not load; their methods are missing from every count.</param>
    internal sealed record AssemblyCensus(string Name, string? RuntimeAsync, string? PublisherBuilder, string? Version,
        string? TargetFramework, Guid Mvid, int Methods, int AsyncStateMachineMethods, int RuntimeAsyncMethods, int UnloadableTypes);

    /// <param name="Assembly">The assembly whose types, or the reference that, did not load.</param>
    /// <param name="Kind">"types" (ReflectionTypeLoadException) or "reference" (Assembly.Load failed).</param>
    /// <param name="Count">Types not loaded, or 1 for a reference.</param>
    /// <param name="Messages">The first distinct loader messages.</param>
    internal sealed record LoadGap(string Assembly, string Kind, int Count, string[] Messages);

    /// <param name="Framework">RuntimeInformation.FrameworkDescription.</param>
    /// <param name="Assemblies">Each Princz.* assembly and the host: the switches it was built with and its census.</param>
    /// <param name="Publishers">The three publisher methods that carry a builder attribute.</param>
    /// <param name="Dispatcher">OutboxDispatcher's publish methods.</param>
    /// <param name="PooledLowerings">Every other library method with a builder attribute, counted by lowering.</param>
    /// <param name="Pooled">Those methods one by one.</param>
    /// <param name="HostLowerings">The builder-attributed methods of a host outside Princz.* (Outbox.Comparisons,
    /// Outbox.EndToEnd), counted by lowering. They are harness code and are kept out of Pooled (review B19).</param>
    /// <param name="Host">Those methods one by one.</param>
    /// <param name="ThirdParty">The census of each client library the Princz.* assemblies reference: Dekaf*, NATS.Client.*,
    /// RabbitMQ.AMQP.Client, Amqp.Net (AMQPNetLite) and Npgsql.</param>
    /// <param name="LoadGaps">Every type or reference that did not load; when not empty, the counts are incomplete.</param>
    internal sealed record Report(string Framework, AssemblyCensus[] Assemblies, MethodLowering[] Publishers,
        MethodLowering[] Dispatcher, SortedDictionary<string, int> PooledLowerings, MethodLowering[] Pooled,
        SortedDictionary<string, int> HostLowerings, MethodLowering[] Host, AssemblyCensus[] ThirdParty, LoadGap[] LoadGaps);

    /// <summary>"stateMachine", "runtimeAsync" or "none" (not an async method).</summary>
    public static string Lowering(MethodInfo method) =>
        method.IsDefined(typeof(AsyncStateMachineAttribute), false) ? "stateMachine"
        : (method.MethodImplementationFlags & RuntimeAsyncFlag) != 0 ? "runtimeAsync"
        : "none";

    public static string? Builder(MethodInfo method) =>
        method.GetCustomAttribute<AsyncMethodBuilderAttribute>(false)?.BuilderType?.Name;

    public static Report Collect()
    {
        var gaps = new List<LoadGap>();
        var entry = Assembly.GetEntryAssembly() ?? typeof(ArmCheck).Assembly;
        var (princz, thirdParty) = LoadAssemblies(entry, gaps);
        // A host outside Princz.* is harness code: its builder-attributed methods are reported apart from the library's.
        var hostName = IsPrincz(entry.GetName().Name) ? null : entry.GetName().Name;
        var withBuilder = new List<MethodLowering>();
        var named = new List<MethodLowering>();
        var host = new List<MethodLowering>();
        var assemblies = new List<AssemblyCensus>();
        foreach (var assembly in princz)
        {
            var name = assembly.GetName().Name!;
            var (types, unloadable) = TypesOf(assembly, gaps);
            foreach (var type in types)
            {
                foreach (var method in type.GetMethods(Declared))
                {
                    var builder = Builder(method);
                    var isNamed = Publishers.Contains((type.FullName!, method.Name)) || Dispatcher.Contains((type.FullName!, method.Name));
                    if (builder is null && !isNamed) continue;
                    var lowering = new MethodLowering(name, type.FullName ?? type.Name, method.Name, Lowering(method), builder);
                    (isNamed ? named : name == hostName ? host : withBuilder).Add(lowering);
                }
            }

            assemblies.Add(Census(assembly, types, unloadable, Metadata(assembly, "OutboxRuntimeAsync"), Metadata(assembly, "OutboxPublisherBuilder")));
        }

        var publishers = named.Where(m => m.Builder is not null && Publishers.Contains((m.Type, m.Method))).ToArray();
        var dispatcher = named.Where(m => Dispatcher.Contains((m.Type, m.Method))).ToArray();
        var pooled = withBuilder.Concat(named.Where(m => m.Builder is not null && !Publishers.Contains((m.Type, m.Method))))
            .OrderBy(m => m.Assembly).ThenBy(m => m.Type).ThenBy(m => m.Method).ToArray();
        var hostMethods = host.OrderBy(m => m.Type).ThenBy(m => m.Method).ToArray();
        var thirdPartyCensus = thirdParty.Select(a =>
        {
            var (types, unloadable) = TypesOf(a, gaps);
            return Census(a, types, unloadable, null, null);
        }).OrderBy(a => a.Name, StringComparer.Ordinal).ToArray();
        return new Report(RuntimeInformation.FrameworkDescription, [.. assemblies.OrderBy(a => a.Name, StringComparer.Ordinal)],
            publishers, dispatcher, CountByLowering(pooled), pooled, CountByLowering(hostMethods), hostMethods, thirdPartyCensus,
            [.. gaps.OrderBy(g => g.Assembly, StringComparer.Ordinal).ThenBy(g => g.Kind, StringComparer.Ordinal)]);
    }

    public static string Json(bool indented = true) =>
        JsonSerializer.Serialize(Collect(), new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = indented });

    private static SortedDictionary<string, int> CountByLowering(IEnumerable<MethodLowering> methods)
    {
        var counts = new SortedDictionary<string, int>();
        foreach (var method in methods) counts[method.Lowering] = counts.GetValueOrDefault(method.Lowering) + 1;
        return counts;
    }

    private static AssemblyCensus Census(Assembly assembly, Type[] types, int unloadable, string? runtimeAsync, string? publisherBuilder)
    {
        int methods = 0, stateMachine = 0, runtimeAsyncMethods = 0;
        foreach (var type in types)
        {
            foreach (var method in type.GetMethods(Declared))
            {
                methods++;
                if (method.IsDefined(typeof(AsyncStateMachineAttribute), false)) stateMachine++;
                if ((method.MethodImplementationFlags & RuntimeAsyncFlag) != 0) runtimeAsyncMethods++;
            }
        }

        var name = assembly.GetName();
        var version = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? name.Version?.ToString();
        return new AssemblyCensus(name.Name!, runtimeAsync, publisherBuilder, version,
            assembly.GetCustomAttribute<TargetFrameworkAttribute>()?.FrameworkName, assembly.ManifestModule.ModuleVersionId,
            methods, stateMachine, runtimeAsyncMethods, unloadable);
    }

    private static string? Metadata(Assembly assembly, string key) =>
        assembly.GetCustomAttributes<AssemblyMetadataAttribute>().FirstOrDefault(a => a.Key == key)?.Value;

    private static bool IsPrincz(string? name) => name is not null && name.StartsWith("Princz.", StringComparison.Ordinal);

    private static bool IsThirdParty(string name) => ThirdPartyNames.Any(pattern =>
        pattern.EndsWith('*') ? name.StartsWith(pattern[..^1], StringComparison.Ordinal)
        : pattern.EndsWith('.') ? name.StartsWith(pattern, StringComparison.Ordinal)
        : name == pattern);

    /// <summary>
    /// The entry assembly and every Princz.* assembly it references, directly or not, loaded now; and every third-party
    /// client library those reference, directly or through another such library. A reference that does not load is a
    /// load gap.
    /// </summary>
    private static (List<Assembly> Princz, List<Assembly> ThirdParty) LoadAssemblies(Assembly entry, List<LoadGap> gaps)
    {
        var found = new Dictionary<string, Assembly>(StringComparer.Ordinal) { [entry.GetName().Name!] = entry };
        var thirdParty = new Dictionary<string, Assembly>(StringComparer.Ordinal);
        var pending = new Queue<Assembly>([entry]);
        foreach (var loaded in AppDomain.CurrentDomain.GetAssemblies())
        {
            if (loaded.GetName().Name is { } name && IsPrincz(name) && found.TryAdd(name, loaded))
                pending.Enqueue(loaded);
        }

        while (pending.TryDequeue(out var assembly))
        {
            foreach (var reference in assembly.GetReferencedAssemblies())
            {
                if (reference.Name is not { } name) continue;
                var isPrincz = IsPrincz(name);
                if (isPrincz ? found.ContainsKey(name) : !IsThirdParty(name) || thirdParty.ContainsKey(name)) continue;
                Assembly loaded;
                try { loaded = Assembly.Load(reference); }
                catch (Exception e) when (e is FileNotFoundException or FileLoadException or BadImageFormatException)
                {
                    if (!gaps.Any(g => g.Assembly == name && g.Kind == "reference"))
                        gaps.Add(new LoadGap(name, "reference", 1, [$"{assembly.GetName().Name} -> {reference.FullName}: {e.Message}"]));
                    continue;
                }

                (isPrincz ? found : thirdParty)[name] = loaded;
                pending.Enqueue(loaded);
            }
        }

        return ([.. found.Values], [.. thirdParty.Values]);
    }

    /// <summary>The loadable types of an assembly and how many were not; a shortfall is recorded as a load gap.</summary>
    private static (Type[] Types, int Unloadable) TypesOf(Assembly assembly, List<LoadGap> gaps)
    {
        try { return (assembly.GetTypes(), 0); }
        catch (ReflectionTypeLoadException e)
        {
            var loaded = e.Types.OfType<Type>().ToArray();
            var unloadable = e.Types.Length - loaded.Length;
            gaps.Add(new LoadGap(assembly.GetName().Name!, "types", unloadable,
                [.. e.LoaderExceptions.OfType<Exception>().Select(x => x.Message).Distinct(StringComparer.Ordinal).Take(LoaderMessages)]));
            return (loaded, unloadable);
        }
    }
}
