using System.Net;
using System.Net.Sockets;

namespace Princz.Outbox.Test.TestUtils;

/// <summary>
/// A TCP proxy on a loopback port that can stop forwarding what the client sends, so the client's socket buffer fills
/// and its writes stand still: a broker that has stopped reading, made certain instead of raced for. What the server
/// sends is forwarded unless a cut was set or the answers are held.
/// </summary>
internal sealed class PausableTcpProxy : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly string _host;
    private readonly int _port;
    private readonly Lock _gate = new();
    private readonly List<Task> _running = [];
    private readonly List<TcpClient> _sockets = [];
    private volatile TaskCompletionSource? _paused, _held;
    private volatile bool _atOnce;
    private volatile byte[]? _holdAt;
    private readonly TaskCompletionSource _reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private long _serverBytesLeft = long.MaxValue;
    private long _refuseUntil;

    private PausableTcpProxy(string host, int port) => (_host, _port) = (host, port);

    /// <summary>Counts the messages of a PostgreSQL client by their first letter when it is set before the first connection.</summary>
    public PostgresFrames? Frames { get; init; }

    public static PausableTcpProxy Start(string host, int port, PostgresFrames? frames = null)
    {
        var proxy = new PausableTcpProxy(host, port) { Frames = frames };
        // Accepted sockets inherit it. While paused, the proxy then takes little of what the client sends, so a stall
        // does not depend on how far this machine lets a loopback receive buffer grow.
        proxy._listener.Server.ReceiveBufferSize = 64 * 1024;
        proxy._listener.Start();
        proxy.Track(proxy.AcceptAsync());
        return proxy;
    }

    /// <summary>The loopback port to connect to in place of the server's.</summary>
    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    /// <summary>Stops forwarding the client's bytes after the read in progress.</summary>
    public void Pause() => _paused ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Holds also what the read in progress brings. It waits for <see cref="Resume"/>, or is lost by a <see cref="Cut"/>.</summary>
    public void PauseAtOnce()
    {
        _atOnce = true;
        Pause();
    }

    /// <summary>Holds the client's bytes from the read on that completes this pattern: a request that is known to be sent and not to have
    /// reached the server. The task ends when that happens. <see cref="Resume"/> lets it go. Once for each proxy.</summary>
    public Task HoldAt(params byte[] pattern)
    {
        _holdAt = pattern;
        return _reached.Task;
    }

    public void Resume()
    {
        _atOnce = false;
        var paused = _paused;
        _paused = null;
        paused?.TrySetResult();
    }

    /// <summary>Holds what the server sends, while the client's bytes still reach it: an answer that is known to exist and never arrives.</summary>
    public void HoldAnswers() => _held ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Forwards answers again. After a <see cref="Cut"/> the held ones are lost.</summary>
    public void ReleaseAnswers()
    {
        var held = _held;
        _held = null;
        held?.TrySetResult();
    }

    /// <summary>Forwards only this many more bytes of what the server sends, then closes the connection: an answer lost at a
    /// counted position instead of a timed one.</summary>
    public void CutServerAfter(long bytes) => Interlocked.Exchange(ref _serverBytesLeft, bytes);

    /// <summary>Closes the connections open now, as a lost network would. New ones are closed at once for
    /// <paramref name="refuseFor"/>, as while a server restarts, and accepted again after it.</summary>
    public void Cut(TimeSpan refuseFor = default)
    {
        Interlocked.Exchange(ref _refuseUntil, Environment.TickCount64 + (long)refuseFor.TotalMilliseconds);
        lock (_gate)
        {
            foreach (var socket in _sockets) socket.Dispose();
            _sockets.Clear();
        }
    }

    /// <summary>Closes new connections at once for <paramref name="refuseFor"/>, and keeps the open ones.</summary>
    public void RefuseNewConnections(TimeSpan refuseFor) =>
        Interlocked.Exchange(ref _refuseUntil, Environment.TickCount64 + (long)refuseFor.TotalMilliseconds);

    private void Track(Task task)
    {
        lock (_gate) _running.Add(task);
    }

    private async Task AcceptAsync()
    {
        try
        {
            while (true)
            {
                var client = await _listener.AcceptTcpClientAsync(_stop.Token);
                if (Environment.TickCount64 < Interlocked.Read(ref _refuseUntil))
                {
                    client.Dispose();
                    continue;
                }

                lock (_gate) _sockets.Add(client);
                Track(ServeAsync(client));
            }
        }
        catch (OperationCanceledException) { }
        catch (SocketException) { }
        // Disposed, or stopped between two connections.
        catch (InvalidOperationException) { }
    }

    private async Task ServeAsync(TcpClient client)
    {
        using var _ = client;
        using var server = new TcpClient { NoDelay = true };
        try
        {
            await server.ConnectAsync(_host, _port, _stop.Token);
            // Both ends, or a cut would still deliver what a pause holds.
            lock (_gate) _sockets.Add(server);
            // When either direction ends, the sockets close and the other direction ends with them.
            await Task.WhenAny(PumpAsync(client.GetStream(), server.GetStream(), pausable: true),
                PumpAsync(server.GetStream(), client.GetStream(), pausable: false));
        }
        catch (OperationCanceledException) { }
        catch (IOException) { }
        catch (SocketException) { }
    }

    private async Task PumpAsync(NetworkStream from, NetworkStream to, bool pausable)
    {
        var buffer = new byte[64 * 1024];
        var frames = pausable ? Frames?.ForConnection() : null;
        byte[] before = [];
        try
        {
            while (true)
            {
                if (pausable && _paused is { } paused) await paused.Task.WaitAsync(_stop.Token);
                var read = await from.ReadAsync(buffer, _stop.Token);
                if (read == 0) return;
                frames?.Read(buffer.AsSpan(0, read));
                if (pausable && _holdAt is { } pattern)
                {
                    // A pattern can begin in one read and end in the next.
                    byte[] seen = [.. before, .. buffer.AsSpan(0, read)];
                    before = seen[^Math.Min(seen.Length, pattern.Length - 1)..];
                    if (seen.AsSpan().IndexOf(pattern) >= 0)
                    {
                        _holdAt = null;
                        PauseAtOnce();
                        _reached.TrySetResult();
                    }
                }
                if (pausable && _atOnce && _paused is { } later) await later.Task.WaitAsync(_stop.Token);
                if (!pausable && _held is { } held) await held.Task.WaitAsync(_stop.Token);
                if (!pausable && Interlocked.Read(ref _serverBytesLeft) is var left and not long.MaxValue)
                {
                    if (read >= left)
                    {
                        await to.WriteAsync(buffer.AsMemory(0, (int)left), _stop.Token);
                        return;
                    }

                    Interlocked.Add(ref _serverBytesLeft, -read);
                }

                await to.WriteAsync(buffer.AsMemory(0, read), _stop.Token);
            }
        }
        catch (OperationCanceledException) { }
        catch (IOException) { }
        catch (ObjectDisposedException) { }
    }

    /// <summary>Closes every connection, as a lost network would. A second call does nothing.</summary>
    public async ValueTask DisposeAsync()
    {
        if (_stop.IsCancellationRequested) return;
        await _stop.CancelAsync();
        _listener.Stop();
        Task[] running;
        lock (_gate) running = [.. _running];
        await Task.WhenAll(running);
        _listener.Dispose();
        _stop.Dispose();
    }
}
