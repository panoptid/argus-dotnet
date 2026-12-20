namespace Panoptid.Argus;

/// <summary>
/// Stable, machine-readable causes reported by <see cref="ArgusDecision.FailOpenReason"/>,
/// <see cref="EventResult.Reason"/> and <see cref="ArgusException.Reason"/>. They are suitable as
/// a metric label. An HTTP status without a constant of its own is reported as
/// <c>http_&lt;status&gt;</c>, for example <c>http_503</c>.
/// </summary>
public static class ArgusReasons
{
    /// <summary>The client was built with <see cref="ArgusClientOptions.Disabled"/>.</summary>
    public const string Disabled = "disabled";

    /// <summary>The IP address is missing or malformed, or has an IPv6 zone.</summary>
    public const string InvalidIp = "invalid_ip";

    /// <summary>Argus does not define the event type.</summary>
    public const string InvalidEventType = "invalid_event_type";

    /// <summary>There is no decision id, which is normal after a fail-open decision.</summary>
    public const string MissingDecisionId = "missing_decision_id";

    /// <summary>The decision id is not a UUID version 7.</summary>
    public const string InvalidDecisionId = "invalid_decision_id";

    /// <summary>No request was made: the circuit breaker is open.</summary>
    public const string BreakerOpen = "breaker_open";

    /// <summary>
    /// The caller's cancellation token ended the call before Argus had a fair chance to answer. It
    /// does not count against Argus.
    /// </summary>
    public const string Canceled = "canceled";

    /// <summary>A timeout, or a DNS, TCP, TLS or protocol error.</summary>
    public const string TransportError = "transport_error";

    /// <summary>Argus answered 429.</summary>
    public const string RateLimited = "rate_limited";

    /// <summary>The response does not follow the API contract.</summary>
    public const string InvalidResponse = "invalid_response";

    /// <summary>An unexpected exception was caught, usually from a custom collaborator.</summary>
    public const string InternalError = "internal_error";
}
