using System.Collections.Concurrent;
using System.Runtime.ExceptionServices;
using System.Threading.Tasks.Sources;
using Xunit;

namespace Princz.Outbox.Test.TestUtils;

/// <summary>
/// An operation the test completes itself, on a thread it chooses. Whether continuations run inline on the completing
/// thread or on the thread pool is set per test.
/// </summary>
internal sealed class ControlledValueTaskSource : IValueTaskSource<int>
{
    private readonly TaskCompletionSource _registered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private ManualResetValueTaskSourceCore<int> _core;

    public ControlledValueTaskSource(bool runContinuationsAsynchronously = false) =>
        _core.RunContinuationsAsynchronously = runContinuationsAsynchronously;

    public ValueTask<int> Task => new(this, _core.Version);

    /// <summary>Completes when an awaiter has registered its continuation, so the test knows the method suspended.</summary>
    public Task Registered => _registered.Task;

    public void SetResult(int result) => _core.SetResult(result);

    public void SetException(Exception error) => _core.SetException(error);

    public int GetResult(short token) => _core.GetResult(token);

    public ValueTaskSourceStatus GetStatus(short token) => _core.GetStatus(token);

    public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
    {
        _core.OnCompleted(continuation, state, token, flags);
        _registered.TrySetResult();
    }
}

/// <summary>Records every post and runs the callback on the thread pool with itself as the current context.</summary>
internal sealed class RecordingSynchronizationContext : SynchronizationContext
{
    private int _posts;

    public int Posts => Volatile.Read(ref _posts);

    public override void Post(SendOrPostCallback d, object? state)
    {
        Interlocked.Increment(ref _posts);
        ThreadPool.QueueUserWorkItem(_ =>
        {
            var previous = Current;
            SetSynchronizationContext(this);
            try
            {
                d(state);
            }
            finally
            {
                SetSynchronizationContext(previous);
            }
        });
    }

    public override SynchronizationContext CreateCopy() => this;
}

/// <summary>Runs every task on one thread with the given name, so a test can see where a continuation ran.</summary>
internal sealed class SingleThreadTaskScheduler : TaskScheduler, IDisposable
{
    private readonly BlockingCollection<Task> _tasks = new();
    private readonly Thread _thread;

    public SingleThreadTaskScheduler(string threadName)
    {
        _thread = new Thread(() =>
        {
            foreach (var task in _tasks.GetConsumingEnumerable()) TryExecuteTask(task);
        }) { Name = threadName, IsBackground = true };
        _thread.Start();
    }

    protected override void QueueTask(Task task) => _tasks.Add(task);

    // Only on its own thread, so a task never runs anywhere else.
    protected override bool TryExecuteTaskInline(Task task, bool taskWasPreviouslyQueued) =>
        Thread.CurrentThread == _thread && TryExecuteTask(task);

    protected override IEnumerable<Task> GetScheduledTasks() => _tasks.ToArray();

    public void Dispose()
    {
        _tasks.CompleteAdding();
        _thread.Join(TestThreads.Timeout);
        _tasks.Dispose();
    }
}

/// <summary>Runs test code on threads the test names and waits for them with a deadline.</summary>
internal static class TestThreads
{
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    /// <summary>Runs <paramref name="action"/> on a new thread called <paramref name="name"/> and rethrows its exception.</summary>
    public static void Run(string name, Action action) => Run(name, 1, _ => action());

    /// <summary>Runs <paramref name="body"/> on <paramref name="count"/> new threads at once, each with its index.</summary>
    public static void Run(string name, int count, Action<int> body)
    {
        var errors = new ConcurrentQueue<Exception>();
        var threads = new Thread[count];
        for (var i = 0; i < count; i++)
        {
            var index = i;
            threads[i] = new Thread(() =>
            {
                try
                {
                    body(index);
                }
                catch (Exception e)
                {
                    errors.Enqueue(e);
                }
            }) { Name = count == 1 ? name : name + index, IsBackground = true };
        }

        foreach (var thread in threads) thread.Start();
        foreach (var thread in threads) Assert.True(thread.Join(Timeout), $"Thread {thread.Name} did not finish in time.");
        if (errors.TryDequeue(out var error)) ExceptionDispatchInfo.Throw(error);
    }

    /// <summary>
    /// Runs <paramref name="start"/> on the thread pool, where there is no synchronization context and the scheduler is
    /// the default one, so a plain await inside it resumes inline on the completing thread.
    /// </summary>
    public static T OnPool<T>(Func<T> start)
    {
        var task = Task.Factory.StartNew(start, CancellationToken.None, TaskCreationOptions.DenyChildAttach, TaskScheduler.Default);
        Assert.True(task.Wait(Timeout), "The start on the thread pool did not finish in time.");
        return task.Result;
    }
}
