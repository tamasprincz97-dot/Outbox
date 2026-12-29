using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Npgsql;
using Xunit;
using Princz.Outbox.Persistence.Npgsql;
using Princz.Outbox.Test.TestUtils;

namespace Princz.Outbox.Test.TestCases;

public class OutboxOptionsValidatorTests
{
    private static readonly OutboxOptionsValidator Validator = new();

    [Fact]
    public void Defaults_AreValid() => Assert.True(Validator.Validate(null, new OutboxOptions()).Succeeded);

    [Fact]
    public void IntervalLongerThanATimerAccepts_IsRejected()
    {
        var result = Validator.Validate(null, new OutboxOptions { PollInterval = TimeSpan.FromDays(50) });
        Assert.True(result.Failed);
        Assert.Contains(nameof(OutboxOptions.PollInterval), result.FailureMessage);
        Assert.True(Validator.Validate(null, new OutboxOptions { PollInterval = TimeSpan.FromDays(49) }).Succeeded);
    }

    [Fact]
    public void NegativeMaxIdClockSkew_IsRejected_AndZeroIsAllowed()
    {
        var result = Validator.Validate(null, new OutboxOptions { MaxIdClockSkew = TimeSpan.FromSeconds(-1) });
        Assert.True(result.Failed);
        Assert.Contains(nameof(OutboxOptions.MaxIdClockSkew), result.FailureMessage);
        Assert.True(Validator.Validate(null, new OutboxOptions { MaxIdClockSkew = TimeSpan.Zero }).Succeeded);
        Assert.Equal(TimeSpan.FromMinutes(1), new OutboxOptions().MaxIdClockSkew);
    }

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
    public void Defaults_PollEveryFiveSeconds_AndCleanEveryFiveMinutes()
    {
        var options = new OutboxOptions();
        Assert.Equal(TimeSpan.FromSeconds(5), options.PollInterval);
        Assert.Equal(TimeSpan.FromMinutes(5), options.CleanupInterval);
        Assert.Equal(100, options.BatchSize);
        Assert.Equal(16, options.PublishParallelism);
    }

    [Fact]
    public void SubSecondPollInterval_IsAllowed()
        => Assert.True(Validator.Validate(null, new OutboxOptions { PollInterval = TimeSpan.FromMilliseconds(100) }).Succeeded);

    [Theory]
    [InlineData(nameof(OutboxOptions.PollInterval), 0)]
    [InlineData(nameof(OutboxOptions.PollInterval), -1)]
    [InlineData(nameof(OutboxOptions.CleanupInterval), 0)]
    [InlineData(nameof(OutboxOptions.CleanupInterval), -1)]
    public void NonPositiveInterval_IsRejected(string option, int seconds)
    {
        var options = new OutboxOptions();
        typeof(OutboxOptions).GetProperty(option)!.SetValue(options, TimeSpan.FromSeconds(seconds));

        var result = Validator.Validate(null, options);

        Assert.True(result.Failed);
        Assert.Equal($"{option} must be at least 1 millisecond.", result.FailureMessage);
    }

    // PeriodicTimer truncates to whole milliseconds and throws below 1, which would kill the hosted service at start.
    [Theory]
    [InlineData(nameof(OutboxOptions.PollInterval))]
    [InlineData(nameof(OutboxOptions.CleanupInterval))]
    [InlineData(nameof(OutboxOptions.RetryPollInterval))]
    public void IntervalBelowOneMillisecond_IsRejected_AndOneMillisecondIsAllowed(string option)
    {
        var property = typeof(OutboxOptions).GetProperty(option)!;

        var tooShort = new OutboxOptions();
        property.SetValue(tooShort, TimeSpan.FromTicks(5000));
        var result = Validator.Validate(null, tooShort);
        Assert.True(result.Failed);
        Assert.Equal($"{option} must be at least 1 millisecond.", result.FailureMessage);

        var atLimit = new OutboxOptions();
        property.SetValue(atLimit, TimeSpan.FromMilliseconds(1));
        Assert.True(Validator.Validate(null, atLimit).Succeeded);
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(1));
    }

    // "Keep forever" as TimeSpan.MaxValue would make the cleanup cutoff (now - retention) throw on every cycle.
    [Theory]
    [InlineData(nameof(OutboxOptions.ProcessedRetentionDuration))]
    [InlineData(nameof(OutboxOptions.FailedRetentionDuration))]
    [InlineData(nameof(OutboxOptions.InboxRetentionDuration))]
    public void RetentionAboveTheCap_IsRejected_AndTheCapIsAllowed(string option)
    {
        var property = typeof(OutboxOptions).GetProperty(option)!;

        var forever = new OutboxOptions { InboxRetentionDuration = TimeSpan.MaxValue };
        property.SetValue(forever, TimeSpan.MaxValue);
        var result = Validator.Validate(null, forever);
        Assert.True(result.Failed);
        Assert.Contains(option, result.FailureMessage);

        var atCap = new OutboxOptions { InboxRetentionDuration = OutboxOptions.MaxRetentionDuration };
        property.SetValue(atCap, OutboxOptions.MaxRetentionDuration);
        Assert.True(Validator.Validate(null, atCap).Succeeded);
        _ = DateTime.UtcNow - OutboxOptions.MaxRetentionDuration;
    }

    // Zero would charge a retry to every Unavailable fresh batch after the first, dead-lettering within minutes of a stall.
    [Fact]
    public void ZeroChargeUnavailableAfter_IsRejected()
    {
        var result = Validator.Validate(null, new OutboxOptions { ChargeUnavailableAfter = TimeSpan.Zero });

        Assert.True(result.Failed);
        Assert.Equal($"{nameof(OutboxOptions.ChargeUnavailableAfter)} must be positive when set.", result.FailureMessage);
        Assert.True(Validator.Validate(null, new OutboxOptions { ChargeUnavailableAfter = TimeSpan.FromTicks(1) }).Succeeded);
    }

    [Theory]
    [InlineData(0, nameof(OutboxOptions.BatchSize))]
    [InlineData(OutboxOptions.MaxBatchSize + 1, nameof(OutboxOptions.BatchSize))]
    public void BatchSize_IsBounded(int batchSize, string option)
    {
        var result = Validator.Validate(null, new OutboxOptions { BatchSize = batchSize });
        Assert.True(result.Failed);
        Assert.Equal($"{option} must be between 1 and {OutboxOptions.MaxBatchSize}.", result.FailureMessage);
    }

    [Fact]
    public void NonPositivePublishParallelism_IsRejected()
    {
        var result = Validator.Validate(null, new OutboxOptions { PublishParallelism = 0 });
        Assert.True(result.Failed);
        Assert.Equal($"{nameof(OutboxOptions.PublishParallelism)} must be greater than 0.", result.FailureMessage);
    }

    [Theory]
    [InlineData("outbox", true)]
    [InlineData("_orders_1", true)]
    [InlineData("Outbox", false)]
    [InlineData("1outbox", false)]
    [InlineData("out-box", false)]
    [InlineData("", false)]
    [InlineData("outbox\n", false)]
    public void NotifyChannel_MustBeALowercaseIdentifier(string channel, bool valid)
    {
        Assert.Equal(valid, NpgsqlOutboxNotifier.IsValidChannel(channel));
    }

    [Fact]
    public async Task AddOutboxListenNotify_ReplacesTheNotifier()
    {
        using var source = NpgsqlDataSource.Create("Host=unused");
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddOutboxProcessorBackgroundService()
            .AddOutboxListenNotify(source, "orders_outbox")
            .AddOutboxDispatcher();
        await using var provider = services.BuildServiceProvider();

        var notifier = Assert.IsType<NpgsqlOutboxNotifier>(provider.GetRequiredService<IOutboxNotifier>());
        Assert.Equal("orders_outbox", notifier.Channel);
        Assert.Throws<ArgumentException>(() => new ServiceCollection().AddOutboxListenNotify(source, "Bad Channel"));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void NonPositiveMaxIdAge_IsRejected(int seconds)
    {
        var result = Validator.Validate(null, new OutboxOptions { MaxIdAge = TimeSpan.FromSeconds(seconds) });

        Assert.True(result.Failed);
        Assert.Equal($"{nameof(OutboxOptions.MaxIdAge)} must be positive when set.", result.FailureMessage);
    }

    [Fact]
    public void PositiveMaxIdAge_IsAllowed()
        => Assert.True(Validator.Validate(null, new OutboxOptions { MaxIdAge = TimeSpan.FromDays(1) }).Succeeded);

    [Theory]
    [InlineData(nameof(OutboxOptions.BatchReadTimeout), 0)]
    [InlineData(nameof(OutboxOptions.BatchReadTimeout), -1)]
    [InlineData(nameof(OutboxOptions.PublishBatchTimeout), 0)]
    [InlineData(nameof(OutboxOptions.PublishBatchTimeout), -1)]
    public void NonPositivePhaseTimeout_IsRejected(string option, int seconds)
    {
        var options = new OutboxOptions();
        typeof(OutboxOptions).GetProperty(option)!.SetValue(options, TimeSpan.FromSeconds(seconds));

        var result = Validator.Validate(null, options);

        Assert.True(result.Failed);
        Assert.Equal($"{option} must be positive.", result.FailureMessage);
    }

    public static TheoryData<TimeSpan[]?> InvalidRetryIntervals => new()
    {
        null,
        Array.Empty<TimeSpan>(),
        new[] { TimeSpan.FromSeconds(-1) },
        new[] { TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(-1) },
    };

    [Theory]
    [MemberData(nameof(InvalidRetryIntervals))]
    public void RetryIntervals_EmptyOrWithANegativeDelay_IsRejected(TimeSpan[]? intervals)
    {
        var result = Validator.Validate(null, new OutboxOptions { RetryIntervals = intervals! });

        Assert.True(result.Failed);
        Assert.Equal($"{nameof(OutboxOptions.RetryIntervals)} must contain nonnegative retry delays.", result.FailureMessage);
    }

    [Fact]
    public void RetryIntervals_ZeroDelay_IsAllowed()
        => Assert.True(Validator.Validate(null, new OutboxOptions { RetryIntervals = [TimeSpan.Zero, TimeSpan.FromSeconds(1)] }).Succeeded);

    [Fact]
    public void ZeroInboxRetention_IsRejectedAsNonPositive_BeforeTheReplayWindowCheck()
    {
        var result = Validator.Validate(null, new OutboxOptions { InboxRetentionDuration = TimeSpan.Zero });

        Assert.True(result.Failed);
        Assert.Equal($"{nameof(OutboxOptions.InboxRetentionDuration)} must be positive.", result.FailureMessage);
    }

    [Theory]
    [InlineData(nameof(OutboxOptions.PollInterval))]
    [InlineData(nameof(OutboxOptions.CleanupInterval))]
    [InlineData(nameof(OutboxOptions.RetryPollInterval))]
    [InlineData(nameof(OutboxOptions.BatchReadTimeout))]
    [InlineData(nameof(OutboxOptions.PublishBatchTimeout))]
    public void Timer_AtTheLongestATimerAccepts_IsAllowed_AndOneMillisecondMoreIsRejected(string option)
    {
        var longestTimer = TimeSpan.FromMilliseconds(uint.MaxValue - 1);
        var property = typeof(OutboxOptions).GetProperty(option)!;

        var atLimit = new OutboxOptions();
        property.SetValue(atLimit, longestTimer);
        Assert.True(Validator.Validate(null, atLimit).Succeeded);

        var overLimit = new OutboxOptions();
        property.SetValue(overLimit, longestTimer + TimeSpan.FromMilliseconds(1));
        var result = Validator.Validate(null, overLimit);
        Assert.True(result.Failed);
        Assert.Equal(
            $"{nameof(OutboxOptions.PollInterval)}, {nameof(OutboxOptions.CleanupInterval)}, {nameof(OutboxOptions.RetryPollInterval)}, " +
            $"{nameof(OutboxOptions.BatchReadTimeout)} and {nameof(OutboxOptions.PublishBatchTimeout)} must each be at most {longestTimer.TotalDays:0.#} days.",
            result.FailureMessage);
    }

    /// <summary>The inbox row is written before the message can be dead-lettered, so equal defaults would leave no margin.</summary>
    [Fact]
    public void DefaultInboxRetention_IsTwoDaysLongerThanTheReplayWindow()
    {
        var options = new OutboxOptions();

        Assert.Equal(TimeSpan.FromDays(32), options.InboxRetentionDuration);
        Assert.Equal(TimeSpan.FromDays(2), options.InboxRetentionDuration - options.FailedRetentionDuration);
        Assert.True(Validator.Validate(null, options).Succeeded);
    }

    [Fact]
    public void InboxRetentionShorterThanReplayWindow_IsRejected()
    {
        var options = new OutboxOptions { FailedRetentionDuration = TimeSpan.FromDays(30), InboxRetentionDuration = TimeSpan.FromDays(7) };

        var result = Validator.Validate(null, options);

        Assert.True(result.Failed);
        Assert.Contains(nameof(OutboxOptions.InboxRetentionDuration), result.FailureMessage);
    }

    [Theory]
    [InlineData(5, 7, false)]
    [InlineData(6, 7, true)]
    public async Task CleanupService_WarnsWhenTheInboxKeepsItsRowsLessThanTwoDaysLonger(int window, int inbox, bool warns)
    {
        var log = new ListLogger();
        using var cleanup = new OutboxCleanupService(new NoRetention(), Microsoft.Extensions.Options.Options.Create(new OutboxOptions
        {
            ReplayWindow = TimeSpan.FromDays(window), InboxRetentionDuration = TimeSpan.FromDays(inbox)
        }), TimeProvider.System, log);

        await cleanup.StartAsync(CancellationToken.None);
        await Polling.WaitUntil(() => !log.Levels.IsEmpty, "the first cleanup logged"); // The warning, if any, comes first.
        await cleanup.StopAsync(CancellationToken.None);

        Assert.Equal(warns, log.Levels.Contains(Microsoft.Extensions.Logging.LogLevel.Warning));
    }

    private sealed class NoRetention : IOutboxRetention
    {
        public ValueTask<OutboxPurged> PurgeAsync(DateTime processedBefore, DateTime failedBefore, DateTime inboxBefore, int batchSize,
            CancellationToken ct = default) => default;
    }

    private sealed class ListLogger : Microsoft.Extensions.Logging.ILogger<OutboxCleanupService>
    {
        public System.Collections.Concurrent.ConcurrentQueue<Microsoft.Extensions.Logging.LogLevel> Levels { get; } = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;
        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state,
            Exception? exception, Func<TState, Exception?, string> formatter) => Levels.Enqueue(logLevel);
    }

    [Theory]
    [InlineData(5, 7, true)] // Dead letters are kept for 30 days, but none older than 5 is sent again.
    [InlineData(8, 7, false)]
    [InlineData(0, 7, false)]
    public void ReplayWindow_DecidesHowLongTheInboxMustKeepItsRows(int window, int inbox, bool accepted) =>
        Assert.Equal(accepted, Validator.Validate(null, new OutboxOptions
        {
            ReplayWindow = TimeSpan.FromDays(window), InboxRetentionDuration = TimeSpan.FromDays(inbox)
        }).Succeeded);
}
