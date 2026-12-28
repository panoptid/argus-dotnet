using System;
using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Text.Json.Serialization.Metadata;

namespace Panoptid.Argus;

/// <summary>Describes one HTTP exchange with Argus.</summary>
/// <typeparam name="T">The type of a successful response.</typeparam>
internal sealed class ApiCall<T>
    where T : class
{
    public ApiCall(string operation, HttpMethod method, string path, TimeSpan timeout, JsonTypeInfo<T> responseType, Func<T, bool> isValid)
    {
        Operation = operation;
        Method = method;
        Path = path;
        Timeout = timeout;
        ResponseType = responseType;
        IsValid = isValid;
        Started = Stopwatch.GetTimestamp();
    }

    /// <summary>The value of <see cref="ArgusException.Operation"/>.</summary>
    public string Operation { get; }

    public HttpMethod Method { get; }

    public string Path { get; }

    /// <summary>The configured limit for the whole call, circuit breaker included.</summary>
    public TimeSpan Timeout { get; }

    /// <summary>When the call began, as a <see cref="Stopwatch"/> timestamp.</summary>
    public long Started { get; }

    public JsonTypeInfo<T> ResponseType { get; }

    /// <summary>Tells a response of Argus from some other JSON.</summary>
    public Func<T, bool> IsValid { get; }

    public HttpStatusCode ExpectedStatus { get; set; } = HttpStatusCode.OK;

    /// <summary>The event type, for logs.</summary>
    public string? Subject { get; set; }

    /// <summary>The JSON document to send.</summary>
    public byte[]? Body { get; set; }

    public string? IdempotencyKey { get; set; }

    /// <summary>Whether Argus recognizes a repetition without an <see cref="IdempotencyKey"/>.</summary>
    public bool IsDeduplicated { get; set; }

    /// <summary>Whether sending the call a second time is harmless.</summary>
    public bool IsRepeatable => IsDeduplicated || IdempotencyKey is not null;

    /// <summary>Whether to send the API key.</summary>
    public bool Authorize { get; set; } = true;

    /// <summary>
    /// Additional call-scoped sensitive values (such as an end-user IP address in the path) that must
    /// be masked from transport errors and logs.
    /// </summary>
    public string[]? SensitiveTokens { get; set; }

    /// <summary>
    /// What is left of <see cref="Timeout"/> for the HTTP exchange, after the circuit breaker took its
    /// share. Argus always gets at least half of it, so that a slow breaker is never blamed on Argus.
    /// </summary>
    public TimeSpan Remaining()
    {
        var left = Timeout - TimeSpan.FromSeconds((Stopwatch.GetTimestamp() - Started) / (double)Stopwatch.Frequency);
        var half = TimeSpan.FromTicks(Timeout.Ticks / 2);
        return left > half ? left : half;
    }
}

/// <summary>The result of an <see cref="ApiCall{T}"/>: a response or a failure.</summary>
/// <typeparam name="T">The type of a successful response.</typeparam>
internal readonly struct ApiResult<T>
    where T : class
{
    public ApiResult(T value)
    {
        Value = value;
        Failure = null;
        RetryAfter = TimeSpan.Zero;
    }

    public ApiResult(ArgusException failure, TimeSpan retryAfter = default)
    {
        Value = null;
        Failure = failure;
        RetryAfter = retryAfter;
    }

    public T? Value { get; }

    public ArgusException? Failure { get; }

    /// <summary>How long to back off, after a 429.</summary>
    public TimeSpan RetryAfter { get; }
}
