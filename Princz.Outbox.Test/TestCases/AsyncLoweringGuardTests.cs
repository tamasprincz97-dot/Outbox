using System.Reflection;
using System.Runtime.CompilerServices;
using Xunit;

namespace Princz.Outbox.Test.TestCases;

/// <summary>
/// How the compiler lowered the async methods that carry an <c>[AsyncMethodBuilder]</c> in every Princz.Outbox* assembly
/// this test project ships with (review backlog B4, docs/performance/net11-runtime-async-review-2026-12-09.md).
/// Under the .NET 11 runtime-async feature a method without <c>[RuntimeAsyncMethodGeneration(false)]</c> loses its
/// pooled builder, so every such method must carry the attribute with the argument its build switch asks for. These
/// facts bite on net10 too: a missing opt-out, a lost builder attribute or a renamed publisher fails here before any
/// .NET 11 build sees it. Ci/check-async-optout.py checks the same pairing in source over the whole repository.
/// </summary>
/// <remarks>
/// Set <c>OUTBOX_EXPECT_RUNTIME_ASYNC=1</c> on a leg that builds with runtime async on (OutboxTargetFramework=net11.0 and
/// OutboxRuntimeAsync other than off); the canaries then prove that the feature reached the compiler.
/// </remarks>
public sealed class AsyncLoweringGuardTests
{
    /// <summary>MethodImplAttributes.Async: the method is lowered as runtime async.</summary>
    private const MethodImplAttributes RuntimeAsyncFlag = (MethodImplAttributes)0x2000;

    private const string OptOutAttribute = "System.Runtime.CompilerServices.RuntimeAsyncMethodGenerationAttribute";

    private const BindingFlags Declared = BindingFlags.DeclaredOnly | BindingFlags.Public | BindingFlags.NonPublic
        | BindingFlags.Instance | BindingFlags.Static;

    /// <summary>
    /// Methods with a builder attribute per assembly, at 27db984 (78 in all). Change a number only on purpose, in the
    /// commit that adds or removes a pooled method, after giving the new method its opt-out.
    /// </summary>
    private static readonly SortedDictionary<string, int> s_inventory = new(StringComparer.Ordinal)
    {
        ["Princz.Outbox"] = 14,
        ["Princz.Outbox.Abstractions"] = 1,
        ["Princz.Outbox.Compression.Zstd"] = 0,
        ["Princz.Outbox.Persistence.EFCore"] = 7,
        ["Princz.Outbox.Persistence.Npgsql"] = 26,
        ["Princz.Outbox.Serialization.MemoryPack"] = 0,
        ["Princz.Outbox.Serialization.MessagePack"] = 0,
        ["Princz.Outbox.Transport.Kafka"] = 3,
        ["Princz.Outbox.Transport.KafkaDekaf"] = 6,
        ["Princz.Outbox.Transport.MassTransit"] = 1,
        ["Princz.Outbox.Transport.Nats"] = 2,
        ["Princz.Outbox.Transport.RabbitMq"] = 12,
        ["Princz.Outbox.Transport.RabbitMqAmqp10"] = 5,
        ["Princz.Outbox.Transport.Wolverine"] = 1,
    };

    /// <summary>The three shared-pool publishers; their opt-out follows OutboxAsyncLowering.PublisherRuntimeAsync.</summary>
    private static readonly (string Type, string Method)[] s_publishers =
    [
        ("Princz.Outbox.Transport.RabbitMqAmqp10.RabbitMqAmqp10OutboxPublisher", "PublishCoreAsync"),
        ("Princz.Outbox.Transport.KafkaDekaf.KafkaDekafOutboxPublisher", "PublishAsync"),
        ("Princz.Outbox.Transport.Nats.NatsOutboxPublisher", "SendAsync"),
    ];

    private static bool ExpectRuntimeAsync => Environment.GetEnvironmentVariable("OUTBOX_EXPECT_RUNTIME_ASYNC") == "1";

    private sealed record PooledMethod(Assembly Assembly, MethodInfo Method)
    {
        public string Name => $"{Method.DeclaringType!.FullName}.{Method.Name}";
    }

    /// <summary>Every Princz.Outbox* assembly next to the test assembly, except the test assembly itself.</summary>
    private static List<Assembly> LibraryAssemblies()
    {
        var self = typeof(AsyncLoweringGuardTests).Assembly.GetName().Name;
        return Directory.EnumerateFiles(AppContext.BaseDirectory, "Princz.Outbox*.dll")
            .Select(path => Assembly.Load(AssemblyName.GetAssemblyName(path)))
            .Where(assembly => assembly.GetName().Name != self)
            .OrderBy(assembly => assembly.GetName().Name, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>The methods with an <c>[AsyncMethodBuilder]</c>. GetTypes throws on a type that cannot load, on purpose.</summary>
    private static List<PooledMethod> PooledMethods(Assembly assembly) =>
        [.. assembly.GetTypes()
            .SelectMany(type => type.GetMethods(Declared))
            .Where(method => method.IsDefined(typeof(AsyncMethodBuilderAttribute), false))
            .Select(method => new PooledMethod(assembly, method))];

    private static List<PooledMethod> AllPooledMethods() => [.. LibraryAssemblies().SelectMany(PooledMethods)];

    private static string? Metadata(Assembly assembly, string key) =>
        assembly.GetCustomAttributes<AssemblyMetadataAttribute>().FirstOrDefault(a => a.Key == key)?.Value;

    private static bool IsPublisher(MethodInfo method) => s_publishers.Contains((method.DeclaringType!.FullName!, method.Name));

    /// <summary>The argument OutboxAsyncLowering gives the method under the switch its assembly was built with.</summary>
    private static bool ExpectedArgument(PooledMethod pooled)
    {
        var mode = Metadata(pooled.Assembly, "OutboxRuntimeAsync") ?? "off";
        return IsPublisher(pooled.Method) ? mode is "all" or "keepPooledButPublishers" : mode == "all";
    }

    /// <summary>The argument of the method's <c>[RuntimeAsyncMethodGeneration]</c>, or null without one.</summary>
    private static bool? OptOutArgument(MethodInfo method) =>
        method.GetCustomAttributesData()
            .Where(a => a.AttributeType.FullName == OptOutAttribute)
            .Select(a => (bool?)(bool)a.ConstructorArguments.Single().Value!)
            .SingleOrDefault();

    private static string Lowering(MethodInfo method) =>
        method.IsDefined(typeof(AsyncStateMachineAttribute), false) ? "stateMachine"
        : (method.MethodImplementationFlags & RuntimeAsyncFlag) != 0 ? "runtimeAsync"
        : "none";

    private static MethodInfo TestMethod(string name) =>
        typeof(AsyncLoweringGuardTests).GetMethod(name, Declared) ?? throw new InvalidOperationException($"{name} is missing.");

    [Fact]
    public void EveryPooledMethod_CarriesTheOptOutItsSwitchAsksFor()
    {
        var pooled = AllPooledMethods();
        Assert.NotEmpty(pooled);
        var wrong = pooled
            .Select(m => (m.Name, Want: ExpectedArgument(m), Got: OptOutArgument(m.Method)))
            .Where(m => m.Got != m.Want)
            .Select(m => $"{m.Name}: [RuntimeAsyncMethodGeneration({(m.Got is { } got ? got.ToString().ToLowerInvariant() : "missing")})], "
                + $"expected ({m.Want.ToString().ToLowerInvariant()}) via OutboxAsyncLowering")
            .ToList();
        Assert.True(wrong.Count == 0, "Pooled methods without the right opt-out:\n" + string.Join("\n", wrong));
    }

    [Fact]
    public void EveryPooledMethod_IsLoweredAsItsOptOutSays()
    {
        var wrong = new List<string>();
        foreach (var m in AllPooledMethods())
        {
            var want = ExpectedArgument(m) ? "runtimeAsync" : "stateMachine";
            var got = Lowering(m.Method);
            if (got != want) wrong.Add($"{m.Name}: {got}, expected {want}");
            if (want == "stateMachine" && (m.Method.MethodImplementationFlags & RuntimeAsyncFlag) != 0)
                wrong.Add($"{m.Name}: has MethodImpl 0x2000 beside its state machine");
        }

        Assert.True(wrong.Count == 0, "Pooled methods with the wrong lowering:\n" + string.Join("\n", wrong));
    }

    [Fact]
    public void PooledMethodInventory_MatchesThePinnedTable()
    {
        var found = new SortedDictionary<string, int>(StringComparer.Ordinal);
        foreach (var assembly in LibraryAssemblies()) found[assembly.GetName().Name!] = PooledMethods(assembly).Count;
        var table = string.Join("\n", found.Select(kv => $"        [\"{kv.Key}\"] = {kv.Value},"));
        Assert.True(found.SequenceEqual(s_inventory),
            $"The pooled-method inventory changed ({found.Values.Sum()} methods, pinned {s_inventory.Values.Sum()}). If that is on "
            + "purpose, give every new method its [RuntimeAsyncMethodGeneration] opt-out and replace s_inventory with:\n" + table);
    }

    [Fact]
    public void ThreePublishers_AreFoundByName_WithTheirBuilder()
    {
        var assemblies = LibraryAssemblies();
        foreach (var (typeName, methodName) in s_publishers)
        {
            var type = assemblies.Select(a => a.GetType(typeName, throwOnError: false)).SingleOrDefault(t => t is not null);
            Assert.True(type is not null, $"{typeName} was not found in the Princz.Outbox* assemblies.");
            var method = type.GetMethods(Declared).SingleOrDefault(m => m.Name == methodName);
            Assert.True(method is not null, $"{typeName}.{methodName} was not found.");
            var builderSwitch = Metadata(type.Assembly, "OutboxPublisherBuilder") ?? "Shared";
            var wantBuilder = builderSwitch == "Bcl" ? "PoolingAsyncValueTaskMethodBuilder`1" : "SharedPoolValueTaskMethodBuilder`1";
            Assert.Equal(wantBuilder, method.GetCustomAttribute<AsyncMethodBuilderAttribute>(false)?.BuilderType?.Name);
        }
    }

    [Fact]
    public void LegCanary_UnattributedAsyncMethod_IsRuntimeAsyncExactlyOnARuntimeAsyncLeg()
    {
        var want = ExpectRuntimeAsync ? "runtimeAsync" : "stateMachine";
        Assert.True(want == Lowering(TestMethod(nameof(UnattributedAsync))),
            $"{nameof(UnattributedAsync)} is {Lowering(TestMethod(nameof(UnattributedAsync)))}, expected {want}: "
            + "OUTBOX_EXPECT_RUNTIME_ASYNC says whether this leg compiled with runtime-async=on.");
    }

    [Fact]
    public void PremiseCanary_BuilderMethodWithoutOptOut_LosesItsBuilderExactlyOnARuntimeAsyncLeg()
    {
        // The premise of every opt-out: under runtime-async=on the compiler ignores [AsyncMethodBuilder]. If this fails
        // on a runtime-async leg, the compiler now keeps builder methods classic by itself (dotnet/roslyn#84061).
        var want = ExpectRuntimeAsync ? "runtimeAsync" : "stateMachine";
        Assert.True(want == Lowering(TestMethod(nameof(PooledWithoutOptOutAsync))),
            $"{nameof(PooledWithoutOptOutAsync)} is {Lowering(TestMethod(nameof(PooledWithoutOptOutAsync)))}, expected {want}.");
    }

    [Fact]
    public void Canaries_RunToCompletion()
    {
        Assert.Equal(1, UnattributedAsync().AsTask().GetAwaiter().GetResult());
        Assert.Equal(2, PooledWithoutOptOutAsync().AsTask().GetAwaiter().GetResult());
    }

    private static async ValueTask<int> UnattributedAsync()
    {
        await Task.Yield();
        return 1;
    }

    // async-optout: allow (the premise canary must not carry the opt-out)
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private static async ValueTask<int> PooledWithoutOptOutAsync()
    {
        await Task.Yield();
        return 2;
    }
}
