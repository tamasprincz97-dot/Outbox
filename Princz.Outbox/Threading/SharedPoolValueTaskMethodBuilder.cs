// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// Adapted from dotnet/runtime v10.0.15 (a3788b7), src/libraries/System.Private.CoreLib/src/System/Runtime/CompilerServices/PoolingAsyncValueTaskMethodBuilderT.cs
// Changed: boxes come from one pool per state machine shared by all threads, and only public runtime APIs are used.

using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;

namespace Princz.Outbox.Threading;

/// <summary>
/// Builds a <see cref="ValueTask{TResult}"/> for an async method, like <see cref="PoolingAsyncValueTaskMethodBuilder{TResult}"/>,
/// but rents the box that holds the suspended method from a pool all threads share. The BCL caches one box per thread
/// and one per core, which a window of publishes completing on other threads empties.
/// </summary>
/// <remarks>
/// Only for methods whose returned <see cref="ValueTask{TResult}"/> is read the way <see cref="SharedPoolBox{TResult}"/>
/// requires: once, and not between completion and the run of the registered continuation.
/// </remarks>
[StructLayout(LayoutKind.Auto)]
internal struct SharedPoolValueTaskMethodBuilder<TResult>
{
    /// <summary>Null until the method suspends or fails before suspending.</summary>
    private SharedPoolBox<TResult>? _box;
    /// <summary>The result of a method that completed without suspending.</summary>
    private TResult _result;
    /// <summary>True when the method completed successfully without suspending.</summary>
    private bool _syncDone;

    public static SharedPoolValueTaskMethodBuilder<TResult> Create() => default;

    /// <summary>The BCL's own start, which restores the caller's execution and synchronization contexts afterwards.</summary>
    [SuppressMessage("Performance", "CA1822:Mark members as static", Justification = "The async method builder pattern calls it on the instance.")]
    public void Start<TStateMachine>(ref TStateMachine stateMachine) where TStateMachine : IAsyncStateMachine =>
        default(AsyncValueTaskMethodBuilder<TResult>).Start(ref stateMachine);

    /// <summary>Legacy part of the builder pattern; the box is set up on the first suspension instead.</summary>
    [SuppressMessage("Performance", "CA1822:Mark members as static", Justification = "The async method builder pattern calls it on the instance.")]
    public readonly void SetStateMachine(IAsyncStateMachine stateMachine) => ArgumentNullException.ThrowIfNull(stateMachine);

    public void SetResult(TResult result)
    {
        if (_box is null)
        {
            _result = result;
            _syncDone = true;
        }
        else
        {
            _box.SetResult(result);
        }
    }

    /// <summary>
    /// Completes with the exception. An <see cref="OperationCanceledException"/> reads as canceled, whatever its token,
    /// as with the BCL builders. Before any suspension the exception goes into a box that is never pooled.
    /// </summary>
    public void SetException(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        (_box ??= new SyncFaultBox<TResult>()).SetException(exception);
    }

    public ValueTask<TResult> Task
    {
        get
        {
            if (_syncDone) return new ValueTask<TResult>(_result);
            // Compiler-generated code always reaches here with a box: the method either completed or suspended.
            var box = _box ?? throw new InvalidOperationException("The async method has neither completed nor suspended.");
            return new ValueTask<TResult>(box, box.Version);
        }
    }

    // ! For a method without a result. It has completed or suspended, as in Task, so there is a box.
    internal ValueTask TaskWithoutResult => _syncDone ? default : new ValueTask(_box!, _box!.Version);

    public void AwaitOnCompleted<TAwaiter, TStateMachine>(ref TAwaiter awaiter, ref TStateMachine stateMachine)
        where TAwaiter : INotifyCompletion
        where TStateMachine : IAsyncStateMachine
    {
        var box = GetBox(ref stateMachine);
        try
        {
            awaiter.OnCompleted(box.MoveNextAction);
        }
        catch (Exception e)
        {
            ThrowOnThreadPool(e);
        }
    }

    public void AwaitUnsafeOnCompleted<TAwaiter, TStateMachine>(ref TAwaiter awaiter, ref TStateMachine stateMachine)
        where TAwaiter : ICriticalNotifyCompletion
        where TStateMachine : IAsyncStateMachine
    {
        var box = GetBox(ref stateMachine);
        try
        {
            awaiter.UnsafeOnCompleted(box.MoveNextAction);
        }
        catch (Exception e)
        {
            ThrowOnThreadPool(e);
        }
    }

    /// <summary>
    /// Rethrows an exception from an awaiter's registration on the thread pool, as the BCL's Task.ThrowAsync does, which
    /// ends the process. It never returns into the state machine: a continuation registered before the throw could
    /// otherwise run MoveNext while the method's own catch runs. The box stays rented and is not recycled.
    /// </summary>
    private static void ThrowOnThreadPool(Exception e) =>
        ThreadPool.UnsafeQueueUserWorkItem(static state => state.Throw(), ExceptionDispatchInfo.Capture(e), preferLocal: false);

    /// <summary>
    /// The box for this suspension, in the BCL's order: the context is captured each time and stored only when it
    /// changed. On the first suspension the box is rented and assigned to this builder before the state machine is copied
    /// into it, so the copy's builder points at its own box.
    /// </summary>
    private SharedPoolBox<TResult, TStateMachine> GetBox<TStateMachine>(ref TStateMachine stateMachine)
        where TStateMachine : IAsyncStateMachine
    {
        // Null when flow is suppressed, ExecutionContext.Default when nothing flows.
        var context = ExecutionContext.Capture();
        if (_box is SharedPoolBox<TResult, TStateMachine> box)
        {
            if (!ReferenceEquals(box.Context, context)) box.Context = context;
            return box;
        }

        box = SharedPoolBox<TResult, TStateMachine>.Pool.TryRent() ?? new SharedPoolBox<TResult, TStateMachine>();
        _box = box;
        box.StateMachine = stateMachine;
        box.Context = context;
        return box;
    }
}

/// <summary>As <see cref="SharedPoolValueTaskMethodBuilder{TResult}"/>, for a method that returns a <see cref="ValueTask"/>.</summary>
[StructLayout(LayoutKind.Auto)]
internal struct SharedPoolValueTaskMethodBuilder
{
    // A mutable struct, so a field that is not readonly: every call works on this copy.
    private SharedPoolValueTaskMethodBuilder<bool> _inner;

    public ValueTask Task => _inner.TaskWithoutResult;

    public static SharedPoolValueTaskMethodBuilder Create() => default;
    public void Start<TStateMachine>(ref TStateMachine stateMachine) where TStateMachine : IAsyncStateMachine => _inner.Start(ref stateMachine);
    public readonly void SetStateMachine(IAsyncStateMachine stateMachine) => _inner.SetStateMachine(stateMachine);
    public void SetResult() => _inner.SetResult(true);
    public void SetException(Exception exception) => _inner.SetException(exception);
    public void AwaitOnCompleted<TAwaiter, TStateMachine>(ref TAwaiter awaiter, ref TStateMachine stateMachine)
        where TAwaiter : INotifyCompletion where TStateMachine : IAsyncStateMachine => _inner.AwaitOnCompleted(ref awaiter, ref stateMachine);
    public void AwaitUnsafeOnCompleted<TAwaiter, TStateMachine>(ref TAwaiter awaiter, ref TStateMachine stateMachine)
        where TAwaiter : ICriticalNotifyCompletion where TStateMachine : IAsyncStateMachine => _inner.AwaitUnsafeOnCompleted(ref awaiter, ref stateMachine);
}
