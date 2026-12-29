using System;
using System.Threading;
using System.Threading.Tasks;

namespace TorrServe.Windows.AppLifecycle;

/// <summary>
/// Runs enqueued async work one item at a time in FIFO order. A faulted item
/// faults its own returned task without stopping later items.
/// </summary>
internal sealed class SerialTaskQueue
{
    private readonly object _gate = new();
    private Task _tail = Task.CompletedTask;

    public Task Enqueue(Func<Task> work)
    {
        ArgumentNullException.ThrowIfNull(work);

        lock (_gate)
        {
            var next = _tail
                .ContinueWith(
                    _ => work(),
                    CancellationToken.None,
                    TaskContinuationOptions.None,
                    TaskScheduler.Default)
                .Unwrap();
            // Keep the chain alive after a fault; the caller still observes
            // the fault through the returned task.
            _tail = next.ContinueWith(
                static t => { _ = t.Exception; },
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
            return next;
        }
    }
}
