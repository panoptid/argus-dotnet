using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace Panoptid.Argus;

/// <summary>The default logger: writes warnings and errors to <see cref="Trace"/>.</summary>
internal sealed class TraceLogger : IArgusLogger
{
    public void Log(ArgusLogLevel level, string message, IReadOnlyList<KeyValuePair<string, object?>> properties)
    {
        if (level < ArgusLogLevel.Warning)
        {
            return;
        }
        var text = new StringBuilder(message);
        foreach (var property in properties)
        {
            text.Append(' ').Append(property.Key).Append('=')
                .Append(Convert.ToString(property.Value, CultureInfo.InvariantCulture));
        }
        if (level == ArgusLogLevel.Error)
        {
            Trace.TraceError(text.ToString());
        }
        else
        {
            Trace.TraceWarning(text.ToString());
        }
    }
}
