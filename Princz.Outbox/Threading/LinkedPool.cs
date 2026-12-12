// Adapted from ProtoPromise 3.5.2 (Package/Core/InternalShared/ValueCollectionsInternal.cs, ValueLinkedStackSafe, and
// Package/Core/InternalShared/PoolInternal.cs, ObjectPool), MIT, Copyright (c) 2019 timcassell. See THIRD-PARTY-NOTICES.md.
// Changes: generic over the pooled type instead of HandleablePromiseBase; null instead of a self-referencing sentinel;
// bounded, where ProtoPromise's pools never shrink; a pooled flag that turns a second return into an exception in release
// builds too (ProtoPromise checks only in its debug build); the lock-free empty check runs before the lock, not after a
// failed try; no Promise.Config switch, no ClearPool registry, no debug tracking.

using System.Runtime.CompilerServices;

namespace Princz.Outbox.Threading;

/// <summary>The link a <see cref="LinkedPool{T}"/> threads through its idle items: derive the pooled type from it.</summary>
/// <typeparam name="T">The deriving type.</typeparam>
internal abstract class LinkedPoolNode<T> where T : LinkedPoolNode<T>
{
    // Both written only under the owning pool's lock.
    internal T? PoolNext;
    internal bool InPool;
}

/// <summary>
/// A bounded stack of idle items, linked through the items themselves, so a rent or a return allocates nothing and touches
/// no array. A rent from an empty pool returns null without taking the lock; a return to a full pool drops the item.
/// </summary>
/// <remarks>
/// <para>
/// Rent and return each take a <see cref="SpinLocker"/> for two or three writes. A second return of an item that is still
/// in the pool throws <see cref="InvalidOperationException"/> and leaves the pool intact; a second return of an item the
/// pool dropped (it was full) is not detected.
/// </para>
/// <para>
/// Where the pool lives is the caller's choice. <see cref="AsyncWakeEvent"/> keeps one per event, so idle waiters go with
/// their event; a static field gives one pool per type for the process, as ProtoPromise's <c>ObjectPool</c> does.
/// </para>
/// </remarks>
internal sealed class LinkedPool<T> where T : LinkedPoolNode<T>
{
    private readonly int _capacity;
    private T? _head;
    private int _count;
#pragma warning disable S3459 // Assigned through its own methods: a mutable struct in a field that must not be readonly.
    private SpinLocker _locker;
#pragma warning restore S3459

    public LinkedPool(int capacity)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        _capacity = capacity;
    }

    /// <summary>Idle items held now.</summary>
    public int Count => Volatile.Read(ref _count);

    /// <summary>An idle item, or null when the pool is empty.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public T? TryRent()
    {
        // An empty pool is the common miss and needs no lock: a racing return only means this rent allocates.
        if (Volatile.Read(ref _head) is null) return null;
        _locker.Enter();
        var head = _head;
        if (head is not null)
        {
            _head = head.PoolNext;
            _count--;
            head.PoolNext = null;
            head.InPool = false;
        }
        _locker.Exit();
        return head;
    }

    /// <summary>Keeps <paramref name="item"/> for the next rent; false when the pool is full and the item was dropped.</summary>
    /// <exception cref="InvalidOperationException">The item is already in the pool.</exception>
    public bool Return(T item)
    {
        _locker.Enter();
        if (item.InPool)
        {
            _locker.Exit();
            ThrowReturnedTwice();
        }
        if (_count >= _capacity)
        {
            _locker.Exit();
            return false;
        }
        item.PoolNext = _head;
        item.InPool = true;
        _count++;
        Volatile.Write(ref _head, item);
        _locker.Exit();
        return true;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowReturnedTwice() =>
        throw new InvalidOperationException($"A {typeof(T).Name} was returned to its pool while already in it.");
}
