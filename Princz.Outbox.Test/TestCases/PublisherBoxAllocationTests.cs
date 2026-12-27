using System.Reflection;
using System.Runtime.CompilerServices;
using MassTransit;
using Princz.Outbox.Test.ExampleServices.IntegrationEvents;
using Princz.Outbox.Test.TestUtils;
using Princz.Outbox.Transport.MassTransit;
using Princz.Outbox.Transport.Wolverine;
using Wolverine;
using Xunit;
using Xunit.Abstractions;

namespace Princz.Outbox.Test.TestCases;

/// <summary>
/// The box of a suspended publish is reused when 16 publishes are in flight and their sends complete on another thread, the
/// window of the dispatcher. The BCL's pooling builder keeps one box per thread and one per core, so most of the 16 miss it.
/// </summary>
[Collection("Outbox worker allocation")]
public sealed class PublisherBoxAllocationTests(ITestOutputHelper output)
{
    private const int InFlight = 16, Warmup = 200, Rounds = 400;

    // Measured on .NET 10 with the BCL's pooling builder: 477 B per message for MassTransit, 570 B for Wolverine; 232 B and
    // 304 B with the shared pool. The rule set before the change was a saving of at least 100 B per message.
    private const double MassTransitBound = 477 - 100, WolverineBound = 570 - 100;

    static PublisherBoxAllocationTests() => MessageTypeHelper.Add(TestDataFactory.ProductAddedEventTypeId, typeof(ProductAddedEvent));

#if DEBUG
    [Fact(Skip = "Allocation bound is measured on Release builds only.")]
#else
    [Fact]
#endif
    public void MassTransit_CrossThreadCompletions_ReuseTheBox()
    {
        using var completer = new Completer();
        var endpoint = DispatchProxy.Create<IPublishEndpoint, PendingProxy>();
        ((PendingProxy)(object)endpoint).Completer = completer;
        var perMessage = completer.Measure(new MassTransitOutboxPublisher(endpoint, new FixedSerializer()));
        output.WriteLine($"MassTransit: {perMessage:F1} bytes per message");
        Assert.True(perMessage < MassTransitBound, $"A MassTransit publish allocated {perMessage:F1} bytes.");
    }

#if DEBUG
    [Fact(Skip = "Allocation bound is measured on Release builds only.")]
#else
    [Fact]
#endif
    public void Wolverine_CrossThreadCompletions_ReuseTheBox()
    {
        using var completer = new Completer();
        var endpoint = DispatchProxy.Create<IDestinationEndpoint, PendingProxy>();
        ((PendingProxy)(object)endpoint).Completer = completer;
        // The guard's routes are set by its startup check against a running Wolverine host; only the private field is set here.
        var guard = (WolverineOutboxGuard)RuntimeHelpers.GetUninitializedObject(typeof(WolverineOutboxGuard));
        typeof(WolverineOutboxGuard).GetField("_routes", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(guard,
            new WolverineOutboxGuard.Routes(System.Collections.Frozen.FrozenDictionary<Type, WolverineOutboxGuard.Route>.Empty,
                new WolverineOutboxGuard.Route(new Uri("rabbitmq://exchange/test"), endpoint)));
        var perMessage = completer.Measure(new WolverineOutboxPublisher(guard));
        output.WriteLine($"Wolverine: {perMessage:F1} bytes per message");
        Assert.True(perMessage < WolverineBound, $"A Wolverine publish allocated {perMessage:F1} bytes.");
    }

    /// <summary>Completes each send on its own thread, inline, as a transport's I/O thread does; spins, so it allocates nothing.</summary>
    internal sealed class Completer : IDisposable
    {
        private readonly TaskCompletionSource[] _sends = new TaskCompletionSource[InFlight];
        private readonly Thread _thread;
        private int _issued, _requested, _served;
        private volatile bool _stop;

        public Completer()
        {
            _thread = new Thread(Run) { IsBackground = true };
            _thread.Start();
        }

        public Task Next()
        {
            var send = new TaskCompletionSource();
            _sends[_issued++ % InFlight] = send;
            return send.Task;
        }

        private void Run()
        {
            var served = 0;
            while (!_stop)
            {
                if (Volatile.Read(ref _requested) == served) { Thread.SpinWait(20); continue; }
                _sends[served % InFlight].SetResult();
                Volatile.Write(ref _served, ++served);
            }
        }

        /// <summary>Starts 16 publishes on this thread, waits until the completer has resumed them all, then reads them here.</summary>
        public double Measure(IOutboxPublisher publisher)
        {
            var message = new OutboxStoredMessage(Guid.NewGuid(), TestDataFactory.ProductAddedEventTypeId, "{}"u8.ToArray(), 0,
                OutboxContentFormat.Json, OutboxContentEncoding.None);
            var pending = new ValueTask<OutboxPublishResult>[InFlight];
            var published = 0;
            void Window()
            {
                for (var i = 0; i < InFlight; i++) pending[i] = publisher.PublishAsync(message);
                // Released only once every publish waits on its send, so each completion resumes its publish inline.
                Volatile.Write(ref _requested, _issued);
                while (Volatile.Read(ref _served) != _issued) Thread.SpinWait(20);
                for (var i = 0; i < InFlight; i++)
                    if (pending[i].GetAwaiter().GetResult().Status == OutboxPublishStatus.Published) published++;
            }
            // xUnit's context would take the resumptions off the completing thread; the dispatcher runs without one.
            var context = SynchronizationContext.Current;
            SynchronizationContext.SetSynchronizationContext(null);
            try
            {
                for (var i = 0; i < Warmup; i++) Window();
                var best = double.MaxValue;
                for (var round = 0; round < 3; round++)
                {
                    var before = GC.GetTotalAllocatedBytes(precise: true);
                    for (var i = 0; i < Rounds; i++) Window();
                    best = Math.Min(best, (GC.GetTotalAllocatedBytes(precise: true) - before) / (double)(Rounds * InFlight));
                }
                Assert.Equal((Warmup + 3 * Rounds) * InFlight, published);
                return best;
            }
            finally { SynchronizationContext.SetSynchronizationContext(context); }
        }

        public void Dispose()
        {
            _stop = true;
            _thread.Join();
        }
    }

    /// <summary>Answers every Task or ValueTask method with a send the completer finishes.</summary>
    public class PendingProxy : DispatchProxy
    {
        internal Completer? Completer;
        private readonly Envelope _sent = new() { RoutingInformation = OutboxEnvelopeMapper.Reached.Unused };

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            // As in a Wolverine host, whose envelope the library's mapper has marked. One envelope serves every send here, so
            // that the measurement leaves Wolverine's own out.
            foreach (var arg in args!)
                if (arg is Action<Envelope> configure) configure(_sent);
            return targetMethod!.ReturnType == typeof(ValueTask) ? new ValueTask(Completer!.Next())
                : targetMethod.ReturnType == typeof(Task) ? Completer!.Next()
                : throw new NotSupportedException(targetMethod.Name);
        }
    }

    private sealed class FixedSerializer : IOutboxSerializer
    {
        private static readonly ProductAddedEvent Payload = new();
        public OutboxContentFormat Format => OutboxContentFormat.Json;
        public OutboxSerializedContent Serialize<T>(T outboxMessagePayload) => throw new NotSupportedException();
        public OutboxContentEncoding Serialize<T>(T outboxMessagePayload, System.Buffers.IBufferWriter<byte> bufferWriter) => throw new NotSupportedException();
        public OutboxSerializedContent Serialize(object message, Type type) => throw new NotSupportedException();
        public object? Deserialize(ReadOnlySpan<byte> data, Type type, OutboxContentFormat format, OutboxContentEncoding encoding) => Payload;
    }
}
