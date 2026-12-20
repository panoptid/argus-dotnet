using System;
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
    private readonly IDistributedCache _cache;
    private readonly Func<DateTimeOffset> _clock;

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
        var failures = entry.Failures + 1;
        await WriteAsync(key, new Entry(failures, entry.OpenUntil, Later(entry.Expires, _clock() + timeToLive)), cancellationToken)
            .ConfigureAwait(false);
        return failures;
    }

    public async ValueTask ClearFailuresAsync(string key, CancellationToken cancellationToken)
    {
        var entry = await ReadAsync(key, cancellationToken).ConfigureAwait(false);
        if (entry.OpenUntil > _clock())
        {
            await WriteAsync(key, new Entry(0, entry.OpenUntil, entry.Expires), cancellationToken).ConfigureAwait(false);
        }
        else
        {
            await _cache.RemoveAsync(key, cancellationToken).ConfigureAwait(false);
        }
    }

    public async ValueTask OpenAsync(string key, CircuitBreakerState state, TimeSpan timeToLive, CancellationToken cancellationToken)
    {
        var entry = await ReadAsync(key, cancellationToken).ConfigureAwait(false);
        var next = new Entry(state.Failures, Later(entry.OpenUntil, state.OpenUntil), Later(entry.Expires, _clock() + timeToLive));
        await WriteAsync(key, next, cancellationToken).ConfigureAwait(false);
    }

    private static DateTimeOffset Later(DateTimeOffset a, DateTimeOffset b) => a > b ? a : b;

    private async Task<Entry> ReadAsync(string key, CancellationToken cancellationToken)
    {
        var stored = await _cache.GetAsync(key, cancellationToken).ConfigureAwait(false);
        var fields = stored is null ? Array.Empty<string>() : Encoding.ASCII.GetString(stored).Split('|');
        // An entry that cannot be read counts as none: the breaker is closed.
        return fields.Length == 3
            && int.TryParse(fields[0], NumberStyles.None, CultureInfo.InvariantCulture, out var failures)
            && TryParseTime(fields[1], out var openUntil)
            && TryParseTime(fields[2], out var expires)
            && expires > _clock()
            ? new Entry(failures, openUntil, expires)
            : default;
    }

    private Task WriteAsync(string key, Entry entry, CancellationToken cancellationToken)
    {
        var text = string.Join(
            "|",
            entry.Failures.ToString(CultureInfo.InvariantCulture),
            Format(entry.OpenUntil),
            Format(entry.Expires));
        var lifetime = entry.Expires - _clock();
        return _cache.SetAsync(
            key,
            Encoding.ASCII.GetBytes(text),
            new DistributedCacheEntryOptions
            {
                AbsoluteExpirationRelativeToNow = lifetime > TimeSpan.Zero ? lifetime : TimeSpan.FromSeconds(1),
            },
            cancellationToken);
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
