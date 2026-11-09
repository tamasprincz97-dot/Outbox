using Princz.Outbox.Outbox.Options;
using Xunit;

namespace Princz.Outbox.Test.TestCases;

public class OutboxOptionsValidatorTests
{
    private static readonly OutboxOptionsValidator Validator = new();

    [Fact]
    public void Defaults_AreValid() => Assert.True(Validator.Validate(null, new OutboxOptions()).Succeeded);

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void NonPositiveRetryPollInterval_IsRejected(int seconds)
    {
        var result = Validator.Validate(null, new OutboxOptions { RetryPollInterval = TimeSpan.FromSeconds(seconds) });

        Assert.True(result.Failed);
        Assert.Contains(nameof(OutboxOptions.RetryPollInterval), result.FailureMessage);
    }

    [Theory]
    [InlineData(nameof(OutboxOptions.ProcessedRetentionDuration), 0)]
    [InlineData(nameof(OutboxOptions.ProcessedRetentionDuration), -1)]
    [InlineData(nameof(OutboxOptions.FailedRetentionDuration), 0)]
    [InlineData(nameof(OutboxOptions.InboxRetentionDuration), 0)]
    [InlineData(nameof(OutboxOptions.InboxRetentionDuration), -1)]
    public void NonPositiveRetention_IsRejected(string option, int days)
    {
        var options = new OutboxOptions();
        typeof(OutboxOptions).GetProperty(option)!.SetValue(options, TimeSpan.FromDays(days));

        var result = Validator.Validate(null, options);

        Assert.True(result.Failed);
        Assert.Contains(option, result.FailureMessage);
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, true)]
    [InlineData(OutboxOptions.MaxConcurrentBatches, true)]
    [InlineData(OutboxOptions.MaxConcurrentBatches + 1, false)]
    public void ConcurrentBatches_IsBounded(int concurrentBatches, bool valid)
    {
        var result = Validator.Validate(null, new OutboxOptions { ConcurrentBatches = concurrentBatches });

        Assert.Equal(valid, result.Succeeded);
        if (!valid) Assert.Contains(nameof(OutboxOptions.ConcurrentBatches), result.FailureMessage);
    }

    [Fact]
    public void InboxRetentionShorterThanReplayWindow_IsRejected()
    {
        var options = new OutboxOptions { FailedRetentionDuration = TimeSpan.FromDays(30), InboxRetentionDuration = TimeSpan.FromDays(7) };

        var result = Validator.Validate(null, options);

        Assert.True(result.Failed);
        Assert.Contains(nameof(OutboxOptions.InboxRetentionDuration), result.FailureMessage);
    }
}
