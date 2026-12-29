using System;
using System.Threading;
using System.Threading.Tasks;

namespace Panoptid.Argus;

/// <summary>
/// The built-in circuit breaker for one Argus route, on top of an <see cref="ICircuitBreakerStore"/>.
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
    /// <summary>
    /// The longest remote open period accepted without clamping, matching the upper bound of
    /// <see cref="ArgusClientOptions.BreakerOpenDuration"/>.
    /// </summary>
    internal static readonly TimeSpan MaxRemoteOpenDuration = ArgusClientOptions.MaxBreakerOpenDuration;

    /// <summary>How long after the last failure the count is remembered.</summary>
    internal static readonly TimeSpan FailureWindow = TimeSpan.FromMinutes(1);

    /// <summary>
    /// The longest limit for each operation of a shared store, so that a slow cache cannot use up the time
    /// budget of an evaluation. It is shorter when a quarter of the shortest call timeout is shorter.
    /// </summary>
    internal static readonly TimeSpan StoreTimeout = TimeSpan.FromMilliseconds(50);

    private readonly ICircuitBreakerStore _store;
    private readonly string _route;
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

    /// <summary>
    /// The end of the last open period reported as a warning, so that skipped calls do not flood the
    /// log.
    /// </summary>
    private long _announced;

    /// <summary>
    /// Monotonically incremented whenever this process begins opening the breaker, guarding
    /// <see cref="SucceededAsync"/> against clearing failures across a concurrent local trip.
    /// </summary>
    private long _openGeneration;

    /// <summary>Creates a breaker for one route.</summary>
    /// <param name="store">
    /// Process memory, or a shared store wrapped in a <see cref="ResilientCircuitBreakerStore"/>: the
    /// breaker relies on it to be fast and to never throw.
    /// </param>
    /// <param name="route">The operation name (<c>evaluate</c>, <c>events</c> or <c>netintel</c>).</param>
    /// <param name="key">Identifies the endpoint, the API key and the route.</param>
    /// <param name="threshold">The consecutive failures that open the breaker.</param>
    /// <param name="openFor">How long it stays open.</param>
    /// <param name="clock">Supplies the current time.</param>
    /// <param name="log">Receives the state changes.</param>
    public StoreCircuitBreaker(
        ICircuitBreakerStore store,
        string route,
        string key,
        int threshold,
        TimeSpan openFor,
        Func<DateTimeOffset> clock,
        SafeLogger log)
    {
        _store = store;
        _route = route;
        _key = key;
        _threshold = threshold;
        _openFor = openFor;
        _longestOpenPeriod = openFor > MaxRemoteOpenDuration ? openFor : MaxRemoteOpenDuration;
        _clock = clock;
        _log = log;
    }

    /// <summary>
    /// Namespaces the state by endpoint, credential and route: staging and production, two API keys or
    /// two routes must not trip each other in a shared store.
    /// </summary>
    public static string KeyFor(string baseUrl, string apiKey, string route) =>
        "argus:breaker:" + Hex.Sha256(baseUrl + "\n" + apiKey, 12) + ":" + route;

    public async ValueTask<CircuitBreakerPermit> AcquireAsync(CancellationToken cancellationToken)
    {
        var state = await _store.LoadAsync(_key, cancellationToken).ConfigureAwait(false);
        if (IsOpen(state))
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

    /// <summary>
    /// Tells whether this process sees the breaker as closed without querying a shared store or taking
    /// a probe slot.
    /// </summary>
    internal bool IsClosed()
    {
        var state = PeekLocal();
        return state.Failures < _threshold && !IsOpen(state);
    }

    private CircuitBreakerState PeekLocal() => _store switch
    {
        InMemoryCircuitBreakerStore memory => memory.Peek(_key),
        ResilientCircuitBreakerStore resilient => resilient.PeekLocal(_key),
        _ => default,
    };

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
        if (Volatile.Read(ref _dirty) == 0 && !isProbe)
        {
            return;
        }
        var generation = Interlocked.Read(ref _openGeneration);
        if (IsOpen(PeekLocal()))
        {
            Volatile.Write(ref _dirty, 1);
            return;
        }
        if (IsOpen(await _store.LoadAsync(_key, CancellationToken.None).ConfigureAwait(false)))
        {
            Volatile.Write(ref _dirty, 1);
            return;
        }
        var wasDirty = Interlocked.Exchange(ref _dirty, 0) == 1;
        if (!wasDirty && !isProbe)
        {
            return;
        }
        if (Interlocked.Read(ref _openGeneration) != generation)
        {
            Volatile.Write(ref _dirty, 1);
            return;
        }
        var cleared = await TryClearFailuresIfClosedAsync().ConfigureAwait(false);
        if (!cleared || Interlocked.Read(ref _openGeneration) != generation)
        {
            Volatile.Write(ref _dirty, 1);
            return;
        }
        if (isProbe)
        {
            _log.Log(ArgusLogLevel.Information, "argus: circuit breaker closed, the endpoint has recovered", ("op", _route));
        }
    }

    private ValueTask<bool> TryClearFailuresIfClosedAsync() => _store switch
    {
        InMemoryCircuitBreakerStore memory => new ValueTask<bool>(memory.TryClearFailuresIfClosed(_key, _longestOpenPeriod)),
        ResilientCircuitBreakerStore resilient => resilient.TryClearFailuresIfClosedAsync(_key, CancellationToken.None),
        _ => ClearCustomStoreAsync(),
    };

    private async ValueTask<bool> ClearCustomStoreAsync()
    {
        await _store.ClearFailuresAsync(_key, CancellationToken.None).ConfigureAwait(false);
        return true;
    }

    private async ValueTask FailedAsync(bool isProbe)
    {
        Volatile.Write(ref _dirty, 1);
        var failures = _threshold; // a failed probe opens the breaker again at once
        if (!isProbe)
        {
            failures = await _store.AddFailureAsync(_key, FailureWindow, CancellationToken.None).ConfigureAwait(false);
            if (failures < _threshold)
            {
                return;
            }
            // Above the threshold the breaker is normally open already, and this call was in flight. It
            // is not when opening it failed or its open period ended meanwhile.
            if (failures > _threshold && IsOpen(await _store.LoadAsync(_key, CancellationToken.None).ConfigureAwait(false)))
            {
                return;
            }
        }
        await OpenAsync(_openFor).ConfigureAwait(false);
        _log.Log(
            ArgusLogLevel.Warning,
            "argus: circuit breaker opened, calls fail open without reaching Argus",
            ("op", _route),
            ("consecutive_failures", failures),
            ("open_for", _openFor));
    }

    /// <summary>Opens the breaker, whatever the number of failures.</summary>
    private async ValueTask OpenAsync(TimeSpan openFor)
    {
        Interlocked.Increment(ref _openGeneration);
        var state = new CircuitBreakerState(_threshold, _clock() + openFor);
        await _store.OpenAsync(_key, state, openFor + FailureWindow, CancellationToken.None).ConfigureAwait(false);
        Volatile.Write(ref _dirty, 1);
    }

    /// <summary>
    /// Tells whether the breaker is open. An open period longer than any the SDK sets means that the
    /// clock was set back meanwhile, and does not count.
    /// </summary>
    private bool IsOpen(CircuitBreakerState state)
    {
        var remaining = state.OpenUntil - _clock();
        return remaining > TimeSpan.Zero && remaining <= _longestOpenPeriod;
    }

    private void AnnounceSkip(DateTimeOffset until)
    {
        var first = Interlocked.Exchange(ref _announced, until.UtcTicks) != until.UtcTicks;
        _log.Log(
            first ? ArgusLogLevel.Warning : ArgusLogLevel.Debug,
            "argus: circuit breaker is open, failing open",
            ("op", _route),
            ("open_until", until));
    }
}
