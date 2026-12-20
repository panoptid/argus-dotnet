using System;
using System.Threading;
using System.Threading.Tasks;

namespace Panoptid.Argus;

/// <summary>
/// Waits for work that may ignore its cancellation token, as some HTTP handlers and most cache clients
/// do once a request is on the wire.
/// </summary>
internal static class Deadline
{
    /// <summary>
    /// Waits until <paramref name="task"/> ends or <paramref name="deadline"/> is canceled, whichever
    /// comes first. It never throws.
    /// </summary>
    /// <returns><see langword="true"/> when the task ended in time.</returns>
    public static async Task<bool> WaitAsync(Task task, CancellationToken deadline)
    {
        if (task.IsCompleted)
        {
            return true;
        }
        var expired = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using (deadline.Register(static state => ((TaskCompletionSource<bool>)state!).TrySetResult(true), expired))
        {
            await Task.WhenAny(task, expired.Task).ConfigureAwait(false);
        }
        return task.IsCompleted;
    }

    /// <summary>
    /// Lets go of a task nobody waits for any more: its exception is observed, so that it never reaches
    /// <see cref="TaskScheduler.UnobservedTaskException"/>, and <paramref name="resource"/> is disposed
    /// once the task has ended, because the task may still be using it.
    /// </summary>
    public static void Abandon(Task task, IDisposable? resource = null) =>
        task.ContinueWith(
            static (ended, state) =>
            {
                _ = ended.Exception;
                (state as IDisposable)?.Dispose();
            },
            resource,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
}
