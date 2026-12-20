using System;
using Xunit;

namespace Panoptid.Argus.Tests.Support;

/// <summary>Synthetic values and the published test vectors.</summary>
internal static class TestData
{
    public const string ApiKey = "test-api-key-0123456789abcdef";
    public const string HmacSecret = "argus-example-hmac-secret-change-me";
    public const string Ip = "203.0.113.42";
    public const string Phone = "+12025550100";
    public const string Account = "user_42@example.com";
    public const string Device = "dev-9f8e7d6c";
    public const string Ja4 = "t13d1516h2_8daaf6152771_e5627efa2ab1";
    public const string DecisionId = "019b8a14-c210-7d3e-8b1a-4f9e2c1108ab";

    public const string PhoneHash = "v1:06bf8ce17689765d9dde5877a7900c0b3206b4eec711bcad1ed93447e68e0ac5";
    public const string AccountHash = "v1:cd271772dee1fafb508a3abb967eae72dd6d4171d15cb573327a8a9849e5280a";
    public const string DeviceHash = "v1:7dec0f52d9b95fb4ad69a735d617dea3776e6d5cb8b82d688014668d2cc80649";

    public const string AllowBody = "{\"decision_id\":\"" + DecisionId + "\",\"decision\":\"allow\",\"ruleset_version\":\"test.1\","
        + "\"reasons\":[],\"shadow\":{\"decision\":\"allow\",\"matched_rules\":[]},\"degraded\":false,\"degraded_components\":[],"
        + "\"degraded_signals\":[],\"enrichment\":{\"ip_country_iso\":\"\",\"asn\":0,\"net_type\":\"\",\"is_tor\":false}}";

    public const string AcceptedBody = "{\"accepted\":true,\"deduplicated\":false}";

    /// <summary>Options that never time out by accident on a busy build machine.</summary>
    public static ArgusClientOptions Options(string? baseUrl = null) => new()
    {
        BaseUrl = baseUrl ?? ArgusClientOptions.DefaultBaseUrl,
        ApiKey = ApiKey,
        HmacSecret = HmacSecret,
        ConnectTimeout = TimeSpan.FromSeconds(10),
        EvaluateTimeout = TimeSpan.FromSeconds(10),
        EventsTimeout = TimeSpan.FromSeconds(10),
        NetIntelTimeout = TimeSpan.FromSeconds(10),
    };

    public static EvaluateRequest FullRequest() => new()
    {
        IpAddress = Ip,
        PhoneNumber = "+1 (202) 555-0100",
        AccountId = " User_42@Example.com ",
        DeviceId = Device,
        Channel = ArgusChannel.Sms,
        Ja4 = Ja4,
        Attestation = new ArgusAttestation
        {
            Status = AttestationStatus.Pass,
            Provider = AttestationProvider.PlayIntegrity,
            VerifiedAt = new DateTimeOffset(2026, 12, 20, 11, 59, 0, TimeSpan.Zero),
        },
        EventId = "evt_1",
        IdempotencyKey = "otp-1",
    };

    /// <summary>Fails when a text contains a secret or an identifier of this class.</summary>
    public static void AssertNoLeaks(string? text)
    {
        foreach (var secret in new[] { ApiKey, HmacSecret, Phone, Phone[1..], "202) 555", Account, "User_42", Device })
        {
            Assert.DoesNotContain(secret, text ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        }
    }
}
