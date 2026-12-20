using System;

namespace Panoptid.Argus;

/// <summary>
/// Why a call to Argus produced no usable answer. It is thrown by
/// <see cref="IArgusClient.GetNetIntelAsync"/> and <see cref="IArgusClient.LookupAsync"/>, and only
/// reported, never thrown, by evaluations, event reports and health checks.
/// </summary>
/// <remarks>
/// The message and <see cref="Exception.ToString"/> are safe to log: they contain no secret, no
/// identifier and no response body.
/// </remarks>
public sealed class ArgusException : Exception
{
    /// <summary>Creates an exception without details.</summary>
    public ArgusException()
        : this("The call to Argus failed.")
    {
    }

    /// <summary>Creates an exception with a message.</summary>
    /// <param name="message">What happened.</param>
    public ArgusException(string message)
        : this(message, null)
    {
    }

    /// <summary>Creates an exception with a message and a cause.</summary>
    /// <param name="message">What happened.</param>
    /// <param name="innerException">The cause.</param>
    public ArgusException(string message, Exception? innerException)
        : base(message, innerException)
    {
        Operation = string.Empty;
        Reason = ArgusReasons.InternalError;
    }

    /// <summary>Creates an exception with a reason, for example to test your error handling.</summary>
    /// <param name="operation">
    /// <c>evaluate</c>, <c>events</c>, <c>netintel</c>, <c>lookup</c> or <c>healthz</c>.
    /// </param>
    /// <param name="reason">One of <see cref="ArgusReasons"/>.</param>
    /// <param name="detail">Text to append to the message.</param>
    /// <param name="statusCode">The HTTP status, if there was a response.</param>
    /// <param name="problem">The error document, if Argus sent one.</param>
    /// <param name="innerException">The cause.</param>
    public ArgusException(
        string operation,
        string reason,
        string? detail,
        int? statusCode = null,
        ArgusProblem? problem = null,
        Exception? innerException = null)
        : base($"argus: {operation}: {reason}{(string.IsNullOrEmpty(detail) ? string.Empty : ": " + detail)}", innerException)
    {
        Operation = operation;
        Reason = reason;
        Detail = detail;
        StatusCode = statusCode;
        Problem = problem;
    }

    /// <summary>
    /// The operation: <c>evaluate</c>, <c>events</c>, <c>netintel</c>, <c>lookup</c> or
    /// <c>healthz</c>.
    /// </summary>
    public string Operation { get; }

    /// <summary>The machine-readable cause, one of <see cref="ArgusReasons"/>.</summary>
    public string Reason { get; }

    /// <summary>The HTTP status, or <see langword="null"/> when there was no response.</summary>
    public int? StatusCode { get; }

    /// <summary>The decoded error document, when Argus sent one.</summary>
    public ArgusProblem? Problem { get; }

    /// <summary>The sanitized part of the message after the reason.</summary>
    internal string? Detail { get; }
}
