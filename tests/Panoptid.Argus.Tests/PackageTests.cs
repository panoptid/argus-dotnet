using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Reflection;
using System.Runtime.Versioning;
using System.Text.Json;
using System.Text.Json.Serialization;
using Panoptid.Argus.Tests.Support;
using Xunit;

namespace Panoptid.Argus.Tests;

public sealed class PackageTests
{
    private static readonly Assembly Core = typeof(ArgusClient).Assembly;

    /// <summary>The User-Agent header and the doctor print the constant.</summary>
    [Fact]
    public void The_version_constant_matches_the_package_version()
    {
        var informational = Core.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion;
        Assert.Equal(ArgusSdk.Version, informational.Split('+')[0]);
        Assert.Equal("argus-dotnet/" + ArgusSdk.Version, ArgusSdk.UserAgent);
    }

    [Fact]
    public void The_intended_build_is_tested()
    {
        var framework = Core.GetCustomAttribute<TargetFrameworkAttribute>()!.FrameworkName;
#if TEST_NETSTANDARD
        Assert.Equal(".NETStandard,Version=v2.0", framework);
        Assert.Contains(Core.GetReferencedAssemblies(), a => a.Name == "netstandard");
#else
        Assert.Equal(".NETCoreApp,Version=v8.0", framework);
        // No third-party code, and nothing to download.
        Assert.All(Core.GetReferencedAssemblies(), a => Assert.StartsWith("System.", a.Name, StringComparison.Ordinal));
#endif
    }

    /// <summary>The JSON source generator ignores a converter that the assembly of the application cannot see.</summary>
    [Fact]
    public void Redacting_json_converters_work_with_source_generation_in_other_assemblies()
    {
        var annotated = Core.GetExportedTypes()
            .SelectMany(type => type.GetProperties().Cast<MemberInfo>().Append(type))
            .SelectMany(member => member.GetCustomAttributes(typeof(JsonConverterAttribute), false))
            .Cast<JsonConverterAttribute>()
            .ToArray();
        Assert.True(annotated.Length >= 3);
        Assert.All(annotated, attribute =>
        {
            Assert.True(attribute.ConverterType is null or { IsVisible: true }, attribute.ConverterType?.Name);
            if (attribute.ConverterType is { } converterType)
            {
                var browsable = converterType.GetCustomAttribute<EditorBrowsableAttribute>();
                Assert.Equal(EditorBrowsableState.Never, browsable?.State);
            }
        });
    }

    [Fact]
    public void Source_generated_json_context_masks_sensitive_types_and_round_trips_decisions()
    {
        var request = TestData.FullRequest();
        request.MarketCountryIso = "ID";
        request.CustomChannel = TestData.Account;
        request.Context = new Dictionary<string, string?>
        {
            ["brand"] = "acme-secret-brand",
        };

        var requestJson = JsonSerializer.Serialize(request, SourceGenConsumerJson.Default.EvaluateRequest);
        TestData.AssertNoLeaks(requestJson);
        Assert.DoesNotContain(TestData.Ip, requestJson, StringComparison.Ordinal);
        Assert.DoesNotContain("acme-secret-brand", requestJson, StringComparison.Ordinal);
        Assert.DoesNotContain("otp-1", requestJson, StringComparison.Ordinal);
        using (var doc = JsonDocument.Parse(requestJson))
        {
            var root = doc.RootElement;
            Assert.Equal(ArgusSdk.Redacted, root.GetProperty("IpAddress").GetString());
            Assert.Equal(ArgusSdk.Redacted, root.GetProperty("PhoneNumber").GetString());
            Assert.Equal(ArgusSdk.Redacted, root.GetProperty("AccountId").GetString());
            Assert.Equal(ArgusSdk.Redacted, root.GetProperty("DeviceId").GetString());
            Assert.Equal(ArgusSdk.Redacted, root.GetProperty("IdempotencyKey").GetString());
            Assert.Equal(ArgusSdk.Redacted, root.GetProperty("CustomChannel").GetString());
            Assert.Equal(ArgusSdk.Redacted, root.GetProperty("Context").GetProperty("brand").GetString());
            Assert.Equal("ID", root.GetProperty("MarketCountryIso").GetString());
        }
        Assert.Throws<NotSupportedException>(() =>
            JsonSerializer.Deserialize(requestJson, SourceGenConsumerJson.Default.EvaluateRequest));

        var envelopeJson = JsonSerializer.Serialize(
            new SourceGenRequestEnvelope { Request = request },
            SourceGenConsumerJson.Default.SourceGenRequestEnvelope);
        TestData.AssertNoLeaks(envelopeJson);
        Assert.DoesNotContain(TestData.Ip, envelopeJson, StringComparison.Ordinal);
        Assert.DoesNotContain("acme-secret-brand", envelopeJson, StringComparison.Ordinal);

        var options = TestData.Options();
        options.HmacKeyVersion = "v3";
        var optionsJson = JsonSerializer.Serialize(options, SourceGenConsumerJson.Default.ArgusClientOptions);
        TestData.AssertNoLeaks(optionsJson);
        using (var doc = JsonDocument.Parse(optionsJson))
        {
            var root = doc.RootElement;
            Assert.Equal(ArgusSdk.Redacted, root.GetProperty("ApiKey").GetString());
            Assert.Equal(ArgusSdk.Redacted, root.GetProperty("HmacSecret").GetString());
            Assert.Equal("v3", root.GetProperty("HmacKeyVersion").GetString());
        }
        var parsedOptions = JsonSerializer.Deserialize(
            """{"ApiKey":"k","HmacSecret":"s","EvaluateTimeout":"00:00:00.700"}""",
            SourceGenConsumerJson.Default.ArgusClientOptions)!;
        Assert.Equal(("k", "s", TimeSpan.FromMilliseconds(700)), (parsedOptions.ApiKey, parsedOptions.HmacSecret, parsedOptions.EvaluateTimeout));

        var decision = new ArgusDecision
        {
            DecisionId = TestData.DecisionId,
            Verdict = ArgusVerdict.Challenge,
            Reasons = new[] { "low_prefix_verify_rate" },
        };
        var decisionJson = JsonSerializer.Serialize(decision, SourceGenConsumerJson.Default.ArgusDecision);
        Assert.Contains("\"decision\":\"challenge\"", decisionJson, StringComparison.Ordinal);
        var roundTripped = JsonSerializer.Deserialize(decisionJson, SourceGenConsumerJson.Default.ArgusDecision)!;
        Assert.Equal((TestData.DecisionId, ArgusVerdict.Challenge), (roundTripped.DecisionId, roundTripped.Verdict));
    }

    [Fact]
    public void Implementation_details_are_internal()
    {
        Assert.All(Core.GetExportedTypes(), type => Assert.Equal("Panoptid.Argus", type.Namespace));
        // Adding a name here is a deliberate decision: it cannot be taken back in version 1.
        Assert.Equal(
            new[]
            {
                "ArgusAttestation", "ArgusChannel", "ArgusClient", "ArgusClientDependencies", "ArgusClientOptions",
                "ArgusConfigurationException", "ArgusDecision", "ArgusEnrichment", "ArgusException", "ArgusFieldError", "ArgusHealth",
                "ArgusHttpHandler", "ArgusLogLevel", "ArgusMatchedRule", "ArgusProblem", "ArgusReasons", "ArgusSdk", "ArgusShadow",
                "ArgusVerdict", "ArgusVerdictJsonConverter", "AttestationProvider", "AttestationStatus", "CircuitBreakerOutcome",
                "CircuitBreakerOutcomeKind", "CircuitBreakerPermit", "CircuitBreakerState", "DefaultPhoneNormalizer", "EntityHasher",
                "EvaluateEventType", "EvaluateRequest", "EvaluateRequestRedactingJsonConverter", "EventResult", "IArgusClient",
                "IArgusLogger", "ICircuitBreaker", "ICircuitBreakerStore", "IPhoneNormalizer", "LookupCity", "LookupContinent",
                "LookupCountry", "LookupLocation", "LookupNetwork", "LookupOptions", "LookupPostal", "LookupResult",
                "LookupSubdivision", "NetIntel", "NetIntelGeo", "NetIntelNetType", "NetIntelNetwork", "OutcomeEvent", "OutcomeType",
                "PhoneNumbers", "SecretJsonConverter",
            },
            Core.GetExportedTypes().Select(type => type.Name).OrderBy(name => name, StringComparer.Ordinal));
    }
}

internal sealed class SourceGenRequestEnvelope
{
    public EvaluateRequest? Request { get; set; }
}

[JsonSerializable(typeof(EvaluateRequest))]
[JsonSerializable(typeof(SourceGenRequestEnvelope))]
[JsonSerializable(typeof(ArgusClientOptions))]
[JsonSerializable(typeof(ArgusDecision))]
internal sealed partial class SourceGenConsumerJson : JsonSerializerContext
{
}
