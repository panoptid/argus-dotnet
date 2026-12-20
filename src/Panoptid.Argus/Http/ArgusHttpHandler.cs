using System;
using System.Net.Http;
#if NET8_0_OR_GREATER
using System.Net;
using System.Net.Security;
using System.Security.Authentication;
#endif

namespace Panoptid.Argus;

/// <summary>Builds the HTTP handler the SDK is tuned for.</summary>
public static class ArgusHttpHandler
{
    /// <summary>
    /// Creates the primary handler the client uses by default: keep-alive, never following a redirect,
    /// without cookies. Use it as the innermost handler of your own <see cref="HttpClient"/>.
    /// </summary>
    /// <remarks>
    /// On .NET 8 and newer it is a <c>SocketsHttpHandler</c> that also applies
    /// <see cref="ArgusClientOptions.ConnectTimeout"/>, requires TLS 1.2, prefers HTTP/2 and detects dead
    /// connections. The <c>netstandard2.0</c> build returns an <see cref="HttpClientHandler"/> with the
    /// connection settings of the platform.
    /// </remarks>
    /// <param name="options">
    /// The options of the client. <see langword="null"/> means the defaults. Only the timeouts are read,
    /// with the defaults and bounds the client applies: <see cref="ArgusClientOptions.ConnectTimeout"/>
    /// never exceeds <see cref="ArgusClientOptions.EvaluateTimeout"/>, and nothing else is validated.
    /// </param>
    /// <returns>A new handler, which the caller disposes.</returns>
    public static HttpMessageHandler Create(ArgusClientOptions? options = null)
    {
#if NET8_0_OR_GREATER
        var connectTimeout = (options ?? new ArgusClientOptions()).Clamped().ConnectTimeout;
        return new SocketsHttpHandler
        {
            // Credentials must never follow a redirect to another host.
            AllowAutoRedirect = false,
            UseCookies = false,
            AutomaticDecompression = DecompressionMethods.None,
            MaxResponseHeadersLength = 64, // KiB
            // Covers DNS, TCP and TLS. A connection that is ready too late for the request that
            // started it joins the pool, so the next request finds a warm one.
            ConnectTimeout = connectTimeout,
            PooledConnectionIdleTimeout = TimeSpan.FromSeconds(90),
            // Picks up DNS changes.
            PooledConnectionLifetime = TimeSpan.FromMinutes(15),
            EnableMultipleHttp2Connections = true,
            // Without pings, a connection dropped silently by a NAT or a load balancer keeps swallowing
            // requests until the kernel gives up on it.
            KeepAlivePingPolicy = HttpKeepAlivePingPolicy.Always,
            KeepAlivePingDelay = TimeSpan.FromSeconds(10),
            KeepAlivePingTimeout = TimeSpan.FromSeconds(3),
            SslOptions = new SslClientAuthenticationOptions
            {
                EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
            },
        };
#else
        _ = options;
        return new HttpClientHandler
        {
            // Credentials must never follow a redirect to another host.
            AllowAutoRedirect = false,
            UseCookies = false,
            // .NET Framework allows only two connections per host outside of ASP.NET, and a call that
            // waits for a free one times out.
            MaxConnectionsPerServer = int.MaxValue,
        };
#endif
    }
}
