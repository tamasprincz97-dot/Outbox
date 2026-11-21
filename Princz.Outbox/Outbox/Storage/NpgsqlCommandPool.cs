using System.Collections.Concurrent;
using Npgsql;

namespace Princz.Outbox.Outbox.Storage;

/// <summary>Reuses typed parameters without retaining an open connection or a payload reference.</summary>
internal sealed class NpgsqlCommandPool(Func<NpgsqlCommand> factory) : IDisposable
{
    private readonly ConcurrentQueue<NpgsqlCommand> _commands = new();
    private readonly int _capacity = Math.Max(2, Environment.ProcessorCount * 2);
    private int _retained;
    private int _disposed;

    internal NpgsqlCommand Rent(NpgsqlConnection connection)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (_commands.TryDequeue(out var command)) Interlocked.Decrement(ref _retained);
        else command = factory();
        command.Connection = connection;
        return command;
    }

    internal void Return(NpgsqlCommand command)
    {
        command.Transaction = null;
        command.Connection = null;
        var retain = true;
        var parameters = command.Parameters;
        for (var i = 0; i < parameters.Count; i++)
        {
            var parameter = parameters[i];
            if (parameter is NpgsqlParameter<List<Guid>> ids) retain &= Reset(ids.TypedValue!);
            else if (parameter is NpgsqlParameter<List<int>> counts) retain &= Reset(counts.TypedValue!);
            else if (parameter is NpgsqlParameter<List<string>> errors) retain &= Reset(errors.TypedValue!);
            else if (parameter is NpgsqlParameter<List<TimeSpan>> delays) retain &= Reset(delays.TypedValue!);
            else if (parameter is NpgsqlParameter<string> text) text.TypedValue = string.Empty;
        }
        if (!retain || Volatile.Read(ref _disposed) != 0) { command.Dispose(); return; }
        if (Interlocked.Increment(ref _retained) > _capacity)
        {
            Interlocked.Decrement(ref _retained);
            command.Dispose();
            return;
        }
        _commands.Enqueue(command);
        // Dispose can race a returning operation; it must not leave a late enqueue retained.
        if (Volatile.Read(ref _disposed) != 0) Drain();
    }

    private static bool Reset<T>(List<T> values)
    {
        values.Clear();
        return values.Capacity <= 4096;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0) Drain();
    }

    private void Drain()
    {
        while (_commands.TryDequeue(out var command))
        {
            Interlocked.Decrement(ref _retained);
            command.Dispose();
        }
    }
}
