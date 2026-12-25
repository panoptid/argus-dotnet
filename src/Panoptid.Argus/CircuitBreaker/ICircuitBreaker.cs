using System;
using System.Threading;
using System.Threading.Tasks;

namespace Panoptid.Argus;

/// <summary>
/// Decides whether a call may go out, so that an outage costs a handful of timeouts instead of one for
/// every user. The built-in implementation isolates evaluations, outcome reports and
/// <see cref="IArgusClient.GetNetIntelAsync"/> behind separate per-route breakers; a custom
/// <see cref="ICircuitBreaker"/> covers all three.
/// </summary>
/// <remarks>
/// <para>
/// The built-in breaker is the right choice for most applications. To share its state between
/// processes, implement <see cref="ICircuitBreakerStore"/> instead of this interface.
/// </para>
/// <para>
/// Implementations must be safe for concurrent use and fast: the time <see cref="AcquireAsync"/> takes
/// adds to the call. An exception thrown here never affects the caller; a breaker that fails counts as
/// closed.
/// </para>
/// </remarks>
public interface ICircuitBreaker
{
    /// <summary>Asks whether a call may go out.</summary>
    /// <param name="cancellationToken">The token of the call.</param>
    /// <returns>The answer. An allowed call is always followed by one <see cref="ReportAsync"/>.</returns>
    ValueTask<CircuitBreakerPermit> AcquireAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Records how an allowed call ended. There is no cancellation token on purpose: a timeout must be
    /// recorded after the call has been canceled.
    /// </summary>
    /// <param name="permit">The permit of the call.</param>
    /// <param name="outcome">How it ended.</param>
    /// <returns>
    /// A task that ends when the outcome is recorded. The client does not wait for it before it returns
    /// the result of the call; <see cref="IArgusClient.FlushAsync"/> and <c>DisposeAsync</c> do.
    /// </returns>
    ValueTask ReportAsync(CircuitBreakerPermit permit, CircuitBreakerOutcome outcome);
}

/// <summary>The answer of an <see cref="ICircuitBreaker"/> to one call.</summary>
public readonly struct CircuitBreakerPermit : IEquatable<CircuitBreakerPermit>
{
    private CircuitBreakerPermit(bool isAllowed, bool isProbe)
    {
        IsAllowed = isAllowed;
        IsProbe = isProbe;
    }

    /// <summary>The call must not go out.</summary>
    public static CircuitBreakerPermit Denied => default;

    /// <summary>The call may go out.</summary>
    public static CircuitBreakerPermit Allowed => new(true, false);

    /// <summary>The call may go out and tests whether the endpoint has recovered.</summary>
    public static CircuitBreakerPermit Probe => new(true, true);

    /// <summary>The call may go out.</summary>
    public bool IsAllowed { get; }

    /// <summary>The call tests whether the endpoint has recovered.</summary>
    public bool IsProbe { get; }

    /// <summary>Compares two permits.</summary>
    /// <param name="left">A permit.</param>
    /// <param name="right">Another permit.</param>
    /// <returns><see langword="true"/> when they are equal.</returns>
    public static bool operator ==(CircuitBreakerPermit left, CircuitBreakerPermit right) => left.Equals(right);

    /// <summary>Compares two permits.</summary>
    /// <param name="left">A permit.</param>
    /// <param name="right">Another permit.</param>
    /// <returns><see langword="true"/> when they are different.</returns>
    public static bool operator !=(CircuitBreakerPermit left, CircuitBreakerPermit right) => !left.Equals(right);

    /// <inheritdoc/>
    public bool Equals(CircuitBreakerPermit other) => IsAllowed == other.IsAllowed && IsProbe == other.IsProbe;

    /// <inheritdoc/>
    public override bool Equals(object? obj) => obj is CircuitBreakerPermit other && Equals(other);

    /// <inheritdoc/>
    public override int GetHashCode() => (IsAllowed ? 1 : 0) | (IsProbe ? 2 : 0);

    /// <inheritdoc/>
    public override string ToString() => !IsAllowed ? "Denied" : IsProbe ? "Probe" : "Allowed";
}

/// <summary>What a finished call says about the endpoint.</summary>
public enum CircuitBreakerOutcomeKind
{
    /// <summary>
    /// Nothing: the caller gave up before the endpoint had a fair chance to answer.
    /// </summary>
    Abandoned,

    /// <summary>The endpoint is healthy, even if it refused this particular request.</summary>
    Success,

    /// <summary>A transport error, a 5xx response or an answer that is not from Argus.</summary>
    Failure,

    /// <summary>
    /// The breaker must open at once for <see cref="CircuitBreakerOutcome.OpenFor"/>: repeated
    /// authentication or endpoint rejections reached
    /// <see cref="ArgusClientOptions.BreakerMisconfigurationThreshold"/>, or the rate limit was exceeded.
    /// </summary>
    Trip,
}

/// <summary>How an allowed call ended.</summary>
public readonly struct CircuitBreakerOutcome : IEquatable<CircuitBreakerOutcome>
{
    private CircuitBreakerOutcome(CircuitBreakerOutcomeKind kind, TimeSpan openFor)
    {
        Kind = kind;
        OpenFor = openFor;
    }

    /// <summary>See <see cref="CircuitBreakerOutcomeKind.Abandoned"/>.</summary>
    public static CircuitBreakerOutcome Abandoned => default;

    /// <summary>See <see cref="CircuitBreakerOutcomeKind.Success"/>.</summary>
    public static CircuitBreakerOutcome Success => new(CircuitBreakerOutcomeKind.Success, TimeSpan.Zero);

    /// <summary>See <see cref="CircuitBreakerOutcomeKind.Failure"/>.</summary>
    public static CircuitBreakerOutcome Failure => new(CircuitBreakerOutcomeKind.Failure, TimeSpan.Zero);

    /// <summary>What the call says about the endpoint.</summary>
    public CircuitBreakerOutcomeKind Kind { get; }

    /// <summary>
    /// How long to stay open, for <see cref="CircuitBreakerOutcomeKind.Trip"/> only.
    /// </summary>
    public TimeSpan OpenFor { get; }

    /// <summary>Compares two outcomes.</summary>
    /// <param name="left">An outcome.</param>
    /// <param name="right">Another outcome.</param>
    /// <returns><see langword="true"/> when they are equal.</returns>
    public static bool operator ==(CircuitBreakerOutcome left, CircuitBreakerOutcome right) => left.Equals(right);

    /// <summary>Compares two outcomes.</summary>
    /// <param name="left">An outcome.</param>
    /// <param name="right">Another outcome.</param>
    /// <returns><see langword="true"/> when they are different.</returns>
    public static bool operator !=(CircuitBreakerOutcome left, CircuitBreakerOutcome right) => !left.Equals(right);

    /// <summary>See <see cref="CircuitBreakerOutcomeKind.Trip"/>.</summary>
    /// <param name="openFor">How long to stay open.</param>
    /// <returns>The outcome.</returns>
    public static CircuitBreakerOutcome Trip(TimeSpan openFor) => new(CircuitBreakerOutcomeKind.Trip, openFor);

    /// <inheritdoc/>
    public bool Equals(CircuitBreakerOutcome other) => Kind == other.Kind && OpenFor == other.OpenFor;

    /// <inheritdoc/>
    public override bool Equals(object? obj) => obj is CircuitBreakerOutcome other && Equals(other);

    /// <inheritdoc/>
    public override int GetHashCode() => OpenFor.GetHashCode() ^ (int)Kind;

    /// <inheritdoc/>
    public override string ToString() => Kind == CircuitBreakerOutcomeKind.Trip ? $"Trip({OpenFor})" : Kind.ToString();
}
