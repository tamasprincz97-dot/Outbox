using System.Buffers;

namespace Princz.Outbox.Test.TestUtils;

/// <summary>Knows each array that is out. One that comes back twice, or was never lent, is a fault: with the shared pool two messages would
/// then write into one array.</summary>
internal sealed class CountingArrayPool : ArrayPool<byte>
{
    private readonly HashSet<byte[]> _held = [];
    private int _wrongReturns;

    /// <summary>Runs after an array was lent and before its renter has it.</summary>
    internal Action? Lent { get; set; }

    /// <summary>Runs before an array is taken back.</summary>
    internal Action? Returning { get; set; }

    internal int Held
    {
        get { lock (_held) return _held.Count; }
    }

    /// <summary>The most that were lent at one time.</summary>
    internal int Most { get; private set; }

    internal int Largest { get; private set; }

    internal int WrongReturns => Volatile.Read(ref _wrongReturns);

    public override byte[] Rent(int minimumLength)
    {
        // Never an empty one: that is a single object for all.
        var array = new byte[Math.Max(16, minimumLength)];
        lock (_held)
        {
            _held.Add(array);
            Most = Math.Max(Most, _held.Count);
            Largest = Math.Max(Largest, minimumLength);
        }
        Lent?.Invoke();
        return array;
    }

    public override void Return(byte[] array, bool clearArray = false)
    {
        Returning?.Invoke();
        lock (_held)
        {
            if (!_held.Remove(array)) _wrongReturns++;
        }
        // Who still reads it sees that it is gone.
        Array.Fill(array, (byte)'!');
    }
}
