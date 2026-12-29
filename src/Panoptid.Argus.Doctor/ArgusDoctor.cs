using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Panoptid.Argus.Doctor;

/// <summary>
/// Answers the questions that otherwise surface in production as silent fail-open: can this host reach
/// Argus, how long do cold and keep-alive requests take from here and which timeouts follow, is the API
/// key accepted, does hashing produce the documented values, and is the clock close enough to the
/// server's.
/// </summary>
internal sealed class ArgusDoctor
{
    internal static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(5);

    /// <summary>Argus rejects evaluations from a clock that is further off.</summary>
    private static readonly TimeSpan MaxClockSkew = TimeSpan.FromMinutes(5);

    private static readonly TimeSpan WarnClockSkew = TimeSpan.FromMinutes(2);

    private readonly DoctorOptions _options;
    private readonly Redactor _redactor;

    public ArgusDoctor(DoctorOptions options)
    {
        _options = options;
        _redactor = new Redactor(options.ApiKey.Trim(), options.HmacSecret);
    }

    public async Task<DoctorReport> RunAsync(CancellationToken cancellationToken)
    {
        // A rejected URL may contain credentials: it is not repeated.
        var report = new DoctorReport { BaseUrl = "(invalid)" };
        report.Add("runtime", CheckStatus.Ok, $"{RuntimeInformation.FrameworkDescription} on {RuntimeInformation.RuntimeIdentifier}");
        CheckHashing(report);
        CheckSecret(report);

        ArgusClient client;
        try
        {
            client = CreateClient();
        }
        catch (ArgusConfigurationException e)
        {
            report.Add("config", CheckStatus.Fail, e.Message);
            if (_options.NoNetwork)
            {
                report.Add("network", CheckStatus.Info, "Network checks skipped (--no-network).");
            }
            return report;
        }
        await using (client)
        {
            var endpointUrl = client.EffectiveOptions.BaseUrl;
            report.BaseUrl = _redactor.Redact(endpointUrl);
            report.Add("config", CheckStatus.Ok, "The endpoint URL is acceptable.");
            if (_options.NoNetwork)
            {
                report.Add("network", CheckStatus.Info, "Network checks skipped (--no-network).");
                return report;
            }
            if (await CheckHealthAsync(report, client, cancellationToken))
            {
                await CheckLatencyAsync(report, client, endpointUrl, cancellationToken);
            }
        }
        return report;
    }

    /// <summary>Derives timeouts from 95th percentiles.</summary>
    /// <remarks>
    /// Half as much again for setting up a connection and for a pooled request, and enough for a whole
    /// cold request, so that the calls that replace a pooled connection do not fail open. Values are
    /// rounded up to 50 ms and never fall below the defaults of the SDK.
    /// </remarks>
    internal static Recommendation Recommend(Latency latency)
    {
        static long Bounded(params double[] candidates) =>
            (long)Math.Min(Math.Ceiling(candidates.Max() / 50) * 50, ArgusClientOptions.MaxTimeout.TotalMilliseconds);

        var connect = Bounded(ArgusClientOptions.DefaultConnectTimeout.TotalMilliseconds, 1.5 * latency.ColdConnectP95);
        var evaluate = Bounded(
            ArgusClientOptions.DefaultEvaluateTimeout.TotalMilliseconds,
            connect,
            1.5 * latency.KeepAliveP95,
            1.2 * latency.ColdTotalP95);
        var events = Bounded(ArgusClientOptions.DefaultEventsTimeout.TotalMilliseconds, 2.0 * evaluate);
        return new Recommendation(connect, evaluate, events);
    }

    /// <summary>Returns the nearest-rank percentile.</summary>
    internal static TimeSpan Percentile(IEnumerable<TimeSpan> values, double percent)
    {
        var sorted = values.Order().ToArray();
        if (sorted.Length == 0)
        {
            return TimeSpan.Zero;
        }
        var rank = (int)Math.Ceiling(percent / 100 * sorted.Length);
        return sorted[Math.Clamp(rank, 1, sorted.Length) - 1];
    }

    internal static (string Status, string Message) AssessClock(TimeSpan skew)
    {
        var text = string.Create(
            CultureInfo.InvariantCulture,
            $"This host is {Math.Round(skew.Duration().TotalSeconds)} s {(skew < TimeSpan.Zero ? "behind" : "ahead of")} the Argus clock; the limit is 300 s.");
        if (skew.Duration() > MaxClockSkew)
        {
            return (CheckStatus.Fail, text + " Every evaluation will be rejected (422) and fail open. Synchronize the clock (NTP).");
        }
        return skew.Duration() > WarnClockSkew
            ? (CheckStatus.Warn, text + " Synchronize the clock (NTP) before it drifts further.")
            : (CheckStatus.Ok, text);
    }

    /// <summary>Verifies the published test vectors.</summary>
    private static void CheckHashing(DoctorReport report)
    {
        var hasher = new EntityHasher("argus-example-hmac-secret-change-me", "v1");
        var vectors = new (string Kind, string Actual, string Expected)[]
        {
            ("phone", hasher.HashPhone("+12025550100"), "v1:06bf8ce17689765d9dde5877a7900c0b3206b4eec711bcad1ed93447e68e0ac5"),
            ("account", hasher.HashAccount("user_42@example.com"), "v1:cd271772dee1fafb508a3abb967eae72dd6d4171d15cb573327a8a9849e5280a"),
            ("device", hasher.HashDevice("dev-9f8e7d6c"), "v1:7dec0f52d9b95fb4ad69a735d617dea3776e6d5cb8b82d688014668d2cc80649"),
        };
        foreach (var (kind, actual, expected) in vectors)
        {
            if (!string.Equals(actual, expected, StringComparison.Ordinal))
            {
                report.Add("hmac", CheckStatus.Fail, $"The {kind} test vector does not match the specification: hashing is broken on this host.");
                return;
            }
        }
        report.Add("hmac", CheckStatus.Ok, "All three HMAC-SHA256 test vectors match the specification.");
    }

    private static long Milliseconds(TimeSpan value) => (long)Math.Ceiling(value.TotalMilliseconds);

    private static bool IsHttps(string baseUrl) => baseUrl.StartsWith("https://", StringComparison.Ordinal);

    /// <summary>Builds a client the way an application does, with patient timeouts.</summary>
    private ArgusClient CreateClient()
    {
        var options = new ArgusClientOptions
        {
            BaseUrl = _options.BaseUrl,
            ApiKey = _options.ApiKey.Trim().Length == 0 ? "none" : _options.ApiKey,
            HmacSecret = "not-used-by-read-only-calls",
            ConnectTimeout = ConnectTimeout,
            EvaluateTimeout = ArgusClientOptions.MaxTimeout,
            NetIntelTimeout = ArgusClientOptions.MaxTimeout,
        };
        options.Validate();
        return new ArgusClient(options, new ArgusClientDependencies
        {
            HttpClient = new HttpClient(LatencyProbe.CreateHandler(_options.ConfigureHandler)) { Timeout = Timeout.InfiniteTimeSpan },
            Logger = new SilentLogger(),
        });
    }

    private void CheckSecret(DoctorReport report)
    {
        var secret = _options.HmacSecret;
        var length = Encoding.UTF8.GetByteCount(secret);
        if (length == 0)
        {
            report.Add("hmac-secret", CheckStatus.Info, "ARGUS_HMAC_SECRET is not set: secret not checked.");
        }
        else if (secret.Trim().Length != secret.Length)
        {
            report.Add(
                "hmac-secret",
                CheckStatus.Warn,
                "ARGUS_HMAC_SECRET starts or ends with whitespace, which is part of the secret and easily lost when copying it.");
        }
        else if (length < 32)
        {
            report.Add(
                "hmac-secret",
                CheckStatus.Warn,
                $"ARGUS_HMAC_SECRET has only {length} bytes. Use at least 32 random bytes: openssl rand -hex 32");
        }
        else
        {
            report.Add("hmac-secret", CheckStatus.Ok, $"ARGUS_HMAC_SECRET is set ({length} bytes).");
        }
    }

    /// <summary>Returns false when there is no point in going on.</summary>
    private async Task<bool> CheckHealthAsync(DoctorReport report, ArgusClient client, CancellationToken cancellationToken)
    {
        var health = await client.HealthCheckAsync(cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (health.IsHealthy)
        {
            report.Add("health", CheckStatus.Ok, $"/healthz answered 200 in {Milliseconds(health.Duration)} ms.");
            return true;
        }
        if (health.StatusCode is null)
        {
            var detail = _redactor.Redact(health.Error?.Detail ?? string.Empty);
            report.Add("health", CheckStatus.Fail, $"No answer from {report.BaseUrl}: {detail}");
            return false;
        }
        if (health.StatusCode == 503)
        {
            report.Add("health", CheckStatus.Fail, "/healthz answered 503: Argus is running but not ready.");
            return true;
        }
        // Some gateways forward the API routes only.
        report.Add(
            "health",
            CheckStatus.Warn,
            $"/healthz gave no usable answer (HTTP {health.StatusCode}). That is harmless if a gateway forwards only the API routes.");
        return true;
    }

    private async Task CheckLatencyAsync(DoctorReport report, ArgusClient client, string endpointUrl, CancellationToken cancellationToken)
    {
        var probe = new LatencyProbe(new Uri(endpointUrl + "/v1/netintel/" + _options.ProbeIp), _options.ApiKey.Trim(), _options.ConfigureHandler);
        var (cold, error) = await probe.MeasureAsync(_options.Samples, cold: true, cancellationToken);
        IReadOnlyList<LatencySample> warm = Array.Empty<LatencySample>();
        if (cold.Count > 0)
        {
            (warm, var warmError) = await probe.MeasureAsync(_options.Samples, cold: false, cancellationToken);
            error = warmError ?? error;
        }
        var lastError = error is null ? "unknown" : _redactor.Redact(error.InnerException?.Message ?? error.Message);
        if (cold.Count == 0 || warm.Count == 0)
        {
            report.Add("network", CheckStatus.Fail, $"No usable answer from {report.BaseUrl}: {lastError}");
            return;
        }

        var answered = cold.Count + warm.Count;
        var sent = 2 * _options.Samples;
        report.Add(
            "network",
            answered < sent ? CheckStatus.Warn : CheckStatus.Ok,
            answered < sent
                ? $"{answered} of {sent} requests were answered; last error: {lastError}"
                : $"{answered} of {sent} requests were answered over {warm[0].Protocol}.");
        if (!IsHttps(endpointUrl))
        {
            report.Add("tls", CheckStatus.Info, "The endpoint is a loopback address without TLS: latencies are lower than over HTTPS.");
        }

        var connects = cold.Select(sample => sample.Connect).ToArray();
        var totals = cold.Select(sample => sample.Total).ToArray();
        var reused = warm.Select(sample => sample.Total).ToArray();
        var latency = new Latency(
            Milliseconds(Percentile(connects, 95)), Milliseconds(Percentile(totals, 95)), Milliseconds(Percentile(reused, 95)));
        report.Latency = latency;
        report.Add(
            "cold",
            CheckStatus.Info,
            $"New connection: DNS+TCP+TLS p50 {Milliseconds(Percentile(connects, 50))} ms, p95 {latency.ColdConnectP95} ms; "
            + $"whole request p50 {Milliseconds(Percentile(totals, 50))} ms, p95 {latency.ColdTotalP95} ms.");
        report.Add(
            "keep-alive",
            CheckStatus.Info,
            $"Pooled connection: whole request p50 {Milliseconds(Percentile(reused, 50))} ms, p95 {latency.KeepAliveP95} ms. "
            + "This is what most calls of a running service cost.");
        report.Recommendation = Recommend(latency);

        await CheckApiKeyAsync(report, client, cancellationToken);
        CheckClock(report, warm);
    }

    /// <summary>Calls the read-only intelligence route through the SDK itself.</summary>
    private async Task CheckApiKeyAsync(DoctorReport report, ArgusClient client, CancellationToken cancellationToken)
    {
        var hasKey = _options.ApiKey.Trim().Length > 0;
        var route = "/v1/netintel/" + _options.ProbeIp;
        try
        {
            var intel = await client.GetNetIntelAsync(_options.ProbeIp, cancellationToken);
            if (!hasKey)
            {
                report.Add("api-key", CheckStatus.Warn, $"No API key was given, yet {route} answered 200. Is this an Argus endpoint?");
                return;
            }
            var network = string.Empty;
            if (intel.Network is { } found)
            {
                var organization = _redactor.Redact(found.Organization ?? string.Empty, maxLength: 80).Trim();
                network = organization.Length > 0 ? $" (AS{found.Asn} {organization})" : $" (AS{found.Asn})";
            }
            report.Add("api-key", CheckStatus.Ok, $"API key accepted; {route} answered{network}.");
        }
        catch (ArgusException e)
        {
            var (status, message) = e.StatusCode switch
            {
                404 => (CheckStatus.Fail, $"{route} answered 404: the base URL does not point at an Argus API."),
                >= 300 and < 400 => (
                    CheckStatus.Fail,
                    "The endpoint answers with a redirect, which the SDK refuses to follow. Use the final URL as base URL."),
                401 when !hasKey => (
                    CheckStatus.Info,
                    "No API key was given (ARGUS_API_KEY): key not checked. The endpoint asks for one, as expected."),
                401 or 403 => (CheckStatus.Fail, $"API key rejected with HTTP {e.StatusCode}."),
                429 => (CheckStatus.Warn, "Rate limited: key not verified. Try again with fewer --samples."),
                _ => (CheckStatus.Fail, $"Key not verified: {_redactor.Redact(e.Message)}"),
            };
            report.Add("api-key", status, message);
        }
    }

    private static void CheckClock(DoctorReport report, IReadOnlyList<LatencySample> samples)
    {
        // The fastest exchange bounds the error of the estimate best.
        if (samples.MinBy(sample => sample.Total)?.ClockSkew is not { } skew)
        {
            report.Add("clock", CheckStatus.Warn, "The server sent no Date header: clock skew not checked.");
            return;
        }
        var (status, message) = AssessClock(skew);
        report.Add("clock", status, message);
    }

    private sealed class SilentLogger : IArgusLogger
    {
        public void Log(ArgusLogLevel level, string message, IReadOnlyList<KeyValuePair<string, object?>> properties)
        {
        }
    }
}
