using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Princz.Messaging;
using Princz.Outbox.Compression.Zstd;
using Princz.Outbox.Serialization.MessagePack;
using Princz.Outbox.Test.TestUtils;
using Xunit;

namespace Princz.Outbox.Test.TestCases;

// Compressed rows, from the transaction over the dispatcher and the broker to the handler, and on to the event of the handler.
public sealed partial class MessagingHostTests
{
    private IHost CompressingHost(byte[] current, params byte[][] previous) =>
        Host(m => m.AddHandler<ShipPlaced>().AddHandler<TellCustomer>(),
            before: services => services.AddZstdDictionaryOutboxSerializer(new SystemTextJsonOutboxSerializer(JsonSerializerOptions.Web), current, previous));

    [Fact]
    public async Task CompressedEvent_ReachesItsHandler_WhoseEventReachesTheNext()
    {
        using var host = CompressingHost(JsonZstd.Current, JsonZstd.Old);
        await host.StartAsync();
        var orders = await PublishAsync(host, 40);

        await EffectsAsync("told", 40);
        Assert.Equal((long)OutboxContentEncoding.ZstdDictionary, Convert.ToInt64(await ScalarAsync($"SELECT min(content_encoding) FROM {TestLayout.Tables.FirstInsert}")));
        Assert.Equal(40L, await ScalarAsync($"SELECT count(DISTINCT order_id) FROM host_effects WHERE order_id = ANY('{{{string.Join(',', orders)}}}')"));
        await host.StopAsync();
    }

    // The upgrade: rows of the old dictionary and plain ones were written before this host began.
    [Fact]
    public async Task RowsOfAnOlderDictionary_AndPlainOnes_AreSentAndHandledAfterAnUpgrade()
    {
        using (var plain = Host(m => m.AddHandler<ShipPlaced>().AddHandler<TellCustomer>())) await PublishAsync(plain, 5);
        using (var old = CompressingHost(JsonZstd.Old)) await PublishAsync(old, 5);
        using var host = CompressingHost(JsonZstd.Current, JsonZstd.Old);
        await PublishAsync(host, 5);
        await host.StartAsync();

        await EffectsAsync("told", 15);
        await host.StopAsync();
    }

    [Fact]
    public async Task CompressedContentThatIsNotJson_FailsTheStart()
    {
        using var host = Host(m => m.AddHandler<ShipPlaced>(),
            before: services => services.AddZstdDictionaryOutboxSerializer(new MessagePackOutboxSerializer(), JsonZstd.Current));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => host.StartAsync());
        Assert.Contains("JSON", error.Message, StringComparison.Ordinal);
    }
}
