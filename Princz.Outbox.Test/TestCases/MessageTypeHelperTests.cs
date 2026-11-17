using System.Collections.Concurrent;
using System.Reflection;
using Xunit;

namespace Princz.Outbox.Test.TestCases;

public class MessageTypeHelperTests
{
    private interface IFirst;
    private interface ISecond;

    [Fact]
    public void Add_AllowsTheSamePairAgainAndRejectsADifferentOne()
    {
        MessageTypeHelper.Add(2_000_000_001, typeof(IFirst));
        MessageTypeHelper.Add(2_000_000_001, typeof(IFirst));

        Assert.Throws<InvalidOperationException>(() => MessageTypeHelper.Add(2_000_000_001, typeof(ISecond)));
        Assert.Throws<InvalidOperationException>(() => MessageTypeHelper.Add(2_000_000_002, typeof(IFirst)));
        // A rejected call registers nothing.
        Assert.False(MessageTypeHelper.TryGetTypeFromId(2_000_000_002, out _));
        Assert.Equal(2_000_000_001, MessageTypeHelper.GetIdFromType<IFirst>());
    }
}

/// <summary>
/// ClearCache empties the process-wide registry, so this runs alone (after the parallel tests) and puts every registration
/// back afterwards.
/// </summary>
[Collection("Message type registry")]
public class MessageTypeHelperClearCacheTests
{
    private sealed record Cleared;

    [Fact]
    public void GetIdFromTypeOfT_AfterClearCache_DoesNotReturnTheCachedId()
    {
        var registry = (ConcurrentDictionary<Type, int>)typeof(MessageTypeHelper)
            .GetField("_typeToIdCache", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
        MessageTypeHelper.Add(2_000_000_101, typeof(Cleared));
        Assert.Equal(2_000_000_101, MessageTypeHelper.GetIdFromType<Cleared>()); // cached in the generic field
        var saved = registry.ToArray();
        try
        {
            MessageTypeHelper.ClearCache();
            Assert.Throws<InvalidOperationException>(() => MessageTypeHelper.GetIdFromType<Cleared>());
            MessageTypeHelper.Add(2_000_000_102, typeof(Cleared));
            Assert.Equal(2_000_000_102, MessageTypeHelper.GetIdFromType<Cleared>());
        }
        finally
        {
            MessageTypeHelper.ClearCache();
            foreach (var (type, id) in saved) MessageTypeHelper.Add(id, type);
        }
        Assert.Equal(2_000_000_101, MessageTypeHelper.GetIdFromType<Cleared>());
    }
}

[CollectionDefinition("Message type registry", DisableParallelization = true)]
public sealed class MessageTypeRegistryCollection;
