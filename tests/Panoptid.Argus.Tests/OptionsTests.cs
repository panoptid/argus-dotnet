using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Panoptid.Argus.Tests.Support;
using Xunit;

namespace Panoptid.Argus.Tests;

public sealed class OptionsTests
{
    [Fact]
    public void Defaults_are_the_documented_ones()
    {
        using var client = new ArgusClient(new ArgusClientOptions { ApiKey = TestData.ApiKey, HmacSecret = TestData.HmacSecret });
        var o = client.EffectiveOptions;

        Assert.Equal("https://api.panoptid.online", o.BaseUrl);
        Assert.Equal("v1", o.HmacKeyVersion);
        Assert.Null(o.DefaultCountryIso);
        Assert.Equal(5, o.PhonePrefixDigits);
        Assert.Equal(TimeSpan.FromMilliseconds(300), o.ConnectTimeout);
        Assert.Equal(TimeSpan.FromMilliseconds(500), o.EvaluateTimeout);
        Assert.Equal(TimeSpan.FromMilliseconds(1000), o.EventsTimeout);
        Assert.Equal(TimeSpan.FromMilliseconds(1000), o.NetIntelTimeout);
        Assert.Equal(5, o.BreakerFailureThreshold);
        Assert.Equal(TimeSpan.FromSeconds(15), o.BreakerOpenDuration);
        Assert.Equal(2, o.BreakerMisconfigurationThreshold);
        Assert.Equal(TimeSpan.FromSeconds(30), o.BreakerMaxRetryAfter);
        Assert.Equal(256, o.MaxBackgroundEvents);
        Assert.False(o.Disabled);
        Assert.Equal(ArgusSdk.Redacted, o.ApiKey);
        Assert.Equal(ArgusSdk.Redacted, o.HmacSecret);
    }

    [Fact]
    public void Values_that_are_not_positive_take_their_default()
    {
        var o = Normalize(o =>
        {
            o.BaseUrl = null!;
            o.HmacKeyVersion = "";
            o.PhonePrefixDigits = 0;
            o.ConnectTimeout = TimeSpan.Zero;
            o.EvaluateTimeout = System.Threading.Timeout.InfiniteTimeSpan;
            o.EventsTimeout = TimeSpan.FromSeconds(-1);
            o.NetIntelTimeout = TimeSpan.Zero;
            o.BreakerFailureThreshold = -1;
            o.BreakerOpenDuration = TimeSpan.Zero;
            o.BreakerMisconfigurationThreshold = 0;
            o.BreakerMaxRetryAfter = TimeSpan.FromSeconds(-5);
            o.MaxBackgroundEvents = 0;
        });
        var defaults = Normalize(o =>
        {
            o.ConnectTimeout = ArgusClientOptions.DefaultConnectTimeout;
            o.EvaluateTimeout = ArgusClientOptions.DefaultEvaluateTimeout;
            o.EventsTimeout = ArgusClientOptions.DefaultEventsTimeout;
            o.NetIntelTimeout = ArgusClientOptions.DefaultNetIntelTimeout;
        });
        Assert.Equal(defaults.ToString(), o.ToString());
    }

    [Fact]
    public void Values_out_of_range_are_clamped()
    {
        var low = Normalize(o =>
        {
            o.EvaluateTimeout = o.EventsTimeout = o.NetIntelTimeout = TimeSpan.FromTicks(1);
            o.PhonePrefixDigits = 1;
            o.BreakerOpenDuration = TimeSpan.FromTicks(1);
            o.BreakerMaxRetryAfter = TimeSpan.FromTicks(1);
        });
        Assert.Equal(ArgusClientOptions.MinTimeout, low.EvaluateTimeout);
        Assert.Equal(ArgusClientOptions.MinTimeout, low.EventsTimeout);
        Assert.Equal(ArgusClientOptions.MinTimeout, low.NetIntelTimeout);
        Assert.Equal(ArgusClientOptions.MinTimeout, low.ConnectTimeout); // never longer than an evaluation
        Assert.Equal(2, low.PhonePrefixDigits);
        Assert.Equal(TimeSpan.FromSeconds(1), low.BreakerOpenDuration);
        Assert.Equal(TimeSpan.FromSeconds(1), low.BreakerMaxRetryAfter);

        var high = Normalize(o =>
        {
            o.EvaluateTimeout = o.EventsTimeout = o.NetIntelTimeout = o.ConnectTimeout = TimeSpan.MaxValue;
            o.PhonePrefixDigits = 15;
            o.BreakerOpenDuration = TimeSpan.FromDays(2);
            o.BreakerMaxRetryAfter = TimeSpan.FromHours(1);
            o.BreakerFailureThreshold = o.BreakerMisconfigurationThreshold = o.MaxBackgroundEvents = int.MaxValue;
        });
        Assert.Equal(ArgusClientOptions.MaxTimeout, high.EvaluateTimeout);
        Assert.Equal(ArgusClientOptions.MaxTimeout, high.EventsTimeout);
        Assert.Equal(ArgusClientOptions.MaxTimeout, high.NetIntelTimeout);
        Assert.Equal(ArgusClientOptions.MaxTimeout, high.ConnectTimeout);
        Assert.Equal(7, high.PhonePrefixDigits);
        Assert.Equal(TimeSpan.FromHours(1), high.BreakerOpenDuration);
        Assert.Equal(TimeSpan.FromMinutes(5), high.BreakerMaxRetryAfter);
        Assert.Equal(1000, high.BreakerFailureThreshold);
        Assert.Equal(1000, high.BreakerMisconfigurationThreshold);
        Assert.Equal(100_000, high.MaxBackgroundEvents);
    }

    [Theory]
    [InlineData(" https://API.panoptid.online/ ", "https://api.panoptid.online")]
    [InlineData("https://argus.example.com:8443/geoip/", "https://argus.example.com:8443/geoip")]
    [InlineData("https://argus.example.com:443", "https://argus.example.com")]
    [InlineData("http://localhost:8080", "http://localhost:8080")]
    [InlineData("http://LOCALHOST", "http://localhost")]
    [InlineData("http://127.0.0.1", "http://127.0.0.1")]
    [InlineData("http://[::1]:9000", "http://[::1]:9000")]
    public void Acceptable_endpoints(string baseUrl, string expected) =>
        Assert.Equal(expected, Normalize(o => o.BaseUrl = baseUrl).BaseUrl);

    [Theory]
    [InlineData("http://api.panoptid.online")]
    [InlineData("http://localhost.example.com")] // look-alike
    [InlineData("http://198.51.100.5")]
    [InlineData("http://127.0.0.2")]
    [InlineData("http://127.0.0.1@example.com")]
    [InlineData("http://[2001:db8::1]")]
    [InlineData("https://user:hunter2@example.com")]
    [InlineData("https://example.com/?hunter2=1")]
    [InlineData("https://example.com/#hunter2")]
    [InlineData("https://example.com?")]
    [InlineData("api.panoptid.online")]
    [InlineData("/v1")]
    [InlineData("ftp://example.com")]
    [InlineData("file:///etc/hunter2")]
    [InlineData("https://")]
    [InlineData("https://user:hunter2@exa mple.com:x")]
    [InlineData(" ")]
    public void Unacceptable_endpoints(string baseUrl)
    {
        var error = Assert.Throws<ArgusConfigurationException>(() => Normalize(o => o.BaseUrl = baseUrl));
        Assert.DoesNotContain("hunter2", error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Other_settings_are_validated()
    {
        foreach (var change in new Action<ArgusClientOptions>[]
        {
            o => o.ApiKey = "  ",
            o => o.ApiKey = null!,
            o => o.ApiKey = "key\r\nX-Injected: 1",
            o => o.ApiKey = "two words",
            o => o.ApiKey = "k\u00e9y",
            o => o.HmacSecret = "",
            o => o.HmacSecret = null!,
            o => o.HmacKeyVersion = "v0",
            o => o.DefaultCountryIso = "IDN",
            o => o.DefaultCountryIso = "1D",
            o => o.IdempotencyKeyPrefix = "a b",
            o => o.IdempotencyKeyPrefix = new string('a', 65),
        })
        {
            var options = TestData.Options();
            change(options);
            var error = Assert.Throws<ArgusConfigurationException>(options.Validate);
            TestData.AssertNoLeaks(error.ToString());
            Assert.Throws<ArgusConfigurationException>(() => new ArgusClient(options));
        }
        Assert.Throws<ArgumentNullException>(() => new ArgusClient(null!));
        Assert.Equal("ID", Normalize(o => o.DefaultCountryIso = " id ").DefaultCountryIso);
        Assert.Equal(64, Normalize(o => o.IdempotencyKeyPrefix = new string('a', 64)).IdempotencyKeyPrefix!.Length);
    }

    [Fact]
    public void Secrets_are_never_printed()
    {
        var options = TestData.Options();
        options.HmacKeyVersion = "v3";
        using var client = new ArgusClient(options);
        foreach (var text in new[]
        {
            options.ToString(),
            $"{options}",
            client.ToString(),
            client.EffectiveOptions.ToString(),
            JsonSerializer.Serialize(options),
            JsonSerializer.Serialize(client.EffectiveOptions),
        })
        {
            TestData.AssertNoLeaks(text);
            Assert.Contains(ArgusSdk.Redacted, text, StringComparison.Ordinal);
            Assert.Contains("v3", text, StringComparison.Ordinal);
        }
        Assert.DoesNotContain("hunter2", new ArgusClientOptions { BaseUrl = "https://user:hunter2@example.com" }.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Options_can_be_read_from_json()
    {
        var options = JsonSerializer.Deserialize<ArgusClientOptions>("""{"ApiKey":"k","HmacSecret":"s","EvaluateTimeout":"00:00:00.700"}""")!;
        Assert.Equal(("k", "s"), (options.ApiKey, options.HmacSecret));
        Assert.Equal(TimeSpan.FromMilliseconds(700), options.EvaluateTimeout);
    }

    [Fact]
    public void The_client_keeps_a_copy()
    {
        var options = TestData.Options();
        using var client = new ArgusClient(options);
        options.BaseUrl = "https://elsewhere.example.com";
        client.EffectiveOptions.BaseUrl = "https://elsewhere.example.com";
        Assert.Equal(ArgusClientOptions.DefaultBaseUrl, client.EffectiveOptions.BaseUrl);
    }

    [Fact]
    public void A_disabled_client_accepts_anything()
    {
        using var client = new ArgusClient(new ArgusClientOptions
        {
            Disabled = true,
            BaseUrl = "::",
            HmacKeyVersion = "nonsense",
            DefaultCountryIso = "???",
        });
        Assert.True(client.EffectiveOptions.Disabled);
    }

    [Fact]
    public void Fail_open_reasons_match_the_canonical_cross_sdk_contract()
    {
        var expected = new[]
        {
            ("BreakerOpen", "breaker_open"),
            ("Canceled", "canceled"),
            ("Disabled", "disabled"),
            ("InternalError", "internal_error"),
            ("InvalidDecisionId", "invalid_decision_id"),
            ("InvalidEventType", "invalid_event_type"),
            ("InvalidIp", "invalid_ip"),
            ("InvalidResponse", "invalid_response"),
            ("MissingDecisionId", "missing_decision_id"),
            ("RateLimited", "rate_limited"),
            ("TransportError", "transport_error"),
        };

        var actual = typeof(ArgusReasons)
            .GetFields(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static)
            .OrderBy(f => f.Name, StringComparer.Ordinal)
            .Select(f => (f.Name, (string)f.GetRawConstantValue()!))
            .ToArray();

        Assert.Equal(expected, actual);
    }

    private static ArgusClientOptions Normalize(Action<ArgusClientOptions> change)
    {
        var options = TestData.Options();
        change(options);
        return options.Normalized();
    }
}
