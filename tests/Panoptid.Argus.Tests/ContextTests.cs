using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Panoptid.Argus.Tests.Support;
using Xunit;

namespace Panoptid.Argus.Tests;

public sealed class ContextTests
{
    [Fact]
    public void Shared_vectors_match_canonical_contract()
    {
        using var stream = typeof(ContextTests).Assembly.GetManifestResourceStream("context-cases.json")
            ?? throw new InvalidOperationException("Missing embedded resource context-cases.json");
        using var doc = JsonDocument.Parse(stream);
        var root = doc.RootElement;
        Assert.Equal(1, root.GetProperty("schema_version").GetInt32());

        foreach (var tc in root.GetProperty("valid_pairs").EnumerateArray())
        {
            var key = tc.GetProperty("key").GetString()!;
            var value = tc.GetProperty("value").GetString()!;
            var clean = ContextAttributes.Sanitize(new Dictionary<string, string?> { [key] = value }, out var dropped);
            Assert.Equal(0, dropped);
            Assert.NotNull(clean);
            Assert.Equal(value, clean![key]);
            Assert.Single(clean);
        }

        foreach (var tc in root.GetProperty("hard_wire_errors").EnumerateArray())
        {
            var name = tc.GetProperty("name").GetString()!;
            var key = tc.GetProperty("key").GetString()!;
            var value = tc.GetProperty("value").GetString()!;
            Assert.False(
                ContextAttributes.IsValidKey(key) && ContextAttributes.IsValidValue(value),
                $"expected raw wire validator to reject {name}");
        }

        foreach (var tc in root.GetProperty("soft_scrub_rejected").EnumerateArray())
        {
            var name = tc.GetProperty("name").GetString()!;
            var key = tc.GetProperty("key").GetString()!;
            var value = tc.GetProperty("value").GetString()!;
            var clean = ContextAttributes.Sanitize(
                new Dictionary<string, string?> { [key] = value, ["brand"] = "acme" },
                out var dropped);
            Assert.True(dropped == 1, $"expected 1 drop for {name}, got {dropped}");
            Assert.NotNull(clean);
            Assert.Single(clean!);
            Assert.Equal("acme", clean!["brand"]);
        }

        foreach (var tc in root.GetProperty("sdk_normalization_cases").EnumerateArray())
        {
            var name = tc.GetProperty("name").GetString()!;
            var input = new Dictionary<string, string?>();
            foreach (var prop in tc.GetProperty("input").EnumerateObject())
            {
                input[prop.Name] = prop.Value.GetString();
            }
            var clean = ContextAttributes.Sanitize(input, out var dropped);
            Assert.True(tc.GetProperty("dropped").GetInt32() == dropped, $"drop mismatch for {name}: got {dropped}");
            var expectedEl = tc.GetProperty("expected");
            if (expectedEl.ValueKind == JsonValueKind.Null)
            {
                Assert.Null(clean);
            }
            else
            {
                Assert.NotNull(clean);
                var expected = expectedEl.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetString()!, StringComparer.Ordinal);
                Assert.Equal(expected.Count, clean!.Count);
                foreach (var kv in expected)
                {
                    Assert.Equal(kv.Value, clean[kv.Key]);
                }
            }
        }
    }

    [Fact]
    public async Task Wire_payload_sanitizes_context_omits_empty_attributes_and_redacts_logs()
    {
        await using var fixture = await Fixture.StartAsync(StubServer.Reply(200, TestData.AllowBody));

        var req = new EvaluateRequest
        {
            IpAddress = TestData.Ip,
            Context = new Dictionary<string, string?>
            {
                ["Brand"] = "Acme",
                ["secret_custom_key"] = "arg_live_12345678",
                ["empty_val"] = null,
            },
        };
        Assert.DoesNotContain("Acme", req.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("secret_custom_key", req.ToString(), StringComparison.Ordinal);
        Assert.Contains("ContextCount = 3", req.ToString(), StringComparison.Ordinal);

        var d1 = await fixture.Client.EvaluateOtpSendAsync(req);
        Assert.False(d1.FailOpen);
        Assert.Contains("\"attributes\":{\"context\":{\"brand\":\"acme\"}}", fixture.Server.Last.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("secret_custom_key", fixture.Logs.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("arg_live_12345678", fixture.Logs.ToString(), StringComparison.Ordinal);

        // When every entry is dropped and no other attribute is set, attributes must be omitted.
        await fixture.Client.EvaluateOtpSendAsync(new EvaluateRequest
        {
            IpAddress = TestData.Ip,
            Context = new Dictionary<string, string?> { ["sms_code"] = "482910" },
        });
        Assert.DoesNotContain("\"attributes\"", fixture.Server.Last.Body, StringComparison.Ordinal);
    }
}
