using System;
using System.Collections.Generic;
using System.Globalization;
using Microsoft.Extensions.Options;

namespace Panoptid.Argus.DependencyInjection;

/// <summary>Reports a wrong configuration when the host starts.</summary>
/// <remarks>
/// Besides what <see cref="ArgusClientOptions.Validate"/> checks, it refuses time spans outside their
/// range, which the client itself would quietly clamp. In a configuration file such a value is almost
/// always a mistake: <c>"300"</c> is 300 days, not 300 ms.
/// </remarks>
internal sealed class ArgusClientOptionsValidator : IValidateOptions<ArgusClientOptions>
{
    /// <summary>The range of <see cref="ArgusClientOptions.BreakerOpenDuration"/>.</summary>
    internal static readonly TimeSpan MinBreakerOpenDuration = TimeSpan.FromSeconds(1);

    /// <summary>The range of <see cref="ArgusClientOptions.BreakerOpenDuration"/>.</summary>
    internal static readonly TimeSpan MaxBreakerOpenDuration = TimeSpan.FromHours(1);

    /// <summary>The range of <see cref="ArgusClientOptions.BreakerMaxRetryAfter"/>.</summary>
    internal static readonly TimeSpan MinBreakerMaxRetryAfter = TimeSpan.FromSeconds(1);

    /// <summary>The range of <see cref="ArgusClientOptions.BreakerMaxRetryAfter"/>.</summary>
    internal static readonly TimeSpan MaxBreakerMaxRetryAfter = TimeSpan.FromMinutes(5);

    public ValidateOptionsResult Validate(string? name, ArgusClientOptions options)
    {
        var failures = new List<string>();
        try
        {
            options.Validate();
        }
        catch (ArgusConfigurationException e)
        {
            failures.Add("PanoptID Argus: " + e.Message);
        }
        // A disabled client must not refuse to start because of a setting it will not use.
        if (!options.Disabled)
        {
            CheckRange(failures, nameof(ArgusClientOptions.ConnectTimeout), options.ConnectTimeout, ArgusClientOptions.MinTimeout, ArgusClientOptions.MaxTimeout);
            CheckRange(failures, nameof(ArgusClientOptions.EvaluateTimeout), options.EvaluateTimeout, ArgusClientOptions.MinTimeout, ArgusClientOptions.MaxTimeout);
            CheckRange(failures, nameof(ArgusClientOptions.EventsTimeout), options.EventsTimeout, ArgusClientOptions.MinTimeout, ArgusClientOptions.MaxTimeout);
            CheckRange(failures, nameof(ArgusClientOptions.NetIntelTimeout), options.NetIntelTimeout, ArgusClientOptions.MinTimeout, ArgusClientOptions.MaxTimeout);
            CheckRange(failures, nameof(ArgusClientOptions.BreakerOpenDuration), options.BreakerOpenDuration, MinBreakerOpenDuration, MaxBreakerOpenDuration);
            CheckRange(failures, nameof(ArgusClientOptions.BreakerMaxRetryAfter), options.BreakerMaxRetryAfter, MinBreakerMaxRetryAfter, MaxBreakerMaxRetryAfter);
        }
        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }

    /// <summary>
    /// Refuses a positive value outside the range. Zero and negative values keep meaning "the default".
    /// </summary>
    private static void CheckRange(List<string> failures, string name, TimeSpan value, TimeSpan min, TimeSpan max)
    {
        if (value > TimeSpan.Zero && (value < min || value > max))
        {
            failures.Add(string.Format(
                CultureInfo.InvariantCulture,
                "PanoptID Argus: {0} is {1}, outside the range {2} to {3}. In a configuration file write a time span as "
                + "hh:mm:ss.fff, for example \"00:00:00.500\" for 500 ms; a bare number such as \"300\" means days.",
                name,
                value,
                min,
                max));
        }
    }
}
