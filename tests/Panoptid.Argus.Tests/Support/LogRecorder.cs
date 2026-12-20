using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace Panoptid.Argus.Tests.Support;

/// <summary>Keeps the log records.</summary>
internal sealed class LogRecorder : IArgusLogger
{
    private readonly List<(ArgusLogLevel Level, string Text)> _records = new();

    public void Log(ArgusLogLevel level, string message, IReadOnlyList<KeyValuePair<string, object?>> properties)
    {
        var text = message + string.Concat(properties.Select(p => string.Create(CultureInfo.InvariantCulture, $" {p.Key}={p.Value}")));
        lock (_records)
        {
            _records.Add((level, text));
        }
    }

    public int Count(ArgusLogLevel level, string text = "")
    {
        lock (_records)
        {
            return _records.Count(r => r.Level == level && r.Text.Contains(text, StringComparison.Ordinal));
        }
    }

    public override string ToString()
    {
        lock (_records)
        {
            return string.Join('\n', _records.Select(r => $"{r.Level}: {r.Text}"));
        }
    }
}
