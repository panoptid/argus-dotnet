using System.Collections.Generic;

namespace Panoptid.Argus;

/// <summary>The severity of a log record.</summary>
public enum ArgusLogLevel
{
    /// <summary>Useful only while debugging an integration.</summary>
    Debug,

    /// <summary>Good news, such as a recovered endpoint.</summary>
    Information,

    /// <summary>An evaluation failed open.</summary>
    Warning,

    /// <summary>
    /// Somebody has to act: the API key is rejected, requests are malformed or the clock is off. Alert
    /// on this level, because an integration that always fails open looks healthy from the outside.
    /// </summary>
    Error,
}

/// <summary>
/// Receives the log records of an <see cref="ArgusClient"/>. Records never contain secrets, phone
/// numbers, account ids, device ids, end-user IP addresses or response bodies.
/// </summary>
public interface IArgusLogger
{
    /// <summary>
    /// Writes a record. An exception thrown here never reaches the application code that called the
    /// SDK.
    /// </summary>
    /// <param name="level">The severity.</param>
    /// <param name="message">What happened, the same text for every record of its kind.</param>
    /// <param name="properties">The details, for structured logging.</param>
    void Log(ArgusLogLevel level, string message, IReadOnlyList<KeyValuePair<string, object?>> properties);
}
