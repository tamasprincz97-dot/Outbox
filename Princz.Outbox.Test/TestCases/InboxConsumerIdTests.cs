using Microsoft.Extensions.Logging.Abstractions;
using Princz.Outbox.Transport.MassTransit;
using Xunit;

namespace Princz.Outbox.Test.TestCases;

public class InboxConsumerIdTests
{
    public static TheoryData<Type> Types =>
    [
        typeof(string),
        typeof(int[]),
        typeof(List<int>),
        typeof(List<int[]>),
        typeof(List<KeyValuePair<string, int>[]>),
        typeof(List<int>[,][]),
        typeof(List<int>).MakeArrayType(1),
        typeof(List<>),
        typeof(Dictionary<string, List<KeyValuePair<Guid, int[]>>>),
        typeof(Outer<int>.Inner<string>),
        typeof(Outer<List<int>>.Inner<Dictionary<int, string>>),
        typeof(List<>).GetGenericArguments()[0],
        typeof(List<>).MakeGenericType(typeof(Dictionary<,>).GetGenericArguments()[1]),
        typeof(Nested.Deeper),
        typeof(ValueTuple<int, string, Guid, long, byte, short, char, ValueTuple<int>>),
    ];

    // The id is stored in every inbox row: the hash without the name must hash exactly the stable name's characters.
    [Theory]
    [MemberData(nameof(Types))]
    public void Hash_EqualsTheHashOfTheStableName(Type type)
    {
        Assert.Equal(InboxConsumerId.Of(InboxConsumerId.StableName(type)), InboxConsumerId.Hash(type));
        Assert.Equal(InboxConsumerId.Hash(type), InboxConsumerId.Of(type));
    }

    [Fact]
    public void ConsumerId_ForArraysOfGenericTypes_UsesStableNamesAndPreservesArrayShape()
    {
        const string stablePair = "System.Collections.Generic.KeyValuePair`2[System.String,System.Int32]";
        const string stableList = "System.Collections.Generic.List`1[System.Int32]";
        var types = new (Type Type, string Name)[]
        {
            (typeof(List<KeyValuePair<string, int>[]>), $"System.Collections.Generic.List`1[{stablePair}[]]"),
            (typeof(List<int>[][]), $"{stableList}[][]"),
            (typeof(List<int>[,]), $"{stableList}[,]"),
            (typeof(List<int>).MakeArrayType(1), $"{stableList}[*]"),
            (typeof(int[]), "System.Int32[]"),
        };

        foreach (var (type, name) in types)
        {
            Assert.Equal(name, InboxConsumerId.StableName(type));
            Assert.Equal(InboxConsumerId.Of(name), InboxConsumerId.Of(type));
        }
    }

    private sealed class Renamed;
    private sealed class Impostor;
    private sealed class Unnamed;

    [Fact]
    public void Name_KeepsTheIdOfTheOldTypeName_AndRefusesASecondConsumerWithIt()
    {
        const string old = "Shop.OldNamespace.OldConsumer";
        var id = InboxConsumerId.Name(typeof(Renamed), old);

        Assert.Equal(InboxConsumerId.Of(old), id);
        Assert.Equal(id, InboxConsumerId.Of(typeof(Renamed)));
        Assert.Equal(id, InboxConsumerId.Name(typeof(Renamed), old)); // A second host in the process.
        Assert.Throws<InvalidOperationException>(() => InboxConsumerId.Name(typeof(Impostor), old));
        Assert.Throws<InvalidOperationException>(() => InboxConsumerId.Name(typeof(Renamed), "another"));
        // A consumer without a name, on either side.
        var unnamed = InboxConsumerId.Of(typeof(Unnamed));
        Assert.Throws<InvalidOperationException>(() => InboxConsumerId.Name(typeof(Impostor), typeof(Unnamed).FullName!));
        Assert.Equal(unnamed, InboxConsumerId.Name(typeof(Unnamed), typeof(Unnamed).FullName!));
        InboxConsumerId.Name(typeof(Impostor), typeof(Late).FullName!);
        Assert.Throws<InvalidOperationException>(() => InboxConsumerId.Of(typeof(Late)));
    }

    private sealed class Late;
    private sealed class RaceA<T>;
    private sealed class RaceB<T>;
    private sealed class Handler<T>;

    // Two consumers with one id skip each other's messages, so of two calls at the same time only one may succeed.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TwoTypesThatTakeOneIdAtTheSameTime_OneIsRefused(bool bothNamed)
    {
        // Fresh types for each round, and other ones for each case.
        var (a, b) = bothNamed ? (typeof(int), typeof(int)) : (typeof(long), typeof(long));
        using var barrier = new Barrier(2);
        for (var round = 0; round < 300; round++)
        {
            (a, b) = (typeof(RaceA<>).MakeGenericType(round % 20 == 0 ? a : a.GenericTypeArguments[0].MakeArrayType()),
                typeof(RaceB<>).MakeGenericType(round % 20 == 0 ? b : b.GenericTypeArguments[0].MakeArrayType()));
            var (first, second, name) = (a, b, InboxConsumerId.StableName(b));
            bool Succeeds(Action register)
            {
                barrier.SignalAndWait();
                try { register(); return true; }
                catch (InvalidOperationException) { return false; }
            }
            var one = Task.Run(() => Succeeds(() => InboxConsumerId.Name(first, name)));
            var two = Task.Run(() => Succeeds(() => _ = bothNamed ? InboxConsumerId.Name(second, name) : InboxConsumerId.Of(second)));
            Assert.True(await one ^ await two, $"round {round}: {one.Result} {two.Result}");
        }
    }

    // Reflection's full name of a closed generic type has the assembly versions of its arguments; the id never had them.
    [Fact]
    public void Name_OfAGenericConsumer_RefusesReflectionsFullName_AndSaysTheNameThatKeepsTheId()
    {
        var type = typeof(Handler<List<int>>);
        var stable = InboxConsumerId.StableName(type);

        var refused = Assert.Throws<ArgumentException>("name", () => InboxConsumerId.Name(type, type.FullName!));

        Assert.Contains($"\"{stable}\"", refused.Message);
        Assert.Equal(InboxConsumerId.Hash(type), InboxConsumerId.Name(type, stable));
    }

    [Fact]
    public void ConsumerId_OfTwoConsumersOfOneMessage_IsEachOnesOwn_InAnyOrder()
    {
        for (var round = 0; round < 3; round++)
        {
            Assert.Equal(InboxConsumerId.Of(typeof(FirstConsumer)), new FirstConsumer().Id);
            Assert.Equal(InboxConsumerId.Of(typeof(SecondConsumer)), new SecondConsumer().Id);
            Assert.Equal(InboxConsumerId.Of(typeof(SecondConsumer)), new SecondConsumer().Id);
            Assert.Equal(42, new OverridingConsumer().Id);
        }
    }

#if DEBUG
    [Fact(Skip = "Allocation bound is measured on Release builds only.")]
#else
    [Fact]
#endif
    public void ConsumerId_OfARepeatedConsumerType_AllocatesNothing()
    {
        _ = new FirstConsumer().Id;
        var consumer = new FirstConsumer();
        var before = GC.GetAllocatedBytesForCurrentThread();
        var id = consumer.Id;
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(InboxConsumerId.Of(typeof(FirstConsumer)), id);
        Assert.Equal(0, allocated);
    }

    public sealed class Outer<T>
    {
        public sealed class Inner<TInner>;
    }

    public static class Nested
    {
        public sealed class Deeper;
    }

    public sealed record Message(Guid OutboxMessageId) : IOutboxEvent;

    public abstract class ExposingConsumer : InboxConsumer<Message>
    {
        protected ExposingConsumer() : base(new NoRepository(), NullLogger<InboxConsumer<Message>>.Instance) { }

        public int Id => ConsumerId;

        protected override Task ConsumeMessage(Message message, IInboxProcessingSession session, CancellationToken ct) =>
            Task.CompletedTask;
    }

    private sealed class NoRepository : IInboxRepository
    {
        public ValueTask<IInboxProcessingSession?> BeginProcessingAsync(Guid messageId, int consumerId, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public ValueTask ExecuteProcessingAsync<TState>(Func<TState, CancellationToken, ValueTask> attempt, TState state,
            CancellationToken ct = default) => throw new NotSupportedException();
    }

    [Fact]
    public void Constructor_WithoutRepositoryOrLogger_Throws()
    {
        Assert.Equal("inboxRepository", Assert.Throws<ArgumentNullException>(() => new NullArguments(null, NullLogger<InboxConsumer<Message>>.Instance)).ParamName);
        Assert.Equal("logger", Assert.Throws<ArgumentNullException>(() => new NullArguments(new NoRepository(), null)).ParamName);
    }

    private sealed class NullArguments(IInboxRepository? repository, Microsoft.Extensions.Logging.ILogger<InboxConsumer<Message>>? logger)
        : InboxConsumer<Message>(repository!, logger!)
    {
        protected override Task ConsumeMessage(Message message, IInboxProcessingSession session, CancellationToken ct) =>
            Task.CompletedTask;
    }

    public sealed class FirstConsumer : ExposingConsumer;

    public sealed class SecondConsumer : ExposingConsumer;

    public sealed class OverridingConsumer : ExposingConsumer
    {
        protected override int ConsumerId => 42;
    }
}
