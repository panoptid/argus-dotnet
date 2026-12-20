using System;

namespace Panoptid.Argus.Tests.Support;

/// <summary>A clock that moves only when told to.</summary>
internal sealed class TestClock
{
    private readonly object _gate = new();
    private DateTimeOffset _now = new(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);

    public DateTimeOffset Now
    {
        get
        {
            lock (_gate)
            {
                return _now;
            }
        }
    }

    public void Advance(TimeSpan by)
    {
        lock (_gate)
        {
            _now += by;
        }
    }

    public void Advance(double seconds) => Advance(TimeSpan.FromSeconds(seconds));
}
