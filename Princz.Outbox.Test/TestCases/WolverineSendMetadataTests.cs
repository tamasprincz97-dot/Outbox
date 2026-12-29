using System.Text;
using Princz.Outbox.Test.TestUtils;
using Princz.Outbox.Transport.Wolverine;
using Wolverine;
using Wolverine.Runtime.RemoteInvocation;
using Xunit;

namespace Princz.Outbox.Test.TestCases;

/// <summary>
/// The envelope id is the consumer's dedup key, so each send must stamp its own id even when Wolverine calls the
/// envelope callback after <c>SendRawMessageAsync</c> returned. No broker: the endpoint keeps the callbacks.
/// </summary>
public sealed class WolverineSendMetadataTests
{
    private const string Trace = "00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01";

    private static OutboxStoredMessage Row() => new(OutboxMessageIds.New(), 9801, "{\"Number\":42}"u8.ToArray(), 0,
        OutboxContentFormat.Json, OutboxContentEncoding.None, Encoding.ASCII.GetBytes(Trace), Guid.NewGuid());

    [Fact]
    public void ACallbackInvokedAfterTheNextSendStarted_StillStampsItsOwnId()
    {
        var endpoint = new DeferringEndpoint();
        var route = new WolverineOutboxGuard.Route(new Uri("rabbitmq://exchange/orders"), endpoint);
        var first = Row();
        var second = Row();
        _ = WolverineOutboxPublisher.SendRaw(route, typeof(WolverineBusOrder), first, out _);
        _ = WolverineOutboxPublisher.SendRaw(route, typeof(WolverineBusOrder), second, out _);

        var envelopes = endpoint.Configure.Select(configure => { var e = new Envelope(); configure(e); return e; }).ToArray();
        Assert.Equal(first.Id, envelopes[0].Id);
        Assert.Equal(second.Id, envelopes[1].Id);
        Assert.Equal(first.CorrelationId?.ToString("D"), envelopes[0].CorrelationId);
        Assert.Equal(second.CorrelationId?.ToString("D"), envelopes[1].CorrelationId);
    }

    [Fact]
    public void AnOutsideId_IsTheEnvelopeId()
    {
        var endpoint = new DeferringEndpoint();
        var outside = Guid.NewGuid();
        _ = WolverineOutboxPublisher.SendRaw(new WolverineOutboxGuard.Route(new Uri("rabbitmq://exchange/orders"), endpoint),
            typeof(WolverineBusOrder), Row().WithOutsideId(outside), out _);

        var envelope = new Envelope();
        Assert.Single(endpoint.Configure)(envelope);
        Assert.Equal(outside, envelope.Id);
    }

    /// <summary>Keeps each envelope callback instead of calling it, as a Wolverine that calls it late would.</summary>
    private sealed class DeferringEndpoint : IDestinationEndpoint
    {
        public List<Action<Envelope>> Configure { get; } = [];

        public ValueTask SendRawMessageAsync(byte[] data, Type? messageType = null, Action<Envelope>? configure = null)
        {
            Configure.Add(configure!);
            return ValueTask.CompletedTask;
        }

        public Uri Uri => throw new NotSupportedException();
        public string EndpointName => throw new NotSupportedException();
        public ValueTask SendAsync<T>(T message, DeliveryOptions? options = null) => throw new NotSupportedException();
        public Task<Acknowledgement> InvokeAsync(object message, CancellationToken cancellation = default, TimeSpan? timeout = null) =>
            throw new NotSupportedException();
        public Task<Acknowledgement> InvokeAsync(object message, DeliveryOptions options, CancellationToken cancellation = default, TimeSpan? timeout = null) =>
            throw new NotSupportedException();
        public Task<T> InvokeAsync<T>(object message, CancellationToken cancellation = default, TimeSpan? timeout = null) where T : class =>
            throw new NotSupportedException();
        public Task<T> InvokeAsync<T>(object message, DeliveryOptions options, CancellationToken cancellation = default, TimeSpan? timeout = null) where T : class =>
            throw new NotSupportedException();
    }
}
