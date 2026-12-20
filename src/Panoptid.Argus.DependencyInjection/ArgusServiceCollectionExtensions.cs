using System;
using System.Net.Http;
using System.Threading;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Panoptid.Argus;
using Panoptid.Argus.DependencyInjection;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Registers <see cref="IArgusClient"/> with a service collection.</summary>
public static class ArgusServiceCollectionExtensions
{
    /// <summary>The name of the <see cref="HttpClient"/> the Argus client uses.</summary>
    public const string HttpClientName = "Panoptid.Argus";

    /// <summary>
    /// Registers <see cref="IArgusClient"/> as a singleton on top of <c>IHttpClientFactory</c>. Set the
    /// options with <c>services.Configure&lt;ArgusClientOptions&gt;(...)</c> or
    /// <c>services.AddOptions&lt;ArgusClientOptions&gt;().BindConfiguration("Argus")</c>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The options are validated and the client is built when the host starts, so that a mistake stops
    /// the start rather than the first request. Besides the checks of
    /// <see cref="ArgusClientOptions.Validate"/>, a time span outside its range is refused, where the
    /// client alone would clamp it: <c>"300"</c> in a configuration file means 300 days.
    /// </para>
    /// <para>
    /// <c>ILogger</c> receives the log records. An <see cref="ICircuitBreaker"/>,
    /// <see cref="ICircuitBreakerStore"/> or <see cref="IPhoneNormalizer"/> in the container replaces the
    /// built-in one.
    /// </para>
    /// <para>
    /// The loggers of <c>IHttpClientFactory</c> are removed, because they write the request URL, and with
    /// it the IP address of an end user.
    /// </para>
    /// </remarks>
    /// <param name="services">The service collection.</param>
    /// <returns>
    /// A builder to add message handlers or to replace the primary one. Keep redirects turned off if you
    /// do; <see cref="ArgusHttpHandler.Create"/> builds a suitable handler.
    /// </returns>
    public static IHttpClientBuilder AddArgusClient(this IServiceCollection services)
    {
        if (services is null)
        {
            throw new ArgumentNullException(nameof(services));
        }

        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<ArgusClientOptions>, ArgusClientOptionsValidator>());
        services.AddOptions<ArgusClientOptions>().ValidateOnStart();
        services.TryAddSingleton<IArgusClient>(CreateClient);
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, ArgusStartupCheck>());

        return services
            .AddHttpClient(HttpClientName)
            // The SDK applies its own timeouts.
            .ConfigureHttpClient(static http => http.Timeout = Timeout.InfiniteTimeSpan)
            .ConfigurePrimaryHttpMessageHandler(static provider =>
                ArgusHttpHandler.Create(provider.GetRequiredService<IOptions<ArgusClientOptions>>().Value))
            // A new handler would mean new connections, and a cold connection costs several round trips.
            // On .NET 8 and newer the primary handler picks up DNS changes by itself; see the README for
            // .NET Framework.
            .SetHandlerLifetime(Timeout.InfiniteTimeSpan)
            .RemoveAllLoggers()
            // In case somebody adds loggers again.
            .RedactLoggedHeaders(static header =>
                string.Equals(header, "Authorization", StringComparison.OrdinalIgnoreCase)
                || string.Equals(header, "Idempotency-Key", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Registers <see cref="IArgusClient"/> as a singleton on top of <c>IHttpClientFactory</c> and sets its
    /// options.
    /// </summary>
    /// <remarks>See <see cref="AddArgusClient(IServiceCollection)"/>.</remarks>
    /// <param name="services">The service collection.</param>
    /// <param name="configure">
    /// Sets the options, for example <c>o => configuration.GetSection("Argus").Bind(o)</c>.
    /// </param>
    /// <returns>A builder to add message handlers or to replace the primary one.</returns>
    public static IHttpClientBuilder AddArgusClient(this IServiceCollection services, Action<ArgusClientOptions> configure)
    {
        if (services is null)
        {
            throw new ArgumentNullException(nameof(services));
        }
        if (configure is null)
        {
            throw new ArgumentNullException(nameof(configure));
        }
        services.Configure(configure);
        return services.AddArgusClient();
    }

    /// <summary>
    /// Shares the state of the circuit breaker between processes through the registered
    /// <see cref="IDistributedCache"/>. Useful for many short-lived processes; the default, process memory,
    /// is the right choice for a long-lived service.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <see cref="IDistributedCache"/> has no atomic increment, so processes that fail at the same moment
    /// may be counted as one. The breaker then opens a little later, never too early. For exact counting
    /// implement <see cref="ICircuitBreakerStore"/> on your cache client.
    /// </para>
    /// <para>
    /// The cache must be registered too: without one the host does not start. While the cache fails,
    /// each process keeps the state in its own memory for a few seconds at a time.
    /// </para>
    /// </remarks>
    /// <param name="services">The service collection.</param>
    /// <returns>The same service collection.</returns>
    public static IServiceCollection AddArgusDistributedCircuitBreaker(this IServiceCollection services)
    {
        if (services is null)
        {
            throw new ArgumentNullException(nameof(services));
        }
        services.TryAddSingleton<ICircuitBreakerStore>(static provider =>
            new DistributedCacheCircuitBreakerStore(provider.GetService<IDistributedCache>()
                ?? throw new InvalidOperationException(
                    "PanoptID Argus: AddArgusDistributedCircuitBreaker() needs an IDistributedCache; register one, "
                    + "for example with AddStackExchangeRedisCache(), or remove the call to keep the breaker in process memory.")));
        return services;
    }

    private static ArgusClient CreateClient(IServiceProvider provider) => new(
        provider.GetRequiredService<IOptions<ArgusClientOptions>>().Value,
        new ArgusClientDependencies
        {
            HttpClient = provider.GetRequiredService<IHttpClientFactory>().CreateClient(HttpClientName),
            Logger = provider.GetService<ILoggerFactory>() is { } factory
                ? new LoggerAdapter(factory.CreateLogger(HttpClientName))
                : null,
            CircuitBreaker = provider.GetService<ICircuitBreaker>(),
            CircuitBreakerStore = provider.GetService<ICircuitBreakerStore>(),
            PhoneNormalizer = provider.GetService<IPhoneNormalizer>(),
        });
}
