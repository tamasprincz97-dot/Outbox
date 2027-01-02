using System.Net;
using System.Net.Sockets;
using Princz.Outbox.Test.TestUtils;
using Xunit;

namespace Princz.Outbox.Test.TestCases;

public sealed class PausableTcpProxyTests
{
    [Fact]
    public async Task HoldAt_FindsAPatternThatComesInTwoReads()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        await using var proxy = PausableTcpProxy.Start("127.0.0.1", ((IPEndPoint)listener.LocalEndpoint).Port);
        var held = proxy.HoldAt(1, 2, 3, 4);
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, proxy.Port);
        using var server = await listener.AcceptTcpClientAsync();
        var (sent, received) = (client.GetStream(), server.GetStream());

        await sent.WriteAsync(new byte[] { 0, 1, 2 });
        // Once it has arrived, the rest is another read.
        await received.ReadExactlyAsync(new byte[3]);
        await sent.WriteAsync(new byte[] { 3, 4 });

        await held.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.False(received.DataAvailable);
        proxy.Resume();
        var rest = new byte[2];
        await received.ReadExactlyAsync(rest);
        Assert.Equal([3, 4], rest);
    }
}
