# Shared-Pool Async Method Builder

## Overview
This directory contains async method builders for `ValueTask<TResult>` and `ValueTask` that reuse the objects of suspended methods.
The builder of .NET caches these objects per thread and per core. A window of publishes that complete on other threads
empties those caches, so every publish allocates again. The builder here takes the object, called a box, from one pool
that all threads share.

Apply it with `[AsyncMethodBuilder(typeof(SharedPoolValueTaskMethodBuilder<>))]`. In the library, one publish method in
each of the Transport.KafkaDekaf, Transport.MassTransit, Transport.Nats, Transport.RabbitMqAmqp10 and
Transport.Wolverine packages uses it, and so do the methods of Princz.Messaging and Persistence.Npgsql that every received
message passes: the group, its batch, and the transaction of an `IHandleInTransaction<T>`. All types are internal
and are in the namespace `Princz.Outbox.Threading`; other packages reach them through the `InternalsVisibleTo` list in
the project root.

`SharedPoolBox.cs` and `SharedPoolValueTaskMethodBuilder.cs` are adapted from dotnet/runtime v10.0.15 under the MIT
license. Keep their license headers and the entry in [THIRD-PARTY-NOTICES.md](../THIRD-PARTY-NOTICES.md).

## Interface
- `SharedPoolValueTaskMethodBuilder<TResult>` is the builder. Only compiler-generated code calls its members.
  [SharedPoolValueTaskMethodBuilder.cs:SharedPoolValueTaskMethodBuilder]
- `SharedPoolValueTaskMethodBuilder` is the same for a method that returns a `ValueTask`. It wraps the builder above with a `bool`
  that nobody reads. [SharedPoolValueTaskMethodBuilder.cs:TaskWithoutResult]
- `SharedPoolBox<TResult>` is the `IValueTaskSource<TResult>` behind the returned task, and
  `SharedPoolBox<TResult, TStateMachine>` the pooled box of one state machine type. [SharedPoolBox.cs:SharedPoolBox]
- `SyncFaultBox<TResult>` holds an exception that was thrown before the method first suspended. It is never pooled.
  [SharedPoolBox.cs:SyncFaultBox]
- `BoxPool<TBox>` is the bounded pool, with `TryRent()` and `Return(TBox box)`. [BoxPool.cs:BoxPool]
- `BoxPoolDiagnostics.Snapshot()` returns the counters of every pool in the process and their sum. The end-to-end
  benchmark reports them. [BoxPool.cs:BoxPoolDiagnostics]

## Invariants
- Read the result of a returned `ValueTask` once, either before a continuation is registered or from or after the
  registered continuation. A read between completion and the run of the continuation, or two concurrent reads, corrupts
  a box that another thread may use. Nothing checks this, so apply the builder only to methods whose callers follow it.
  [SharedPoolBox.cs:SharedPoolBox]
- A read before completion or with a stale token throws `InvalidOperationException` and leaves the box alone.
  [SharedPoolBox.cs:GetResult]
- A valid read returns the box to the pool, whether it returns a result or throws. All fields are cleared before the
  return, because another thread may rent the box at once. [SharedPoolBox.cs:GetResult]
- No field of a box may be touched after `StateMachine.MoveNext` returns. By then the box may belong to another
  operation. [SharedPoolBox.cs:MoveNext]
- On the first suspension, the box is assigned to the builder before the state machine is copied into it, so that the
  copy points to its own box. [SharedPoolValueTaskMethodBuilder.cs:GetBox]
- The execution context is captured at every suspension and restored when the method resumes.
  [SharedPoolValueTaskMethodBuilder.cs:ExecutionContext]
- A method that completes without suspending rents no box. [SharedPoolValueTaskMethodBuilder.cs:_syncDone]
- Each pool keeps at most 256 idle boxes. An empty pool makes the builder allocate, and a full pool drops the returned
  box, so the pool limits retained memory and not concurrency. [BoxPool.cs:Capacity]
- An exception from an awaiter's registration is rethrown on the thread pool, which ends the process. It must not return
  into the state machine, which could otherwise run twice at the same time.
  [SharedPoolValueTaskMethodBuilder.cs:ThrowOnThreadPool]
- The counters of `Snapshot` are not taken at one common instant, and the peaks in the total are sums of the peaks of
  the pools. [BoxPool.cs:Snapshot]

## Side Effects
- Each state machine type gets one static pool, which lives as long as the process and is never trimmed.
  [SharedPoolBox.cs:Pool]
- Every pool registers itself in a static list and is never removed. [BoxPool.cs:s_pools]
- Each rent and each return takes the lock of its pool once. The counter `Contended` shows how often a thread had to
  wait. [BoxPool.cs:Contended]

## Verification
- Run: `dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release` from the repository root. The test project
  needs Docker, because it uses Testcontainers.
- Run:
  `dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release --filter "FullyQualifiedName~SharedPoolBuilderTests"`
  from the repository root, for the tests that cover this directory.
