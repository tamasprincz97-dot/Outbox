using System.Net;
using System.Net.Sockets;

namespace Princz.Outbox.Test.TestUtils;

/// <summary>
/// A local TCP proxy that hands the server's bytes to the client 16 at a time, one chunk per millisecond, so frames the
/// server writes together arrive in separate reads, as they can through Docker Desktop's network on Windows. The client's
/// bytes pass through unchanged.
/// </summary>
internal sealed class SlowTcpProxy : IAsyncDisposable
{
    private const int ChunkBytes = 16;
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly string _host;
    private readonly int _port;
    private readonly Task _accepting;

    private SlowTcpProxy(string host, int port)
    {
        _host = host;
        _port = port;
        _listener.Start();
        _accepting = AcceptAsync();
    }

    /// <summary>A proxy to the server of <paramref name="uri"/>.</summary>
    internal static SlowTcpProxy To(Uri uri) => new(uri.Host, uri.Port);

    /// <summary><paramref name="uri"/> with its port moved to this proxy.</summary>
    internal string Through(Uri uri) => new UriBuilder(uri) { Port = ((IPEndPoint)_listener.LocalEndpoint).Port }.Uri.ToString();

    private async Task AcceptAsync()
    {
        var connections = new List<Task>();
        try
        {
            while (true)
                connections.Add(ForwardAsync(await _listener.AcceptTcpClientAsync(_stop.Token)));
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
        await Task.WhenAll(connections);
    }

    private async Task ForwardAsync(TcpClient client)
    {
        using var _ = client;
        using var server = new TcpClient();
        try
        {
            await server.ConnectAsync(_host, _port, _stop.Token);
            var toServer = client.GetStream().CopyToAsync(server.GetStream(), _stop.Token);
            var toClient = TrickleAsync(server.GetStream(), client.GetStream());
            await Task.WhenAny(toServer, toClient);
        }
        catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException) { }
    }

    private async Task TrickleAsync(NetworkStream from, NetworkStream to)
    {
        var buffer = new byte[65536];
        try
        {
            int read;
            while ((read = await from.ReadAsync(buffer, _stop.Token)) > 0)
            {
                for (var at = 0; at < read; at += ChunkBytes)
                {
                    await to.WriteAsync(buffer.AsMemory(at, Math.Min(ChunkBytes, read - at)), _stop.Token);
                    await Task.Delay(1, _stop.Token);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException) { }
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        _listener.Stop();
        await _accepting;
        _stop.Dispose();
    }
}
