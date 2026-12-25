using System;
using System.Net.Http;

namespace Panoptid.Argus;

/// <summary>
/// Replaces collaborators of an <see cref="ArgusClient"/>. Every property that is
/// <see langword="null"/> keeps its default. All of them must be safe for concurrent use.
/// </summary>
public sealed class ArgusClientDependencies
{
    /// <summary>
    /// Sends the requests, for example one from <c>IHttpClientFactory</c>. The default is a
    /// keep-alive client of its own, built on <see cref="ArgusHttpHandler.Create"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Build its primary handler with <see cref="ArgusHttpHandler.Create"/>, or at least turn
    /// <c>AllowAutoRedirect</c> off. The answer to a redirected request is refused, but only the
    /// handler can prevent the redirect from being followed.
    /// </para>
    /// <para>
    /// The SDK applies its own timeouts. <see cref="HttpClient.Timeout"/> applies on top of them, and
    /// <see cref="HttpClient.BaseAddress"/> is ignored. The client is not disposed with the
    /// <see cref="ArgusClient"/>.
    /// </para>
    /// </remarks>
    public HttpClient? HttpClient { get; set; }

    /// <summary>
    /// Receives warnings and errors. The default writes to <see cref="System.Diagnostics.Trace"/>,
    /// which few applications read: set this property, or use the package
    /// <c>Panoptid.Argus.DependencyInjection</c>, which forwards to <c>ILogger</c>.
    /// </summary>
    public IArgusLogger? Logger { get; set; }

    /// <summary>
    /// Replaces the built-in per-route circuit breakers with a single breaker covering evaluations,
    /// outcome reports and <see cref="IArgusClient.GetNetIntelAsync"/>. To share the state of the
    /// built-in per-route breakers between processes, set <see cref="CircuitBreakerStore"/> instead.
    /// </summary>
    public ICircuitBreaker? CircuitBreaker { get; set; }

    /// <summary>
    /// Keeps the state of the built-in per-route circuit breakers, typically in a distributed cache
    /// such as Redis. The default is process memory, the right choice for a long-lived service.
    /// Ignored when <see cref="CircuitBreaker"/> is set.
    /// </summary>
    public ICircuitBreakerStore? CircuitBreakerStore { get; set; }

    /// <summary>
    /// Replaces <see cref="DefaultPhoneNormalizer"/>, for example with one backed by a full
    /// numbering-plan library.
    /// </summary>
    public IPhoneNormalizer? PhoneNormalizer { get; set; }

    /// <summary>
    /// Supplies the current time. Replace it to make event timestamps and circuit breaker behaviour
    /// deterministic in tests. The default is <see cref="DateTimeOffset.UtcNow"/>.
    /// </summary>
    public Func<DateTimeOffset>? Clock { get; set; }

    /// <summary>
    /// Overrides the per-operation timeout of <see cref="ResilientCircuitBreakerStore"/> in tests
    /// that verify shared-store behaviour rather than store-timeout fallback.
    /// </summary>
    internal TimeSpan? CircuitBreakerStoreTimeout { get; set; }
}
