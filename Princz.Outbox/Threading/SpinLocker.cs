// Adapted from ProtoPromise 3.5.2 (Package/Core/InternalShared/SpinLocker.cs), MIT, Copyright (c) 2019 timcassell.
// See THIRD-PARTY-NOTICES.md. Changes: one Enter that never sleeps for a millisecond (ProtoPromise's EnterWithoutSleep1),
// a test-and-test-and-set spin that reads before it writes, release by Volatile.Write, no debug attributes.

using System.Runtime.CompilerServices;

namespace Princz.Outbox.Threading;

/// <summary>
/// A non-reentrant spin lock for sections of a few instructions, such as a pool's push and pop. A struct: keep it in a
/// non-readonly field and never copy it.
/// </summary>
/// <remarks>
/// Use it only where nothing inside the section can block, allocate much or throw. <see cref="Lock"/> is the choice for
/// anything longer: a spinning waiter here yields its time slice but never blocks, so a preempted holder costs the waiters
/// their spins.
/// </remarks>
internal struct SpinLocker
{
    private int _locked;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryEnter() => Interlocked.Exchange(ref _locked, 1) == 0;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Enter()
    {
        if (!TryEnter()) EnterContended();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Exit() => Volatile.Write(ref _locked, 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void EnterContended()
    {
        var spinner = new SpinWait();
        do
        {
            // sleep1Threshold -1: yield and Sleep(0), never Sleep(1); the holder leaves within a few instructions.
            spinner.SpinOnce(sleep1Threshold: -1);
        }
        // Read before the exchange, so waiters do not keep taking the cache line from the holder.
        while (Volatile.Read(ref _locked) != 0 || !TryEnter());
    }
}
