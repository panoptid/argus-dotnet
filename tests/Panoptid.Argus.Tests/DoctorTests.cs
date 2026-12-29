using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Panoptid.Argus.Doctor;
using Panoptid.Argus.Tests.Support;
using Xunit;

namespace Panoptid.Argus.Tests;

public sealed class DoctorTests
{
    private static readonly string Secret = string.Concat(Enumerable.Repeat("s3", 32));

    [Fact]
    public async Task A_healthy_endpoint()
    {
        await using var server = await StubServer.StartAsync(ArgusStub);
        var (exit, output, error) = await RunAsync(
            new() { ["ARGUS_HMAC_SECRET"] = Secret }, "--base-url", server.Url, "--api-key=" + TestData.ApiKey, "--samples", "3");

        Assert.Equal((0, ""), (exit, error));
        foreach (var expected in new[]
        {
            "All three HMAC-SHA256 test vectors match", "ARGUS_HMAC_SECRET is set (64 bytes)", "[ OK ] health       /healthz answered 200",
            "6 of 6 requests were answered over HTTP/1.1", "API key accepted; /v1/netintel/203.0.113.42 answered (AS64500 Example Networks)",
            "[ OK ] clock", "ConnectTimeout = TimeSpan.FromMilliseconds(300)", "EvaluateTimeout = TimeSpan.FromMilliseconds(500)",
            "EventsTimeout = TimeSpan.FromMilliseconds(1000)", "Result: OK (0 failed, 0 warnings)",
        })
        {
            Assert.Contains(expected, output, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Cold_and_pooled_connections_are_measured()
    {
        await using var server = await StubServer.StartAsync(ArgusStub, https: true);
        var probe = new LatencyProbe(new Uri(server.Url + "/v1/netintel/" + TestData.Ip), TestData.ApiKey, Trust(server));

        var (cold, error) = await probe.MeasureAsync(4, cold: true, CancellationToken.None);
        Assert.Null(error);
        Assert.Equal((4, 4), (cold.Count, server.ConnectionCount));
        Assert.All(cold, sample => Assert.InRange(sample.Connect, TimeSpan.FromTicks(1), sample.Total));

        (var warm, error) = await probe.MeasureAsync(4, cold: false, CancellationToken.None);
        Assert.Null(error);
        Assert.Equal((4, 5), (warm.Count, server.ConnectionCount));
        Assert.Matches(@"^HTTP/2\.0 and TLS 1\.[23]$", warm[0].Protocol);
    }

    [Fact]
    public async Task An_https_endpoint()
    {
        await using var server = await StubServer.StartAsync(ArgusStub, https: true);
        var report = await new ArgusDoctor(new DoctorOptions
        {
            BaseUrl = server.Url,
            ApiKey = TestData.ApiKey,
            Samples = 3,
            ConfigureHandler = Trust(server),
        }).RunAsync(CancellationToken.None);
        Assert.True(report.Ok);
        Assert.DoesNotContain(report.Checks, check => check.Id == "tls"); // nothing to say about it
        Assert.Contains(report.Checks, check => check.Id == "network" && check.Message.Contains("HTTP/2.0 and TLS", StringComparison.Ordinal));
    }

    private static readonly Dictionary<string, (RequestDelegate Handler, string? Key, int Exit, string Expected)> Problems = new()
    {
        ["wrong key"] = (ArgusStub, "nope", 1, "[FAIL] api-key      API key rejected with HTTP 401"),
        ["no key"] = (ArgusStub, null, 0, "[INFO] api-key      No API key was given"),
        ["not Argus"] = (StubServer.Reply(404), TestData.ApiKey, 1, "answered 404: the base URL does not point at an Argus API"),
        ["anything goes"] = (StubServer.Reply(200, """{"ip":"x"}"""), null, 0, "Is this an Argus endpoint?"),
        ["redirect"] = (StubServer.Reply(301, "", ("Location", "/elsewhere")), TestData.ApiKey, 1, "answers with a redirect"),
        ["rate limited"] = (StubServer.Reply(429), TestData.ApiKey, 0, "[WARN] api-key      Rate limited"),
        ["outage"] = (StubServer.Reply(503), TestData.ApiKey, 1, "[FAIL] health       /healthz answered 503"),
        ["no health route"] = (
            context => context.Request.Path == "/healthz" ? StubServer.Reply(404)(context) : ArgusStub(context),
            TestData.ApiKey, 0, "[WARN] health"),
        ["echo"] = (
            StubServer.Reply(500, $$"""{"title":"echo {{TestData.ApiKey}}"}"""), TestData.ApiKey, 1, "http_500"),
        ["clock"] = (
            context =>
            {
                context.Response.Headers.Date = DateTimeOffset.UtcNow.AddMinutes(-10).ToString("R");
                return ArgusStub(context);
            },
            TestData.ApiKey, 1, "ahead of the Argus clock"),
    };

    public static TheoryData<string> ProblemNames => new(Problems.Keys);

    [Theory]
    [MemberData(nameof(ProblemNames))]
    public async Task Problems_are_reported(string name)
    {
        var (handler, key, exitCode, expected) = Problems[name];
        await using var server = await StubServer.StartAsync(handler);
        var (exit, output, _) = await RunAsync(
            new() { ["ARGUS_BASE_URL"] = server.Url, ["ARGUS_API_KEY"] = key }, "--samples", "3");
        Assert.Contains(expected, output, StringComparison.Ordinal);
        Assert.Equal(exitCode, exit);
    }

    [Fact]
    public async Task An_unreachable_endpoint()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        var (exit, output, _) = await RunAsync(new() { ["ARGUS_API_KEY"] = TestData.ApiKey }, "--base-url", $"http://127.0.0.1:{port}");
        Assert.Equal(1, exit);
        Assert.Contains("[FAIL] health       No answer from", output, StringComparison.Ordinal);
        Assert.DoesNotContain("Recommended", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_unacceptable_endpoint()
    {
        var (exit, output, _) = await RunAsync(
            new() { ["ARGUS_HMAC_SECRET"] = "short" }, "--base-url", "http://user:hunter2@example.com");
        Assert.Equal(1, exit);
        Assert.Contains("[FAIL] config", output, StringComparison.Ordinal);
        Assert.Contains("has only 5 bytes", output, StringComparison.Ordinal);
        Assert.DoesNotContain("hunter2", output, StringComparison.Ordinal);

        (_, output, _) = await RunAsync(new() { ["ARGUS_HMAC_SECRET"] = new string('x', 40) + "\n" }, "--base-url", "ftp://x");
        Assert.Contains("whitespace", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_json_report()
    {
        await using var server = await StubServer.StartAsync(ArgusStub);
        var (exit, output, _) = await RunAsync(
            new() { ["ARGUS_API_KEY"] = TestData.ApiKey }, "--base-url", server.Url, "--samples", "3", "--json");
        Assert.Contains("DNS+TCP+TLS", output, StringComparison.Ordinal); // readable, not escaped
        using var json = JsonDocument.Parse(output);
        var report = json.RootElement;
        Assert.Equal(0, exit);
        Assert.Equal(2, report.GetProperty("schema_version").GetInt32());
        Assert.Equal("argus-dotnet", report.GetProperty("sdk").GetString());
        Assert.Equal(ArgusSdk.Version, report.GetProperty("version").GetString());
        Assert.Equal(server.Url, report.GetProperty("base_url").GetString());
        Assert.True(report.GetProperty("ok").GetBoolean());

        var topKeys = report.EnumerateObject().Select(p => p.Name).OrderBy(k => k, StringComparer.Ordinal).ToArray();
        Assert.Equal(
            new[] { "base_url", "checks", "latency_ms", "ok", "recommended_timeouts_ms", "schema_version", "sdk", "version" },
            topKeys);

        var latency = report.GetProperty("latency_ms");
        var latencyKeys = latency.EnumerateObject().Select(p => p.Name).OrderBy(k => k, StringComparer.Ordinal).ToArray();
        Assert.Equal(new[] { "cold_connect_p95", "cold_total_p95", "keep_alive_p95" }, latencyKeys);
        Assert.True(latency.GetProperty("cold_total_p95").GetInt64() > 0);

        var timeouts = report.GetProperty("recommended_timeouts_ms");
        var timeoutKeys = timeouts.EnumerateObject().Select(p => p.Name).OrderBy(k => k, StringComparer.Ordinal).ToArray();
        Assert.Equal(new[] { "connect_timeout", "eval_timeout", "events_timeout" }, timeoutKeys);
        Assert.Equal(300, timeouts.GetProperty("connect_timeout").GetInt64());
        Assert.Equal(500, timeouts.GetProperty("eval_timeout").GetInt64());
        Assert.Equal(1000, timeouts.GetProperty("events_timeout").GetInt64());
        Assert.False(timeouts.TryGetProperty("evaluate_timeout", out _));

        foreach (var check in report.GetProperty("checks").EnumerateArray())
        {
            var checkKeys = check.EnumerateObject().Select(p => p.Name).OrderBy(k => k, StringComparer.Ordinal).ToArray();
            Assert.Equal(new[] { "id", "message", "status" }, checkKeys);
        }
        Assert.Contains(report.GetProperty("checks").EnumerateArray(), check => check.GetProperty("id").GetString() == "hmac");
    }

    [Fact]
    public async Task No_network_json_matches_canonical_schema_v2()
    {
        // A non-routable documentation host proves no socket is opened when --no-network is set.
        var (exit, output, error) = await RunAsync(
            new() { ["ARGUS_HMAC_SECRET"] = Secret }, "--base-url", "https://argus.example.com", "--no-network", "--json");
        Assert.Equal((0, ""), (exit, error));

        using var json = JsonDocument.Parse(output);
        var report = json.RootElement;
        var topKeys = report.EnumerateObject().Select(p => p.Name).OrderBy(k => k, StringComparer.Ordinal).ToArray();
        Assert.Equal(
            new[] { "base_url", "checks", "ok", "schema_version", "sdk", "version" },
            topKeys);
        Assert.Equal(2, report.GetProperty("schema_version").GetInt32());
        Assert.Equal("argus-dotnet", report.GetProperty("sdk").GetString());
        Assert.Equal(ArgusSdk.Version, report.GetProperty("version").GetString());
        Assert.Equal("https://argus.example.com", report.GetProperty("base_url").GetString());
        Assert.True(report.GetProperty("ok").GetBoolean());
        Assert.False(report.TryGetProperty("latency_ms", out _));
        Assert.False(report.TryGetProperty("recommended_timeouts_ms", out _));

        var checks = report.GetProperty("checks").EnumerateArray().ToArray();
        Assert.Equal(new[] { "runtime", "hmac", "hmac-secret", "config", "network" }, checks.Select(c => c.GetProperty("id").GetString()).ToArray());
        var network = checks.Single(c => c.GetProperty("id").GetString() == "network");
        Assert.Equal("info", network.GetProperty("status").GetString());
        Assert.Equal("Network checks skipped (--no-network).", network.GetProperty("message").GetString());
    }

    [Fact]
    public async Task No_network_json_still_emits_skipped_network_check_when_base_url_is_invalid()
    {
        var (exit, output, error) = await RunAsync(
            new() { ["ARGUS_HMAC_SECRET"] = Secret },
            "--base-url",
            "http://user:hunter2@example.com",
            "--no-network",
            "--json");
        Assert.Equal((1, ""), (exit, error));
        Assert.DoesNotContain("hunter2", output, StringComparison.Ordinal);

        using var json = JsonDocument.Parse(output);
        var report = json.RootElement;
        var topKeys = report.EnumerateObject().Select(p => p.Name).OrderBy(k => k, StringComparer.Ordinal).ToArray();
        Assert.Equal(
            new[] { "base_url", "checks", "ok", "schema_version", "sdk", "version" },
            topKeys);
        Assert.Equal(2, report.GetProperty("schema_version").GetInt32());
        Assert.Equal("argus-dotnet", report.GetProperty("sdk").GetString());
        Assert.Equal("(invalid)", report.GetProperty("base_url").GetString());
        Assert.False(report.GetProperty("ok").GetBoolean());
        Assert.False(report.TryGetProperty("latency_ms", out _));
        Assert.False(report.TryGetProperty("recommended_timeouts_ms", out _));

        var checks = report.GetProperty("checks").EnumerateArray().ToArray();
        Assert.Equal(new[] { "runtime", "hmac", "hmac-secret", "config", "network" }, checks.Select(c => c.GetProperty("id").GetString()).ToArray());
        var config = checks.Single(c => c.GetProperty("id").GetString() == "config");
        Assert.Equal("fail", config.GetProperty("status").GetString());
        var network = checks.Single(c => c.GetProperty("id").GetString() == "network");
        Assert.Equal("info", network.GetProperty("status").GetString());
        Assert.Equal("Network checks skipped (--no-network).", network.GetProperty("message").GetString());
    }

    [Fact]
    public async Task Server_supplied_organization_is_sanitized_in_text_and_json_reports()
    {
        const string maliciousOrg = "\\u001b[31mEvil\\u202eOrg\\u001b[0m\\u001b]0;title\\u0007";
        await using var server = await StubServer.StartAsync(context => context.Request.Path.Value switch
        {
            "/healthz" => StubServer.Reply(200, "ok\n")(context),
            "/v1/netintel/" + TestData.Ip => StubServer.Reply(
                200,
                $$"""{"ip":"203.0.113.42","network":{"asn":64500,"organization":"{{maliciousOrg}}"},"degraded_signals":[]}""")(context),
            _ => StubServer.Reply(404)(context),
        });

        var (exitText, textOut, textErr) = await RunAsync(
            new() { ["ARGUS_API_KEY"] = TestData.ApiKey }, "--base-url", server.Url, "--samples", "3");
        Assert.Equal((0, ""), (exitText, textErr));
        Assert.Contains("(AS64500 EvilOrg)", textOut, StringComparison.Ordinal);
        Assert.DoesNotContain("\x1b", textOut, StringComparison.Ordinal);
        Assert.DoesNotContain("\u202e", textOut, StringComparison.Ordinal);

        var (exitJson, jsonOut, jsonErr) = await RunAsync(
            new() { ["ARGUS_API_KEY"] = TestData.ApiKey }, "--base-url", server.Url, "--samples", "3", "--json");
        Assert.Equal((0, ""), (exitJson, jsonErr));
        using var doc = JsonDocument.Parse(jsonOut);
        var apiKeyCheck = doc.RootElement.GetProperty("checks").EnumerateArray()
            .Single(c => c.GetProperty("id").GetString() == "api-key");
        var message = apiKeyCheck.GetProperty("message").GetString()!;
        Assert.Contains("(AS64500 EvilOrg)", message, StringComparison.Ordinal);
        Assert.DoesNotContain("\x1b", message, StringComparison.Ordinal);
        Assert.DoesNotContain("\u202e", message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Base_url_with_arg_token_path_is_redacted_in_reports_while_probes_hit_raw_url()
    {
        const string pathToken = "arg_test_0123456789ab";
        var prefix = "/" + pathToken;
        var seenPaths = new ConcurrentQueue<string>();

        Task Handler(HttpContext context)
        {
            var path = context.Request.Path.Value ?? string.Empty;
            seenPaths.Enqueue(path);
            if (path == prefix + "/healthz")
            {
                return StubServer.Reply(200, "ok\n")(context);
            }
            if (path == prefix + "/v1/netintel/" + TestData.Ip
                && context.Request.Headers.Authorization == "Bearer " + TestData.ApiKey)
            {
                return StubServer.Reply(
                    200, """{"ip":"203.0.113.42","network":{"asn":64500,"organization":"Example Networks"},"degraded_signals":[]}""")(context);
            }
            return StubServer.Reply(404)(context);
        }

        await using var server = await StubServer.StartAsync(Handler);
        var rawBaseUrl = server.Url + prefix;
        var expectedRedactedUrl = server.Url + "/" + ArgusSdk.Redacted;

        var (exitText, textOut, textErr) = await RunAsync(
            new() { ["ARGUS_API_KEY"] = TestData.ApiKey }, "--base-url", rawBaseUrl, "--samples", "3");
        Assert.Equal((0, ""), (exitText, textErr));
        Assert.DoesNotContain(pathToken, textOut, StringComparison.Ordinal);
        Assert.Contains("Endpoint: " + expectedRedactedUrl, textOut, StringComparison.Ordinal);
        Assert.Contains("6 of 6 requests were answered", textOut, StringComparison.Ordinal);

        var (exitJson, jsonOut, jsonErr) = await RunAsync(
            new() { ["ARGUS_API_KEY"] = TestData.ApiKey }, "--base-url", rawBaseUrl, "--samples", "3", "--json");
        Assert.Equal((0, ""), (exitJson, jsonErr));
        Assert.DoesNotContain(pathToken, jsonOut, StringComparison.Ordinal);
        using (var doc = JsonDocument.Parse(jsonOut))
        {
            Assert.Equal(expectedRedactedUrl, doc.RootElement.GetProperty("base_url").GetString());
            Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
            Assert.True(doc.RootElement.GetProperty("latency_ms").GetProperty("cold_total_p95").GetInt64() > 0);
        }

        var recorded = seenPaths.ToArray();
        Assert.NotEmpty(recorded);
        Assert.All(recorded, p => Assert.StartsWith(prefix + "/", p, StringComparison.Ordinal));
        Assert.Contains(prefix + "/healthz", recorded);
        Assert.Contains(prefix + "/v1/netintel/" + TestData.Ip, recorded);

        // HTTPS check must also inspect the raw endpoint URL while redacting report.BaseUrl.
        await using var httpsServer = await StubServer.StartAsync(Handler, https: true);
        var httpsReport = await new ArgusDoctor(new DoctorOptions
        {
            BaseUrl = httpsServer.Url + prefix,
            ApiKey = TestData.ApiKey,
            Samples = 3,
            ConfigureHandler = Trust(httpsServer),
        }).RunAsync(CancellationToken.None);
        Assert.True(httpsReport.Ok);
        Assert.Equal(httpsServer.Url + "/" + ArgusSdk.Redacted, httpsReport.BaseUrl);
        Assert.DoesNotContain(pathToken, httpsReport.BaseUrl, StringComparison.Ordinal);
        Assert.DoesNotContain(httpsReport.Checks, check => check.Id == "tls");
        Assert.Contains(httpsReport.Checks, check => check.Id == "network" && check.Message.Contains("HTTP/2.0 and TLS", StringComparison.Ordinal));

        // Unreachable endpoint with an arg_* path segment must also redact BaseUrl in the health failure.
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        var (exitUnreachable, unreachableOut, unreachableErr) = await RunAsync(
            new() { ["ARGUS_API_KEY"] = TestData.ApiKey }, "--base-url", $"http://127.0.0.1:{port}{prefix}");
        Assert.Equal((1, ""), (exitUnreachable, unreachableErr));
        Assert.DoesNotContain(pathToken, unreachableOut, StringComparison.Ordinal);
        Assert.Contains($"No answer from http://127.0.0.1:{port}/{ArgusSdk.Redacted}:", unreachableOut, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_command_line()
    {
        var environment = new Dictionary<string, string?> { ["ARGUS_API_KEY"] = TestData.ApiKey };
        Assert.Equal((0, "argus-doctor " + ArgusSdk.Version + Environment.NewLine, ""), await RunAsync(environment, "--version"));
        var (exit, output, _) = await RunAsync(environment, "--help");
        Assert.Equal(0, exit);
        Assert.Contains("--base-url", output, StringComparison.Ordinal);
        Assert.Contains("--no-network", output, StringComparison.Ordinal);
        foreach (var arguments in new[]
        {
            new[] { "--nope" },
            new[] { "--samples", "many" },
            new[] { "--samples" },
            new[] { "--base-url=" },
            new[] { "--probe-ip", "example.com" },
            new[] { TestData.ApiKey }, // a misplaced secret is not repeated
        })
        {
            (exit, output, var error) = await RunAsync(environment, arguments);
            Assert.Equal((2, ""), (exit, output));
            Assert.StartsWith("argus-doctor: ", error, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task It_can_be_interrupted()
    {
        await using var server = await StubServer.StartAsync(StubServer.Hang);
        using var source = new CancellationTokenSource(100);
        using var output = new StringWriter();
        using var error = new StringWriter();
        var exit = await CommandLine.RunAsync(
            new[] { "--base-url", server.Url }, _ => null, output, error, source.Token);
        Assert.Equal((1, "", true), (exit, output.ToString(), error.ToString().Contains("interrupted", StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData(0, "ok")]
    [InlineData(-90, "ok")]
    [InlineData(180, "warn")]
    [InlineData(-300, "warn")]
    [InlineData(301, "fail")]
    [InlineData(-3600, "fail")]
    public void Clock_skew_is_assessed(int seconds, string expected) =>
        Assert.Equal(expected, ArgusDoctor.AssessClock(TimeSpan.FromSeconds(seconds)).Status);

    [Theory]
    [InlineData(5, 10, 3, 300, 500, 1000)]
    [InlineData(150, 220, 70, 300, 500, 1000)]
    [InlineData(430, 640, 210, 650, 800, 1600)]
    [InlineData(20000, 30000, 9000, 10000, 10000, 10000)]
    public void Timeouts_are_recommended(long coldConnect, long coldTotal, long keepAlive, long connect, long evaluate, long events) =>
        Assert.Equal(new Recommendation(connect, evaluate, events), ArgusDoctor.Recommend(new Latency(coldConnect, coldTotal, keepAlive)));

    [Theory]
    [InlineData(50, 10)]
    [InlineData(95, 19)]
    [InlineData(100, 20)]
    [InlineData(0, 1)]
    public void Percentiles(double percent, long expected) =>
        Assert.Equal(expected, ArgusDoctor.Percentile(Enumerable.Range(1, 20).Reverse().Select(i => TimeSpan.FromTicks(i)), percent).Ticks);

    [Fact]
    public void A_percentile_of_nothing_is_zero() => Assert.Equal(TimeSpan.Zero, ArgusDoctor.Percentile(Array.Empty<TimeSpan>(), 95));

    /// <summary>Answers the routes of the doctor like Argus does.</summary>
    private static Task ArgusStub(HttpContext context) => context.Request.Path.Value switch
    {
        "/healthz" => StubServer.Reply(200, "ok\n")(context),
        "/v1/netintel/" + TestData.Ip when context.Request.Headers.Authorization != "Bearer " + TestData.ApiKey => StubServer.Reply(401)(context),
        "/v1/netintel/" + TestData.Ip => StubServer.Reply(
            200, """{"ip":"203.0.113.42","network":{"asn":64500,"organization":"Example Networks"},"degraded_signals":[]}""")(context),
        _ => StubServer.Reply(404)(context),
    };

    private static Action<SocketsHttpHandler> Trust(StubServer server) => handler =>
        handler.SslOptions.RemoteCertificateValidationCallback =
            (_, certificate, _, _) => certificate!.GetCertHashString() == server.Certificate!.Thumbprint;

    private static async Task<(int Exit, string Output, string Error)> RunAsync(Dictionary<string, string?> environment, params string[] arguments)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var exit = await CommandLine.RunAsync(arguments, environment.GetValueOrDefault, output, error, CancellationToken.None);
        foreach (var text in new[] { output.ToString(), error.ToString() })
        {
            TestData.AssertNoLeaks(text);
            Assert.DoesNotContain(Secret, text, StringComparison.Ordinal);
        }
        return (exit, output.ToString(), error.ToString());
    }
}
