using System;
using System.Threading;

namespace Panoptid.Argus;

/// <summary>
/// Lets one record through per interval, so that a flood of the same problem writes a line now and
/// then instead of one per occurrence.
/// </summary>
internal sealed class LogThrottle
{
    private readonly long _interval;

    /// <summary>The time, in UTC ticks, from which the next record may go through.</summary>
    private long _next = long.MinValue;

    public LogThrottle(TimeSpan interval) => _interval = interval.Ticks;

    /// <summary>Tells whether a record may go through now, and if so starts the next interval.</summary>
    public bool TryEnter(DateTimeOffset now)
    {
        var next = Interlocked.Read(ref _next);
        var ticks = now.UtcTicks;
        // A longer wait than the interval means that the clock was set back.
        if (ticks < next && next - ticks <= _interval)
        {
            return false;
        }
        return Interlocked.CompareExchange(ref _next, ticks + _interval, next) == next;
    }
}
