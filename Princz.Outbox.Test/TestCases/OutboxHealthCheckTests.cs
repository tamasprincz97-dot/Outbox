using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;
using Princz.Outbox.Diagnostics.HealthChecks;
using Xunit;

namespace Princz.Outbox.Test.TestCases;

/// <summary>The three outbox health checks over <see cref="OutboxDispatchState"/>, at the defaults unless a test sets them.</summary>
public class OutboxHealthCheckTests
{
    private static readonly DateTimeOffset T0 = new(2026, 11, 27, 12, 0, 0, TimeSpan.Zero);
    private readonly SettableClock _clock = new(T0);
    private readonly OutboxDispatchState _state = new();

    [Fact]
    public async Task Backlog_NothingPending_IsHealthy() => Assert.Equal(HealthStatus.Healthy, (await CheckAsync("outbox-backlog")).Status);

    [Fact]
    public async Task Backlog_UnderThreshold_IsHealthy()
    {
        _state.OldestPendingObserved(T0.UtcDateTime);
        _clock.Now = T0.AddMinutes(4);
        Assert.Equal(HealthStatus.Healthy, (await CheckAsync("outbox-backlog")).Status);
    }

    [Theory]
    [InlineData(6)]
    [InlineData(360)]
    public async Task Backlog_OverThreshold_IsDegraded_NeverUnhealthy(int minutes)
    {
        _state.OldestPendingObserved(T0.UtcDateTime);
        _clock.Now = T0.AddMinutes(minutes);
        var result = await CheckAsync("outbox-backlog");
        Assert.Equal(HealthStatus.Degraded, result.Status);
        Assert.Contains("00:05:00", result.Description);
    }

    [Fact]
    public async Task Broker_NoOutage_IsHealthy() => Assert.Equal(HealthStatus.Healthy, (await CheckAsync("outbox-broker")).Status);

    [Fact]
    public async Task Broker_ShortOutage_IsHealthy()
    {
        _state.OutageStarted(T0);
        _clock.Now = T0.AddMinutes(1);
        Assert.Equal(HealthStatus.Healthy, (await CheckAsync("outbox-broker")).Status);
    }

    [Fact]
    public async Task Broker_LongOutage_IsUnhealthy_AndSaysForHowLong()
    {
        _state.OutageStarted(T0);
        _clock.Now = T0.AddMinutes(3);
        var result = await CheckAsync("outbox-broker");
        Assert.Equal(HealthStatus.Unhealthy, result.Status);
        Assert.Contains("00:03:00", result.Description);
        Assert.Contains("00:02:00", result.Description);
    }

    [Fact]
    public async Task Worker_NotStarted_IsHealthy_WithItsReason()
    {
        _clock.Now = T0.AddHours(1);
        var result = await CheckAsync("outbox-worker");
        Assert.Equal(HealthStatus.Healthy, result.Status);
        Assert.Contains("worker not running in this process", result.Description);
    }

    [Fact]
    public async Task Worker_RecentBatch_IsHealthy()
    {
        _state.WorkerStarted(T0);
        _state.FreshBatchStarted(T0.AddMinutes(10));
        _clock.Now = T0.AddMinutes(11);
        Assert.Equal(HealthStatus.Healthy, (await CheckAsync("outbox-worker")).Status);
    }

    [Fact]
    public async Task Worker_NoBatchSinceStart_PastTheLimit_IsUnhealthy()
    {
        _state.WorkerStarted(T0);
        _clock.Now = T0.AddSeconds(156);
        Assert.Equal(HealthStatus.Unhealthy, (await CheckAsync("outbox-worker")).Status);
    }

    [Fact]
    public async Task Worker_ABatchDispatchedBeforeTheWorkerStarted_CountsFromTheStart()
    {
        _state.FreshBatchStarted(T0);
        _state.WorkerStarted(T0.AddMinutes(10));
        _clock.Now = T0.AddMinutes(11);
        Assert.Equal(HealthStatus.Healthy, (await CheckAsync("outbox-worker")).Status);
    }

    /// <summary>The default limit is 155 seconds at the default options: 30 read + 30 publish + 30 save + 30 pause + 5 poll + 30 margin.</summary>
    [Fact]
    public async Task Worker_LastBatchPastTheDefaultLimit_IsUnhealthy()
    {
        _state.WorkerStarted(T0);
        _state.FreshBatchStarted(T0.AddMinutes(1));
        _clock.Now = T0.AddMinutes(1).AddSeconds(154);
        Assert.Equal(HealthStatus.Healthy, (await CheckAsync("outbox-worker")).Status);
        _clock.Now = T0.AddMinutes(1).AddSeconds(156);
        var result = await CheckAsync("outbox-worker");
        Assert.Equal(HealthStatus.Unhealthy, result.Status);
        Assert.Contains("00:02:35", result.Description);
    }

    [Fact]
    public async Task StallAfter_Set_Wins()
    {
        _state.WorkerStarted(T0);
        _clock.Now = T0.AddSeconds(11);
        Assert.Equal(HealthStatus.Unhealthy, (await CheckAsync("outbox-worker", o => o.StallAfter = TimeSpan.FromSeconds(10))).Status);
    }

    [Fact]
    public void AddOutboxChecks_RegistersThreeChecks_WithTheirTags()
    {
        using var services = Services().BuildServiceProvider();
        var registrations = services.GetRequiredService<IOptions<HealthCheckServiceOptions>>().Value.Registrations
            .ToDictionary(r => r.Name, r => r.Tags.Order().ToArray());
        Assert.Equal(3, registrations.Count);
        Assert.Equal(["outbox"], registrations["outbox-backlog"]);
        Assert.Equal(["outbox"], registrations["outbox-broker"]);
        Assert.Equal(["live", "outbox"], registrations["outbox-worker"]);
    }

    [Fact]
    public void AddOutboxChecks_BeforeTheDispatcher_SharesOneState()
    {
        var services = new ServiceCollection();
        services.AddHealthChecks().AddOutboxChecks();
        services.AddOutboxDispatcher().AddOutboxProcessorBackgroundService();
        Assert.Single(services, descriptor => descriptor.ServiceType == typeof(OutboxDispatchState));
    }

    [Fact]
    public async Task AddOutboxChecks_RegistersNoClock_AndRunsWithoutOne()
    {
        var services = new ServiceCollection();
        services.AddHealthChecks().AddOutboxChecks();
        Assert.DoesNotContain(services, descriptor => descriptor.ServiceType == typeof(TimeProvider));
        await using var provider = services.BuildServiceProvider();
        foreach (var registration in provider.GetRequiredService<IOptions<HealthCheckServiceOptions>>().Value.Registrations)
        {
            var result = await registration.Factory(provider).CheckHealthAsync(new HealthCheckContext { Registration = registration });
            Assert.Equal(HealthStatus.Healthy, result.Status);
        }
    }

    private ServiceCollection Services(Action<OutboxHealthCheckOptions>? configure = null)
    {
        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(_clock).AddSingleton(_state).AddOptions<OutboxOptions>();
        services.AddHealthChecks().AddOutboxChecks(configure);
        return services;
    }

    private async Task<HealthCheckResult> CheckAsync(string name, Action<OutboxHealthCheckOptions>? configure = null)
    {
        await using var services = Services(configure).BuildServiceProvider();
        var registration = services.GetRequiredService<IOptions<HealthCheckServiceOptions>>().Value.Registrations.Single(r => r.Name == name);
        return await registration.Factory(services).CheckHealthAsync(new HealthCheckContext { Registration = registration });
    }

    private sealed class SettableClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
