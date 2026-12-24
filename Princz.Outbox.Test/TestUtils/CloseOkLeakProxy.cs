using System.Net;
using System.Net.Sockets;

namespace Princz.Outbox.Test.TestUtils;

/// <summary>
/// An AMQP 0.9.1 proxy on a loopback port that, once, follows the client's channel.close-ok with a copy of the last
/// basic.publish the client sent on that channel. That is the order of frames the client writes when a publish passes the
/// client's open check before a broker's channel close arrives and its frames are written after the client's close-ok. The
/// broker then closes the whole connection with 504 CHANNEL_ERROR. Every connection after that is forwarded unchanged.
/// </summary>
internal sealed class CloseOkLeakProxy : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly Uri _server;
    private readonly Lock _gate = new();
    private readonly List<Task> _running = [];
    private int _leaked;

    private CloseOkLeakProxy(Uri server) => _server = server;

    public static CloseOkLeakProxy Start(Uri server)
    {
        var proxy = new CloseOkLeakProxy(server);
        proxy._listener.Start();
        proxy.Track(proxy.AcceptAsync());
        return proxy;
    }

    /// <summary>The server's URI with this proxy's address.</summary>
    public Uri Uri => new UriBuilder(_server) { Host = "127.0.0.1", Port = ((IPEndPoint)_listener.LocalEndpoint).Port }.Uri;

    private void Track(Task task)
    {
        lock (_gate) _running.Add(task);
    }

    private async Task AcceptAsync()
    {
        try
        {
            while (true) Track(ServeAsync(await _listener.AcceptTcpClientAsync(_stop.Token)));
        }
        catch (OperationCanceledException) { }
        catch (SocketException) { }
        catch (ObjectDisposedException) { }
    }

    private async Task ServeAsync(TcpClient client)
    {
        using var _ = client;
        using var server = new TcpClient { NoDelay = true };
        try
        {
            await server.ConnectAsync(_server.Host, _server.Port, _stop.Token);
            // When either direction ends, the sockets close and the other direction ends with them.
            await Task.WhenAny(ForwardFramesAsync(client.GetStream(), server.GetStream()),
                server.GetStream().CopyToAsync(client.GetStream(), _stop.Token));
        }
        catch (OperationCanceledException) { }
        catch (IOException) { }
        catch (SocketException) { }
    }

    /// <summary>Forwards the client's protocol header, then frame by frame: type, channel, payload size, payload, end octet.</summary>
    private async Task ForwardFramesAsync(NetworkStream from, NetworkStream to)
    {
        var ct = _stop.Token;
        // The frames of the last publish per channel, and of the one being read.
        var last = new Dictionary<int, List<byte[]>>();
        var reading = new Dictionary<int, List<byte[]>>();
        try
        {
            var header = new byte[8];
            await from.ReadExactlyAsync(header, ct);
            await to.WriteAsync(header, ct);
            var head = new byte[7];
            while (true)
            {
                await from.ReadExactlyAsync(head, ct);
                var size = (head[3] << 24) | (head[4] << 16) | (head[5] << 8) | head[6];
                var frame = new byte[7 + size + 1];
                head.CopyTo(frame, 0);
                await from.ReadExactlyAsync(frame.AsMemory(7), ct);
                await to.WriteAsync(frame, ct);
                int type = frame[0], channel = (frame[1] << 8) | frame[2];
                if (type == 1)
                {
                    int classId = (frame[7] << 8) | frame[8], methodId = (frame[9] << 8) | frame[10];
                    // basic.publish starts a message; channel.close-ok is the client's answer to the broker's close.
                    if (classId == 60 && methodId == 40)
                    {
                        reading[channel] = [frame];
                    }
                    else if (classId == 20 && methodId == 41 && last.TryGetValue(channel, out var publish) &&
                             Interlocked.CompareExchange(ref _leaked, 1, 0) == 0)
                    {
                        foreach (var part in publish) await to.WriteAsync(part, ct);
                    }
                }
                // A content header, then body frames: the tests send bodies that fit one frame.
                else if (type is 2 or 3 && reading.TryGetValue(channel, out var parts))
                {
                    parts.Add(frame);
                    if (type == 3) last[channel] = parts;
                }
            }
        }
        catch (EndOfStreamException) { }
        catch (OperationCanceledException) { }
        catch (IOException) { }
        catch (ObjectDisposedException) { }
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        _listener.Stop();
        Task[] running;
        lock (_gate) running = [.. _running];
        await Task.WhenAll(running);
        _listener.Dispose();
        _stop.Dispose();
    }
}
