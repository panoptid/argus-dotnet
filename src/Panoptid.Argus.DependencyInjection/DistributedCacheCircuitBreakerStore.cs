using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Caching.Distributed;

namespace Panoptid.Argus.DependencyInjection;

/// <summary>
/// Keeps the state of the circuit breaker in an <see cref="IDistributedCache"/>, as
/// <c>failures|open until|expires</c> with times in Unix milliseconds.
/// </summary>
internal sealed class DistributedCacheCircuitBreakerStore : ICircuitBreakerStore
{
    /// <summary>
    /// Longest <see cref="CircuitBreakerState.OpenUntil"/> accepted or persisted: the maximum valid
    /// <see cref="ArgusClientOptions.BreakerOpenDuration"/> plus one minute of clock-skew slack.
    /// </summary>
    internal static readonly TimeSpan MaxOpenDuration =
        ArgusClientOptionsValidator.MaxBreakerOpenDuration + TimeSpan.FromMinutes(1);

    /// <summary>
    /// Longest cache entry lifetime accepted or persisted: <see cref="MaxOpenDuration"/> plus one
    /// minute for the failure window.
    /// </summary>
    internal static readonly TimeSpan MaxEntryLifetime =
        ArgusClientOptionsValidator.MaxBreakerOpenDuration + TimeSpan.FromMinutes(2);

    private readonly IDistributedCache _cache;
    private readonly Func<DateTimeOffset> _clock;
    private readonly object _clampGate = new();
    private readonly Dictionary<string, ClampedTime> _clampedOpenUntil = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ClampedTime> _clampedExpires = new(StringComparer.Ordinal);

    public DistributedCacheCircuitBreakerStore(IDistributedCache cache, Func<DateTimeOffset>? clock = null)
    {
        _cache = cache;
        _clock = clock ?? (static () => DateTimeOffset.UtcNow);
    }

    public async ValueTask<CircuitBreakerState> LoadAsync(string key, CancellationToken cancellationToken)
    {
        var entry = await ReadAsync(key, cancellationToken).ConfigureAwait(false);
        return new CircuitBreakerState(entry.Failures, entry.OpenUntil);
    }

    public async ValueTask<int> AddFailureAsync(string key, TimeSpan timeToLive, CancellationToken cancellationToken)
    {
        var entry = await ReadAsync(key, cancellationToken).ConfigureAwait(false);
        var now = _clock();
        var failures = entry.Failures == int.MaxValue ? int.MaxValue : entry.Failures + 1;
        var openUntil = ClampTime(entry.OpenUntil, AddBounded(now, MaxOpenDuration));
        var expires = ClampTime(Later(entry.Expires, AddBounded(now, timeToLive, MaxEntryLifetime)), AddBounded(now, MaxEntryLifetime));
        await WriteAsync(key, new Entry(failures, openUntil, expires), now, cancellationToken)
            .ConfigureAwait(false);
        return failures;
    }

    public async ValueTask ClearFailuresAsync(string key, CancellationToken cancellationToken)
    {
        var entry = await ReadAsync(key, cancellationToken).ConfigureAwait(false);
        var now = _clock();
        if (entry.OpenUntil > now)
        {
            var openUntil = ClampTime(entry.OpenUntil, AddBounded(now, MaxOpenDuration));
            var expires = ClampTime(Later(entry.Expires, openUntil), AddBounded(now, MaxEntryLifetime));
            await WriteAsync(key, new Entry(0, openUntil, expires), now, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            ClearClamped(key);
            await _cache.RemoveAsync(key, cancellationToken).ConfigureAwait(false);
        }
    }

    public async ValueTask OpenAsync(string key, CircuitBreakerState state, TimeSpan timeToLive, CancellationToken cancellationToken)
    {
        var entry = await ReadAsync(key, cancellationToken).ConfigureAwait(false);
        var now = _clock();
        var failures = state.Failures < 0 ? 0 : state.Failures;
        var openUntil = ClampTime(Later(entry.OpenUntil, state.OpenUntil), AddBounded(now, MaxOpenDuration));
        var expires = ClampTime(
            Later(Later(entry.Expires, openUntil), AddBounded(now, timeToLive, MaxEntryLifetime)),
            AddBounded(now, MaxEntryLifetime));
        await WriteAsync(key, new Entry(failures, openUntil, expires), now, cancellationToken).ConfigureAwait(false);
    }

    private static DateTimeOffset Later(DateTimeOffset a, DateTimeOffset b) => a > b ? a : b;

    private static DateTimeOffset ClampTime(DateTimeOffset value, DateTimeOffset max) => value > max ? max : value;

    private static DateTimeOffset AddBounded(DateTimeOffset now, TimeSpan duration) =>
        DateTimeOffset.MaxValue - now <= duration ? DateTimeOffset.MaxValue : now + duration;

    private static DateTimeOffset AddBounded(DateTimeOffset now, TimeSpan duration, TimeSpan maxDuration)
    {
        if (duration <= TimeSpan.Zero)
        {
            return now;
        }
        var clamped = duration > maxDuration ? maxDuration : duration;
        return AddBounded(now, clamped);
    }

    private async Task<Entry> ReadAsync(string key, CancellationToken cancellationToken)
    {
        var stored = await _cache.GetAsync(key, cancellationToken).ConfigureAwait(false);
        var fields = stored is null ? Array.Empty<string>() : Encoding.ASCII.GetString(stored).Split('|');
        var now = _clock();
        // An entry that cannot be read counts as none: the breaker is closed.
        if (fields.Length != 3
            || !int.TryParse(fields[0], NumberStyles.None, CultureInfo.InvariantCulture, out var failures)
            || !TryParseTime(fields[1], out var rawOpenUntil)
            || !TryParseTime(fields[2], out var rawExpires)
            || rawExpires <= now)
        {
            ClearClamped(key);
            return default;
        }
        var expires = ClampReadTime(_clampedExpires, key, now, rawExpires, MaxEntryLifetime);
        if (expires <= now)
        {
            return default;
        }
        var openUntil = ClampReadTime(_clampedOpenUntil, key, now, rawOpenUntil, MaxOpenDuration);
        return new Entry(failures, openUntil, expires);
    }

    private Task WriteAsync(string key, Entry entry, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var openUntil = ClampTime(entry.OpenUntil, AddBounded(now, MaxOpenDuration));
        var expires = ClampTime(entry.Expires, AddBounded(now, MaxEntryLifetime));
        ClearClamped(key);
        var text = string.Join(
            "|",
            entry.Failures.ToString(CultureInfo.InvariantCulture),
            Format(openUntil),
            Format(expires));
        var lifetime = expires - now;
        if (lifetime > MaxEntryLifetime)
        {
            lifetime = MaxEntryLifetime;
        }
        return _cache.SetAsync(
            key,
            Encoding.ASCII.GetBytes(text),
            new DistributedCacheEntryOptions
            {
                AbsoluteExpirationRelativeToNow = lifetime > TimeSpan.Zero ? lifetime : TimeSpan.FromSeconds(1),
            },
            cancellationToken);
    }

    private DateTimeOffset ClampReadTime(
        Dictionary<string, ClampedTime> cache,
        string key,
        DateTimeOffset now,
        DateTimeOffset raw,
        TimeSpan maxDuration)
    {
        if (raw == default)
        {
            lock (_clampGate)
            {
                cache.Remove(key);
            }
            return default;
        }
        var maxTime = AddBounded(now, maxDuration);
        lock (_clampGate)
        {
            if (cache.TryGetValue(key, out var cached))
            {
                if (raw == cached.Raw)
                {
                    return cached.Clamped;
                }
                if (raw <= maxTime)
                {
                    cache.Remove(key);
                    return raw;
                }
                if (raw <= cached.Raw)
                {
                    return cached.Clamped;
                }
            }
            else if (raw <= maxTime)
            {
                return raw;
            }

            if (cache.Count >= 1024 && !cache.ContainsKey(key))
            {
                cache.Clear();
            }
            cache[key] = new ClampedTime(raw, maxTime);
            return maxTime;
        }
    }

    private void ClearClamped(string key)
    {
        lock (_clampGate)
        {
            _clampedOpenUntil.Remove(key);
            _clampedExpires.Remove(key);
        }
    }

    private static string Format(DateTimeOffset time) =>
        (time == default ? 0 : time.ToUnixTimeMilliseconds()).ToString(CultureInfo.InvariantCulture);

    private static bool TryParseTime(string text, out DateTimeOffset time)
    {
        time = default;
        if (!long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var milliseconds)
            || milliseconds > DateTimeOffset.MaxValue.ToUnixTimeMilliseconds())
        {
            return false;
        }
        if (milliseconds > 0)
        {
            time = DateTimeOffset.FromUnixTimeMilliseconds(milliseconds);
        }
        return true;
    }

    private readonly struct ClampedTime
    {
        public ClampedTime(DateTimeOffset raw, DateTimeOffset clamped)
        {
            Raw = raw;
            Clamped = clamped;
        }

        public DateTimeOffset Raw { get; }

        public DateTimeOffset Clamped { get; }
    }

    private readonly struct Entry
    {
        public Entry(int failures, DateTimeOffset openUntil, DateTimeOffset expires)
        {
            Failures = failures;
            OpenUntil = openUntil;
            Expires = expires;
        }

        public int Failures { get; }

        public DateTimeOffset OpenUntil { get; }

        public DateTimeOffset Expires { get; }
    }
}
