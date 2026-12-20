using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Panoptid.Argus;

/// <summary>Why <see cref="BackgroundEvents.TryStart"/> did or did not start a report.</summary>
internal enum BackgroundStart
{
    Started,
    Full,
    Stopped,
}

/// <summary>Runs a bounded number of event reports in the background, and keeps track of other background work.</summary>
internal sealed class BackgroundEvents
{
    private readonly int _limit;
    private readonly HashSet<Task> _running = new();
    private bool _stopped;

    public BackgroundEvents(int limit) => _limit = limit;

    public BackgroundStart TryStart(Func<Task> report)
    {
        lock (_running)
        {
            if (_stopped)
            {
                return BackgroundStart.Stopped;
            }
            if (_running.Count >= _limit)
            {
                return BackgroundStart.Full;
            }
            var task = Task.Run(report);
            _running.Add(task);
            // Waits for the lock when the report is faster than this method.
            task.ContinueWith(Finished, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            return BackgroundStart.Started;
        }
    }

    /// <summary>
    /// Adds a task that is already running, so that <see cref="FlushAsync"/> waits for it. Neither the
    /// limit nor <see cref="Stop"/> applies.
    /// </summary>
    public void Track(Task task)
    {
        lock (_running)
        {
            _running.Add(task);
            task.ContinueWith(Finished, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
    }

    /// <summary>Refuses new reports. Those in flight go on.</summary>
    public void Stop()
    {
        lock (_running)
        {
            _stopped = true;
        }
    }

    /// <summary>Waits for the reports in flight at the time of the call.</summary>
    public async Task FlushAsync(CancellationToken cancellationToken)
    {
        Task[] running;
        lock (_running)
        {
            running = _running.ToArray();
        }
        if (running.Length == 0)
        {
            return;
        }
        var done = Task.WhenAll(running);
        var canceled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using (cancellationToken.Register(() => canceled.TrySetResult(true)))
        {
            if (await Task.WhenAny(done, canceled.Task).ConfigureAwait(false) != done)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }
        }
        await done.ConfigureAwait(false);
    }

    private void Finished(Task task)
    {
        _ = task.Exception; // reports never fail, but an exception must not go unobserved
        lock (_running)
        {
            _running.Remove(task);
        }
    }
}
