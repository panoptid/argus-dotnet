using System;
using System.Threading;
using System.Threading.Tasks;

namespace Panoptid.Argus;

/// <summary>
/// Keeps the state of the built-in per-route circuit breakers. Implement it on top of a distributed
/// cache (such as Redis) to share breaker state between processes. The client uses one key per
/// endpoint, API key and route (<c>evaluate</c>, <c>events</c> and <c>netintel</c>).
/// </summary>
/// <remarks>
/// <para>
/// Implementations must be safe for concurrent use. Each operation may take 50 ms from its start, or a
/// quarter of the shortest call timeout when that is shorter; after that the SDK goes on without it,
/// even if the operation ignores its token or blocks its thread. An operation that fails never affects
/// the caller.
/// </para>
/// <para>
/// After a failure or a timeout the SDK leaves the store alone for 5 seconds, then tries one operation
/// again. Meanwhile the breaker keeps its state in process memory, so that it still opens when Argus
/// fails together with the store, and goes on counting what it learned meanwhile once the store answers
/// again.
/// </para>
/// </remarks>
public interface ICircuitBreakerStore
{
    /// <summary>Returns the state stored under a key.</summary>
    /// <param name="key">
    /// Identifies the endpoint, the API key and the route, without revealing the API key.
    /// </param>
    /// <param name="cancellationToken">Canceled after 50 ms at most.</param>
    /// <returns>The state, or the default value when there is none.</returns>
    ValueTask<CircuitBreakerState> LoadAsync(string key, CancellationToken cancellationToken);

    /// <summary>
    /// Adds one to <see cref="CircuitBreakerState.Failures"/>, atomically if possible, and keeps the
    /// state for at least <paramref name="timeToLive"/>.
    /// </summary>
    /// <param name="key">Identifies the endpoint, the API key and the route.</param>
    /// <param name="timeToLive">How long to remember the count.</param>
    /// <param name="cancellationToken">Canceled after 50 ms at most.</param>
    /// <returns>The new count.</returns>
    ValueTask<int> AddFailureAsync(string key, TimeSpan timeToLive, CancellationToken cancellationToken);

    /// <summary>
    /// Sets <see cref="CircuitBreakerState.Failures"/> to zero and leaves
    /// <see cref="CircuitBreakerState.OpenUntil"/> unchanged.
    /// </summary>
    /// <param name="key">Identifies the endpoint, the API key and the route.</param>
    /// <param name="cancellationToken">Canceled after 50 ms at most.</param>
    /// <returns>A task that ends with the operation.</returns>
    ValueTask ClearFailuresAsync(string key, CancellationToken cancellationToken);

    /// <summary>
    /// Stores a state and keeps it for at least <paramref name="timeToLive"/>. A stored
    /// <see cref="CircuitBreakerState.OpenUntil"/> that is later must win, so that a short open period
    /// never cuts a longer one short.
    /// </summary>
    /// <param name="key">Identifies the endpoint, the API key and the route.</param>
    /// <param name="state">The new state.</param>
    /// <param name="timeToLive">How long to remember it.</param>
    /// <param name="cancellationToken">Canceled after 50 ms at most.</param>
    /// <returns>A task that ends with the operation.</returns>
    ValueTask OpenAsync(string key, CircuitBreakerState state, TimeSpan timeToLive, CancellationToken cancellationToken);
}

/// <summary>What an <see cref="ICircuitBreakerStore"/> keeps for one key.</summary>
public readonly struct CircuitBreakerState : IEquatable<CircuitBreakerState>
{
    /// <summary>Creates a state.</summary>
    /// <param name="failures">The number of consecutive failures.</param>
    /// <param name="openUntil">The end of the current or the last open period.</param>
    public CircuitBreakerState(int failures, DateTimeOffset openUntil)
    {
        Failures = failures;
        OpenUntil = openUntil;
    }

    /// <summary>The number of consecutive failures.</summary>
    public int Failures { get; }

    /// <summary>
    /// The end of the current or the last open period. It is the default value when the breaker never
    /// opened.
    /// </summary>
    public DateTimeOffset OpenUntil { get; }

    /// <summary>Compares two states.</summary>
    /// <param name="left">A state.</param>
    /// <param name="right">Another state.</param>
    /// <returns><see langword="true"/> when they are equal.</returns>
    public static bool operator ==(CircuitBreakerState left, CircuitBreakerState right) => left.Equals(right);

    /// <summary>Compares two states.</summary>
    /// <param name="left">A state.</param>
    /// <param name="right">Another state.</param>
    /// <returns><see langword="true"/> when they are different.</returns>
    public static bool operator !=(CircuitBreakerState left, CircuitBreakerState right) => !left.Equals(right);

    /// <inheritdoc/>
    public bool Equals(CircuitBreakerState other) => Failures == other.Failures && OpenUntil == other.OpenUntil;

    /// <inheritdoc/>
    public override bool Equals(object? obj) => obj is CircuitBreakerState other && Equals(other);

    /// <inheritdoc/>
    public override int GetHashCode() => OpenUntil.GetHashCode() ^ Failures;
}
