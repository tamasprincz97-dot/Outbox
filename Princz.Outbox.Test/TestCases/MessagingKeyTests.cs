using System.Data;
using System.Reflection;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Princz.Messaging;
using Princz.Messaging.RabbitMq;
using Princz.Outbox.Persistence.Npgsql;
using Xunit;

namespace Princz.Outbox.Test.TestCases;

[Message("keys.first.v1")]
public sealed record FirstKeyed(Guid Order, int Number = 0, long Account = 0, string? Name = null);

[Message("keys.second.v1")]
public sealed record SecondKeyed(Guid Order);

/// <summary>How a key is found, hashed and read, and which classes with a key are refused. What a key does is in the tests of the receiver.</summary>
public sealed class MessagingKeyTests
{
    // Nobody listens there, and the check of the storage goes on without an answer.
    private const string Nowhere = "Host=127.0.0.1;Port=1;Database=none;Username=none;Timeout=1";

    private static readonly Guid Order = new("00112233-4455-6677-8899-aabbccddeeff");

    public class Handles<T> : IHandle<T>
    {
        public ValueTask HandleAsync(T message, MessageContext context, CancellationToken ct)
        {
            Handled.Value!.Add(message!);
            return ValueTask.CompletedTask;
        }
    }

    public class HandlesInTransaction<T> : IHandleInTransaction<T>
    {
        public ValueTask HandleAsync(T message, TransactionContext context, CancellationToken ct)
        {
            Handled.Value!.Add(message!);
            return ValueTask.CompletedTask;
        }
    }

    // What the handlers of this test got.
    private static readonly AsyncLocal<List<object>> Handled = new();

    public sealed class ByGuid : Handles<FirstKeyed>, IHandleByKey<FirstKeyed, Guid>
    {
        public static Guid KeyOf(FirstKeyed message) => message.Order;
    }

    public sealed class ByInt : Handles<FirstKeyed>, IHandleByKey<FirstKeyed, int>
    {
        public static int KeyOf(FirstKeyed message) => message.Number;
    }

    public sealed class ByLong : Handles<FirstKeyed>, IHandleByKey<FirstKeyed, long>
    {
        public static long KeyOf(FirstKeyed message) => message.Account;
    }

    public sealed class ByString : Handles<FirstKeyed>, IHandleByKey<FirstKeyed, string?>
    {
        public static string? KeyOf(FirstKeyed message) => message.Name;
    }

    public sealed class ByMaybeGuid : Handles<FirstKeyed>, IHandleByKey<FirstKeyed, Guid?>
    {
        public static Guid? KeyOf(FirstKeyed message) => message.Order == Guid.Empty ? null : message.Order;
    }

    public sealed class ByMaybeInt : Handles<FirstKeyed>, IHandleByKey<FirstKeyed, int?>
    {
        public static int? KeyOf(FirstKeyed message) => message.Number == 0 ? null : message.Number;
    }

    public sealed class ByMaybeLong : Handles<FirstKeyed>, IHandleByKey<FirstKeyed, long?>
    {
        public static long? KeyOf(FirstKeyed message) => message.Account == 0 ? null : message.Account;
    }

    // Guid and Guid? count as one type.
    public sealed class TwoMessages : Handles<FirstKeyed>, IHandle<SecondKeyed>, IHandleByKey<FirstKeyed, Guid>, IHandleByKey<SecondKeyed, Guid?>
    {
        public ValueTask HandleAsync(SecondKeyed message, MessageContext context, CancellationToken ct) => ValueTask.CompletedTask;

        public static Guid KeyOf(FirstKeyed message) => message.Order;

        public static Guid? KeyOf(SecondKeyed message) => message.Order;
    }

    public sealed class InTransaction : HandlesInTransaction<FirstKeyed>, IHandleByKey<FirstKeyed, Guid>
    {
        public static Guid KeyOf(FirstKeyed message) => message.Order;
    }

    public sealed class WithoutKey : Handles<FirstKeyed>;

    public sealed class ThrowingKey : Handles<FirstKeyed>, IHandleByKey<FirstKeyed, Guid>
    {
        public static Guid KeyOf(FirstKeyed message) => throw new InvalidOperationException("No key.");
    }

    public sealed class OnlyKey : IHandleByKey<FirstKeyed, Guid>
    {
        public static Guid KeyOf(FirstKeyed message) => message.Order;
    }

    public sealed class KeyForOneOfTwo : Handles<FirstKeyed>, IHandle<SecondKeyed>, IHandleByKey<FirstKeyed, Guid>
    {
        public ValueTask HandleAsync(SecondKeyed message, MessageContext context, CancellationToken ct) => ValueTask.CompletedTask;

        public static Guid KeyOf(FirstKeyed message) => message.Order;
    }

    public sealed class KeyForAnother : Handles<FirstKeyed>, IHandleByKey<FirstKeyed, Guid>, IHandleByKey<SecondKeyed, Guid>
    {
        public static Guid KeyOf(FirstKeyed message) => message.Order;

        public static Guid KeyOf(SecondKeyed message) => message.Order;
    }

    public sealed class TwoKeyTypes : Handles<FirstKeyed>, IHandle<SecondKeyed>, IHandleByKey<FirstKeyed, string>, IHandleByKey<SecondKeyed, Guid>
    {
        public ValueTask HandleAsync(SecondKeyed message, MessageContext context, CancellationToken ct) => ValueTask.CompletedTask;

        public static string KeyOf(FirstKeyed message) => message.Name!;

        public static Guid KeyOf(SecondKeyed message) => message.Order;
    }

    public sealed class TwoKeysForOne : Handles<FirstKeyed>, IHandleByKey<FirstKeyed, Guid>, IHandleByKey<FirstKeyed, Guid?>
    {
        static Guid IHandleByKey<FirstKeyed, Guid>.KeyOf(FirstKeyed message) => message.Order;

        static Guid? IHandleByKey<FirstKeyed, Guid?>.KeyOf(FirstKeyed message) => message.Order;
    }

    public sealed class ByDecimal : Handles<FirstKeyed>, IHandleByKey<FirstKeyed, decimal>
    {
        public static decimal KeyOf(FirstKeyed message) => message.Number;
    }

    public sealed class ByRecord : Handles<FirstKeyed>, IHandleByKey<FirstKeyed, SecondKeyed>
    {
        public static SecondKeyed KeyOf(FirstKeyed message) => new(message.Order);
    }

    [Handler(IsolationLevel = IsolationLevel.RepeatableRead)]
    public sealed class StrictKey : HandlesInTransaction<FirstKeyed>, IHandleByKey<FirstKeyed, Guid>
    {
        public static Guid KeyOf(FirstKeyed message) => message.Order;
    }

    [Handler(TimeoutSeconds = -1)]
    public sealed class UnlimitedKey : Handles<FirstKeyed>, IHandleByKey<FirstKeyed, Guid>
    {
        public static Guid KeyOf(FirstKeyed message) => message.Order;
    }

    [Handler(TimeoutSeconds = 5)]
    public sealed class LimitedKey : Handles<FirstKeyed>, IHandleByKey<FirstKeyed, Guid>
    {
        public static Guid KeyOf(FirstKeyed message) => message.Order;
    }

    private sealed class TypesOnly(params Type[] types) : Assembly
    {
        public override Type[] GetTypes() => types;
    }

    private static ServiceProvider Build(Type handler, string? schema = null, TimeSpan? timeout = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        if (schema is not null) services.AddOutboxSchema(schema);
        services.AddMessaging(m => m.ForService("keys").UseNpgsql(Nowhere).AddHandlers(new TypesOnly(handler)).UseRabbitMq(new Uri("amqp://127.0.0.1:1"), options =>
        {
            if (timeout is { } limit) options.HandlerTimeout = limit;
        }));
        return services.BuildServiceProvider();
    }

    private static HandlerEndpoint Endpoint(IServiceProvider services) => Assert.Single(services.GetRequiredService<HandlerEndpoints>().All);

    private static Delivery Delivery(HandlerRoute route, FirstKeyed? message = null) => new()
    {
        MessageId = Guid.NewGuid(),
        Route = route,
        Body = JsonSerializer.SerializeToUtf8Bytes(message ?? new(Order), JsonSerializerOptions.Web),
    };

    // Worked out by a program outside the library. PostgreSQL locks these numbers, so two releases with other ones would not wait for each other.
    [Theory]
    [InlineData("outbox", -449261514, -459925883, -738515722, 457887490)]
    [InlineData("orders", 1301078344, -1099195433, -1748813900, -1763576456)]
    public void KeyHash_HasFixedValues(string schema, int guid, int number, int large, int text)
    {
        var seed = KeyHash.Seed(schema);
        Assert.Equal((guid, number, large, text), (KeyHash.Of(seed, Order), KeyHash.Of(seed, -2), KeyHash.Of(seed, (1L << 40) + 7), KeyHash.Of(seed, "rendelő-7")));
    }

#if DEBUG
    [Theory(Skip = "Allocation bound is measured on Release builds only.")]
#else
    [Theory]
#endif
    [InlineData(typeof(ByGuid))]
    [InlineData(typeof(ByInt))]
    [InlineData(typeof(ByLong))]
    [InlineData(typeof(ByString))]
    [InlineData(typeof(ByMaybeGuid))]
    [InlineData(typeof(ByMaybeInt))]
    [InlineData(typeof(ByMaybeLong))]
    public void KeyHash_AllocatesNothing(Type handler)
    {
        using var services = Build(handler);
        var keyOf = Endpoint(services).Routes["keys.first.v1"].KeyOf!;
        object message = new FirstKeyed(Order, 7, 8, "nine");
        var sum = keyOf(message);
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 1_000; i++) sum += keyOf(message);
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
        Assert.NotNull(sum);
    }

    [Fact]
    public void Key_IsTheHashForTheSchema_OrNull()
    {
        foreach (var schema in new[] { "outbox", "orders" })
        {
            var seed = KeyHash.Seed(schema);
            var full = new FirstKeyed(Order, 7, 8, "nine");
            Assert.Equal([KeyHash.Of(seed, Order), KeyHash.Of(seed, 7), KeyHash.Of(seed, 8L), KeyHash.Of(seed, "nine"), KeyHash.Of(seed, Order), KeyHash.Of(seed, 7), KeyHash.Of(seed, 8L)],
                new[] { typeof(ByGuid), typeof(ByInt), typeof(ByLong), typeof(ByString), typeof(ByMaybeGuid), typeof(ByMaybeInt), typeof(ByMaybeLong) }.Select(handler => KeyOf(handler, schema, full)));
        }
        Assert.All([typeof(ByString), typeof(ByMaybeGuid), typeof(ByMaybeInt), typeof(ByMaybeLong)], handler => Assert.Null(KeyOf(handler, "outbox", new(Guid.Empty))));

        static int? KeyOf(Type handler, string schema, FirstKeyed message)
        {
            using var services = Build(handler, schema);
            var route = Endpoint(services).Routes["keys.first.v1"];
            var delivery = Delivery(route, message);
            route.ReadKey(delivery);
            Assert.Null(delivery.KeyFailure);
            return delivery.Key;
        }
    }

    [Fact]
    public void Endpoint_KnowsWhetherItsClassHasAKey()
    {
        using var with = Build(typeof(TwoMessages));
        using var without = Build(typeof(WithoutKey));
        Assert.Equal((true, false), (Endpoint(with).HasKey, Endpoint(without).HasKey));
        Assert.Equal(2, Endpoint(with).Routes.Count);
        Assert.All(Endpoint(with).Routes.Values, route => Assert.NotNull(route.KeyOf));
        Assert.All(Endpoint(without).Routes.Values, route => Assert.Null(route.KeyOf));
    }

    [Theory]
    [InlineData(typeof(ByGuid))]
    [InlineData(typeof(InTransaction))]
    public async Task FirstRun_GetsTheObjectOfTheKey_AndTheNextOneDecodesAgain(Type handler)
    {
        Handled.Value = [];
        await using var services = Build(handler);
        var delivery = Delivery(Assert.Single(Endpoint(services).Routes.Values));

        delivery.Route.ReadKey(delivery);
        var message = delivery.Message;
        // A handler can change what it gets.
        await RunAsync(delivery);
        await RunAsync(delivery);

        Assert.NotNull(message);
        Assert.Equal(2, Handled.Value.Count);
        Assert.Same(message, Handled.Value[0]);
        Assert.NotSame(message, Handled.Value[1]);
        Assert.Equal(message, Handled.Value[1]);
    }

    private static ValueTask RunAsync(Delivery delivery) => delivery.Route is TransactionRoute route
        ? route.HandleAsync(delivery, (TransactionContext)null!, default) : delivery.Route.HandleAsync(delivery, (MessageContext)null!, default);

    [Fact]
    public async Task KeyOfThatThrows_FailsEachRun_AndTheHandlerIsNotCalled()
    {
        Handled.Value = [];
        await using var services = Build(typeof(ThrowingKey));
        var delivery = Delivery(Assert.Single(Endpoint(services).Routes.Values));

        delivery.Route.ReadKey(delivery);

        Assert.Null(delivery.Key);
        for (var i = 0; i < 2; i++) Assert.Equal("No key.", (await Assert.ThrowsAsync<InvalidOperationException>(() => RunAsync(delivery).AsTask())).Message);
        Assert.Empty(Handled.Value);
    }

    [Fact]
    public async Task UnreadableBody_StaysUnreadable()
    {
        await using var services = Build(typeof(ByGuid));
        var delivery = Delivery(Assert.Single(Endpoint(services).Routes.Values));
        delivery.Body = "{"u8.ToArray();

        delivery.Route.ReadKey(delivery);

        Assert.IsType<UnreadableMessageException>(delivery.KeyFailure);
        await Assert.ThrowsAsync<UnreadableMessageException>(() => RunAsync(delivery).AsTask());
    }

    // Decoding it may be what ended the process. The object of a delivery is used again, so what the last one left must go.
    [Fact]
    public async Task SpareDelivery_IsNotDecoded_AndKeepsNothingOfTheLastOne()
    {
        await using var services = Build(typeof(ByGuid));
        var delivery = Delivery(Assert.Single(Endpoint(services).Routes.Values));
        delivery.Route.ReadKey(delivery);
        Assert.NotNull(delivery.Key);
        (delivery.IsSpare, delivery.Body) = (true, "{"u8.ToArray());

        delivery.Route.ReadKey(delivery);

        Assert.Equal((null, null, null), (delivery.Key, delivery.Message, delivery.KeyFailure));
    }

    [Theory]
    [InlineData(typeof(OnlyKey), "IHandle<T>")]
    [InlineData(typeof(KeyForOneOfTwo), nameof(SecondKeyed))]
    [InlineData(typeof(KeyForAnother), nameof(SecondKeyed))]
    [InlineData(typeof(TwoKeyTypes), "System.String and System.Guid")]
    [InlineData(typeof(TwoKeysForOne), "exactly one")]
    [InlineData(typeof(ByDecimal), "System.Decimal")]
    [InlineData(typeof(ByRecord), nameof(SecondKeyed))]
    [InlineData(typeof(StrictKey), "ReadCommitted")]
    public void KeyThatCannotHold_FailsTheRegistration(Type handler, string says)
    {
        var message = Assert.Throws<InvalidOperationException>(() => Build(handler)).Message;
        Assert.Contains(handler.Name, message, StringComparison.Ordinal);
        Assert.Contains(says, message, StringComparison.Ordinal);
    }

    // One handler that hangs would keep its key, and its key would fill the prefetch.
    [Theory]
    [InlineData(typeof(UnlimitedKey), null, true)]
    [InlineData(typeof(ByGuid), -1, true)]
    [InlineData(typeof(ByGuid), null, false)]
    [InlineData(typeof(LimitedKey), -1, false)]
    [InlineData(typeof(WithoutKey), -1, false)]
    public async Task KeyWithoutATimeLimit_FailsTheStart(Type handler, int? seconds, bool fails)
    {
        await using var services = Build(handler, timeout: seconds is null ? null : Timeout.InfiniteTimeSpan);
        var start = services.GetRequiredService<RabbitMqReceivers>().StartAsync(default);
        if (!fails)
        {
            await start;
            return;
        }
        var message = (await Assert.ThrowsAsync<InvalidOperationException>(() => start)).Message;
        Assert.Contains(handler.Name, message, StringComparison.Ordinal);
        Assert.Contains("TimeoutSeconds", message, StringComparison.Ordinal);
    }
}
