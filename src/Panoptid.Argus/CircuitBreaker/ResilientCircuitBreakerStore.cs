using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;

namespace Panoptid.Argus;

/// <summary>
/// Wraps a shared <see cref="ICircuitBreakerStore"/>, such as Redis, so that it can neither slow down
/// nor disable the circuit breaker.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item><description>
/// Every operation ends within its deadline (or when the caller cancels), even when the store blocks
/// or ignores its token. Once <see cref="MaxAbandonedStoreOps"/> abandoned operations are in flight,
/// no new shared store operation starts until one settles (a soft cap: concurrent calls already
/// admitted before the store hangs may still time out together before cool-down takes effect).
/// </description></item>
/// <item><description>
/// Failures and open periods are mirrored in process memory even while the shared store is healthy,
/// so streak continuity and open state survive a shared-cache outage. After a failure the store is
/// left alone for <see cref="CoolDown"/>, then a single operation tries the store again.
/// </description></item>
/// <item><description>
/// Open periods and failures recorded in process memory still count once the store is back.
/// </description></item>
/// </list>
/// It never throws.
/// </remarks>
internal sealed class ResilientCircuitBreakerStore : ICircuitBreakerStore
{
    /// <summary>How long the store is left alone after it failed.</summary>
    internal static readonly TimeSpan CoolDown = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Soft cap on abandoned in-flight shared store operations: no new shared store operation starts
    /// while at least this many abandoned operations are still running (calls short-circuit straight
    /// to process memory instead). Concurrent operations already admitted before the store hangs may
    /// temporarily exceed this threshold until they settle.
    /// </summary>
    internal const int MaxAbandonedStoreOps = 8;

    private readonly ICircuitBreakerStore _shared;
    private readonly InMemoryCircuitBreakerStore _local;
    private readonly TimeSpan _timeout;
    private readonly TimeSpan _longestOpenPeriod;
    private readonly Func<DateTimeOffset> _clock;
    private readonly SafeLogger _log;

    /// <summary>
    /// The time, in UTC ticks, from which the store may be tried again; 0 while it works.
    /// </summary>
    private long _retryAt;

    /// <summary>In-flight shared store operations abandoned after timeout or cancellation.</summary>
    private int _abandoned;

    /// <summary>Keys for which process memory knows of failures that the shared store may lack.</summary>
    private readonly ConcurrentDictionary<string, byte> _diverged = new(StringComparer.Ordinal);

    /// <summary>Creates a wrapper.</summary>
    /// <param name="shared">The store to protect.</param>
    /// <param name="timeout">The limit for each operation.</param>
    /// <param name="clock">Supplies the current time.</param>
    /// <param name="log">Receives the state of the store.</param>
    /// <param name="longestOpenPeriod">Longer shared open periods are ignored, as the breaker does.</param>
    public ResilientCircuitBreakerStore(
        ICircuitBreakerStore shared,
        TimeSpan timeout,
        Func<DateTimeOffset> clock,
        SafeLogger log,
        TimeSpan? longestOpenPeriod = null)
    {
        _shared = shared;
        _local = new InMemoryCircuitBreakerStore(clock);
        _timeout = timeout;
        _longestOpenPeriod = longestOpenPeriod ?? StoreCircuitBreaker.MaxRetryAfter;
        _clock = clock;
        _log = log;
    }

    /// <summary>Whether the store is being left alone after a failure.</summary>
    internal bool IsCoolingDown => Interlocked.Read(ref _retryAt) != 0;

    /// <summary>Current count of abandoned shared store operations still running.</summary>
    internal int AbandonedOperations => Volatile.Read(ref _abandoned);

    /// <summary>Reads the process-local mirrored state without touching the shared store.</summary>
    internal CircuitBreakerState PeekLocal(string key) => _local.Peek(key);

    public async ValueTask<CircuitBreakerState> LoadAsync(string key, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return await _local.LoadAsync(key, CancellationToken.None).ConfigureAwait(false);
        }
        var (answered, shared) = await TryAsync(token => _shared.LoadAsync(key, token), cancellationToken).ConfigureAwait(false);
        var local = await _local.LoadAsync(key, CancellationToken.None).ConfigureAwait(false);
        if (!answered)
        {
            return local;
        }
        var now = _clock();
        if (shared.OpenUntil - now > _longestOpenPeriod)
        {
            // Corrupt, or longer than this breaker honors: it must not hide or overwrite a valid local one.
            shared = new CircuitBreakerState(shared.Failures, default);
        }
        // Mirror valid shared open periods into process memory so an ensuing cache outage preserves them.
        if (shared.OpenUntil > local.OpenUntil)
        {
            var remaining = shared.OpenUntil - now;
            if (remaining > TimeSpan.Zero)
            {
                await _local.OpenAsync(
                    key,
                    new CircuitBreakerState(Math.Max(shared.Failures, local.Failures), shared.OpenUntil),
                    remaining + StoreCircuitBreaker.FailureWindow,
                    CancellationToken.None).ConfigureAwait(false);
            }
        }
        if (!_diverged.ContainsKey(key))
        {
            if (shared.Failures == 0 && local.Failures > 0)
            {
                await _local.ClearFailuresAsync(key, CancellationToken.None).ConfigureAwait(false);
            }
            else if (shared.Failures > local.Failures)
            {
                _local.RaiseFailures(key, shared.Failures, StoreCircuitBreaker.FailureWindow);
            }
            return new CircuitBreakerState(shared.Failures, Later(shared.OpenUntil, local.OpenUntil));
        }
        return new CircuitBreakerState(Math.Max(shared.Failures, local.Failures), Later(shared.OpenUntil, local.OpenUntil));
    }

    public async ValueTask<int> AddFailureAsync(string key, TimeSpan timeToLive, CancellationToken cancellationToken)
    {
        // Always mirror failures in process memory so streak continuity survives a shared-cache outage.
        var local = await _local.AddFailureAsync(key, timeToLive, CancellationToken.None).ConfigureAwait(false);
        var (answered, shared) = await TryAsync(token => _shared.AddFailureAsync(key, timeToLive, token), cancellationToken).ConfigureAwait(false);
        if (!answered)
        {
            _diverged[key] = 1;
            return local;
        }
        if (shared > local)
        {
            _local.RaiseFailures(key, shared, timeToLive);
        }
        return _diverged.ContainsKey(key) ? Math.Max(shared, local) : shared;
    }

    public async ValueTask ClearFailuresAsync(string key, CancellationToken cancellationToken)
    {
        var (answered, _) = await TryAsync(
            async token =>
            {
                await _shared.ClearFailuresAsync(key, token).ConfigureAwait(false);
                return true;
            },
            cancellationToken).ConfigureAwait(false);
        await _local.ClearFailuresAsync(key, CancellationToken.None).ConfigureAwait(false);
        if (answered)
        {
            _diverged.TryRemove(key, out _);
        }
    }

    public async ValueTask OpenAsync(string key, CircuitBreakerState state, TimeSpan timeToLive, CancellationToken cancellationToken)
    {
        // First, so that this process knows the breaker is open whatever the store does.
        await _local.OpenAsync(key, state, timeToLive, CancellationToken.None).ConfigureAwait(false);
        var (answered, _) = await TryAsync(
            async token =>
            {
                await _shared.OpenAsync(key, state, timeToLive, token).ConfigureAwait(false);
                return true;
            },
            cancellationToken).ConfigureAwait(false);
        if (!answered)
        {
            _diverged[key] = 1;
        }
    }

    private static DateTimeOffset Later(DateTimeOffset a, DateTimeOffset b) => a > b ? a : b;

    /// <summary>
    /// Runs one operation on the shared store, unless the caller canceled, the store is cooling down,
    /// or <see cref="MaxAbandonedStoreOps"/> abandoned operations are already in flight.
    /// </summary>
    /// <remarks>
    /// The operation runs on a thread of its own, because a cache client may block before it returns a
    /// task, and the wait ends at the deadline or caller cancellation even when the operation ignores
    /// its token. The deadline starts when the operation does: a thread pool too busy to start it
    /// within a deadline is not the store's fault, so the caller then gives up after two deadlines
    /// without a cool-down.
    /// </remarks>
    private async ValueTask<(bool Answered, T Value)> TryAsync<T>(
        Func<CancellationToken, ValueTask<T>> operation,
        CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested || !MayTry())
        {
            return default;
        }
        var deadline = new CancellationTokenSource();
        var patience = new CancellationTokenSource(_timeout + _timeout);
        var wait = cancellationToken.CanBeCanceled
            ? CancellationTokenSource.CreateLinkedTokenSource(deadline.Token, patience.Token, cancellationToken)
            : CancellationTokenSource.CreateLinkedTokenSource(deadline.Token, patience.Token);
        var start = cancellationToken.CanBeCanceled
            ? CancellationTokenSource.CreateLinkedTokenSource(patience.Token, cancellationToken)
            : null;
        var pending = Task.Run(
            () =>
            {
                deadline.CancelAfter(_timeout);
                return operation(deadline.Token).AsTask();
            },
            start?.Token ?? patience.Token);
        var ended = await Deadline.WaitAsync(pending, wait.Token).ConfigureAwait(false);
        var late = deadline.IsCancellationRequested;
        if (ended)
        {
            wait.Dispose();
            start?.Dispose();
            patience.Dispose();
            deadline.Dispose();
        }
        else
        {
            // Track abandoned in-flight operations and release resources once the task settles.
            Interlocked.Increment(ref _abandoned);
            _ = pending.ContinueWith(
                endedTask =>
                {
                    _ = endedTask.Exception;
                    Interlocked.Decrement(ref _abandoned);
                    wait.Dispose();
                    start?.Dispose();
                    patience.Dispose();
                    deadline.Dispose();
                },
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }
        try
        {
            if (!ended || pending.IsCanceled)
            {
                if (cancellationToken.IsCancellationRequested && !late)
                {
                    return default;
                }
                if (!late)
                {
                    _log.Log(ArgusLogLevel.Debug, "argus: breaker store operation skipped, the thread pool is busy");
                    return default;
                }
                throw new TimeoutException($"no answer within {_timeout.TotalMilliseconds:0} ms");
            }
            var value = await pending.ConfigureAwait(false);
            if (Interlocked.Exchange(ref _retryAt, 0) != 0)
            {
                _log.Log(ArgusLogLevel.Information, "argus: breaker store answers again");
            }
            return (true, value);
        }
        catch (Exception e)
        {
            var first = Interlocked.Exchange(ref _retryAt, (_clock() + CoolDown).UtcTicks) == 0;
            _log.Log(
                first ? ArgusLogLevel.Warning : ArgusLogLevel.Debug,
                "argus: breaker store failed, the circuit breaker keeps its state in this process meanwhile",
                ("error", _log.Redactor.Redact(e.Message)),
                ("retry_in", CoolDown));
            return default;
        }
    }

    /// <summary>
    /// Tells whether the store may be used. When <see cref="MaxAbandonedStoreOps"/> abandoned
    /// operations are already in flight, calls short-circuit to process memory immediately. When a
    /// cool-down has passed, one caller gets to try the store and starts the next cool-down at once, so
    /// that a store that is still down costs one deadline per cool-down and not one per call.
    /// </summary>
    private bool MayTry()
    {
        if (Volatile.Read(ref _abandoned) >= MaxAbandonedStoreOps)
        {
            return false;
        }
        var retryAt = Interlocked.Read(ref _retryAt);
        if (retryAt == 0)
        {
            return true;
        }
        var now = _clock().UtcTicks;
        // A longer wait than the cool-down means that the clock was set back.
        if (now < retryAt && retryAt - now <= CoolDown.Ticks)
        {
            return false;
        }
        return Interlocked.CompareExchange(ref _retryAt, now + CoolDown.Ticks, retryAt) == retryAt;
    }
}
