// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// Adapted from dotnet/runtime v10.0.15 (a3788b7), src/libraries/System.Private.CoreLib/src/System/Runtime/CompilerServices/PoolingAsyncValueTaskMethodBuilderT.cs
// Changed: the boxes return to a shared BoxPool, a read before completion or with a stale token does not recycle, and
// resumption uses the public ExecutionContext.Run.

using System.Runtime.CompilerServices;
using System.Threading.Tasks.Sources;

namespace Princz.Outbox.Threading;

/// <summary>The <see cref="IValueTaskSource{TResult}"/> behind a <see cref="SharedPoolValueTaskMethodBuilder{TResult}"/> method.</summary>
/// <remarks>
/// Consumer contract: read the result once per operation, either before any continuation is registered or from or after
/// the registered continuation. A read after the operation reports completion but before the completing thread has
/// invoked the continuation is outside it: the read resets fields the completing thread still uses. Two concurrent reads
/// with the same token are outside it too. A read before completion or with a stale token throws
/// <see cref="InvalidOperationException"/> and leaves the box alone.
/// </remarks>
internal abstract class SharedPoolBox<TResult> : IValueTaskSource<TResult>, IValueTaskSource
{
    /// <summary>A mutable struct, so a field: every call works on this copy.</summary>
    protected ManualResetValueTaskSourceCore<TResult> _core;

    public short Version => _core.Version;

    public void SetResult(TResult result) => _core.SetResult(result);

    public void SetException(Exception error) => _core.SetException(error);

    public ValueTaskSourceStatus GetStatus(short token) => _core.GetStatus(token);

    /// <summary>Passes the awaiter's flags through unchanged; continuations run synchronously, as with the BCL builder.</summary>
    public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags) =>
        _core.OnCompleted(continuation, state, token, flags);

    public abstract TResult GetResult(short token);

    void IValueTaskSource.GetResult(short token) => GetResult(token);
}

/// <summary>Holds an exception thrown before the method's first suspension. Never pooled and never counted.</summary>
internal sealed class SyncFaultBox<TResult> : SharedPoolBox<TResult>
{
    public override TResult GetResult(short token) => _core.GetResult(token);
}

/// <summary>Holds one suspended state machine type. Its pool is shared by every thread in the process.</summary>
/// <remarks>The consumer contract of <see cref="SharedPoolBox{TResult}"/> applies: a valid read recycles the box.</remarks>
internal sealed class SharedPoolBox<TResult, TStateMachine> : SharedPoolBox<TResult>
    where TStateMachine : IAsyncStateMachine
{
    /// <summary>Idle boxes of this state machine type, process-wide.</summary>
    internal static readonly BoxPool<SharedPoolBox<TResult, TStateMachine>> Pool = new(typeof(TStateMachine).FullName ?? typeof(TStateMachine).Name);

    /// <summary>A static method rather than a lambda, as in the BCL, so no closure type is generated per instantiation.</summary>
    private static readonly ContextCallback s_callback = ExecutionContextCallback;

    /// <summary>The suspended method, run in place: never copied out of the box.</summary>
    public TStateMachine? StateMachine;

    /// <summary>The context captured at the last suspension; null when flow was suppressed.</summary>
    public ExecutionContext? Context;

    /// <summary>Created once per box and handed to every awaiter; it targets only this box.</summary>
    private readonly Action _moveNext;

    public SharedPoolBox() => _moveNext = MoveNext;

    public Action MoveNextAction => _moveNext;

    /// <summary>Checks the status first, so a premature or stale read throws without recycling a live box.</summary>
    public override TResult GetResult(short token)
    {
        // GetStatus also validates the token.
        if (_core.GetStatus(token) == ValueTaskSourceStatus.Pending)
            throw new InvalidOperationException("The operation has not completed yet.");
        try
        {
            return _core.GetResult(token);
        }
        finally
        {
            // Every field is cleared before the box is returned: another thread may rent it at once.
            StateMachine = default;
            Context = null;
            _core.Reset();
            Pool.Return(this);
        }
    }

    /// <summary>
    /// Resumes the method. No field of the box is read or written after StateMachine.MoveNext returns: the method's last
    /// step completes the box, and an inline continuation may recycle it and another thread rent it meanwhile.
    /// </summary>
    private void MoveNext()
    {
        var context = Context;
        if (context is null)
        {
            // ! The builder stores the state machine before it hands out this box's action.
            StateMachine!.MoveNext();
        }
        else
        {
            ExecutionContext.Run(context, s_callback, this);
        }
    }

    private static void ExecutionContextCallback(object? state)
    {
        // ! Only MoveNext passes state, as this box, whose state machine the builder stored before handing out its action.
        Unsafe.As<SharedPoolBox<TResult, TStateMachine>>(state!).StateMachine!.MoveNext();
    }
}
