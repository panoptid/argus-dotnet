using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Panoptid.Argus;

/// <summary>Performs HTTP exchanges within their timeout and turns every problem into a failure.</summary>
internal sealed class ArgusTransport : IDisposable
{
    /// <summary>Longer responses are refused.</summary>
    internal const int MaxResponseBytes = 1 << 20;

    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private readonly string _baseUrl;
    private readonly AuthenticationHeaderValue _authorization;
    private readonly Redactor _redactor;
    private readonly Func<DateTimeOffset> _clock;
    private readonly TimeSpan _maxRetryAfter;

    /// <summary>Creates a transport.</summary>
    /// <param name="options">Normalized options, with the API key.</param>
    /// <param name="httpClient">The client to use, or null to build one.</param>
    /// <param name="redactor">Makes error messages safe to log.</param>
    /// <param name="clock">Supplies the current time.</param>
    public ArgusTransport(ArgusClientOptions options, HttpClient? httpClient, Redactor redactor, Func<DateTimeOffset> clock)
    {
        _ownsHttp = httpClient is null;
        _http = httpClient ?? new HttpClient(ArgusHttpHandler.Create(options)) { Timeout = Timeout.InfiniteTimeSpan };
        _baseUrl = options.BaseUrl;
        // Not used by a disabled client, whose key was not validated.
        _authorization = new AuthenticationHeaderValue("Bearer", options.Disabled ? null : options.ApiKey);
        _redactor = redactor;
        _clock = clock;
        _maxRetryAfter = options.BreakerMaxRetryAfter;
    }

    public void Dispose()
    {
        if (_ownsHttp)
        {
            _http.Dispose();
        }
    }

    /// <summary>Performs a call that is answered with JSON.</summary>
    public async Task<ApiResult<T>> ExchangeAsync<T>(ApiCall<T> call, CancellationToken cancellationToken)
        where T : class
    {
        HttpRequestMessage CreateRequest()
        {
            var request = new HttpRequestMessage(call.Method, new Uri(_baseUrl + call.Path));
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            if (call.Authorize)
            {
                request.Headers.Authorization = _authorization;
            }
            if (call.IdempotencyKey is not null)
            {
                request.Headers.TryAddWithoutValidation("Idempotency-Key", call.IdempotencyKey);
            }
            if (call.Body is not null)
            {
                request.Content = new ByteArrayContent(call.Body);
                request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            }
            return request;
        }

        var (response, failure) = await SendAsync(
                call.Operation, CreateRequest, call.IsRepeatable, call.Timeout, call.Remaining(), call.SensitiveTokens, cancellationToken)
            .ConfigureAwait(false);
        if (failure is not null)
        {
            return new ApiResult<T>(failure);
        }
        if (response.Status != call.ExpectedStatus)
        {
            return UnexpectedStatus<T>(call.Operation, response, call.SensitiveTokens);
        }
        var value = Parse(response.Body, call.ResponseType);
        return value is not null && call.IsValid(value)
            ? new ApiResult<T>(value)
            : new ApiResult<T>(InvalidResponse(call.Operation, response.Status));
    }

    /// <summary>Asks whether the endpoint is ready.</summary>
    public async Task<ArgusHealth> CheckHealthAsync(string operation, string path, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var started = Stopwatch.GetTimestamp();
        var (response, failure) = await SendAsync(
            operation,
            () => new HttpRequestMessage(HttpMethod.Get, new Uri(_baseUrl + path)),
            repeatable: false,
            timeout,
            timeout,
            sensitiveTokens: null,
            cancellationToken).ConfigureAwait(false);
        var duration = Elapsed(started);
        if (failure is null)
        {
            if (response.Status != HttpStatusCode.OK)
            {
                failure = UnexpectedStatus<object>(operation, response, sensitiveTokens: null).Failure;
            }
            else if (!IsOk(response.Body))
            {
                // For example the welcome page of a captive portal.
                failure = InvalidResponse(operation, response.Status);
            }
        }
        return new ArgusHealth
        {
            IsHealthy = failure is null,
            StatusCode = failure is null ? (int)response.Status : failure.StatusCode,
            Duration = duration,
            Reason = failure?.Reason,
            Error = failure,
        };
    }

    /// <summary>Reads delta seconds or an HTTP date, bounded to 1 s to <paramref name="limit"/>.</summary>
    internal static TimeSpan ParseRetryAfter(string? value, DateTimeOffset now, TimeSpan limit)
    {
        var delay = TimeSpan.Zero;
        if (value is not null && RetryConditionHeaderValue.TryParse(value, out var parsed))
        {
            delay = parsed.Delta ?? parsed.Date - now ?? TimeSpan.Zero;
        }
        var shortest = TimeSpan.FromSeconds(1);
        return delay < shortest ? shortest : delay > limit ? limit : delay;
    }

    /// <summary>
    /// Sends a request and reads the whole response, and gives up at the deadline even when the handler
    /// ignores its cancellation token.
    /// </summary>
    /// <param name="operation">The value of <see cref="ArgusException.Operation"/>.</param>
    /// <param name="createRequest">Creates the request, once for every attempt.</param>
    /// <param name="repeatable">Whether a lost connection may be answered with one more attempt.</param>
    /// <param name="timeout">The configured timeout, which decides whether a cancellation counts against Argus.</param>
    /// <param name="budget">How long the exchange may take.</param>
    /// <param name="sensitiveTokens">Additional call-scoped sensitive tokens to redact from errors.</param>
    /// <param name="cancellationToken">The token of the caller.</param>
    private async Task<(Response Response, ArgusException? Failure)> SendAsync(
        string operation,
        Func<HttpRequestMessage> createRequest,
        bool repeatable,
        TimeSpan timeout,
        TimeSpan budget,
        string[]? sensitiveTokens,
        CancellationToken cancellationToken)
    {
        var started = Stopwatch.GetTimestamp();
        var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Task? abandoned = null;
        try
        {
            deadline.CancelAfter(budget);
            while (true)
            {
                deadline.Token.ThrowIfCancellationRequested();
                var exchange = StartExchange(operation, createRequest(), deadline.Token);
                try
                {
                    if (!await Deadline.WaitAsync(exchange, deadline.Token).ConfigureAwait(false))
                    {
                        // The handler ignores the token. Whatever it answers later is thrown away.
                        abandoned = exchange;
                        throw new OperationCanceledException(deadline.Token);
                    }
                    return await exchange.ConfigureAwait(false);
                }
                catch (HttpRequestException e) when (repeatable && IsConnectionLoss(e) && !deadline.IsCancellationRequested)
                {
                    // The race every connection pool has: the server closed the idle connection just as
                    // this request went out on it. .NET does not repeat a request with a body by itself.
                    repeatable = false;
                }
            }
        }
        catch (Exception e)
        {
            return (default, Failed(operation, e, Elapsed(started), timeout, deadline.IsCancellationRequested, sensitiveTokens, cancellationToken));
        }
        finally
        {
            if (abandoned is null)
            {
                deadline.Dispose();
            }
            else
            {
                // The handler may still look at the token.
                Deadline.Abandon(abandoned, deadline);
            }
        }
    }

    /// <summary>
    /// Starts one exchange. A handler of the caller's runs on a thread of its own, because it may block
    /// before it returns a task, and the deadline must hold all the same.
    /// </summary>
    private Task<(Response Response, ArgusException? Failure)> StartExchange(
        string operation,
        HttpRequestMessage request,
        CancellationToken cancellationToken) =>
        _ownsHttp
            ? SendOnceAsync(operation, request, cancellationToken)
            : Task.Run(() => SendOnceAsync(operation, request, cancellationToken), CancellationToken.None);

    /// <summary>
    /// Tells a connection that was lost under the request from a failure to connect at all. The cause
    /// may be wrapped more than once: in an <see cref="IOException"/> on .NET, in a
    /// <see cref="WebException"/> on .NET Framework.
    /// </summary>
    internal static bool IsConnectionLoss(HttpRequestException exception)
    {
        for (var e = exception.InnerException; e is not null; e = e.InnerException)
        {
            switch (e)
            {
                case IOException:
                    return true;
                case WebException web:
                    return web.Status is not (WebExceptionStatus.NameResolutionFailure
                        or WebExceptionStatus.ProxyNameResolutionFailure
                        or WebExceptionStatus.ConnectFailure
                        or WebExceptionStatus.TrustFailure
                        or WebExceptionStatus.SecureChannelFailure
                        or WebExceptionStatus.Timeout
                        or WebExceptionStatus.RequestCanceled);
                default:
                    break;
            }
        }
        return false;
    }

    /// <summary>Sends a request, which it disposes, and reads the whole response.</summary>
    private async Task<(Response Response, ArgusException? Failure)> SendOnceAsync(
        string operation,
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        using var owned = request;
        request.Headers.TryAddWithoutValidation("User-Agent", ArgusSdk.UserAgent);
        // .NET Framework would otherwise wait for a "100 Continue" before it sends the body.
        request.Headers.ExpectContinue = false;
#if NET8_0_OR_GREATER
        request.Version = HttpVersion.Version20;
        request.VersionPolicy = HttpVersionPolicy.RequestVersionOrLower;
#endif
        var target = request.RequestUri;
        using var response = await _http
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);
        // An answer that comes after the deadline is released at once.
        cancellationToken.ThrowIfCancellationRequested();
        if (response.RequestMessage?.RequestUri is { } answered && answered != target)
        {
            return (default, new ArgusException(
                operation,
                ArgusReasons.InvalidResponse,
                "the HttpClient followed a redirect; turn AllowAutoRedirect off and check BaseUrl"));
        }
        var body = await ReadAsync(response, cancellationToken).ConfigureAwait(false);
        return (new Response(response, body), null);
    }

    private ArgusException Failed(
        string operation,
        Exception exception,
        TimeSpan elapsed,
        TimeSpan timeout,
        bool ended,
        string[]? sensitiveTokens,
        CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested && elapsed < TimeSpan.FromTicks(timeout.Ticks / 2))
        {
            return new ArgusException(
                operation,
                ArgusReasons.Canceled,
                $"the caller canceled after {elapsed.TotalMilliseconds:0} ms",
                innerException: new OperationCanceledException(cancellationToken));
        }
        if (ended)
        {
            // A caller that gave Argus at least half of the configured timeout does count against
            // Argus. Otherwise an outage behind short deadlines would never open the circuit breaker.
            var cause = new TimeoutException($"no answer within {elapsed.TotalMilliseconds:0} ms");
            return new ArgusException(operation, ArgusReasons.TransportError, cause.Message, innerException: cause);
        }
        var message = exception.InnerException is { } inner && !exception.Message.Contains(inner.Message)
            ? $"{exception.Message} {inner.Message}"
            : exception.Message;
        var redactor = RedactorFor(sensitiveTokens);
        return new ArgusException(
            operation,
            ArgusReasons.TransportError,
            redactor.Redact(message),
            innerException: redactor.Vet(exception));
    }

    /// <summary>Reads a response, up to <see cref="MaxResponseBytes"/>.</summary>
    /// <returns>The body, or null when it is too long.</returns>
    private static async Task<byte[]?> ReadAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (response.Content is null)
        {
            return Array.Empty<byte>();
        }
        if (response.Content.Headers.ContentLength > MaxResponseBytes)
        {
            return null;
        }
#if NET8_0_OR_GREATER
        using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
#else
        using var stream = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
        // Network streams of .NET Framework do not react to the token while a read is pending.
        using var abort = cancellationToken.Register(static state => ((IDisposable)state).Dispose(), response);
#endif
        using var body = new MemoryStream();
        var buffer = new byte[4096];
        while (true)
        {
#if NET8_0_OR_GREATER
            var count = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
#else
            var count = await stream.ReadAsync(buffer, 0, buffer.Length, cancellationToken).ConfigureAwait(false);
#endif
            if (count == 0)
            {
                return body.ToArray();
            }
            if (body.Length + count > MaxResponseBytes)
            {
                return null;
            }
            body.Write(buffer, 0, count);
        }
    }

    private static T? Parse<T>(byte[]? body, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> type)
        where T : class
    {
        if (body is null)
        {
            return null;
        }
        try
        {
            return JsonSerializer.Deserialize(body, type);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static bool IsOk(byte[]? body)
    {
        var text = body is null ? string.Empty : System.Text.Encoding.UTF8.GetString(body);
        return string.Equals(text.Trim(), "ok", StringComparison.OrdinalIgnoreCase);
    }

    private static ArgusException InvalidResponse(string operation, HttpStatusCode status) => new(
        operation, ArgusReasons.InvalidResponse, "the response does not follow the API contract", (int)status);

    private static TimeSpan Elapsed(long started) =>
        TimeSpan.FromSeconds((Stopwatch.GetTimestamp() - started) / (double)Stopwatch.Frequency);

    private Redactor RedactorFor(string[]? sensitiveTokens) =>
        sensitiveTokens is { Length: > 0 } ? _redactor.WithIgnoreCase(sensitiveTokens) : _redactor;

    private ApiResult<T> UnexpectedStatus<T>(string operation, Response response, string[]? sensitiveTokens)
        where T : class
    {
        var status = (int)response.Status;
        var reason = "http_" + status.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var retryAfter = TimeSpan.Zero;
        if (status == 429)
        {
            reason = ArgusReasons.RateLimited;
            retryAfter = ParseRetryAfter(response.RetryAfter, _clock(), _maxRetryAfter);
        }
        string? detail = null;
        var problem = Parse(response.Body, WireJson.Instance.ArgusProblem);
        if (string.IsNullOrEmpty(problem?.Title))
        {
            problem = null;
            if (status is >= 300 and < 400)
            {
                detail = "redirect refused; check BaseUrl";
            }
        }
        else
        {
            detail = RedactorFor(sensitiveTokens).Redact(problem!.ToString());
        }
        return new ApiResult<T>(new ArgusException(operation, reason, detail, status, problem), retryAfter);
    }

    private readonly struct Response
    {
        public Response(HttpResponseMessage message, byte[]? body)
        {
            Status = message.StatusCode;
            RetryAfter = message.Headers.TryGetValues("Retry-After", out var values) ? values.FirstOrDefault() : null;
            Body = body;
        }

        public HttpStatusCode Status { get; }

        public string? RetryAfter { get; }

        /// <summary>The body, or null when it is too long.</summary>
        public byte[]? Body { get; }
    }
}
