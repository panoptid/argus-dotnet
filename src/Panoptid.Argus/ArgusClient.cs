using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Panoptid.Argus;

/// <summary>
/// Talks to one Argus endpoint. Create one per process, share it and dispose it when the process
/// stops: it owns the connection pool and the circuit breaker.
/// </summary>
/// <remarks>See <see cref="IArgusClient"/> for the fail-open contract. It is safe for concurrent use.</remarks>
/// <example>
/// <code>
/// await using var argus = new ArgusClient(new ArgusClientOptions
/// {
///     ApiKey = Environment.GetEnvironmentVariable("ARGUS_API_KEY") ?? "",
///     HmacSecret = Environment.GetEnvironmentVariable("ARGUS_HMAC_SECRET") ?? "",
/// });
///
/// var decision = await argus.EvaluateOtpSendAsync(new EvaluateRequest
/// {
///     IpAddress = clientIp,
///     PhoneNumber = phone, // hashed locally, never sent
///     Channel = ArgusChannel.Sms,
/// });
/// if (decision.IsBlocked)
/// {
///     return TooManyRequests();
/// }
/// // ... send the OTP, keep decision.DecisionId, and once the code is verified:
/// await argus.SendOtpVerifyAsync(decision.DecisionId);
/// </code>
/// </example>
public sealed class ArgusClient : IArgusClient, IAsyncDisposable, IDisposable
{
    private const string EvaluateOperation = "evaluate";
    private const string EventsOperation = "events";
    private const string NetIntelOperation = "netintel";
    private const string LookupOperation = "lookup";
    private const string HealthOperation = "healthz";

    private const int MaxTokenBytes = 128;

    /// <summary>How often a warning about dropped event reports may be written.</summary>
    internal static readonly TimeSpan DroppedEventWarningInterval = TimeSpan.FromMinutes(1);

    /// <summary>Pause before retrying a background event report after a transient transport error.</summary>
    internal static readonly TimeSpan BackgroundEventRetryDelay = TimeSpan.FromMilliseconds(250);

    /// <summary>How long <see cref="DisposeAsync"/> waits for circuit breaker reports in flight.</summary>
    internal static readonly TimeSpan BreakerReportFlushTimeout = TimeSpan.FromSeconds(1);

    private readonly ArgusClientOptions _options; // normalized, with the secrets masked
    private readonly IPhoneNormalizer _phoneNormalizer;
    private readonly Func<DateTimeOffset> _clock;
    private readonly SafeLogger _log;
    private readonly Dictionary<string, RouteBreaker> _breakers;
    private readonly EntityHasher? _hasher; // null only when disabled
    private readonly ArgusTransport _transport;
    private readonly BackgroundEvents _background;
    private readonly BackgroundEvents _breakerReports = new(int.MaxValue);
    private readonly LogThrottle _fullWarnings = new(DroppedEventWarningInterval);
    private readonly LogThrottle _stoppedWarnings = new(DroppedEventWarningInterval);
    private readonly LogThrottle _contextWarnings = new(DroppedEventWarningInterval);
    private readonly LogThrottle _phoneWarnings = new(DroppedEventWarningInterval);
    private readonly CancellationTokenSource _disposing = new();
    private long _droppedEvents;
    private int _disposed;

    /// <summary>Creates a client. It makes no network call.</summary>
    /// <param name="options">The settings. The client keeps a copy.</param>
    /// <param name="dependencies">Replacements for the collaborators of the client.</param>
    /// <exception cref="ArgumentNullException"><paramref name="options"/> is null.</exception>
    /// <exception cref="ArgusConfigurationException">A setting is missing or not valid.</exception>
    public ArgusClient(ArgusClientOptions options, ArgusClientDependencies? dependencies = null)
    {
        if (options is null)
        {
            throw new ArgumentNullException(nameof(options));
        }
        var normalized = options.Normalized();
        var redactor = new Redactor(normalized.ApiKey, normalized.HmacSecret);

        _options = normalized.Masked();
        _clock = dependencies?.Clock ?? (static () => DateTimeOffset.UtcNow);
        _log = new SafeLogger(dependencies?.Logger ?? new TraceLogger(), redactor);
        _phoneNormalizer = dependencies?.PhoneNormalizer ?? new DefaultPhoneNormalizer();
        _hasher = normalized.Disabled ? null : new EntityHasher(normalized.HmacSecret, normalized.HmacKeyVersion);
        var sharedStore = dependencies?.CircuitBreaker is null
            ? dependencies?.CircuitBreakerStore is { } shared
                ? (ICircuitBreakerStore)new ResilientCircuitBreakerStore(
                    shared,
                    dependencies.CircuitBreakerStoreTimeout ?? StoreTimeout(normalized),
                    _clock,
                    _log,
                    StoreCircuitBreaker.MaxRemoteOpenDuration)
                : new InMemoryCircuitBreakerStore(_clock)
            : null;
        RouteBreaker ForRoute(string route) => new(
            dependencies?.CircuitBreaker ?? new StoreCircuitBreaker(
                sharedStore!,
                route,
                StoreCircuitBreaker.KeyFor(normalized.BaseUrl, normalized.ApiKey, route),
                normalized.BreakerFailureThreshold,
                normalized.BreakerOpenDuration,
                _clock,
                _log));
        _breakers = new Dictionary<string, RouteBreaker>(3, StringComparer.Ordinal)
        {
            [EvaluateOperation] = ForRoute(EvaluateOperation),
            [EventsOperation] = ForRoute(EventsOperation),
            [NetIntelOperation] = ForRoute(NetIntelOperation),
        };
        _background = new BackgroundEvents(normalized.MaxBackgroundEvents);
        _transport = new ArgusTransport(normalized, dependencies?.HttpClient, redactor, _clock);
    }

    /// <summary>
    /// A copy of the options in effect, after defaults and clamping, with the secrets masked.
    /// </summary>
    public ArgusClientOptions EffectiveOptions => _options.Masked();

    /// <summary>
    /// The number of background event reports passed to <see cref="TryQueueEvent"/> that never reached
    /// Argus since the client was created: refused because <see cref="ArgusClientOptions.MaxBackgroundEvents"/>
    /// reports were in flight or the client was disposed, or failed during background delivery (such as
    /// an open circuit breaker, non-202 response, invalid id/type, or transport error after the single
    /// 250 ms retry). Reports with a blank <see cref="OutcomeEvent.DecisionId"/> are skipped without
    /// consuming a queue slot and are never counted. Each counted drop is an outcome Argus never
    /// learns, so export it as a metric.
    /// </summary>
    /// <remarks>
    /// A queue-full or disposed refusal is logged as a warning at most once a minute, with this number;
    /// further refusals are logged at the debug level. Post-queue delivery failures are already logged
    /// by the underlying send path.
    /// </remarks>
    public long DroppedEventCount => Interlocked.Read(ref _droppedEvents);

    /// <inheritdoc/>
    public Task<ArgusDecision> EvaluateOtpSendAsync(EvaluateRequest request, CancellationToken cancellationToken = default) =>
        EvaluateAsync(EvaluateEventType.OtpSend, request, cancellationToken);

    /// <inheritdoc/>
    public Task<ArgusDecision> EvaluateLoginAttemptAsync(EvaluateRequest request, CancellationToken cancellationToken = default) =>
        EvaluateAsync(EvaluateEventType.LoginAttempt, request, cancellationToken);

    /// <inheritdoc/>
    public async Task<ArgusDecision> EvaluateAsync(
        EvaluateEventType eventType,
        EvaluateRequest request,
        CancellationToken cancellationToken = default)
    {
        if (_options.Disabled)
        {
            return ArgusDecision.FailedOpen(DisabledFailure(EvaluateOperation));
        }
        try
        {
            ThrowIfDisposed();
            if (request is null)
            {
                throw new ArgumentNullException(nameof(request));
            }
            if (WireNames.Of(eventType) is not { } eventName)
            {
                return SkipEvaluation(new ArgusException(EvaluateOperation, ArgusReasons.InvalidEventType, "unsupported event type"));
            }
            if (IpAddresses.Canonicalize(request.IpAddress) is not { } ip)
            {
                return SkipEvaluation(InvalidIp(EvaluateOperation));
            }

            var call = new ApiCall<EvaluateAnswer>(
                EvaluateOperation,
                HttpMethod.Post,
                "/v1/evaluate",
                _options.EvaluateTimeout,
                WireJson.Instance.EvaluateAnswer,
                static answer => !string.IsNullOrEmpty(answer.Decision))
            {
                Subject = eventName,
                IdempotencyKey = IdempotencyKey(request.IdempotencyKey),
                Body = JsonSerializer.SerializeToUtf8Bytes(EvaluateBody(eventName, ip, request), WireJson.Instance.EvaluateBody),
                SensitiveTokens = SensitiveIpTokens(ip),
            };
            var result = await GuardedAsync(call, cancellationToken).ConfigureAwait(false);
            if (result.Failure is not null)
            {
                return ArgusDecision.FailedOpen(result.Failure);
            }
            // A verdict this version does not know. Argus itself is healthy, so this does not count
            // against the circuit breaker.
            return result.Value!.ToDecision()
                ?? SkipEvaluation(new ArgusException(EvaluateOperation, ArgusReasons.InvalidResponse, "unknown verdict"));
        }
        catch (Exception e)
        {
            return ArgusDecision.FailedOpen(Unexpected(EvaluateOperation, e));
        }
    }

    /// <inheritdoc/>
    public Task<EventResult> SendOtpVerifyAsync(string? decisionId, CancellationToken cancellationToken = default) =>
        SendEventAsync(new OutcomeEvent(OutcomeType.OtpVerify, decisionId), cancellationToken);

    /// <inheritdoc/>
    public Task<EventResult> SendOtpSendFailedAsync(string? decisionId, CancellationToken cancellationToken = default) =>
        SendEventAsync(new OutcomeEvent(OutcomeType.OtpSendFailed, decisionId), cancellationToken);

    /// <inheritdoc/>
    public Task<EventResult> SendLoginSucceededAsync(string? decisionId, CancellationToken cancellationToken = default) =>
        SendEventAsync(new OutcomeEvent(OutcomeType.LoginSucceeded, decisionId), cancellationToken);

    /// <inheritdoc/>
    public Task<EventResult> SendLoginFailedAsync(string? decisionId, CancellationToken cancellationToken = default) =>
        SendEventAsync(new OutcomeEvent(OutcomeType.LoginFailed, decisionId), cancellationToken);

    /// <inheritdoc/>
    public Task<EventResult> SendFraudConfirmedAsync(string? decisionId, CancellationToken cancellationToken = default) =>
        SendEventAsync(new OutcomeEvent(OutcomeType.FraudConfirmed, decisionId), cancellationToken);

    /// <inheritdoc/>
    public Task<EventResult> SendFalsePositiveAsync(string? decisionId, CancellationToken cancellationToken = default) =>
        SendEventAsync(new OutcomeEvent(OutcomeType.FalsePositive, decisionId), cancellationToken);

    /// <inheritdoc/>
    public async Task<EventResult> SendEventAsync(OutcomeEvent outcome, CancellationToken cancellationToken = default)
    {
        if (_options.Disabled)
        {
            return EventResult.Failed(DisabledFailure(EventsOperation), skipped: true);
        }
        try
        {
            ThrowIfDisposed();
            if (outcome is null)
            {
                throw new ArgumentNullException(nameof(outcome));
            }
            return await SendEventCoreAsync(outcome, outcome.OccurredAt, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            return EventResult.Failed(Unexpected(EventsOperation, e));
        }
    }

    /// <inheritdoc/>
    public bool TryQueueEvent(OutcomeEvent outcome)
    {
        if (_options.Disabled)
        {
            return false;
        }
        try
        {
            if (outcome is null)
            {
                throw new ArgumentNullException(nameof(outcome));
            }
            if (string.IsNullOrWhiteSpace(outcome.DecisionId))
            {
                // The normal consequence of a fail-open decision: nothing to report and never a drop.
                return false;
            }
            // A copy, because the caller may reuse the object; and the time when it happened, not when
            // the report runs.
            var copy = new OutcomeEvent(outcome.Type, outcome.DecisionId);
            var occurredAt = outcome.OccurredAt ?? _clock();
            var start = _background.TryStart(() => DeliverBackgroundEventAsync(copy, occurredAt));
            if (start != BackgroundStart.Started)
            {
                var dropped = Interlocked.Increment(ref _droppedEvents);
                var full = start == BackgroundStart.Full;
                _log.Log(
                    (full ? _fullWarnings : _stoppedWarnings).TryEnter(_clock()) ? ArgusLogLevel.Warning : ArgusLogLevel.Debug,
                    full
                        ? "argus: too many event reports in flight, dropping one"
                        : "argus: the client is disposed, dropping an event report",
                    ("event_type", WireNames.Of(outcome.Type)),
                    ("limit", _options.MaxBackgroundEvents),
                    ("dropped_total", dropped));
            }
            return start == BackgroundStart.Started;
        }
        catch (Exception e)
        {
            Unexpected(EventsOperation, e);
            return false;
        }
    }

    /// <inheritdoc/>
    /// <remarks>It also waits for the circuit breaker to record the outcomes of the calls so far.</remarks>
    public async Task FlushAsync(CancellationToken cancellationToken = default)
    {
        await _background.FlushAsync(cancellationToken).ConfigureAwait(false);
        // Event reports record their outcome before they end.
        await _breakerReports.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task<NetIntel> GetNetIntelAsync(string ipAddress, CancellationToken cancellationToken = default)
    {
        // The address goes into the path verbatim. Argus does not decode the segment, so a
        // percent-encoded IPv6 colon would be rejected with 422.
        var ip = RequireIp(NetIntelOperation, ipAddress);
        var call = new ApiCall<NetIntel>(
            NetIntelOperation,
            HttpMethod.Get,
            "/v1/netintel/" + ip,
            _options.NetIntelTimeout,
            WireJson.Instance.NetIntel,
            static intel => !string.IsNullOrEmpty(intel.Ip))
        {
            SensitiveTokens = SensitiveIpTokens(ip),
        };
        var result = await GuardedAsync(call, cancellationToken).ConfigureAwait(false);
        if (result.Failure is not null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw result.Failure;
        }
        var intel = result.Value!;
        intel.DegradedSignals ??= Array.Empty<string>();
        return intel;
    }

    /// <inheritdoc/>
    public async Task<LookupResult> LookupAsync(
        string ipAddress,
        LookupOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var ip = RequireIp(LookupOperation, ipAddress);
        var path = new StringBuilder("/lookup/").Append(ip);
        var separator = '?';
        if (options is { Extended: true })
        {
            path.Append(separator).Append("extended=1");
            separator = '&';
        }
        if (!string.IsNullOrEmpty(options?.Locale))
        {
            path.Append(separator).Append("locale=").Append(Uri.EscapeDataString(options!.Locale));
        }
        var call = new ApiCall<LookupResult>(
            LookupOperation,
            HttpMethod.Get,
            path.ToString(),
            _options.NetIntelTimeout,
            WireJson.Instance.LookupResult,
            static record => !string.IsNullOrEmpty(record.Ip))
        {
            Authorize = false,
            SensitiveTokens = SensitiveIpTokens(ip),
        };
        var result = await _transport.ExchangeAsync(call, cancellationToken).ConfigureAwait(false);
        if (result.Failure is not null)
        {
            _log.Log(
                ArgusLogLevel.Debug,
                "argus: lookup failed",
                ("reason", result.Failure.Reason),
                ("error", result.Failure.Detail));
            cancellationToken.ThrowIfCancellationRequested();
            throw result.Failure;
        }
        var record = result.Value!;
        record.Subdivisions ??= Array.Empty<LookupSubdivision>();
        return record;
    }

    /// <inheritdoc/>
    public async Task<ArgusHealth> HealthCheckAsync(CancellationToken cancellationToken = default)
    {
        ArgusException failure;
        if (_options.Disabled)
        {
            failure = DisabledFailure(HealthOperation);
        }
        else
        {
            try
            {
                ThrowIfDisposed();
                return await _transport
                    .CheckHealthAsync(HealthOperation, "/healthz", _options.NetIntelTimeout, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (Exception e)
            {
                failure = Unexpected(HealthOperation, e);
            }
        }
        return new ArgusHealth { Reason = failure.Reason, Error = failure };
    }

    /// <inheritdoc/>
    public string? NormalizePhone(string? phoneNumber, string? countryIso = null)
    {
        if (string.IsNullOrEmpty(phoneNumber))
        {
            return null;
        }
        try
        {
            var e164 = _phoneNormalizer.Normalize(phoneNumber!, PhoneNumbers.ParseCountryIso(countryIso) ?? _options.DefaultCountryIso);
            return PhoneNumbers.IsE164(e164) ? e164 : null;
        }
        catch (Exception e)
        {
            _log.LogUnexpected("phone normalizer", e);
            return null;
        }
    }

    /// <summary>
    /// Refuses new background events, waits for those in flight (including a single 250 ms retry on a
    /// transient transport error), lets the circuit breaker record their outcomes, for up to a second,
    /// and closes the connections.
    /// </summary>
    /// <remarks>
    /// A short-lived process that shares the breaker through <see cref="ICircuitBreakerStore"/> must
    /// dispose the client this way: otherwise the failures it saw may never reach the store.
    /// </remarks>
    /// <returns>A task that ends when the client is disposed.</returns>
    public async ValueTask DisposeAsync()
    {
        _background.Stop();
        await _background.FlushAsync(CancellationToken.None).ConfigureAwait(false);
        using (var patience = new CancellationTokenSource(BreakerReportFlushTimeout))
        {
            try
            {
                await _breakerReports.FlushAsync(patience.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // A custom ICircuitBreaker that hangs must not keep the process from stopping.
            }
        }
        Dispose();
    }

    /// <summary>
    /// Closes the connections at once. Background events in flight, and circuit breaker reports that
    /// are still on their way to a shared store, are lost: prefer <see cref="DisposeAsync"/>, or call
    /// <see cref="FlushAsync"/> first.
    /// </summary>
    public void Dispose()
    {
        _background.Stop();
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _disposing.Cancel();
            _disposing.Dispose();
            _transport.Dispose();
        }
    }

    /// <summary>Describes the client with the secrets masked.</summary>
    /// <returns>The type and the endpoint.</returns>
    public override string ToString() => $"ArgusClient {{ {_options} }}";

    private async Task DeliverBackgroundEventAsync(OutcomeEvent outcome, DateTimeOffset occurredAt)
    {
        try
        {
            var result = await SendEventCoreAsync(outcome, occurredAt, CancellationToken.None).ConfigureAwait(false);
            if (result.Reason == ArgusReasons.TransportError && MayRetryEvent())
            {
                await WaitForRetryDelayAsync().ConfigureAwait(false);
                if (MayRetryEvent())
                {
                    var retried = await SendEventCoreAsync(outcome, occurredAt, CancellationToken.None).ConfigureAwait(false);
                    if (retried.Reason != ArgusReasons.BreakerOpen)
                    {
                        result = retried;
                    }
                }
            }
            if (result.Error is not null && result.Reason != ArgusReasons.MissingDecisionId)
            {
                var dropped = Interlocked.Increment(ref _droppedEvents);
                _log.Log(
                    ArgusLogLevel.Debug,
                    "argus: background event report was not delivered",
                    ("event_type", WireNames.Of(outcome.Type)),
                    ("reason", result.Reason),
                    ("dropped_total", dropped));
            }
        }
        catch (Exception e)
        {
            Unexpected(EventsOperation, e);
            Interlocked.Increment(ref _droppedEvents);
        }
    }

    private async Task WaitForRetryDelayAsync()
    {
        try
        {
            await Task.Delay(BackgroundEventRetryDelay, _disposing.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (Volatile.Read(ref _disposed) != 0)
        {
            // Dispose() canceled the retry pause; MayRetryEvent() returns false immediately.
        }
        catch (ObjectDisposedException) when (Volatile.Read(ref _disposed) != 0)
        {
            // Dispose() disposed _disposing concurrently with reading its token.
        }
    }

    private bool MayRetryEvent() => Volatile.Read(ref _disposed) == 0 && IsRouteClosed(EventsOperation);

    private bool IsRouteClosed(string operation) =>
        _breakers[operation].Breaker is not StoreCircuitBreaker storeBreaker || storeBreaker.IsClosed();

    private static string[] SensitiveIpTokens(string ip)
    {
        var escaped = Uri.EscapeDataString(ip);
        return string.Equals(escaped, ip, StringComparison.OrdinalIgnoreCase) ? new[] { ip } : new[] { ip, escaped };
    }

    private async Task<EventResult> SendEventCoreAsync(OutcomeEvent outcome, DateTimeOffset? occurredAt, CancellationToken cancellationToken)
    {
        var id = Ascii.ToLower((outcome.DecisionId ?? string.Empty).Trim());
        if (id.Length == 0)
        {
            // The normal consequence of a fail-open decision: nothing to report.
            return EventResult.Failed(
                new ArgusException(EventsOperation, ArgusReasons.MissingDecisionId, "there is no decision id"), skipped: true);
        }
        if (!IsUuidV7(id))
        {
            return SkipEvent(new ArgusException(EventsOperation, ArgusReasons.InvalidDecisionId, "the decision id is not a UUID version 7"));
        }
        if (WireNames.Of(outcome.Type) is not { } eventName)
        {
            return SkipEvent(new ArgusException(EventsOperation, ArgusReasons.InvalidEventType, "unsupported event type"));
        }

        var body = new EventBody { DecisionId = id, EventType = eventName, OccurredAt = WireTime(occurredAt ?? _clock()) };
        var call = new ApiCall<EventAnswer>(
            EventsOperation,
            HttpMethod.Post,
            "/v1/events",
            _options.EventsTimeout,
            WireJson.Instance.EventAnswer,
            static answer => answer.Accepted.HasValue)
        {
            Subject = eventName,
            ExpectedStatus = HttpStatusCode.Accepted,
            IsDeduplicated = true,
            Body = JsonSerializer.SerializeToUtf8Bytes(body, WireJson.Instance.EventBody),
        };
        var result = await GuardedAsync(call, cancellationToken).ConfigureAwait(false);
        return result.Failure is { } failure
            ? EventResult.Failed(failure, skipped: failure.Reason == ArgusReasons.BreakerOpen)
            : new EventResult { Accepted = result.Value!.Accepted == true, Deduplicated = result.Value.Deduplicated };
    }

    /// <summary>
    /// Performs an authenticated call under the circuit breaker of its route, updates the breaker and
    /// logs any failure.
    /// </summary>
    private async Task<ApiResult<T>> GuardedAsync<T>(ApiCall<T> call, CancellationToken cancellationToken)
        where T : class
    {
        var route = _breakers[call.Operation];
        var permit = await AcquireAsync(route.Breaker, cancellationToken).ConfigureAwait(false);
        if (!permit.IsAllowed)
        {
            return new ApiResult<T>(new ArgusException(call.Operation, ArgusReasons.BreakerOpen, "the circuit breaker is open"));
        }
        var outcome = CircuitBreakerOutcome.Abandoned;
        try
        {
            var result = await _transport.ExchangeAsync(call, cancellationToken).ConfigureAwait(false);
            if (result.Failure is null)
            {
                route.ClearRejections();
                outcome = CircuitBreakerOutcome.Success;
            }
            else
            {
                outcome = Assess(route, permit, result.Failure, result.RetryAfter, call.Subject);
            }
            return result;
        }
        finally
        {
            Report(route.Breaker, permit, outcome);
        }
    }

    /// <summary>Logs a failure and decides what it says about the endpoint.</summary>
    private CircuitBreakerOutcome Assess(RouteBreaker route, CircuitBreakerPermit permit, ArgusException failure, TimeSpan retryAfter, string? subject)
    {
        void Log(ArgusLogLevel level, string message, TimeSpan? openFor = null) => _log.Log(
            level,
            message,
            ("op", failure.Operation),
            ("reason", failure.Reason),
            ("event_type", subject),
            ("status", failure.StatusCode),
            ("error", string.IsNullOrEmpty(failure.Detail) ? null : failure.Detail),
            ("open_for", openFor));

        if (failure.Reason == ArgusReasons.Canceled)
        {
            // Either the user went away, or the deadline of the caller is too short to ever succeed.
            Log(ArgusLogLevel.Debug, "argus: call ended by the caller's cancellation token, failing open");
            return CircuitBreakerOutcome.Abandoned;
        }
        switch (failure.StatusCode)
        {
            case 401 or 403 or 404:
                // Every occurrence is an error record; only repeated ones open the breaker, so that a
                // single stray answer cannot switch protection off.
                var opened = route.RecordRejection(permit.IsProbe, _options.BreakerMisconfigurationThreshold, _clock());
                Log(
                    ArgusLogLevel.Error,
                    "argus: MISCONFIGURATION, Argus rejected the API key or the BaseUrl is wrong; every call fails open until this is fixed",
                    opened ? _options.BreakerOpenDuration : null);
                return opened ? CircuitBreakerOutcome.Trip(_options.BreakerOpenDuration) : CircuitBreakerOutcome.Abandoned;

            case 429:
                Log(ArgusLogLevel.Warning, "argus: rate limited, failing open", retryAfter);
                return CircuitBreakerOutcome.Trip(retryAfter);

            case >= 400 and < 500:
                // Argus is healthy and refused this particular request: an integration bug or a clock
                // problem, worth an error record but no open breaker.
                route.ClearRejections();
                Log(ArgusLogLevel.Error, failure.Problem?.Has("occurred_at", "out_of_range") == true
                    ? "argus: request rejected because the clock of this host is off; synchronize it (NTP) and run argus-doctor"
                    : "argus: request rejected, failing open");
                return CircuitBreakerOutcome.Success;

            default:
                Log(ArgusLogLevel.Warning, "argus: no usable answer, failing open");
                return CircuitBreakerOutcome.Failure;
        }
    }

    private async ValueTask<CircuitBreakerPermit> AcquireAsync(ICircuitBreaker breaker, CancellationToken cancellationToken)
    {
        try
        {
            return await breaker.AcquireAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            _log.LogUnexpected("circuit breaker", e);
            return CircuitBreakerPermit.Allowed;
        }
    }

    /// <summary>
    /// Tells the breaker how a call ended, without making the caller wait for a slow store: a report that
    /// does not end at once goes on in the background, and <see cref="FlushAsync"/> and
    /// <see cref="DisposeAsync"/> wait for it.
    /// </summary>
    private void Report(ICircuitBreaker breaker, CircuitBreakerPermit permit, CircuitBreakerOutcome outcome)
    {
        try
        {
            var report = breaker.ReportAsync(permit, outcome);
            if (report.IsCompleted)
            {
                // Completed, so this does not block; it rethrows a failure.
                report.GetAwaiter().GetResult();
                return;
            }
            _breakerReports.Track(ObserveAsync(report));
        }
        catch (Exception e)
        {
            _log.LogUnexpected("circuit breaker", e);
        }
    }

    private async Task ObserveAsync(ValueTask report)
    {
        try
        {
            await report.ConfigureAwait(false);
        }
        catch (Exception e)
        {
            _log.LogUnexpected("circuit breaker", e);
        }
    }

    /// <summary>
    /// The limit for each operation of a shared breaker store: at most 50 ms, and at most a quarter of
    /// the shortest call timeout. A caller waits for two of them at most, so the breaker never takes more
    /// than half of a call's time.
    /// </summary>
    private static TimeSpan StoreTimeout(ArgusClientOptions normalized)
    {
        var quarter = TimeSpan.FromTicks(normalized.ShortestCallTimeout().Ticks / 4);
        return quarter < StoreCircuitBreaker.StoreTimeout ? quarter : StoreCircuitBreaker.StoreTimeout;
    }

    private EvaluateBody EvaluateBody(string eventName, string ip, EvaluateRequest request)
    {
        var entities = new EntitiesBody();
        var attributes = new AttributesBody { Channel = ResolveChannel(eventName, request) };
        if (NormalizePhone(request.PhoneNumber, request.PhoneCountryIso) is { } e164)
        {
            entities.PhoneHash = _hasher!.HashPhone(e164);
            // The prefix goes out whenever the number is valid, with or without a known country: Argus
            // derives the country from it.
            attributes.PhonePrefix = PhoneNumbers.GetSafePrefix(e164, _options.PhonePrefixDigits);
            attributes.PhoneCountryIso = PhoneNumbers.GetCountryIso(e164);
        }
        else if (!string.IsNullOrWhiteSpace(request.PhoneNumber))
        {
            _log.Log(
                _phoneWarnings.TryEnter(_clock()) ? ArgusLogLevel.Warning : ArgusLogLevel.Debug,
                "argus: phone number could not be normalized, phone signals omitted",
                ("event_type", eventName));
        }
        attributes.PhoneCountryIso ??= PhoneNumbers.ParseCountryIso(request.PhoneCountryIso);
        attributes.MarketCountryIso = PhoneNumbers.ParseCountryIso(request.MarketCountryIso);
        attributes.Context = ContextAttributes.Sanitize(request.Context, out var droppedContext);
        if (droppedContext > 0 && _contextWarnings.TryEnter(_clock()))
        {
            _log.Log(
                ArgusLogLevel.Warning,
                "argus: invalid or sensitive context entries omitted",
                ("event_type", eventName),
                ("dropped", droppedContext));
        }
        if (EntityHasher.CanonicalAccount(request.AccountId ?? string.Empty).Length > 0)
        {
            entities.AccountHash = _hasher!.HashAccount(request.AccountId!);
        }
        if (EntityHasher.CanonicalDevice(request.DeviceId ?? string.Empty).Length > 0)
        {
            entities.DeviceHash = _hasher!.HashDevice(request.DeviceId!);
        }
        var signals = new SignalsBody { Ja4 = ValidJa4(request.Ja4), Attestation = ValidAttestation(request.Attestation) };

        return new EvaluateBody
        {
            EventId = EventId(request.EventId),
            EventType = eventName,
            OccurredAt = WireTime(request.OccurredAt ?? _clock()),
            Ip = ip,
            Entities = entities.IsEmpty ? null : entities,
            Attributes = attributes.IsEmpty ? null : attributes,
            Signals = signals.IsEmpty ? null : signals,
        };
    }

    private string? ResolveChannel(string eventName, EvaluateRequest request)
    {
        var raw = request.CustomChannel?.Trim();
        if (!string.IsNullOrEmpty(raw))
        {
            if (WireNames.ParseChannelSlug(raw) is { } slug)
            {
                return slug;
            }
            _log.Log(
                ArgusLogLevel.Warning,
                "argus: invalid CustomChannel omitted",
                ("event_type", eventName));
            return null;
        }
        return WireNames.Of(request.Channel);
    }

    /// <summary>
    /// Drops the whole verdict when its status is not defined, and only the provider when that is not
    /// defined.
    /// </summary>
    private static AttestationBody? ValidAttestation(ArgusAttestation? attestation)
    {
        if (attestation is null or { Status: AttestationStatus.None, Provider: null, VerifiedAt: null }
            || WireNames.Of(attestation.Status) is not { } status)
        {
            return null;
        }
        return new AttestationBody
        {
            Status = status,
            Provider = WireNames.Of(attestation.Provider),
            VerifiedAt = attestation.VerifiedAt is { } verifiedAt ? WireTime(verifiedAt) : null,
        };
    }

    /// <summary>
    /// Returns a fingerprint that matches <c>^[tq][0-9a-z]{9}_[0-9a-f]{12}_[0-9a-f]{12}$</c>, or null.
    /// </summary>
    private static string? ValidJa4(string? raw)
    {
        var ja4 = raw?.Trim();
        return ja4 is { Length: 36 }
            && ja4[0] is 't' or 'q'
            && ja4.Skip(1).Take(9).All(static c => Ascii.IsDigit(c) || c is >= 'a' and <= 'z')
            && ja4[10] == '_'
            && ja4.Skip(11).Take(12).All(Ascii.IsLowerHex)
            && ja4[23] == '_'
            && ja4.Skip(24).All(Ascii.IsLowerHex)
            ? ja4
            : null;
    }

    /// <summary>
    /// Returns the trimmed id as-is when Argus accepts it (at most 128 UTF-8 bytes, no control
    /// characters or lone surrogates), generates a random <c>evt_*</c> id when blank, or replaces an
    /// over-long or unsafe value with its unkeyed lowercase hex SHA-256 (64 characters) for wire
    /// safety. This replacement is for transport safety only, not PII protection: callers must never
    /// place personal data in <see cref="EvaluateRequest.EventId"/>.
    /// </summary>
    private static string EventId(string? raw)
    {
        var id = raw?.Trim();
        if (string.IsNullOrEmpty(id))
        {
            return "evt_" + Hex.Random(12);
        }
        return id!.Any(char.IsControl) || HasLoneSurrogate(id!) || Encoding.UTF8.GetByteCount(id) > MaxTokenBytes
            ? Hex.Sha256(id!)
            : id!;
    }

    /// <summary>
    /// Trims <paramref name="raw"/>, prepends <see cref="ArgusClientOptions.IdempotencyKeyPrefix"/>,
    /// and when the combined value exceeds 128 bytes or contains non-printable-ASCII characters,
    /// replaces it with <c>prefix + Hex.Sha256(prefix + trimmed)</c> (unkeyed lowercase hex SHA-256)
    /// for safe HTTP header transport so equal inputs still produce equal keys. This replacement is for
    /// header safety only, not PII protection: callers must never place personal data in
    /// <see cref="EvaluateRequest.IdempotencyKey"/>.
    /// </summary>
    private string? IdempotencyKey(string? raw)
    {
        var key = raw?.Trim();
        if (string.IsNullOrEmpty(key))
        {
            return null;
        }
        var prefix = _options.IdempotencyKeyPrefix;
        key = prefix + key;
        return key.Length > MaxTokenBytes || key.Any(static c => c is < ' ' or > '~') ? prefix + Hex.Sha256(key) : key;
    }

    private static bool HasLoneSurrogate(string text)
    {
        for (var i = 0; i < text.Length; i++)
        {
            if (char.IsSurrogatePair(text, i))
            {
                i++;
            }
            else if (char.IsSurrogate(text[i]))
            {
                return true;
            }
        }
        return false;
    }

    private static bool IsUuidV7(string id)
    {
        if (id.Length != 36)
        {
            return false;
        }
        for (var i = 0; i < id.Length; i++)
        {
            var valid = i switch
            {
                8 or 13 or 18 or 23 => id[i] == '-',
                14 => id[i] == '7',
                19 => id[i] is '8' or '9' or 'a' or 'b',
                _ => Ascii.IsLowerHex(id[i]),
            };
            if (!valid)
            {
                return false;
            }
        }
        return true;
    }

    /// <summary>Formats a time as RFC 3339 in UTC.</summary>
    private static string WireTime(DateTimeOffset time) =>
        time.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    private static ArgusException DisabledFailure(string operation) => new(operation, ArgusReasons.Disabled, "the client is disabled");

    private static ArgusException InvalidIp(string operation) => new(operation, ArgusReasons.InvalidIp, "not a valid IPv4 or IPv6 address");

    /// <summary>Checks what every call that throws needs, and returns the address for the wire.</summary>
    private string RequireIp(string operation, string ipAddress)
    {
        if (_options.Disabled)
        {
            throw DisabledFailure(operation);
        }
        ThrowIfDisposed();
        return IpAddresses.Canonicalize(ipAddress) ?? throw InvalidIp(operation);
    }

    private ArgusDecision SkipEvaluation(ArgusException failure)
    {
        _log.Log(
            ArgusLogLevel.Warning,
            "argus: evaluation failed open",
            ("op", failure.Operation),
            ("reason", failure.Reason),
            ("error", failure.Detail));
        return ArgusDecision.FailedOpen(failure);
    }

    private EventResult SkipEvent(ArgusException failure)
    {
        _log.Log(
            ArgusLogLevel.Warning,
            "argus: event not sent",
            ("op", failure.Operation),
            ("reason", failure.Reason),
            ("error", failure.Detail));
        return EventResult.Failed(failure, skipped: true);
    }

    /// <summary>Logs an exception nobody expected and converts it into a failure.</summary>
    private ArgusException Unexpected(string operation, Exception exception)
    {
        _log.LogUnexpected(operation, exception);
        return new ArgusException(
            operation,
            ArgusReasons.InternalError,
            "caught an unexpected " + exception.GetType().Name,
            innerException: _log.Redactor.Vet(exception));
    }

    private void ThrowIfDisposed()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            throw new ObjectDisposedException(nameof(ArgusClient));
        }
    }

    /// <summary>
    /// Pairs one route's circuit breaker with its process-local counter of consecutive 401, 403 and 404
    /// responses, so a stray rejection on one route never trips or resets another.
    /// </summary>
    private sealed class RouteBreaker
    {
        private readonly object _rejectionGate = new();
        private int _rejections;
        private DateTimeOffset _rejectionsExpires;

        public RouteBreaker(ICircuitBreaker breaker) => Breaker = breaker;

        public ICircuitBreaker Breaker { get; }

        public bool RecordRejection(bool isProbe, int threshold, DateTimeOffset now)
        {
            lock (_rejectionGate)
            {
                if (now >= _rejectionsExpires || _rejectionsExpires - now > StoreCircuitBreaker.FailureWindow)
                {
                    _rejections = 0;
                }
                _rejections++;
                _rejectionsExpires = now + StoreCircuitBreaker.FailureWindow;
                if (!isProbe && _rejections < threshold)
                {
                    return false;
                }
                _rejections = 0;
                _rejectionsExpires = default;
                return true;
            }
        }

        public void ClearRejections()
        {
            lock (_rejectionGate)
            {
                _rejections = 0;
                _rejectionsExpires = default;
            }
        }
    }
}
