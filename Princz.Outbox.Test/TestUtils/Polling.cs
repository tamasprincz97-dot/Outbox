using Xunit;

namespace Princz.Outbox.Test.TestUtils;

/// <summary>Waiting for what another thread, the client or the broker does, with a deadline that fails the test.</summary>
internal static class Polling
{
    /// <summary>Polls until <paramref name="condition"/> holds, and fails the test when it does not within the deadline.</summary>
    internal static async Task WaitUntil(Func<bool> condition, string what = "the condition holds", int seconds = 30)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(seconds);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "Not in time: " + what);
            await Task.Delay(10);
        }
    }
}
