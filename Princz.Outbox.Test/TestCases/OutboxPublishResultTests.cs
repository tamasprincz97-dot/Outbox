using Princz.Outbox.Outbox.BackgroundService;
using Xunit;

namespace Princz.Outbox.Test.TestCases;

public class OutboxPublishResultTests
{
    /// <summary>A publisher that forgets to set its result must not complete a message it never sent.</summary>
    [Fact]
    public void DefaultResult_IsAFailure_AndPublishedIsExplicit()
    {
        Assert.Equal(OutboxPublishStatus.Failed, default(OutboxPublishResult).Status);
        Assert.Equal(OutboxPublishStatus.Published, OutboxPublishResult.Published.Status);
    }
}
