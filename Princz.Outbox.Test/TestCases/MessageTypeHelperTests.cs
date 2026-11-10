using Princz.Outbox.Utils;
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
