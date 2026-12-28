using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Panoptid.Argus.Tests.Support;
using Xunit;

namespace Panoptid.Argus.Tests;

public sealed class NetIntelTests
{
    [Fact]
    public async Task NetIntel_is_fetched_and_parsed()
    {
        await using var f = await Fixture.StartAsync(StubServer.Reply(200, """
            {
              "ip": "203.0.113.42",
              "geo": {"country_iso": "DE", "city": "Falkenstein", "latitude": 50.47, "longitude": 0},
              "network": {"asn": 64500, "organization": "Example Networks", "registered_country": "DE"},
              "net_type": {"kind": "hosting", "is_tor": true, "is_cloud": true, "cloud_provider": "example", "peering_type": "NSP"},
              "degraded_signals": ["geo_stale"]
            }
            """));
        var intel = await f.Client.GetNetIntelAsync(" 203.0.113.42 ");

        Assert.Equal("203.0.113.42", intel.Ip);
        Assert.Equal(("DE", "Falkenstein", 50.47, 0.0), (intel.Geo!.CountryIso, intel.Geo.City, intel.Geo.Latitude, intel.Geo.Longitude));
        Assert.Equal((64500L, "Example Networks", "DE"), (intel.Network!.Asn, intel.Network.Organization, intel.Network.RegisteredCountry));
        var type = intel.NetType!;
        Assert.Equal(("hosting", true, true, "example", "NSP"), (type.Kind, type.IsTor, type.IsCloud, type.CloudProvider, type.PeeringType));
        Assert.Equal(new[] { "geo_stale" }, intel.DegradedSignals);

        var request = f.Server.Last;
        Assert.Equal(("GET", "/v1/netintel/203.0.113.42", ""), (request.Method, request.Target, request.Body));
        Assert.Equal("Bearer " + TestData.ApiKey, request.Header("Authorization"));
        Assert.Null(request.Header("Content-Type"));
    }

    [Fact]
    public async Task Missing_groups_are_null()
    {
        await using var f = await Fixture.StartAsync(StubServer.Reply(200, """{"ip":"203.0.113.42","degraded_signals":null}"""));
        var intel = await f.Client.GetNetIntelAsync(TestData.Ip);
        Assert.Null(intel.Geo);
        Assert.Null(intel.Network);
        Assert.Null(intel.NetType);
        Assert.Empty(intel.DegradedSignals);
    }

    /// <summary>Argus reads the raw path segment: a percent-encoded colon is answered with 422.</summary>
    [Theory]
    [InlineData("2001:DB8::1", "2001:db8::1")]
    [InlineData("::1", "::1")]
    [InlineData("2001:db8:1:2:3:4:5:6", "2001:db8:1:2:3:4:5:6")]
    [InlineData("::ffff:198.51.100.10", "198.51.100.10")]
    public async Task IPv6_goes_into_the_path_verbatim(string ip, string expected)
    {
        await using var f = await Fixture.StartAsync(StubServer.Reply(200, """{"ip":"x","degraded_signals":[]}"""));
        await f.Client.GetNetIntelAsync(ip);
        Assert.Equal("/v1/netintel/" + expected, f.Server.Last.Target);
        await f.Client.LookupAsync(ip, new LookupOptions { Locale = "en" });
        Assert.Equal("/lookup/" + expected + "?locale=en", f.Server.Last.Target);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("fe80::1%eth0")]
    [InlineData("../../admin")]
    [InlineData("203.0.113.42/../x")]
    [InlineData("203.0.113.42?x=1")]
    [InlineData("203.0.113.42%2f")]
    [InlineData("example.com")]
    [InlineData("[2001:db8::1]")]
    public async Task Addresses_are_validated_before_they_reach_the_url(string? ip)
    {
        await using var f = await Fixture.StartAsync(StubServer.Reply(200, """{"ip":"x"}"""));
        Assert.Equal(ArgusReasons.InvalidIp, (await Assert.ThrowsAsync<ArgusException>(() => f.Client.GetNetIntelAsync(ip!))).Reason);
        Assert.Equal(ArgusReasons.InvalidIp, (await Assert.ThrowsAsync<ArgusException>(() => f.Client.LookupAsync(ip!))).Reason);
        Assert.Equal(0, f.Server.RequestCount);
    }

    [Theory]
    [InlineData(500, """{"title":"Internal Server Error"}""", "http_500")]
    [InlineData(401, "", "http_401")]
    [InlineData(429, "", ArgusReasons.RateLimited)]
    [InlineData(200, "{}", ArgusReasons.InvalidResponse)]
    [InlineData(0, "", ArgusReasons.TransportError)]
    public async Task Failures_are_thrown(int status, string body, string reason)
    {
        await using var f = await Fixture.StartAsync(status == 0 ? StubServer.Abort : StubServer.Reply(status, body));
        var error = await Assert.ThrowsAsync<ArgusException>(() => f.Client.GetNetIntelAsync(TestData.Ip));
        Assert.Equal(("netintel", reason, status == 0 ? null : status), (error.Operation, error.Reason, error.StatusCode));
        // The address is personal data.
        Assert.DoesNotContain(TestData.Ip, error.Message + f.Logs, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("203.0.113.42")]
    [InlineData("2001:db8::1")]
    public async Task Transport_errors_redact_the_target_ip_for_netintel_and_lookup(string ip)
    {
        var escaped = Uri.EscapeDataString(ip);
        using var http = new System.Net.Http.HttpClient(new DelegateHandler(request =>
            throw new System.Net.Http.HttpRequestException(
                $"Failed to connect for {request.RequestUri} ({ip.ToUpperInvariant()} / {escaped})")));
        await using var f = await Fixture.StartAsync(StubServer.Reply(200, "{}"), replace: d => d.HttpClient = http);

        var netIntelError = await Assert.ThrowsAsync<ArgusException>(() => f.Client.GetNetIntelAsync(ip));
        Assert.Equal(ArgusReasons.TransportError, netIntelError.Reason);
        Assert.Null(netIntelError.InnerException);
        Assert.DoesNotContain(ip, netIntelError.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(escaped, netIntelError.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(ip, netIntelError.ToString(), StringComparison.OrdinalIgnoreCase);
        Assert.Contains(ArgusSdk.Redacted, netIntelError.Message, StringComparison.Ordinal);

        var lookupError = await Assert.ThrowsAsync<ArgusException>(() => f.Client.LookupAsync(ip));
        Assert.Equal(ArgusReasons.TransportError, lookupError.Reason);
        Assert.Null(lookupError.InnerException);
        Assert.DoesNotContain(ip, lookupError.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(escaped, lookupError.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(ip, lookupError.ToString(), StringComparison.OrdinalIgnoreCase);
        Assert.Contains(ArgusSdk.Redacted, lookupError.Message, StringComparison.Ordinal);

        var logs = f.Logs.ToString();
        Assert.DoesNotContain(ip, logs, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(escaped, logs, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("203.0.113.42")]
    [InlineData("2001:db8::1")]
    public async Task Http_error_titles_redact_the_target_ip_for_netintel_and_lookup(string ip)
    {
        var escaped = Uri.EscapeDataString(ip);
        var body = $$"""{"title":"No record for {{ip.ToUpperInvariant()}} ({{escaped}})","status":500}""";
        await using var f = await Fixture.StartAsync(StubServer.Reply(500, body));

        var netIntelError = await Assert.ThrowsAsync<ArgusException>(() => f.Client.GetNetIntelAsync(ip));
        Assert.Equal(("http_500", 500), (netIntelError.Reason, netIntelError.StatusCode));
        Assert.DoesNotContain(ip, netIntelError.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(escaped, netIntelError.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(ip, netIntelError.ToString(), StringComparison.OrdinalIgnoreCase);
        Assert.Contains(ArgusSdk.Redacted, netIntelError.Message, StringComparison.Ordinal);

        var lookupError = await Assert.ThrowsAsync<ArgusException>(() => f.Client.LookupAsync(ip));
        Assert.Equal(("http_500", 500), (lookupError.Reason, lookupError.StatusCode));
        Assert.DoesNotContain(ip, lookupError.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(escaped, lookupError.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(ip, lookupError.ToString(), StringComparison.OrdinalIgnoreCase);
        Assert.Contains(ArgusSdk.Redacted, lookupError.Message, StringComparison.Ordinal);

        var logs = f.Logs.ToString();
        Assert.DoesNotContain(ip, logs, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(escaped, logs, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Cancellation_is_reported_the_usual_way()
    {
        await using var f = await Fixture.StartAsync(StubServer.Hang);
        using var source = new CancellationTokenSource(50);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => f.Client.GetNetIntelAsync(TestData.Ip, source.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => f.Client.LookupAsync(TestData.Ip, null, source.Token));
    }

    [Fact]
    public async Task NetIntel_has_its_own_timeout()
    {
        await using var f = await Fixture.StartAsync(StubServer.Hang, o => o.NetIntelTimeout = TimeSpan.FromMilliseconds(40));
        var call = Assert.ThrowsAsync<ArgusException>(() => f.Client.GetNetIntelAsync(TestData.Ip));
        Assert.Same(call, await Task.WhenAny(call, Task.Delay(5000)));
        Assert.Equal(ArgusReasons.TransportError, (await call).Reason);
    }

    [Fact]
    public async Task Lookup_is_fetched_and_parsed()
    {
        await using var f = await Fixture.StartAsync(StubServer.Reply(200, """
            {
              "ip": "198.51.100.10", "country": {"iso_code": "DE", "name": "Deutschland"}, "continent": {"code": "EU", "name": "Europa"},
              "city": {"name": "Berlin"}, "subdivisions": [{"iso_code": "BE", "name": "Land Berlin"}], "postal": {"code": "10115"},
              "location": {"latitude": 52.5, "longitude": 13.4, "accuracy_radius_km": 20, "time_zone": "Europe/Berlin"},
              "network": {"asn": 64500, "as_name": "EXAMPLE", "as_country": "DE", "routed": true},
              "extended": {"geoname_id": 1}
            }
            """));
        var r = await f.Client.LookupAsync("198.51.100.10", new LookupOptions { Locale = "pt-BR&x=1", Extended = true });

        Assert.Equal("198.51.100.10", r.Ip);
        Assert.Equal(("DE", "Deutschland", "EU", "Europa"), (r.Country!.IsoCode, r.Country.Name, r.Continent!.Code, r.Continent.Name));
        var subdivision = Assert.Single(r.Subdivisions);
        Assert.Equal(("Berlin", "BE", "Land Berlin", "10115"), (r.City!.Name, subdivision.IsoCode, subdivision.Name, r.Postal!.Code));
        var location = r.Location!;
        Assert.Equal((52.5, 13.4, 20, "Europe/Berlin"), (location.Latitude, location.Longitude, location.AccuracyRadiusKm, location.TimeZone));
        Assert.Equal((64500L, "EXAMPLE", "DE", true), (r.Network!.Asn, r.Network.AsName, r.Network.AsCountry, r.Network.Routed));
        Assert.Equal(1, r.Extended!["geoname_id"].GetInt32());

        var request = f.Server.Last;
        Assert.Equal("/lookup/198.51.100.10?extended=1&locale=pt-BR%26x%3D1", request.Target);
        Assert.Null(request.Header("Authorization")); // a public route
        Assert.Equal("application/json", request.Header("Accept"));
    }

    [Fact]
    public async Task Lookup_errors_and_the_circuit_breaker()
    {
        await using var f = await Fixture.StartAsync(
            StubServer.Reply(404, """{"title":"Not Found","status":404}"""), o => o.BreakerFailureThreshold = 1);
        Assert.Equal(404, (await Assert.ThrowsAsync<ArgusException>(() => f.Client.LookupAsync(TestData.Ip))).StatusCode);

        f.Server.Respond(StubServer.Reply(400, """{"type":"https://argus.example/problems/private-ip","title":"Private or reserved IP address","status":400}"""));
        var error = await Assert.ThrowsAsync<ArgusException>(() => f.Client.LookupAsync("127.0.0.1"));
        Assert.Equal(400, error.StatusCode);
        Assert.EndsWith("/private-ip", error.Problem!.Type, StringComparison.Ordinal);

        // An outage of the public geolocation database says nothing about evaluations.
        foreach (var status in new[] { 503, 429, 401 })
        {
            f.Server.Respond(StubServer.Reply(status));
            await Assert.ThrowsAsync<ArgusException>(() => f.Client.LookupAsync(TestData.Ip));
        }
        f.Server.Respond(StubServer.Reply(200, TestData.AllowBody));
        await f.ExpectAsync(null, reached: true);

        // And the other way round.
        f.Server.Respond(StubServer.Reply(503));
        await f.EvaluateAsync();
        await f.ExpectAsync(ArgusReasons.BreakerOpen, reached: false);
        f.Server.Respond(StubServer.Reply(200, """{"ip":"203.0.113.42"}"""));
        Assert.Empty((await f.Client.LookupAsync(TestData.Ip)).Subdivisions);
    }

    private static readonly Dictionary<string, (RequestDelegate Handler, bool Healthy, int? Status, string? Reason)> Health = new()
    {
        ["ready"] = (StubServer.Reply(200, "ok\n"), true, 200, null),
        ["not ready"] = (StubServer.Reply(503, "unavailable\n"), false, 503, "http_503"),
        ["captive portal"] = (StubServer.Reply(200, "<html>Welcome</html>"), false, 200, ArgusReasons.InvalidResponse),
        ["redirect"] = (StubServer.Reply(302, "", ("Location", "/login")), false, 302, "http_302"),
        ["no answer"] = (StubServer.Abort, false, null, ArgusReasons.TransportError),
    };

    public static TheoryData<string> HealthNames => new(Health.Keys);

    [Theory]
    [MemberData(nameof(HealthNames))]
    public async Task Health_check(string name)
    {
        var (handler, healthy, status, reason) = Health[name];
        await using var f = await Fixture.StartAsync(handler, o => o.BreakerFailureThreshold = 1);
        var health = await f.Client.HealthCheckAsync();
        Assert.Equal((healthy, status, reason), (health.IsHealthy, health.StatusCode, health.Reason));
        Assert.Equal(reason, health.Error?.Reason);
        Assert.Equal(("GET", "/healthz"), (f.Server.Last.Method, f.Server.Last.Target));
        Assert.Null(f.Server.Last.Header("Authorization"));

        // The check neither asks the circuit breaker nor tells it anything.
        f.Server.Respond(StubServer.Reply(200, TestData.AllowBody));
        await f.ExpectAsync(null, reached: true);
    }
}
