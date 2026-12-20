using System;

namespace Panoptid.Argus;

/// <summary>The answer to a health check.</summary>
public sealed class ArgusHealth
{
    /// <summary>The endpoint is reachable and ready.</summary>
    public bool IsHealthy { get; set; }

    /// <summary>The HTTP status, or <see langword="null"/> when there was no response.</summary>
    public int? StatusCode { get; set; }

    /// <summary>How long the check took.</summary>
    public TimeSpan Duration { get; set; }

    /// <summary>
    /// The cause when the endpoint is not healthy, one of <see cref="ArgusReasons"/>.
    /// </summary>
    public string? Reason { get; set; }

    /// <summary>The detailed cause when the endpoint is not healthy.</summary>
    public ArgusException? Error { get; set; }

    /// <summary>Describes the result.</summary>
    /// <returns>The main properties.</returns>
    public override string ToString() =>
        $"ArgusHealth {{ IsHealthy = {IsHealthy}, StatusCode = {StatusCode}, Reason = {Reason} }}";
}
