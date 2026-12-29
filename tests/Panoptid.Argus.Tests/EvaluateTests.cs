using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Panoptid.Argus.Tests.Support;
using Xunit;

namespace Panoptid.Argus.Tests;

public sealed class EvaluateTests
{
    private static readonly RequestDelegate Allow = StubServer.Reply(200, TestData.AllowBody);

    private static readonly JsonSerializerOptions CamelIgnoreNullJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    [Fact]
    public async Task The_request_on_the_wire()
    {
        await using var f = await Fixture.StartAsync(Allow, o => o.IdempotencyKeyPrefix = "shop:");
        var decision = await f.Client.EvaluateOtpSendAsync(TestData.FullRequest());
        Assert.False(decision.FailOpen, decision.Error?.Message);

        var request = f.Server.Last;
        Assert.Equal(("POST", "/v1/evaluate"), (request.Method, request.Target));
        Assert.Equal("Bearer " + TestData.ApiKey, request.Header("Authorization"));
        Assert.Equal("application/json", request.Header("Content-Type"));
        Assert.Equal("application/json", request.Header("Accept"));
        Assert.Equal("shop:otp-1", request.Header("Idempotency-Key"));
        Assert.Equal("argus-dotnet/" + ArgusSdk.Version, request.Header("User-Agent"));
        Assert.Null(request.Header("Expect"));
        Assert.Null(request.Header("Cookie"));

        var expected = JsonNode.Parse($$"""
            {
              "event_id": "evt_1", "event_type": "otp.send", "occurred_at": "2026-12-20T12:00:00.000Z", "ip": "203.0.113.42",
              "entities": {"phone_hash": "{{TestData.PhoneHash}}", "account_hash": "{{TestData.AccountHash}}", "device_hash": "{{TestData.DeviceHash}}"},
              "attributes": {"phone_country_iso": "US", "phone_prefix": "+12025", "channel": "sms"},
              "signals": {"ja4": "{{TestData.Ja4}}",
                "attestation": {"status": "pass", "provider": "play_integrity", "verified_at": "2026-12-20T11:59:00.000Z"} }
            }
            """)!;
        Assert.Equal(expected.ToJsonString(), JsonNode.Parse(request.Body)!.ToJsonString());
        TestData.AssertNoLeaks(request.Body);
        TestData.AssertNoLeaks(f.Logs.ToString());
    }

    [Fact]
    public async Task Empty_groups_are_omitted()
    {
        await using var f = await Fixture.StartAsync(Allow);
        await f.Client.EvaluateLoginAttemptAsync(new EvaluateRequest { IpAddress = "2001:DB8:0:0::1" });

        var request = f.Server.Last;
        Assert.Matches(
            """\A\{"event_id":"evt_[0-9a-f]{24}","event_type":"auth\.login_attempt","occurred_at":"2026-12-20T12:00:00\.000Z","ip":"2001:db8::1"\}\z""",
            request.Body);
        Assert.Null(request.Header("Idempotency-Key"));
    }

    [Fact]
    public async Task The_whole_response_is_parsed()
    {
        await using var f = await Fixture.StartAsync(StubServer.Reply(200, $$"""
            {
              "decision_id": "{{TestData.DecisionId}}", "decision": "challenge", "ruleset_version": "2026-12-11.1",
              "reasons": ["low_prefix_verify_rate"],
              "shadow": {"decision": "block", "matched_rules": [{"rule_id": "r1", "action": "block", "reason_code": "burst"}]},
              "degraded": true, "degraded_components": ["state_store"], "degraded_signals": ["ja4_absent"],
              "enrichment": {"ip_country_iso": "DE", "asn": 4294967295, "net_type": "hosting", "is_tor": true},
              "fail_open": true, "fail_open_reason": "spoofed", "added_later": {"ignored": 1}
            }
            """));
        var decision = await f.EvaluateAsync();

        Assert.Equal(ArgusVerdict.Challenge, decision.Verdict);
        Assert.Equal((false, true, false), (decision.IsAllowed, decision.IsChallenged, decision.IsBlocked));
        Assert.Equal((TestData.DecisionId, "2026-12-11.1"), (decision.DecisionId, decision.RulesetVersion));
        Assert.Equal(new[] { "low_prefix_verify_rate" }, decision.Reasons);
        Assert.Equal(ArgusVerdict.Block, decision.Shadow.Verdict);
        var rule = Assert.Single(decision.Shadow.MatchedRules);
        Assert.Equal(("r1", ArgusVerdict.Block, "burst"), (rule.RuleId, rule.Action, rule.ReasonCode));
        Assert.True(decision.Degraded);
        Assert.Equal(new[] { "state_store" }, decision.DegradedComponents);
        Assert.Equal(new[] { "ja4_absent" }, decision.DegradedSignals);
        var enrichment = decision.Enrichment;
        Assert.Equal(("DE", 4294967295L, "hosting", true), (enrichment.IpCountryIso, enrichment.Asn, enrichment.NetType, enrichment.IsTor));
        // Only the SDK itself may claim that a decision failed open.
        Assert.Equal((false, null, null), (decision.FailOpen, decision.FailOpenReason, decision.Error));

        // Applications keep the decision in a session, next to the code they sent.
        var stored = JsonSerializer.Serialize(decision);
        Assert.Equal(stored, JsonSerializer.Serialize(JsonSerializer.Deserialize<ArgusDecision>(stored)));
        Assert.Contains("\"decision\":\"challenge\"", stored, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Missing_response_fields_never_give_null_collections()
    {
        await using var f = await Fixture.StartAsync(StubServer.Reply(200, """{"decision":"block","reasons":null,"shadow":null,"enrichment":null}"""));
        var decision = await f.EvaluateAsync();
        Assert.True(decision.IsBlocked);
        Assert.Empty(decision.Reasons);
        Assert.Empty(decision.Shadow.MatchedRules);
        Assert.Empty(decision.DegradedComponents);
        Assert.Empty(decision.DegradedSignals);
        Assert.NotNull(decision.Enrichment);
    }

    private static readonly Dictionary<string, (RequestDelegate Handler, string Reason, int? Status, ArgusLogLevel Level, string Log)> Failures = new()
    {
        ["500"] = (StubServer.Reply(500, """{"title":"Internal Server Error","status":500}"""), "http_500", 500, ArgusLogLevel.Warning, "Internal Server Error"),
        ["503 without a body"] = (StubServer.Reply(503), "http_503", 503, ArgusLogLevel.Warning, ""),
        ["401"] = (StubServer.Reply(401, """{"title":"Unauthorized"}"""), "http_401", 401, ArgusLogLevel.Error, "MISCONFIGURATION"),
        ["403"] = (StubServer.Reply(403), "http_403", 403, ArgusLogLevel.Error, "MISCONFIGURATION"),
        ["404"] = (StubServer.Reply(404, "404 page not found"), "http_404", 404, ArgusLogLevel.Error, "MISCONFIGURATION"),
        ["409"] = (StubServer.Reply(409, """{"title":"Idempotency Conflict"}"""), "http_409", 409, ArgusLogLevel.Error, "Idempotency Conflict"),
        ["422 for clock skew"] = (
            StubServer.Reply(422, """
                {"type":"https://argus.example/problems/validation-failed","title":"Validation Failed","status":422,
                 "errors":[{"field":"occurred_at","code":"out_of_range","message":"m"}]}
                """),
            "http_422", 422, ArgusLogLevel.Error, "synchronize it (NTP)"),
        ["429"] = (StubServer.Reply(429, "", ("Retry-After", "1")), ArgusReasons.RateLimited, 429, ArgusLogLevel.Warning, "rate limited"),
        ["204"] = (StubServer.Reply(204), "http_204", 204, ArgusLogLevel.Warning, ""),
        ["HTML page"] = (StubServer.Reply(200, "<html>Welcome to the hotel Wi-Fi</html>"), ArgusReasons.InvalidResponse, 200, ArgusLogLevel.Warning, ""),
        ["empty body"] = (StubServer.Reply(200), ArgusReasons.InvalidResponse, 200, ArgusLogLevel.Warning, ""),
        ["null"] = (StubServer.Reply(200, "null"), ArgusReasons.InvalidResponse, 200, ArgusLogLevel.Warning, ""),
        ["unrelated JSON"] = (StubServer.Reply(200, """{"status":"ok"}"""), ArgusReasons.InvalidResponse, 200, ArgusLogLevel.Warning, ""),
        ["wrong type"] = (StubServer.Reply(200, """{"decision":7}"""), ArgusReasons.InvalidResponse, 200, ArgusLogLevel.Warning, ""),
        ["deep nesting"] = (StubServer.Reply(200, new string('[', 100_000)), ArgusReasons.InvalidResponse, 200, ArgusLogLevel.Warning, ""),
        ["unknown verdict"] = (StubServer.Reply(200, """{"decision":"review"}"""), ArgusReasons.InvalidResponse, null, ArgusLogLevel.Warning, "unknown verdict"),
        ["connection reset"] = (StubServer.Abort, ArgusReasons.TransportError, null, ArgusLogLevel.Warning, ""),
        ["truncated body"] = (
            async context =>
            {
                context.Response.ContentLength = 1000;
                await context.Response.WriteAsync("{\"decision\":");
                await context.Response.Body.FlushAsync();
                context.Abort();
            },
            ArgusReasons.TransportError, null, ArgusLogLevel.Warning, ""),
    };

    public static TheoryData<string> FailureNames => new(Failures.Keys);

    [Theory]
    [MemberData(nameof(FailureNames))]
    public async Task Every_failure_fails_open(string name)
    {
        var (handler, reason, status, level, log) = Failures[name];
        await using var f = await Fixture.StartAsync(handler);
        var decision = await f.Client.EvaluateOtpSendAsync(TestData.FullRequest());

        Assert.True(decision is { IsAllowed: true, FailOpen: true, Degraded: true, DecisionId: null });
        Assert.Equal(reason, decision.FailOpenReason);
        Assert.Equal(("evaluate", reason, status), (decision.Error!.Operation, decision.Error.Reason, decision.Error.StatusCode));
        Assert.Equal(1, f.Logs.Count(level, log));
        Assert.Equal(1, f.Logs.Count(ArgusLogLevel.Warning) + f.Logs.Count(ArgusLogLevel.Error));
        TestData.AssertNoLeaks(decision.Error + f.Logs.ToString());
    }

    [Fact]
    public async Task Error_responses_are_parsed()
    {
        await using var f = await Fixture.StartAsync(Failures["422 for clock skew"].Handler);
        var problem = (await f.EvaluateAsync()).Error!.Problem!;
        Assert.Equal(("https://argus.example/problems/validation-failed", "Validation Failed", 422), (problem.Type, problem.Title, problem.Status));
        var error = Assert.Single(problem.Errors);
        Assert.Equal(("occurred_at", "out_of_range", "m"), (error.Field, error.Code, error.Message));
    }

    [Fact]
    public async Task A_server_that_echoes_secrets_does_not_put_them_into_the_log()
    {
        await using var f = await Fixture.StartAsync(StubServer.Reply(
            400, $$"""{"title":"Bad request {{TestData.ApiKey}} {{TestData.Phone}}\r\nforged"}"""));
        var decision = await f.Client.EvaluateOtpSendAsync(TestData.FullRequest());
        TestData.AssertNoLeaks(decision.Error!.Message + f.Logs);
        Assert.Contains("Bad request", decision.Error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain('\r', f.Logs.ToString());
    }

    [Theory]
    [InlineData("203.0.113.42")]
    [InlineData("2001:db8::1")]
    public async Task Http_error_titles_redact_the_request_ip_and_arg_tokens(string ip)
    {
        const string leakedToken = "arg_test_0123456789";
        var escaped = Uri.EscapeDataString(ip);
        var body = $$"""{"title":"Rejected {{ip.ToUpperInvariant()}} ({{escaped}}) token {{leakedToken}}","status":500}""";
        await using var f = await Fixture.StartAsync(StubServer.Reply(500, body));

        var decision = await f.Client.EvaluateOtpSendAsync(new EvaluateRequest { IpAddress = ip });
        Assert.True(decision.FailOpen);
        Assert.Equal("http_500", decision.FailOpenReason);
        Assert.DoesNotContain(ip, decision.Error!.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(escaped, decision.Error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(leakedToken, decision.Error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(ip, decision.Error.ToString(), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(leakedToken, decision.Error.ToString(), StringComparison.Ordinal);
        Assert.Contains(ArgusSdk.Redacted, decision.Error.Message, StringComparison.Ordinal);

        var logs = f.Logs.ToString();
        Assert.DoesNotContain(ip, logs, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(escaped, logs, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(leakedToken, logs, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("203.0.113.42")]
    [InlineData("2001:db8::1")]
    public async Task Transport_errors_redact_the_request_ip_for_evaluate(string ip)
    {
        var escaped = Uri.EscapeDataString(ip);
        using var http = new HttpClient(new DelegateHandler(_ =>
            throw new HttpRequestException($"cannot evaluate {ip.ToUpperInvariant()} ({escaped})")));
        await using var f = await Fixture.StartAsync(Allow, replace: d => d.HttpClient = http);

        var decision = await f.Client.EvaluateOtpSendAsync(new EvaluateRequest { IpAddress = ip });
        Assert.Equal(ArgusReasons.TransportError, decision.FailOpenReason);
        Assert.Null(decision.Error!.InnerException);
        Assert.DoesNotContain(ip, decision.Error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(escaped, decision.Error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(ip, decision.Error.ToString(), StringComparison.OrdinalIgnoreCase);
        Assert.Contains(ArgusSdk.Redacted, decision.Error.Message, StringComparison.Ordinal);

        var logs = f.Logs.ToString();
        Assert.DoesNotContain(ip, logs, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(escaped, logs, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(301)]
    [InlineData(302)]
    [InlineData(307)]
    [InlineData(308)]
    public async Task Redirects_are_never_followed(int status)
    {
        await using var elsewhere = await StubServer.StartAsync(Allow);
        await using var f = await Fixture.StartAsync(StubServer.Reply(status, "", ("Location", elsewhere.Url + "/v1/evaluate")));
        await f.ExpectAsync("http_" + status, reached: true);
        Assert.Equal(0, elsewhere.RequestCount);
        Assert.Equal(1, f.Logs.Count(ArgusLogLevel.Warning, "redirect refused"));
    }

    [Fact]
    public async Task A_custom_client_that_follows_redirects_is_not_trusted()
    {
        await using var elsewhere = await StubServer.StartAsync(StubServer.Reply(200, """{"decision":"block"}"""));
        using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = true });
        await using var f = await Fixture.StartAsync(
            StubServer.Reply(307, "", ("Location", elsewhere.Url + "/v1/evaluate")),
            replace: d => d.HttpClient = http);
        await f.ExpectAsync(ArgusReasons.InvalidResponse, reached: true);
        Assert.Contains("AllowAutoRedirect", f.Logs.ToString(), StringComparison.Ordinal);
        Assert.Null(elsewhere.Last.Header("Authorization"));
    }

    [Fact]
    public async Task The_configured_timeout_applies()
    {
        await using var f = await Fixture.StartAsync(StubServer.Hang, o => o.EvaluateTimeout = TimeSpan.FromMilliseconds(50));
        var task = f.EvaluateAsync();
        Assert.Same(task, await Task.WhenAny(task, Task.Delay(5000)));
        var decision = await task;
        Assert.Equal(ArgusReasons.TransportError, decision.FailOpenReason);
        Assert.IsType<TimeoutException>(decision.Error!.InnerException);
        Assert.Equal(1, f.Logs.Count(ArgusLogLevel.Warning, "no answer within"));
    }

    [Fact]
    public async Task The_timeout_covers_the_body()
    {
        await using var f = await Fixture.StartAsync(
            async context =>
            {
                await context.Response.WriteAsync("{\"decision\":");
                await context.Response.Body.FlushAsync();
                await StubServer.Hang(context);
            },
            o => o.EvaluateTimeout = TimeSpan.FromMilliseconds(200));
        var task = f.EvaluateAsync();
        Assert.Same(task, await Task.WhenAny(task, Task.Delay(5000)));
        Assert.Equal(ArgusReasons.TransportError, (await task).FailOpenReason);
    }

    [Fact]
    public async Task The_callers_token_is_honoured()
    {
        await using var f = await Fixture.StartAsync(StubServer.Hang);
        using var source = new CancellationTokenSource(50);
        var task = f.Client.EvaluateOtpSendAsync(new EvaluateRequest { IpAddress = TestData.Ip }, source.Token);
        Assert.Same(task, await Task.WhenAny(task, Task.Delay(5000)));
        var decision = await task; // an evaluation never throws, not even for this
        Assert.Equal(ArgusReasons.Canceled, decision.FailOpenReason);
        Assert.IsAssignableFrom<OperationCanceledException>(decision.Error!.InnerException);
        // A user who leaves is not worth a warning.
        Assert.Equal((0, 1), (f.Logs.Count(ArgusLogLevel.Warning), f.Logs.Count(ArgusLogLevel.Debug, "cancellation token")));
    }

    [Fact]
    public async Task Invalid_input_is_not_sent()
    {
        await using var f = await Fixture.StartAsync(Allow);
        var bad = new[] { null, "", "  ", "203.0.113.42:51234", "203.0.113", "fe80::1%eth0", "example.com", "203.0.113.42/24" };
        foreach (var ip in bad)
        {
            var decision = await f.Client.EvaluateOtpSendAsync(new EvaluateRequest { IpAddress = ip });
            Assert.Equal((true, ArgusReasons.InvalidIp), (decision.FailOpen, decision.FailOpenReason));
        }
        Assert.Equal(bad.Length, f.Logs.Count(ArgusLogLevel.Warning, ArgusReasons.InvalidIp));

        var unknown = await f.Client.EvaluateAsync((EvaluateEventType)99, new EvaluateRequest { IpAddress = TestData.Ip });
        Assert.Equal(ArgusReasons.InvalidEventType, unknown.FailOpenReason);
        var missing = await f.Client.EvaluateOtpSendAsync(null!);
        Assert.Equal((true, ArgusReasons.InternalError), (missing.IsAllowed, missing.FailOpenReason));
        Assert.Equal(0, f.Server.RequestCount);
    }

    [Theory]
    [InlineData(" 203.0.113.42\n", "203.0.113.42")]
    [InlineData("::ffff:198.51.100.10", "198.51.100.10")]
    [InlineData("2001:0DB8::0001", "2001:db8::1")]
    public async Task The_address_is_canonical(string ip, string expected)
    {
        await using var f = await Fixture.StartAsync(Allow);
        await f.Client.EvaluateOtpSendAsync(new EvaluateRequest { IpAddress = ip });
        Assert.Equal(expected, Body(f)["ip"]!.GetValue<string>());
    }

    private static readonly Dictionary<string, (EvaluateRequest Request, string Expected)> OptionalValues = new()
    {
        ["unknown channel"] = (new() { Channel = (ArgusChannel)99 }, ""),
        ["channel"] = (new() { Channel = ArgusChannel.WhatsApp }, "\"attributes\":{\"channel\":\"whatsapp\"}"),
        ["malformed JA4"] = (new() { Ja4 = "T13D1516H2_8daaf6152771" }, ""),
        ["upper-case JA4"] = (new() { Ja4 = TestData.Ja4.ToUpperInvariant() }, ""),
        ["JA4 is trimmed"] = (new() { Ja4 = " " + TestData.Ja4 + "\n" }, "\"signals\":{\"ja4\":\"" + TestData.Ja4 + "\"}"),
        ["empty attestation"] = (new() { Attestation = new() }, ""),
        ["unknown attestation status"] = (
            new() { Ja4 = TestData.Ja4, Attestation = new() { Status = (AttestationStatus)99, Provider = AttestationProvider.Custom } },
            "\"signals\":{\"ja4\":\"" + TestData.Ja4 + "\"}"),
        ["unknown attestation provider"] = (
            new() { Attestation = new() { Status = AttestationStatus.Fail, Provider = (AttestationProvider)99 } },
            "\"signals\":{\"attestation\":{\"status\":\"fail\"}}"),
        ["attestation without a status"] = (
            new() { Attestation = new() { Provider = AttestationProvider.AppAttest } },
            "\"signals\":{\"attestation\":{\"status\":\"none\",\"provider\":\"app_attest\"}}"),
        ["attestation time in another zone"] = (
            new() { Attestation = new() { Status = AttestationStatus.Pass, VerifiedAt = new(2026, 12, 20, 14, 59, 0, TimeSpan.FromHours(3)) } },
            "\"signals\":{\"attestation\":{\"status\":\"pass\",\"verified_at\":\"2026-12-20T11:59:00.000Z\"}}"),
        ["blank identifiers"] = (new() { PhoneNumber = " ", AccountId = "\t", DeviceId = "\n" }, ""),
        ["invalid phone"] = (new() { PhoneNumber = "12" }, ""),
        ["invalid phone keeps the country"] = (new() { PhoneNumber = "12", PhoneCountryIso = "id" }, "\"attributes\":{\"phone_country_iso\":\"ID\"}"),
        ["invalid country"] = (new() { PhoneCountryIso = "IDN" }, ""),
        ["market country is normalized"] = (new() { MarketCountryIso = " id " }, "\"attributes\":{\"market_country_iso\":\"ID\"}"),
        ["invalid market country"] = (new() { MarketCountryIso = "IDN" }, ""),
    };

    public static TheoryData<string> OptionalValueNames => new(OptionalValues.Keys);

    [Theory]
    [MemberData(nameof(OptionalValueNames))]
    public async Task Invalid_optional_values_are_dropped(string name)
    {
        var (request, expected) = OptionalValues[name];
        await using var f = await Fixture.StartAsync(Allow);
        request.IpAddress = TestData.Ip;
        Assert.False((await f.Client.EvaluateOtpSendAsync(request)).FailOpen);
        Assert.EndsWith(
            "\"ip\":\"" + TestData.Ip + "\"" + (expected.Length > 0 ? "," : "") + expected + "}",
            f.Server.Last.Body,
            StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("ID", 0, "0812-0000-0123", null, "+62812", "ID")]
    [InlineData("ID", 0, "0912 345 678", "vn", "+84912", "VN")] // the country of the call beats the default
    [InlineData("ID", 0, "0812-0000-0123", "??", "+62812", "ID")] // an invalid one falls back
    [InlineData(null, 0, "+77000000123", "RU", "+77000", "KZ")] // the number beats the stated country
    [InlineData(null, 2, "+18095550100", null, "+18", "DO")] // short prefixes keep the full resolution
    [InlineData(null, 15, TestData.Phone, null, "+1202555", "US")] // never more than seven digits
    [InlineData(null, 0, "+99912345678", null, "+99912", null)] // the prefix is sent without a known country
    [InlineData(null, 0, "+99912345678", "XK", "+99912", "XK")] // the stated country helps when the prefix is unknown
    [InlineData(null, 7, "+6831234", null, "+683", "NU")] // the last four digits are never sent
    [InlineData(null, 7, "+68312345", null, "+6831", "NU")]
    [InlineData(null, 0, "+6831234", null, "+683", "NU")]
    [InlineData("US", 0, "(202) 555-0100", null, "+12025", "US")] // a national number, not Egypt
    public async Task Phone_attributes(string? defaultCountry, int digits, string phone, string? country, string prefix, string? iso)
    {
        await using var f = await Fixture.StartAsync(Allow, o =>
        {
            o.DefaultCountryIso = defaultCountry;
            o.PhonePrefixDigits = digits;
        });
        await f.Client.EvaluateOtpSendAsync(new EvaluateRequest { IpAddress = TestData.Ip, PhoneNumber = phone, PhoneCountryIso = country });
        var body = Body(f);
        Assert.Matches("^v1:[0-9a-f]{64}$", body["entities"]!["phone_hash"]!.GetValue<string>());
        Assert.Equal(prefix, body["attributes"]!["phone_prefix"]!.GetValue<string>());
        Assert.Equal(iso, body["attributes"]!["phone_country_iso"]?.GetValue<string>());
    }

    [Fact]
    public async Task Market_country_is_strictly_opt_in()
    {
        await using var f = await Fixture.StartAsync(Allow, o => o.DefaultCountryIso = "ID");

        // Omitting MarketCountryIso never derives it from DefaultCountryIso or PhoneNumber.
        await f.Client.EvaluateOtpSendAsync(new EvaluateRequest { IpAddress = TestData.Ip, PhoneNumber = "0812-0000-0123" });
        Assert.DoesNotContain("market_country_iso", f.Server.Last.Body, StringComparison.Ordinal);

        // Explicit MarketCountryIso is normalized independently of the phone country.
        var req = new EvaluateRequest
        {
            IpAddress = TestData.Ip,
            PhoneNumber = "+491701234567",
            MarketCountryIso = " id ",
            Channel = ArgusChannel.Sms,
        };
        await f.Client.EvaluateOtpSendAsync(req);
        var body = Body(f);
        Assert.Equal("DE", body["attributes"]!["phone_country_iso"]?.GetValue<string>());
        Assert.Equal("ID", body["attributes"]!["market_country_iso"]?.GetValue<string>());
        Assert.Equal("sms", body["attributes"]!["channel"]?.GetValue<string>());
        Assert.Contains("MarketCountryIso =  id ", req.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("491701234567", req.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(ArgusChannel.Sms, "sms", 0)]
    [InlineData(ArgusChannel.WhatsApp, "whatsapp", 1)]
    [InlineData(ArgusChannel.Voice, "voice", 2)]
    [InlineData(ArgusChannel.Email, "email", 3)]
    [InlineData(ArgusChannel.Telegram, "telegram", 6)]
    [InlineData(ArgusChannel.Viber, "viber", 7)]
    [InlineData(ArgusChannel.FlashCall, "flashcall", 8)]
    [InlineData(ArgusChannel.Push, "push", 9)]
    [InlineData(ArgusChannel.Rcs, "rcs", 10)]
    [InlineData(ArgusChannel.Line, "line", 11)]
    [InlineData(ArgusChannel.Zalo, "zalo", 12)]
    [InlineData(ArgusChannel.WeChat, "wechat", 13)]
    [InlineData(ArgusChannel.KakaoTalk, "kakaotalk", 14)]
    public async Task Well_known_delivery_channels_are_serialized(ArgusChannel channel, string expectedWire, int expectedOrdinal)
    {
        Assert.Equal(expectedOrdinal, (int)channel);
        await using var f = await Fixture.StartAsync(Allow);
        var decision = await f.Client.EvaluateOtpSendAsync(new EvaluateRequest { IpAddress = TestData.Ip, Channel = channel });
        Assert.False(decision.FailOpen, decision.Error?.Message);
        Assert.Equal(expectedWire, Body(f)["attributes"]!["channel"]!.GetValue<string>());
        Assert.Equal(0, f.Logs.Count(ArgusLogLevel.Warning));
    }

    [Fact]
    public async Task Deprecated_surface_channels_remain_wire_compatible_in_v1()
    {
#pragma warning disable CS0618 // Intentional v1.x backwards-compatibility coverage.
        var pairs = new (ArgusChannel Channel, string Wire, int Ordinal)[]
        {
            (ArgusChannel.Web, "web", 4),
            (ArgusChannel.Mobile, "mobile", 5),
        };
#pragma warning restore CS0618

        await using var f = await Fixture.StartAsync(Allow);
        foreach (var (channel, wire, ordinal) in pairs)
        {
            Assert.Equal(ordinal, (int)channel);
            var decision = await f.Client.EvaluateLoginAttemptAsync(new EvaluateRequest { IpAddress = TestData.Ip, Channel = channel });
            Assert.False(decision.FailOpen, decision.Error?.Message);
            Assert.Equal(wire, Body(f)["attributes"]!["channel"]!.GetValue<string>());
        }
    }

    public static TheoryData<string, string> ValidCustomChannels => new()
    {
        { "vk", "vk" },
        { "Telegram-Gateway", "telegram-gateway" },
        { "  Telegram-Gateway \t\n", "telegram-gateway" },
        { "zalo", "zalo" },
        { "max", "max" },
        { "signal", "signal" },
        { "a0", "a0" },
        { "a_", "a_" },
        { "a-", "a-" },
        { "a" + new string('b', 31), "a" + new string('b', 31) },
    };

    [Theory]
    [MemberData(nameof(ValidCustomChannels))]
    public async Task Valid_custom_channels_are_normalized_and_take_precedence(string raw, string expected)
    {
        await using var f = await Fixture.StartAsync(Allow);
        var request = new EvaluateRequest
        {
            IpAddress = TestData.Ip,
            Channel = ArgusChannel.Sms,
            CustomChannel = raw,
        };
        var decision = await f.Client.EvaluateOtpSendAsync(request);
        Assert.False(decision.FailOpen, decision.Error?.Message);
        Assert.Equal(expected, Body(f)["attributes"]!["channel"]!.GetValue<string>());
        Assert.Equal(0, f.Logs.Count(ArgusLogLevel.Warning));
        Assert.Contains("CustomChannel = " + expected, request.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   \t\n")]
    public async Task Blank_custom_channel_falls_back_to_enum_channel(string? customChannel)
    {
        await using var f = await Fixture.StartAsync(Allow);
        var decision = await f.Client.EvaluateOtpSendAsync(new EvaluateRequest
        {
            IpAddress = TestData.Ip,
            Channel = ArgusChannel.Telegram,
            CustomChannel = customChannel,
        });
        Assert.False(decision.FailOpen, decision.Error?.Message);
        Assert.Equal("telegram", Body(f)["attributes"]!["channel"]!.GetValue<string>());
        Assert.Equal(0, f.Logs.Count(ArgusLogLevel.Warning));
    }

    public static TheoryData<string> InvalidCustomChannels => new()
    {
        "a",
        "__empty__",
        "-sms",
        "sms/wa",
        "sms!",
        "sms wa",
        "1sms",
        "a" + new string('b', 32),
        "\u0442\u0435\u0441\u0442",
        "\u212Ams",
        "\0vk",
        TestData.Phone,
    };

    [Theory]
    [MemberData(nameof(InvalidCustomChannels))]
    public async Task Invalid_custom_channel_is_omitted_without_fallback_and_warns(string raw)
    {
        await using var f = await Fixture.StartAsync(Allow);
        var request = new EvaluateRequest
        {
            IpAddress = TestData.Ip,
            Channel = ArgusChannel.Sms,
            CustomChannel = raw,
        };
        var decision = await f.Client.EvaluateOtpSendAsync(request);
        Assert.False(decision.FailOpen, decision.Error?.Message);
        Assert.Null(Body(f)["attributes"]);
        Assert.Equal(1, f.Logs.Count(ArgusLogLevel.Warning, "invalid CustomChannel omitted"));
        Assert.Contains("CustomChannel = " + ArgusSdk.Redacted, request.ToString(), StringComparison.Ordinal);
        TestData.AssertNoLeaks(request.ToString());
        TestData.AssertNoLeaks(f.Logs.ToString());
    }

    private static readonly string Long = new('x', 129);

    public static TheoryData<string, string, string, string> Tokens => new()
    {
        { "", " id-1 ", "id-1", "id-1" },
        { "", Long[..128], Long[..128], Long[..128] },
        { "", Long, Sha256(Long), Sha256(Long) },
        { "", "a\r\nX-Admin: 1", Sha256("a\r\nX-Admin: 1"), Sha256("a\r\nX-Admin: 1") }, // header injection
        { "", "a\0b", Sha256("a\0b"), Sha256("a\0b") },
        { "", "caf\u00e9", "caf\u00e9", Sha256("caf\u00e9") }, // fine in JSON, not in a header
        { "shop:", "id-1", "id-1", "shop:id-1" },
        { "shop:", Long[..125], Long[..125], "shop:" + Sha256("shop:" + Long[..125]) }, // the prefix pushes it over the limit
    };

    [Theory]
    [MemberData(nameof(Tokens), DisableDiscoveryEnumeration = true)]
    public async Task Ids_and_idempotency_keys_are_made_safe(string prefix, string raw, string eventId, string key)
    {
        await using var f = await Fixture.StartAsync(Allow, o => o.IdempotencyKeyPrefix = prefix);
        var decision = await f.Client.EvaluateOtpSendAsync(new EvaluateRequest { IpAddress = TestData.Ip, EventId = raw, IdempotencyKey = raw });
        Assert.False(decision.FailOpen, decision.Error?.Message);
        Assert.Equal(eventId, Body(f)["event_id"]!.GetValue<string>());
        Assert.Equal(key, f.Server.Last.Header("Idempotency-Key"));
        Assert.Null(f.Server.Last.Header("X-Admin"));
    }

    [Fact]
    public async Task A_lone_surrogate_does_not_break_the_request()
    {
        await using var f = await Fixture.StartAsync(Allow);
        var decision = await f.Client.EvaluateOtpSendAsync(new EvaluateRequest
        {
            IpAddress = TestData.Ip,
            EventId = "a\ud800b",
            IdempotencyKey = "a\ud800b",
            AccountId = "a\ud800b",
        });
        Assert.False(decision.FailOpen, decision.Error?.Message);
        Assert.Matches("^[0-9a-f]{64}$", Body(f)["event_id"]!.GetValue<string>());
    }

    [Fact]
    public async Task Generated_event_ids_are_unique()
    {
        await using var f = await Fixture.StartAsync(Allow);
        var seen = new HashSet<string>();
        for (var i = 0; i < 20; i++)
        {
            await f.Client.EvaluateOtpSendAsync(new EvaluateRequest { IpAddress = TestData.Ip, EventId = " " });
            Assert.True(seen.Add(Body(f)["event_id"]!.GetValue<string>()));
        }
    }

    [Fact]
    public async Task The_time_of_the_event_can_be_stated()
    {
        await using var f = await Fixture.StartAsync(Allow);
        await f.Client.EvaluateOtpSendAsync(new EvaluateRequest
        {
            IpAddress = TestData.Ip,
            OccurredAt = new DateTimeOffset(2026, 12, 20, 13, 58, 1, 234, TimeSpan.FromHours(2)),
        });
        Assert.Equal("2026-12-20T11:58:01.234Z", Body(f)["occurred_at"]!.GetValue<string>());
    }

    [Fact]
    public async Task A_normalizer_that_throws_costs_only_the_phone_signals()
    {
        await using var f = await Fixture.StartAsync(Allow, replace: d => d.PhoneNormalizer = new FuncNormalizer(
            (_, _) => throw new InvalidOperationException("number " + TestData.Phone)));
        Assert.False((await f.Client.EvaluateOtpSendAsync(TestData.FullRequest())).FailOpen);
        Assert.Null(Body(f)["entities"]!["phone_hash"]);
        Assert.NotNull(Body(f)["entities"]!["account_hash"]);
        Assert.Equal(1, f.Logs.Count(ArgusLogLevel.Error, "phone normalizer"));
        TestData.AssertNoLeaks(f.Logs.ToString());
    }

    [Fact]
    public async Task The_result_of_a_normalizer_is_checked()
    {
        await using var f = await Fixture.StartAsync(Allow, replace: d => d.PhoneNormalizer = new FuncNormalizer((raw, _) => raw));
        await f.Client.EvaluateOtpSendAsync(new EvaluateRequest { IpAddress = TestData.Ip, PhoneNumber = "0812 0000 0123" });
        Assert.Null(Body(f)["entities"]);
        Assert.Null(Body(f)["attributes"]);
    }

    [Fact]
    public async Task Transport_errors_that_quote_the_request_are_masked()
    {
        using var http = new HttpClient(new DelegateHandler(request =>
            throw new HttpRequestException($"cannot send {request.Headers} for {TestData.Phone}")));
        await using var f = await Fixture.StartAsync(Allow, replace: d => d.HttpClient = http);
        var decision = await f.Client.EvaluateOtpSendAsync(TestData.FullRequest());
        Assert.Equal(ArgusReasons.TransportError, decision.FailOpenReason);
        TestData.AssertNoLeaks(decision.Error + f.Logs.ToString());
    }

    [Fact]
    public async Task A_logger_that_throws_is_survived()
    {
        await using var f = await Fixture.StartAsync(StubServer.Reply(500), replace: d => d.Logger = new BrokenLogger());
        Assert.Equal("http_500", (await f.Client.EvaluateOtpSendAsync(TestData.FullRequest())).FailOpenReason);
    }

    [Fact]
    public async Task A_clock_that_throws_is_survived()
    {
        await using var f = await Fixture.StartAsync(Allow, replace: d => d.Clock = () => throw new InvalidOperationException("no time"));
        var decision = await f.EvaluateAsync();
        Assert.Equal((true, ArgusReasons.InternalError), (decision.IsAllowed, decision.FailOpenReason));
        Assert.True(f.Logs.Count(ArgusLogLevel.Error, "unexpected exception") >= 1);
    }

    [Fact]
    public async Task A_disabled_client_does_nothing()
    {
        await using var client = new ArgusClient(new ArgusClientOptions { Disabled = true });
        var decision = await client.EvaluateOtpSendAsync(TestData.FullRequest());
        Assert.Equal((true, true, ArgusReasons.Disabled), (decision.IsAllowed, decision.FailOpen, decision.FailOpenReason));
        var result = await client.SendOtpVerifyAsync(TestData.DecisionId);
        Assert.Equal((false, true, ArgusReasons.Disabled), (result.Accepted, result.Skipped, result.Reason));
        Assert.False(client.TryQueueEvent(new OutcomeEvent(OutcomeType.OtpVerify, TestData.DecisionId)));
        Assert.Equal(ArgusReasons.Disabled, (await Assert.ThrowsAsync<ArgusException>(() => client.GetNetIntelAsync(TestData.Ip))).Reason);
        Assert.Equal(ArgusReasons.Disabled, (await Assert.ThrowsAsync<ArgusException>(() => client.LookupAsync(TestData.Ip))).Reason);
        Assert.Equal((false, ArgusReasons.Disabled), ((await client.HealthCheckAsync()).IsHealthy, (await client.HealthCheckAsync()).Reason));
        await client.FlushAsync();
    }

    [Fact]
    public async Task A_disposed_client_still_fails_open()
    {
        await using var f = await Fixture.StartAsync(Allow);
        f.Client.Dispose();
        f.Client.Dispose();
        Assert.Equal(ArgusReasons.InternalError, (await f.EvaluateAsync()).FailOpenReason);
        Assert.Equal(ArgusReasons.InternalError, (await f.Client.SendOtpVerifyAsync(TestData.DecisionId)).Reason);
        Assert.False(f.Client.TryQueueEvent(new OutcomeEvent(OutcomeType.OtpVerify, TestData.DecisionId)));
        Assert.False((await f.Client.HealthCheckAsync()).IsHealthy);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => f.Client.GetNetIntelAsync(TestData.Ip));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => f.Client.LookupAsync(TestData.Ip));
        Assert.Equal(0, f.Server.RequestCount);
    }

    [Fact]
    public void Requests_never_print_identifiers()
    {
        var request = TestData.FullRequest();
        request.IdempotencyKey = "otp:" + TestData.Phone;
        request.CustomChannel = TestData.Account;
        TestData.AssertNoLeaks(request.ToString());
        // The IP address of an end user is personal data too.
        Assert.DoesNotContain(TestData.Ip, request.ToString(), StringComparison.Ordinal);
        Assert.Contains("IpAddress = " + ArgusSdk.Redacted, request.ToString(), StringComparison.Ordinal);
        Assert.Contains("IpAddress = ,", new EvaluateRequest().ToString(), StringComparison.Ordinal);
        Assert.Contains("CustomChannel = ,", new EvaluateRequest().ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task EvaluateRequest_json_serialization_masks_sensitive_fields_without_affecting_wire_payload()
    {
        var request = TestData.FullRequest();
        request.MarketCountryIso = "ID";
        request.Context = new Dictionary<string, string?>
        {
            ["brand"] = "acme-secret-brand",
            ["empty_val"] = "",
            ["null_val"] = null,
        };

        var json = JsonSerializer.Serialize(request);
        TestData.AssertNoLeaks(json);
        Assert.DoesNotContain(TestData.Ip, json, StringComparison.Ordinal);
        Assert.DoesNotContain("acme-secret-brand", json, StringComparison.Ordinal);
        Assert.DoesNotContain("otp-1", json, StringComparison.Ordinal);

        using (var doc = JsonDocument.Parse(json))
        {
            var root = doc.RootElement;
            Assert.Equal(ArgusSdk.Redacted, root.GetProperty("IpAddress").GetString());
            Assert.Equal(ArgusSdk.Redacted, root.GetProperty("PhoneNumber").GetString());
            Assert.Equal(ArgusSdk.Redacted, root.GetProperty("AccountId").GetString());
            Assert.Equal(ArgusSdk.Redacted, root.GetProperty("DeviceId").GetString());
            Assert.Equal(ArgusSdk.Redacted, root.GetProperty("IdempotencyKey").GetString());
            Assert.Equal("ID", root.GetProperty("MarketCountryIso").GetString());
            Assert.Equal("sms", root.GetProperty("Channel").GetString());
            Assert.Equal(TestData.Ja4, root.GetProperty("Ja4").GetString());
            Assert.Equal("evt_1", root.GetProperty("EventId").GetString());
            var context = root.GetProperty("Context");
            Assert.Equal(ArgusSdk.Redacted, context.GetProperty("brand").GetString());
            Assert.Equal(string.Empty, context.GetProperty("empty_val").GetString());
            Assert.Equal(JsonValueKind.Null, context.GetProperty("null_val").ValueKind);
        }

        // Invalid CustomChannel values are masked too; deserialization refuses to corrupt round-trips.
        request.CustomChannel = TestData.Account;
        var invalidChannelJson = JsonSerializer.Serialize(request, CamelIgnoreNullJson);
        TestData.AssertNoLeaks(invalidChannelJson);
        using (var doc = JsonDocument.Parse(invalidChannelJson))
        {
            Assert.Equal(ArgusSdk.Redacted, doc.RootElement.GetProperty("customChannel").GetString());
        }
        Assert.Throws<NotSupportedException>(() => JsonSerializer.Deserialize<EvaluateRequest>(json));

        // Internal wire serialization for HTTP /v1/evaluate still sends exact canonical values and hashes.
        request.CustomChannel = null;
        await using var f = await Fixture.StartAsync(Allow);
        var decision = await f.Client.EvaluateOtpSendAsync(request);
        Assert.False(decision.FailOpen, decision.Error?.Message);
        var wire = Body(f);
        Assert.Equal(TestData.Ip, wire["ip"]!.GetValue<string>());
        Assert.Equal(TestData.PhoneHash, wire["entities"]!["phone_hash"]!.GetValue<string>());
        Assert.Equal(TestData.AccountHash, wire["entities"]!["account_hash"]!.GetValue<string>());
        Assert.Equal(TestData.DeviceHash, wire["entities"]!["device_hash"]!.GetValue<string>());
        Assert.Equal("acme-secret-brand", wire["attributes"]!["context"]!["brand"]!.GetValue<string>());
    }

    [Fact]
    public async Task Unnormalizable_phone_logs_throttled_warnings()
    {
        await using var f = await Fixture.StartAsync(Allow);
        for (var i = 0; i < 4; i++)
        {
            var d = await f.Client.EvaluateOtpSendAsync(new EvaluateRequest { IpAddress = TestData.Ip, PhoneNumber = "bad-phone-12345" });
            Assert.False(d.FailOpen);
        }
        Assert.Equal(1, f.Logs.Count(ArgusLogLevel.Warning, "phone number could not be normalized"));
        Assert.Equal(3, f.Logs.Count(ArgusLogLevel.Debug, "phone number could not be normalized"));
        Assert.DoesNotContain("12345", f.Logs.ToString(), StringComparison.Ordinal);

        // Blank/whitespace phone numbers do not warn.
        f.Clock.Advance(61);
        await f.Client.EvaluateOtpSendAsync(new EvaluateRequest { IpAddress = TestData.Ip, PhoneNumber = "   " });
        Assert.Equal(1, f.Logs.Count(ArgusLogLevel.Warning, "phone number could not be normalized"));

        // After the throttle window, another unnormalizable phone warns once more.
        await f.Client.EvaluateOtpSendAsync(new EvaluateRequest { IpAddress = TestData.Ip, PhoneNumber = "12" });
        Assert.Equal(2, f.Logs.Count(ArgusLogLevel.Warning, "phone number could not be normalized"));
    }

    [Fact]
    public async Task Synchronous_callers_with_a_synchronization_context_do_not_deadlock()
    {
        await using var f = await Fixture.StartAsync(Allow);
        ArgusDecision? decision = null;
        var thread = new Thread(() =>
        {
            SynchronizationContext.SetSynchronizationContext(new StuckContext());
#pragma warning disable xUnit1031 // blocking is the point of this test
            decision = f.EvaluateAsync().GetAwaiter().GetResult();
#pragma warning restore xUnit1031
        })
        { IsBackground = true };
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(20)), "deadlock");
        Assert.False(decision!.FailOpen);
    }

    private static JsonNode Body(Fixture f) => JsonNode.Parse(f.Server.Last.Body)!;

    private static string Sha256(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();

    private sealed class FuncNormalizer : IPhoneNormalizer
    {
        private readonly Func<string, string?, string?> _normalize;

        public FuncNormalizer(Func<string, string?, string?> normalize) => _normalize = normalize;

        public string? Normalize(string phoneNumber, string? countryIso) => _normalize(phoneNumber, countryIso);
    }

    private sealed class BrokenLogger : IArgusLogger
    {
        public void Log(ArgusLogLevel level, string message, IReadOnlyList<KeyValuePair<string, object?>> properties) =>
            throw new InvalidOperationException("broken");
    }

    /// <summary>A context whose only thread is busy, as in a WinForms handler that blocks on a task.</summary>
    private sealed class StuckContext : SynchronizationContext
    {
        public override void Post(SendOrPostCallback d, object? state)
        {
        }
    }
}
