using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Panoptid.Argus;

/// <summary>The default store. The state lives as long as the process.</summary>
internal sealed class InMemoryCircuitBreakerStore : ICircuitBreakerStore
{
    private readonly Func<DateTimeOffset> _clock;
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);

    public InMemoryCircuitBreakerStore(Func<DateTimeOffset> clock) => _clock = clock;

    public ValueTask<CircuitBreakerState> LoadAsync(string key, CancellationToken cancellationToken) =>
        new(Peek(key));

    internal CircuitBreakerState Peek(string key)
    {
        lock (_entries)
        {
            return Current(key, _clock()).State;
        }
    }

    internal void RaiseFailures(string key, int minimumFailures, TimeSpan timeToLive) =>
        Update(key, timeToLive, state => new CircuitBreakerState(
            Math.Max(state.Failures, minimumFailures),
            state.OpenUntil));

    public ValueTask<int> AddFailureAsync(string key, TimeSpan timeToLive, CancellationToken cancellationToken) =>
        new(Update(key, timeToLive, state => new CircuitBreakerState(
            state.Failures == int.MaxValue ? int.MaxValue : state.Failures + 1,
            state.OpenUntil)).Failures);

    public ValueTask ClearFailuresAsync(string key, CancellationToken cancellationToken)
    {
        Update(key, TimeSpan.Zero, state => new CircuitBreakerState(0, state.OpenUntil));
        return default;
    }

    /// <summary>
    /// Sets <see cref="CircuitBreakerState.Failures"/> to zero unless the breaker is currently open
    /// (within <paramref name="longestOpenPeriod"/>), reporting whether failures were cleared.
    /// </summary>
    internal bool TryClearFailuresIfClosed(string key, TimeSpan longestOpenPeriod)
    {
        lock (_entries)
        {
            var now = _clock();
            var entry = Current(key, now);
            var remaining = entry.State.OpenUntil - now;
            if (remaining > TimeSpan.Zero && remaining <= longestOpenPeriod)
            {
                return false;
            }
            if (entry.Expires > now)
            {
                _entries[key] = new Entry(new CircuitBreakerState(0, entry.State.OpenUntil), entry.Expires);
            }
            return true;
        }
    }

    public ValueTask OpenAsync(string key, CircuitBreakerState state, TimeSpan timeToLive, CancellationToken cancellationToken)
    {
        Update(key, timeToLive, stored => new CircuitBreakerState(
            state.Failures,
            stored.OpenUntil > state.OpenUntil ? stored.OpenUntil : state.OpenUntil));
        return default;
    }

    private CircuitBreakerState Update(string key, TimeSpan timeToLive, Func<CircuitBreakerState, CircuitBreakerState> change)
    {
        lock (_entries)
        {
            var now = _clock();
            var entry = Current(key, now);
            var expires = now + timeToLive;
            var state = change(entry.State);
            _entries[key] = new Entry(state, expires > entry.Expires ? expires : entry.Expires);
            return state;
        }
    }

    private Entry Current(string key, DateTimeOffset now) =>
        _entries.TryGetValue(key, out var entry) && now < entry.Expires ? entry : default;

    private readonly struct Entry
    {
        public Entry(CircuitBreakerState state, DateTimeOffset expires)
        {
            State = state;
            Expires = expires;
        }

        public CircuitBreakerState State { get; }

        public DateTimeOffset Expires { get; }
    }
}
