using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Security.Authentication;
using System.Threading;
using System.Threading.Tasks;

namespace Panoptid.Argus.Doctor;

/// <summary>One measured request.</summary>
/// <param name="Connect">The time until a new connection was usable: DNS, TCP and TLS.</param>
/// <param name="Total">The time until the whole response was read.</param>
/// <param name="Protocol">The versions of HTTP and TLS.</param>
/// <param name="ClockSkew">How far the local clock is ahead of the server's, if the server tells.</param>
internal sealed record LatencySample(TimeSpan Connect, TimeSpan Total, string Protocol, TimeSpan? ClockSkew);

/// <summary>Measures requests over new and over pooled connections.</summary>
internal sealed class LatencyProbe
{
    private static readonly TimeSpan Pause = TimeSpan.FromMilliseconds(100);

    private readonly Uri _target;
    private readonly string _apiKey;
    private readonly Action<SocketsHttpHandler>? _configureHandler;

    public LatencyProbe(Uri target, string apiKey, Action<SocketsHttpHandler>? configureHandler)
    {
        _target = target;
        _apiKey = apiKey;
        _configureHandler = configureHandler;
    }

    /// <summary>Builds the handler the SDK uses, with a patient connect timeout.</summary>
    public static SocketsHttpHandler CreateHandler(Action<SocketsHttpHandler>? configure)
    {
        var handler = (SocketsHttpHandler)ArgusHttpHandler.Create(
            new ArgusClientOptions { ConnectTimeout = ArgusDoctor.ConnectTimeout, EvaluateTimeout = ArgusClientOptions.MaxTimeout });
        configure?.Invoke(handler);
        return handler;
    }

    /// <summary>
    /// Sends requests, each on a new connection when <paramref name="cold"/>, all on one connection
    /// otherwise.
    /// </summary>
    /// <returns>The answered requests and the last error.</returns>
    public async Task<(IReadOnlyList<LatencySample> Samples, Exception? LastError)> MeasureAsync(
        int count,
        bool cold,
        CancellationToken cancellationToken)
    {
        var samples = new List<LatencySample>(count);
        Exception? lastError = null;
        var connection = new Connection(_configureHandler);
        try
        {
            if (!cold)
            {
                (_, lastError) = await SendAsync(connection, cancellationToken); // opens the connection
            }
            for (var i = 0; i < count; i++)
            {
                if (cold && i > 0)
                {
                    connection.Dispose();
                    connection = new Connection(_configureHandler);
                }
                var (sample, error) = await SendAsync(connection, cancellationToken);
                if (sample is not null)
                {
                    samples.Add(sample);
                }
                else
                {
                    lastError = error;
                    if (samples.Count == 0 && i == 2)
                    {
                        break; // unreachable: do not wait for every timeout
                    }
                }
                await Task.Delay(Pause, cancellationToken);
            }
        }
        finally
        {
            connection.Dispose();
        }
        return (samples, lastError);
    }

    private async Task<(LatencySample? Sample, Exception? Error)> SendAsync(Connection connection, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, _target)
        {
            Version = HttpVersion.Version20,
            VersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
        };
        if (_apiKey.Length > 0)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _apiKey);
        }
        request.Headers.TryAddWithoutValidation("User-Agent", "argus-doctor/" + ArgusSdk.Version);

        var startedAt = DateTimeOffset.UtcNow;
        connection.Start();
        try
        {
            using var response = await connection.Client.SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken);
            var total = connection.Elapsed;
            var protocol = $"HTTP/{response.Version}" + connection.Tls switch
            {
                SslProtocols.None => string.Empty,
                SslProtocols.Tls12 => " and TLS 1.2",
                SslProtocols.Tls13 => " and TLS 1.3",
                var other => $" and {other}",
            };
            // The Date header has a resolution of one second, hence the half second.
            TimeSpan? skew = response.Headers.Date is { } date
                ? startedAt + (total / 2) - (date + TimeSpan.FromMilliseconds(500))
                : null;
            return (new LatencySample(connection.ConnectTime, total, protocol, skew), null);
        }
        catch (Exception e) when (!cancellationToken.IsCancellationRequested)
        {
            return (null, e);
        }
    }

    /// <summary>An HTTP client with a pool of its own.</summary>
    private sealed class Connection : IDisposable
    {
        private long _started;

        public Connection(Action<SocketsHttpHandler>? configure)
        {
            var handler = CreateHandler(configure);
            // Called when a new connection is ready, after the TLS handshake.
            handler.PlaintextStreamFilter = (context, _) =>
            {
                ConnectTime = Elapsed;
                Tls = context.PlaintextStream is SslStream ssl ? ssl.SslProtocol : SslProtocols.None;
                return ValueTask.FromResult(context.PlaintextStream);
            };
            Client = new HttpClient(handler)
            {
                Timeout = ArgusClientOptions.MaxTimeout,
                MaxResponseContentBufferSize = ArgusTransport.MaxResponseBytes,
            };
        }

        public HttpClient Client { get; }

        public TimeSpan ConnectTime { get; private set; }

        public SslProtocols Tls { get; private set; }

        public TimeSpan Elapsed => Stopwatch.GetElapsedTime(_started);

        public void Start() => _started = Stopwatch.GetTimestamp();

        public void Dispose() => Client.Dispose();
    }
}
