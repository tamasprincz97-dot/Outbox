using System.Diagnostics;
using JasperFx.CodeGeneration;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using RabbitMQ.Client;
using Testcontainers.RabbitMq;
using Wolverine;
using Wolverine.RabbitMQ;
using Wolverine.RabbitMQ.Internal;
using Wolverine.Runtime;
using Xunit;
using Xunit.Abstractions;

namespace Princz.Outbox.Test.TestCases;

/// <summary>The message the Wolverine probes send. Wolverine never handles it here.</summary>
public sealed record WolverineProbeMessage(Guid Id);

/// <summary>
/// Step 0 of the MassTransit and Wolverine interop design (docs/superpowers/specs/2026-11-18-masstransit-wolverine-interop-design.md,
/// section 8): pins what WolverineFx 6.59.1 does on a send to a stopped broker, and which public members show it, so the
/// start-up guard of the Wolverine publisher rests on tested facts. An upgrade that changes one of them fails here.
/// </summary>
public sealed class WolverineGuardFactsTests(ITestOutputHelper output)
{
    private const string Queue = "wolverine-probe";
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(60);

    [Fact]
    public async Task Inline_WithoutSyncRetryBlock_ReturnsNormally_WhenTheBrokerIsStopped()
    {
        var outcome = await SendToStoppedBrokerAsync(inline: true, syncRetryBlock: false);
        Assert.Null(outcome.Error);
    }

    [Fact]
    public async Task Inline_WithSyncRetryBlock_Throws_WhenTheBrokerIsStopped()
    {
        var outcome = await SendToStoppedBrokerAsync(inline: true, syncRetryBlock: true);
        Assert.NotNull(outcome.Error);
    }

    [Fact]
    public async Task Buffered_WithSyncRetryBlock_ReturnsNormally_WhenTheBrokerIsStopped()
    {
        var outcome = await SendToStoppedBrokerAsync(inline: false, syncRetryBlock: true);
        Assert.Null(outcome.Error);
    }

    /// <summary>
    /// The channel gets confirms and tracking when <c>ChannelCreationOptions</c> sets them, or when the mode is
    /// <c>ServerlessWithOutbox</c>, through the internal <c>RabbitMqTransport.RequirePublisherConfirms</c>
    /// (<c>ConnectionMonitor</c> ORs the two). That mode leaves the options untouched, so the guard reads both public facts.
    /// </summary>
    [Theory]
    [InlineData(DurabilityMode.Balanced, false, false, false)]
    [InlineData(DurabilityMode.Balanced, true, true, true)]
    [InlineData(DurabilityMode.ServerlessWithOutbox, false, false, true)]
    public async Task PublisherConfirms_ComeFromTheChannelOptionsOrServerlessWithOutbox(
        DurabilityMode mode, bool confirmsByOption, bool expectedInOptions, bool expectedOn)
    {
        await using var broker = new RabbitMqBuilder("rabbitmq:4.4-alpine").Build();
        await broker.StartAsync();
        using var host = await StartHostAsync(broker.GetConnectionString(), inline: true, syncRetryBlock: true, mode, confirmsByOption);

        var runtime = host.Services.GetRequiredService<IWolverineRuntime>();
        var transport = runtime.Options.Transports.OfType<RabbitMqTransport>().Single();
        var channel = new WolverineRabbitMqChannelOptions();
        transport.ChannelCreationOptions?.Invoke(channel);

        Assert.Equal(expectedInOptions, channel.PublisherConfirmationsEnabled);
        Assert.Equal(expectedInOptions, channel.PublisherConfirmationTrackingEnabled);
        var confirmsOn = channel is { PublisherConfirmationsEnabled: true, PublisherConfirmationTrackingEnabled: true }
            || runtime.DurabilitySettings.Mode == DurabilityMode.ServerlessWithOutbox;
        Assert.Equal(expectedOn, confirmsOn);
    }

    private async Task<(Exception? Error, TimeSpan Elapsed)> SendToStoppedBrokerAsync(bool inline, bool syncRetryBlock)
    {
        await using var broker = new RabbitMqBuilder("rabbitmq:4.4-alpine").Build();
        await broker.StartAsync();
        using var host = await StartHostAsync(broker.GetConnectionString(), inline, syncRetryBlock, DurabilityMode.Balanced);

        var runtime = host.Services.GetRequiredService<IWolverineRuntime>();
        Assert.Equal(syncRetryBlock, runtime.DurabilitySettings.UseSyncRetryBlock);
        var endpoint = host.Services.GetRequiredService<IMessageBus>().EndpointFor(Queue);

        // Baseline on a running broker: the raw send arrives, with the envelope id as the AMQP message id.
        var id = Guid.CreateVersion7();
        await SendAsync(endpoint, id);
        await AssertArrivedAsync(broker.GetConnectionString(), id);

        await broker.StopAsync();
        var watch = Stopwatch.StartNew();
        Exception? error = null;
        try { await SendAsync(endpoint, Guid.CreateVersion7()).AsTask().WaitAsync(Patience); }
        catch (TimeoutException) { throw; }
        catch (Exception e) { error = e; }
        output.WriteLine($"inline={inline} syncRetryBlock={syncRetryBlock}: {watch.Elapsed} {error?.GetType().FullName}: {error?.Message}");
        return (error, watch.Elapsed);
    }

    private static ValueTask SendAsync(IDestinationEndpoint endpoint, Guid id) => endpoint.SendRawMessageAsync(
        Encoding.UTF8.GetBytes($$"""{"id":"{{id}}"}"""), typeof(WolverineProbeMessage), envelope => envelope.Id = id);

    private static async Task AssertArrivedAsync(string connectionString, Guid id)
    {
        await using var connection = await new ConnectionFactory { Uri = new Uri(connectionString) }.CreateConnectionAsync();
        await using var channel = await connection.CreateChannelAsync();
        var got = await TestUtils.RabbitMqPublisherFixture.GetAsync(channel, Queue, TimeSpan.FromSeconds(10));
        Assert.Equal(id.ToString(), got.BasicProperties.MessageId);
    }

    private static async Task<IHost> StartHostAsync(string connectionString, bool inline, bool syncRetryBlock, DurabilityMode mode,
        bool confirmsByOption = false)
    {
        var host = Host.CreateDefaultBuilder()
            .ConfigureLogging(logging => logging.SetMinimumLevel(LogLevel.Warning))
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = mode;
                opts.Durability.UseSyncRetryBlock = syncRetryBlock;
                opts.Discovery.DisableConventionalDiscovery();
                opts.CodeGeneration.TypeLoadMode = TypeLoadMode.Static; // no handlers here, and 6.59.1 ships no runtime compiler
                var rabbit = opts.UseRabbitMq(new Uri(connectionString)).AutoProvision();
                if (confirmsByOption)
                    rabbit.ConfigureChannelCreation(channel =>
                    {
                        channel.PublisherConfirmationsEnabled = true;
                        channel.PublisherConfirmationTrackingEnabled = true;
                    });
                var queue = opts.PublishMessage<WolverineProbeMessage>().ToRabbitQueue(Queue);
                if (inline) queue.SendInline();
                else queue.BufferedInMemory();
            })
            .Build();
        await host.StartAsync();
        return host;
    }
}
