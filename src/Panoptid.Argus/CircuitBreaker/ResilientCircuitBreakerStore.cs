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
/// Every operation ends within its deadline, even when the store blocks or ignores its token.
/// </description></item>
/// <item><description>
/// After a failure the store is left alone for <see cref="CoolDown"/>. Meanwhile, and whenever an
/// operation fails, the state is kept in process memory instead, so that the store and Argus failing
/// together still open the breaker. Then a single operation tries the store again.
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

    private readonly ICircuitBreakerStore _shared;
    private readonly InMemoryCircuitBreakerStore _local;
    private readonly TimeSpan _timeout;
    private readonly Func<DateTimeOffset> _clock;
    private readonly SafeLogger _log;

    /// <summary>
    /// The time, in UTC ticks, from which the store may be tried again; 0 while it works.
    /// </summary>
    private long _retryAt;

    /// <summary>Keys for which process memory knows of failures that the shared store may lack.</summary>
    private readonly ConcurrentDictionary<string, byte> _diverged = new(StringComparer.Ordinal);

    /// <summary>Creates a wrapper.</summary>
    /// <param name="shared">The store to protect.</param>
    /// <param name="timeout">The limit for each operation.</param>
    /// <param name="clock">Supplies the current time.</param>
    /// <param name="log">Receives the state of the store.</param>
    public ResilientCircuitBreakerStore(ICircuitBreakerStore shared, TimeSpan timeout, Func<DateTimeOffset> clock, SafeLogger log)
    {
        _shared = shared;
        _local = new InMemoryCircuitBreakerStore(clock);
        _timeout = timeout;
        _clock = clock;
        _log = log;
    }

    /// <summary>Whether the store is being left alone after a failure.</summary>
    internal bool IsCoolingDown => Interlocked.Read(ref _retryAt) != 0;

    public async ValueTask<CircuitBreakerState> LoadAsync(string key, CancellationToken cancellationToken)
    {
        var (answered, shared) = await TryAsync(token => _shared.LoadAsync(key, token)).ConfigureAwait(false);
        var local = await _local.LoadAsync(key, CancellationToken.None).ConfigureAwait(false);
        if (!answered)
        {
            return local;
        }
        // Open periods are mirrored in process memory, failures only while the store is down.
        var failures = _diverged.ContainsKey(key) ? Math.Max(shared.Failures, local.Failures) : shared.Failures;
        return new CircuitBreakerState(failures, Later(shared.OpenUntil, local.OpenUntil));
    }

    public async ValueTask<int> AddFailureAsync(string key, TimeSpan timeToLive, CancellationToken cancellationToken)
    {
        var (answered, shared) = await TryAsync(token => _shared.AddFailureAsync(key, timeToLive, token)).ConfigureAwait(false);
        if (answered && !_diverged.ContainsKey(key))
        {
            return shared;
        }
        _diverged[key] = 1;
        var local = await _local.AddFailureAsync(key, timeToLive, CancellationToken.None).ConfigureAwait(false);
        return Math.Max(shared, local);
    }

    public async ValueTask ClearFailuresAsync(string key, CancellationToken cancellationToken)
    {
        var (answered, _) = await TryAsync(async token =>
        {
            await _shared.ClearFailuresAsync(key, token).ConfigureAwait(false);
            return true;
        }).ConfigureAwait(false);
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
        var (answered, _) = await TryAsync(async token =>
        {
            await _shared.OpenAsync(key, state, timeToLive, token).ConfigureAwait(false);
            return true;
        }).ConfigureAwait(false);
        if (!answered)
        {
            _diverged[key] = 1;
        }
    }

    private static DateTimeOffset Later(DateTimeOffset a, DateTimeOffset b) => a > b ? a : b;

    /// <summary>
    /// Runs one operation on the shared store, unless the store is cooling down, and tells whether it
    /// succeeded in time.
    /// </summary>
    /// <remarks>
    /// The operation runs on a thread of its own, because a cache client may block before it returns a
    /// task, and the wait ends at the deadline even when the operation ignores its token. The deadline
    /// starts when the operation does: a thread pool too busy to start it within a deadline is not the
    /// store's fault, so the caller then gives up after two deadlines without a cool-down.
    /// </remarks>
    private async ValueTask<(bool Answered, T Value)> TryAsync<T>(Func<CancellationToken, ValueTask<T>> operation)
    {
        if (!MayTry())
        {
            return default;
        }
        var deadline = new CancellationTokenSource();
        var patience = new CancellationTokenSource(_timeout + _timeout);
        var either = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token, patience.Token);
        var pending = Task.Run(
            () =>
            {
                deadline.CancelAfter(_timeout);
                return operation(deadline.Token).AsTask();
            },
            patience.Token);
        var ended = await Deadline.WaitAsync(pending, either.Token).ConfigureAwait(false);
        var late = deadline.IsCancellationRequested;
        if (ended)
        {
            either.Dispose();
            patience.Dispose();
            deadline.Dispose();
        }
        else
        {
            // The operation may still look at its token.
            Deadline.Abandon(pending, either);
            Deadline.Abandon(pending, patience);
            Deadline.Abandon(pending, deadline);
        }
        try
        {
            if (!ended || pending.IsCanceled)
            {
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
    /// Tells whether the store may be used. When a cool-down has passed, one caller gets to try it and
    /// starts the next cool-down at once, so that a store that is still down costs one deadline per
    /// cool-down and not one per call.
    /// </summary>
    private bool MayTry()
    {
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
