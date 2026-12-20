using System;
using System.Collections.Generic;

namespace Panoptid.Argus;

/// <summary>Writes records without ever letting a broken logger reach the caller.</summary>
internal sealed class SafeLogger
{
    private readonly IArgusLogger _logger;

    public SafeLogger(IArgusLogger logger, Redactor redactor)
    {
        _logger = logger;
        Redactor = redactor;
    }

    public Redactor Redactor { get; }

    public void Log(ArgusLogLevel level, string message, params (string Key, object? Value)[] properties)
    {
        try
        {
            var pairs = new List<KeyValuePair<string, object?>>(properties.Length);
            foreach (var (key, value) in properties)
            {
                if (value is not null)
                {
                    pairs.Add(new KeyValuePair<string, object?>(key, value));
                }
            }
            _logger.Log(level, message, pairs);
        }
        catch (Exception)
        {
            // There is nowhere left to report it.
        }
    }

    /// <summary>
    /// Reports an exception nobody expected. Its message is left out, because it may quote request
    /// data.
    /// </summary>
    public void LogUnexpected(string where, Exception exception) => Log(
        ArgusLogLevel.Error,
        "argus: caught an unexpected exception, failing open",
        ("in", where),
        ("type", exception.GetType().FullName),
        ("stack", exception.StackTrace));
}
