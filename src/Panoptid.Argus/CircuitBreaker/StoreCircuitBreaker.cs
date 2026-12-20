using System;
using System.Threading;
using System.Threading.Tasks;

namespace Panoptid.Argus;

/// <summary>
/// The built-in circuit breaker, on top of an <see cref="ICircuitBreakerStore"/>.
/// <list type="bullet">
/// <item><description>
/// Closed: every call goes through, and consecutive failures are counted.
/// </description></item>
/// <item><description>
/// Open: <see cref="CircuitBreakerState.OpenUntil"/> is in the future, and no call goes through.
/// </description></item>
/// <item><description>
/// Half-open: that time has passed, but the failures are still at the threshold. One call per process
/// probes the endpoint while the others keep failing open. Its success closes the breaker, its failure
/// opens it again.
/// </description></item>
/// </list>
/// </summary>
internal sealed class StoreCircuitBreaker : ICircuitBreaker
{
    /// <summary>The longest time a 429 response may switch the protection off.</summary>
    internal static readonly TimeSpan MaxRetryAfter = TimeSpan.FromMinutes(5);

    /// <summary>How long after the last failure the count is remembered.</summary>
    internal static readonly TimeSpan FailureWindow = TimeSpan.FromMinutes(1);

    /// <summary>
    /// Limit for each store operation, so that a slow shared cache cannot use up the time budget of an
    /// evaluation.
    /// </summary>
    internal static readonly TimeSpan StoreTimeout = TimeSpan.FromMilliseconds(50);

    private readonly ICircuitBreakerStore _store;
    private readonly string _key;
    private readonly int _threshold;
    private readonly TimeSpan _openFor;
    private readonly TimeSpan _longestOpenPeriod;
    private readonly Func<DateTimeOffset> _clock;
    private readonly SafeLogger _log;

    /// <summary>1 while this process has a half-open probe in flight.</summary>
    private int _probing;

    /// <summary>
    /// 1 when this process knows of failures that are not yet cleared. It saves a store round trip on
    /// every success.
    /// </summary>
    private int _dirty;

    /// <summary>1 while the store keeps failing. Only the first failure is a warning.</summary>
    private int _storeDown;

    /// <summary>
    /// The end of the last open period reported as a warning, so that skipped calls do not flood the
    /// log.
    /// </summary>
    private long _announced;

    public StoreCircuitBreaker(
        ICircuitBreakerStore store,
        string key,
        int threshold,
        TimeSpan openFor,
        Func<DateTimeOffset> clock,
        SafeLogger log)
    {
        _store = store;
        _key = key;
        _threshold = threshold;
        _openFor = openFor;
        _longestOpenPeriod = openFor > MaxRetryAfter ? openFor : MaxRetryAfter;
        _clock = clock;
        _log = log;
    }

    /// <summary>
    /// Namespaces the state by endpoint and credential: staging and production, or two API keys, must
    /// not trip each other in a shared store.
    /// </summary>
    public static string KeyFor(string baseUrl, string apiKey) => "argus:breaker:" + Hex.Sha256(baseUrl + "\n" + apiKey, 12);

    public async ValueTask<CircuitBreakerPermit> AcquireAsync(CancellationToken cancellationToken)
    {
        var (loaded, state) = await RunAsync(token => _store.LoadAsync(_key, token)).ConfigureAwait(false);
        if (!loaded)
        {
            return CircuitBreakerPermit.Allowed;
        }

        var remaining = state.OpenUntil - _clock();
        // An open period longer than any the SDK sets means that the clock was set back meanwhile.
        if (remaining > TimeSpan.Zero && remaining <= _longestOpenPeriod)
        {
            AnnounceSkip(state.OpenUntil);
            return CircuitBreakerPermit.Denied;
        }
        if (state.Failures < _threshold)
        {
            if (state.Failures > 0)
            {
                Volatile.Write(ref _dirty, 1);
            }
            return CircuitBreakerPermit.Allowed;
        }
        return Interlocked.CompareExchange(ref _probing, 1, 0) == 0 ? CircuitBreakerPermit.Probe : CircuitBreakerPermit.Denied;
    }

    public async ValueTask ReportAsync(CircuitBreakerPermit permit, CircuitBreakerOutcome outcome)
    {
        try
        {
            switch (outcome.Kind)
            {
                case CircuitBreakerOutcomeKind.Success:
                    await SucceededAsync(permit.IsProbe).ConfigureAwait(false);
                    break;
                case CircuitBreakerOutcomeKind.Failure:
                    await FailedAsync(permit.IsProbe).ConfigureAwait(false);
                    break;
                case CircuitBreakerOutcomeKind.Trip:
                    await OpenAsync(outcome.OpenFor).ConfigureAwait(false);
                    break;
                default:
                    break;
            }
        }
        finally
        {
            if (permit.IsProbe)
            {
                Volatile.Write(ref _probing, 0);
            }
        }
    }

    private async ValueTask SucceededAsync(bool isProbe)
    {
        if (Interlocked.Exchange(ref _dirty, 0) == 1 || isProbe)
        {
            await RunAsync(token => _store.ClearFailuresAsync(_key, token)).ConfigureAwait(false);
        }
        if (isProbe)
        {
            _log.Log(ArgusLogLevel.Information, "argus: circuit breaker closed, the endpoint has recovered");
        }
    }

    private async ValueTask FailedAsync(bool isProbe)
    {
        Volatile.Write(ref _dirty, 1);
        var failures = _threshold; // a failed probe opens the breaker again at once
        if (!isProbe)
        {
            var (counted, count) = await RunAsync(token => _store.AddFailureAsync(_key, FailureWindow, token)).ConfigureAwait(false);
            if (!counted)
            {
                return;
            }
            failures = count;
        }
        // Above the threshold the breaker is open already: this call was in flight.
        if (failures == _threshold)
        {
            await OpenAsync(_openFor).ConfigureAwait(false);
            _log.Log(
                ArgusLogLevel.Warning,
                "argus: circuit breaker opened, calls fail open without reaching Argus",
                ("consecutive_failures", failures),
                ("open_for", _openFor));
        }
    }

    /// <summary>Opens the breaker, whatever the number of failures.</summary>
    private async ValueTask OpenAsync(TimeSpan openFor)
    {
        var state = new CircuitBreakerState(_threshold, _clock() + openFor);
        await RunAsync(token => _store.OpenAsync(_key, state, openFor + FailureWindow, token)).ConfigureAwait(false);
        Volatile.Write(ref _dirty, 1);
    }

    private void AnnounceSkip(DateTimeOffset until)
    {
        var first = Interlocked.Exchange(ref _announced, until.UtcTicks) != until.UtcTicks;
        _log.Log(
            first ? ArgusLogLevel.Warning : ArgusLogLevel.Debug,
            "argus: circuit breaker is open, failing open",
            ("open_until", until));
    }

    private async ValueTask RunAsync(Func<CancellationToken, ValueTask> operation) =>
        await RunAsync(async token =>
        {
            await operation(token).ConfigureAwait(false);
            return true;
        }).ConfigureAwait(false);

    /// <summary>
    /// Runs one store operation with a short deadline of its own and tells whether it succeeded. The
    /// deadline does not depend on the call's token: recording a timeout must work after that token was
    /// canceled.
    /// </summary>
    private async ValueTask<(bool Succeeded, T Value)> RunAsync<T>(Func<CancellationToken, ValueTask<T>> operation)
    {
        try
        {
            T value;
            if (_store is InMemoryCircuitBreakerStore)
            {
                value = await operation(CancellationToken.None).ConfigureAwait(false);
            }
            else
            {
                using var deadline = new CancellationTokenSource(StoreTimeout);
                value = await WithDeadlineAsync(operation(deadline.Token), deadline.Token).ConfigureAwait(false);
            }
            Volatile.Write(ref _storeDown, 0);
            return (true, value);
        }
        catch (Exception e)
        {
            _log.Log(
                Interlocked.Exchange(ref _storeDown, 1) == 0 ? ArgusLogLevel.Warning : ArgusLogLevel.Debug,
                "argus: breaker store failed, circuit breaker state may be lost",
                ("error", _log.Redactor.Redact(e.Message)));
            return (false, default!);
        }
    }

    /// <summary>
    /// Stops waiting at the deadline even when the operation ignores its token, as most cache clients do
    /// once a command is on the wire.
    /// </summary>
    private static async ValueTask<T> WithDeadlineAsync<T>(ValueTask<T> operation, CancellationToken deadline)
    {
        if (operation.IsCompleted)
        {
            return await operation.ConfigureAwait(false);
        }
        var pending = operation.AsTask();
        var expired = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using (deadline.Register(() => expired.TrySetResult(true)))
        {
            if (await Task.WhenAny(pending, expired.Task).ConfigureAwait(false) != pending)
            {
                // Nobody will look at the result any more; an exception must not go unobserved.
                _ = pending.ContinueWith(
                    static t => _ = t.Exception,
                    CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
                throw new TimeoutException($"no answer within {StoreTimeout.TotalMilliseconds} ms");
            }
        }
        return await pending.ConfigureAwait(false);
    }
}
